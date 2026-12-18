using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.Services;
using SilksongCoop.Mod.State;
using UnityEngine;

namespace SilksongCoop.Mod.Coordinators
{
    public sealed partial class InventoryApplicationCoordinator
    {
        private const float WorldUnlockPollIntervalSeconds = 0.5f;

        private static readonly FieldInfo? BenchScenesField =
            typeof(PlayerData).GetField("scenesEncounteredBench", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo? CocoonScenesField =
            typeof(PlayerData).GetField("scenesEncounteredCocoon", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo? DiscoveredLocationsField =
            typeof(PlayerData).GetField("DiscoveredLocations", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private FieldInfo?[]? _worldUnlockFields;
        private ulong _knownWorldUnlockBits;
        private HashSet<string>? _knownBenchScenes;
        private HashSet<string>? _knownCocoonScenes;
        private Dictionary<string, byte>? _knownDiscoveredLocations;
        private bool _worldUnlockSeeded;
        private float _nextWorldUnlockPollAt;

        private void ResetWorldUnlockBaseline()
        {
            _knownWorldUnlockBits = 0;
            _knownBenchScenes = null;
            _knownCocoonScenes = null;
            _knownDiscoveredLocations = null;
            _worldUnlockSeeded = false;
            _nextWorldUnlockPollAt = 0f;
        }

        private FieldInfo?[] EnsureWorldUnlockFields()
        {
            var fields = _worldUnlockFields;
            if (fields != null) return fields;
            fields = BuildBoolFields(WorldUnlockPolicy.BoolFlags);
            _worldUnlockFields = fields;
            return fields;
        }

        private static ulong CollectLocalUnlockBits(PlayerData pd, FieldInfo?[] fields)
        {
            ulong bits = 0;
            int count = Math.Min(Math.Min(WorldUnlockPolicy.BoolFlags.Length, fields.Length), WorldUnlockPolicy.MaxFlags);
            for (int i = 0; i < count; i++)
                if (ReadBoolField(pd, fields, i)) bits |= 1UL << i;
            return bits;
        }

        private static int CountSetBits(ulong value)
        {
            int count = 0;
            while (value != 0)
            {
                value &= value - 1;
                count++;
            }
            return count;
        }

        private static bool ContainsControlCharacter(string value)
        {
            for (int i = 0; i < value.Length; i++)
                if (char.IsControl(value[i])) return true;
            return false;
        }

        private static bool IsValidSceneName(string? scene)
        {
            if (string.IsNullOrWhiteSpace(scene)) return false;
            if (scene!.Length > WorldUnlockPacket.MaxSceneNameLength) return false;
            if (Encoding.UTF8.GetByteCount(scene) > WorldUnlockPacket.MaxSceneNameBytes) return false;
            return !ContainsControlCharacter(scene);
        }

        private static HashSet<string> CollectLocalSceneSet(PlayerData pd, FieldInfo? field)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            if (field == null) return result;
            try
            {
                if (field.GetValue(pd) is HashSet<string> scenes)
                {
                    foreach (var scene in scenes)
                    {
                        if (IsValidSceneName(scene)) result.Add(scene);
                    }
                }
            }
            catch
            {
                // Reflection failure leaves the set empty; sync continues with other data.
            }
            return result;
        }

        private static Dictionary<string, byte> CollectLocalDiscoveredLocations(PlayerData pd)
        {
            var result = new Dictionary<string, byte>(StringComparer.Ordinal);
            if (DiscoveredLocationsField == null) return result;
            try
            {
                if (!(DiscoveredLocationsField.GetValue(pd) is FastTravelLocationData discovered)) return result;
                foreach (var pair in discovered.Enumerate())
                {
                    string? scene = pair.Key;
                    if (!IsValidSceneName(scene)) continue;
                    byte flags = 0;
                    if (pair.Value.HasAppeared) flags |= WorldUnlockPacket.LocationFlagHasAppeared;
                    if (pair.Value.IsSeen) flags |= WorldUnlockPacket.LocationFlagIsSeen;
                    if (flags != 0) result[scene!] = flags;
                }
            }
            catch
            {
                // Ignore missing/changed DiscoveredLocations container.
            }
            return result;
        }

        private static void BuildSortedLocationEntries(Dictionary<string, byte> locations,
            List<string> scenes, List<byte> flags)
        {
            scenes.Clear();
            flags.Clear();
            var keys = new List<string>(locations.Keys);
            keys.Sort(StringComparer.Ordinal);
            for (int i = 0; i < keys.Count; i++)
            {
                scenes.Add(keys[i]);
                flags.Add(locations[keys[i]]);
            }
        }

        private void SeedWorldUnlockBaseline(ulong bits, HashSet<string> bench, HashSet<string> cocoon,
            Dictionary<string, byte> locations)
        {
            _knownWorldUnlockBits = bits;
            _knownBenchScenes = new HashSet<string>(bench, StringComparer.Ordinal);
            _knownCocoonScenes = new HashSet<string>(cocoon, StringComparer.Ordinal);
            _knownDiscoveredLocations = new Dictionary<string, byte>(locations, StringComparer.Ordinal);
            _worldUnlockSeeded = true;
        }

        private void PollWorldUnlock()
        {
            try
            {
                PollWorldUnlockCore();
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[WorldUnlock] Poll failed: {ex.Message}");
            }
        }

        private void PollWorldUnlockCore()
        {
            if (Time.unscaledTime < _nextWorldUnlockPollAt) return;
            _nextWorldUnlockPollAt = Time.unscaledTime + WorldUnlockPollIntervalSeconds;

            if (!PlayerData.HasInstance) return;
            var pd = PlayerData.instance;
            if (pd == null) return;

            var fields = EnsureWorldUnlockFields();
            ulong localBits = CollectLocalUnlockBits(pd, fields);
            var bench = CollectLocalSceneSet(pd, BenchScenesField);
            var cocoon = CollectLocalSceneSet(pd, CocoonScenesField);
            var locations = CollectLocalDiscoveredLocations(pd);

            if (!_worldUnlockSeeded || _knownBenchScenes == null || _knownCocoonScenes == null ||
                _knownDiscoveredLocations == null)
            {
                SeedWorldUnlockBaseline(localBits, bench, cocoon, locations);
                return;
            }

            ulong newBits = localBits & ~_knownWorldUnlockBits;
            var newBench = new List<string>();
            foreach (var scene in bench)
                if (!_knownBenchScenes.Contains(scene)) newBench.Add(scene);
            var newCocoon = new List<string>();
            foreach (var scene in cocoon)
                if (!_knownCocoonScenes.Contains(scene)) newCocoon.Add(scene);

            var newLocations = new Dictionary<string, byte>(StringComparer.Ordinal);
            foreach (var pair in locations)
            {
                byte known = _knownDiscoveredLocations.TryGetValue(pair.Key, out var existing) ? existing : (byte)0;
                if ((pair.Value & ~known) != 0) newLocations[pair.Key] = pair.Value;
            }

            if (newBits == 0 && newBench.Count == 0 && newCocoon.Count == 0 && newLocations.Count == 0)
                return;

            if (_sessionService.SessionState?.IsConnected != true || !IsInventorySharingEnabled)
            {
                _knownWorldUnlockBits |= localBits;
                foreach (var scene in newBench) _knownBenchScenes.Add(scene);
                foreach (var scene in newCocoon) _knownCocoonScenes.Add(scene);
                foreach (var pair in newLocations)
                {
                    byte known = _knownDiscoveredLocations.TryGetValue(pair.Key, out var existing) ? existing : (byte)0;
                    _knownDiscoveredLocations[pair.Key] = (byte)(known | pair.Value);
                }
                return;
            }

            var transport = _transportProvider();
            if (transport == null) return;

            newBench.Sort(StringComparer.Ordinal);
            newCocoon.Sort(StringComparer.Ordinal);
            var newLocationScenes = new List<string>();
            var newLocationFlags = new List<byte>();
            BuildSortedLocationEntries(newLocations, newLocationScenes, newLocationFlags);

            if (newBits != 0 && !SendWorldUnlockFlagsToAllPeers(transport, newBits)) return;
            if (newBench.Count > 0 &&
                !SendWorldUnlockScenesToAllPeers(transport, WorldUnlockKind.BenchScenes, newBench, null)) return;
            if (newCocoon.Count > 0 &&
                !SendWorldUnlockScenesToAllPeers(transport, WorldUnlockKind.CocoonScenes, newCocoon, null)) return;
            if (newLocationScenes.Count > 0 &&
                !SendWorldUnlockScenesToAllPeers(transport, WorldUnlockKind.DiscoveredLocations,
                    newLocationScenes, newLocationFlags)) return;

            _knownWorldUnlockBits |= newBits;
            foreach (var scene in newBench) _knownBenchScenes.Add(scene);
            foreach (var scene in newCocoon) _knownCocoonScenes.Add(scene);
            foreach (var pair in newLocations)
            {
                byte known = _knownDiscoveredLocations.TryGetValue(pair.Key, out var existing) ? existing : (byte)0;
                _knownDiscoveredLocations[pair.Key] = (byte)(known | pair.Value);
            }

            SilksongCoopPlugin.LogInfo(
                $"[WorldUnlock] Sent {CountSetBits(newBits)} flag(s), {newBench.Count} bench scene(s), " +
                $"{newCocoon.Count} cocoon scene(s), {newLocationScenes.Count} location(s)");
        }

        private bool TrySendWorldUnlockSnapshot(INetworkTransport transport, NetworkPeerId targetPeer, PlayerData pd)
        {
            var fields = EnsureWorldUnlockFields();
            ulong bits = CollectLocalUnlockBits(pd, fields);
            if (!SendWorldUnlockFlags(transport, targetPeer, bits)) return false;

            var benchSet = CollectLocalSceneSet(pd, BenchScenesField);
            var bench = new List<string>(benchSet);
            bench.Sort(StringComparer.Ordinal);
            if (!SendWorldUnlockScenesToPeer(transport, targetPeer, WorldUnlockKind.BenchScenes,
                    bench, null, sendEmptyPacket: true)) return false;

            var cocoonSet = CollectLocalSceneSet(pd, CocoonScenesField);
            var cocoon = new List<string>(cocoonSet);
            cocoon.Sort(StringComparer.Ordinal);
            if (!SendWorldUnlockScenesToPeer(transport, targetPeer, WorldUnlockKind.CocoonScenes,
                    cocoon, null, sendEmptyPacket: true)) return false;

            var locations = CollectLocalDiscoveredLocations(pd);
            var locScenes = new List<string>();
            var locFlags = new List<byte>();
            BuildSortedLocationEntries(locations, locScenes, locFlags);
            if (!SendWorldUnlockScenesToPeer(transport, targetPeer, WorldUnlockKind.DiscoveredLocations,
                    locScenes, locFlags, sendEmptyPacket: true)) return false;

            _knownWorldUnlockBits = bits;
            _knownBenchScenes = new HashSet<string>(benchSet, StringComparer.Ordinal);
            _knownCocoonScenes = new HashSet<string>(cocoonSet, StringComparer.Ordinal);
            _knownDiscoveredLocations = new Dictionary<string, byte>(locations, StringComparer.Ordinal);
            _worldUnlockSeeded = true;

            int flagCount = CountSetBits(bits);
            if (flagCount > 0 || benchSet.Count > 0 || cocoonSet.Count > 0 || locations.Count > 0)
            {
                SilksongCoopPlugin.LogInfo(
                    $"[WorldUnlock] Initial snapshot for peer {targetPeer.Value}: {flagCount} flag(s), " +
                    $"bench={benchSet.Count}, cocoon={cocoonSet.Count}, locations={locations.Count}");
            }
            return true;
        }

        private bool SendWorldUnlockFlags(INetworkTransport transport, NetworkPeerId peer, ulong bits)
        {
            var packet = new WorldUnlockPacket
            {
                Header = new PacketHeader(PacketType.WorldUnlockSync, NetworkChannels.Currency, 0, NetworkClock.NowMs),
                Kind = (byte)WorldUnlockKind.Flags,
                UnlockBits = bits & WorldUnlockPolicy.AllBitsMask,
                Count = 0,
                Scenes = Array.Empty<string>(),
                LocationFlags = Array.Empty<byte>()
            };
            if (!PacketValidator.ValidateWorldUnlock(packet)) return false;
            return PacketSender.SendTo(transport, peer, packet, DeliveryMethod.ReliableOrdered,
                NetworkChannels.Currency, WorldUnlockPacket.MaxEncodedBytes, _diagnosticsProvider());
        }

        private bool SendWorldUnlockScenesToPeer(INetworkTransport transport, NetworkPeerId peer, WorldUnlockKind kind,
            List<string> scenes, List<byte>? flags, bool sendEmptyPacket)
        {
            var chunkScenes = new List<string>(WorldUnlockPacket.MaxEntries);
            List<byte>? chunkFlags = flags != null ? new List<byte>(WorldUnlockPacket.MaxEntries) : null;
            int size = WorldUnlockPacket.EncodedOverhead;
            bool sentAny = false;

            for (int i = 0; i < scenes.Count; i++)
            {
                string scene = scenes[i];
                if (!IsValidSceneName(scene)) continue;
                int entrySize = WorldUnlockPacket.GetEntryEncodedSize((byte)kind, scene);
                if (entrySize > WorldUnlockPacket.MaxEncodedBytes - WorldUnlockPacket.EncodedOverhead) continue;

                if (chunkScenes.Count >= WorldUnlockPacket.MaxEntries ||
                    size + entrySize > WorldUnlockPacket.MaxEncodedBytes)
                {
                    if (!SendWorldUnlockChunk(transport, peer, kind, chunkScenes, chunkFlags)) return false;
                    sentAny = true;
                    chunkScenes.Clear();
                    chunkFlags?.Clear();
                    size = WorldUnlockPacket.EncodedOverhead;
                }

                chunkScenes.Add(scene);
                if (chunkFlags != null)
                {
                    byte entryFlags = flags != null && i < flags.Count
                        ? (byte)(flags[i] & WorldUnlockPacket.LocationAllFlags)
                        : (byte)0;
                    chunkFlags.Add(entryFlags);
                }
                size += entrySize;
            }

            if (chunkScenes.Count > 0 || (!sentAny && sendEmptyPacket))
            {
                if (!SendWorldUnlockChunk(transport, peer, kind, chunkScenes, chunkFlags)) return false;
            }
            return true;
        }

        private bool SendWorldUnlockChunk(INetworkTransport transport, NetworkPeerId peer, WorldUnlockKind kind,
            List<string> chunkScenes, List<byte>? chunkFlags)
        {
            var packet = new WorldUnlockPacket
            {
                Header = new PacketHeader(PacketType.WorldUnlockSync, NetworkChannels.Currency, 0, NetworkClock.NowMs),
                Kind = (byte)kind,
                UnlockBits = 0,
                Count = chunkScenes.Count,
                Scenes = chunkScenes.ToArray(),
                LocationFlags = chunkFlags != null ? chunkFlags.ToArray() : Array.Empty<byte>()
            };
            if (!PacketValidator.ValidateWorldUnlock(packet)) return false;
            return PacketSender.SendTo(transport, peer, packet, DeliveryMethod.ReliableOrdered,
                NetworkChannels.Currency, WorldUnlockPacket.MaxEncodedBytes, _diagnosticsProvider());
        }

        private bool SendWorldUnlockFlagsToAllPeers(INetworkTransport transport, ulong bits)
        {
            var session = _sessionService.SessionState;
            if (session == null) return false;
            bool any = false;
            bool all = true;
            var peers = session.RemotePeerIds;
            if (peers != null && peers.Count > 0)
            {
                for (int i = 0; i < peers.Count; i++)
                {
                    any = true;
                    all &= SendWorldUnlockFlags(transport, peers[i], bits);
                }
            }
            else if (session.RemotePeerId is NetworkPeerId single)
            {
                any = true;
                all &= SendWorldUnlockFlags(transport, single, bits);
            }
            return any && all;
        }

        private bool SendWorldUnlockScenesToAllPeers(INetworkTransport transport, WorldUnlockKind kind,
            List<string> scenes, List<byte>? flags)
        {
            var session = _sessionService.SessionState;
            if (session == null) return false;
            bool any = false;
            bool all = true;
            var peers = session.RemotePeerIds;
            if (peers != null && peers.Count > 0)
            {
                for (int i = 0; i < peers.Count; i++)
                {
                    any = true;
                    all &= SendWorldUnlockScenesToPeer(transport, peers[i], kind, scenes, flags, sendEmptyPacket: false);
                }
            }
            else if (session.RemotePeerId is NetworkPeerId single)
            {
                any = true;
                all &= SendWorldUnlockScenesToPeer(transport, single, kind, scenes, flags, sendEmptyPacket: false);
            }
            return any && all;
        }

        private static HashSet<string>? GetOrCreateSceneSet(PlayerData pd, FieldInfo? field)
        {
            if (field == null) return null;
            try
            {
                if (field.GetValue(pd) is HashSet<string> existing) return existing;
                var created = new HashSet<string>(StringComparer.Ordinal);
                field.SetValue(pd, created);
                return created;
            }
            catch
            {
                return null;
            }
        }

        private static bool ApplyDiscoveredLocation(PlayerData pd, string scene, byte flags, out bool changed)
        {
            changed = false;
            if (DiscoveredLocationsField == null) return false;
            try
            {
                FastTravelLocationData? container = DiscoveredLocationsField.GetValue(pd) as FastTravelLocationData;
                if (container == null)
                {
                    container = new FastTravelLocationData();
                    DiscoveredLocationsField.SetValue(pd, container);
                }

                var data = container.GetData(scene);
                bool localChanged = false;
                if ((flags & WorldUnlockPacket.LocationFlagHasAppeared) != 0 && !data.HasAppeared)
                {
                    data.HasAppeared = true;
                    localChanged = true;
                }
                if ((flags & WorldUnlockPacket.LocationFlagIsSeen) != 0 && !data.IsSeen)
                {
                    data.IsSeen = true;
                    localChanged = true;
                }
                if (localChanged)
                {
                    container.SetData(scene, data);
                    changed = true;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Applies world unlock data from the partner (monotonic forward-only): fast travel
        /// station/tube and map pin/marker bits, bench/cocoon encountered scenes and Bay
        /// sub-travel discovered locations. Runs under <see cref="RemoteApplyScope"/> so
        /// setter hooks do not echo the write back.
        /// </summary>
        public void ProcessRemoteWorldUnlock(WorldUnlockPacket packet)
        {
            var pd = PlayerData.instance;
            if (pd == null) return;

            int applied = 0;
            try
            {
                using (RemoteApplyScope.Begin())
                {
                    switch ((WorldUnlockKind)packet.Kind)
                    {
                        case WorldUnlockKind.Flags:
                        {
                            var fields = EnsureWorldUnlockFields();
                            ulong bits = packet.UnlockBits & WorldUnlockPolicy.AllBitsMask;
                            int count = Math.Min(Math.Min(fields.Length, WorldUnlockPolicy.BoolFlags.Length), WorldUnlockPolicy.MaxFlags);
                            for (int i = 0; i < count; i++)
                            {
                                if ((bits & (1UL << i)) == 0) continue;
                                string name = WorldUnlockPolicy.BoolFlags[i];
                                bool localValue = ReadBoolField(pd, fields, i);
                                if (!localValue)
                                {
                                    bool nowSet = false;
                                    try
                                    {
                                        pd.SetBool(name, true);
                                        nowSet = ReadBoolField(pd, fields, i);
                                    }
                                    catch (Exception ex)
                                    {
                                        SilksongCoopPlugin.LogWarn($"[WorldUnlock] SetBool({name}) failed: {ex.Message}");
                                    }
                                    if (!nowSet && fields[i] != null)
                                    {
                                        try
                                        {
                                            fields[i]!.SetValue(pd, true);
                                            nowSet = ReadBoolField(pd, fields, i);
                                        }
                                        catch (Exception ex)
                                        {
                                            SilksongCoopPlugin.LogWarn($"[WorldUnlock] Set field {name} failed: {ex.Message}");
                                        }
                                    }
                                    if (nowSet) applied++;
                                }
                                _knownWorldUnlockBits |= 1UL << i;
                            }
                            break;
                        }

                        case WorldUnlockKind.BenchScenes:
                        {
                            var set = GetOrCreateSceneSet(pd, BenchScenesField);
                            if (set == null || packet.Scenes == null) break;
                            int count = Math.Min(packet.Count, packet.Scenes.Length);
                            for (int i = 0; i < count; i++)
                            {
                                string? scene = packet.Scenes[i];
                                if (!IsValidSceneName(scene)) continue;
                                if (set.Add(scene!)) applied++;
                                _knownBenchScenes?.Add(scene!);
                            }
                            break;
                        }

                        case WorldUnlockKind.CocoonScenes:
                        {
                            var set = GetOrCreateSceneSet(pd, CocoonScenesField);
                            if (set == null || packet.Scenes == null) break;
                            int count = Math.Min(packet.Count, packet.Scenes.Length);
                            for (int i = 0; i < count; i++)
                            {
                                string? scene = packet.Scenes[i];
                                if (!IsValidSceneName(scene)) continue;
                                if (set.Add(scene!)) applied++;
                                _knownCocoonScenes?.Add(scene!);
                            }
                            break;
                        }

                        case WorldUnlockKind.DiscoveredLocations:
                        {
                            if (packet.Scenes == null || packet.LocationFlags == null) break;
                            int count = Math.Min(packet.Count, Math.Min(packet.Scenes.Length, packet.LocationFlags.Length));
                            for (int i = 0; i < count; i++)
                            {
                                string? scene = packet.Scenes[i];
                                if (!IsValidSceneName(scene)) continue;
                                byte flags = (byte)(packet.LocationFlags[i] & WorldUnlockPacket.LocationAllFlags);
                                if (flags == 0) continue;
                                if (!ApplyDiscoveredLocation(pd, scene!, flags, out bool changed)) continue;
                                if (changed) applied++;
                                if (_knownDiscoveredLocations != null)
                                {
                                    byte known = _knownDiscoveredLocations.TryGetValue(scene!, out var existing)
                                        ? existing
                                        : (byte)0;
                                    _knownDiscoveredLocations[scene!] = (byte)(known | flags);
                                }
                            }
                            break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[WorldUnlock] Failed applying remote unlock: {ex.Message}");
                return;
            }

            if (applied > 0)
            {
                RefreshMapAfterWorldUnlock();
                SilksongCoopPlugin.LogInfo(
                    $"[WorldUnlock] Applied remote world unlock kind={(WorldUnlockKind)packet.Kind}: {applied} change(s)");
            }
        }

        private void RefreshMapAfterWorldUnlock()
        {
            try
            {
                using (RemoteApplyScope.Begin())
                {
                    var gm = GameManager.instance;
                    if (gm == null) return;
                    var pd = PlayerData.instance;
                    if (pd != null && pd.isInventoryOpen)
                    {
                        pd.mapUpdateQueued = true;
                        gm.UpdateGameMap();
                    }
                    else if (gm.gameMap != null)
                    {
                        // Refresh pin visibility now so the pins/legend are present when the
                        // map is opened without waiting for a scene transition.
                        gm.gameMap.SetupMap(pinsOnly: true);
                    }
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[WorldUnlock] Failed refreshing map: {ex.Message}");
            }
        }
    }
}
