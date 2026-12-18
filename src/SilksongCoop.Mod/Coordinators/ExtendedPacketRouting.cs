using System;
using System.Collections.Generic;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;

namespace SilksongCoop.Mod.Coordinators
{
    /// <summary>
    /// Handler for an additive packet type routed outside the main <see cref="IncomingPacketRouter"/>
    /// switch. The reader is positioned at the start of the packet (before its header), exactly
    /// like the built-in cases: call the packet's <c>Deserialize(ref reader)</c> first.
    /// Return <c>true</c> when handled (including when the packet was malformed but rejected on
    /// purpose), <c>false</c> to count it as rejected.
    /// </summary>
    public delegate bool ExtendedPacketHandler(NetworkPeerId peer, PacketHeader header, ref PacketReader reader);

    /// <summary>
    /// Registry for additive packet handlers (0x61+). Each co-op feature registers its own
    /// handler once at plugin startup instead of editing the central router switch, so features
    /// stay independent of each other.
    /// </summary>
    public static class ExtendedPacketRouting
    {
        private static readonly Dictionary<PacketType, ExtendedPacketHandler> Handlers =
            new Dictionary<PacketType, ExtendedPacketHandler>();

        public static void Register(PacketType type, ExtendedPacketHandler handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            Handlers[type] = handler;
        }

        public static void Unregister(PacketType type) => Handlers.Remove(type);

        public static void Clear() => Handlers.Clear();

        public static bool TryHandle(NetworkPeerId peer, PacketHeader header, ref PacketReader reader)
        {
            if (!Handlers.TryGetValue(header.PacketId, out var handler)) return false;
            try
            {
                return handler(peer, header, ref reader);
            }
            catch (FormatException)
            {
                return false;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[ExtendedPacketRouting] {header.PacketId} handler error: {ex.Message}");
                return true;
            }
        }
    }
}
