using System;
using System.Collections;
using System.Threading;
using BepInEx.Configuration;
using SilksongCoop.Core.Localization;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Revive;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.Clones;
using SilksongCoop.Mod.Services;
using SilksongCoop.Mod.State;
using SilksongCoop.Mod.UI;
using UnityEngine;

namespace SilksongCoop.Mod.Coordinators
{
    /// <summary>
    /// Coordinates death lifecycle, spectator mode, partner revive, and team wipe flows.
    /// Implements IReviveGameplayActions to decouple revive logic from the main plugin.
    /// </summary>
    public sealed class ReviveLifecycleCoordinator : IReviveGameplayActions, ISyncOrchestrator, IDisposable
    {
        private readonly ISessionService _sessionService;
        private readonly DeathLifecycleCoordinator _deathCoordinator;
        private readonly IGroundProber _groundProber;
        private readonly Func<RemoteHornetSpawner?> _cloneSpawnerProvider;
        private readonly Func<CoopMenuUI?> _menuUIProvider;
        private readonly MonoBehaviour _coroutineRunner;
        private readonly ConfigEntry<float>? _reviveCooldownConfig;
        private readonly ConfigEntry<float>? _reviveHealthPercentConfig;
        private readonly ConfigEntry<float>? _reviveInvulnerabilityConfig;

        private readonly SpectatorState _spectator = new SpectatorState();
        private bool _reviveInvulnerabilityActive;
        private float _reviveInvulnerabilityDeadline = -1f;
        private float _nextDeathEffectSweepAt;
        private int _teamWipeInProgress;
        private bool _insidePlayerDeadHook;
        private bool _spectatorCameraFollow = true;

        public SpectatorState Spectator => _spectator;
        public bool IsReviveInvulnerabilityActive
        {
            get => _reviveInvulnerabilityActive;
            set => _reviveInvulnerabilityActive = value;
        }
        public bool IsTeamWipeInProgress => Volatile.Read(ref _teamWipeInProgress) != 0;
        public bool SpectatorCameraFollow
        {
            get => _spectatorCameraFollow;
            set => _spectatorCameraFollow = value;
        }

        public ReviveLifecycleCoordinator(
            ISessionService sessionService,
            DeathLifecycleCoordinator deathCoordinator,
            IGroundProber groundProber,
            Func<RemoteHornetSpawner?> cloneSpawnerProvider,
            Func<CoopMenuUI?> menuUIProvider,
            MonoBehaviour coroutineRunner,
            ConfigEntry<float>? reviveCooldownConfig = null,
            ConfigEntry<float>? reviveHealthPercentConfig = null,
            ConfigEntry<float>? reviveInvulnerabilityConfig = null)
        {
            _sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
            _deathCoordinator = deathCoordinator ?? throw new ArgumentNullException(nameof(deathCoordinator));
            _groundProber = groundProber ?? throw new ArgumentNullException(nameof(groundProber));
            _cloneSpawnerProvider = cloneSpawnerProvider ?? throw new ArgumentNullException(nameof(cloneSpawnerProvider));
            _menuUIProvider = menuUIProvider ?? throw new ArgumentNullException(nameof(menuUIProvider));
            _coroutineRunner = coroutineRunner ?? throw new ArgumentNullException(nameof(coroutineRunner));
            _reviveCooldownConfig = reviveCooldownConfig;
            _reviveHealthPercentConfig = reviveHealthPercentConfig;
            _reviveInvulnerabilityConfig = reviveInvulnerabilityConfig;
        }

        public void Initialize() { }

        public void OnSessionStarted(bool isHost)
        {
            ResetTeamWipeLatch();
            _reviveInvulnerabilityActive = false;
            _insidePlayerDeadHook = false;
            _spectatorCameraFollow = true;
            if (_spectator.IsActive)
            {
                ExitSpectatorMode();
            }
            _deathCoordinator.AbandonForSessionEnd();
        }

        public void OnSessionEnded()
        {
            ResetTeamWipeLatch();
            _reviveInvulnerabilityActive = false;
            _insidePlayerDeadHook = false;
            if (_spectator.IsActive)
            {
                ExitSpectatorMode();
            }
        }

        public void Dispose()
        {
            OnSessionEnded();
        }

        public void Update()
        {
            TickReviveInvulnerabilityWatchdog();
            TickStaleDeathEffects();
            try
            {
                var session = _sessionService.SessionState;
                var remotePeers = session?.RemotePeerIds;

                // If spectating, tether the camera to a living partner. The
                // coordinator prefers a living peer's position when several exist.
                // Rebind: a downed player in their cocoon keeps the camera on the cocoon; a
                // fight-watch (also Spectating, with the spectator active) follows the partner.
                if (_deathCoordinator != null &&
                    _deathCoordinator.CurrentState == DeathState.Spectating &&
                    _spectator.IsActive &&
                    _spectatorCameraFollow &&
                    RebindCoordinator.Instance?.BlocksSpectatorCameraFollow != true &&
                    remotePeers != null && remotePeers.Count > 0)
                {
                    // Follow the partner actually selected for the revive; otherwise only a
                    // living partner in this same room (never a peer from another scene or a
                    // stale position of a hidden clone — the camera just holds where it is).
                    float targetX;
                    float targetY;
                    bool hasTarget;
                    if (_deathCoordinator.ReviveTargetPeer.HasValue)
                    {
                        (targetX, targetY) = _deathCoordinator.ReviveTargetPosition;
                        hasTarget = true;
                    }
                    else
                    {
                        hasTarget = _deathCoordinator.TryGetSameSceneLivingPartnerPosition(out targetX, out targetY);
                    }
                    var camTarget = GameManager.instance?.cameraCtrl?.camTarget;
                    if (hasTarget && camTarget != null)
                    {
                        var curPos = camTarget.transform.position;
                        camTarget.transform.position = new Vector3(targetX, targetY, curPos.z);
                    }
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[ReviveCoordinator] Error updating spectator follow: {ex.Message}");
            }
        }

        public void ResetTeamWipeLatch()
        {
            Interlocked.Exchange(ref _teamWipeInProgress, 0);
        }

        public void BeginPlayerDeadHook() => _insidePlayerDeadHook = true;
        public void EndPlayerDeadHook() => _insidePlayerDeadHook = false;

        public void EnterSpectatorMode() => TryEnterSpectatorMode();

        public bool TryEnterSpectatorMode()
        {
            try
            {
                var hero = HeroController.instance;
                if (hero == null || hero.gameObject == null) return false;

                hero.AffectedByGravity(false);
                hero.RelinquishControl();
                try
                {
                    var body = hero.Body;
                    if (body != null)
                    {
                        body.linearVelocity = Vector2.zero;
                        body.angularVelocity = 0f;
                        body.bodyType = RigidbodyType2D.Kinematic;
                    }
                    HeroBox.Inactive = true;
                    hero.SetDamageMode(GlobalEnums.DamageMode.NO_DAMAGE);
                }
                catch (Exception ex)
                {
                    SilksongCoopPlugin.LogWarn($"[ReviveCoordinator] Failed holding the hero body: {ex.Message}");
                }

                if (!_spectator.IsActive)
                {
                    _spectator.DisabledColliders.Clear();
                    _spectator.DisabledRenderers.Clear();
                }

                // HIGH-01: Disable colliders so invisible dead body doesn't block path or take hits
                foreach (var col in hero.gameObject.GetComponentsInChildren<Collider2D>())
                {
                    if (col != null && col.enabled)
                    {
                        col.enabled = false;
                        _spectator.DisabledColliders.Add(col);
                    }
                }

                foreach (var ren in hero.gameObject.GetComponentsInChildren<Renderer>())
                {
                    if (ren != null && ren.enabled)
                    {
                        ren.enabled = false;
                        _spectator.DisabledRenderers.Add(ren);
                    }
                }

                _spectator.IsActive = true;

                // Tether CameraTarget to free mode so it can smoothly follow remote partner
                var camTarget = GameManager.instance?.cameraCtrl?.camTarget;
                camTarget?.StartFreeMode(false);

                _sessionService.SessionState?.SetSpectating();
                try
                {
                    // Show the partner as 0 HP right away: deaths that skip the TakeDamage hook
                    // (scripted kills, suppressed Rebind deaths) otherwise leave the old value.
                    SilksongCoopPlugin.Instance?.VitalsSync?.OnLocalDamageTaken(0, 0);
                }
                catch (Exception ex)
                {
                    SilksongCoopPlugin.LogWarn($"[ReviveCoordinator] Failed to sync death vitals: {ex.Message}");
                }
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogError($"[ReviveCoordinator] Failed entering spectator mode: {ex.Message}\n{ex.StackTrace}");
                ExitSpectatorMode();
                return false;
            }
        }

        public void ExitSpectatorMode()
        {
            try
            {
                var hero = HeroController.instance;
                if (hero != null && hero.gameObject != null)
                {
                    try
                    {
                        var body = hero.Body;
                        if (body != null)
                        {
                            body.linearVelocity = Vector2.zero;
                            body.bodyType = RigidbodyType2D.Dynamic;
                        }
                        HeroBox.Inactive = false;
                    }
                    catch { }
                    try { hero.RemoveLockStates(GlobalEnums.HeroLockStates.All); } catch { }
                    try { hero.SetDamageMode(GlobalEnums.DamageMode.FULL_DAMAGE); } catch { }
                    try
                    {
                        if (hero.cState != null)
                        {
                            hero.cState.dead = false;
                            hero.cState.hazardDeath = false;
                            hero.cState.hazardRespawning = false;
                            hero.cState.recoiling = false;
                        }
                        hero.hero_state = GlobalEnums.ActorStates.idle;
                        hero.heroBox?.HeroBoxNormal();
                    }
                    catch { }
                    hero.AffectedByGravity(true);
                    try
                    {
                        if (!hero.IsGravityApplied)
                        {
                            hero.RemoveLockStates(GlobalEnums.HeroLockStates.GravityLocked);
                            hero.AffectedByGravity(true);
                        }
                    }
                    catch { }
                    hero.RegainControl(allowInput: true);
                    try
                    {
                        if (hero.controlReqlinquished)
                        {
                            hero.RemoveLockStates(GlobalEnums.HeroLockStates.ControlLocked);
                            hero.RegainControl(allowInput: true);
                        }
                    }
                    catch { }
                    try { hero.StartAnimationControlToIdle(); } catch { }
                    RestoreSpectatorComponents();
                }

                _spectator.IsActive = false;
                var camTarget = GameManager.instance?.cameraCtrl?.camTarget;
                camTarget?.EndFreeMode();
                GameManager.instance?.cameraCtrl?.PositionToHero(forceDirect: false);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[ReviveCoordinator] Failed exiting spectator mode: {ex.Message}");
            }
        }

        public void RestoreSpectatorComponents()
        {
            for (int i = 0; i < _spectator.DisabledColliders.Count; i++)
            {
                var col = _spectator.DisabledColliders[i];
                if (col != null) col.enabled = true;
            }
            _spectator.DisabledColliders.Clear();

            for (int i = 0; i < _spectator.DisabledRenderers.Count; i++)
            {
                var ren = _spectator.DisabledRenderers[i];
                if (ren != null) ren.enabled = true;
            }
            _spectator.DisabledRenderers.Clear();
        }

        public void ReviveAtPartner(float x, float y)
        {
            TryReviveAtPartner(x, y, targetPeer: null);
        }

        public bool TryReviveAtPartner(float x, float y, NetworkPeerId? targetPeer)
        {
            try
            {
                var hero = HeroController.instance;
                if (hero == null || hero.gameObject == null)
                {
                    return CompletePartnerReviveFallback(null, "HeroController or gameObject is null");
                }

                var session = _sessionService.SessionState;
                NetworkPeerId? scenePeer = targetPeer ?? _deathCoordinator.ReviveTargetPeer;
                if (!scenePeer.HasValue && session != null)
                {
                    // Prefer any available living partner in this scene (3+ player sessions).
                    var peerList = session.RemotePeerIds;
                    for (int i = 0; i < peerList.Count; i++)
                    {
                        if (IsReviveTargetAvailable(peerList[i]))
                        {
                            scenePeer = peerList[i];
                            break;
                        }
                    }
                    if (!scenePeer.HasValue && session.RemotePeerId != null)
                        scenePeer = session.RemotePeerId.Value;
                }

                if (targetPeer.HasValue && !IsReviveTargetAvailable(targetPeer.Value))
                {
                    return CompletePartnerReviveFallback(
                        Loc.T("Partner is unavailable — reviving at the last bench."),
                        $"selected peer {targetPeer.Value} is no longer alive/connected");
                }

                var cloneSpawner = _cloneSpawnerProvider();
                if (cloneSpawner != null && scenePeer.HasValue &&
                    !cloneSpawner.IsRemoteInSameScene(scenePeer.Value))
                {
                    return CompletePartnerReviveFallback(
                        Loc.T("Partner is in another room — reviving at the last bench."),
                        $"partner {scenePeer.Value} is in a different scene");
                }

                if (_groundProber == null || !_groundProber.TryFindSafeGround(x, y, out float safeX, out float safeY))
                {
                    return CompletePartnerReviveFallback(
                        Loc.T("No safe ground near partner — reviving at the last bench."),
                        $"Safe ground prober failed near ({x:F1}, {y:F1})");
                }

                Vector2 spawnPos = new Vector2(safeX, safeY);

                hero.transform.position = new Vector3(spawnPos.x, spawnPos.y, 0f);
                var rb = hero.GetComponent<Rigidbody2D>();
                if (rb != null)
                {
                    rb.linearVelocity = Vector2.zero;
                }

                var camTarget = GameManager.instance?.cameraCtrl?.camTarget;
                camTarget?.EndFreeMode();

                var pd = PlayerData.instance;
                if (pd != null)
                {
                    hero.MaxHealthKeepBlue();
                    float reviveHealthPercent = Math.Clamp(_reviveHealthPercentConfig?.Value ?? 0.5f, 0.1f, 1f);
                    int reviveHp = Math.Max(1, Math.Min(pd.maxHealth, (int)Math.Round(pd.maxHealth * reviveHealthPercent)));
                    pd.health = reviveHp;
                    pd.prevHealth = reviveHp;
                    pd.healthBlue = 0;
                    EventRegister.SendEvent(EventRegisterEvents.HeroHealed);
                    EventRegister.SendEvent(EventRegisterEvents.HealthUpdate);
                    SilksongCoopPlugin.Instance?.VitalsSync?.OnLocalHealthGained(reviveHp, pd.health);
                }

                RestoreSpectatorComponents();

                _spectator.IsActive = false;
                // Spectator mode held the hero with DamageMode.NO_DAMAGE (playerData.isInvincible):
                // Respawn() clears isInvincible but not the damage mode, so restore FULL_DAMAGE
                // here; the timed revive invulnerability below then applies HAZARD_ONLY itself.
                try { hero.SetDamageMode(GlobalEnums.DamageMode.FULL_DAMAGE); } catch { }
                hero.cState.dead = false;
                hero.cState.hazardDeath = false;
                hero.cState.recoiling = false;
                hero.hero_state = GlobalEnums.ActorStates.idle;
                hero.heroBox?.HeroBoxNormal();
                hero.AffectedByGravity(true);
                hero.RegainControl(allowInput: true);
                hero.StartAnimationControlToIdle();

                // Finish the restore with the game's own respawn sequence at the partner's
                // position. Die() turns the hero's renderer off, moves it to the Ignore
                // Raycast layer, makes the body kinematic and sets disablePause; the manual
                // lines above do not undo those, so the revived player stayed invisible, could
                // not act and was left on a frozen screen. HeroController.Respawn() undoes
                // all of it (cState reset, input, wake-up animation, HUD) exactly like a
                // bench respawn. cState.dead was cleared above so its full-heal branch does
                // not override the configured revive health percentage.
                var reviveSpawn = new GameObject("CoopReviveSpawnPoint");
                reviveSpawn.transform.position = new Vector3(spawnPos.x, spawnPos.y, 0f);
                float invulnerabilitySeconds = Math.Clamp(
                    _reviveInvulnerabilityConfig?.Value ?? SafeGroundSolver.InvulnerabilityDuration,
                    0f, 10f);
                // Only confirm the revive (PartnerReviveTrigger + ReturnToActive + invulnerability)
                // once the game's own Respawn has actually finished: announcing it before that
                // showed the clone to the partner too early and could leave a stuck hero when the
                // respawn failed.
                _coroutineRunner.StartCoroutine(RunReviveRespawn(hero, reviveSpawn, spawnPos, invulnerabilitySeconds));

                GameManager.instance?.cameraCtrl?.PositionToHero(forceDirect: false);
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogError($"[ReviveCoordinator] Failed reviving at partner: {ex.Message}\n{ex.StackTrace}");
                return CompletePartnerReviveFallback(null, $"revive threw: {ex.Message}");
            }
        }

        private IEnumerator RunReviveRespawn(HeroController hero, GameObject spawnMarker, Vector2 spawnPos, float invulnerabilitySeconds)
        {
            bool respawned = false;
            try
            {
                if (hero != null && hero.gameObject != null)
                {
                    var routine = hero.Respawn(spawnMarker.transform);
                    if (routine != null)
                    {
                        yield return hero.StartCoroutine(routine);
                        respawned = true;
                    }
                }
            }
            finally
            {
                if (spawnMarker != null) UnityEngine.Object.Destroy(spawnMarker);
            }

            if (!respawned)
            {
                CompletePartnerReviveFallback(
                    Loc.T("Partner revive failed — reviving at the last bench."),
                    "hero unavailable while Respawn was running");
                yield break;
            }

            // Respawn() only resets what it knows about; a death hit can leave a lock state
            // (no gravity / no control) or the hazard-respawn flag behind. Clear them so the
            // revived hero is really back in play (same rule as RebindCoordinator.Restore).
            if (hero != null)
            {
                try { hero.RemoveLockStates(GlobalEnums.HeroLockStates.All); } catch { }
                try { if (hero.cState != null) hero.cState.hazardRespawning = false; } catch { }
                try
                {
                    if (!hero.IsGravityApplied)
                    {
                        hero.RemoveLockStates(GlobalEnums.HeroLockStates.GravityLocked);
                        hero.AffectedByGravity(true);
                    }
                }
                catch { }
                try
                {
                    if (hero.controlReqlinquished)
                    {
                        hero.RemoveLockStates(GlobalEnums.HeroLockStates.ControlLocked);
                        hero.RegainControl(allowInput: true);
                    }
                }
                catch { }
                try { hero.StartAnimationControlToIdle(); } catch { }
                try { hero.heroBox?.HeroBoxNormal(); } catch { }
                try { hero.SetDamageMode(GlobalEnums.DamageMode.FULL_DAMAGE); } catch { }
                try
                {
                    if (hero.cState != null && hero.cState.isPaused) hero.UnPause();
                }
                catch { }
            }
            // Respawn does not unload the room: the game's death burst prefab (heroDeathPrefab)
            // spawned by Die() would stay frozen where the player died. Remove it now.
            DestroyLeftoverDeathEffects();

            // A death fade (or an aborted scene transition) can leave the screen fader
            // black; bring the picture back for an in-room revive that never reloads a scene.
            var gm = GameManager.instance;
            if (gm != null)
            {
                gm.FadeSceneIn();
            }

            _deathCoordinator.ConfirmReviveAtPartner(spawnPos.x, spawnPos.y);
            _sessionService.SessionState?.ReturnToActive();

            try
            {
                var pd = PlayerData.instance;
                if (pd != null)
                    SilksongCoopPlugin.Instance?.VitalsSync?.OnLocalHealthGained(pd.health, pd.health);
            }
            catch { }

            if (hero != null && hero.gameObject != null)
            {
                _coroutineRunner.StartCoroutine(ReviveInvulnerabilityRoutine(hero, invulnerabilitySeconds));
            }
        }

        public bool IsReviveTargetAvailable(NetworkPeerId peer)
        {
            if (_deathCoordinator != null && !_deathCoordinator.IsRemotePeerAlive(peer))
                return false;

            var session = _sessionService.SessionState;
            if (session?.IsConnected != true)
                return false;

            bool registered = false;
            var peers = session.RemotePeerIds;
            for (int i = 0; i < peers.Count; i++)
            {
                if (peers[i] == peer)
                {
                    registered = true;
                    break;
                }
            }
            if (!registered) return false;

            var cloneSpawner = _cloneSpawnerProvider();
            if (cloneSpawner != null && !cloneSpawner.IsRemoteInSameScene(peer))
                return false;

            return true;
        }

        public bool FallbackFromPartnerRevive(string? message, string reason) =>
            CompletePartnerReviveFallback(message == null ? null : Loc.Translate(Loc.Current, message), reason);

        private bool CompletePartnerReviveFallback(string? message, string reason)
        {
            SilksongCoopPlugin.LogWarn($"[ReviveCoordinator] Partner revive fallback: {reason}");
            if (message != null)
            {
                _menuUIProvider()?.SetStatusMessage(message);
            }

            ExitSpectatorMode();
            _deathCoordinator.FailReviveAtPartner();
            _deathCoordinator.BeginSoloBenchRespawn();
            return false;
        }

        public void TriggerTeamWipe()
        {
            if (Interlocked.CompareExchange(ref _teamWipeInProgress, 1, 0) != 0) return;

            try
            {
                _sessionService.SessionState?.SetTeamWipe();

                // Rebind: a hero held in a cocoon or a fight watch must go through the game's
                // own death (cState.dead, full heal on the bench respawn) — its Die coroutine
                // starts one PlayerDead through the normal hook, so do not start a second here.
                if (RebindCoordinator.Instance != null && RebindCoordinator.Instance.TryHandleTeamWipeFromDown())
                    return;

                var gm = GameManager.instance;
                if (gm != null)
                {
                    if (!_insidePlayerDeadHook)
                    {
                        gm.StartCoroutine(gm.PlayerDead(1.5f));
                    }
                }
                else
                {
                    Interlocked.Exchange(ref _teamWipeInProgress, 0);
                    SilksongCoopPlugin.LogWarn("[ReviveCoordinator] GameManager.instance is null during team wipe");
                }
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _teamWipeInProgress, 0);
                SilksongCoopPlugin.LogError($"[ReviveCoordinator] Failed triggering team wipe: {ex.Message}\n{ex.StackTrace}");
            }
        }

        public void OnBenchRespawnCompleted()
        {
            try
            {
                Interlocked.Exchange(ref _teamWipeInProgress, 0);

                // Rebind: the old down (cocoon or fight watch) and every remote cocoon are gone.
                RebindCoordinator.Instance?.OnBenchRespawnCompleted();

                if (_spectator.IsActive)
                {
                    _spectator.IsActive = false;
                    var heroRestore = HeroController.instance;
                    if (heroRestore != null && heroRestore.gameObject != null)
                    {
                        heroRestore.AffectedByGravity(true);
                        heroRestore.RegainControl(allowInput: true);
                        RestoreSpectatorComponents();
                    }
                }

                var camTarget = GameManager.instance?.cameraCtrl?.camTarget;
                camTarget?.EndFreeMode();

                _deathCoordinator.ResetAfterBenchRespawn();
                _deathCoordinator.BroadcastEpochSync();
                _sessionService.SessionState?.ReturnToActive();

                var hero = HeroController.instance;
                if (hero != null && hero.gameObject != null && hero.cState != null)
                {
                    hero.cState.dead = false;
                    hero.cState.hazardDeath = false;
                    try { hero.cState.hazardRespawning = false; } catch { }
                    try { hero.RemoveLockStates(GlobalEnums.HeroLockStates.All); } catch { }
                    try { hero.SetDamageMode(GlobalEnums.DamageMode.FULL_DAMAGE); } catch { }
                    try
                    {
                        if (hero.cState.isPaused) hero.UnPause();
                    }
                    catch { }
                }
                DestroyLeftoverDeathEffects();

                var pd = PlayerData.instance;
                // ReadyForRespawn fires before the scene reload: the hero is still dead here
                // (health == 0), so broadcasting now sent a bogus 0 HP. The restored value is
                // broadcast by the PlayerData.MaxHealth hook once HeroController.Respawn refills.
                if (pd != null && pd.health > 0)
                {
                    SilksongCoopPlugin.Instance?.VitalsSync?.OnLocalHealthGained(pd.health, pd.health);
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogError($"[ReviveCoordinator] Failed on bench respawn completed: {ex.Message}\n{ex.StackTrace}");
            }
        }

        private IEnumerator ReviveInvulnerabilityRoutine(HeroController hero, float duration)
        {
            _reviveInvulnerabilityActive = true;
            _reviveInvulnerabilityDeadline = Time.unscaledTime + Math.Max(0f, duration) + 3f;
            try
            {
                hero.SetDamageMode(GlobalEnums.DamageMode.HAZARD_ONLY);
                hero.cState.invulnerable = true;
                var pulse = hero.GetComponent<InvulnerablePulse>();
                try
                {
                    pulse?.StartInvulnerablePulse();
                }
                catch (Exception ex)
                {
                    SilksongCoopPlugin.LogWarn($"[ReviveCoordinator] Failed to start invulnerable pulse: {ex.Message}");
                }

                float elapsed = 0f;
                while (elapsed < duration)
                {
                    if (hero == null || hero.gameObject == null)
                        yield break;
                    yield return null;
                    elapsed += Time.unscaledDeltaTime;
                }
            }
            finally
            {
                _reviveInvulnerabilityActive = false;
                _reviveInvulnerabilityDeadline = -1f;
                // Always restore the damage mode and the flag, even if the routine was stopped
                // early (yield break, coroutine disposed, exception): otherwise the revived
                // player stays invulnerable with HAZARD_ONLY/NO_DAMAGE for the rest of the
                // session.
                if (hero != null && hero.gameObject != null)
                {
                    try { hero.GetComponent<InvulnerablePulse>()?.StopInvulnerablePulse(); } catch { }
                    try
                    {
                        if (hero.cState != null)
                        {
                            hero.cState.invulnerable = false;
                            hero.cState.recoiling = false;
                        }
                    }
                    catch { }
                    try { hero.SetDamageMode(GlobalEnums.DamageMode.FULL_DAMAGE); } catch { }
                }
            }
        }

        /// <summary>
        /// Safety net: if the timed revive invulnerability routine was lost while the flag
        /// stayed set, restore full damage once its duration plus a margin has passed.
        /// </summary>
        private void TickReviveInvulnerabilityWatchdog()
        {
            if (!_reviveInvulnerabilityActive) return;
            if (Time.unscaledTime < _reviveInvulnerabilityDeadline) return;
            _reviveInvulnerabilityActive = false;
            _reviveInvulnerabilityDeadline = -1f;
            try
            {
                var hero = HeroController.SilentInstance;
                if (hero == null || hero.gameObject == null) return;
                try { hero.GetComponent<InvulnerablePulse>()?.StopInvulnerablePulse(); } catch { }
                if (hero.cState != null)
                {
                    hero.cState.invulnerable = false;
                    hero.cState.recoiling = false;
                }
                hero.SetDamageMode(GlobalEnums.DamageMode.FULL_DAMAGE);
                SilksongCoopPlugin.LogInfo("[ReviveCoordinator] cleared a stuck revive invulnerability window");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[ReviveCoordinator] revive invulnerability watchdog error: {ex.Message}");
            }
        }

        /// <summary>
        /// Checks twice a second: while the local hero is alive (not dead, not spectating, not
        /// downed), any HeroDeathSequence left in the scene is a frozen death burst — an
        /// in-room revive or a suppressed death never reloads the room — and is removed.
        /// </summary>
        private void TickStaleDeathEffects()
        {
            if (Time.unscaledTime < _nextDeathEffectSweepAt) return;
            _nextDeathEffectSweepAt = Time.unscaledTime + 0.5f;
            try
            {
                var hero = HeroController.SilentInstance;
                if (hero == null || hero.gameObject == null || hero.cState == null || hero.cState.dead) return;
                if (_spectator.IsActive) return;
                if (_deathCoordinator != null && _deathCoordinator.CurrentState != DeathState.Alive) return;
                DestroyLeftoverDeathEffects();
            }
            catch { }
        }

        /// <summary>
        /// Destroys the game's death burst prefab(s) spawned by HeroController.Die() that are
        /// still in the loaded scene. A normal bench respawn reloads the scene and removes them;
        /// an in-room revive (revive at partner / freed cocoon) does not, leaving a frozen
        /// white/yellow slash-like effect at the death spot forever.
        /// </summary>
        internal static void DestroyLeftoverDeathEffects()
        {
            try
            {
                var effects = UnityEngine.Object.FindObjectsByType<HeroDeathSequence>(
                    FindObjectsInactive.Include, FindObjectsSortMode.None);
                for (int i = 0; i < effects.Length; i++)
                {
                    var effect = effects[i];
                    if (effect != null && effect.gameObject != null)
                        UnityEngine.Object.Destroy(effect.gameObject);
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[ReviveCoordinator] DestroyLeftoverDeathEffects error: {ex.Message}");
            }
        }
    }
}
