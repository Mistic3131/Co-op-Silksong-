using System;
using System.Text;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// Boss co-op coordination packet (0x62). Additive packet with three kinds:
    /// <list type="bullet">
    /// <item><see cref="KindPresence"/> (guest → host): the guest's current scene, whether its hero is inside the
    /// arena trigger of the boss fight it reports, whether it is holding a fight start, and which boss key.</item>
    /// <item><see cref="KindGo"/> (host → all): synchronized fight start for one boss: agreed player count and
    /// boss health percent, plus the arena's BattleScene key when the fight is a BattleScene.</item>
    /// <item><see cref="KindState"/> (host → all): fight lifecycle transition (started / won / lost).</item>
    /// </list>
    /// </summary>
    public struct BossCoopPacket : IPacket
    {
        public const byte KindPresence = 1;
        public const byte KindGo = 2;
        public const byte KindState = 3;

        /// <summary>Presence flag: the sender's hero is inside the reported boss arena.</summary>
        public const byte PresenceFlagInArena = 0x01;

        /// <summary>Presence flag: the sender is holding a fight start (waiting for everyone).</summary>
        public const byte PresenceFlagHolding = 0x02;

        /// <summary>State flag: the fight has started.</summary>
        public const byte StateFlagStarted = 0x01;

        /// <summary>State flag: the fight was won.</summary>
        public const byte StateFlagWon = 0x02;

        /// <summary>State flag: the fight was lost (team wipe).</summary>
        public const byte StateFlagLost = 0x04;

        public const byte AllStateFlags = StateFlagStarted | StateFlagWon | StateFlagLost;
        public const byte AllPresenceFlags = PresenceFlagInArena | PresenceFlagHolding;

        public const int MaxSceneNameLength = 128;
        public const int MaxSceneNameBytes = 200;
        public const int MaxBossKeyLength = 64;
        public const int MaxPlayers = 16;
        public const int MaxWave = 10000;
        public const int MaxEncodedBytes = 512;

        public PacketHeader Header;

        /// <summary>One of <see cref="KindPresence"/>, <see cref="KindGo"/>, <see cref="KindState"/>.</summary>
        public byte Kind;

        /// <summary>Kind-specific flags (presence flags or state flags).</summary>
        public byte Flags;

        /// <summary>Total connected players including the host (1..<see cref="MaxPlayers"/>).</summary>
        public ushort PlayerCount;

        /// <summary>Boss health percent chosen by the host for this fight (<see cref="KindGo"/>).</summary>
        public ushort HpPercent;

        /// <summary>Arena BattleScene world key (0 when the fight is not a BattleScene).</summary>
        public ulong BattleKey;

        /// <summary>Wave index for wave arenas, -1 when not applicable.</summary>
        public int Wave;

        /// <summary>Scene name of the room the sender is in / the fight belongs to.</summary>
        public string SceneName;

        /// <summary>Stable catalog key of the boss (e.g. <c>mossMother</c>).</summary>
        public string BossKey;

        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteByte(Kind);
            writer.WriteByte(Flags);
            writer.WriteUInt16(PlayerCount);
            writer.WriteUInt16(HpPercent);
            writer.WriteUInt64(BattleKey);
            writer.WriteInt32(Wave);
            writer.WriteString(SceneName ?? string.Empty);
            writer.WriteString(BossKey ?? string.Empty);
        }

        public static BossCoopPacket Deserialize(ref PacketReader reader)
        {
            var header = reader.ReadHeader();
            byte kind = reader.ReadByte();
            byte flags = reader.ReadByte();
            ushort playerCount = reader.ReadUInt16();
            ushort hpPercent = reader.ReadUInt16();
            ulong battleKey = reader.ReadUInt64();
            int wave = reader.ReadInt32();
            string sceneName = reader.ReadString() ?? string.Empty;
            string bossKey = reader.ReadString() ?? string.Empty;
            return new BossCoopPacket
            {
                Header = header,
                Kind = kind,
                Flags = flags,
                PlayerCount = playerCount,
                HpPercent = hpPercent,
                BattleKey = battleKey,
                Wave = wave,
                SceneName = sceneName,
                BossKey = bossKey
            };
        }

        /// <summary>Creates a presence report (guest → host).</summary>
        public static BossCoopPacket Presence(string sceneName, string? bossKey, bool inArena, bool holding, int playerCount, ulong battleKey = 0)
        {
            byte flags = 0;
            if (inArena) flags |= PresenceFlagInArena;
            if (holding) flags |= PresenceFlagHolding;
            return new BossCoopPacket
            {
                Kind = KindPresence,
                Flags = flags,
                PlayerCount = ClampPlayers(playerCount),
                HpPercent = (ushort)BossScalingPercentDefault,
                BattleKey = battleKey,
                Wave = -1,
                SceneName = sceneName ?? string.Empty,
                BossKey = bossKey ?? string.Empty
            };
        }

        /// <summary>Creates a synchronized fight start chosen by the host.</summary>
        public static BossCoopPacket Go(string sceneName, string bossKey, int playerCount, int hpPercent, ulong battleKey = 0, int wave = -1)
        {
            return new BossCoopPacket
            {
                Kind = KindGo,
                Flags = 0,
                PlayerCount = ClampPlayers(playerCount),
                HpPercent = (ushort)ClampPercent(hpPercent),
                BattleKey = battleKey,
                Wave = wave < -1 ? -1 : Math.Min(wave, MaxWave),
                SceneName = sceneName ?? string.Empty,
                BossKey = bossKey ?? string.Empty
            };
        }

        /// <summary>Creates a fight lifecycle transition (started / won / lost).</summary>
        public static BossCoopPacket State(string sceneName, string bossKey, byte stateFlag, ulong battleKey = 0, int wave = -1)
        {
            return new BossCoopPacket
            {
                Kind = KindState,
                Flags = (byte)(stateFlag & AllStateFlags),
                PlayerCount = 1,
                HpPercent = (ushort)BossScalingPercentDefault,
                BattleKey = battleKey,
                Wave = wave < -1 ? -1 : Math.Min(wave, MaxWave),
                SceneName = sceneName ?? string.Empty,
                BossKey = bossKey ?? string.Empty
            };
        }

        private const int BossScalingPercentDefault = 100;

        private static ushort ClampPlayers(int players)
        {
            if (players < 1) return 1;
            if (players > MaxPlayers) return MaxPlayers;
            return (ushort)players;
        }

        private static int ClampPercent(int percent)
        {
            if (percent < 10) return 10;
            if (percent > 1000) return 1000;
            return percent;
        }

        /// <summary>
        /// Validates a <see cref="BossCoopPacket"/> before it is applied. Rejects unknown kinds, bad flags,
        /// out-of-range counters, overlong scene/boss strings and a missing boss key where one is required.
        /// </summary>
        public static bool Validate(BossCoopPacket packet)
        {
            if (packet.Kind != KindPresence && packet.Kind != KindGo && packet.Kind != KindState) return false;
            if (packet.PlayerCount < 1 || packet.PlayerCount > MaxPlayers) return false;
            if (packet.Wave < -1 || packet.Wave > MaxWave) return false;
            if (!IsValidString(packet.SceneName, MaxSceneNameLength, MaxSceneNameBytes)) return false;
            if (packet.BossKey != null && packet.BossKey.Length > MaxBossKeyLength) return false;

            switch (packet.Kind)
            {
                case KindPresence:
                    if ((packet.Flags & ~AllPresenceFlags) != 0) return false;
                    if (string.IsNullOrEmpty(packet.SceneName)) return false;
                    if (!string.IsNullOrEmpty(packet.BossKey) && !IsValidBossKey(packet.BossKey)) return false;
                    break;

                case KindGo:
                    if (packet.Flags != 0) return false;
                    if (packet.HpPercent < 10 || packet.HpPercent > 1000) return false;
                    if (string.IsNullOrEmpty(packet.SceneName)) return false;
                    if (!IsValidBossKey(packet.BossKey)) return false;
                    break;

                case KindState:
                    if (packet.Flags == 0 || (packet.Flags & ~AllStateFlags) != 0) return false;
                    if (string.IsNullOrEmpty(packet.SceneName)) return false;
                    if (!IsValidBossKey(packet.BossKey)) return false;
                    break;
            }

            return true;
        }

        private static bool IsValidString(string? value, int maxLength, int maxBytes)
        {
            if (value == null || value.Length > maxLength) return false;
            return Encoding.UTF8.GetByteCount(value) <= maxBytes;
        }

        private static bool IsValidBossKey(string? value)
        {
            if (string.IsNullOrEmpty(value) || value!.Length > MaxBossKeyLength) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (char.IsControl(c)) return false;
            }
            return true;
        }
    }
}
