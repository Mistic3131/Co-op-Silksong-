using System;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// Kinds of permanent world-state changes that must be mirrored on both clients.
    /// </summary>
    public enum WorldEventType : byte
    {
        /// <summary>A <c>Breakable</c> wall/object was destroyed.</summary>
        BreakableBroken = 0,

        /// <summary>A <c>Gate</c> was opened.</summary>
        GateOpened = 1,

        /// <summary>A <c>BreakableInfectedVine</c> growth was shot/cut (blobs pop, effects on).</summary>
        InfectedVinePopped = 2,

        /// <summary>A cuttable <c>BreakableObject</c> (vines/foliage) was cut.</summary>
        BreakableObjectCut = 3,

        /// <summary>An <c>InfectedBurstSmall</c> sac popped.</summary>
        InfectedBurstSmallPopped = 4,

        /// <summary>An <c>InfectedBurstLarge</c> sac popped.</summary>
        InfectedBurstLargePopped = 5,

        /// <summary>A <c>Lever</c> was activated (including levers persisted via PlayerData bool).</summary>
        LeverActivated = 6,

        /// <summary>A collectable-item pickup was taken (shared inventory).</summary>
        CollectablePickupTaken = 7,

        /// <summary>A <c>PersistentPressurePlate</c> (playerDataBool variant) was activated.</summary>
        PressurePlateActivated = 8,

        /// <summary>A <c>Gate</c> was closed (Close / ForceClose).</summary>
        GateClosed = 9,

        /// <summary>A cuttable <c>GrassCut</c> patch was cut (cosmetic, not persisted).</summary>
        GrassCutDone = 10,

        /// <summary>A cuttable <c>SuspendedPlatformCut</c> (hung vine platform) was cut down.</summary>
        SuspendedPlatformCut = 11
    }

    /// <summary>
    /// Replicates a permanent world change (breakable wall / gate). The object is identified
    /// by the same stable scene-path hash used for enemies.
    /// </summary>
    public struct WorldEventPacket : IPacket
    {
        public PacketHeader Header;
        public ulong ObjectKey;
        public string OriginScene;
        public WorldEventType EventType;
        public float PositionX;
        public float PositionY;
        /// <summary>Monotonic revision of this world event, used for idempotency/ordering.</summary>
        public uint StateRevision;
        /// <summary>Steam/transport id of the peer that originated this event.</summary>
        public ulong OriginPeerId;

        /// <summary>
        /// Revision value carried by <see cref="WorldEventType.LeverActivated"/> packets that
        /// describe a one-shot lever pulse (<c>Lever.doesNotActivate</c>, e.g. Trapdoor levers)
        /// rather than a persistent activation. Cosmetic events otherwise carry 0, so the wire
        /// layout and protocol version are unchanged.
        /// </summary>
        public const uint TransientLeverRevision = 1;

        /// <summary>
        /// Scripted lever state actions carried in <see cref="StateRevision"/> of
        /// <see cref="WorldEventType.LeverActivated"/> packets. The game activates some
        /// levers from PlayMaker FSMs / UnityEvents instead of a nail hit
        /// (<c>Lever.SetActivatedInert</c>, <c>Lever.SetActivatedInertWithAnim</c> and the
        /// <c>JoinedLevers</c> group methods). They reuse the existing packet shape so the
        /// protocol version and validator stay unchanged.
        /// </summary>
        public const uint LeverInertOnRevision = 2;
        public const uint LeverInertOffRevision = 3;
        public const uint LeverInertAnimOnRevision = 4;
        public const uint LeverInertAnimOffRevision = 5;
        public const uint JoinedLeversActivateRevision = 6;
        public const uint JoinedLeversForceActivateRevision = 7;
        public const uint JoinedLeversResetRevision = 8;
        public const uint JoinedLeversForceResetRevision = 9;
        public const uint JoinedLeversPlayHitAnimRevision = 10;
        /// <summary>Lever.SetActivated(bool fromStart:false) called by script/FSM (not a nail hit).</summary>
        public const uint LeverSetActivatedRevision = 11;

        // ── Generic world-activator state actions (low byte of StateRevision) ─────────────
        // Switches, plates, trapdoors, bells and unlockables that are not Lever subclasses
        // travel as WorldEventType.LeverActivated with one of the codes below; an optional
        // argument sits in bits 8..23 (EncodeWorldActionRevision).
        public const uint UnlockableOpenRevision = 12;
        public const uint UnlockableOpenedRevision = 13;
        public const uint ActivatingBaseSetActiveRevision = 14;
        public const uint TrapdoorOpenRevision = 15;
        public const uint TrapdoorCloseRevision = 16;
        public const uint TempGateBrokenRevision = 17;
        public const uint PersistentActivatorActivateRevision = 18;
        public const uint SimpleButtonDepressedRevision = 19;
        public const uint SimpleButtonUnlockActivateRevision = 20;
        public const uint TempPressurePlatePressRevision = 21;
        public const uint TempPressurePlateRaiseRevision = 22;
        public const uint BinarySwitcherToggleRevision = 23;
        public const uint HarpoonSlideLockHeroOnRingRevision = 24;
        public const uint HarpoonSliderActivateRingRevision = 25;
        public const uint CrankPlatDoHitRevision = 26;
        public const uint CrankPlatCompleteRevision = 27;
        public const uint BellShrineGroupActivationRevision = 28;
        public const uint BellShrineGroupCompletionRevision = 29;
        public const uint BellShrineGatePlayRevision = 30;
        public const uint TrapBridgeOpenRevision = 31;
        public const uint TrapBridgeFlipReportOpenedRevision = 32;
        public const uint CogCylinderCompleteRevision = 33;
        public const uint DialDoorBridgeLeverHitRevision = 34;
        public const uint BossStatueLeverToggleRevision = 35;
        /// <summary>Highest world-action code recognised in StateRevision.</summary>
        public const uint MaxWorldActionRevision = 35;

        /// <summary>Low byte of StateRevision for LeverActivated: the lever action/revision code.</summary>
        public const uint LeverRevisionMask = 0xFF;
        /// <summary>Bits above the low byte: per-origin idempotency token of a one-shot pulse.</summary>
        public const uint LeverPulseTokenShift = 8;
        public const uint MaxLeverPulseToken = 0x00FFFFFFu;
        /// <summary>Bits 8..23 of a state action: optional argument (value, direction, flags).</summary>
        public const uint WorldActionArgShift = 8;
        public const uint WorldActionArgMask = 0xFFFFu;

        /// <summary>StateRevision of a generic world-activator action: code | arg &lt;&lt; 8.</summary>
        public static uint EncodeWorldActionRevision(uint code, uint arg = 0) =>
            (code & LeverRevisionMask) | ((arg & WorldActionArgMask) << (int)WorldActionArgShift);

        /// <summary>The optional argument of a generic world-activator action.</summary>
        public uint WorldActionArg => (StateRevision >> (int)WorldActionArgShift) & WorldActionArgMask;

        /// <summary>
        /// Builds the StateRevision of a one-shot lever pulse: the low byte stays the pulse
        /// revision (compatible with readers that only know revision 1) and the upper bits
        /// carry a per-origin token so catch-up/replay copies of the same pulse are applied once.
        /// </summary>
        public static uint EncodeLeverPulseRevision(uint token) =>
            TransientLeverRevision | ((token & MaxLeverPulseToken) << (int)LeverPulseTokenShift);

        /// <summary>The lever action/revision code (low byte of StateRevision).</summary>
        public uint LeverRevisionCode => StateRevision & LeverRevisionMask;

        /// <summary>The idempotency token of a one-shot pulse (upper bits of StateRevision).</summary>
        public uint LeverPulseToken => StateRevision >> (int)LeverPulseTokenShift;

        /// <summary>True for a one-shot lever hit that may be replayed (idempotent by token).</summary>
        public bool IsTransientLeverPulse =>
            EventType == WorldEventType.LeverActivated && LeverRevisionCode == TransientLeverRevision;

        /// <summary>True for a scripted lever / world-activator state action encoded in StateRevision.</summary>
        public bool IsLeverStateAction =>
            EventType == WorldEventType.LeverActivated &&
            LeverRevisionCode >= LeverInertOnRevision &&
            LeverRevisionCode <= MaxWorldActionRevision;

        /// <summary>
        /// True for lever events that describe a one-shot pulse or a scripted state change:
        /// they are never recorded in or deduplicated by the per-room cosmetic history.
        /// </summary>
        public bool IsNonHistoryLeverEvent => IsTransientLeverPulse || IsLeverStateAction;

        public bool TargetsScene(string activeScene) => string.Equals(OriginScene, activeScene, StringComparison.Ordinal);

        /// <summary>
        /// Serializes this packet to the specified writer.
        /// </summary>
        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteUInt64(ObjectKey);
            writer.WriteByte((byte)EventType);
            writer.WriteFloat(PositionX);
            writer.WriteFloat(PositionY);
            writer.WriteUInt32(StateRevision);
            writer.WriteUInt64(OriginPeerId);
            writer.WriteString(OriginScene);
        }

        /// <summary>
        /// Deserializes a world event packet from the specified reader.
        /// </summary>
        public static WorldEventPacket Deserialize(ref PacketReader reader)
        {
            return new WorldEventPacket
            {
                Header = reader.ReadHeader(),
                ObjectKey = reader.ReadUInt64(),
                EventType = (WorldEventType)reader.ReadByte(),
                PositionX = reader.ReadFloat(),
                PositionY = reader.ReadFloat(),
                StateRevision = reader.ReadUInt32(),
                OriginPeerId = reader.ReadUInt64(),
                OriginScene = reader.ReadString() ?? string.Empty
            };
        }
    }
}
