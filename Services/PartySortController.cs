using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace PartySorter.Services;

public sealed class PartySortController
{
    private const double ReapplyCheckIntervalSec = 2.0;

    private readonly Configuration config;
    private readonly PartyReorderer reorderer;
    private readonly PartyAddonReader reader;

    private DateTime lastReapplyCheckUtc = DateTime.MinValue;

    public PartySortController(Configuration config, PartyReorderer reorderer, PartyAddonReader reader)
    {
        this.config    = config;
        this.reorderer = reorderer;
        this.reader    = reader;
    }

    /// <summary>Key the current party saves under (includes the duty when KeyByInstance is on).</summary>
    public string CurrentGroupKey { get; private set; } = string.Empty;

    /// <summary>
    /// Key of the existing saved entry that applies to the current party: the per-duty
    /// entry if there is one, otherwise the members-only entry. Empty when none exists.
    /// UI should use this to answer "is there a saved order for this group?".
    /// </summary>
    public string MatchedGroupKey { get; private set; } = string.Empty;

    public PartySnapshot? LastSnapshot { get; private set; }

    public void Tick()
    {
        if (!reader.TrySnapshot(out var snapshot) || snapshot is null)
        {
            LastSnapshot    = null;
            CurrentGroupKey = string.Empty;
            MatchedGroupKey = string.Empty;
            return;
        }

        if (snapshot.HasUnmatchedSlots && LastSnapshot is not { HasUnmatchedSlots: true })
            Plugin.Log.Debug("PartySorter: a visible party slot could not be matched; drag, reapply and save are paused until it can.");

        LastSnapshot = snapshot;
        var territoryId = (uint)Plugin.ClientState.TerritoryType;
        CurrentGroupKey = ComputeGroupKey(snapshot, territoryId, config.KeyByInstance);
        MatchedGroupKey = ResolveMatchedKey(snapshot);

        if (!reorderer.CanDispatch) return;
        if (!config.AutoReapplyEnabled) return;
        if (snapshot.IsCrossWorld) return;
        if (snapshot.HasUnmatchedSlots) return;
        if (snapshot.Slots.Count < 2) return;

        var now = DateTime.UtcNow;
        if ((now - lastReapplyCheckUtc).TotalSeconds < ReapplyCheckIntervalSec) return;
        lastReapplyCheckUtc = now;

        if (!TryGetSavedGroup(out var saved) && !TryGetByJobGroup(snapshot, out saved)) return;

        // Per-group override — Disabled skips auto-apply entirely.
        if (saved.AutoApply == AutoApplyMode.Disabled) return;

        var label = string.IsNullOrWhiteSpace(saved.Label) ? "saved order" : saved.Label;

        // ── ByJob mode — match by specific job ID ────────────────────────────
        if (saved.AutoApply == AutoApplyMode.ByJob)
        {
            if (saved.OrderedContentIds.Count != snapshot.Slots.Count) return;
            if (saved.OrderedMemberJobIds.Count != saved.OrderedContentIds.Count)
            {
                Plugin.Log.Debug("PartySorter: ByJob skipped, no job IDs recorded for this group.");
                return;
            }
            if (!TryMatchByJob(snapshot, saved, out var jobOrder)) return;
            var curCids = snapshot.Slots.Select(s => s.ContentId).ToList();
            if (curCids.SequenceEqual(jobOrder)) return;
            reorderer.DispatchMovesToTarget(curCids, jobOrder);
            if (config.NotifyOnReapply)
                Plugin.ToastGui.ShowNormal($"PartySorter: Order restored: {label}.");
            return;
        }

        // ── ByNames / NameAndJob — require the exact same member set ─────────
        if (saved.OrderedContentIds.Count != snapshot.Slots.Count) return;

        var savedSet   = new HashSet<ulong>(saved.OrderedContentIds);
        var currentSet = new HashSet<ulong>(snapshot.Slots.Select(s => s.ContentId));
        if (!savedSet.SetEquals(currentSet)) return;

        // NameAndJob: additionally verify each member is playing the same specific job.
        if (saved.AutoApply == AutoApplyMode.NameAndJob &&
            saved.OrderedMemberJobIds.Count == saved.OrderedContentIds.Count)
        {
            var cidToJob = BuildCidToJobMap();
            for (var i = 0; i < saved.OrderedContentIds.Count; i++)
            {
                if (!cidToJob.TryGetValue(saved.OrderedContentIds[i], out var currentJob)) continue;
                if (currentJob != saved.OrderedMemberJobIds[i])
                    return; // A member swapped jobs since this order was saved — skip.
            }
        }

        var currentOrder = snapshot.Slots.Select(s => s.ContentId).ToList();
        if (currentOrder.SequenceEqual(saved.OrderedContentIds)) return;

        reorderer.DispatchMovesToTarget(currentOrder, saved.OrderedContentIds);

        if (config.NotifyOnReapply)
            Plugin.ToastGui.ShowNormal($"PartySorter: Order restored: {label}.");
    }

    public void HandleDrop(int sourceSlot, int targetSlot)
    {
        var snapshot = LastSnapshot;
        if (snapshot is null) return;
        if (snapshot.IsCrossWorld) return;
        if (snapshot.HasUnmatchedSlots) return;
        if (sourceSlot == targetSlot) return;
        if (sourceSlot < 0 || targetSlot < 0) return;

        if (sourceSlot == 0 || targetSlot == 0)
        {
            Plugin.ToastGui.ShowError("PartySorter: Slot 1 is locked to your character.");
            return;
        }

        // The payload carries the addon slot index, so look the members up by it rather
        // than assuming it is also their position in Slots.
        int srcIdx = -1, dstIdx = -1;
        for (var i = 0; i < snapshot.Slots.Count; i++)
        {
            if (snapshot.Slots[i].SlotIndex == sourceSlot) srcIdx = i;
            if (snapshot.Slots[i].SlotIndex == targetSlot) dstIdx = i;
        }
        if (srcIdx < 0 || dstIdx < 0) return;

        var src = snapshot.Slots[srcIdx];
        var dst = snapshot.Slots[dstIdx];
        if (src.IsLocalPlayer || dst.IsLocalPlayer)
        {
            Plugin.ToastGui.ShowError("PartySorter: Cannot move yourself.");
            return;
        }

        var currentCids  = snapshot.Slots.Select(s => s.ContentId).ToList();
        var desiredCids  = new List<ulong>(currentCids);
        var desiredNames = snapshot.Slots.Select(s => s.Name).ToList();
        var desiredJobs  = GetJobIdsForSlots(snapshot.Slots);

        if (config.DropBehavior == DropBehavior.Shift)
        {
            var item     = desiredCids[srcIdx];
            var itemName = desiredNames[srcIdx];
            var itemJob  = desiredJobs[srcIdx];
            desiredCids.RemoveAt(srcIdx);
            desiredNames.RemoveAt(srcIdx);
            desiredJobs.RemoveAt(srcIdx);
            desiredCids.Insert(dstIdx, item);
            desiredNames.Insert(dstIdx, itemName);
            desiredJobs.Insert(dstIdx, itemJob);
        }
        else // Swap (default)
        {
            (desiredCids[srcIdx],  desiredCids[dstIdx])  = (desiredCids[dstIdx],  desiredCids[srcIdx]);
            (desiredNames[srcIdx], desiredNames[dstIdx]) = (desiredNames[dstIdx], desiredNames[srcIdx]);
            (desiredJobs[srcIdx],  desiredJobs[dstIdx])  = (desiredJobs[dstIdx],  desiredJobs[srcIdx]);
        }

        reorderer.DispatchMovesToTarget(currentCids, desiredCids);

        // AutoSaveOnDrag: only update an existing, unlocked entry — never create a new one.
        if (config.AutoSaveOnDrag &&
            config.SavedOrders.TryGetValue(CurrentGroupKey, out var existingForDrag) &&
            !existingForDrag.Locked)
        {
            var territoryId = (uint)Plugin.ClientState.TerritoryType;
            existingForDrag.OrderedContentIds   = desiredCids;
            existingForDrag.OrderedMemberNames  = desiredNames;
            existingForDrag.OrderedMemberJobIds = desiredJobs;
            existingForDrag.LastUsedUtc         = DateTime.UtcNow;
            existingForDrag.LastUsedTerritoryId = territoryId;
            existingForDrag.LastUsedDutyName    = Plugin.GetDutyName(territoryId);
            config.Save();
        }
    }

    // ────────────────────────────────────────────────────────────────────────
    // Save / apply — public surface used by the UI and /save command
    // ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Core save logic. Returns true and a concise result message on success,
    /// false and a reason on failure. Callers decide how to surface the message
    /// (toast for button clicks, chat for the /save command).
    /// </summary>
    public bool TrySaveCurrentOrder(out string message)
    {
        var snapshot = LastSnapshot;
        if (snapshot is null || string.IsNullOrEmpty(CurrentGroupKey))
        {
            message = "No live party detected.";
            return false;
        }

        if (snapshot.HasUnmatchedSlots)
        {
            message = "Couldn't read every party member's name yet. Try again in a moment.";
            return false;
        }

        if (config.SavedOrders.TryGetValue(CurrentGroupKey, out var check) && check.Locked)
        {
            message = "This group is locked. Unlock it to save a new order.";
            return false;
        }

        var currentCids  = snapshot.Slots.Select(s => s.ContentId).ToList();
        var currentNames = snapshot.Slots.Select(s => s.Name).ToList();
        var currentJobs  = GetJobIdsForSlots(snapshot.Slots);
        var territoryId  = (uint)Plugin.ClientState.TerritoryType;

        var existingEntry = config.SavedOrders.TryGetValue(CurrentGroupKey, out var ex) ? ex : null;
        var isNew         = existingEntry is null;

        config.SavedOrders[CurrentGroupKey] = new SavedGroup
        {
            Label               = existingEntry?.Label,
            Locked              = existingEntry?.Locked ?? false,
            AutoApply           = existingEntry?.AutoApply ?? AutoApplyMode.ByNames,
            OrderedContentIds   = currentCids,
            OrderedMemberNames  = currentNames,
            OrderedMemberJobIds = currentJobs,
            LastUsedUtc         = DateTime.UtcNow,
            LastUsedTerritoryId = territoryId,
            LastUsedDutyName    = Plugin.GetDutyName(territoryId),
        };
        config.Save();

        var groupDesc = string.IsNullOrWhiteSpace(config.SavedOrders[CurrentGroupKey].Label)
            ? $"{currentNames.Count} members"
            : $"\"{config.SavedOrders[CurrentGroupKey].Label}\"";
        message = isNew
            ? $"New group saved ({groupDesc})."
            : $"Order updated ({groupDesc}).";
        return true;
    }

    /// <summary>Saves the current live order. Shows a toast on completion. Used by the UI button.</summary>
    public void SaveCurrentOrder()
    {
        if (TrySaveCurrentOrder(out var msg))
            Plugin.ToastGui.ShowNormal($"PartySorter: {msg}");
        else
            Plugin.ToastGui.ShowError($"PartySorter: {msg}");
    }

    /// <summary>
    /// Immediately applies the saved order for the current group, bypassing the
    /// 2-second auto-reapply timer. Does nothing if the order already matches or
    /// there is no saved order for the current group.
    /// </summary>
    public void ApplySavedOrderNow()
    {
        var snapshot = LastSnapshot;
        if (snapshot is null || string.IsNullOrEmpty(CurrentGroupKey)) return;
        if (snapshot.IsCrossWorld) return; // ChangeOrder has no effect in cross-world parties
        if (snapshot.HasUnmatchedSlots) return;
        if (!TryGetSavedGroup(out var saved)) return;
        if (saved.OrderedContentIds.Count != snapshot.Slots.Count) return;

        var currentOrder = snapshot.Slots.Select(s => s.ContentId).ToList();
        if (currentOrder.SequenceEqual(saved.OrderedContentIds)) return;

        reorderer.DispatchMovesToTarget(currentOrder, saved.OrderedContentIds);
    }

    // ────────────────────────────────────────────────────────────────────────
    // Job-based matching
    // ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Attempts to produce a target ContentId order that satisfies the specific-job
    /// template stored in <paramref name="saved"/>. For each saved position:
    /// <list type="number">
    ///   <item>Prefers the exact same person still playing that job.</item>
    ///   <item>Falls back to any unmatched current member playing that specific job.</item>
    /// </list>
    /// Returns false if any saved position cannot be filled.
    /// </summary>
    private static bool TryMatchByJob(PartySnapshot snapshot, SavedGroup saved, out List<ulong> targetOrder)
    {
        targetOrder = new List<ulong>(saved.OrderedContentIds.Count);

        var cidToJob = BuildCidToJobMap();
        var available = snapshot.Slots
            .Select(s => (ContentId: s.ContentId,
                          JobId: cidToJob.TryGetValue(s.ContentId, out var j) ? j : 0u))
            .ToList();

        var usedIndices = new HashSet<int>();

        for (var i = 0; i < saved.OrderedContentIds.Count; i++)
        {
            var savedCid   = saved.OrderedContentIds[i];
            var savedJobId = saved.OrderedMemberJobIds[i];
            var idx        = -1;

            // Pass 1: same person AND same job.
            for (var j = 0; j < available.Count; j++)
            {
                if (usedIndices.Contains(j)) continue;
                if (available[j].ContentId == savedCid && available[j].JobId == savedJobId)
                { idx = j; break; }
            }

            // Pass 2: any unmatched member playing the same specific job.
            if (idx < 0 && savedJobId != 0)
            {
                for (var j = 0; j < available.Count; j++)
                {
                    if (usedIndices.Contains(j)) continue;
                    if (available[j].JobId == savedJobId)
                    { idx = j; break; }
                }
            }

            if (idx < 0) return false; // No member can fill this position.

            targetOrder.Add(available[idx].ContentId);
            usedIndices.Add(idx);
        }

        // Slot 1 is always you and ChangeOrder never moves it. If you changed jobs and someone
        // else took your saved job, the match puts them first and the swaps would only half apply.
        if (targetOrder.Count == 0 || targetOrder[0] != snapshot.Slots[0].ContentId) return false;

        return targetOrder.Count == saved.OrderedContentIds.Count;
    }

    // ────────────────────────────────────────────────────────────────────────
    // Helpers
    // ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Per-duty key first; when KeyByInstance is on and there is no per-duty save, the
    /// members-only key, so saves made before the setting was enabled keep working.
    /// </summary>
    private string ResolveMatchedKey(PartySnapshot snapshot)
    {
        if (config.SavedOrders.ContainsKey(CurrentGroupKey)) return CurrentGroupKey;
        if (config.KeyByInstance)
        {
            var baseKey = ComputeGroupKey(snapshot);
            if (config.SavedOrders.ContainsKey(baseKey)) return baseKey;
        }
        return string.Empty;
    }

    private bool TryGetSavedGroup(out SavedGroup saved)
    {
        if (!string.IsNullOrEmpty(MatchedGroupKey) &&
            config.SavedOrders.TryGetValue(MatchedGroupKey, out var s))
        { saved = s; return true; }

        saved = null!;
        return false;
    }

    /// <summary>
    /// Substitute lookup for "By job" groups, used when no saved group has exactly these
    /// members. A group qualifies only if more than half of its saved members are still in
    /// the party, so an unrelated party that happens to share the job lineup is left alone.
    /// Among qualifying groups the one with the most members in common wins, then the most
    /// recently used.
    /// </summary>
    private bool TryGetByJobGroup(PartySnapshot snapshot, out SavedGroup saved)
    {
        var present = new HashSet<ulong>(snapshot.Slots.Select(s => s.ContentId));
        SavedGroup? best = null;
        var bestOverlap = 0;

        foreach (var group in config.SavedOrders.Values)
        {
            if (group.AutoApply != AutoApplyMode.ByJob) continue;
            if (group.OrderedContentIds.Count != snapshot.Slots.Count) continue;
            if (group.OrderedMemberJobIds.Count != group.OrderedContentIds.Count) continue;

            var overlap = group.OrderedContentIds.Count(present.Contains);
            if (overlap * 2 <= group.OrderedContentIds.Count) continue;
            if (best != null && (overlap < bestOverlap ||
                (overlap == bestOverlap && group.LastUsedUtc <= best.LastUsedUtc))) continue;
            if (!TryMatchByJob(snapshot, group, out _)) continue;

            best = group;
            bestOverlap = overlap;
        }

        saved = best!;
        return best != null;
    }

    internal static string ComputeGroupKey(PartySnapshot snapshot, uint territoryId = 0, bool includeTerritory = false)
    {
        var ids = snapshot.Slots.Select(s => s.ContentId).Where(c => c != 0).OrderBy(c => c).ToList();
        if (ids.Count == 0) return string.Empty;
        var joined = string.Join(",", ids);
        if (includeTerritory && territoryId > 0)
            joined += $"@{territoryId}";
        var bytes = SHA1.HashData(Encoding.UTF8.GetBytes(joined));
        return Convert.ToHexString(bytes);
    }

    /// <summary>Builds a ContentId → ClassJob.RowId map from the live IPartyList.</summary>
    private static Dictionary<ulong, uint> BuildCidToJobMap()
    {
        var map = new Dictionary<ulong, uint>();
        foreach (var pm in Plugin.PartyList)
        {
            if (pm == null) continue;
            map[(ulong)pm.ContentId] = pm.ClassJob.RowId;
        }
        return map;
    }

    /// <summary>Returns job IDs for each slot in order. 0 when ContentId not found in IPartyList
    /// or when the member is currently on a DoH/DoL job (can happen if saved before job swap).</summary>
    private static List<uint> GetJobIdsForSlots(IReadOnlyList<PartySlotInfo> slots)
    {
        var cidToJob = BuildCidToJobMap();
        return slots.Select(s =>
        {
            if (!cidToJob.TryGetValue(s.ContentId, out var j)) return 0u;
            // Discard DoH/DoL job IDs — they are not meaningful for party ordering and can
            // appear if the save fires before members switch to their combat jobs.
            return JobRoles.GetRole(j) == JobRoles.Role.Unknown ? 0u : j;
        }).ToList();
    }
}
