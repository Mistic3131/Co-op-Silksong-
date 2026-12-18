using System;
using System.Globalization;

namespace SilksongCoop.Core.State
{
    /// <summary>
    /// Builds the state signature that the desync detector hashes and compares once per
    /// round. Only slow-changing, shared progression belongs here: scene name, max health,
    /// needle upgrade level and max silk spools.
    /// </summary>
    /// <remarks>
    /// Shared currency (rosaries / shell shards) is deliberately excluded. It is
    /// delta-synced and applied asynchronously (pickups, wallet seeds, the wallet cocoon
    /// moving the whole wallet out on death and back on recovery), so the two peers
    /// legitimately hold different values for a moment. Hashing it into the five-second
    /// checksum produced a desync report on nearly every pickup, and each report queued a
    /// full enemy reconcile + world replay on the host. Currency consistency is already
    /// enforced by the currency journal + receipts (the journal disconnects a peer that
    /// stops confirming) and by the wallet seed exchange, which do not rely on this
    /// checksum.
    /// </remarks>
    public static class DesyncStateSignature
    {
        public const string Separator = "|";
        public const string UnknownScene = "unknown";

        /// <summary>
        /// Formats the stable shared-state signature. Inventory fields are zeroed when the
        /// session does not share inventory, matching the previous plugin behaviour and
        /// keeping the signature identical on both peers regardless of local upgrades.
        /// </summary>
        public static string BuildStable(string? scene, int maxHealth, int needleLevel, int maxSilkSpools, bool shareInventory = true)
        {
            string name = string.IsNullOrEmpty(scene) ? UnknownScene : scene!;
            if (!shareInventory)
                return name + Separator + "0" + Separator + "0" + Separator + "0";

            return name + Separator +
                   Math.Max(0, maxHealth).ToString(CultureInfo.InvariantCulture) + Separator +
                   Math.Max(0, needleLevel).ToString(CultureInfo.InvariantCulture) + Separator +
                   Math.Max(0, maxSilkSpools).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Returns the number of mismatching stable fields between two signatures built by
        /// <see cref="BuildStable"/>, or -1 when the signatures are not comparable (one is
        /// null/empty or has a different field count). Useful for diagnostics that want to
        /// say which field drifted instead of only comparing hashes.
        /// </summary>
        public static int CountMismatchedFields(string? left, string? right)
        {
            if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return -1;
            string[] a = left!.Split(Separator[0]);
            string[] b = right!.Split(Separator[0]);
            if (a.Length != b.Length) return -1;
            int mismatches = 0;
            for (int i = 0; i < a.Length; i++)
                if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) mismatches++;
            return mismatches;
        }
    }
}
