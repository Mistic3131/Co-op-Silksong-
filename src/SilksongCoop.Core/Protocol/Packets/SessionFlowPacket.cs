using System;
using System.Text;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// Kind of a <see cref="SessionFlowPacket"/> (protocol type 0x64, additive in v15).
    /// Host-to-all kinds are <see cref="Waiting"/> and <see cref="Start"/>; guest-to-host
    /// kinds are <see cref="Presence"/> and <see cref="Entered"/>.
    /// </summary>
    public enum SessionFlowKind : byte
    {
        /// <summary>Host -> all: waiting room snapshot (session not started yet).</summary>
        Waiting = 0,

        /// <summary>Guest -> host: presence and ready flag in the waiting room.</summary>
        Presence = 1,

        /// <summary>Host -> all: start signal. The gate lifts at <see cref="SessionFlowPacket.StartAtMs"/>.</summary>
        Start = 2,

        /// <summary>Guest -> host: the local gate lifted and the player entered the game.</summary>
        Entered = 3
    }

    /// <summary>
    /// Bit flags carried by <see cref="SessionFlowPacket"/> and by each roster entry.
    /// </summary>
    [Flags]
    public enum SessionFlowFlags : byte
    {
        /// <summary>No flags.</summary>
        None = 0,

        /// <summary>Presence / roster entry: this player is ready in the waiting room.</summary>
        Ready = 1,

        /// <summary>Waiting / Start: the host is playing a new save (opening together).</summary>
        NewGame = 2,

        /// <summary>Roster entry: this player is the host.</summary>
        Host = 4,

        /// <summary>Every defined flag bit.</summary>
        All = Ready | NewGame | Host
    }

    /// <summary>
    /// One player shown in the waiting room roster.
    /// </summary>
    public readonly struct SessionFlowPlayer
    {
        /// <summary>Numeric peer identifier (never zero).</summary>
        public ulong PeerValue { get; }

        /// <summary>Display name shown in the waiting room.</summary>
        public string Name { get; }

        /// <summary>Roster flags (only <see cref="SessionFlowFlags.Host"/> and <see cref="SessionFlowFlags.Ready"/>).</summary>
        public SessionFlowFlags Flags { get; }

        /// <summary>Creates a roster entry.</summary>
        public SessionFlowPlayer(ulong peerValue, string? name, SessionFlowFlags flags)
        {
            PeerValue = peerValue;
            Name = name ?? string.Empty;
            Flags = flags;
        }

        /// <summary>True when this entry is the host.</summary>
        public bool IsHost => (Flags & SessionFlowFlags.Host) != 0;

        /// <summary>True when this guest reported presence/ready.</summary>
        public bool IsReady => (Flags & SessionFlowFlags.Ready) != 0;
    }

    /// <summary>
    /// Session flow packet (0x64): waiting room presence, roster snapshots and the
    /// synchronised start signal. Wire format after the 12-byte header:
    ///   byte Kind, byte Flags, ulong PeerValue, uint Revision, uint StartAtMs,
    ///   string Name, string Scene, byte PlayerCount,
    ///   PlayerCount * (ulong PeerValue, byte Flags, string Name).
    /// </summary>
    public struct SessionFlowPacket : IPacket
    {
        /// <summary>Maximum roster entries carried by a waiting room snapshot (host included).</summary>
        public const int MaxPlayers = 8;

        /// <summary>Maximum character length of a player name.</summary>
        public const int MaxNameLength = 48;

        /// <summary>Maximum UTF-8 byte length of a player name.</summary>
        public const int MaxNameBytes = 128;

        /// <summary>Maximum character length of a scene name (new-game opening).</summary>
        public const int MaxSceneNameLength = 64;

        /// <summary>Maximum UTF-8 byte length of a scene name.</summary>
        public const int MaxSceneNameBytes = 128;

        /// <summary>
        /// Upper bound for the serialized packet, used to rent a pooled send buffer.
        /// Worst case: 30 fixed bytes + name (2 + 128) + scene (2 + 128) + count (1) +
        /// 8 entries * (8 + 1 + 2 + 128) = 1403 bytes.
        /// </summary>
        public const int MaxWireSize = 1440;

        /// <summary>Wire packet header (12 bytes).</summary>
        public PacketHeader Header;

        /// <summary>Kind of session flow message.</summary>
        public SessionFlowKind Kind;

        /// <summary>Top-level flags (see <see cref="SessionFlowFlags"/>).</summary>
        public SessionFlowFlags Flags;

        /// <summary>Sender's numeric peer identifier (host peer for Waiting/Start).</summary>
        public ulong PeerValue;

        /// <summary>Host-side flow revision, monotonically increasing within one session.</summary>
        public uint Revision;

        /// <summary>Host <see cref="SilksongCoop.Core.Networking.NetworkClock"/> milliseconds when the gate lifts.</summary>
        public uint StartAtMs;

        /// <summary>Display name of the sender/host.</summary>
        public string Name;

        /// <summary>Opening scene name when <see cref="SessionFlowFlags.NewGame"/> is set; otherwise empty.</summary>
        public string Scene;

        /// <summary>Number of valid roster entries in <see cref="Players"/> (Waiting only).</summary>
        public byte PlayerCount;

        /// <summary>Roster entries (Waiting only).</summary>
        public SessionFlowPlayer[]? Players;

        /// <summary>True when the <see cref="SessionFlowFlags.NewGame"/> flag is set.</summary>
        public bool IsNewGame => (Flags & SessionFlowFlags.NewGame) != 0;

        /// <summary>True when the <see cref="SessionFlowFlags.Ready"/> flag is set.</summary>
        public bool IsReady => (Flags & SessionFlowFlags.Ready) != 0;

        /// <inheritdoc />
        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteByte((byte)Kind);
            writer.WriteByte((byte)Flags);
            writer.WriteUInt64(PeerValue);
            writer.WriteUInt32(Revision);
            writer.WriteUInt32(StartAtMs);
            writer.WriteString(Name ?? string.Empty);
            writer.WriteString(Scene ?? string.Empty);

            var players = Players ?? Array.Empty<SessionFlowPlayer>();
            int count = Math.Max(0, Math.Min(Math.Min((int)PlayerCount, MaxPlayers), players.Length));
            writer.WriteByte((byte)count);
            for (int i = 0; i < count; i++)
            {
                var entry = players[i];
                writer.WriteUInt64(entry.PeerValue);
                writer.WriteByte((byte)entry.Flags);
                writer.WriteString(entry.Name ?? string.Empty);
            }
        }

        /// <summary>
        /// Deserializes a session flow packet. Throws <see cref="FormatException"/> for an
        /// impossible roster count and lets <see cref="PacketReader"/> throw on underflow.
        /// </summary>
        public static SessionFlowPacket Deserialize(ref PacketReader reader)
        {
            var header = reader.ReadHeader();
            byte kind = reader.ReadByte();
            byte flags = reader.ReadByte();
            ulong peerValue = reader.ReadUInt64();
            uint revision = reader.ReadUInt32();
            uint startAtMs = reader.ReadUInt32();
            string name = reader.ReadString() ?? string.Empty;
            string scene = reader.ReadString() ?? string.Empty;
            int count = reader.ReadByte();
            if (count > MaxPlayers)
                throw new FormatException($"Session flow roster count {count} exceeds maximum {MaxPlayers}.");

            var players = count == 0 ? Array.Empty<SessionFlowPlayer>() : new SessionFlowPlayer[count];
            for (int i = 0; i < count; i++)
            {
                ulong entryPeer = reader.ReadUInt64();
                byte entryFlags = reader.ReadByte();
                string entryName = reader.ReadString() ?? string.Empty;
                players[i] = new SessionFlowPlayer(entryPeer, entryName, (SessionFlowFlags)entryFlags);
            }

            return new SessionFlowPacket
            {
                Header = header,
                Kind = (SessionFlowKind)kind,
                Flags = (SessionFlowFlags)flags,
                PeerValue = peerValue,
                Revision = revision,
                StartAtMs = startAtMs,
                Name = name,
                Scene = scene,
                PlayerCount = (byte)count,
                Players = players
            };
        }

        /// <summary>
        /// Validates every field and kind-specific constraint of a session flow packet.
        /// </summary>
        public static bool Validate(in SessionFlowPacket packet)
        {
            if (packet.Header.PacketId != PacketType.SessionFlow) return false;
            if (packet.Kind switch
                {
                    SessionFlowKind.Waiting => false,
                    SessionFlowKind.Presence => false,
                    SessionFlowKind.Start => false,
                    SessionFlowKind.Entered => false,
                    _ => true
                }) return false;

            if ((packet.Flags & ~SessionFlowFlags.All) != 0) return false;
            if (packet.PeerValue == 0) return false;
            if (!IsValidName(packet.Name)) return false;
            if (!IsValidScene(packet.Scene)) return false;

            bool hasPlayers = packet.Players != null && packet.Players.Length > 0;
            switch (packet.Kind)
            {
                case SessionFlowKind.Waiting:
                    if ((packet.Flags & ~SessionFlowFlags.NewGame) != 0) return false;
                    if (packet.Revision == 0) return false;
                    if (packet.PlayerCount < 1 || packet.PlayerCount > MaxPlayers) return false;
                    if (packet.Players == null || packet.Players.Length != packet.PlayerCount) return false;
                    if (packet.IsNewGame && string.IsNullOrEmpty(packet.Scene)) return false;

                    bool seenHost = false;
                    var seenPeers = new System.Collections.Generic.HashSet<ulong>();
                    for (int i = 0; i < packet.PlayerCount; i++)
                    {
                        var entry = packet.Players[i];
                        if (entry.PeerValue == 0) return false;
                        if ((entry.Flags & ~(SessionFlowFlags.Host | SessionFlowFlags.Ready)) != 0) return false;
                        if (!IsValidName(entry.Name)) return false;
                        if (!seenPeers.Add(entry.PeerValue)) return false;
                        if (entry.IsHost)
                        {
                            if (seenHost) return false;
                            seenHost = true;
                        }
                    }
                    return seenHost;

                case SessionFlowKind.Start:
                    if ((packet.Flags & ~SessionFlowFlags.NewGame) != 0) return false;
                    if (packet.Revision == 0) return false;
                    if (packet.PlayerCount != 0 || hasPlayers) return false;
                    if (packet.IsNewGame && string.IsNullOrEmpty(packet.Scene)) return false;
                    return true;

                case SessionFlowKind.Presence:
                    if ((packet.Flags & ~SessionFlowFlags.Ready) != 0) return false;
                    if (packet.PlayerCount != 0 || hasPlayers) return false;
                    return string.IsNullOrEmpty(packet.Scene);

                case SessionFlowKind.Entered:
                    if (packet.Flags != SessionFlowFlags.None) return false;
                    if (packet.PlayerCount != 0 || hasPlayers) return false;
                    return string.IsNullOrEmpty(packet.Scene) && packet.StartAtMs == 0;

                default:
                    return false;
            }
        }

        /// <summary>
        /// True when <paramref name="name"/> is a non-blank display name within the wire
        /// bounds and without control characters.
        /// </summary>
        public static bool IsValidName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            if (name!.Length > MaxNameLength) return false;
            if (Encoding.UTF8.GetByteCount(name) > MaxNameBytes) return false;
            for (int i = 0; i < name.Length; i++)
            {
                if (char.IsControl(name[i])) return false;
            }
            return true;
        }

        /// <summary>
        /// True when <paramref name="scene"/> is empty or a bounded scene identifier
        /// (letters, digits, underscore and hyphen only).
        /// </summary>
        public static bool IsValidScene(string? scene)
        {
            if (string.IsNullOrEmpty(scene)) return true;
            if (scene!.Length > MaxSceneNameLength) return false;
            if (Encoding.UTF8.GetByteCount(scene) > MaxSceneNameBytes) return false;
            for (int i = 0; i < scene.Length; i++)
            {
                char c = scene[i];
                if (!(char.IsLetterOrDigit(c) || c == '_' || c == '-')) return false;
            }
            return true;
        }

        /// <summary>
        /// Returns <paramref name="name"/> cleaned to a valid display name: trimmed, control
        /// characters removed, bounded in length/bytes, or <paramref name="fallback"/> when blank.
        /// </summary>
        public static string SanitizeName(string? name, string fallback)
        {
            if (string.IsNullOrWhiteSpace(name)) return fallback;
            var builder = new StringBuilder(Math.Min(name!.Length, MaxNameLength));
            int byteBudget = MaxNameBytes;
            for (int i = 0; i < name.Length && builder.Length < MaxNameLength; i++)
            {
                char c = name[i];
                if (char.IsControl(c)) continue;
                int charBytes = Encoding.UTF8.GetByteCount(new[] { c });
                if (charBytes > byteBudget) break;
                byteBudget -= charBytes;
                builder.Append(c);
            }
            string cleaned = builder.ToString().Trim();
            return cleaned.Length == 0 ? fallback : cleaned;
        }

        /// <summary>
        /// Returns <paramref name="scene"/> when it is a valid scene identifier, otherwise empty.
        /// </summary>
        public static string SanitizeScene(string? scene) =>
            IsValidScene(scene) ? (scene ?? string.Empty) : string.Empty;
    }
}
