using System;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol.Packets;

namespace SilksongCoop.Core.State
{
    /// <summary>
    /// Defines the current death state of the local player in the co-op lifecycle.
    /// </summary>
    public enum DeathState
    {
        Alive,
        Spectating,
        RespawningAtPartner,
        TeamWipe,
        /// <summary>
        /// Downed in a Rebind cocoon: not dead yet, cannot die again, waits for a friend's Bind,
        /// a Jump-held let-go or the window's end.
        /// </summary>
        Downed
    }

    /// <summary>
    /// Coordinates the death, spectator, and revive lifecycle for co-op players.
    /// </summary>
    public interface IDeathLifecycleCoordinator
    {
        DeathState CurrentState { get; }
        bool IsPartnerAlive { get; set; }
        float RemainingSpectatorTime { get; }
        float ReviveCooldownDuration { get; set; }
        (float X, float Y) LastPartnerPosition { get; set; }
        uint CurrentEpoch { get; }
        NetworkPeerId? ReviveTargetPeer { get; }
        (float X, float Y) ReviveTargetPosition { get; }

        event Action<float, float>? OnSoloDeathSuppressed;
        event Action? OnTeamWipeTriggered;
        event Action<float, float>? OnReviveAtPartnerRequested;
        event Action<DeathLifecyclePacket>? OnOutgoingDeathPacket;

        bool OnLocalPlayerDied(float deathX, float deathY);
        void OnRemotePartnerDied(float partnerDeathX, float partnerDeathY);
        void OnRemotePartnerRevived(float partnerX, float partnerY);

        // Per-peer death state for 3+ sessions. Single-partner callers can keep using
        // the aggregate overloads above.
        void RegisterRemotePeer(NetworkPeerId peer);
        void RemoveRemotePeer(NetworkPeerId peer);
        void ClearRemotePeers();
        bool IsRemotePeerAlive(NetworkPeerId peer);
        bool TryGetRemotePeerPosition(NetworkPeerId peer, out float x, out float y);
        void UpdatePartnerPosition(NetworkPeerId peer, float x, float y);
        void SetRemotePeerInSameScene(NetworkPeerId peer, bool sameScene);
        void OnRemotePartnerDied(NetworkPeerId peer, float partnerDeathX, float partnerDeathY);
        void OnRemotePartnerRevived(NetworkPeerId peer, float partnerX, float partnerY);

        void UpdateTick(float deltaTime);
        void CompleteRevival();
        void ConfirmReviveAtPartner(float x, float y);
        void FailReviveAtPartner();
        bool TryGetReviveTarget(out NetworkPeerId? peer, out float x, out float y);
        void HandleDeathPacket(NetworkPeerId sender, DeathLifecyclePacket packet);
        void ForceBenchRespawn();
        void BeginSoloBenchRespawn();
        void ResetAfterBenchRespawn();

        // Rebind cocoon ("save a downed friend"): a lethal death with a friend up in the room becomes a down.
        bool IsDowned { get; }
        /// <summary>Enters the downed state locally and announces it. Returns false when it was not allowed.</summary>
        bool EnterDowned(float x, float y);
        /// <summary>The local down ended in a rescue (Bind at the cocoon) or a rise after a won fight.</summary>
        void LeaveDowned();
        /// <summary>The local down ended as a death (window ran out, Jump let go, everyone down): the normal death goes on.</summary>
        void EndDownedAsDeath();
        /// <summary>A remote peer went down in a cocoon (host ordering: already accepted in the room).</summary>
        void OnRemotePartnerDowned(NetworkPeerId peer, float x, float y, float windowSeconds);
        /// <summary>A remote peer is downed here (any room) and cannot rescue anyone.</summary>
        bool IsRemotePeerDowned(NetworkPeerId peer);
        /// <summary>Handles a host-ordered outcome: Freed (up again) or Ended (death after all).</summary>
        void HandleRebindOutcome(NetworkPeerId peer, bool freed, byte heal);
    }
}
