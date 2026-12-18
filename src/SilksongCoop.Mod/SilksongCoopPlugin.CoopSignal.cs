using System;
using SilksongCoop.Core.Localization;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Mod.Services;
using SilksongCoop.Mod.State;
using UnityEngine;

namespace SilksongCoop.Mod
{
    public partial class SilksongCoopPlugin
    {
        private const float CoopSignalSendCooldownSeconds = 1.5f;
        private const float CoopSignalToastCooldownSeconds = 1.0f;
        private float _nextCoopSignalSendAt;
        private float _nextRemoteCoopSignalToastAt = -1000f;

        /// <summary>
        /// Sends a short gameplay signal (by default the "call partner" hotkey, F8) to every
        /// connected peer. Rate-limited locally; carries no save data, so it is independent
        /// of the save-sharing categories.
        /// </summary>
        internal void TrySendCoopSignal(CoopSignalType signal)
        {
            try
            {
                var session = SessionState;
                if (session?.IsConnected != true) return;
                if (Time.unscaledTime < _nextCoopSignalSendAt) return;
                var transport = ActiveTransport;
                if (transport == null) return;

                var packet = new CoopSignalPacket
                {
                    Header = new PacketHeader(PacketType.CoopSignal, NetworkChannels.World, 0, NetworkClock.NowMs),
                    Signal = (byte)signal
                };
                if (!PacketValidator.ValidateCoopSignal(packet)) return;

                _nextCoopSignalSendAt = Time.unscaledTime + CoopSignalSendCooldownSeconds;
                if (!PacketSender.SendToAll(transport, packet, DeliveryMethod.ReliableOrdered,
                        NetworkChannels.World, CoopSignalPacket.MaxEncodedBytes, MenuUI?.Diagnostics, "[CoopSignal]"))
                {
                    return;
                }

                SyncDiagnostics.CoopSignalsSent++;
                MenuUI?.Toasts.ShowInfo(signal == CoopSignalType.Call
                    ? Loc.T("Called your partner")
                    : Loc.T("Signal sent to your partner"));
                SyncDiagnostics.Note($"[CoopSignal] Sent {signal}");
            }
            catch (Exception ex)
            {
                LogWarn($"[CoopSignal] Failed sending signal: {ex.Message}");
            }
        }

        /// <summary>
        /// Shows a partner's signal. The visible toast is throttled so a modified peer cannot
        /// flood the screen; the counter still records every validated packet.
        /// </summary>
        internal void HandleRemoteCoopSignal(NetworkPeerId peer, CoopSignalPacket packet)
        {
            try
            {
                if (SessionState?.IsConnected != true) return;
                var type = (CoopSignalType)packet.Signal;
                SyncDiagnostics.CoopSignalsReceived++;

                float now = Time.unscaledTime;
                if (now - _nextRemoteCoopSignalToastAt < CoopSignalToastCooldownSeconds) return;
                _nextRemoteCoopSignalToastAt = now;

                string peerName = peer.DisplayName;
                switch (type)
                {
                    case CoopSignalType.Danger:
                        MenuUI?.Toasts.ShowWarning(Loc.T("{0} signals danger!", peerName));
                        break;
                    case CoopSignalType.Thanks:
                        MenuUI?.Toasts.ShowInfo(Loc.T("{0} says thanks!", peerName));
                        break;
                    default:
                        MenuUI?.Toasts.ShowSuccess(Loc.T("{0} is calling you!", peerName));
                        break;
                }
                SyncDiagnostics.Note($"[CoopSignal] Received {type} from {peer.Value}");
            }
            catch (Exception ex)
            {
                LogWarn($"[CoopSignal] Failed handling remote signal: {ex.Message}");
            }
        }
    }
}
