using System;

namespace SilksongCoop.Core.State
{
    /// <summary>
    /// Pure Rebind choices (Silkbound behaviour): whether a lethal death becomes a down in a
    /// cocoon, where the cocoon sits for a hazard death, and how close a rescuer has to stand
    /// for a Bind to reach it. Unity-free, so the rules are tested without the game.
    /// </summary>
    public static class RebindRule
    {
        /// <summary>
        /// A lethal death becomes a down when Rebind is on, the death is lethal, a friend in
        /// the room is up (not downed, not watching) and the player still has rescues left
        /// in this fight or room visit.
        /// </summary>
        public static bool MayGoDown(bool enabled, bool nonLethal, bool friendUp, int usedHere, int perFight) =>
            enabled && !nonLethal && friendUp && perFight > 0 && usedHere < perFight;

        /// <summary>
        /// A down goes on the hazard's safe ground only when a hazard hit is what killed:
        /// one taken in the death's own frame (frost or the game's death catch take no hit,
        /// and an older spike hit was a respawn).
        /// </summary>
        public static bool OnSafeGround(bool hazardHit, int hitFrame, int deathFrame) =>
            hazardHit && hitFrame == deathFrame;

        /// <summary>How far from a downed friend's Hornet a Bind frees them (the reach ring shows it).</summary>
        public const float Reach = 2.5f;

        /// <summary>A rescuer this far from a downed friend is touching the cocoon.</summary>
        public static bool AtCocoon(float dx, float dy) => dx * dx + dy * dy <= Reach * Reach;

        /// <summary>How long a downed player holds Jump to let go (a panicked press does not).</summary>
        public const float LetGoSeconds = 1.5f;

        /// <summary>True once the player held Jump long enough to let go of their cocoon.</summary>
        public static bool LetGo(float heldSeconds) => heldSeconds >= LetGoSeconds;

        /// <summary>
        /// True when the timed down window has run out. A window of 0 (the default) is no limit.
        /// </summary>
        public static bool WindowOver(float windowSeconds, double elapsedSeconds) =>
            windowSeconds > 0f && elapsedSeconds >= windowSeconds;

        /// <summary>Clamps the Bind heal into the wire's byte-sized range (a freed down always gets at least 1).</summary>
        public static byte HealFor(bool freed, int heal) =>
            !freed ? (byte)0 : (byte)Math.Min(byte.MaxValue, Math.Max(1, heal));

        /// <summary>
        /// Health to add when a down is restored (Freed/Ended/Risen): the rescue's own heal,
        /// but never less than <paramref name="minMasks"/> masks in total. A hero put back at
        /// zero health is caught by the game's death catch on the next frame and dies (or
        /// opens another cocoon) at once, which made the cocoon flicker and the friend die.
        /// </summary>
        public static int RestoreHealth(int currentHealth, int heal, int minMasks = 1)
        {
            int health = Math.Max(0, currentHealth);
            int missingToMin = Math.Max(0, minMasks - health);
            return Math.Max(Math.Max(0, heal), missingToMin);
        }

        /// <summary>How long after a freed down a new cocoon is suppressed (the hero was just put back).</summary>
        public const float RestoreGraceSeconds = 1.5f;

        /// <summary>True while a just-restored hero is still inside the post-freedom grace.</summary>
        public static bool InRestoreGrace(double now, double restoredAt, float graceSeconds) =>
            graceSeconds > 0f && restoredAt >= 0.0 && now >= restoredAt && now - restoredAt < graceSeconds;

        /// <summary>
        /// True when a Down reaching the host must be dropped as a stale duplicate: a repeat of
        /// a down sent before the player was freed. A down that just began (fresh) is never
        /// dropped — a freed player who falls again at once gets a new cocoon, otherwise the
        /// host would free them, drop their real new down and leave them downed without a
        /// cocoon anyone can see.
        /// </summary>
        public static bool IgnoreDownAfterFreed(bool fresh, double now, double freedAt, float graceSeconds) =>
            !fresh && InRestoreGrace(now, freedAt, graceSeconds);

        /// <summary>
        /// Damage immunity of a hero put back in play by a rescue: the game's own invulnerability
        /// window or the configured revive invulnerability, whichever is longer (both capped at
        /// 10 s, never negative). Without it a friend freed in the middle of a fight is cut down
        /// again before they can move, opens another cocoon and the rescue loops.
        /// </summary>
        public static float RestoreInvulnerability(float gameInvul, float reviveInvul)
        {
            float game = gameInvul > 0f ? Math.Min(gameInvul, 10f) : 0f;
            float revive = reviveInvul > 0f ? Math.Min(reviveInvul, 10f) : 0f;
            return Math.Max(game, revive);
        }
    }

    /// <summary>
    /// Per-player rescue counter: how many downs were actually freed in the current room visit
    /// or boss fight. Resets when the scene changes, at a bench, or when a boss fight starts.
    /// Unity-free.
    /// </summary>
    public sealed class RebindUsage
    {
        private string? _scene;
        private int _used;

        /// <summary>Rescues used in the current room visit / fight.</summary>
        public int Used => _used;

        /// <summary>Scene the counter currently belongs to.</summary>
        public string? Scene => _scene;

        /// <summary>Scene tracking: a new room or resting at a bench starts the count from zero.</summary>
        public void ObserveRoom(string? scene, bool atBench)
        {
            if (scene != _scene || atBench)
            {
                _scene = scene;
                _used = 0;
            }
        }

        /// <summary>A boss fight started: its rescues count from zero.</summary>
        public void ResetForFight() => _used = 0;

        /// <summary>True when the player may still go down under the given per-fight/per-visit limit.</summary>
        public bool MayGoDown(int perFight) => perFight > 0 && _used < perFight;

        /// <summary>Records a rescue that actually freed the player.</summary>
        public void RecordRescue() => _used++;

        /// <summary>Session teardown.</summary>
        public void Reset()
        {
            _scene = null;
            _used = 0;
        }
    }

    /// <summary>
    /// The clock of one local cocoon down: when it started, whether a rescuer's Bind is under
    /// way (a pending Bind defers the window's end), and whether the window ran out meanwhile.
    /// Unity-free.
    /// </summary>
    public sealed class RebindWindow
    {
        public bool Active { get; private set; }
        public string Scene { get; private set; } = string.Empty;
        public double StartedAt { get; private set; }
        public float WindowSeconds { get; private set; }
        public bool ExpiredPending { get; private set; }
        public ulong? PendingRescuer { get; private set; }

        /// <summary>
        /// True once the ordering host accepted the down (a client's cocoon is shown only
        /// after the host echoes the accepted Down; a host accepts its own down at once).
        /// </summary>
        public bool Accepted { get; private set; }

        /// <summary>Starts a down window in <paramref name="scene"/> at <paramref name="now"/>.</summary>
        public void Start(string scene, double now, float windowSeconds)
        {
            Active = true;
            Scene = scene ?? string.Empty;
            StartedAt = now;
            WindowSeconds = Math.Max(0f, windowSeconds);
            ExpiredPending = false;
            PendingRescuer = null;
            Accepted = false;
        }

        /// <summary>
        /// The host accepted the down: marks it running and applies the host's window
        /// (the host may have changed RebindTimeSeconds since the request).
        /// </summary>
        public void Accept(float windowSeconds)
        {
            if (!Active) return;
            Accepted = true;
            WindowSeconds = Math.Max(0f, windowSeconds);
        }

        /// <summary>Seconds since the down started (0 when not active).</summary>
        public double Elapsed(double now) => Active ? Math.Max(0.0, now - StartedAt) : 0.0;

        /// <summary>Seconds of the window gone already, clamped to the wire's ushort range.</summary>
        public ushort PassedSeconds(double now) =>
            (ushort)Math.Min(ushort.MaxValue, Math.Max(0.0, Math.Floor(Elapsed(now))));

        /// <summary>True when the window's time is over (a window of 0 never expires).</summary>
        public bool IsWindowOver(double now) => Active && RebindRule.WindowOver(WindowSeconds, Elapsed(now));

        /// <summary>A rescuer started a Bind at this cocoon: its end waits for that Bind.</summary>
        public void BindBegun(ulong rescuer)
        {
            if (Active) PendingRescuer = rescuer;
        }

        /// <summary>
        /// The pending rescuer's Bind failed (or they left). Returns true when the down should
        /// end now because the window had already run out while the Bind was pending.
        /// </summary>
        public bool BindFailed(ulong rescuer)
        {
            if (!Active || PendingRescuer != rescuer) return false;
            PendingRescuer = null;
            return ExpiredPending;
        }

        /// <summary>
        /// The player let go (Jump held long enough), the window ran out or a cutscene started.
        /// Returns true when the down ends right now; false when a Bind is pending and the end
        /// must wait for its outcome (then <see cref="ExpiredPending"/> is set).
        /// </summary>
        public bool RequestEnd()
        {
            if (!Active) return false;
            if (PendingRescuer.HasValue)
            {
                ExpiredPending = true;
                return false;
            }
            return true;
        }

        /// <summary>The pending rescuer's Bind freed the player: the down is over.</summary>
        public void Stop()
        {
            Active = false;
            ExpiredPending = false;
            PendingRescuer = null;
            Accepted = false;
        }
    }
}
