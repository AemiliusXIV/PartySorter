using System;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.UI.Info;

namespace PartySorter.Services;

/// <summary>
/// Reorders party members using the native <c>InfoProxyPartyMember.ChangeOrder()</c> API
/// exposed by FFXIVClientStructs.
///
/// --- Architecture decision: why native instead of /partysort text commands ---
///
/// The original v0.1 design dispatched /partysort via RaptureShellModule.ExecuteCommandInner.
/// That approach is safe and stable (text commands are a public, documented game API), but it
/// is throttled by the game's chat input rate (~100 ms minimum between commands), meaning
/// moving a member across 6 slots took ~600 ms and 6 sequential round-trips.
///
/// InfoProxyPartyMember.ChangeOrder(int selectedIndex, int targetIndex, bool doUpdate) is the
/// same function /partysort calls internally. Calling it directly removes all throttling —
/// a 6-slot move resolves in a single frame (~16 ms). The third argument (doUpdate) signals
/// whether the game should broadcast the new order to the server immediately; passing true
/// matches the behaviour of /partysort.
///
/// If ChangeOrder breaks after a patch, the original /partysort text-command path
/// (ChatSender.cs + enqueue pattern) can be restored from the "Initial public release" commit.
/// </summary>
public sealed class PartyReorderer
{
    private const double PostDispatchCooldownSec = 0.5;

    // Back-off after an exception. A cooldown rather than a latched flag: one bad
    // ChangeOrder call (e.g. mid-transition addon state) should not disable
    // reordering for the rest of the session.
    private const double FailureCooldownSec = 5.0;

    private DateTime cooldownUntilUtc = DateTime.MinValue;

    public bool CanDispatch => DateTime.UtcNow >= cooldownUntilUtc;

    public void DispatchMovesToTarget(List<ulong> current, List<ulong> target)
    {
        if (!CanDispatch) return;
        if (current.Count != target.Count) return;

        try
        {
            var moves = ComputeSwapsToTransform(current, target);
            if (moves.Count == 0) return;

            unsafe
            {
                var infoProxy = InfoProxyPartyMember.Instance();
                if (infoProxy == null) return;

                foreach (var (a, b) in moves)
                    infoProxy->ChangeOrder(a, b, true);
            }

            Plugin.Log.Information("PartySorter: performed {0} native reorder(s).", moves.Count);
            cooldownUntilUtc = DateTime.UtcNow.AddSeconds(PostDispatchCooldownSec);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "PartyReorderer.DispatchMovesToTarget failed");
            cooldownUntilUtc = DateTime.UtcNow.AddSeconds(FailureCooldownSec);
        }
    }

    internal static List<(int a, int b)> ComputeSwapsToTransform(List<ulong> current, List<ulong> target)
    {
        var moves = new List<(int a, int b)>();
        if (current.Count != target.Count) return moves;
        var working = new List<ulong>(current);

        for (var i = 1; i < target.Count; i++)
        {
            if (working[i] == target[i]) continue;
            var idx = working.IndexOf(target[i], i);
            if (idx <= 0) continue;
            for (var j = idx; j > i; j--)
            {
                moves.Add((j - 1, j));
                (working[j - 1], working[j]) = (working[j], working[j - 1]);
            }
        }

        return moves;
    }
}
