using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using SilksongCoop.Core.Protocol.Packets;

namespace SilksongCoop.Core.State
{
    /// <summary>
    /// One piece of Rebind news for a room's players: the kind, the player it is about,
    /// the scene, the heal of a rescue Bind and (for a late-joining viewer) the seconds
    /// of the down's window already gone.
    /// </summary>
    public readonly struct RebindNews : IEquatable<RebindNews>
    {
        public RebindCocoonKind Kind { get; }
        public ulong Player { get; }
        public string Scene { get; }
        public byte Heal { get; }
        public byte Passed { get; }

        /// <summary>Cocoon position for a Down news (the host's own cocoon has to be drawn at the right spot on every peer).</summary>
        public float X { get; }
        public float Y { get; }

        public RebindNews(RebindCocoonKind kind, ulong player, string scene, byte heal, byte passed = 0, float x = 0f, float y = 0f)
        {
            Kind = kind;
            Player = player;
            Scene = scene ?? string.Empty;
            Heal = heal;
            Passed = passed;
            X = x;
            Y = y;
        }

        public bool Equals(RebindNews other) =>
            Kind == other.Kind && Player == other.Player && Scene == other.Scene &&
            Heal == other.Heal && Passed == other.Passed && X.Equals(other.X) && Y.Equals(other.Y);

        public override bool Equals(object? obj) => obj is RebindNews other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = (int)Kind;
                hash = hash * 397 ^ Player.GetHashCode();
                hash = hash * 397 ^ Scene.GetHashCode();
                hash = hash * 397 ^ Heal;
                hash = hash * 397 ^ Passed;
                hash = hash * 397 ^ X.GetHashCode();
                hash = hash * 397 ^ Y.GetHashCode();
                return hash;
            }
        }

        public static bool operator ==(RebindNews left, RebindNews right) => left.Equals(right);
        public static bool operator !=(RebindNews left, RebindNews right) => !left.Equals(right);

        public override string ToString() => $"{Kind} player={Player} scene={Scene} heal={Heal} passed={Passed} at=({X},{Y})";
    }

    /// <summary>
    /// (Silkbound behaviour) Downed players as the ordering authority sees them: in which room,
    /// whether a friend's Bind at their cocoon is under way, whether their window ran out
    /// meanwhile. The order of messages decides a rescue racing a window's end: a Bind begun
    /// before the end still frees. A room with no one up left ends every window in it.
    /// Unity-free, so the whole ordering is tested without the game.
    /// </summary>
    public sealed class RebindRooms
    {
        private sealed class DownState
        {
            public string Scene = string.Empty;
            public double Since;
            public float X;
            public float Y;
            public ulong? Rescuer;
            public bool Expired;
        }

        private readonly Dictionary<ulong, DownState> _downed = new Dictionary<ulong, DownState>();
        private readonly object _lock = new object();
        private readonly Func<double> _clock;

        /// <param name="clock">Seconds, for how long a down has lasted (a test's own; else the machine's).</param>
        public RebindRooms(Func<double>? clock = null) =>
            _clock = clock ?? (() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);

        /// <summary>A player went down with these players up in the room (the room's players, less downed and watchers).</summary>
        public List<RebindNews> Down(ulong id, string scene, IReadOnlyCollection<ulong> upInRoom, float x = 0f, float y = 0f)
        {
            lock (_lock)
            {
                string room = scene ?? string.Empty;
                // A resent/duplicated Down (the downed peer repeats its request until the host
                // echoes acceptance) must not restart the window or drop a rescuer's pending Bind.
                if (!_downed.TryGetValue(id, out var existing) || existing.Scene != room)
                {
                    _downed[id] = new DownState { Scene = room, Since = _clock(), X = x, Y = y };
                }
                else
                {
                    // Keep the cocoon position fresh so peers (and the host's own Down news)
                    // always draw it where the player actually fell, never at the origin.
                    existing.X = x;
                    existing.Y = y;
                }
                return upInRoom.Any(p => !_downed.ContainsKey(p))
                    ? new List<RebindNews> { new RebindNews(RebindCocoonKind.Down, id, room, 0, 0, x, y) }
                    : EndRoom(room);
            }
        }

        /// <summary>A rescuer's Bind started at a downed friend's cocoon: the friend's window waits for it.</summary>
        public List<RebindNews> Begun(ulong rescuer, ulong target)
        {
            lock (_lock)
            {
                if (_downed.TryGetValue(target, out var down) && !_downed.ContainsKey(rescuer)) down.Rescuer = rescuer;
                return new List<RebindNews>();
            }
        }

        /// <summary>
        /// A rescuer's Bind freed a downed friend with this heal. A friend no longer downed here
        /// (their window ended before the Bind's start arrived, or another player's Bind freed
        /// them first): the rescuer alone hears Failed and their game gives the heal back.
        /// </summary>
        public List<RebindNews> Done(ulong rescuer, ulong target, byte heal, string scene = "")
        {
            lock (_lock)
            {
                if (_downed.ContainsKey(rescuer)) return new List<RebindNews>();
                if (!_downed.TryGetValue(target, out var down))
                    return new List<RebindNews> { new RebindNews(RebindCocoonKind.Failed, rescuer, scene ?? string.Empty, heal) };
                _downed.Remove(target);
                return new List<RebindNews> { new RebindNews(RebindCocoonKind.Freed, target, down.Scene, heal) };
            }
        }

        /// <summary>A rescuer's Bind freed no one (interrupted): a window that ran out meanwhile ends now.</summary>
        public List<RebindNews> Failed(ulong rescuer, ulong target)
        {
            lock (_lock) return Unpend(target, rescuer);
        }

        /// <summary>Whether a friend's Bind is under way at this downed player's cocoon.</summary>
        public bool IsRescueUnderWay(ulong target)
        {
            lock (_lock)
                return _downed.TryGetValue(target, out var down) && down.Rescuer != null;
        }

        /// <summary>A downed player's window ran out or they let go: the down ends, unless a Bind is under way.</summary>
        public List<RebindNews> Expired(ulong target)
        {
            lock (_lock)
            {
                if (!_downed.TryGetValue(target, out var down)) return new List<RebindNews>();
                if (down.Rescuer != null)
                {
                    down.Expired = true;
                    return new List<RebindNews>();
                }

                _downed.Remove(target);
                return new List<RebindNews> { new RebindNews(RebindCocoonKind.Ended, target, down.Scene, 0) };
            }
        }

        /// <summary>A downed player is up again without a rescue (a boss was won while they were down).</summary>
        public List<RebindNews> Risen(ulong id)
        {
            lock (_lock)
            {
                if (!_downed.TryGetValue(id, out var down)) return new List<RebindNews>();
                _downed.Remove(id);
                return new List<RebindNews> { new RebindNews(RebindCocoonKind.Freed, id, down.Scene, 0) };
            }
        }

        /// <summary>A room's players changed: with no one up, its windows end.</summary>
        public List<RebindNews> Recheck(string scene, IReadOnlyCollection<ulong> upInRoom)
        {
            lock (_lock)
            {
                return upInRoom.Any(p => !_downed.ContainsKey(p)) ? new List<RebindNews>() : EndRoom(scene ?? string.Empty);
            }
        }

        /// <summary>
        /// A player left the room or the game: a downed one is dropped quietly (they quit or
        /// their game passed the down on itself); a rescuer's Bind under way counts as failed.
        /// </summary>
        public List<RebindNews> Left(ulong id)
        {
            lock (_lock)
            {
                if (_downed.Remove(id)) return new List<RebindNews>();
                return _downed.Where(d => d.Value.Rescuer == id).Select(d => d.Key).ToList()
                    .SelectMany(target => Unpend(target, id)).ToList();
            }
        }

        /// <summary>
        /// A player came into a room: its downs as news for them alone, each with its seconds gone
        /// (a third player who came in after a down saw no cocoon and could not free them).
        /// </summary>
        public List<RebindNews> DownsFor(string scene)
        {
            lock (_lock)
            {
                var now = _clock();
                return _downed.Where(d => d.Value.Scene == scene).OrderBy(d => d.Key)
                    .Select(d => new RebindNews(RebindCocoonKind.Down, d.Key, scene, 0,
                        (byte)Math.Min(byte.MaxValue, Math.Max(0.0, now - d.Value.Since)),
                        d.Value.X, d.Value.Y)).ToList();
            }
        }

        /// <summary>The players downed in a room.</summary>
        public IReadOnlyCollection<ulong> DownedIn(string scene)
        {
            lock (_lock) return _downed.Where(d => d.Value.Scene == scene).Select(d => d.Key).ToList();
        }

        /// <summary>True when the player has an active down in any room.</summary>
        public bool IsDowned(ulong id)
        {
            lock (_lock) return _downed.ContainsKey(id);
        }

        /// <summary>All players with an active down (any room).</summary>
        public IReadOnlyCollection<ulong> AllDowned()
        {
            lock (_lock) return _downed.Keys.ToList();
        }

        /// <summary>Session teardown: every down is forgotten without news.</summary>
        public void Clear()
        {
            lock (_lock) _downed.Clear();
        }

        private List<RebindNews> Unpend(ulong target, ulong rescuer)
        {
            if (!_downed.TryGetValue(target, out var down) || down.Rescuer != rescuer) return new List<RebindNews>();
            down.Rescuer = null;
            if (!down.Expired) return new List<RebindNews>();
            _downed.Remove(target);
            return new List<RebindNews> { new RebindNews(RebindCocoonKind.Ended, target, down.Scene, 0) };
        }

        private List<RebindNews> EndRoom(string scene)
        {
            var ended = _downed.Where(d => d.Value.Scene == scene).Select(d => d.Key).OrderBy(id => id).ToList();
            foreach (var id in ended) _downed.Remove(id);
            return ended.Select(id => new RebindNews(RebindCocoonKind.Ended, id, scene, 0)).ToList();
        }
    }
}
