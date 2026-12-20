using System;
using System.Collections.Generic;
using SilksongCoop.Core.Clones;
using SilksongCoop.Core.Interpolation;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.Visuals;
using SilksongCoop.Mod.State;
using SilksongCoop.Mod.Visuals;
using UnityEngine;

namespace SilksongCoop.Mod.Clones
{
    /// <summary>
    /// Drives smooth interpolated 2D transform updates, velocity damping, localScale facing direction,
    /// and tk2d animation playback via deterministic FNV-1a clip name hashes for remote player clones.
    /// Completely isolated from HeroController singleton logic.
    /// </summary>
    /// <remarks>
    /// BUG-19 (thread affinity): <see cref="SilksongCoop.Core.Interpolation.SnapshotBuffer"/> is NOT
    /// thread-safe by design — <see cref="UpdateTransform"/> (invoked from transport data events)
    /// and <see cref="Update"/> both run on the Unity main thread via PollEvents(), so no
    /// synchronization is required today. If PollEvents is ever moved to a background thread,
    /// SnapshotBuffer needs locking first.
    /// </remarks>
    public class RemotePlayerController : MonoBehaviour
    {
        #region Fields and Properties

        private const double TargetDelayMs = 50.0; // 50ms adaptive jitter delay window
        private const double MaxAdaptiveDelayMs = 300.0; // P4: never drift further behind than this

        // P4: current interpolation delay — starts at the 50 ms floor and adapts to the
        // measured RTT via SnapshotBuffer.ComputeAdaptiveDelay (fixed 50 ms starved the
        // interpolation window at WAN pings above ~80 ms and forced constant extrapolation).
        private double _interpolationDelayMs = TargetDelayMs;

        private NetworkPeerId _peerId;
        private int _playerSlot;
        private readonly SnapshotBuffer _buffer = new SnapshotBuffer(64);
        private Renderer[]? _cachedRenderers;
        private readonly Dictionary<int, tk2dSpriteAnimationClip> _clipHashLookup = new Dictionary<int, tk2dSpriteAnimationClip>();

        private tk2dSprite? _sprite;
        private tk2dSpriteAnimator? _animator;
        private PaletteSwapController? _paletteSwap;
        private DashTrailController? _dashTrail;
        private tk2dSpriteAnimationClip? _fallbackClip;
        private Renderer? _spriteRenderer;
        private Renderer? _heroRenderer;
        private GameObject? _heroRendererOwner;

        private float _currentVelX;
        private float _currentVelY;
        private bool _facingRight = true;
        private ushort _stateFlags;
        private int _currentClipHash;
        /// <summary>Until (unscaled real time) the explicit cue clip is held against the stream.</summary>
        private float _cueClipUntil;
        /// <summary>True while the bind body clip is held against the stream until ThreadBindComplete.</summary>
        private bool _bindCueHeld;
        /// <summary>Unscaled time when the bind hold started (safety timeout against lost completion cues).</summary>
        private float _bindCueSince;
        /// <summary>Maximum bind hold; the heal is short, so a longer hold means the completion cue was lost.</summary>
        private const float BindCueMaxHoldSeconds = 6f;
        private tk2dSpriteAnimationClip? _resolvedBindClip;
        private bool _bindClipResolveDone;
        private readonly HashSet<string> _missingCueClipWarned = new HashSet<string>();
        private float _currentNormalizedTime;
        private readonly InterpolationClock _clock = new InterpolationClock();
        private double _senderClockFrozenSinceUnscaled = -1.0;

        // Unknown until the first transform or an explicit SceneTransition says otherwise.
        // Starting optimistic made the first desync round compare scene names before any
        // packet had confirmed that both players were in the same room.
        private bool _isInSameScene;

        // Death visibility is independent of scene evidence: a partner that died in this
        // room is hidden, but that does not make their scene unknown.
        private bool _partnerAlive = true;

        public NetworkPeerId PeerId => _peerId;
        /// <summary>True when this clone belongs to any colored remote slot (Player 2 or Player 3).</summary>
        public bool IsPlayer2 => _playerSlot > 0;
        /// <summary>True when this clone belongs specifically to Player 3 (slot 2).</summary>
        public bool IsPlayer3 => _playerSlot == 2;
        /// <summary>Zero-based player slot this clone represents (0 = host, 1 = P2, 2 = P3).</summary>
        public int PlayerSlot => _playerSlot;
        public SnapshotBuffer Buffer => _buffer;
        /// <summary>Current adaptive interpolation delay in milliseconds (diagnostics).</summary>
        public double InterpolationDelayMs => _interpolationDelayMs;
        public bool FacingRight => _facingRight;
        public ushort StateFlags => _stateFlags;
        public uint LastTimestampMs => _clock.LastTimestampMs;
        public bool IsInSameScene => _isInSameScene;
        public bool IsPresentInScene => _isInSameScene && _partnerAlive;

        #endregion

        #region Initialization

        private void Awake()
        {
            _sprite = GetComponent<tk2dSprite>();
            _animator = GetComponent<tk2dSpriteAnimator>();
            _paletteSwap = GetComponent<PaletteSwapController>();
            _dashTrail = GetComponent<DashTrailController>();
        }

        /// <summary>
        /// Initializes the remote player controller with peer and player-slot information.
        /// </summary>
        /// <param name="peerId">The peer identifier.</param>
        /// <param name="playerSlot">Zero-based player slot: 0 = host, 1 = Player 2 (azure), 2 = Player 3 (magenta).</param>
        public void Initialize(NetworkPeerId peerId, int playerSlot)
        {
            _peerId = peerId;
            _playerSlot = playerSlot;
            _clock.Reset();
            _senderClockFrozenSinceUnscaled = -1.0;
            _isInSameScene = false;
            _partnerAlive = true;
            _buffer.Clear();
            _cueClipUntil = 0f;
            _bindCueHeld = false;
            _bindCueSince = 0f;
            float hueShift = SilksongCoopPlugin.Instance?.GetPlayerSlotHueShift(playerSlot)
                ?? (playerSlot == 2 ? PaletteSwapMath.Player3HueShift : PaletteSwapMath.Player2HueShift);
            _paletteSwap?.SetPlayerSlot(playerSlot, hueShift);
            if (_dashTrail != null)
            {
                _dashTrail.Initialize(playerSlot);
                // BUG-N9: clones are ticked by this controller with real ground/wall flags.
                _dashTrail.SelfTick = false;
            }
            SetVisibility(false);
        }

        /// <summary>
        /// Applies the owner's chosen dress hue (player look 0x65) to this clone's palette, or
        /// clears it (null) so the slot colour applies again.
        /// </summary>
        /// <param name="hueShift">Hue shift in turns (0..1), or null for the slot colour.</param>
        /// <param name="slotHueShift">The slot's configured hue shift used when <paramref name="hueShift"/> is null.</param>
        public void SetCustomHueShift(float? hueShift, float slotHueShift)
        {
            try
            {
                _paletteSwap?.SetCustomHueShift(hueShift, slotHueShift);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[RemotePlayerController] SetCustomHueShift error for peer {_peerId.Value}: {ex.Message}");
            }
        }

        /// <summary>
        /// Compatibility overload: maps the legacy boolean (isPlayer2) onto player slots
        /// (false -> slot 0, true -> slot 1) and forwards to <see cref="Initialize(NetworkPeerId,int)"/>.
        /// </summary>
        public void Initialize(NetworkPeerId peerId, bool isPlayer2)
        {
            Initialize(peerId, isPlayer2 ? 1 : 0);
        }

        /// <summary>
        /// Sets the visibility of all renderers in the remote player hierarchy.
        /// </summary>
        /// <param name="visible">True to show, false to hide.</param>
        public void SetVisibility(bool visible)
        {
            if (_cachedRenderers == null)
                _cachedRenderers = GetComponentsInChildren<Renderer>(includeInactive: true);
            for (int i = 0; i < _cachedRenderers.Length; i++)
            {
                if (_cachedRenderers[i] != null) _cachedRenderers[i].enabled = visible;
            }
        }

        /// <summary>
        /// BUG-20: reacts to an explicit SceneTransitionPacket from the remote peer.
        /// Departure hides the clone and drops buffered snapshots immediately; arrival
        /// re-shows it (the next transform packet re-positions and re-syncs the clock).
        /// </summary>
        /// <param name="present">True if the remote peer is present in this scene.</param>
        public void SetScenePresence(bool present)
        {
            if (present && !_isInSameScene)
            {
                _isInSameScene = true;
                SetVisibility(_partnerAlive);
            }
            else if (!present && _isInSameScene)
            {
                _isInSameScene = false;
                SetVisibility(false);
                _buffer.Clear();
            }
        }

        /// <summary>
        /// Toggles visibility for the partner's death/revive lifecycle without changing
        /// scene evidence. A revive in another room must not make the clone reappear there.
        /// </summary>
        /// <param name="alive">True when the partner is alive.</param>
        public void SetPartnerAlive(bool alive)
        {
            if (_partnerAlive == alive) return;

            _partnerAlive = alive;
            SetVisibility(alive && _isInSameScene);
            if (!alive)
            {
                // Dead players stop streaming transforms; buffered snapshots would keep
                // interpolating their last velocity on the next revive.
                _buffer.Clear();
                // A partner who dies mid-bind never sends ThreadBindComplete; release the
                // bind clip hold so the clone's animation is not frozen after a revive.
                ReleaseCueHolds();
            }
        }

        /// <summary>
        /// Binds the animation library for clip hash lookup and playback.
        /// </summary>
        /// <param name="library">The tk2d sprite animation library.</param>
        public void SetAnimationLibrary(tk2dSpriteAnimation library)
        {
            if (library == null || library.clips == null) return;

            _clipHashLookup.Clear();
            _fallbackClip = null;
            _resolvedBindClip = null;
            _bindClipResolveDone = false;

            for (int i = 0; i < library.clips.Length; i++)
            {
                var clip = library.clips[i];
                if (clip != null && !string.IsNullOrEmpty(clip.name))
                {
                    int hash = AnimationClipHasher.ComputeHash(clip.name);
                    _clipHashLookup[hash] = clip;

                    if (clip.name == "Idle")
                    {
                        _fallbackClip = clip;
                    }
                }
            }

            if (_fallbackClip == null && library.clips.Length > 0)
            {
                _fallbackClip = library.clips[0];
            }
        }

        #endregion

        #region State Synchronization

        /// <summary>
        /// Replays the attacking body clip on the clone's animator. The tick stream only samples
        /// the host's CurrentClip at the network rate, which is too sparse to catch the quick
        /// up/down slash animations; this plays the right clip immediately when the action cue
        /// arrives so the clone visibly swings instead of standing still with only the arc sprite.
        /// SlashNormal is intentionally left to the stream: it is sampled reliably and holding it
        /// would suppress faster follow-up actions (dash, jump, next slash).
        /// </summary>
        private void PlayBodyAttackClip(ActionType action, byte slashFlags)
        {
            const byte SkipBody = SlashActionFlags.SkipBody;
            if ((slashFlags & SkipBody) != 0) return;

            bool alt = (slashFlags & SlashActionFlags.Alt) != 0;
            string clipName;
            switch (action)
            {
                case ActionType.SlashUp:
                    clipName = "UpSlash";
                    break;
                case ActionType.SlashDown:
                    if ((slashFlags & SlashActionFlags.DownSpike) != 0)
                    {
                        // Down-spike crests play DownSpike Antic (then DownSpike while descending,
                        // handled by the stream) instead of the downward slash clip.
                        PlayBodyClip("DownSpike Antic", restart: true);
                        return;
                    }
                    clipName = "DownSlash";
                    break;
                default:
                    clipName = (slashFlags & SlashActionFlags.WallSlash) != 0 ? "Wall Slash" : "Slash";
                    break;
            }
            if (alt)
            {
                string altName = clipName + "Alt";
                if (_animator != null && _animator.GetClipByName(altName) != null)
                    clipName = altName;
            }
            PlayBodyClip(clipName, restart: true);
        }

        /// <summary>
        /// Replays the throw body clip on the clone's animator for a tool throw. Like the angled
        /// slashes the throw clip is short and the tick stream can miss it; the action variant
        /// carries the clip choice (up / alternate Q / wall).
        /// </summary>
        private void PlayBodyToolClip(ActionType action)
        {
            string clipName;
            switch (action)
            {
                case ActionType.ToolDeployUp:
                    clipName = "ToolThrow Up";
                    break;
                case ActionType.ToolDeployAlt:
                    clipName = "ToolThrowAlt Q";
                    break;
                case ActionType.ToolDeployWall:
                    clipName = "ToolThrow Wall";
                    break;
                default:
                    clipName = "ToolThrow Q";
                    break;
            }
            PlayBodyClip(clipName, restart: true);
        }

        /// <summary>
        /// Replays the thread-bind (heal) body clip on the clone's animator. The bind animation is
        /// driven by the Bind PlayMaker FSM, so it never shows up in the host's sampled CurrentClip.
        /// The clip is located by its frames (Hornet_Kneel_bind* sprites) because the clip's own
        /// name is not known for certain; returns false when nothing suitable exists in the library.
        /// </summary>
        private bool PlayBodyBindClip()
        {
            var clip = ResolveBindClip();
            if (clip == null) return false;
            PlayBodyClipCore(clip, GetClipDuration(clip), restart: true);
            return true;
        }

        /// <summary>
        /// Locates the bind body clip in the animator's library. First choice: the clip whose
        /// frames are Hornet_Kneel_bind* sprites (the sprite names are known from the game's
        /// bundles even though the clip name is not). Fallback: known clip-name candidates, then
        /// any bind-named clip that is not a curse/rage/charge variant. Cached and logged once.
        /// </summary>
        private tk2dSpriteAnimationClip? ResolveBindClip()
        {
            if (_resolvedBindClip != null) return _resolvedBindClip;
            if (_bindClipResolveDone) return null;
            _bindClipResolveDone = true;
            try
            {
                var library = _animator?.Library;
                if (library?.clips == null) return null;

                tk2dSpriteAnimationClip? byFrames = null;
                for (int i = 0; i < library.clips.Length && byFrames == null; i++)
                {
                    var clip = library.clips[i];
                    if (clip?.frames == null) continue;
                    for (int f = 0; f < clip.frames.Length; f++)
                    {
                        var frame = clip.frames[f];
                        if (frame == null) continue;
                        var defs = frame.spriteCollection?.spriteDefinitions;
                        if (defs == null || frame.spriteId < 0 || frame.spriteId >= defs.Length) continue;
                        string? spriteName = defs[frame.spriteId]?.name;
                        if (string.IsNullOrEmpty(spriteName)) continue;
                        if (spriteName.IndexOf("kneel_bind", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            spriteName.IndexOf("kneel bind", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            byFrames = clip;
                            break;
                        }
                    }
                }

                if (byFrames != null)
                {
                    _resolvedBindClip = byFrames;
                    SyncDiagnostics.BindClipName = byFrames.name;
                    SyncDiagnostics.BindClipFrames = byFrames.frames?.Length ?? 0;
                    SyncDiagnostics.BindClipSource = "frames";
                    SyncDiagnostics.Note("[RemotePlayer] bind clip resolved: '" + byFrames.name + "' (" + (byFrames.frames?.Length ?? 0) + " frames)");
                    SilksongCoopPlugin.LogInfo(
                        $"[RemotePlayerController] Bind body clip resolved by frames: '{byFrames.name}' ({byFrames.frames?.Length ?? 0} frames, {byFrames.fps} fps)");
                    return byFrames;
                }

                string[] candidates = { "Bind Loop", "Bind Silk Loop", "Bind", "Bind First Stand", "Bind First" };
                for (int c = 0; c < candidates.Length; c++)
                {
                    var clip = library.GetClipByName(candidates[c]);
                    if (clip != null)
                    {
                        _resolvedBindClip = clip;
                        SyncDiagnostics.BindClipName = clip.name;
                        SyncDiagnostics.BindClipFrames = clip.frames?.Length ?? 0;
                        SyncDiagnostics.BindClipSource = "name";
                        SyncDiagnostics.Note("[RemotePlayer] bind clip resolved: '" + clip.name + "' (" + (clip.frames?.Length ?? 0) + " frames)");
                        SilksongCoopPlugin.LogInfo(
                            $"[RemotePlayerController] Bind body clip resolved by name candidate '{candidates[c]}' ({clip.frames?.Length ?? 0} frames)");
                        return clip;
                    }
                }

                for (int i = 0; i < library.clips.Length; i++)
                {
                    var clip = library.clips[i];
                    if (clip == null || string.IsNullOrEmpty(clip.name)) continue;
                    if (clip.name.IndexOf("bind", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (clip.name.IndexOf("cursed", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        clip.name.IndexOf("rage", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        clip.name.IndexOf("reserve", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        clip.name.IndexOf("charge", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        clip.name.IndexOf("burst", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        clip.name.IndexOf("cancel", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    _resolvedBindClip = clip;
                    SyncDiagnostics.BindClipName = clip.name;
                    SyncDiagnostics.BindClipFrames = clip.frames?.Length ?? 0;
                    SyncDiagnostics.BindClipSource = "heuristic";
                    SyncDiagnostics.Note("[RemotePlayer] bind clip resolved: '" + clip.name + "' (" + (clip.frames?.Length ?? 0) + " frames)");
                    SilksongCoopPlugin.LogInfo(
                        $"[RemotePlayerController] Bind body clip resolved by name heuristic: '{clip.name}' ({clip.frames?.Length ?? 0} frames)");
                    return clip;
                }

                string candidateNames = DescribeBindCandidates(library);
                SyncDiagnostics.BindClipSource = "notfound";
                SyncDiagnostics.BindClipName = string.Empty;
                SyncDiagnostics.BindClipFrames = 0;
                SyncDiagnostics.Note("[RemotePlayer] bind clip not found for peer " + _peerId.Value);
                SilksongCoopPlugin.LogWarn(
                    $"[RemotePlayerController] Bind body clip not found in library for peer {_peerId.Value}; bind/kneel clip candidates: {candidateNames}");
            }
            catch (Exception ex)
            {
                SyncDiagnostics.BindClipSource = "error";
                SilksongCoopPlugin.LogWarn($"[RemotePlayerController] ResolveBindClip error: {ex.Message}");
            }
            return null;
        }

        /// <summary>
        /// One-line list of library clips whose name mentions bind or kneel, logged when the bind
        /// body clip could not be resolved so the next log pinpoints the real clip name.
        /// </summary>
        private static string DescribeBindCandidates(tk2dSpriteAnimation library)
        {
            try
            {
                if (library?.clips == null) return "<no clips>";
                var sb = new System.Text.StringBuilder(256);
                for (int i = 0; i < library.clips.Length; i++)
                {
                    var clip = library.clips[i];
                    if (clip == null || string.IsNullOrEmpty(clip.name)) continue;
                    if (clip.name.IndexOf("bind", StringComparison.OrdinalIgnoreCase) < 0 &&
                        clip.name.IndexOf("kneel", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (sb.Length > 0) sb.Append(", ");
                    sb.Append(clip.name).Append('(').Append(clip.frames?.Length ?? 0).Append(')');
                    if (sb.Length > 400) { sb.Append(", ..."); break; }
                }
                return sb.Length > 0 ? sb.ToString() : "<none>";
            }
            catch
            {
                return "<error>";
            }
        }

        /// <summary>
        /// Plays a clip from the bound library when present. The cue keeps the clip playing for a
        /// short window, during which the tick stream's sampled CurrentClip cannot stomp it.
        /// </summary>
        private void PlayBodyClip(string clipName, bool restart)
        {
            try
            {
                if (_animator == null || string.IsNullOrEmpty(clipName)) return;
                var clip = _animator.GetClipByName(clipName);
                if (clip == null)
                {
                    if (_missingCueClipWarned.Add(clipName))
                        SilksongCoopPlugin.LogWarn($"[RemotePlayerController] Body clip '{clipName}' not found in library");
                    return;
                }
                PlayBodyClipCore(clip, GetClipDuration(clip), restart);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[RemotePlayerController] Failed to play body clip '{clipName}' for peer {_peerId.Value}: {ex.Message}");
            }
        }

        /// <summary>
        /// Core playback: starts the clip (from frame 0 when <paramref name="restart"/> is set, so a
        /// repeated attack of the same direction replays instead of being ignored because the clip
        /// is still CurrentClip) and holds it against the stream for <paramref name="guardSeconds"/>.
        /// </summary>
        private void PlayBodyClipCore(tk2dSpriteAnimationClip clip, float guardSeconds, bool restart)
        {
            if (_animator == null || clip == null) return;
            if (restart || _animator.CurrentClip != clip)
            {
                _animator.Play(clip);
            }
            float guard = Mathf.Max(0.15f, guardSeconds);
            float until = Time.unscaledTime + guard;
            if (until > _cueClipUntil) _cueClipUntil = until;
        }

        private static float GetClipDuration(tk2dSpriteAnimationClip clip)
        {
            if (clip.frames != null && clip.frames.Length > 0 && clip.fps > 0f)
                return clip.frames.Length / clip.fps;
            return 0.5f;
        }

        /// <summary>
        /// Drops any explicit cue hold (attack clip window and bind hold). Called when the partner
        /// dies, leaves the room or the clone is re-initialised.
        /// </summary>
        private void ReleaseCueHolds()
        {
            _bindCueHeld = false;
            _bindCueSince = 0f;
            _cueClipUntil = 0f;
        }

        /// <summary>
        /// True while an explicit cue clip (attack or bind) should be kept on screen, i.e. the tick
        /// stream should not switch the clone away from it. The bind is held until
        /// ThreadBindComplete (or a safety timeout, in case that cue was lost); the short slash
        /// clips are held only for their own duration.
        /// </summary>
        private bool IsCueClipHeld()
        {
            if (_bindCueHeld)
            {
                if (Time.unscaledTime - _bindCueSince <= BindCueMaxHoldSeconds)
                    return true;
                _bindCueHeld = false;
            }
            return Time.unscaledTime < _cueClipUntil;
        }

        /// <summary>
        /// Updates the remote player's transform, velocity, animation, and state.
        /// </summary>
        /// <param name="posX">X position.</param>
        /// <param name="posY">Y position.</param>
        /// <param name="velX">X velocity.</param>
        /// <param name="velY">Y velocity.</param>
        /// <param name="facingDirection">Facing direction (0 = left, 1 = right).</param>
        /// <param name="stateFlags">State flags (grounded, dashing, etc.).</param>
        /// <param name="animClipHash">Animation clip hash.</param>
        /// <param name="normalizedTime">Normalized animation time.</param>
        /// <param name="timestampMs">Packet timestamp in milliseconds.</param>
        /// <param name="isSameScene">True if the remote player is in the same scene.</param>
        /// <param name="sequence">Transform sequence; orders updates when the sender clock is frozen.</param>
        public void UpdateTransform(
            float posX, float posY,
            float velX, float velY,
            byte facingDirection,
            ushort stateFlags,
            int animClipHash,
            ushort normalizedTime,
            uint timestampMs,
            bool isSameScene = true,
            uint sequence = 0)
        {
            // CRIT-01: If remote player is in a different room/scene, hide clone and ignore position
            if (!isSameScene)
            {
                if (_isInSameScene)
                {
                    _isInSameScene = false;
                    SetVisibility(false);
                    _buffer.Clear();
                }
                // Leaving the room abandons any in-flight attack/bind cue; without this a bind
                // interrupted by a scene transition would leave the clone's animation frozen.
                ReleaseCueHolds();
                _clock.Reset();
                _senderClockFrozenSinceUnscaled = -1.0;
                return;
            }
            else
            {
                if (!_isInSameScene)
                {
                    _isInSameScene = true;
                    // Only show if alive
                    SetVisibility(_partnerAlive);
                    transform.position = new Vector3(posX, posY, transform.position.z);
                    _clock.Reset();
                    _buffer.Clear();
                    // The partner just appeared in our room (scene load, transition, reconnect):
                    // re-sync the room's world state for them right away (cosmetic levers/vines/
                    // gates/grass and, on the host, the recorded permanent events + snapshot).
                    SilksongCoopPlugin.Instance?.EnemySync?.OnRemotePeerEnteredLocalScene(_peerId);
                }
            }

            // The sender stamps packets with its own game clock, which freezes while it is
            // paused. InterpolationClock maps that clock onto this client's Time.timeAsDouble,
            // re-anchors after a one-sided pause, and uses the sequence to accept updates that
            // share a timestamp instead of dropping them.
            double localNowMs = Time.timeAsDouble * 1000.0;
            bool wasCalibrated = _clock.HasOffset;
            if (!_clock.TryMap(
                    timestampMs,
                    sequence,
                    localNowMs,
                    Time.timeScale > 0f,
                    out double mappedTimestampMs,
                    out bool reanchored,
                    out bool clockFrozen))
            {
                return;
            }

            if (!wasCalibrated)
            {
                // Immediately snap position on the first received packet to prevent staying at spawn/default coordinates.
                transform.position = new Vector3(posX, posY, transform.position.z);
            }
            else if (reanchored)
            {
                // The old mapping would place every later snapshot far from the local render
                // time; dropping stale snapshots is cheaper than interpolating across the gap.
                _buffer.Clear();
            }

            // A live transform proves the partner is alive only if we haven't received a
            // newer death signal. Rely on death packets as the source of truth; do not
            // un-hide a clone that was explicitly marked dead.
            if (!_partnerAlive)
            {
                // Do not auto-resurrect from stale transforms
                return;
            }

            if (clockFrozen)
            {
                if (_senderClockFrozenSinceUnscaled < 0.0)
                    _senderClockFrozenSinceUnscaled = Time.unscaledTimeAsDouble;
            }
            else
            {
                _senderClockFrozenSinceUnscaled = -1.0;
            }            _buffer.AddSnapshot(new TransformSnapshot
            {
                // The sequence lets SnapshotBuffer replace the latest entry when the sender
                // clock is frozen and several packets share one timestamp.
                Tick = sequence != 0 ? sequence : timestampMs,
                TimestampMs = mappedTimestampMs,
                PositionX = posX,
                PositionY = posY,
                VelocityX = velX,
                VelocityY = velY,
                FacingRight = facingDirection != 0,
                Flags = stateFlags,
                AnimHash = animClipHash
            });

            _facingRight = facingDirection != 0;
            _stateFlags = stateFlags;
            _currentClipHash = animClipHash;
            _currentNormalizedTime = AnimationClipHasher.DecodeNormalizedTime(normalizedTime);

            // Update facing direction scale immediately (scale.x: 1.0 for right, -1.0 for left)
            transform.localScale = new Vector3(_facingRight ? -1f : 1f, 1f, 1f);

            // Trigger dash trail if FlagDashing is set
            if ((stateFlags & TransformSyncPacket.FlagDashing) != 0)
            {
                bool isAirDash = (stateFlags & TransformSyncPacket.FlagGrounded) == 0;
                _dashTrail?.TriggerDash(isAirDash);
            }

            // Sync animation clip
            SyncClip(animClipHash, normalizedTime);
        }

        /// <summary>
        /// Triggers a remote action (dash, attack, etc.) on the remote player.
        /// </summary>
        /// <param name="action">The action type to trigger.</param>
        /// <param name="variant">Action variant or parameter.</param>
        public void TriggerAction(ActionType action, byte variant)
        {
            TriggerAction(action, variant, float.NaN, float.NaN);
        }

        /// <summary>
        /// Triggers a remote action. Slash damage itself is replicated by
        /// <see cref="EnemySyncController"/> from the sender's authoritative HealthManager
        /// hit; the clone only plays dash-trail effects here.
        /// </summary>
        private float _nextUpdateWarningAt;

        public void TriggerAction(ActionType action, byte variant, float originX, float originY)
        {
            // Release the bind hold before the scene/distance guards: the companion may complete
            // (or interrupt) the heal right as they leave the room or at the edge of range, and
            // missing this cue would freeze the clone's animation until re-init.
            if (action == ActionType.ThreadBindComplete)
            {
                _bindCueHeld = false;
                AbilityVisuals.EndBindPulse(transform);
                return;
            }

            if (!_isInSameScene) return;

            if (float.IsFinite(originX) && float.IsFinite(originY))
            {
                const float maxActionDistance = 12f;
                float dx = transform.position.x - originX;
                float dy = transform.position.y - originY;
                if (dx * dx + dy * dy > maxActionDistance * maxActionDistance) return;
            }

            if (action == ActionType.AirDash || action == ActionType.HarpoonDash)
            {
                _dashTrail?.TriggerDash(action == ActionType.AirDash);
            }
            else if (action == ActionType.SlashNormal || action == ActionType.SlashUp || action == ActionType.SlashDown)
            {
                // The game's slash arc is a separate NailSlash object that was never shown on
                // the remote side, so replay a visual-only copy of it. For the angled slashes
                // also play the matching body clip explicitly: the tick stream's sampled
                // CurrentClip is too coarse to catch these short clips, so without this the
                // clone stood still and only the arc sprite appeared. SlashNormal keeps using
                // the stream so the hold does not delay follow-up actions.
                AttackSlashVisual.Spawn(action, transform, _facingRight);
                if (action == ActionType.SlashUp || action == ActionType.SlashDown ||
                    (action == ActionType.SlashNormal && (variant & SlashActionFlags.WallSlash) != 0))
                {
                    PlayBodyAttackClip(action, variant);
                }
            }
            else if (action == ActionType.ToolDeploy || action == ActionType.ToolDeployUp ||
                     action == ActionType.ToolDeployAlt || action == ActionType.ToolDeployWall)
            {
                // variant = index of the thrown tool in ToolItemManager.GetAllTools() + 1
                // (0 when the id could not be resolved). The prefab is a shared asset, so the
                // clone resolves it locally and spawns a stripped, visual-only copy. The action
                // variant also selects the throw body clip the host is playing.
                AbilityVisuals.SpawnToolDeploy(variant, transform, _facingRight);
                PlayBodyToolClip(action);
            }
            else if (action == ActionType.ThreadBindStart)
            {
                // A heal has no standalone prefab exposed on the hero; the tick stream's
                // CurrentClip doesn't reflect the bind body clip, so the clone used to show
                // only the soft pulse tint. The bind clip is resolved from the animation
                // library by its frames; the hold is only armed when the clip was found.
                AbilityVisuals.SpawnBindPulse(transform);
                if (PlayBodyBindClip())
                {
                    _bindCueHeld = true;
                    _bindCueSince = Time.unscaledTime;
                }
            }
            else if (action == ActionType.NeedleThrow)
            {
                // The skill FSM owns the real projectile and exposes no prefab; replay a short
                // streak built from the hero's own animation library when a needle clip exists.
                AbilityVisuals.SpawnNeedleThrow(transform, _facingRight);
            }
            else
            {
                // Remaining actions carry no extra clone visual beyond the body animation
                // delivered by the animation library:
                //  - Jump/WallJump: covered by the jump and wall-jump clips.
            }
        }

        /// <summary>
        /// Synchronizes animation state (clip and normalized time).
        /// </summary>
        /// <param name="clipHash">Animation clip hash.</param>
        /// <param name="normalizedTime">Normalized animation time.</param>
        public void SyncAnimation(int clipHash, ushort normalizedTime)
        {
            _currentClipHash = clipHash;
            _currentNormalizedTime = AnimationClipHasher.DecodeNormalizedTime(normalizedTime);
            SyncClip(clipHash, normalizedTime);
        }

        /// <summary>
        /// Sets the facing direction of the remote player.
        /// </summary>
        /// <param name="facingRight">True if facing right, false if facing left.</param>
        public void SetFacingDirection(bool facingRight)
        {
            _facingRight = facingRight;
            transform.localScale = new Vector3(facingRight ? -1f : 1f, 1f, 1f);
        }

        /// <summary>
        /// Triggers the dash visual effect on the remote player.
        /// </summary>
        /// <param name="isAirDash">True if this is an air dash, false for ground dash.</param>
        public void TriggerDashEffect(bool isAirDash)
        {
            _dashTrail?.TriggerDash(isAirDash);
        }

        #endregion

        #region Update and Helper Methods

        /// <summary>
        /// Retrieves the current state of the remote player clone.
        /// </summary>
        /// <returns>The remote clone state.</returns>
        public RemoteCloneState GetState()
        {
            return new RemoteCloneState
            {
                PeerId = _peerId,
                IsPlayer2 = _playerSlot > 0,
                PositionX = transform.position.x,
                PositionY = transform.position.y,
                VelocityX = _currentVelX,
                VelocityY = _currentVelY,
                FacingRight = _facingRight,
                StateFlags = _stateFlags,
                ActiveClipHash = _currentClipHash,
                ClipNormalizedTime = _currentNormalizedTime,
                IsDashActive = _dashTrail != null && _dashTrail.CurrentPhase == DashTrailPhase.Active,
                DashTimeRemaining = 0f
            };
        }

        private void SyncClip(int clipHash, ushort normalizedTime)
        {
            if (_animator == null) return;

            // While an explicit attack/bind cue clip is being held, keep it on screen: the
            // stream's sampled CurrentClip would otherwise revert the clone (the host's bind clip
            // is a different overlay clip, and a stale slash hash can arrive late). The cue guard
            // only lasts a short window; afterwards the stream resumes full control.
            if (IsCueClipHeld() && _animator.CurrentClip != null) return;

            if (!_clipHashLookup.TryGetValue(clipHash, out var clip))
            {
                clip = _fallbackClip;
            }

            if (clip == null) return;

            float normTime = AnimationClipHasher.DecodeNormalizedTime(normalizedTime);
            float duration = (clip.frames != null && clip.frames.Length > 0 && clip.fps > 0f)
                ? (clip.frames.Length / clip.fps)
                : 1.0f;

            if (_animator.CurrentClip != clip)
            {
                float startTime = normTime * duration;
                _animator.PlayFrom(clip, startTime);
                return;
            }

            // The remote clip is already playing: correct phase drift instead of ignoring
            // NormalizedTime forever (long clips used to desynchronize completely). SetFrame
            // is used with triggerEvent:false so animation events are not re-fired.
            if (clip.frames == null || clip.frames.Length == 0) return;

            int frames = clip.frames.Length;
            int targetFrame = Mathf.Clamp((int)(normTime * frames), 0, frames - 1);
            int currentFrame = _animator.CurrentFrame;
            int diff = Math.Abs(targetFrame - currentFrame);

            // A large difference is either a wrap-around on a looping clip or a stale
            // packet; seeking then would visibly rewind the animation. Leave it alone.
            if (diff <= frames / 2)
            {
                int tolerance = Mathf.Max(1, (int)(frames * 0.15f));
                if (diff > tolerance)
                {
                    _animator.SetFrame(targetFrame, triggerEvent: false);
                }
            }
        }

        private void Update()
        {
            try
            {
                // Auto-bind animation library and sprite collection if local HeroController loaded late
                EnsureAnimationLibraryBound();

                // Evaluate render time for interpolation
                double currentLocalMs = Time.timeAsDouble * 1000.0;

                // P4: adapt the interpolation window to the measured round-trip time.
                // Delay = RTT/2 + 2*jitter + tickInterval, clamped to [50, 300] ms and
                // smoothed so a single RTT spike does not jerk the clone.
                float? rtt = SilksongCoopPlugin.Instance?.MenuUI?.Diagnostics?.CurrentPing;
                if (rtt is float pingMs && pingMs > 0f)
                {
                    double adaptive = SnapshotBuffer.ComputeAdaptiveDelay(pingMs, jitterMs: 15.0, tickIntervalMs: 50.0);
                    adaptive = Math.Clamp(adaptive, TargetDelayMs, MaxAdaptiveDelayMs);
                    _interpolationDelayMs += (adaptive - _interpolationDelayMs) * 0.05;
                }

                double renderTime = currentLocalMs - _interpolationDelayMs;

                bool isGrounded = (_stateFlags & TransformSyncPacket.FlagGrounded) != 0;
                bool isWallSliding = (_stateFlags & TransformSyncPacket.FlagWallSliding) != 0;
                _dashTrail?.UpdateLifecycle(Time.deltaTime, isGrounded, isWallSliding);

                if (_buffer.TryGetSnapshotsForTime(renderTime, out var s0, out var s1, out double t))
                {
                    if (t < 1.0)
                    {
                        float segmentDt = Math.Max(0.001f, (float)(s1.TimestampMs - s0.TimestampMs) / 1000f);
                        var (interpX, interpY) = HermiteSpline.InterpolatePosition2D(
                            s0.PositionX, s0.PositionY,
                            s0.VelocityX, s0.VelocityY,
                            s1.PositionX, s1.PositionY,
                            s1.VelocityX, s1.VelocityY,
                            segmentDt, (float)t);

                        var (velX, velY) = HermiteSpline.InterpolateVelocity2D(
                            s0.PositionX, s0.PositionY,
                            s0.VelocityX, s0.VelocityY,
                            s1.PositionX, s1.PositionY,
                            s1.VelocityX, s1.VelocityY,
                            segmentDt, (float)t);

                        // Check for snap distance threshold (e.g. teleport / room transition)
                        if (DeadReckoning.ShouldSnap(transform.position.x, transform.position.y, interpX, interpY))
                        {
                            transform.position = new Vector3(s1.PositionX, s1.PositionY, transform.position.z);
                            _currentVelX = s1.VelocityX;
                            _currentVelY = s1.VelocityY;
                        }
                        else
                        {
                            transform.position = new Vector3(interpX, interpY, transform.position.z);
                            _currentVelX = velX;
                            _currentVelY = velY;
                        }
                    }
                    else
                    {
                        // Extrapolate past newest snapshot via DeadReckoning, unless the
                        // sender's game clock has been frozen for a while (paused peer,
                        // hitstop on a hit) or the newest snapshot is already old (a hazard
                        // respawn sends no transforms). Extrapolating a stale velocity for
                        // seconds made the clone slide away from the paused player, and a
                        // quarter second of gravity on a hurt hero sank the clone through
                        // the floor before it popped back: hold the newest position instead.
                        bool senderClockFrozen = _senderClockFrozenSinceUnscaled >= 0.0 &&
                            Time.unscaledTimeAsDouble - _senderClockFrozenSinceUnscaled >= 0.1;
                        double extrapAgeMs = renderTime - s1.TimestampMs;
                        float extrapDt = senderClockFrozen || extrapAgeMs > 300.0
                            ? 0f
                            : (float)extrapAgeMs / 1000f;
                        if (extrapDt > 0f)
                        {
                            var (extrapX, extrapY) = DeadReckoning.ExtrapolatePosition(
                                s1.PositionX, s1.PositionY,
                                s1.VelocityX, s1.VelocityY,
                                isGrounded,
                                extrapDt);

                            transform.position = new Vector3(extrapX, extrapY, transform.position.z);
                        }
                        else
                        {
                            transform.position = new Vector3(s1.PositionX, s1.PositionY, transform.position.z);
                        }

                        _currentVelX = s1.VelocityX;
                        _currentVelY = s1.VelocityY;
                    }
                }
            }
            catch (Exception ex)
            {
                if (Time.unscaledTime >= _nextUpdateWarningAt)
                {
                    _nextUpdateWarningAt = Time.unscaledTime + 5f;
                    SilksongCoopPlugin.LogWarn($"[RemotePlayerController] Update error for peer {_peerId.Value}: {ex.Message}");
                }
            }
        }

        private void EnsureAnimationLibraryBound()
        {
            var hero = HeroController.instance;
            if (hero == null) return;

            if (_animator != null && _animator.Library == null)
            {
                if (hero.AnimCtrl != null && hero.AnimCtrl.animator != null)
                {
                    var heroAnimator = hero.AnimCtrl.animator;
                    if (heroAnimator.Library != null)
                    {
                        _animator.Library = heroAnimator.Library;
                        SetAnimationLibrary(heroAnimator.Library);
                        SilksongCoopPlugin.LogInfo($"[RemotePlayerController] Animation library bound for peer {_peerId.Value}");
                    }

                    if (_sprite != null && _sprite.Collection == null && heroAnimator.Sprite != null)
                    {
                        _sprite.SetSprite(heroAnimator.Sprite.Collection, heroAnimator.Sprite.spriteId);
                        SilksongCoopPlugin.LogInfo($"[RemotePlayerController] Sprite collection set for peer {_peerId.Value}");
                        _paletteSwap?.ApplyPaletteSwap();
                    }
                }
            }

            // Keep sorting layer synchronized with local hero (via tk2dSprite's renderer).
            // Both renderers are cached: this used to run GetComponent every frame.
            if (_sprite != null)
            {
                if (_spriteRenderer == null) _spriteRenderer = _sprite.GetComponent<Renderer>();
                if (_heroRenderer == null || _heroRendererOwner != hero.gameObject)
                {
                    _heroRenderer = hero.GetComponent<Renderer>() ?? hero.GetComponentInChildren<Renderer>();
                    _heroRendererOwner = hero.gameObject;
                }

                var spriteRenderer = _spriteRenderer;
                var heroRenderer = _heroRenderer;
                if (spriteRenderer != null && heroRenderer != null && (spriteRenderer.sortingLayerID != heroRenderer.sortingLayerID || spriteRenderer.sortingOrder != heroRenderer.sortingOrder))
                {
                    spriteRenderer.sortingLayerID = heroRenderer.sortingLayerID;
                    spriteRenderer.sortingLayerName = heroRenderer.sortingLayerName;
                    spriteRenderer.sortingOrder = heroRenderer.sortingOrder;
                }
            }
        }

        #endregion
    }
}
