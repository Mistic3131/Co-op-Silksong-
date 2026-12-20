using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using SilksongCoop.Core.Localization;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.Services;
using SilksongCoop.Mod.State;
using SilksongCoop.Mod.UI;
using UnityEngine;

namespace SilksongCoop.Mod.Coordinators
{
    /// <summary>
    /// Player-facing side of the Rebind rescue feature ("save a downed friend") and of the
    /// boss-fight watch ("go down, then come back").
    ///
    /// Rebind: a player who runs out of masks while a friend is up in the same room is bound
    /// in a look-only cocoon instead of dying. The friend stands at the cocoon and Binds; the
    /// Bind's heal goes to the downed player and frees them. The cocoon waits until a friend
    /// frees it (a Jump held for 1.5 s lets go, a non-zero RebindTimeSeconds window expires).
    /// The reach ring is drawn in the cocoon's own sprite, so every viewer draws it.
    ///
    /// Boss watch: a player who falls in an active boss fight (CoopBossFight.IsFightActive)
    /// with a living partner enters the existing spectator mode with the revive countdown
    /// held; on FightWon they are back beside the winner with full health and their rosaries
    /// kept (the game's own death never runs, so the wallet is never emptied); on FightLost
    /// (all down) the normal death runs.
    ///
    /// Message ordering is host-authoritative (like the Silkbound server): a client's Down,
    /// Expired, Done, Begun, Failed and Risen go to the host, which orders them through
    /// <see cref="RebindRooms"/> and broadcasts Freed/Ended news. Each game sends what its
    /// player did and shows the news. All game objects are looked up lazily and every entry
    /// point is exception-guarded.
    /// </summary>
    public sealed class RebindCoordinator : ISyncOrchestrator, IDisposable
    {
        #region Fields

        private static RebindCoordinator? _instance;

        private readonly ISessionService _sessionService;
        private readonly DeathLifecycleCoordinator _deathCoordinator;
        private readonly Func<CoopMenuUI?> _menuUIProvider;

        // Host ordering copy of the downed players; on a client it only tracks what the host's
        // Down/Freed/Ended news left standing.
        private readonly RebindRooms _rooms = new RebindRooms();
        private readonly RebindUsage _usage = new RebindUsage();
        private RebindWindow _window = new RebindWindow();

        private bool _host;
        private bool _downed;
        private string _downScene = string.Empty;
        private float _downX;
        private float _downY;
        private float _downResendAt;
        private bool _heroHeld;
        private bool _watchActive;
        private bool _leavingToMenu;
        private float _letGoHeld;
        private float _noFriendSeconds;
        private bool _wasBinding;
        private ulong? _rescuing;
        private int _heal;
        private int _doneHeal;
        private bool _bindDone;
        private static bool _takesDeathBypass;
        private static int _lastHitFrame = -1;
        private static bool _lastWasHazard;
        private static HeroController? _invulnWatchdogHero;
        private static float _invulnWatchdogUntil;

        // When the local hero was last put back in play after a down (seconds, unscaled).
        // A lethal death call inside the short grace after it is swallowed instead of
        // opening a new cocoon (or killing the just-freed hero on a leftover death tick).
        private double _restoredAt = -1.0;

        // Host/peer side: when a remote player was last freed (seconds, unscaled), so a
        // stale/duplicated Down arriving right after the Freed cannot re-open the cocoon.
        private readonly Dictionary<ulong, double> _freedAt = new Dictionary<ulong, double>();

        private sealed class RemoteCocoon
        {
            public Vector3 Position;
            public int SceneHash;
            public float WindowSeconds;
            public double SinceLocal;
            public bool Visible;
            public double LastShowTry;
        }

        private readonly Dictionary<ulong, RemoteCocoon> _remoteCocoons = new Dictionary<ulong, RemoteCocoon>();

        // Wire sequencing: every packet carries a fresh sequence.
        private uint _nextPacketSequence;
        private float _nextRetryAt;
        private readonly List<RebindCocoonPacket> _pendingOut = new List<RebindCocoonPacket>();

        private const int MaxPendingPackets = 64;
        private const int OutPacketBudget = 256;

        #endregion

        #region Construction and lifecycle

        public static RebindCoordinator? Instance => _instance;

        public RebindCoordinator(
            ISessionService sessionService,
            DeathLifecycleCoordinator deathCoordinator,
            Func<CoopMenuUI?> menuUIProvider)
        {
            _sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
            _deathCoordinator = deathCoordinator ?? throw new ArgumentNullException(nameof(deathCoordinator));
            _menuUIProvider = menuUIProvider ?? throw new ArgumentNullException(nameof(menuUIProvider));
            _instance = this;
        }

        /// <summary>Whether the local player is bound in a cocoon.</summary>
        public bool IsDowned => _downed;

        /// <summary>The scene the local down happened in.</summary>
        public string DownScene => _downScene;

        /// <summary>Whether a rescuer's Bind is under way at a cocoon.</summary>
        public bool IsRescuing => _rescuing.HasValue;

        /// <summary>Whether the local player watches a boss fight after falling in it.</summary>
        public bool IsWatching => _watchActive;

        /// <summary>True while downed in a cocoon: the spectator camera must stay on the cocoon.</summary>
        public bool BlocksSpectatorCameraFollow => _downed;

        /// <summary>Hook teardown: drops the one-shot bypass and the last-hit memory.</summary>
        internal static void ResetHooksStatics()
        {
            _takesDeathBypass = false;
            _lastHitFrame = -1;
            _lastWasHazard = false;
            _hiddenHero = null;
            _hiddenRenderers.Clear();
        }

        /// <summary>Install-time hook: subscribe to rules/fight events and register the packet handler.</summary>
        public void Initialize()
        {
            try
            {
                CoopRules.Changed += OnRulesChanged;
                CoopBossFight.FightStarted += OnFightStarted;
                CoopBossFight.FightWon += OnFightWon;
                CoopBossFight.FightLost += OnFightLost;
                ExtendedPacketRouting.Register(PacketType.RebindCocoon, HandlePacket);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] Initialize error: {ex.Message}");
            }
        }

        public void OnSessionStarted(bool isHost)
        {
            bool wasActive = _downed || _watchActive || _heroHeld;
            bool wasWatch = _watchActive;
            _host = isHost;
            _leavingToMenu = false;
            ResetAllState(clearUsage: true);
            if (!wasActive) return;

            // A Rebind run cut short by a host reconnect cannot continue: the hero was held
            // out of play and the new session starts with everyone alive.
            try
            {
                // ResetAllState cleared the flags but the self cocoon look object may still be
                // drawn: take it away with the hold, and drop a one-shot bypass left over.
                try { RebindLook.Hide(RebindLook.SelfId); } catch { }
                _takesDeathBypass = false;
                if (wasWatch) SilksongCoopPlugin.Instance?.ReviveCoordinator?.ExitSpectatorMode();
                var hero = HeroController.SilentInstance;
                if (hero != null && hero.gameObject != null)
                {
                    RestoreHeroVisuals(hero);
                    // The death was suppressed while held: never leave the hero at 0 health (the
                    // game's death catch would kill it on the next frame) or without invulnerability.
                    EnsureAliveAfterRestore(hero, 0);
                }
                var death = SilksongCoopPlugin.Instance?.DeathCoordinator;
                if (death != null)
                {
                    death.HoldSpectatingCountdown = false;
                    if (death.CurrentState == DeathState.Downed) death.LeaveDowned();
                    else death.AbandonForSessionEnd();
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] OnSessionStarted cleanup error: {ex.Message}");
            }
        }

        /// <summary>
        /// Session teardown: remote cocoons and ordering state are dropped AND a local down or
        /// fight watch is released here (the hero is put back in play) so leaving the party can
        /// never leave the local hero hidden and held out of play waiting for a rescue that
        /// can no longer come.
        /// </summary>
        public void OnSessionReset()
        {
            _rooms.Clear();
            ClearRemoteCocoons();
            _pendingOut.Clear();
            RestoreLocalOnSessionEnd();
            // Also cleared when no local down/watch was active: an unfinished rescue must not
            // leak into the next session (it would swallow every AddHealth as a rescue heal).
            _rescuing = null;
            _heal = 0;
            _bindDone = false;
            _wasBinding = false;
            _window.Stop();
        }

        public void OnSessionEnded()
        {
            OnSessionReset();
        }

        /// <summary>Bench respawn completed (called from the revive coordinator): nothing of the old down survives.</summary>
        public void OnBenchRespawnCompleted()
        {
            _rooms.Clear();
            ClearRemoteCocoons();
            _pendingOut.Clear();
            _downed = false;
            _watchActive = false;
            _heroHeld = false;
            _letGoHeld = 0f;
            _rescuing = null;
            _heal = 0;
            _bindDone = false;
            _window.Stop();
            _restoredAt = -1.0;
            try { RebindLook.Hide(RebindLook.SelfId); } catch { }
            _deathCoordinator.HoldSpectatingCountdown = false;
            _usage.Reset();
            // The bench respawn rebuilt the hero; make sure nothing of the old hold survives it
            // (dynamic body, gravity, control, hit box, visible renderers).
            var hero = HeroController.SilentInstance;
            if (hero != null) RestoreHeroVisuals(hero);
        }

        public void Dispose()
        {
            try
            {
                CoopRules.Changed -= OnRulesChanged;
                CoopBossFight.FightStarted -= OnFightStarted;
                CoopBossFight.FightWon -= OnFightWon;
                CoopBossFight.FightLost -= OnFightLost;
                ExtendedPacketRouting.Unregister(PacketType.RebindCocoon);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] Dispose error: {ex.Message}");
            }
            // Never leave a cocoon-held hero out of play on plugin unload: put the look,
            // body, gravity and control back before the flags are dropped.
            try { RestoreLocalOnSessionEnd(); } catch { }
            _downed = false;
            _watchActive = false;
            _heroHeld = false;
            _pendingOut.Clear();
            _remoteCocoons.Clear();
            try { RebindLook.Clear(); } catch { }
            _hiddenHero = null;
            _hiddenRenderers.Clear();
            if (ReferenceEquals(_instance, this)) _instance = null;
        }

        private void ResetAllState(bool clearUsage)
        {
            _rooms.Clear();
            ClearRemoteCocoons();
            if (clearUsage) _usage.Reset();
            _window = new RebindWindow();
            _pendingOut.Clear();
            _nextRetryAt = 0f;
            _downed = false;
            _watchActive = false;
            _heroHeld = false;
            _downX = 0f;
            _downY = 0f;
            _downResendAt = 0f;
            _rescuing = null;
            _heal = 0;
            _bindDone = false;
            _wasBinding = false;
            _doneHeal = 0;
            _letGoHeld = 0f;
            _noFriendSeconds = 0f;
            _restoredAt = -1.0;
            _freedAt.Clear();
        }

        private void ClearRemoteCocoons()
        {
            if (_remoteCocoons.Count > 0)
            {
                foreach (var id in new List<ulong>(_remoteCocoons.Keys))
                {
                    try { RebindLook.Hide(id); } catch { }
                }
                _remoteCocoons.Clear();
            }
            _freedAt.Clear();
        }

        private void OnRulesChanged()
        {
        }

        /// <summary>Called from the ReturnToMainMenu prefix: a disconnect after this is a quit, not a loss.</summary>
        public static void NoteLeavingToMenu()
        {
            if (_instance != null) _instance._leavingToMenu = true;
        }

        #endregion

        #region Death interception

        /// <summary>
        /// Called from the HeroController.Die prefix. Returns true when the death must not
        /// run (the hero is downed in a cocoon or watching a boss fight instead).
        /// </summary>
        public bool TakesDeath(bool nonLethal)
        {
            try
            {
                if (_takesDeathBypass)
                {
                    _takesDeathBypass = false;
                    return false;
                }

                // A downed or watching hero can be hit again by damage ticks (acid, frost,
                // enemy overlap): the death call is swallowed.
                if (_downed || _watchActive) return true;

                if (nonLethal) return false;

                // Just freed from a cocoon: a leftover death catch or damage tick must not
                // immediately open another cocoon (the cocoon would flicker away and come
                // back) nor kill the restored hero before the grace ends. Keep them alive.
                if (RebindRule.InRestoreGrace(Time.unscaledTimeAsDouble, _restoredAt, RebindRule.RestoreGraceSeconds))
                {
                    var restored = HeroController.SilentInstance;
                    if (restored != null && restored.gameObject != null) EnsureAliveAfterRestore(restored, 0);
                    return true;
                }

                var gm = GameManager.instance;
                if (gm == null) return false;
                string scene = gm.sceneName ?? string.Empty;
                var hero = HeroController.instance;
                if (hero == null || hero.gameObject == null) return false;
                if (_sessionService.SessionState?.IsConnected != true) return false;

                bool friendUp = HasFriendUp();
                if (!friendUp) return false;

                // Rebind goes first: a downed player in a cocoon waits for a Bind even in a
                // boss fight. Only when Rebind is off or used up does the fight-watch (or the
                // normal death) take over.
                if (RebindRule.MayGoDown(CoopRules.RebindEnabled, nonLethal, friendUp, _usage.Used, CoopRules.RebindPerFight))
                {
                    if (GoDown(hero, scene)) return true;
                }

                if (!CoopBossFight.IsFightActive) return false;

                return StartFightWatch(hero);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] TakesDeath error: {ex.Message}");
                _takesDeathBypass = false;
                return false;
            }
        }

        /// <summary>Prefix on HeroController.TakeDamage: remembers whether the last damage was a hazard hit.</summary>
        public static void NoteDamage(bool isHazard)
        {
            _lastWasHazard = isHazard;
            _lastHitFrame = Time.frameCount;
        }

        private bool GoDown(HeroController hero, string scene)
        {
            // A hazard hit taken in this very frame puts the down on the hazard's safe ground
            // (as the game's own hazard respawn finds it); anything else stays where it is.
            bool alreadyHazardDead = hero.cState != null && hero.cState.hazardDeath;
            bool onSafeGround = RebindRule.OnSafeGround(_lastWasHazard && !alreadyHazardDead, _lastHitFrame, Time.frameCount);
            Vector3 at = onSafeGround ? SafeGround(hero) : hero.transform.position;
            string downScene = scene;
            int sceneHash = LocalSceneHash();
            ulong localId = LocalId();

            // A down replaces any rescue Bind this player had under way at another's cocoon.
            if (_rescuing.HasValue)
            {
                var failed = _rescuing.Value;
                _rescuing = null;
                _heal = 0;
                _bindDone = false;
                SendRaw(new RebindCocoonPacket { Kind = (byte)RebindCocoonKind.Failed, PlayerId = failed });
            }

            if (_sessionService.SessionState?.IsConnected == true)
            {
                bool entered = _deathCoordinator.EnterDowned(at.x, at.y);
                if (!entered && _deathCoordinator.CurrentState == DeathState.TeamWipe)
                {
                    // Everyone is already down: a cocoon cannot be rescued, the game's death
                    // must run instead of holding the hero hidden with no way out.
                    SilksongCoopPlugin.LogInfo("[Rebind] down refused: team wipe is under way — the death goes on");
                    return false;
                }
                if (!entered)
                {
                    SilksongCoopPlugin.LogWarn(
                        $"[Rebind] down refused: no death-lifecycle partner latch (state={_deathCoordinator.CurrentState})");
                    return false;
                }
            }

            _downed = true;
            _heroHeld = true;
            _letGoHeld = 0f;
            _noFriendSeconds = 0f;
            _downScene = downScene;
            _downX = at.x;
            _downY = at.y;
            _downResendAt = 1f;
            BroadcastDownVitals();
            _window = new RebindWindow();
            _window.Start(downScene, Time.unscaledTimeAsDouble, CoopRules.RebindTimeSeconds);
            if (_host) _window.Accept(CoopRules.RebindTimeSeconds);

            RebindLook.SetHeroPositionProvider(HeroPosition);
            RebindLook.Show(RebindLook.SelfId, new Vector3(at.x, at.y, 0f), CoopRules.RebindTimeSeconds, 0f);
            hero.transform.position = new Vector3(at.x, at.y, hero.transform.position.z);
            HoldHero(hero, hideRenderers: true);

            if (_host)
            {
                BroadcastNews(_rooms.Down(localId, RoomKey(sceneHash), UpPeersInRoom(sceneHash), at.x, at.y));
            }
            else
            {
                // The host orders the down: the host echoes it back with the accepted window.
                SendRaw(BuildDownRequest(localId, sceneHash, fresh: true));
            }

            SilksongCoopPlugin.LogInfo($"[Rebind] down in {downScene}{(onSafeGround ? " (hazard: on safe ground)" : "")}");
            CoopChat.ShowSystem(Loc.T("You are down — a friend can Bind at your cocoon to free you"));
            return true;
        }

        private RebindCocoonPacket BuildDownRequest(ulong localId, int sceneHash, bool fresh) => new RebindCocoonPacket
        {
            Kind = (byte)RebindCocoonKind.Down,
            PlayerId = localId,
            X = _downX,
            Y = _downY,
            PassedSeconds = 0,
            WindowSeconds = CoopRules.RebindTimeSeconds,
            SceneHash = sceneHash,
            Flags = fresh ? RebindCocoonFlags.DownFresh : (byte)0
        };

        private static Vector3 SafeGround(HeroController hero)
        {
            try
            {
                Vector2 respawn = PlayerData.instance != null
                    ? PlayerData.instance.hazardRespawnLocation
                    : new Vector2(hero.transform.position.x, hero.transform.position.y);
                Vector3 ground = hero.FindGroundPoint(respawn, true);
                ground.z = hero.transform.position.z;
                return ground;
            }
            catch
            {
                return hero.transform.position;
            }
        }

        /// <summary>Prefix on HeroController.AddHealth: at a cocoon the heal is the friend's, not this player's.</summary>
        public bool AddHealthPrefix(int amount)
        {
            if (!_rescuing.HasValue) return true;
            _heal += amount;
            return false;
        }

        /// <summary>Postfix on HeroController.BindCompleted: the Bind went through (a crest may heal 0).</summary>
        public void BindCompletedPostfix()
        {
            if (_rescuing.HasValue) _bindDone = true;
        }

        #endregion

        #region Per-frame tick

        public void Update()
        {
            TickInvulnerabilityWatchdog();
            try
            {
                var session = _sessionService.SessionState;
                if (session?.IsConnected != true)
                {
                    HandleDisconnected();
                    return;
                }
                if (_leavingToMenu) _leavingToMenu = false;

                TickDown();
                TickFriendPresence();
                TickRescue();
                TickRoomTracking();
                TickRemoteCocoons();
                RebindLook.Tick();
                PumpOut();
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] Update error: {ex.Message}");
            }
        }

        private void HandleDisconnected()
        {
            _rooms.Clear();
            ClearRemoteCocoons();
            _pendingOut.Clear();
            if (!_downed && !_watchActive && !_heroHeld) return;

            // The connection ended while downed or watching: nobody can free this player any
            // more, so the hold is released and the hero is put back in play. The game's death
            // (bench respawn) is not forced because the death was already suppressed and the
            // player is still in a room where a bench may be far away.
            RestoreLocalOnSessionEnd();
        }

        /// <summary>
        /// Releases a local down or fight watch when the session ends: hero visible and in
        /// control (with at least one mask so the restored hero is not standing at 0 health),
        /// no cocoon left, death-lifecycle latch cleared without sending packets.
        /// </summary>
        private void RestoreLocalOnSessionEnd()
        {
            if (!_downed && !_watchActive && !_heroHeld) return;
            bool wasWatch = _watchActive;
            bool wasDown = _downed;
            _downed = false;
            _watchActive = false;
            _heroHeld = false;
            _letGoHeld = 0f;
            _noFriendSeconds = 0f;
            _window.Stop();
            _rescuing = null;
            _heal = 0;
            _bindDone = false;
            try { RebindLook.Hide(RebindLook.SelfId); } catch { }
            _deathCoordinator.HoldSpectatingCountdown = false;
            if (wasWatch)
            {
                try { SilksongCoopPlugin.Instance?.ReviveCoordinator?.ExitSpectatorMode(); } catch { }
            }
            _restoredAt = Time.unscaledTimeAsDouble;
            var hero = HeroController.SilentInstance;
            if (hero != null && hero.gameObject != null)
            {
                RestoreHeroVisuals(hero);
                EnsureAliveAfterRestore(hero, 0);
            }
            try
            {
                if (_deathCoordinator.CurrentState == DeathState.Downed) _deathCoordinator.LeaveDowned();
            }
            catch { }
            if (wasDown || wasWatch)
            {
                SilksongCoopPlugin.LogInfo($"[Rebind] session ended while {(wasDown ? "down" : "watching")}: hero restored");
            }
        }

        private void TickDown()
        {
            if (!_downed) return;

            var gm = GameManager.instance;
            if (gm != null)
            {
                string scene = gm.sceneName ?? string.Empty;
                if (scene != _downScene)
                {
                    // The room changed under a downed player: the down cannot continue.
                    SendExpire();
                    if (_downed) EndDown(backToCocoon: false);
                    return;
                }
            }

            // The host orders the down: until its echo arrives, repeat the request so a single
            // dropped/early packet cannot leave the downed player waiting forever.
            if (!_host && !_window.Accepted)
            {
                _downResendAt -= Time.unscaledDeltaTime;
                if (_downResendAt <= 0f)
                {
                    _downResendAt = 1f;
                    SendRaw(BuildDownRequest(LocalId(), LocalSceneHash(), fresh: false));
                }
            }

            // 0 = no window: the down lasts until a friend frees it or the player lets go.
            _letGoHeld = JumpHeld() ? _letGoHeld + Time.unscaledDeltaTime : 0f;
            bool over = RebindRule.LetGo(_letGoHeld) || _window.IsWindowOver(Time.unscaledTimeAsDouble);
            if (!over || _window.ExpiredPending) return;

            bool endsNow = _window.RequestEnd();
            SendExpire();
            if (endsNow && _downed) EndDown(backToCocoon: true);
        }

        /// <summary>
        /// A down lasts only while a friend is up in the room. When the last one leaves
        /// (scene change, not death — death triggers the team wipe at once), the down ends
        /// after a short grace so a blip does not kill the player.
        /// </summary>
        private void TickFriendPresence()
        {
            if (!_downed && !_watchActive) { _noFriendSeconds = 0f; return; }
            if (HasFriendUp()) { _noFriendSeconds = 0f; return; }
            _noFriendSeconds += Time.unscaledDeltaTime;
            if (_noFriendSeconds < 2f) return;
            _noFriendSeconds = 0f;

            if (_watchActive)
            {
                StartRealDeathCore(HeroController.instance, backToCocoon: false);
                return;
            }
            if (_downed)
            {
                // No friend left to free this cocoon (also covers a client whose down the host
                // never echoed): the down cannot last, the death goes on.
                SendExpire();
                if (_downed) EndDown(backToCocoon: true);
            }
        }

        private void SendExpire()
        {
            if (_host)
            {
                BroadcastNews(_rooms.Expired(LocalId()));
            }
            else
            {
                SendRaw(new RebindCocoonPacket
                {
                    Kind = (byte)RebindCocoonKind.Expired,
                    PlayerId = LocalId()
                });
            }
        }

        private void TickRescue()
        {
            if (_downed) return;
            var hero = HeroController.SilentInstance;
            if (hero == null) return;

            bool binding = hero.cState != null && hero.cState.isBinding;
            if (binding && !_wasBinding)
            {
                if (FriendAtCocoon(hero) is { } target)
                {
                    _rescuing = target;
                    _heal = 0;
                    _bindDone = false;
                    var begun = new RebindCocoonPacket
                    {
                        Kind = (byte)RebindCocoonKind.Begun,
                        PlayerId = target,
                        SceneHash = LocalSceneHash()
                    };
                    if (_host)
                    {
                        HandleHostPacket(LocalId(), begun, RebindCocoonKind.Begun);
                        // The downed peer learns a Bind is under way (its window waits for it).
                        SendRaw(begun);
                    }
                    else
                    {
                        SendRaw(begun);
                    }
                    SilksongCoopPlugin.LogInfo($"[Rebind] Binding at player {target}'s cocoon");
                }
            }
            else if (!binding && _wasBinding && _rescuing.HasValue)
            {
                var target = _rescuing.Value;
                int healGiven = _heal;
                bool freed = _bindDone || healGiven > 0;
                byte heal = RebindRule.HealFor(freed, healGiven);
                _doneHeal = freed ? healGiven : 0;
                // Clear the rescue BEFORE the outcome goes out: the local news path calls
                // ForgetRemote(target) -> StopRescue(), which would otherwise hand the heal
                // back to this player as well (double heal) and zero the counter before the log.
                _rescuing = null;
                _heal = 0;
                _bindDone = false;
                var ended = new RebindCocoonPacket
                {
                    Kind = (byte)(freed ? RebindCocoonKind.Done : RebindCocoonKind.Failed),
                    PlayerId = target,
                    Heal = heal,
                    SceneHash = LocalSceneHash()
                };
                if (_host) HandleHostPacket(LocalId(), ended, ended.GetKind());
                else SendRaw(ended);
                SilksongCoopPlugin.LogInfo($"[Rebind] the Bind at player {target}'s cocoon {(freed ? $"freed them (heal {heal})" : "failed")}");
            }

            _wasBinding = binding;
        }

        private void TickRoomTracking()
        {
            var gm = GameManager.instance;
            var pd = PlayerData.instance;
            string? scene = gm != null ? gm.sceneName : null;
            _usage.ObserveRoom(scene, pd != null && pd.atBench);
        }

        private void TickRemoteCocoons()
        {
            if (_remoteCocoons.Count == 0) return;
            int localHash = LocalSceneHash();
            double now = Time.unscaledTimeAsDouble;
            var keys = new List<ulong>(_remoteCocoons.Keys);
            foreach (var id in keys)
            {
                if (!_remoteCocoons.TryGetValue(id, out var cocoon)) continue;
                // Safety net: a downed partner's window has long run out and no rescue is under
                // way — the cocoon must not stay on our screen frozen (the Ended news may have
                // been missed, e.g. a lost event after a scene change).
                if (cocoon.WindowSeconds > 0f && now - cocoon.SinceLocal > cocoon.WindowSeconds + 10.0 &&
                    _rescuing != id && !_rooms.IsRescueUnderWay(id))
                {
                    ForgetRemote(id);
                    continue;
                }
                bool show = cocoon.SceneHash == localHash;
                // Also re-show when the look's object is gone: a room reload unloads the cocoon
                // object while Visible stayed true, so the friend's cocoon vanished for good.
                bool lost = cocoon.Visible && !RebindLook.IsShowing(id);
                if (show && (!cocoon.Visible || lost))
                {
                    if (!cocoon.Visible || now - cocoon.LastShowTry >= 0.5)
                    {
                        cocoon.LastShowTry = now;
                        float passed = (float)Math.Max(0.0, now - cocoon.SinceLocal);
                        RebindLook.Show(id, cocoon.Position, cocoon.WindowSeconds, passed);
                        cocoon.Visible = true;
                    }
                }
                else if (!show && cocoon.Visible)
                {
                    RebindLook.Hide(id);
                    cocoon.Visible = false;
                }
            }
        }

        #endregion

        #region Wire

        private bool HandlePacket(NetworkPeerId peer, PacketHeader header, ref PacketReader reader)
        {
            RebindCocoonPacket packet;
            try
            {
                packet = RebindCocoonPacket.Deserialize(ref reader);
            }
            catch (Exception)
            {
                return false;
            }
            if (reader.Remaining != 0 || !RebindCocoonPacket.IsValid(in packet)) return false;
            if (_sessionService.SessionState?.IsConnected != true) return true;
            try
            {
                HandleRebindPacket(peer, packet);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] packet from {peer.Value} error: {ex.Message}");
            }
            return true;
        }

        private void HandleRebindPacket(NetworkPeerId peer, RebindCocoonPacket packet)
        {
            var kind = packet.GetKind();
            ulong senderId = peer.Value;

            if (_host)
            {
                HandleHostPacket(senderId, packet, kind);
                return;
            }

            if (kind == RebindCocoonKind.Down)
            {
                ulong id = packet.PlayerId != 0 ? packet.PlayerId : senderId;
                if (id == LocalId())
                {
                    if (!_downed || _window.Accepted) return;
                    // Host accepted the down: it is the ordering authority's window.
                    _window.Accept(packet.WindowSeconds);
                    return;
                }
                RegisterRemoteDown(id, packet.X, packet.Y, packet.SceneHash, packet.WindowSeconds, packet.PassedSeconds,
                    (packet.Flags & RebindCocoonFlags.DownFresh) != 0);
                return;
            }

            if (kind == RebindCocoonKind.Begun)
            {
                // A friend's Bind started at this player's cocoon: the window waits for it.
                if (_downed && packet.PlayerId == LocalId()) _window.BindBegun(senderId);
                return;
            }

            if (kind == RebindCocoonKind.Freed || kind == RebindCocoonKind.Ended || kind == RebindCocoonKind.Risen)
            {
                ulong targetId = packet.PlayerId != 0 ? packet.PlayerId : senderId;
                if (targetId == LocalId())
                {
                    // `_heroHeld` catches a lost down flag: the cocoon must never vanish while
                    // the hero is still held out of play.
                    if (!_downed && !_heroHeld) return;
                    if (kind == RebindCocoonKind.Ended)
                    {
                        if (_downed) EndDown(backToCocoon: true);
                        else Restore();
                    }
                    else
                    {
                        byte heal = kind == RebindCocoonKind.Freed ? (byte)Math.Min(byte.MaxValue, packet.Heal) : (byte)0;
                        Restore(heal);
                        if (heal > 0) _usage.RecordRescue();
                    }
                    return;
                }
                _deathCoordinator.HandleRebindOutcome(new NetworkPeerId(targetId),
                    freed: kind != RebindCocoonKind.Ended, heal: 0);
                if (kind != RebindCocoonKind.Ended) _freedAt[targetId] = Time.unscaledTimeAsDouble;
                ForgetRemote(targetId);
                return;
            }

            if (kind == RebindCocoonKind.Expired)
            {
                // A downed player's window ran out (they let go, the friend left, or they were
                // not rescued in time): their cocoon on our screen must go too.
                ulong expiredId = packet.PlayerId != 0 ? packet.PlayerId : senderId;
                if (expiredId != LocalId()) ForgetRemote(expiredId);
                return;
            }

            if (kind == RebindCocoonKind.Failed && packet.PlayerId == LocalId())
            {
                GiveBackRescueHeal();
            }
        }

        private void HandleHostPacket(ulong senderId, RebindCocoonPacket packet, RebindCocoonKind kind)
        {
            string roomKey = RoomKey(packet.SceneHash);
            switch (kind)
            {
                case RebindCocoonKind.Down:
                {
                    // A Down that just began (fresh) is always taken, even right after this
                    // player was freed: they fell again at once and need a new cocoon. Only a
                    // retry of an older down arriving right after the Freed is a stale duplicate
                    // that must not re-open the cocoon.
                    bool fresh = (packet.Flags & RebindCocoonFlags.DownFresh) != 0;
                    if (RebindRule.IgnoreDownAfterFreed(fresh, Time.unscaledTimeAsDouble,
                            _freedAt.TryGetValue(senderId, out var freedAt) ? freedAt : -1.0,
                            RebindRule.RestoreGraceSeconds))
                    {
                        SilksongCoopPlugin.LogInfo($"[Rebind] ignored a Down from player {senderId} right after their Freed");
                        break;
                    }
                    var news = _rooms.Down(senderId, roomKey, UpPeersInRoom(packet.SceneHash), packet.X, packet.Y);
                    bool accepted = false;
                    foreach (var item in news) if (item.Kind == RebindCocoonKind.Down) accepted = true;
                    if (accepted)
                    {
                        // The host's /set rebindtime rule owns the window: a guest's packet may
                        // carry an older value (sent before the rule reached it).
                        float windowSeconds = CoopRules.RebindTimeSeconds;
                        var sender = new NetworkPeerId(senderId);
                        _deathCoordinator.OnRemotePartnerDowned(sender, packet.X, packet.Y, windowSeconds);
                        RegisterRemoteDown(senderId, packet.X, packet.Y, packet.SceneHash, windowSeconds, packet.PassedSeconds, fresh);
                        var newsPacket = new RebindCocoonPacket
                        {
                            Kind = (byte)RebindCocoonKind.Down,
                            PlayerId = senderId,
                            X = packet.X,
                            Y = packet.Y,
                            PassedSeconds = packet.PassedSeconds,
                            WindowSeconds = windowSeconds,
                            SceneHash = packet.SceneHash,
                            Flags = fresh ? RebindCocoonFlags.DownFresh : (byte)0
                        };
                        // The downed peer learns its down was accepted (with the host's window);
                        // every other peer gets the cocoon of the room.
                        SendPacketTo(sender, newsPacket);
                        SendAllExcept(sender, newsPacket);
                    }
                    else
                    {
                        BroadcastNews(news);
                    }
                    break;
                }
                case RebindCocoonKind.Begun:
                    _rooms.Begun(senderId, packet.PlayerId);
                    if (_downed && packet.PlayerId == LocalId()) _window.BindBegun(senderId);
                    break;
                case RebindCocoonKind.Done:
                    BroadcastNews(_rooms.Done(senderId, packet.PlayerId, (byte)Math.Min(byte.MaxValue, packet.Heal), roomKey));
                    break;
                case RebindCocoonKind.Failed:
                    BroadcastNews(_rooms.Failed(senderId, packet.PlayerId));
                    break;
                case RebindCocoonKind.Expired:
                    BroadcastNews(_rooms.Expired(senderId));
                    break;
                case RebindCocoonKind.Risen:
                    BroadcastNews(_rooms.Risen(senderId));
                    break;
            }
        }

        /// <summary>Host: apply its own local view of ordered news and send it to every peer.</summary>
        private void BroadcastNews(List<RebindNews> news)
        {
            if (news == null || news.Count == 0) return;
            foreach (var item in news)
            {
                ApplyNewsLocally(item);
                // The news belongs to the room the cocoon is in (RebindNews.Scene is that
                // room's key = the scene hash string). The host may already be in another
                // scene when it orders a guest's Done/Expired/Risen; LocalSceneHash() would
                // put a foreign room on the wire.
                int sceneHash = int.TryParse(item.Scene, out int eventHash) ? eventHash : LocalSceneHash();
                SendRaw(new RebindCocoonPacket
                {
                    Kind = (byte)item.Kind,
                    PlayerId = item.Player,
                    Heal = item.Heal,
                    PassedSeconds = item.Passed,
                    // The host's own cocoon must reach every peer with its real position and
                    // window; without them the guest drew the host's cocoon at the origin.
                    X = item.X,
                    Y = item.Y,
                    WindowSeconds = item.Kind == RebindCocoonKind.Down ? CoopRules.RebindTimeSeconds : 0f,
                    SceneHash = sceneHash,
                    // A Down news always describes a down the host accepted: peers must show
                    // its cocoon even inside the grace after that player's Freed.
                    Flags = item.Kind == RebindCocoonKind.Down ? RebindCocoonFlags.DownFresh : (byte)0
                });
            }
        }

        private void ApplyNewsLocally(RebindNews item)
        {
            if (item.Kind == RebindCocoonKind.Freed || item.Kind == RebindCocoonKind.Ended)
            {
                if (item.Player == LocalId() && (_downed || _heroHeld))
                {
                    if (item.Kind == RebindCocoonKind.Ended)
                    {
                        if (_downed) EndDown(backToCocoon: true);
                        else Restore();
                    }
                    else
                    {
                        Restore(item.Heal);
                        if (item.Heal > 0) _usage.RecordRescue();
                    }
                    return;
                }
                _deathCoordinator.HandleRebindOutcome(new NetworkPeerId(item.Player),
                    freed: item.Kind == RebindCocoonKind.Freed, heal: item.Heal);
                if (item.Kind == RebindCocoonKind.Freed) _freedAt[item.Player] = Time.unscaledTimeAsDouble;
                ForgetRemote(item.Player);
                return;
            }

            if (item.Kind == RebindCocoonKind.Expired)
            {
                if (item.Player != LocalId()) ForgetRemote(item.Player);
                return;
            }

            if (item.Kind == RebindCocoonKind.Failed && item.Player == LocalId())
            {
                GiveBackRescueHeal();
            }
        }

        private void RegisterRemoteDown(ulong playerId, float x, float y, int sceneHash, float windowSeconds, ushort passedSeconds, bool fresh = false)
        {
            if (playerId == 0) return;
            // A stale/duplicated Down right after this player's Freed must not re-open the
            // cocoon on our screen (the freed player's cocoon must not flicker back). A down
            // that just began (fresh) is a real new cocoon and is always shown.
            if (RebindRule.IgnoreDownAfterFreed(fresh, Time.unscaledTimeAsDouble,
                    _freedAt.TryGetValue(playerId, out var freedAt) ? freedAt : -1.0,
                    RebindRule.RestoreGraceSeconds))
                return;
            // A duplicate/resent Down for the same cocoon must not restart the look's timer or
            // make the cocoon blink (the downed peer repeats its request until the echo arrives).
            if (_remoteCocoons.TryGetValue(playerId, out var existing) && existing.SceneHash == sceneHash) return;
            _remoteCocoons[playerId] = new RemoteCocoon
            {
                Position = new Vector3(x, y, 0f),
                SceneHash = sceneHash,
                WindowSeconds = windowSeconds,
                SinceLocal = Time.unscaledTimeAsDouble - passedSeconds,
                Visible = false
            };
            RebindLook.SetHeroPositionProvider(HeroPosition);
            TickRemoteCocoons();
        }

        private void ForgetRemote(ulong playerId)
        {
            if (playerId == 0) return;
            _remoteCocoons.Remove(playerId);
            RebindLook.Hide(playerId);
            if (_rescuing == playerId) StopRescue();
        }

        /// <summary>Queues a broadcast packet (pumped once per frame with retry).</summary>
        private void SendRaw(RebindCocoonPacket packet)
        {
            packet.Header = new PacketHeader(PacketType.RebindCocoon, NetworkChannels.World, ++_nextPacketSequence, NetworkClock.NowMs);
            if (_pendingOut.Count >= MaxPendingPackets) _pendingOut.RemoveAt(0);
            _pendingOut.Add(packet);
        }

        private void SendPacketTo(NetworkPeerId target, RebindCocoonPacket packet)
        {
            try
            {
                var transport = SilksongCoopPlugin.Instance?.ActiveTransport;
                if (transport == null || _sessionService.SessionState?.IsConnected != true) return;
                packet.Header = new PacketHeader(PacketType.RebindCocoon, NetworkChannels.World, ++_nextPacketSequence, NetworkClock.NowMs);
                PacketSender.SendTo(transport, target, packet, DeliveryMethod.ReliableOrdered, NetworkChannels.World,
                    OutPacketBudget, _menuUIProvider()?.Diagnostics, "[Rebind]");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] SendPacketTo error: {ex.Message}");
            }
        }

        private void SendAllExcept(NetworkPeerId except, RebindCocoonPacket packet)
        {
            try
            {
                var transport = SilksongCoopPlugin.Instance?.ActiveTransport;
                var session = _sessionService.SessionState;
                if (transport == null || session?.IsConnected != true) return;
                packet.Header = new PacketHeader(PacketType.RebindCocoon, NetworkChannels.World, ++_nextPacketSequence, NetworkClock.NowMs);
                foreach (var peer in session.RemotePeerIds)
                {
                    if (peer == except) continue;
                    PacketSender.SendTo(transport, peer, packet, DeliveryMethod.ReliableOrdered, NetworkChannels.World,
                        OutPacketBudget, _menuUIProvider()?.Diagnostics, "[Rebind]");
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] SendAllExcept error: {ex.Message}");
            }
        }

        private void PumpOut()
        {
            if (_pendingOut.Count == 0) return;
            if (Time.unscaledTime < _nextRetryAt) return;
            var transport = SilksongCoopPlugin.Instance?.ActiveTransport;
            if (transport == null || _sessionService.SessionState?.IsConnected != true) return;
            while (_pendingOut.Count > 0)
            {
                var packet = _pendingOut[0];
                if (!PacketSender.SendToAll(transport, packet, DeliveryMethod.ReliableOrdered, NetworkChannels.World,
                        OutPacketBudget, _menuUIProvider()?.Diagnostics, "[Rebind]"))
                {
                    _nextRetryAt = Time.unscaledTime + 0.25f;
                    return;
                }
                _pendingOut.RemoveAt(0);
            }
            _nextRetryAt = 0f;
        }

        #endregion

        #region Down end / rise

        /// <summary>Called by the revive coordinator before a team wipe starts its PlayerDead coroutine:
        /// when the local player is downed or watching, the game's own death runs instead (so the
        /// hero respawns with full health and no double PlayerDead is started).</summary>
        public bool TryHandleTeamWipeFromDown()
        {
            if (!_downed && !_watchActive && !_heroHeld) return false;
            _rooms.Clear();
            ClearRemoteCocoons();
            return StartRealDeathCore(HeroController.instance, backToCocoon: true);
        }

        /// <summary>
        /// Puts the restored hero back at a living health level: adds the rescue's heal and
        /// guarantees at least one mask so the game's death catch (health &lt;= 0) cannot kill
        /// the freed hero on the next frame, then starts the invulnerability window.
        /// </summary>
        private static void EnsureAliveAfterRestore(HeroController hero, int heal)
        {
            try
            {
                var pd = PlayerData.instance;
                int before = pd != null ? pd.health : 0;
                int add = RebindRule.RestoreHealth(before, heal, minMasks: 1);
                if (add > 0)
                {
                    try { hero.AddHealth(add); }
                    catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[Rebind] AddHealth after restore error: {ex.Message}"); }
                    // Another hook (e.g. a Bind counted for a friend) may have swallowed the
                    // heal: never leave the restored hero standing at zero health.
                    if (pd != null && pd.health <= 0)
                    {
                        pd.health = Math.Min(Math.Max(1, add), Math.Max(1, pd.maxHealth));
                        BroadcastRestoredHealth(pd);
                    }
                }
                StartInvulnerable(hero);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] EnsureAliveAfterRestore error: {ex.Message}");
            }
        }

        /// <summary>Tells the partner HUD the exact health the freed hero ended up with.</summary>
        private static void BroadcastRestoredHealth(PlayerData? pd = null)
        {
            try
            {
                pd ??= PlayerData.instance;
                if (pd != null) SilksongCoopPlugin.Instance?.VitalsSync?.OnLocalHealthGained(pd.health, pd.health);
            }
            catch { }
        }

        /// <summary>Marks the hero down (0 HP) for the partner HUD without waiting for the damage hook.</summary>
        private static void BroadcastDownVitals()
        {
            try { SilksongCoopPlugin.Instance?.VitalsSync?.OnLocalDamageTaken(0, 0); }
            catch { }
        }

        /// <summary>Puts the restored hero on safe ground next to a friend (or next to their last position).</summary>
        private static void PlaceHeroNearFriend(HeroController hero, (float x, float y)? friend)
        {
            RestoreHeroVisuals(hero);
            if (!friend.HasValue) return;
            float px = friend.Value.x + 1f;
            float py = friend.Value.y;
            try
            {
                var prober = SilksongCoopPlugin.Instance?.GroundProber;
                if (prober != null && prober.TryFindSafeGround(friend.Value.x, friend.Value.y, out float safeX, out float safeY))
                {
                    px = safeX;
                    py = safeY;
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] safe ground lookup error: {ex.Message}");
            }
            hero.transform.position = new Vector3(px, py, hero.transform.position.z);
            try { hero.Body.linearVelocity = Vector2.zero; } catch { }
        }

        /// <summary>A rescue Bind given up before it finished: what it healed so far goes to this player after all.</summary>
        private void StopRescue()
        {
            if (!_rescuing.HasValue) return;
            _rescuing = null;
            if (_heal > 0 && HeroController.SilentInstance is { } hero) hero.AddHealth(_heal);
            _heal = 0;
        }

        private void GiveBackRescueHeal()
        {
            if (_doneHeal <= 0) return;
            var own = HeroController.SilentInstance;
            if (own != null) own.AddHealth(_doneHeal);
            _doneHeal = 0;
        }

        /// <summary>The hero out of play where it stands: no damage, no control, no gravity, no hit box, not drawn.</summary>
        private static void HoldHero(HeroController hero, bool hideRenderers)
        {
            hero.SetDamageMode(GlobalEnums.DamageMode.NO_DAMAGE);
            hero.RelinquishControl();
            hero.AffectedByGravity(false);
            var body = hero.Body;
            if (body != null)
            {
                body.linearVelocity = Vector2.zero;
                body.bodyType = RigidbodyType2D.Kinematic;
            }
            HeroBox.Inactive = true;
            if (hideRenderers) ShowHero(hero, false);
        }

        /// <summary>The hero back in play after <see cref="HoldHero"/>.</summary>
        private static void RestoreHeroVisuals(HeroController hero)
        {
            var body = hero.Body;
            if (body != null)
            {
                body.linearVelocity = Vector2.zero;
                body.bodyType = RigidbodyType2D.Dynamic;
            }
            HeroBox.Inactive = false;
            ShowHero(hero, true);
            // The game's own fatal hit may have left a lock behind (a FSM that held control or
            // gravity around the hit): release every lock state BEFORE damage/control are
            // restored, otherwise the restored hero looks alive but stands locked.
            try { hero.RemoveLockStates(GlobalEnums.HeroLockStates.All); }
            catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[Rebind] clear locks error: {ex.Message}"); }
            hero.SetDamageMode(GlobalEnums.DamageMode.FULL_DAMAGE);
            try
            {
                if (hero.cState != null)
                {
                    hero.cState.dead = false;
                    hero.cState.hazardDeath = false;
                    hero.cState.recoiling = false;
                }
                hero.hero_state = GlobalEnums.ActorStates.idle;
                hero.heroBox?.HeroBoxNormal();
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] RestoreHeroVisuals state error: {ex.Message}");
            }
            hero.AffectedByGravity(true);
            if (!hero.IsGravityApplied)
            {
                hero.RemoveLockStates(GlobalEnums.HeroLockStates.GravityLocked);
                hero.AffectedByGravity(true);
            }
            hero.RegainControl(allowInput: true);
            if (hero.controlReqlinquished)
            {
                hero.RemoveLockStates(GlobalEnums.HeroLockStates.ControlLocked);
                hero.RegainControl(allowInput: true);
            }
            try { hero.StartAnimationControlToIdle(); } catch { }
            try { GameManager.instance?.cameraCtrl?.PositionToHero(forceDirect: false); } catch { }
        }

        private static HeroController? _hiddenHero;
        private static readonly List<Renderer> _hiddenRenderers = new List<Renderer>();

        /// <summary>
        /// Hides the hero's look while it is held out of play and brings it back afterwards.
        /// Hiding remembers exactly which renderers were on; showing switches only those back
        /// on. A blanket enable of every child renderer also turned on the sleeping attack
        /// effects — the nail slash meshes above all — and left a frozen white slash stuck to
        /// the hero after the revive (the game enables a slash only while its animation runs).
        /// </summary>
        private static void ShowHero(HeroController hero, bool shown)
        {
            if (!shown)
            {
                _hiddenRenderers.Clear();
                _hiddenHero = hero;
                foreach (var renderer in hero.GetComponentsInChildren<Renderer>(true))
                {
                    if (renderer == null || !renderer.enabled) continue;
                    _hiddenRenderers.Add(renderer);
                    renderer.enabled = false;
                }
                return;
            }

            if (ReferenceEquals(_hiddenHero, hero))
            {
                for (int i = 0; i < _hiddenRenderers.Count; i++)
                {
                    var renderer = _hiddenRenderers[i];
                    if (renderer == null) continue;
                    // A slash arc belongs to the attack logic, never to the hero's look
                    // (the NailAttackBase sits on the slash root, its renderer may be a child).
                    if (renderer.GetComponentInParent<NailAttackBase>() != null) continue;
                    renderer.enabled = true;
                }
                _hiddenRenderers.Clear();
                _hiddenHero = null;
                return;
            }

            // Nothing was hidden on this hero (it was rebuilt by a scene reload): switch on only
            // its body renderer, the way the game's own Respawn does. Drop a stale record of an
            // earlier hero so it never resurrects destroyed renderers later.
            _hiddenRenderers.Clear();
            _hiddenHero = null;
            var body = hero.GetComponent<MeshRenderer>();
            if (body != null) body.enabled = true;
        }

        private void EndDown(bool backToCocoon)
        {
            if (!_downed) return;
            StartRealDeathCore(HeroController.instance, backToCocoon);
        }

        /// <summary>
        /// Ends the down (cocoon or fight watch) and runs the game's own death: the hold is
        /// released, the hero put back at the death spot, and Die is started with the bypass
        /// flag set so the prefix lets this one through.
        /// </summary>
        private bool StartRealDeathCore(HeroController? hero, bool backToCocoon)
        {
            bool wasWatching = _watchActive;
            bool wasDown = _downed;
            _downed = false;
            _watchActive = false;
            _heroHeld = false;
            _letGoHeld = 0f;
            _restoredAt = -1.0;
            _window.Stop();
            _rescuing = null;
            _heal = 0;
            _bindDone = false;
            RebindLook.Hide(RebindLook.SelfId);

            if (wasWatching)
            {
                SilksongCoopPlugin.Instance?.ExitSpectatorMode();
            }

            // A held death (cocoon / watch / pending partner revive) becomes a real one: the
            // state goes back to Alive and the next PlayerDead hook is let through instead of
            // being suppressed back into spectator mode. TeamWipe keeps its state so its
            // single death path still runs.
            try { _deathCoordinator.PrepareForRealDeath(); }
            catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[Rebind] PrepareForRealDeath error: {ex.Message}"); }

            if (hero == null || hero.gameObject == null)
            {
                return false;
            }

            RestoreHeroVisuals(hero);
            if (backToCocoon && wasDown) hero.transform.position = RebindLook.SelfLastPosition;

            _takesDeathBypass = true;
            var routine = DeathCall(hero);
            if (routine != null) hero.StartCoroutine(routine);
            else _takesDeathBypass = false;
            SilksongCoopPlugin.LogInfo("[Rebind] no rescue: the death goes on");
            return routine != null;
        }

        private static IEnumerator? DeathCall(HeroController hero)
        {
            try
            {
                var method = AccessTools.Method(typeof(HeroController), "Die");
                if (method == null) return null;
                var deathTypes = typeof(HeroController).GetNestedType("DeathTypes", System.Reflection.BindingFlags.NonPublic);
                object normal = deathTypes != null ? Enum.ToObject(deathTypes, 0) : (object)false;
                return (IEnumerator?)method.Invoke(hero, new object[] { false, normal });
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] DeathCall error: {ex.Message}");
                return null;
            }
        }

        /// <summary>The down ended without a death (freed or risen): hero back in play, cocoon hidden, latch cleared.</summary>
        private void Restore(byte heal = 0)
        {
            bool wasDown = _downed;
            _downed = false;
            _heroHeld = false;
            _letGoHeld = 0f;
            _noFriendSeconds = 0f;
            _window.Stop();
            RebindLook.Hide(RebindLook.SelfId);
            _rescuing = null;
            _heal = 0;
            _bindDone = false;
            _restoredAt = Time.unscaledTimeAsDouble;
            int healthBefore = PlayerData.instance != null ? PlayerData.instance.health : 0;
            var hero = HeroController.SilentInstance;
            if (hero != null && hero.gameObject != null)
            {
                RestoreHeroVisuals(hero);
                ReviveLifecycleCoordinator.DestroyLeftoverDeathEffects();
                try
                {
                    if (hero.cState != null && hero.cState.isPaused) hero.UnPause();
                }
                catch { }
                // Always alive with at least one mask (Freed/Ended/Risen alike): a hero
                // restored at 0 health is caught by the death catch on the next frame,
                // which hid the cocoon only for a moment and brought it straight back.
                EnsureAliveAfterRestore(hero, heal);
                // Freed/Ended/Risen: the AddHealth hook does not fire when the restore added 0
                // masks (heal == 0 and still above zero), so broadcast the final health explicitly.
                BroadcastRestoredHealth();
                AnnounceAlive(hero.transform.position.x, hero.transform.position.y);
            }
            else
            {
                HeroBox.Inactive = false;
                try { _deathCoordinator.LeaveDowned(); } catch { }
            }
            int healthAfter = PlayerData.instance != null ? PlayerData.instance.health : -1;
            SilksongCoopPlugin.LogInfo(
                $"[Rebind] freed: hero back in play (wasDown={wasDown}, heal={heal}, health {healthBefore}->{healthAfter})");
        }

        /// <summary>Marks the local player alive again for the death lifecycle and every peer (clone shown, partner counts us up).</summary>
        private void AnnounceAlive(float x, float y)
        {
            try { _deathCoordinator.ConfirmReviveAtPartner(x, y); }
            catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[Rebind] ConfirmReviveAtPartner error: {ex.Message}"); }
            try { _sessionService.SessionState?.ReturnToActive(); }
            catch { }
        }

        private static void StartInvulnerable(HeroController? hero)
        {
            try
            {
                if (hero != null)
                {
                    float reviveInvul = 0f;
                    try { reviveInvul = SilksongCoopPlugin.Instance?.ReviveInvulnerabilityConfig?.Value ?? 0f; } catch { }
                    // Same protection as the revive at a partner: a friend freed in the middle
                    // of a fight must not be cut down again before they can move (that opened
                    // another cocoon at once and the rescue went in circles).
                    float duration = RebindRule.RestoreInvulnerability(hero.INVUL_TIME, reviveInvul);
                    AccessTools.Method(typeof(HeroController), "StartInvulnerable")?
                        .Invoke(hero, new object[] { duration });
                    _invulnWatchdogHero = hero;
                    _invulnWatchdogUntil = Time.unscaledTime + Math.Max(1f, duration) + 3f;
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] StartInvulnerable error: {ex.Message}");
            }
        }

        /// <summary>
        /// Safety net for the game's own Invulnerable() coroutine started by StartInvulnerable:
        /// if it is lost (hero reloaded mid-window), cState.invulnerable stays true and
        /// hazardInvulnRoutine non-null forever, so the restored hero never takes damage again.
        /// Once the window's duration plus a generous margin has passed, clear the stuck flag.
        /// </summary>
        private static void TickInvulnerabilityWatchdog()
        {
            if (_invulnWatchdogHero == null) return;
            if (Time.unscaledTime < _invulnWatchdogUntil) return;
            var hero = _invulnWatchdogHero;
            _invulnWatchdogHero = null;
            try
            {
                if (hero == null || hero.gameObject == null || hero.cState == null) return;
                if (!hero.cState.invulnerable) return;
                hero.cState.invulnerable = false;
                hero.cState.recoiling = false;
                try { hero.GetComponent<InvulnerablePulse>()?.StopInvulnerablePulse(); } catch { }
                try
                {
                    var field = AccessTools.Field(typeof(HeroController), "hazardInvulnRoutine");
                    if (field != null && field.GetValue(hero) != null) field.SetValue(hero, null);
                }
                catch { }
                SilksongCoopPlugin.LogInfo("[Rebind] cleared a stuck invulnerability window after restore");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] invulnerability watchdog error: {ex.Message}");
            }
        }

        #endregion

        #region Boss fight watch

        private bool StartFightWatch(HeroController hero)
        {
            // Mark the fall in the death lifecycle first (partner sees us down, team-wipe
            // detection works), then hold the round and enter the existing spectator mode for
            // the camera, colliders and renderers. The countdown is held until FightWon/Lost.
            _deathCoordinator.HoldSpectatingCountdown = true;
            bool suppressed = _deathCoordinator.OnLocalPlayerDied(hero.transform.position.x, hero.transform.position.y);
            if (!suppressed)
            {
                _deathCoordinator.HoldSpectatingCountdown = false;
                return false;
            }
            bool entered = SilksongCoopPlugin.Instance?.TryEnterSpectatorMode() == true;
            if (!entered)
            {
                try { _deathCoordinator.PrepareForRealDeath(); } catch { }
                return false;
            }
            _watchActive = true;
            _heroHeld = true;
            _downScene = GameManager.instance != null ? GameManager.instance.sceneName ?? string.Empty : string.Empty;
            HoldHero(hero, hideRenderers: false);
            CoopChat.ShowSystem(Loc.T("You are down — watching your partner"));
            SilksongCoopPlugin.LogInfo("[Rebind] down in a boss fight: watching");
            return true;
        }

        private void OnFightWon(string bossKey)
        {
            try
            {
                if (_downed)
                {
                    // A cocoon still waiting when the fight is won is opened: back next to a friend.
                    SilksongCoopPlugin.LogInfo($"[Rebind] FightWon key='{bossKey}' while downed: rising");
                    RiseForWin();
                    return;
                }
                if (!_watchActive) return;
                SilksongCoopPlugin.LogInfo($"[Rebind] FightWon key='{bossKey}' while watching: back in");
                ComeBackFromWatch();
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] FightWon error: {ex.Message}");
            }
        }

        private void OnFightLost(string bossKey)
        {
            try
            {
                if (SilksongCoopPlugin.Instance?.DeathCoordinator?.CurrentState == DeathState.TeamWipe)
                {
                    // The team wipe handler (ReviveLifecycleCoordinator.TriggerTeamWipe) runs
                    // TryHandleTeamWipeFromDown -> StartRealDeathCore; starting another death
                    // here would run two PlayerDead paths at once.
                    return;
                }
                if (_downed)
                {
                    // Everyone is down: the cocoon is no rescue after all.
                    SilksongCoopPlugin.LogInfo($"[Rebind] FightLost key='{bossKey}' while downed: the death goes on");
                    SendExpire();
                    if (_downed) EndDown(backToCocoon: true);
                    return;
                }
                if (!_watchActive) return;
                SilksongCoopPlugin.LogInfo($"[Rebind] FightLost key='{bossKey}' while watching: the death goes on");
                StartRealDeathCore(HeroController.instance, backToCocoon: false);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] FightLost error: {ex.Message}");
            }
        }

        private void OnFightStarted(string bossKey)
        {
            try
            {
                _usage.ResetForFight();
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] FightStarted error: {ex.Message}");
            }
        }

        private void ComeBackFromWatch()
        {
            var hero = HeroController.instance;
            _watchActive = false;
            _heroHeld = false;
            _restoredAt = Time.unscaledTimeAsDouble;
            _deathCoordinator.HoldSpectatingCountdown = false;
            SilksongCoopPlugin.Instance?.ExitSpectatorMode();

            if (hero != null && hero.gameObject != null)
            {
                var friend = FriendInRoom();
                PlaceHeroNearFriend(hero, friend);
                RefillAndSync(hero);
                // Same protection as every other way back in: a leftover lethal tick in the
                // frames after the win must not open a fresh cocoon or kill the returned hero.
                EnsureAliveAfterRestore(hero, 0);
                AnnounceAlive(hero.transform.position.x, hero.transform.position.y);
            }
            else
            {
                try { _deathCoordinator.PrepareForRealDeath(); } catch { }
            }
            CoopChat.ShowSystem(Loc.T("The boss was beaten: back in"));
            SilksongCoopPlugin.LogInfo("[Rebind] the boss was beaten: back in");
        }

        private void RiseForWin()
        {
            var hero = HeroController.instance;
            var friend = FriendInRoom();
            ulong localId = LocalId();
            _downed = false;
            _heroHeld = false;
            _letGoHeld = 0f;
            _noFriendSeconds = 0f;
            _window.Stop();
            _rescuing = null;
            _heal = 0;
            _bindDone = false;
            _restoredAt = Time.unscaledTimeAsDouble;
            RebindLook.Hide(RebindLook.SelfId);

            if (hero != null && hero.gameObject != null)
            {
                PlaceHeroNearFriend(hero, friend);
                RefillAndSync(hero);
                EnsureAliveAfterRestore(hero, 0);
                AnnounceAlive(hero.transform.position.x, hero.transform.position.y);
            }
            else
            {
                try { _deathCoordinator.PrepareForRealDeath(); } catch { }
            }

            if (_host) BroadcastNews(_rooms.Risen(localId));
            else SendRaw(new RebindCocoonPacket { Kind = (byte)RebindCocoonKind.Risen, PlayerId = localId });
            SilksongCoopPlugin.LogInfo("[Rebind] the boss was beaten while down: back in");
        }

        private static void RefillAndSync(HeroController hero)
        {
            try { hero.RefillHealthToMax(); }
            catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[Rebind] RefillHealthToMax error: {ex.Message}"); }
            try
            {
                var pd = PlayerData.instance;
                if (pd != null) SilksongCoopPlugin.Instance?.VitalsSync?.OnLocalHealthGained(pd.health, pd.health);
            }
            catch { }
        }

        #endregion

        #region Helpers

        private ulong LocalId() => _sessionService.SessionState?.LocalPeerId?.Value ?? 0;

        private static int LocalSceneHash() => GameManager.instance != null ? GameManager.instance.sceneNameHash : 0;

        private static string RoomKey(int sceneHash) => sceneHash.ToString();

        private static bool JumpHeld()
        {
            try
            {
                var input = InputHandler.Instance;
                if (input == null || input.inputActions?.Jump == null) return false;
                return input.inputActions.Jump.IsPressed;
            }
            catch
            {
                return false;
            }
        }

        private ulong? FriendAtCocoon(HeroController hero)
        {
            int localHash = LocalSceneHash();
            var at = hero.transform.position;
            foreach (var pair in _remoteCocoons)
            {
                if (pair.Value.SceneHash != localHash) continue;
                var d = pair.Value.Position - at;
                if (RebindRule.AtCocoon(d.x, d.y)) return pair.Key;
            }
            return null;
        }

        private bool HasFriendUp()
        {
            var session = _sessionService.SessionState;
            if (session?.IsConnected != true) return false;
            var cloneSpawner = SilksongCoopPlugin.Instance?.CloneSpawner;
            if (cloneSpawner == null) return false;
            foreach (var peer in session.RemotePeerIds)
            {
                if (!_deathCoordinator.IsRemotePeerAlive(peer)) continue;
                if (_deathCoordinator.IsRemotePeerDowned(peer)) continue;
                if (!cloneSpawner.IsRemoteInSameScene(peer)) continue;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Players that are up in the room of the down (<paramref name="sceneHash"/>): the local
        /// player only when standing in that room, and every alive remote peer whose clone is in
        /// it. Matches the <see cref="HasFriendUp"/> rule a downed client applies itself.
        /// </summary>
        private List<ulong> UpPeersInRoom(int sceneHash)
        {
            var result = new List<ulong>();
            var session = _sessionService.SessionState;
            if (session?.IsConnected != true) return result;
            ulong localId = LocalId();
            if (!_downed && !_watchActive && localId != 0 && LocalSceneHash() == sceneHash) result.Add(localId);
            var cloneSpawner = SilksongCoopPlugin.Instance?.CloneSpawner;
            foreach (var peer in session.RemotePeerIds)
            {
                if (!_deathCoordinator.IsRemotePeerAlive(peer)) continue;
                if (_deathCoordinator.IsRemotePeerDowned(peer)) continue;
                if (cloneSpawner != null && !cloneSpawner.IsRemoteInSameScene(peer)) continue;
                result.Add(peer.Value);
            }
            return result;
        }

        private (float x, float y)? FriendInRoom()
        {
            var session = _sessionService.SessionState;
            if (session?.IsConnected != true) return null;
            var cloneSpawner = SilksongCoopPlugin.Instance?.CloneSpawner;
            if (cloneSpawner == null) return null;
            foreach (var peer in session.RemotePeerIds)
            {
                if (_deathCoordinator.IsRemotePeerDowned(peer)) continue;
                if (!cloneSpawner.IsRemoteInSameScene(peer)) continue;
                if (cloneSpawner.TryGetRemotePosition(peer, out float px, out float py)) return (px, py);
            }
            return null;
        }

        private static Vector3 HeroPosition()
        {
            var hero = HeroController.instance;
            if (hero == null || hero.gameObject == null) return Vector3.zero;
            return hero.transform.position;
        }

        #endregion
    }
}
