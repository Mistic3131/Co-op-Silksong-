using System;
using System.Collections.Generic;
using SilksongCoop.Core.State;

namespace SilksongCoop.Mod.State
{
    /// <summary>
    /// Unity-facing helper that builds the desync signature from live game state and keeps
    /// a short round → signature history for diagnostics.
    /// </summary>
    public static class DesyncSignatureBuilder
    {
        /// <summary>
        /// Builds the stable shared-state signature. Currency is intentionally not included
        /// (see <see cref="DesyncStateSignature"/>).
        /// </summary>
        public static string BuildStable(string? scene, PlayerData? pd, bool shareInventory)
        {
            int maxHealth = shareInventory ? pd?.maxHealth ?? 0 : 0;
            int needle = shareInventory ? pd?.nailUpgrades ?? 0 : 0;
            int maxSilk = shareInventory ? pd?.silkMax ?? 0 : 0;
            return DesyncStateSignature.BuildStable(scene, maxHealth, needle, maxSilk, shareInventory);
        }
    }

    /// <summary>
    /// Bounded round → signature history. The detector reports a mismatch for a round that
    /// may be several seconds old; logging the current live signature then shows the state
    /// after it already converged. Recording each sampled signature lets the desync handler
    /// log what was actually hashed for <c>DesyncDetectedEvent.Round</c>.
    /// </summary>
    public sealed class DesyncSignatureHistory
    {
        private const int Capacity = 16;
        private readonly Dictionary<uint, string> _byRound = new Dictionary<uint, string>();
        private readonly Queue<uint> _order = new Queue<uint>();

        public void Record(uint round, string signature)
        {
            if (_byRound.ContainsKey(round)) return;
            _byRound[round] = signature ?? string.Empty;
            _order.Enqueue(round);
            while (_order.Count > Capacity)
                _byRound.Remove(_order.Dequeue());
        }

        public bool TryGet(uint round, out string signature) => _byRound.TryGetValue(round, out signature!);

        public void Clear()
        {
            _byRound.Clear();
            _order.Clear();
        }
    }
}
