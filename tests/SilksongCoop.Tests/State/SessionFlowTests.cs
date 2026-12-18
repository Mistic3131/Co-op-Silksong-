using System;
using System.Collections.Generic;
using System.Text;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using Xunit;

namespace SilksongCoop.Tests.State
{
    /// <summary>
    /// Unit tests for the Waiting Room / synchronised start packet (0x64) and the pure
    /// session flow state machine (host waiting room, guest start scheduling, late joiners).
    /// </summary>
    public class SessionFlowTests
    {
        private static PacketHeader Header(uint timestamp = 1234) =>
            new PacketHeader(PacketType.SessionFlow, NetworkChannels.World, 0, timestamp);

        private static SessionFlowPacket ValidWaiting(byte revision = 1)
        {
            return new SessionFlowPacket
            {
                Header = Header(),
                Kind = SessionFlowKind.Waiting,
                Flags = SessionFlowFlags.None,
                PeerValue = 1,
                Revision = revision,
                StartAtMs = 0,
                Name = "Host",
                Scene = string.Empty,
                PlayerCount = 2,
                Players = new[]
                {
                    new SessionFlowPlayer(1, "Host", SessionFlowFlags.Host | SessionFlowFlags.Ready),
                    new SessionFlowPlayer(2, "Client", SessionFlowFlags.Ready)
                }
            };
        }

        private static SessionFlowPacket ValidStart(bool newGame = false)
        {
            return new SessionFlowPacket
            {
                Header = Header(1000),
                Kind = SessionFlowKind.Start,
                Flags = newGame ? SessionFlowFlags.NewGame : SessionFlowFlags.None,
                PeerValue = 1,
                Revision = 2,
                StartAtMs = 1500,
                Name = "Host",
                Scene = newGame ? "Opening_Sequence" : string.Empty,
                PlayerCount = 0,
                Players = null
            };
        }

        private static byte[] Serialize(SessionFlowPacket packet)
        {
            var buffer = new byte[SessionFlowPacket.MaxWireSize];
            var writer = new PacketWriter(buffer);
            packet.Serialize(ref writer);
            var result = new byte[writer.Position];
            Array.Copy(buffer, result, writer.Position);
            return result;
        }

        private static SessionFlowPacket Deserialize(byte[] bytes, out int remaining)
        {
            var reader = new PacketReader(bytes);
            var packet = SessionFlowPacket.Deserialize(ref reader);
            remaining = reader.Remaining;
            return packet;
        }

        // ── Packet round-trips and validation ────────────────────────────────

        [Fact]
        public void WaitingPacket_RoundTrips_WithRoster()
        {
            var original = ValidWaiting();
            var bytes = Serialize(original);
            var decoded = Deserialize(bytes, out int remaining);

            Assert.Equal(0, remaining);
            Assert.True(SessionFlowPacket.Validate(in decoded));
            Assert.Equal(SessionFlowKind.Waiting, decoded.Kind);
            Assert.Equal(1u, decoded.Revision);
            Assert.Equal((byte)2, decoded.PlayerCount);
            Assert.Equal("Host", decoded.Name);
            Assert.NotNull(decoded.Players);
            Assert.Equal(2, decoded.Players!.Length);
            Assert.Equal("Host", decoded.Players[0].Name);
            Assert.True(decoded.Players[0].IsHost);
            Assert.Equal("Client", decoded.Players[1].Name);
            Assert.True(decoded.Players[1].IsReady);
            Assert.True(bytes.Length <= SessionFlowPacket.MaxWireSize);
        }

        [Fact]
        public void StartPacket_RoundTrips_WithNewGameFlag()
        {
            var decoded = Deserialize(Serialize(ValidStart(newGame: true)), out int remaining);

            Assert.Equal(0, remaining);
            Assert.True(SessionFlowPacket.Validate(in decoded));
            Assert.Equal(SessionFlowKind.Start, decoded.Kind);
            Assert.True(decoded.IsNewGame);
            Assert.Equal("Opening_Sequence", decoded.Scene);
            Assert.Equal(1500u, decoded.StartAtMs);
            Assert.Equal(0, decoded.PlayerCount);
        }

        [Fact]
        public void PresenceAndEntered_RoundTrip()
        {
            var presence = new SessionFlowPacket
            {
                Header = Header(),
                Kind = SessionFlowKind.Presence,
                Flags = SessionFlowFlags.Ready,
                PeerValue = 2,
                Revision = 0,
                Name = "Client",
                Scene = string.Empty
            };
            var decodedPresence = Deserialize(Serialize(presence), out int remaining);
            Assert.Equal(0, remaining);
            Assert.True(SessionFlowPacket.Validate(in decodedPresence));
            Assert.Equal(SessionFlowKind.Presence, decodedPresence.Kind);
            Assert.True(decodedPresence.IsReady);

            var entered = new SessionFlowPacket
            {
                Header = Header(),
                Kind = SessionFlowKind.Entered,
                Flags = SessionFlowFlags.None,
                PeerValue = 2,
                Revision = 2,
                Name = "Client",
                Scene = string.Empty
            };
            var decodedEntered = Deserialize(Serialize(entered), out int remaining2);
            Assert.Equal(0, remaining2);
            Assert.True(SessionFlowPacket.Validate(in decodedEntered));
            Assert.Equal(SessionFlowKind.Entered, decodedEntered.Kind);
        }

        [Fact]
        public void Validate_RejectsMalformedPackets()
        {
            Assert.False(SessionFlowPacket.Validate(default));

            var wrongType = ValidWaiting();
            wrongType.Header = new PacketHeader(PacketType.BossCoop, NetworkChannels.World, 0, 1);
            Assert.False(SessionFlowPacket.Validate(in wrongType));

            var badKind = ValidWaiting();
            badKind.Kind = (SessionFlowKind)9;
            Assert.False(SessionFlowPacket.Validate(in badKind));

            var badFlags = ValidWaiting();
            badFlags.Flags = SessionFlowFlags.Host;
            Assert.False(SessionFlowPacket.Validate(in badFlags));

            var noPlayers = ValidWaiting();
            noPlayers.Players = Array.Empty<SessionFlowPlayer>();
            noPlayers.PlayerCount = 0;
            Assert.False(SessionFlowPacket.Validate(in noPlayers));

            var missingHost = ValidWaiting();
            missingHost.Players![0] = new SessionFlowPlayer(1, "Host", SessionFlowFlags.Ready);
            Assert.False(SessionFlowPacket.Validate(in missingHost));

            var duplicatePeer = ValidWaiting();
            duplicatePeer.Players![1] = new SessionFlowPlayer(1, "Client", SessionFlowFlags.Ready);
            Assert.False(SessionFlowPacket.Validate(in duplicatePeer));

            var badName = ValidWaiting();
            badName.Players![1] = new SessionFlowPlayer(2, "Cli\nent", SessionFlowFlags.Ready);
            Assert.False(SessionFlowPacket.Validate(in badName));

            var emptyName = ValidWaiting();
            emptyName.Name = "   ";
            Assert.False(SessionFlowPacket.Validate(in emptyName));

            var zeroPeer = ValidWaiting();
            zeroPeer.PeerValue = 0;
            Assert.False(SessionFlowPacket.Validate(in zeroPeer));

            var zeroRevision = ValidWaiting(revision: 0);
            Assert.False(SessionFlowPacket.Validate(in zeroRevision));

            var newGameNoScene = ValidWaiting();
            newGameNoScene.Flags = SessionFlowFlags.NewGame;
            Assert.False(SessionFlowPacket.Validate(in newGameNoScene));

            var badScene = ValidWaiting();
            badScene.Flags = SessionFlowFlags.NewGame;
            badScene.Scene = "Opening Sequence";
            Assert.False(SessionFlowPacket.Validate(in badScene));

            var startWithPlayers = ValidStart();
            startWithPlayers.PlayerCount = 1;
            startWithPlayers.Players = new[] { new SessionFlowPlayer(1, "Host", SessionFlowFlags.Host) };
            Assert.False(SessionFlowPacket.Validate(in startWithPlayers));

            var presenceBadFlag = new SessionFlowPacket
            {
                Header = Header(),
                Kind = SessionFlowKind.Presence,
                Flags = SessionFlowFlags.Host,
                PeerValue = 2,
                Name = "Client"
            };
            Assert.False(SessionFlowPacket.Validate(in presenceBadFlag));

            var enteredWithStartTime = new SessionFlowPacket
            {
                Header = Header(),
                Kind = SessionFlowKind.Entered,
                Flags = SessionFlowFlags.None,
                PeerValue = 2,
                Revision = 1,
                StartAtMs = 5,
                Name = "Client"
            };
            Assert.False(SessionFlowPacket.Validate(in enteredWithStartTime));
        }

        [Fact]
        public void Deserialize_RejectsOversizedRosterCount()
        {
            var buffer = new byte[64];
            var writer = new PacketWriter(buffer);
            new PacketHeader(PacketType.SessionFlow, NetworkChannels.World, 0, 1).WriteTo(buffer);
            writer = new PacketWriter(buffer);
            writer.WriteHeader(Header());
            writer.WriteByte((byte)SessionFlowKind.Waiting);
            writer.WriteByte(0);
            writer.WriteUInt64(1);
            writer.WriteUInt32(1);
            writer.WriteUInt32(0);
            writer.WriteString("Host");
            writer.WriteString(string.Empty);
            writer.WriteByte(SessionFlowPacket.MaxPlayers + 1);

            var bytes = new byte[writer.Position];
            Array.Copy(buffer, bytes, writer.Position);
            Assert.Throws<FormatException>(() => Deserialize(bytes, out _));
        }

        [Fact]
        public void SanitizeName_BoundsAndStripsControlCharacters()
        {
            Assert.Equal("Fallback", SessionFlowPacket.SanitizeName("  ", "Fallback"));
            Assert.Equal("Client", SessionFlowPacket.SanitizeName("Cli\nent", "Fallback"));
            string longName = new string('A', 100);
            Assert.Equal(SessionFlowPacket.MaxNameLength, SessionFlowPacket.SanitizeName(longName, "x").Length);
            string cyrillic = new string('Ж', 100);
            string cleaned = SessionFlowPacket.SanitizeName(cyrillic, "x");
            Assert.True(Encoding.UTF8.GetByteCount(cleaned) <= SessionFlowPacket.MaxNameBytes);
            Assert.False(SessionFlowPacket.IsValidName(new string('A', 90)));
        }

        // ── Start moment computation ─────────────────────────────────────────

        [Fact]
        public void ComputeStartRemaining_HandlesFuturePastWrapAndClamp()
        {
            Assert.Equal(100, SessionFlowState.ComputeStartRemainingMs(1000, 900));
            Assert.Equal(0, SessionFlowState.ComputeStartRemainingMs(900, 1000));
            Assert.Equal(0, SessionFlowState.ComputeStartRemainingMs(900, 900));

            uint ts = uint.MaxValue - 10;
            uint start = unchecked(ts + 300);
            Assert.Equal(300, SessionFlowState.ComputeStartRemainingMs(start, ts));

            Assert.Equal(SessionFlowState.MaxStartLeadMs,
                SessionFlowState.ComputeStartRemainingMs(unchecked(ts + 30000), ts));
        }

        // ── Host state machine ───────────────────────────────────────────────

        [Fact]
        public void Host_RosterPresence_GateAndStartAtDeadline()
        {
            var host = new SessionFlowState();
            host.BeginHost(1, "Host");
            Assert.True(host.IsHost);
            Assert.Equal(SessionFlowPhase.Waiting, host.Phase);
            Assert.Single(host.Roster);
            Assert.True(host.Roster[0].IsHost);
            Assert.True(host.Roster[0].IsLocal);

            var peers = new List<NetworkPeerId> { new NetworkPeerId(2, "Client") };
            Assert.True(host.ObservePeers(peers, 1, "Host"));
            Assert.Equal(2, host.Roster.Count);
            Assert.False(host.Roster[1].IsReady);

            Assert.True(host.HandlePresence(2, "Client", true));
            Assert.True(host.Roster[1].IsReady);
            Assert.False(host.HandlePresence(2, "Client", true));

            var waiting = host.BuildWaitingPacket();
            waiting.Header = Header();
            Assert.True(SessionFlowPacket.Validate(in waiting));
            Assert.Equal((byte)2, waiting.PlayerCount);
            Assert.True(waiting.Players![0].IsHost);
            Assert.True(waiting.Players[1].IsReady);
            Assert.Equal(3u, waiting.Revision);

            // Lone host is never gated; with a guest the waiting room holds both.
            Assert.False(host.ShouldShowOverlay(true, 0, 0));
            Assert.False(host.IsGateDown(0, 0));
            Assert.True(host.ShouldShowOverlay(true, 0, 1));
            Assert.True(host.IsGateDown(0, 1));

            Assert.True(host.TryPressStart(hostNowMs: 1000, localNowMs: 5000, leadMs: 500, newGame: false, targetScene: null));
            Assert.Equal(SessionFlowPhase.Starting, host.Phase);
            Assert.Equal(1500u, host.StartAtHostMs);
            Assert.Equal(5500, host.GateLiftAtLocalMs);
            Assert.Equal(4u, host.Revision);
            Assert.True(host.IsGateDown(5499, 1));
            Assert.False(host.IsGateDown(5500, 1));
            Assert.False(host.ShouldShowOverlay(true, 5500, 1));

            Assert.False(host.Advance(5499));
            Assert.Equal(SessionFlowPhase.Starting, host.Phase);
            Assert.True(host.Advance(5500));
            Assert.Equal(SessionFlowPhase.Started, host.Phase);
            Assert.False(host.IsGateDown(5500, 1));
            Assert.False(host.TryPressStart(6000, 6000, 500, false, null));

            var start = host.BuildStartPacket();
            start.Header = Header(6000);
            Assert.True(SessionFlowPacket.Validate(in start));
            Assert.Equal(SessionFlowKind.Start, start.Kind);
            Assert.Equal(1500u, start.StartAtMs);
            Assert.Equal(4u, start.Revision);
        }

        [Fact]
        public void HostAlone_NoGateOrOverlay_CanStartImmediately()
        {
            var host = new SessionFlowState();
            host.BeginHost(1, "Host");
            host.ObservePeers(Array.Empty<NetworkPeerId>(), 1, "Host");

            Assert.False(host.ShouldShowOverlay(true, 0, 0));
            Assert.False(host.IsGateDown(0, 0));
            Assert.False(host.ShouldShowOverlay(false, 0, 1));

            Assert.True(host.TryPressStart(100, 0, 0, false, null));
            Assert.Equal(SessionFlowPhase.Started, host.Phase);
            Assert.False(host.IsGateDown(0, 0));
            Assert.False(host.ShouldShowOverlay(true, 0, 0));
            Assert.False(host.TryPressStart(100, 0, 500, false, null));
        }

        [Fact]
        public void Host_NewGameFlag_TravelsInWaitingAndStart()
        {
            var host = new SessionFlowState();
            host.BeginHost(1, "Host");
            host.ObservePeers(new List<NetworkPeerId> { new NetworkPeerId(2, "Client") }, 1, "Host");

            Assert.True(host.SetNewGame(true, "Opening_Sequence"));
            uint revisionAfterFlag = host.Revision;
            Assert.True(host.NewGame);
            Assert.Equal("Opening_Sequence", host.TargetScene);
            Assert.False(host.SetNewGame(true, "Opening_Sequence"));

            var waiting = host.BuildWaitingPacket();
            waiting.Header = Header();
            Assert.True(waiting.IsNewGame);
            Assert.Equal("Opening_Sequence", waiting.Scene);
            Assert.True(SessionFlowPacket.Validate(in waiting));

            Assert.True(host.TryPressStart(1000, 1000, 500, true, "Opening_Sequence"));
            Assert.Equal(revisionAfterFlag + 1, host.Revision);
            var start = host.BuildStartPacket();
            start.Header = Header(1000);
            Assert.True(start.IsNewGame);
            Assert.Equal("Opening_Sequence", start.Scene);
            Assert.True(SessionFlowPacket.Validate(in start));

            // Leaving the opening clears the flag for later late joiners.
            Assert.True(host.SetNewGame(false, null));
            host.Advance(1500);
            var lateStart = host.BuildStartPacket();
            lateStart.Header = Header(9000);
            Assert.False(lateStart.IsNewGame);
            Assert.Equal(string.Empty, lateStart.Scene);
            Assert.True(SessionFlowPacket.Validate(in lateStart));
        }

        // ── Guest state machine ──────────────────────────────────────────────

        [Fact]
        public void Guest_WaitsForHost_ThenLiftsAtScheduledMoment()
        {
            var host = new SessionFlowState();
            host.BeginHost(1, "Host");
            host.ObservePeers(new List<NetworkPeerId> { new NetworkPeerId(2, "Client") }, 1, "Host");
            host.HandlePresence(2, "Client", true);

            var guest = new SessionFlowState();
            guest.BeginGuest(2, "Client");
            Assert.Equal(SessionFlowPhase.Inactive, guest.Phase);
            Assert.False(guest.ShouldShowOverlay(true, 0, 1));
            Assert.False(guest.IsGateDown(0, 1));

            var waiting = host.BuildWaitingPacket();
            waiting.Header = Header();
            Assert.True(guest.ApplyWaiting(in waiting, 1000));
            Assert.Equal(SessionFlowPhase.Waiting, guest.Phase);
            Assert.Equal(2, guest.Roster.Count);
            Assert.True(guest.Roster[1].IsLocal);
            Assert.True(guest.Roster[1].IsReady);
            Assert.True(guest.ShouldShowOverlay(true, 1000, 1));
            Assert.True(guest.IsGateDown(1000, 1));

            host.TryPressStart(1000, 1000, 500, false, null);
            var start = host.BuildStartPacket();
            start.Header = Header(1000);

            var outcome = guest.ApplyStart(in start, 1000, localNowMs: 2000);
            Assert.Equal(SessionFlowStartOutcome.Scheduled, outcome);
            Assert.Equal(SessionFlowPhase.Starting, guest.Phase);
            Assert.Equal(2500, guest.GateLiftAtLocalMs);
            Assert.True(guest.IsGateDown(2400, 1));
            Assert.False(guest.ShouldShowOverlay(true, 2500, 1));

            Assert.False(guest.Advance(2499));
            Assert.True(guest.Advance(2500));
            Assert.Equal(SessionFlowPhase.Started, guest.Phase);
            Assert.False(guest.IsGateDown(2500, 1));
            Assert.False(guest.ShouldShowOverlay(true, 2500, 1));
        }

        [Fact]
        public void Guest_LateJoinAfterStart_EntersImmediately()
        {
            var guest = new SessionFlowState();
            guest.BeginGuest(2, "Client");

            var start = ValidStart();
            start.Header = Header(9000); // sent long after StartAtMs = 1500
            var outcome = guest.ApplyStart(in start, 9000, localNowMs: 500);

            Assert.Equal(SessionFlowStartOutcome.StartedNow, outcome);
            Assert.Equal(SessionFlowPhase.Started, guest.Phase);
            Assert.False(guest.IsGateDown(500, 1));
            Assert.False(guest.ShouldShowOverlay(true, 500, 1));
        }

        [Fact]
        public void Guest_IgnoresStaleWaiting_AndDuplicateStart()
        {
            var guest = new SessionFlowState();
            guest.BeginGuest(2, "Client");

            var waiting = ValidWaiting(revision: 5);
            waiting.Header = Header();
            Assert.True(guest.ApplyWaiting(in waiting, 100));
            Assert.Equal(5u, guest.Revision);

            var older = ValidWaiting(revision: 4);
            older.Header = Header();
            Assert.False(guest.ApplyWaiting(in older, 100));

            var start = ValidStart();
            start.Revision = 6;
            start.Header = Header(1500);
            Assert.Equal(SessionFlowStartOutcome.StartedNow, guest.ApplyStart(in start, 1500, 1500));

            // A late Waiting snapshot must not pull the guest back into the waiting room.
            Assert.False(guest.ApplyWaiting(in waiting, 2000));
            Assert.Equal(SessionFlowPhase.Started, guest.Phase);

            // Leaving the opening updates the flag on a repeat Start, never the phase.
            var repeat = ValidStart(newGame: true);
            repeat.Revision = 7;
            repeat.Header = Header(5000);
            Assert.Equal(SessionFlowStartOutcome.Ignored, guest.ApplyStart(in repeat, 5000, 5100));
            Assert.Equal(SessionFlowPhase.Started, guest.Phase);
            Assert.True(guest.NewGame);
            Assert.Equal("Opening_Sequence", guest.TargetScene);
        }

        [Fact]
        public void Guest_Reconnect_ResetsAndEntersImmediately()
        {
            var guest = new SessionFlowState();
            guest.BeginGuest(2, "Client");
            var waiting = ValidWaiting();
            waiting.Header = Header();
            guest.ApplyWaiting(in waiting, 100);
            var waitingStart = ValidStart();
            guest.ApplyStart(in waitingStart, 1000, 2000);
            guest.Advance(2500);
            Assert.Equal(SessionFlowPhase.Started, guest.Phase);

            guest.Reset();
            guest.BeginGuest(2, "Client");
            Assert.Equal(SessionFlowPhase.Inactive, guest.Phase);

            var start = ValidStart();
            start.Header = Header(6000);
            // Reconnect: the host resends Start with the old moment, already passed.
            Assert.Equal(SessionFlowStartOutcome.StartedNow, guest.ApplyStart(in start, 6000, 5000));
            Assert.Equal(SessionFlowPhase.Started, guest.Phase);
            Assert.False(guest.IsGateDown(5000, 1));
        }

        [Fact]
        public void Guest_NewGameWaitingSnapshot_FlagsOpening()
        {
            var host = new SessionFlowState();
            host.BeginHost(1, "Host");
            host.ObservePeers(new List<NetworkPeerId> { new NetworkPeerId(2, "Client") }, 1, "Host");
            host.SetNewGame(true, "Opening_Sequence");

            var guest = new SessionFlowState();
            guest.BeginGuest(2, "Client");
            var waiting = host.BuildWaitingPacket();
            waiting.Header = Header();
            Assert.True(guest.ApplyWaiting(in waiting, 100));
            Assert.True(guest.NewGame);
            Assert.Equal("Opening_Sequence", guest.TargetScene);

            host.TryPressStart(1000, 1000, 500, true, "Opening_Sequence");
            var start = host.BuildStartPacket();
            start.Header = Header(1000);
            Assert.Equal(SessionFlowStartOutcome.Scheduled, guest.ApplyStart(in start, 1000, 1500));
            Assert.True(guest.NewGame);
            Assert.Equal("Opening_Sequence", guest.TargetScene);
        }

        [Fact]
        public void Guest_PacketBeforeFirstTick_AppliesAndKeepsIdentity()
        {
            var guest = new SessionFlowState();
            guest.EnsureGuestIdentity(2, "Client");

            var waiting = ValidWaiting();
            waiting.Header = Header();
            Assert.True(guest.ApplyWaiting(in waiting, 100));
            Assert.True(guest.Roster[1].IsLocal);

            var start = ValidStart();
            start.Header = Header(1500);
            Assert.Equal(SessionFlowStartOutcome.StartedNow, guest.ApplyStart(in start, 1500, 200));
            Assert.Equal(SessionFlowPhase.Started, guest.Phase);

            guest.EnsureGuestIdentity(2, "Client");
            Assert.Equal(SessionFlowPhase.Started, guest.Phase);
            Assert.Equal(2UL, guest.LocalPeerValue);
        }

        [Fact]
        public void Host_ObservePeers_RemovesDisconnectedGuest()
        {
            var host = new SessionFlowState();
            host.BeginHost(1, "Host");
            var peers = new List<NetworkPeerId> { new NetworkPeerId(2, "Client"), new NetworkPeerId(3, "Client 3") };
            host.ObservePeers(peers, 1, "Host");
            Assert.Equal(3, host.Roster.Count);
            host.HandlePresence(3, "Client 3", true);

            peers.RemoveAt(1);
            Assert.True(host.ObservePeers(peers, 1, "Host"));
            Assert.Equal(2, host.Roster.Count);
            Assert.Equal(2UL, host.Roster[1].PeerValue);

            // A racing presence from a peer not yet in the snapshot adds the guest back.
            Assert.True(host.HandlePresence(3, "Client 3", true));
            Assert.Equal(3, host.Roster.Count);
            Assert.True(host.Roster[2].IsReady);
        }
    }
}
