using System;
using SilksongCoop.Core.Localization;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.State;
using SilksongCoop.Mod;
using SilksongCoop.Mod.Diagnostics;
using SilksongCoop.Mod.Networking;
using SilksongCoop.Mod.Settings;
using SilksongCoop.Mod.Services;
using UnityEngine;

namespace SilksongCoop.Mod.UI
{
    public partial class CoopMenuUI
    {
        #region Main Window and Tab Drawing

        /// <summary>
        /// Fits the window inside the current screen. The preferred 560x600 layout is kept
        /// when there is room; on smaller resolutions the window shrinks and the content
        /// scroll view still provides access to every tab.
        /// </summary>
        private void UpdateWindowLayout()
        {
            float width = Mathf.Min(560f, Mathf.Max(1f, Screen.width - 24f));
            float height = Mathf.Min(600f, Mathf.Max(1f, Screen.height - 24f));

            if (!Mathf.Approximately(width, _layoutWidth) ||
                !Mathf.Approximately(height, _layoutHeight))
            {
                _layoutWidth = width;
                _layoutHeight = height;
                _windowRect.width = width;
                _windowRect.height = height;
            }
        }

        // ─── Main window ──────────────────────────────────────────────────────
        private void DrawWindowContents(int windowId)
        {
            GUI.DragWindow(new Rect(0, 0, _layoutWidth, 40f));

            // Glass window surface + rounded header row: accent pill, title, close button.
            GUILayout.BeginHorizontal();
            var accentRect = GUILayoutUtility.GetRect(4f, 24f, GUILayout.Width(4f), GUILayout.Height(24f));
            if (Event.current.type == EventType.Repaint)
            {
                SilksongSkin.DrawPill(new Rect(accentRect.x, accentRect.y + 5f, 4f, 14f), SilksongSkin.Gold);
            }
            GUILayout.Space(8f);
            GUI.color = Color.white;
            GUILayout.Label("SILKSONG CO-OP", _styleTitle ?? Skin.label, GUILayout.Height(24f));
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("×", _styleIcon ?? _styleGhost ?? Skin.button, GUILayout.Width(28f), GUILayout.Height(24f)))
            {
                IsVisible = false;
            }
            GUILayout.EndHorizontal();
            GUILayout.Space(6f);

            // ── Tab bar ────────────────────────────────────────────────────────
            DrawTabBar();

            SilksongSkin.DrawDivider(1f, 5f, 6f);

            // Always-visible connection strip: the player can see hosting/connected
            // state without switching to the Status tab.
            DrawConnectionStrip();
            SilksongSkin.DrawDivider(1f, 2f, 4f);

            // ── Tab content ────────────────────────────────────────────────────
            Vector2 scroll = GetActiveScroll();
            scroll = GUILayout.BeginScrollView(scroll, false, false);
            DrawOnboardingPanel();
            // The backup acknowledgment is the only gate for connecting, and it lives on the
            // Sync tab; keep it visible on every tab until the player confirms it at least once.
            if (SilksongCoopPlugin.Instance is { } plugin &&
                !plugin.SaveBackupConfirmed && _activeTab != Tab.Sync)
                DrawBackupBanner(plugin);
            switch (_activeTab)
            {
                case Tab.Host: DrawHostTab(); break;
                case Tab.Join: DrawJoinTab(); break;
                case Tab.Status: DrawStatusTab(); break;
                case Tab.Sync: DrawSyncTab(); break;
                case Tab.Settings: DrawSettingsTab(); break;
            }
            GUILayout.EndScrollView();
            SetActiveScroll(scroll);
        }

        /// <summary>
        /// Compact "save backup not confirmed yet" banner shown on all tabs except Sync.
        /// One click confirms the backup and jumps to the Sync tab for the sharing options.
        /// </summary>
        private void DrawBackupBanner(SilksongCoopPlugin plugin)
        {
            if (plugin.SaveBackupConfirmedConfig == null) return;
            GUILayout.BeginVertical(Skin.box);
            GUILayout.Label(Loc.T("Save backup not confirmed yet"), _styleWarn ?? Skin.label);
            GUILayout.Label(Loc.T("Connecting is blocked until you confirm that your save is backed up."), _styleSubtitle ?? Skin.label);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(Loc.T("It is backed up - enable sharing"), GUILayout.Height(24)))
            {
                plugin.SaveBackupConfirmedConfig.Value = true;
                _activeTab = Tab.Sync;
            }
            if (GUILayout.Button(Loc.T("Sharing options"), GUILayout.Height(24)))
            {
                _activeTab = Tab.Sync;
            }
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
            GUILayout.Space(6);
        }

        /// <summary>
        /// Compact status line shown on every tab: connection state plus, while hosting,
        /// a reminder that the partner has not joined yet.
        /// </summary>
        private void DrawConnectionStrip()
        {
            if (_sessionState == null) return;

            GUILayout.BeginVertical(_styleStrip ?? Skin.box);
            GUILayout.BeginHorizontal();
            GUILayout.Space(2);
            DrawStatusDot();
            GUILayout.Space(2);
            GUILayout.Label(GetStatusDisplay(), GUILayout.ExpandWidth(true));

            if (_sessionState.IsConnected)
            {
                var stage = _sessionState.RemotePeerId is NetworkPeerId peer
                    ? SilksongCoopPlugin.Instance?.HandshakeCoordinator?.GetLocalStage(peer)
                    : null;
                string label = stage switch
                {
                    Coordinators.PeerHandshakeCoordinator.LocalSyncStage.WaitingForSave => Loc.T("Load a save to start co-op"),
                    Coordinators.PeerHandshakeCoordinator.LocalSyncStage.WaitingForPeer => Loc.T("Waiting for partner's save"),
                    Coordinators.PeerHandshakeCoordinator.LocalSyncStage.SynchronizingWallet => Loc.T("Synchronizing shared wallet"),
                    Coordinators.PeerHandshakeCoordinator.LocalSyncStage.QueueingInitialState => Loc.T("Sending initial state"),
                    Coordinators.PeerHandshakeCoordinator.LocalSyncStage.InitialStateQueued => Loc.T("Initial state queued"),
                    _ => Loc.T("Partner online")
                };
                GUILayout.Label(label, _styleSubtitle ?? Skin.label);
            }
            else if (_sessionState.Status == SessionStatus.Hosting)
            {
                GUILayout.Label(Loc.T("Waiting for partner..."), _styleSubtitle ?? Skin.label);
            }

            GUILayout.Space(8);
            GUILayout.EndHorizontal();

            // Always-visible local sharing summary so both players can compare when a
            // connection is refused because the settings differ.
            GUILayout.BeginHorizontal();
            GUILayout.Space(2);
            DrawSharingSummaryLine();
            GUILayout.Space(2);
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
        }

        private Vector2 GetActiveScroll()
        {
            return _activeTab switch
            {
                Tab.Host => _hostScroll,
                Tab.Join => _joinScroll,
                Tab.Status => _statusScroll,
                Tab.Sync => _syncScroll,
                _ => _settingsScroll
            };
        }

        private void SetActiveScroll(Vector2 value)
        {
            switch (_activeTab)
            {
                case Tab.Host: _hostScroll = value; break;
                case Tab.Join: _joinScroll = value; break;
                case Tab.Status: _statusScroll = value; break;
                case Tab.Sync: _syncScroll = value; break;
                default: _settingsScroll = value; break;
            }
        }

        /// <summary>
        /// First-run card: explains the two hotkeys and the shortest host/join path.
        /// Dismissing it writes [UI] OnboardingCompleted=true.
        /// </summary>
        private void DrawOnboardingPanel()
        {
            if (!_showOnboarding) return;

            GUILayout.BeginVertical(Skin.box);
            GUILayout.Label(Loc.T("GETTING STARTED"), _styleTitle ?? Skin.label);
            GUILayout.Space(2);
            GUILayout.Label(Loc.T("1. One player hosts a game: UDP for LAN/VPN, Steam for friends."));
            GUILayout.Label(Loc.T("2. The other player joins with the full room code or a Steam invite."));
            GUILayout.Label(Loc.T("3. {0} shows live network diagnostics; Settings can save a diagnostics file.", GetDiagnosticsKeyLabel()));
            GUILayout.Space(6);
            if (GUILayout.Button(Loc.T("Got it"), _stylePrimary ?? Skin.button, GUILayout.Height(32)))
            {
                _showOnboarding = false;
                var config = SilksongCoopPlugin.Instance?.OnboardingCompletedConfig;
                if (config != null) config.Value = true;
            }
            GUILayout.EndVertical();
            GUILayout.Space(8);
        }

        // ─── SYNC TAB ─────────────────────────────────────────────────────────
        /// <summary>
        /// Progress sharing moved out of Settings into its own tab: the save-backup gate,
        /// three sharing switches, a single "enable all" button and a compact status line.
        /// </summary>
        private void DrawSyncTab()
        {
            GUILayout.Label(Loc.T("Progress Sharing"), _styleTitle ?? Skin.label);
            GUILayout.Space(2);

            var plugin = SilksongCoopPlugin.Instance;
            if (plugin == null)
            {
                GUILayout.Label(Loc.T("Plugin not initialized."), _styleSubtitle ?? Skin.label);
                return;
            }

            var wrapped = _styleWrappedLabel ??= new GUIStyle(Skin.label)
            {
                wordWrap = true,
                fontSize = 12,
                normal = { textColor = SilksongSkin.TextMuted },
            };
            bool wasEnabled = GUI.enabled;
            var stage = plugin.SessionLifecycle?.CurrentAttempt.Stage;
            bool editable = _sessionState?.IsConnected != true &&
                (stage is null or SessionAttemptStage.Idle or SessionAttemptStage.Failed or SessionAttemptStage.Cancelled);
            GUI.enabled = wasEnabled && editable;

            // Backup acknowledgment first: it is a promise, not a shared option.
            GUILayout.Label(Loc.T("Before connecting"), _styleSubtitle ?? Skin.label);
            GUILayout.BeginVertical(Skin.box);
            DrawBigCheckRow(plugin.SaveBackupConfirmedConfig,
                Loc.T("My save is backed up - allow connecting"));
            GUILayout.Space(2);
            GUILayout.Label(Loc.T("The mod does not create or verify the backup. Save files belong to the game."), wrapped);
            GUILayout.Space(4);
            if (GUILayout.Button(Loc.T("Back up save now"), GUILayout.Height(30)))
            {
                int profileId = 0;
                try { profileId = GameManager.instance != null ? GameManager.instance.profileID : 0; } catch { /* ignore */ }
                if (SilksongCoop.Mod.Diagnostics.SaveBackupService.TryCreateBackup(
                        profileId, out string backupPath, out string backupError))
                {
                    _toasts.ShowSuccess(Loc.T("Save backup created: {0}", System.IO.Path.GetFileName(backupPath)));
                }
                else
                {
                    _toasts.ShowError(Loc.T("Could not create save backup: {0}", backupError));
                }
            }
            GUILayout.Label(Loc.T("Backups are stored in BepInEx/SilksongCoop-save-backups (last 5 kept)"), wrapped);
            GUILayout.EndVertical();
            GUILayout.Space(4);

            GUILayout.Label(Loc.T("Share with partner"), _styleSubtitle ?? Skin.label);
            GUILayout.BeginVertical(Skin.box);
            DrawBigCheckRow(plugin.SyncCurrencyConfig, Loc.T("Currency"));
            DrawBigCheckRow(plugin.SyncInventoryConfig, Loc.T("Inventory and upgrades"));
            DrawBigCheckRow(plugin.SyncQuestFlagsConfig, Loc.T("Quest progress"));
            GUILayout.EndVertical();

            GUILayout.Space(6);
            GUI.enabled = wasEnabled && editable;
            var primaryStyle = _stylePrimary ?? Skin.button;
            if (GUILayout.Button(Loc.T("Enable everything"), primaryStyle, GUILayout.Height(34)))
            {
                ApplyClassicSharingPreset(plugin);
            }
            GUI.enabled = wasEnabled;

            GUILayout.Space(2);
            GUILayout.Label(Loc.T("Same choices on both sides - otherwise the connection is refused."), wrapped);
            GUILayout.Space(8);
            SilksongSkin.DrawDivider(1f, 2f, 4f);
            GUILayout.BeginVertical(Skin.box);
            GUILayout.Label(BuildSharingSummary(plugin), wrapped);
            GUILayout.Space(2);
            GUILayout.Label(Loc.T("These options do not affect world changes, bench checkpoints or saves outside these categories."), wrapped);
            GUILayout.EndVertical();
            GUILayout.Space(6);
            DrawSyncResyncSection();
        }

        private void ApplyClassicSharingPreset(SilksongCoopPlugin plugin)
        {
            try
            {
                if (plugin.SyncCurrencyConfig != null) plugin.SyncCurrencyConfig.Value = true;
                if (plugin.SyncInventoryConfig != null) plugin.SyncInventoryConfig.Value = true;
                if (plugin.SyncQuestFlagsConfig != null) plugin.SyncQuestFlagsConfig.Value = true;
                _toasts.ShowSuccess(Loc.T("Sharing preset applied: currency, inventory and quest flags ON"));
            }
            catch (Exception ex)
            {
                _toasts.ShowError(Loc.T("Could not apply preset: {0}", ex.Message));
            }
        }

        /// <summary>
        /// One sharing switch: a modern pill switch (lavender when on, dark outline when off)
        /// with the option name on the same row. Clicking anywhere on the row toggles it.
        /// </summary>
        private void DrawBigCheckRow(BepInEx.Configuration.ConfigEntry<bool>? entry, string label)
        {
            if (entry == null) return;
            bool value = entry.Value;
            if (DrawSwitchRow(value, label) != value)
            {
                entry.Value = !value;
            }
        }

        /// <summary>Draws a pill switch + clickable label row and returns the new value.</summary>
        private bool DrawSwitchRow(bool value, string label)
        {
            var switchStyle = _styleSwitch ?? Skin.toggle;
            var labelStyle = _styleCheckLabel ?? Skin.label;
            GUILayout.BeginHorizontal();
            GUILayout.Space(2);
            GUILayout.BeginVertical();
            GUILayout.Space(3);
            bool toggled = GUILayout.Toggle(value, string.Empty, switchStyle, GUILayout.Width(44), GUILayout.Height(24));
            GUILayout.EndVertical();
            bool labelClicked = GUILayout.Button(label, labelStyle, GUILayout.ExpandWidth(true), GUILayout.Height(30));
            GUILayout.EndHorizontal();
            return labelClicked ? !value : toggled;
        }

        /// <summary>
        /// One-line summary of the local progress-sharing choices, so a player can compare
        /// it with the partner's when the connection is refused with "Save sharing settings differ".
        /// Built from the existing plugin config entries only.
        /// </summary>
        private static string BuildSharingSummary(SilksongCoopPlugin? plugin)
        {
            if (plugin == null) return string.Empty;
            string Mark(bool on) => on ? "✓" : "✗";
            bool currency = plugin.SyncCurrencyConfig?.Value == true;
            bool inventory = plugin.SyncInventoryConfig?.Value == true;
            bool quests = plugin.SyncQuestFlagsConfig?.Value == true;
            bool backup = plugin.SaveBackupConfirmedConfig?.Value == true;
            return Loc.T("Sharing: currency {0}, inventory {1}, quests {2}, backup confirmed {3}",
                Mark(currency), Mark(inventory), Mark(quests), Mark(backup));
        }

        private void DrawSharingSummaryLine()
        {
            var plugin = SilksongCoopPlugin.Instance;
            string summary = BuildSharingSummary(plugin);
            if (string.IsNullOrEmpty(summary)) return;
            GUILayout.Label(summary, _styleSubtitle ?? Skin.label);
        }

        private void DrawTabBar()
        {
            GUILayout.BeginHorizontal();
            DrawTabButton(Loc.T("HOST"), Tab.Host);
            DrawTabButton(Loc.T("JOIN"), Tab.Join);
            DrawTabButton(Loc.T("STATUS"), Tab.Status);
            DrawTabButton(Loc.T("SYNC"), Tab.Sync);
            DrawTabButton(Loc.T("SETTINGS"), Tab.Settings);
            GUILayout.EndHorizontal();
        }

        private void DrawTabButton(string label, Tab tab)
        {
            var style = (_activeTab == tab ? _styleTabActive : _styleTab) ?? Skin.button;
            if (GUILayout.Button(label, style, GUILayout.ExpandWidth(true), GUILayout.Height(30)))
            {
                _activeTab = tab;
            }
        }

        // ─── HOST TAB ─────────────────────────────────────────────────────────
        private void DrawHostTab()
        {
            bool isHosting = _sessionState != null && _sessionState.Status == SessionStatus.Hosting;
            bool isConnected = _sessionState != null && _sessionState.IsConnected;

            if (isConnected || isHosting)
            {
                GUILayout.Label(
                    _sessionState != null && _sessionState.Role == SessionRole.Host
                        ? Loc.T("YOUR SESSION")
                        : Loc.T("SESSION"),
                    _styleTitle ?? Skin.label);
                GUILayout.Space(4);

                // The room code is the only thing the partner needs on the UDP path;
                // keep it in a large, one-click copy block instead of a small row.
                if (!string.IsNullOrEmpty(_currentRoomCode))
                {
                    GUILayout.Label(Loc.T("SHARE THIS CODE"), _styleSubtitle ?? Skin.label);
                    GUILayout.BeginVertical(Skin.box);
                    GUILayout.Label($"<color=#C4B5FD><b>{_currentRoomCode}</b></color>", Skin.label, GUILayout.Height(24));
                    if (GUILayout.Button(Loc.T("COPY CODE"), _stylePrimary ?? Skin.button, GUILayout.Height(32)))
                    {
                        CopyToClipboard(_currentRoomCode);
                    }
                    GUILayout.EndVertical();
                    GUILayout.Label($"<color=#E6C683>{Loc.T("Share the room code (with secret): it authenticates the session. Direct IP:port has no shared-secret barrier and should only be used with trusted peers on a private network.")}</color>", _styleSubtitle ?? Skin.label);
                }

                if (!string.IsNullOrEmpty(_currentHostAddress))
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(Loc.T("<b>Address:</b>"), GUILayout.Width(70));
                    GUILayout.Label($"<color=#A78BFA><b>{_currentHostAddress}</b></color>");
                    DrawCopyButton(_currentHostAddress, Loc.T("Copy"));
                    GUILayout.EndHorizontal();
                }

                if (_sessionState != null && _sessionState.SteamLobbyId.HasValue)
                {
                    GUILayout.Space(4);
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(Loc.T("<b>Steam Lobby:</b>"), GUILayout.Width(90));
                    GUILayout.Label($"{_sessionState.SteamLobbyId.Value}");
                    DrawCopyButton(_sessionState.SteamLobbyId.Value.ToString(), Loc.T("Copy"));
                    GUILayout.EndHorizontal();
                }

                if (_steamTransport != null && _sessionState != null &&
                    _sessionState.Role == SessionRole.Host && _sessionState.SteamLobbyId.HasValue)
                {
                    GUILayout.Space(8);
                    if (GUILayout.Button(Loc.T("Invite Steam Friends..."), GUILayout.Height(32)))
                    {
                        _steamTransport.OpenInviteDialog();
                        _toasts.ShowInfo(Loc.T("Steam invite dialog opened"));
                    }
                }

                GUILayout.Space(8);
                DrawSessionFlowSection();
                GUILayout.Space(8);
                DrawDisconnectButton();
            }
            else
            {
                var lifecycle = SilksongCoopPlugin.Instance?.SessionLifecycle;
                bool isCreatingLobby = lifecycle?.CurrentAttempt.Stage == Services.SessionAttemptStage.CreatingLobby;

                GUILayout.Label(Loc.T("START A SESSION"), _styleTitle ?? Skin.label);
                GUILayout.Space(8);

                GUI.enabled = !isCreatingLobby;
                if (GUILayout.Button(Loc.T("Host via Steam"), _stylePrimary ?? Skin.button, GUILayout.Height(38)))
                {
                    HostSteamSession();
                }
                GUILayout.Space(6);
                if (GUILayout.Button(Loc.T("Host via UDP"), GUILayout.Height(34)))
                {
                    HostUdpSession();
                }
                GUILayout.Space(6);
                GUILayout.Label(Loc.T("UDP works over LAN or Radmin VPN."), _styleSubtitle ?? Skin.label);
                GUI.enabled = true;

                if (isCreatingLobby && lifecycle != null)
                {
                    GUILayout.Space(8);
                    GUILayout.BeginVertical(Skin.box);
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(Loc.T("Creating Steam lobby..."), GUILayout.ExpandWidth(true), GUILayout.Height(28));
                    if (GUILayout.Button(Loc.T("Cancel"), _styleGhost ?? Skin.button, GUILayout.Width(80), GUILayout.Height(28)))
                    {
                        lifecycle.CancelAttempt(lifecycle.CurrentAttempt.Id);
                        _toasts.ShowInfo(Loc.T("Connection cancelled"));
                    }
                    GUILayout.EndHorizontal();
                    GUILayout.EndVertical();
                }
            }
        }

        // ─── JOIN TAB ─────────────────────────────────────────────────────────
        private void DrawJoinTab()
        {
            bool isConnected = _sessionState != null && _sessionState.IsConnected;
            bool isConnecting = _sessionState != null && _sessionState.Status == SessionStatus.Connecting;

            if (isConnected)
            {
                DrawStatusTab(); // Redirect to status if already connected
                return;
            }

            GUILayout.Label(Loc.T("JOIN A SESSION"), _styleTitle ?? Skin.label);
            GUILayout.Space(4);

            // Recent targets are the fastest path back into a session: one click per
            // row, before any text input.
            var recent = _history.GetAll();
            if (recent.Count > 0)
            {
                GUILayout.Label(Loc.T("RECENT"), _styleSubtitle ?? Skin.label);
                int roomNumber = 0;
                foreach (var entry in recent)
                {
                    bool steamEntry = IsSteamLobbyTarget(entry);
                    bool roomEntry = !steamEntry && RoomCodeCodec.TryDecode(entry, out _, out _);
                    string label = roomEntry
                        ? $"{Loc.T("Room Code")} #{++roomNumber}"
                        : steamEntry ? $"[Steam] {entry}" : entry;
                    if (GUILayout.Button(label, GUILayout.Height(28)))
                    {
                        _inputAddressOrCode = roomEntry ? string.Empty : entry;
                        if (steamEntry)
                            JoinSteamSession(entry);
                        else
                            JoinUdpSession(entry);
                    }
                }

                GUILayout.BeginHorizontal();
                GUILayout.FlexibleSpace();
                if (GUILayout.Button(Loc.T("Clear History"), _styleGhost ?? Skin.button, GUILayout.Width(130), GUILayout.Height(26)))
                {
                    _history.Clear();
                    _toasts.ShowInfo(Loc.T("History cleared"));
                }
                GUILayout.EndHorizontal();

                SilksongSkin.DrawDivider(1f, 6f, 6f);
                GUILayout.Label(Loc.T("OR ENTER AN ADDRESS"), _styleSubtitle ?? Skin.label);
            }
            else
            {
                GUILayout.Label(Loc.T("Room code or IP"), _styleSubtitle ?? Skin.label);
            }

            GUILayout.Space(8);

            // Input field with placeholder
            GUILayout.BeginHorizontal();
            GUILayout.Label(Loc.T("Address:"), GUILayout.Width(60));

            // BUG-U1: single named TextField for BOTH empty and non-empty states. The old
            // code switched to an unnamed GUILayout.TextField as soon as the value became
            // non-empty, which dropped keyboard focus after the first typed character.
            var fieldRect = GUILayoutUtility.GetRect(0f, 10000f, 28f, 28f);
            GUI.SetNextControlName("CoopAddrField");
            _inputAddressOrCode = GUI.TextField(fieldRect, _inputAddressOrCode, Skin.textField);

            if (string.IsNullOrEmpty(_inputAddressOrCode) && GUI.GetNameOfFocusedControl() != "CoopAddrField")
            {
                // Draw placeholder text on top of the empty, unfocused field
                GUI.color = SilksongSkin.TextMuted;
                GUI.Label(fieldRect, "SK-...", _placeholderStyle ?? Skin.textField);
                GUI.color = Color.white;
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(10);

            // Connect buttons
            var lifecycle = SilksongCoopPlugin.Instance?.SessionLifecycle;
            var currentAttempt = lifecycle?.CurrentAttempt ?? default;
            bool isResolving = currentAttempt.Stage == Services.SessionAttemptStage.ResolvingAddress;
            bool canConnect = !isConnecting && !string.IsNullOrWhiteSpace(_inputAddressOrCode);

            if (isResolving && lifecycle != null)
            {
                GUILayout.BeginVertical(Skin.box);
                GUILayout.BeginHorizontal();
                GUILayout.Label(Loc.T("Resolving {0}...", currentAttempt.Address ?? ""), GUILayout.ExpandWidth(true), GUILayout.Height(28));
                if (GUILayout.Button(Loc.T("Cancel"), _styleGhost ?? Skin.button, GUILayout.Width(80), GUILayout.Height(28)))
                {
                    lifecycle.CancelAttempt(currentAttempt.Id);
                    _toasts.ShowInfo(Loc.T("Connection cancelled"));
                }
                GUILayout.EndHorizontal();
                GUILayout.EndVertical();
                GUILayout.Space(4);
            }

            GUI.enabled = canConnect;
            if (GUILayout.Button(Loc.T("Join"), _stylePrimary ?? Skin.button, GUILayout.Height(38)))
            {
                JoinTarget(_inputAddressOrCode);
            }
            GUI.enabled = true;

            // Paste from clipboard button
            GUILayout.Space(4);
            if (GUILayout.Button(Loc.T("Paste"), _styleGhost ?? Skin.button, GUILayout.Height(26)))
            {
                _inputAddressOrCode = GUIUtility.systemCopyBuffer;
                _toasts.ShowInfo(Loc.T("Pasted from clipboard"));
            }
            GUILayout.Label(Loc.T("Room code - UDP. Steam ID - Steam."), _styleSubtitle ?? Skin.label);
        }

        /// <summary>One target, two transports: picks Steam or UDP by the pasted value.</summary>
        private void JoinTarget(string addressOrCode)
        {
            var lifecycle = SilksongCoopPlugin.Instance?.SessionLifecycle;
            if (lifecycle == null) return;
            if (IsSteamLobbyTarget(addressOrCode))
                lifecycle.JoinSteam(addressOrCode);
            else
                lifecycle.JoinUdp(addressOrCode);
        }

        // ─── STATUS TAB ───────────────────────────────────────────────────────
        private void DrawStatusTab()
        {
            bool isConnected = _sessionState != null && _sessionState.IsConnected;

            if (!isConnected)
            {
                GUILayout.Label(Loc.T("NOT CONNECTED"), _styleTitle ?? Skin.label);
                GUILayout.Space(6);
                GUILayout.Label(Loc.T("Start or join a session to see connection details."), _styleSubtitle ?? Skin.label);
                return;
            }
            if (_sessionState == null) return;

            // Connection status card
            GUILayout.Label(Loc.T("SESSION STATUS"), _styleTitle ?? Skin.label);
            GUILayout.Space(2);
            GUILayout.BeginVertical(Skin.box);

            // Status indicator
            GUILayout.BeginHorizontal();
            DrawStatusDot();
            GUILayout.Space(2);
            GUILayout.Label(GetStatusDisplay(), GUILayout.ExpandWidth(true));
            GUILayout.EndHorizontal();

            GUILayout.Space(4);

            // Role
            int localSlot = SilksongCoopPlugin.Instance?.GetLocalPlayerSlot()
                ?? (_sessionState.Role == SessionRole.Host ? 0 : 1);
            string role = localSlot == 0
                ? Loc.T("Player 1 (Host)")
                : localSlot == 2
                    ? Loc.T("Player 3 (Client)")
                    : Loc.T("Player 2 (Client)");
            GUILayout.Label(Loc.T("<b>Role:</b>  {0}", role));

            // Peer
            string peerName = _sessionState.RemotePeerId?.ToString() ?? Loc.T("Unknown");
            GUILayout.Label(Loc.T("<b>Partner:</b>  {0}", peerName));

            // Scene presence is the gate for every position-based sync path; showing it
            // here makes "partner is invisible / hits do nothing" immediately diagnosable.
            var peerId = _sessionState.RemotePeerId;
            bool sameScene = peerId.HasValue &&
                             SilksongCoopPlugin.Instance?.CloneSpawner?.IsRemoteInSameScene(peerId.Value) == true;
            GUILayout.Label(sameScene
                ? Loc.T("<b>Partner scene:</b>  same room")
                : Loc.T("<b>Partner scene:</b>  other room / loading"));

            bool partnerAlive = SilksongCoopPlugin.Instance?.DeathCoordinator?.IsPartnerAlive ?? true;
            GUILayout.Label(partnerAlive
                ? Loc.T("<b>Partner state:</b>  alive")
                : Loc.T("<b>Partner state:</b>  dead / spectating"));

            // The peer registry becomes meaningful when a multi-peer transport lands.
            // Keep the single-player Status tab unchanged and only list extra peers.
            var peerRecords = _sessionState.Peers.Peers;
            if (peerRecords.Count > 1)
            {
                GUILayout.Space(4);
                GUILayout.Label(Loc.T("<b>Connected peers:</b>  {0}", peerRecords.Count));
                for (int i = 0; i < peerRecords.Count; i++)
                {
                    var peerRecord = peerRecords[i];
                    string state = peerRecord.State switch
                    {
                        PeerState.Connecting => Loc.T("Connecting"),
                        PeerState.Authenticated => Loc.T("Authenticated"),
                        _ => Loc.T("Ready")
                    };
                    bool peerAlive =
                        SilksongCoopPlugin.Instance?.DeathCoordinator?.IsRemotePeerAlive(peerRecord.Peer) ?? true;
                    string suffix = peerAlive ? string.Empty : $" — {Loc.T("DEAD")}";
                    GUILayout.Label($"  {peerRecord.Peer.DisplayName} — {state}{suffix}");
                }
            }

            if (peerId.HasValue &&
                SilksongCoopPlugin.Instance?.CloneSpawner != null &&
                SilksongCoopPlugin.Instance.CloneSpawner.TryGetInterpolationDelayMs(peerId.Value, out float interpDelay))
            {
                GUILayout.Label(Loc.T("<b>Interpolation:</b>  {0:F0} ms behind", interpDelay));
            }

            // Session duration
            float sessionTime = _diagnostics.SessionDuration;
            if (sessionTime > 0)
            {
                GUILayout.Label(Loc.T("<b>Session:</b>  {0}", FormatSessionTime(sessionTime)));
            }
            GUILayout.EndVertical();

            DrawSessionFlowSection();

            GUILayout.Space(4);
            SilksongSkin.DrawDivider(1f, 2f, 4f);

            // Network quality — compact: the full numbers live in the F11 overlay; the
            // Status tab shows only the key figures without the long explanations.
            GUILayout.Label(Loc.T("NETWORK"), _styleTitle ?? Skin.label);
            GUILayout.Space(2);
            GUILayout.BeginVertical(Skin.box);

            int rtt = _sessionState.RoundTripTimeMs;
            string rttColor = rtt <= 0 ? "#9A94B3" : rtt < 50 ? "#8ECDB5" : rtt < 150 ? "#E6C683" : "#E37E9A";
            string rttText = rtt > 0 ? $"{rtt} ms" : Loc.T("n/a");

            GUILayout.BeginHorizontal();
            GUILayout.Label(Loc.T("<b>Ping:</b>  <color={0}>{1}</color>", rttColor, rttText), GUILayout.Width(180), GUILayout.Height(22));
            DrawPingBars(rtt);
            GUILayout.EndHorizontal();

            long sent = _sessionState.SentPackets;
            long recv = _sessionState.ReceivedPackets;
            GUILayout.Label(Loc.T("<b>Packets:</b>  ↑ {0}  ↓ {1}", sent, recv));
            if (_diagnostics.RejectedPackets > 0)
            {
                GUILayout.Label(Loc.T("<b>Rejected:</b>  <color=#E37E9A>{0}</color> (malformed or wrong peer)", _diagnostics.RejectedPackets));
            }

            float loss = _diagnostics.PacketLossPercent;
            if (loss > 0.1f)
            {
                string lossColor = loss < 2f ? "#E6C683" : "#E37E9A";
                GUILayout.Label(Loc.T("<b>Packet Loss:</b>  <color={0}>{1:F1}%</color>", lossColor, loss));
            }
            GUILayout.EndVertical();

            // Session sharing block: one compact row per value. Full details (tick rate,
            // bandwidth, lobby invite) moved to the F10 Sync tab / F11 overlay.
            bool hasSteamLobby = _sessionState.SteamLobbyId.HasValue && _steamTransport != null;
            if (!string.IsNullOrEmpty(_currentRoomCode) ||
                !string.IsNullOrEmpty(_currentHostAddress) ||
                hasSteamLobby)
            {
                GUILayout.Space(6);
                GUILayout.BeginVertical(Skin.box);
                if (!string.IsNullOrEmpty(_currentRoomCode))
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(Loc.T("<b>Room Code:</b>  {0}", _currentRoomCode), GUILayout.ExpandWidth(true));
                    DrawCopyButton(_currentRoomCode, Loc.T("Copy"));
                    GUILayout.EndHorizontal();
                }

                if (!string.IsNullOrEmpty(_currentHostAddress))
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(Loc.T("<b>Your Address:</b>  {0}", _currentHostAddress), GUILayout.ExpandWidth(true));
                    DrawCopyButton(_currentHostAddress, Loc.T("Copy"));
                    GUILayout.EndHorizontal();
                }

                if (hasSteamLobby)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(Loc.T("<b>Steam Lobby:</b>  {0}", _sessionState.SteamLobbyId!.Value), GUILayout.ExpandWidth(true));
                    DrawCopyButton(_sessionState.SteamLobbyId.Value.ToString(), Loc.T("Copy"));
                    GUILayout.EndHorizontal();

                    if (_sessionState.Role == SessionRole.Host)
                    {
                        if (GUILayout.Button(Loc.T("Invite Steam Friends..."), GUILayout.Height(32)))
                        {
                            _steamTransport!.OpenInviteDialog();
                            _toasts.ShowInfo(Loc.T("Steam invite dialog opened"));
                        }
                    }
                }
                GUILayout.EndVertical();
            }

            GUILayout.Space(8);
            DrawSyncResyncSection();

            GUILayout.Space(10);
            DrawDisconnectButton();
        }

        /// <summary>
        /// Manual resync block: the host re-requests a full enemy snapshot reconciliation and
        /// a world registry replay for every connected peer (same path as the automatic desync
        /// resync). The guest only sees a hint because the host owns those streams.
        /// </summary>
        private void DrawSyncResyncSection()
        {
            var plugin = SilksongCoopPlugin.Instance;
            var enemySync = plugin?.EnemySync;
            bool isHost = _sessionState != null && _sessionState.Role == SessionRole.Host;

            GUILayout.Label(Loc.T("SYNC"), _styleTitle ?? Skin.label);
            GUILayout.Space(2);

            bool prevEnabled = GUI.enabled;
            GUI.enabled = prevEnabled && isHost && enemySync != null;
            if (GUILayout.Button(Loc.T("Resync"), GUILayout.Height(30)))
            {
                try
                {
                    enemySync!.RequestForceReconcile();
                    enemySync.RequestWorldReplayForAllPeers();
                    _toasts.ShowSuccess(Loc.T("Resync requested: enemy snapshot and world state will be resent"));
                }
                catch (Exception ex)
                {
                    _toasts.ShowError(Loc.T("Resync failed: {0}", ex.Message));
                }
            }
            GUI.enabled = prevEnabled;

            if (!isHost)
            {
                GUILayout.Label(Loc.T("Only the host can start a resync."), _styleSubtitle ?? Skin.label);
            }
        }

        // ─── WAITING ROOM (SessionFlow 0x64) ──────────────────────────────────
        /// <summary>
        /// Waiting room block shown in the Host and Status tabs: the connected players,
        /// ready marks, the new-save note and the host's Start button. Mirrors the
        /// in-game waiting room overlay so the host can start from the F10 menu as well.
        /// </summary>
        private void DrawSessionFlowSection()
        {
            var flow = Coordinators.SessionFlowCoordinator.Instance;
            if (flow == null || !flow.IsSessionActive) return;

            GUILayout.Space(4);
            GUILayout.Label(Loc.T("WAITING ROOM"), _styleTitle ?? Skin.label);
            GUILayout.Space(2);
            GUILayout.BeginVertical(Skin.box);

            var roster = flow.Roster;
            if (roster != null && roster.Count > 0)
            {
                for (int i = 0; i < roster.Count; i++)
                {
                    var item = roster[i];
                    string name = string.IsNullOrEmpty(item.Name) ? Loc.T("Player") : item.Name;
                    string tags = string.Empty;
                    if (item.IsHost) tags += "  " + Loc.T("(host)");
                    if (item.IsLocal) tags += "  " + Loc.T("(you)");
                    string ready = item.IsHost ? string.Empty : (item.IsReady ? "  ✓" : "  …");
                    GUILayout.Label(name + tags + ready);
                }
            }
            else
            {
                GUILayout.Label(Loc.T("Waiting for players..."), _styleSubtitle ?? Skin.label);
            }

            if (flow.NewGame)
            {
                GUILayout.Label(Loc.T("New save: you all watch the opening together"), _styleWarn ?? Skin.label);
            }

            GUILayout.Space(4);
            if (flow.CanStart)
            {
                if (GUILayout.Button(Loc.T("Start"), _stylePrimary ?? Skin.button, GUILayout.Height(34)))
                {
                    flow.RequestStart();
                }
                GUILayout.Label(Loc.T("Everyone's game starts at the same moment."), _styleSubtitle ?? Skin.label);
            }
            else if (flow.IsHost)
            {
                GUILayout.Label(flow.HasStarted ? Loc.T("Session started.") : Loc.T("Starting..."),
                    _styleSubtitle ?? Skin.label);
            }
            else
            {
                GUILayout.Label(flow.HasStarted ? Loc.T("Session started.") : Loc.T("Waiting for the host to start..."),
                    _styleSubtitle ?? Skin.label);
            }
            GUILayout.EndVertical();
        }

        // ─── SETTINGS TAB ─────────────────────────────────────────────────────
        private void DrawSettingsTab()
        {
            GUILayout.Label(Loc.T("SETTINGS"), _styleTitle ?? Skin.label);
            GUILayout.Space(2);

            var plugin = SilksongCoopPlugin.Instance;
            if (plugin == null)
            {
                GUILayout.Label(Loc.T("Plugin not initialized."), _styleSubtitle ?? Skin.label);
                return;
            }

            GUILayout.BeginVertical(Skin.box);

            // Language
            GUILayout.Label(Loc.T("<b>Language</b>"));
            GUILayout.Space(2);
            GUILayout.BeginHorizontal();
            DrawLanguageButton(Loc.T("Auto"), "Auto");
            DrawLanguageButton(Loc.T("English"), "English");
            DrawLanguageButton(Loc.T("Russian"), "Russian");
            GUILayout.EndHorizontal();

            GUILayout.Space(10);

            // Tick rate
            GUILayout.Label(Loc.T("<b>Network Tick Rate</b>"));
            GUILayout.BeginHorizontal();
            int tickRate = plugin.TickRateHzConfig?.Value ?? 30;
            var tickSliderRect = GUILayoutUtility.GetRect(0f, 10000f, 22f, 22f);
            int newTickRate = Mathf.RoundToInt(SilksongSkin.DrawSlider(tickSliderRect, tickRate, 20f, 60f));
            GUILayout.Label(Loc.T("{0} Hz", newTickRate), GUILayout.Width(50));
            GUILayout.EndHorizontal();
            if (newTickRate != tickRate && plugin.TickRateHzConfig != null)
            {
                plugin.TickRateHzConfig.Value = newTickRate;
                _qualityPresets?.MarkAsCustom();
            }

            GUILayout.Space(10);

            // UDP port
            GUILayout.Label(Loc.T("<b>Default UDP Port</b>"));
            GUILayout.BeginHorizontal();
            int port = plugin.DefaultUdpPortConfig?.Value ?? 7777;
            if (!_udpPortInputInitialized)
            {
                _udpPortInput = port.ToString();
                _udpPortInputInitialized = true;
            }

            // Keep an editable buffer. Re-reading the config into the TextField every
            // frame made the field impossible to type into (issue #1 / #2).
            GUI.SetNextControlName("CoopUdpPort");
            string editedPort = GUILayout.TextField(_udpPortInput, GUILayout.Width(90), GUILayout.Height(28));
            bool portFocused = GUI.GetNameOfFocusedControl() == "CoopUdpPort";
            if (portFocused)
            {
                _udpPortInput = editedPort;
            }

            if (int.TryParse(editedPort, out int newPort) && newPort >= 1024 && newPort <= 65535)
            {
                if (newPort != port && plugin.DefaultUdpPortConfig != null)
                {
                    plugin.DefaultUdpPortConfig.Value = newPort;
                }
            }
            else if (!portFocused)
            {
                _udpPortInput = port.ToString();
            }

            GUILayout.Label("(1024–65535)", _styleSubtitle ?? Skin.label);
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();

            GUILayout.Space(4);
            GUILayout.BeginVertical(Skin.box);

            // Player 2 hue shift
            GUILayout.Label(Loc.T("<b>Player 2 Color</b>"));
            GUILayout.BeginHorizontal();
            float hue = plugin.Player2HueShiftConfig?.Value ?? 0.58f;
            var hueSliderRect = GUILayoutUtility.GetRect(0f, 10000f, 22f, 22f);
            float newHue = SilksongSkin.DrawSlider(hueSliderRect, hue, 0f, 1f);
            var previewRect = GUILayoutUtility.GetRect(24, 24, GUILayout.Width(24), GUILayout.Height(24));
            if (Event.current.type == EventType.Repaint)
            {
                Color swatch = Color.HSVToRGB(newHue, 0.65f, 0.85f);
                SilksongSkin.DrawRounded(previewRect, swatch);
            }
            GUILayout.EndHorizontal();
            if (Math.Abs(newHue - hue) > 0.001f && plugin.Player2HueShiftConfig != null)
            {
                plugin.Player2HueShiftConfig.Value = newHue;
                plugin.RefreshLocalVisuals(plugin.GetLocalPlayerSlot());
            }

            GUILayout.Space(10);

            // Player 3 hue shift
            GUILayout.Label(Loc.T("<b>Player 3 Color</b>"));
            GUILayout.BeginHorizontal();
            float hue3 = plugin.Player3HueShiftConfig?.Value ?? 0.83f;
            var hueSliderRect3 = GUILayoutUtility.GetRect(0f, 10000f, 22f, 22f);
            float newHue3 = SilksongSkin.DrawSlider(hueSliderRect3, hue3, 0f, 1f);
            var previewRect3 = GUILayoutUtility.GetRect(24, 24, GUILayout.Width(24), GUILayout.Height(24));
            if (Event.current.type == EventType.Repaint)
            {
                Color swatch3 = Color.HSVToRGB(newHue3, 0.65f, 0.85f);
                SilksongSkin.DrawRounded(previewRect3, swatch3);
            }
            GUILayout.EndHorizontal();
            if (Math.Abs(newHue3 - hue3) > 0.001f && plugin.Player3HueShiftConfig != null)
            {
                plugin.Player3HueShiftConfig.Value = newHue3;
                plugin.RefreshLocalVisuals(plugin.GetLocalPlayerSlot());
            }

            GUILayout.Space(10);

            // Dash trail toggle (applies to every co-op partner: P2 cyan, P3 violet)
            GUILayout.Label(Loc.T("<b>Ally Dash Trail</b>"));
            bool trailEnabled = plugin.EnablePlayer2DashTrailConfig?.Value ?? true;
            bool newTrail = DrawSwitchRow(trailEnabled, Loc.T("Enable colored dash trail for partners (Player 2 and 3)"));
            if (newTrail != trailEnabled && plugin.EnablePlayer2DashTrailConfig != null)
            {
                plugin.EnablePlayer2DashTrailConfig.Value = newTrail;
                _qualityPresets?.MarkAsCustom();
            }

            GUILayout.Space(10);

            // Revive cooldown
            GUILayout.Label(Loc.T("<b>Revive Cooldown</b>"));
            GUILayout.BeginHorizontal();
            float reviveCd = plugin.ReviveCooldownConfig?.Value ?? 20f;
            var reviveSliderRect = GUILayoutUtility.GetRect(0f, 10000f, 22f, 22f);
            float newReviveCd = SilksongSkin.DrawSlider(reviveSliderRect, reviveCd, 15f, 30f);
            GUILayout.Label(Loc.T("{0:F0}s", newReviveCd), GUILayout.Width(40));
            GUILayout.EndHorizontal();
            if (Math.Abs(newReviveCd - reviveCd) > 0.1f && plugin.ReviveCooldownConfig != null)
            {
                plugin.ReviveCooldownConfig.Value = newReviveCd;
                if (plugin.DeathCoordinator != null)
                {
                    plugin.DeathCoordinator.ReviveCooldownDuration = Math.Clamp(newReviveCd, 15f, 30f);
                }
            }
            GUILayout.EndVertical();

            GUILayout.Space(6);
            SilksongSkin.DrawDivider(1f, 4f, 4f);

            // Diagnostics bundle: log tail + session/network/config snapshot in one file.
            if (GUILayout.Button(Loc.T("Save Diagnostics File"), GUILayout.Height(32)))
            {
                try
                {
                    string path = DiagnosticsBundle.Save(plugin);
                    _toasts.ShowSuccess(Loc.T("Diagnostics saved: {0}", path), 4f);
                }
                catch (Exception ex)
                {
                    SilksongCoopPlugin.LogWarn($"[Diagnostics] Failed to save bundle: {ex.Message}");
                    _toasts.ShowError(Loc.T("Could not save diagnostics: {0}", ex.Message), 4f);
                }
            }

            GUILayout.Space(4);
            if (GUILayout.Button(Loc.T("Open diagnostics folder"), _styleGhost ?? Skin.button, GUILayout.Height(28)))
            {
                try
                {
                    string dir = DiagnosticsBundle.GetDirectory();
                    System.IO.Directory.CreateDirectory(dir);
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = "\"" + dir + "\"",
                        UseShellExecute = true,
                    });
                }
                catch (Exception ex)
                {
                    _toasts.ShowError(Loc.T("Could not open diagnostics folder: {0}", ex.Message), 4f);
                }
            }

            GUILayout.Space(4);
            if (GUILayout.Button(Loc.T("Show the first-run guide again"), _styleGhost ?? Skin.button, GUILayout.Height(28)))
            {
                _showOnboarding = true;
                if (plugin.OnboardingCompletedConfig != null) plugin.OnboardingCompletedConfig.Value = false;
                _toasts.ShowInfo(Loc.T("First-run guide enabled."));
            }

            GUILayout.Space(10);

            // Info
            GUILayout.Label($"<color=#9A94B3>Silksong Co-op Mod v{SilksongCoopPlugin.PluginVersion}</color>", _styleSubtitle ?? Skin.label);
        }

        private void DrawLanguageButton(string label, string configValue)
        {
            var plugin = SilksongCoopPlugin.Instance;
            bool active = string.Equals(plugin?.LanguageConfig?.Value, configValue, StringComparison.OrdinalIgnoreCase);
            var style = (active ? _styleTabActive : _styleTab) ?? Skin.button;
            if (GUILayout.Button(label, style, GUILayout.ExpandWidth(true), GUILayout.Height(28)) && plugin?.LanguageConfig != null)
            {
                plugin.LanguageConfig.Value = configValue;
                plugin.ApplyUiLanguage();
            }
        }

        #endregion // Main Window and Tab Drawing
    }
}
