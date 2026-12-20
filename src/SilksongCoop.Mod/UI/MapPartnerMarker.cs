using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using GlobalEnums;
using SilksongCoop.Core.Networking;
using SilksongCoop.Mod.Clones;
using UnityEngine;

namespace SilksongCoop.Mod.UI
{
    /// <summary>
    /// Draws a native marker on the in-game map representing the co-op partner's position.
    ///
    /// Same scene: the marker follows the partner's clone position through the game's own
    /// GetMapPosition. Other scenes: the marker is a static room icon — the partner's scene
    /// hash (carried by transform packets) is matched against the map's GameMapScene names
    /// (GameManager.sceneNameHash is GetBaseSceneName(scene).GetHashCode()), and the icon is
    /// placed at the room's centre on the currently displayed map zone. Rooms that are not
    /// mapped yet or live in a zone that is not shown right now are skipped.
    ///
    /// Everything here is reflection-based and fully guarded: any failure logs once and
    /// disables the marker for the rest of the session without touching the real map.
    /// </summary>
    public sealed class MapPartnerMarker : MonoBehaviour
    {
        private const string LogTag = "[MapMarker]";

        private static MapPartnerMarker? _instance;

        // Reflected GameMap members (resolved lazily, cached once).
        private static bool _reflectionResolved;
        private static FieldInfo? _fCompassIcon;
        private static FieldInfo? _fCurrentScene;
        private static FieldInfo? _fCurrentSceneObj;
        private static FieldInfo? _fCurrentScenePos;
        private static FieldInfo? _fCurrentSceneSize;
        private static MethodInfo? _mGetMapPosition;

        // Optional state members for the "is the detailed scene map actually on screen" check.
        private static FieldInfo? _fInventoryMapZoomed;
        private static FieldInfo? _fGameMapMapManager;

        // Compact per-peer failure reasons for the scene-map marker; aggregated into the
        // state-change log line so a missing icon can be diagnosed without per-frame spam.
        [Flags]
        private enum SceneDiag
        {
            None = 0,
            SameScene = 1 << 0,
            WorldPos = 1 << 1,
            CurSceneNull = 1 << 2,
            SizeZero = 1 << 3,
            GetMapPosSentinel = 1 << 4,
            RoomHashMiss = 1 << 5,
            RoomInactive = 1 << 6,
            RoomUnmapped = 1 << 7,
            SceneInfoMiss = 1 << 8,
            WideView = 1 << 9,
            Offscreen = 1 << 10,
        }

        private struct PeerDebugInfo
        {
            public SceneDiag Why;
            public bool SameScene;
            public bool HavePos;
            public bool Visible;
            public bool InViewport;
            public bool SceneShown;
            public MapZone Zone;
            public Vector2 MapPos;
        }

        private struct WideDebugInfo
        {
            public string? Why;
            public string? Piece;
            public Vector2 Node;
            public Vector2 BoundsPos;
            public Vector2 WorldPos;
        }

        // Wide (zone-overview) map support. The Map tab opens on InventoryWideMap; the scene
        // map (GameMap) only becomes visible after zooming into a zone, so the overview needs
        // its own partner icons cloned from InventoryWideMap.compassIcon.
        private static bool _wideReflectionResolved;
        private static FieldInfo? _fWideCompassIcon;
        private static FieldInfo? _fCurrentSceneMapZone;
        private static MethodInfo? _mGetMapZoneFromSceneName;
        private static MethodInfo? _mGetPositionLocalBounds;
        private static FieldInfo? _fWideCompassNodes;
        private static FieldInfo? _fWideFadeGroup;

        // Runtime state. One marker per visible remote peer (up to two partners).
        private readonly Dictionary<ulong, GameObject> _markers = new Dictionary<ulong, GameObject>();
        private readonly Dictionary<ulong, MarkerVisual?> _markerVisuals = new Dictionary<ulong, MarkerVisual?>();
        private readonly List<ulong> _shownPeers = new List<ulong>();
        private readonly Dictionary<ulong, GameObject> _wideMarkers = new Dictionary<ulong, GameObject>();
        private readonly Dictionary<ulong, MarkerVisual?> _wideMarkerVisuals = new Dictionary<ulong, MarkerVisual?>();
        private readonly List<ulong> _shownWidePeers = new List<ulong>();
        private GameMap? _markerOwnerMap;
        private InventoryWideMap? _wideOwnerMap;
        private InventoryWideMap? _wideMap;
        private GameMap? _subscribedMap;
        private bool _quickMapActive;
        private string _diagState = string.Empty;
        private string _refreshedSceneKey = string.Empty;
        private bool _failed;
        private InventoryMapManager? _inventoryMapManager;
        private readonly Dictionary<ulong, bool> _markerWasDisabled = new Dictionary<ulong, bool>();
        private readonly Dictionary<ulong, PeerDebugInfo> _peerDebug = new Dictionary<ulong, PeerDebugInfo>();
        private readonly Dictionary<ulong, WideDebugInfo> _wideDebug = new Dictionary<ulong, WideDebugInfo>();
        // sceneName.GetHashCode() -> GameMapScene candidates, built once per GameMap instance.
        // A list because the map hierarchy may contain several room objects with the same name
        // (for example, duplicate/conditional map entries in different map zones).
        private GameMap? _roomIndexMap;
        private readonly Dictionary<int, List<GameMapScene>> _roomsByHash = new Dictionary<int, List<GameMapScene>>();

        public static void EnsureExists()
        {
            try
            {
                if (_instance != null) return;
                var existing = FindFirstObjectByType<MapPartnerMarker>();
                if (existing != null)
                {
                    _instance = existing;
                    return;
                }
                var go = new GameObject("SilksongCoop_MapPartnerMarker");
                DontDestroyOnLoad(go);
                _instance = go.AddComponent<MapPartnerMarker>();
            }
            catch (Exception ex)
            {
                LogOnce($"{LogTag} EnsureExists failed: {ex.Message}");
            }
        }

        /// <summary>Destroys the persistent marker object (called on plugin unload).</summary>
        public static void DestroyExisting()
        {
            var existing = _instance;
            _instance = null;
            if (existing != null) UnityEngine.Object.Destroy(existing.gameObject);
        }

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }
            _instance = this;
        }

        private void OnEnable()
        {
            // Subscribing to the game's quick-map display event is handled lazily in Update
            // once a live GameMap instance is available (it is spawned lazily by the game).
        }

        private void OnDisable()
        {
            Unsubscribe();
            HideMarker();
        }

        private void OnDestroy()
        {
            Unsubscribe();
            HideMarker();
            DestroyAllMarkers();
            DestroyAllWideMarkers();
            if (_instance == this) _instance = null;
        }

        private void Unsubscribe()
        {
            try
            {
                if (_subscribedMap != null)
                {
                    _subscribedMap.UpdateQuickMapDisplay -= OnQuickMapDisplay;
                    _subscribedMap = null;
                }
            }
            catch
            {
                // ignore
            }
        }

        private void OnQuickMapDisplay(bool isQuickMap, MapZone mapZone)
        {
            _quickMapActive = isQuickMap;
        }

        private void Update()
        {
            if (_failed) return;
            try
            {
                Tick();
            }
            catch (Exception ex)
            {
                _failed = true;
                LogOnce($"{LogTag} disabled after error: {ex.Message}");
                try { HideMarker(); } catch { /* ignore */ }
            }
        }

        private void Tick()
        {
            var gm = GameManager.instance;
            var gameMap = gm != null ? gm.gameMap : null;
            if (gameMap == null)
            {
                // The subscribed map is gone (scene unload/menu): drop the delegate instead of
                // holding it on the destroyed map until a new one appears.
                if (_subscribedMap != null) Unsubscribe();
                HideMarker();
                return;
            }

            // Lazy subscription to quick-map transitions (event is instance-scoped on GameMap).
            if (!ReferenceEquals(_subscribedMap, gameMap))
            {
                Unsubscribe();
                _refreshedSceneKey = string.Empty;
                try
                {
                    gameMap.UpdateQuickMapDisplay += OnQuickMapDisplay;
                    _subscribedMap = gameMap;
                }
                catch
                {
                    _subscribedMap = null;
                }
            }

            bool paneActive = IsInventoryMapPaneActive();
            bool quickOpen = !paneActive && IsQuickMapOpen(gameMap);
            if (!paneActive && !quickOpen)
            {
                HideMarker();
                return;
            }

            if (!TryResolveReflection()) { HideMarker(); return; }

            // One native marker per remote partner: same-scene partners follow their clone's
            // exact position, partners in another room get a static icon at the room centre.
            var plugin = SilksongCoopPlugin.Instance;
            var session = plugin?.SessionState;
            var spawner = plugin?.CloneSpawner;
            if (session == null || spawner == null || !session.IsConnected)
            {
                HideMarker();
                return;
            }
            _shownPeers.Clear();
            _shownWidePeers.Clear();
            _peerDebug.Clear();
            _wideDebug.Clear();
            var peers = session.RemotePeerIds;
            EnsureRoomIndex(gameMap);
            InventoryWideMap? wideMap = paneActive ? ResolveWideMap() : null;
            if (wideMap != null) TryResolveWideReflection();
            bool sceneMapShown = IsSceneMapDisplayed(gameMap, quickOpen);
            int shownScene = 0;
            int shownWide = 0;
            SceneDiag sceneReasons = SceneDiag.None;
            for (int i = 0; i < peers.Count; i++)
            {
                var peer = peers[i];
                Vector2 mapPos = default;
                SceneDiag peerReasons = SceneDiag.None;
                bool sameScene = TryResolveSameScenePos(gameMap, spawner, peer, ref peerReasons, out mapPos);
                bool havePos = sameScene;
                bool targetVisible = false;
                MapZone targetZone = MapZone.NONE;
                if (sameScene)
                {
                    targetVisible = IsCurrentSceneRoomVisible(gameMap, ref peerReasons, out targetZone);
                }
                else if (_roomsByHash.Count > 0)
                {
                    SceneDiag roomWhy = SceneDiag.None;
                    if (TryGetPeerRoomMapPos(gameMap, spawner, peer, ref roomWhy, out mapPos,
                            out targetVisible, out targetZone))
                    {
                        peerReasons = roomWhy;
                        havePos = true;
                    }
                    else
                    {
                        peerReasons |= roomWhy;
                    }
                }
                else
                {
                    peerReasons |= SceneDiag.RoomHashMiss;
                }

                // Deterministic tint by the player's real slot (0 = host/P1, 1 = guest/P2,
                // 2 = second guest/P3), not by the order in the peer list.
                int peerTint = plugin != null
                    ? NormalizeSlot(plugin.GetPlayerSlotForPeer(peer))
                    : NormalizeSlot(i + 1);

                bool inViewport = havePos && IsMapPosInViewport(gameMap, mapPos);
                bool sceneMarkerShown = false;
                if (havePos && sceneMapShown && targetVisible && inViewport)
                {
                    ShowMarkerAt(gameMap, peer, peerTint, mapPos);
                    sceneMarkerShown = true;
                    shownScene++;
                }
                else
                {
                    if (havePos && !sceneMapShown) peerReasons |= SceneDiag.WideView;
                    if (havePos && sceneMapShown && !targetVisible && peerReasons == SceneDiag.None)
                        peerReasons |= SceneDiag.RoomUnmapped;
                    if (havePos && sceneMapShown && targetVisible && !inViewport)
                        peerReasons |= SceneDiag.Offscreen;
                    sceneReasons |= peerReasons;
                }

                _peerDebug[peer.Value] = new PeerDebugInfo
                {
                    Why = peerReasons,
                    SameScene = sameScene,
                    HavePos = havePos,
                    Visible = targetVisible,
                    InViewport = inViewport,
                    SceneShown = sceneMarkerShown,
                    Zone = targetZone,
                    MapPos = mapPos,
                };

                // Without a resolved map position (havePos == false) mapPos is (0,0), which
                // would place the wide-map icon at zone bounds of world origin. The wide icon
                // is only shown while the zone overview is the active screen (when the scene
                // map is zoomed in, wideMap.FadeGroup is at alpha 0).
                var wideDbg = new WideDebugInfo { Why = wideMap == null ? "noMap" : "noPos" };
                if (wideMap != null && havePos)
                {
                    if (sceneMapShown)
                    {
                        wideDbg.Why = "sceneMap";
                    }
                    else if (TryGetWideMapWorldPos(gameMap, wideMap, spawner, peer, sameScene, mapPos,
                                 out Vector2 wideWorldPos, ref wideDbg))
                    {
                        if (ShowWideMarkerAt(wideMap, peer, peerTint, wideWorldPos, ref wideDbg))
                            shownWide++;
                    }
                }
                _wideDebug[peer.Value] = wideDbg;
            }
            HideStaleMarkers();
            HideStaleWideMarkers();

            // Compact state-change logging: one line whenever the marker situation changes,
            // so a missing icon can be diagnosed from LogOutput.log without per-frame spam.
            // Continuous coordinates are added only to the transition line, not to the key.
            var key = new System.Text.StringBuilder();
            key.Append("map_open pane=").Append(paneActive)
               .Append(" quick=").Append(quickOpen)
               .Append(" peers=").Append(peers.Count)
               .Append(" scene=").Append(shownScene)
               .Append(" wide=").Append(shownWide)
               .Append(" why=").Append(FormatSceneDiag(sceneReasons))
               .Append(" smap=").Append(sceneMapShown);
            for (int i = 0; i < peers.Count; i++)
            {
                ulong peerKey = peers[i].Value;
                if (_peerDebug.TryGetValue(peerKey, out var dbg))
                {
                    key.Append(" |p").Append(i)
                       .Append(":s=").Append(dbg.SameScene ? '1' : '0')
                       .Append(",hp=").Append(dbg.HavePos ? '1' : '0')
                       .Append(",v=").Append(dbg.Visible ? '1' : '0')
                       .Append(",vp=").Append(dbg.InViewport ? '1' : '0')
                       .Append(",sh=").Append(dbg.SceneShown ? '1' : '0')
                       .Append(",z=").Append((int)dbg.Zone);
                }
                key.Append(" clone=").Append(DescribeCloneFlags(peerKey, gameMap));
                key.Append(" wclone=").Append(DescribeWideFlags(peerKey, wideMap));
            }
            string diag = key.ToString();
            if (diag != _diagState)
            {
                _diagState = diag;
                LogOnce($"{LogTag} {diag} details={BuildDiagDetails(gameMap, wideMap, spawner, peers, quickOpen)}");
            }
        }

        /// <summary>True while the inventory's Map pane (scene/zone map screen) is displayed.</summary>
        private static bool IsInventoryMapPaneActive()
        {
            try
            {
                var list = GetPaneList();
                if (list != null)
                {
                    var pane = InvokeGetPane(list);
                    if (pane != null && (bool)(PIsPaneActive?.GetValue(pane) ?? false)) return true;
                }
            }
            catch
            {
                // fall through to quick-map detection
            }
            return false;
        }

        /// <summary>True while the Tab quick map overlay is displayed.</summary>
        private bool IsQuickMapOpen(GameMap gameMap)
        {
            bool invOpen = false;
            try { invOpen = PlayerData.instance != null && PlayerData.instance.isInventoryOpen; } catch { /* ignore */ }
            return !invOpen && _quickMapActive && gameMap.gameObject.activeInHierarchy;
        }

        // ---- Wide (zone overview) map --------------------------------------------------------

        private InventoryWideMap? ResolveWideMap()
        {
            if (_wideMap != null) return _wideMap;
            try
            {
                var maps = FindObjectsByType<InventoryWideMap>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                if (maps != null)
                {
                    for (int i = 0; i < maps.Length; i++)
                    {
                        if (maps[i] != null)
                        {
                            _wideMap = maps[i];
                            break;
                        }
                    }
                }
            }
            catch
            {
                // ignore: wide-map markers unavailable
            }
            return _wideMap;
        }

        private static bool TryResolveWideReflection()
        {
            if (_wideReflectionResolved) return _fWideCompassIcon != null;
            _wideReflectionResolved = true;
            try
            {
                const BindingFlags nonPublic = BindingFlags.Instance | BindingFlags.NonPublic;
                _fWideCompassIcon = typeof(InventoryWideMap).GetField("compassIcon", nonPublic);
                _fWideFadeGroup = typeof(InventoryWideMap).GetField("fadeGroup", nonPublic);
                _fWideCompassNodes = typeof(InventoryItemWideMapZone).GetField("compassNodes", nonPublic);
                _fCurrentSceneMapZone = typeof(GameMap).GetField("currentSceneMapZone", nonPublic);
                _mGetMapZoneFromSceneName = typeof(GameMap).GetMethod("GetMapZoneFromSceneName", nonPublic);
                _mGetPositionLocalBounds = typeof(GameMap).GetMethod("GetPositionLocalBounds", nonPublic);
                if (_fWideCompassIcon == null)
                {
                    LogOnce($"{LogTag} InventoryWideMap.compassIcon not found; wide-map markers disabled");
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                LogOnce($"{LogTag} wide-map reflection failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Resolves the world position of the partner icon on the zone overview map
        /// (InventoryWideMap): map-space position -> zone-normalised 0..1 bounds -> nearest
        /// compass node of the matching InventoryItemWideMapZone.
        /// </summary>
        private bool TryGetWideMapWorldPos(GameMap gameMap, InventoryWideMap wideMap, RemoteHornetSpawner spawner,
            NetworkPeerId peer, bool sameScene, Vector2 mapPos, out Vector2 worldPos, ref WideDebugInfo dbg)
        {
            worldPos = default;
            dbg.Why = "noBounds";
            try
            {
                if (!TryResolveWideReflection()) { dbg.Why = "noReflect"; return false; }
                if (_mGetPositionLocalBounds == null || _mGetMapZoneFromSceneName == null) { dbg.Why = "noReflect"; return false; }

                MapZone zone;
                if (sameScene)
                {
                    zone = _fCurrentSceneMapZone != null
                        ? (MapZone)_fCurrentSceneMapZone.GetValue(gameMap)!
                        : gameMap.GetCurrentMapZone();
                }
                else
                {
                    if (!spawner.TryGetRemoteSceneHash(peer, out int hash) || hash == 0) { dbg.Why = "noScene"; return false; }
                    if (!_roomsByHash.TryGetValue(hash, out var rooms) || rooms == null || rooms.Count == 0) { dbg.Why = "noScene"; return false; }
                    string? roomName = null;
                    for (int r = 0; r < rooms.Count; r++)
                    {
                        var candidate = rooms[r];
                        if (candidate == null) continue;
                        string candidateName = candidate.Name;
                        if (string.IsNullOrEmpty(candidateName)) candidateName = candidate.gameObject.name;
                        if (!string.IsNullOrEmpty(candidateName))
                        {
                            roomName = candidateName;
                            break;
                        }
                    }
                    if (string.IsNullOrEmpty(roomName)) { dbg.Why = "noScene"; return false; }
                    object? zoneResult = _mGetMapZoneFromSceneName.Invoke(gameMap, new object?[] { roomName });
                    if (zoneResult is not MapZone z) { dbg.Why = "noZone"; return false; }
                    zone = z;
                }

                object? boundsResult = _mGetPositionLocalBounds.Invoke(gameMap, new object?[] { mapPos, zone });
                if (boundsResult is not Vector2 boundsPos) { dbg.Why = "noBounds"; return false; }
                if (float.IsNaN(boundsPos.x) || float.IsNaN(boundsPos.y) ||
                    float.IsInfinity(boundsPos.x) || float.IsInfinity(boundsPos.y))
                {
                    dbg.Why = "infBounds";
                    return false;
                }
                boundsPos.x = Mathf.Clamp01(boundsPos.x);
                boundsPos.y = Mathf.Clamp01(boundsPos.y);
                dbg.BoundsPos = boundsPos;

                var pieces = wideMap.DefaultSelectables;
                if (pieces == null || pieces.Length == 0) { dbg.Why = "noPiece"; return false; }

                // Match the game's own selection: the first DefaultSelectables piece whose
                // zones contain the target zone (no activeInHierarchy filter). If its node
                // data is unusable, fall back to the first active matching piece.
                InventoryItemWideMapZone? firstZonePiece = null;
                for (int i = 0; i < pieces.Length; i++)
                {
                    var piece = pieces[i];
                    if (piece == null) continue;
                    if (!ContainsZone(piece, zone)) continue;
                    firstZonePiece = piece;
                    break;
                }

                string fail = "noPiece";
                if (firstZonePiece != null)
                {
                    if (TryResolveWidePieceWorldPos(firstZonePiece, boundsPos, out Vector2 firstWorld, out Vector2 firstNode, out string firstFail))
                    {
                        dbg.Piece = firstZonePiece.name;
                        dbg.Node = firstNode;
                        dbg.WorldPos = firstWorld;
                        dbg.Why = "ok";
                        worldPos = firstWorld;
                        return true;
                    }
                    fail = string.IsNullOrEmpty(firstFail) ? "noPiece" : firstFail;
                }

                for (int i = 0; i < pieces.Length; i++)
                {
                    var piece = pieces[i];
                    if (piece == null || ReferenceEquals(piece, firstZonePiece)) continue;
                    if (!piece.gameObject.activeInHierarchy) continue;
                    if (!ContainsZone(piece, zone)) continue;
                    if (TryResolveWidePieceWorldPos(piece, boundsPos, out Vector2 pieceWorld, out Vector2 pieceNode, out string pieceFail))
                    {
                        dbg.Piece = piece.name;
                        dbg.Node = pieceNode;
                        dbg.WorldPos = pieceWorld;
                        dbg.Why = "ok";
                        worldPos = pieceWorld;
                        return true;
                    }
                    if (fail == "noPiece" && !string.IsNullOrEmpty(pieceFail)) fail = pieceFail;
                }

                dbg.Why = fail;
                return false;
            }
            catch
            {
                dbg.Why = "noPiece";
                return false;
            }
        }

        private bool TryResolveWidePieceWorldPos(InventoryItemWideMapZone piece, Vector2 boundsPos,
            out Vector2 worldPos, out Vector2 node, out string fail)
        {
            worldPos = default;
            node = default;
            fail = "zeroNode";
            try
            {
                if (piece == null || piece.transform == null) { fail = "noPiece"; return false; }
                Vector2 raw;
                try
                {
                    raw = piece.GetClosestNodePosLocalBounds(boundsPos);
                }
                catch
                {
                    fail = "zeroNode";
                    return false;
                }
                if (float.IsNaN(raw.x) || float.IsNaN(raw.y) || float.IsInfinity(raw.x) || float.IsInfinity(raw.y))
                {
                    fail = "zeroNode";
                    return false;
                }
                if (!IsRealCompassNode(piece, raw, out fail)) return false;
                Vector3 p = piece.transform.TransformPoint(new Vector3(raw.x, raw.y, 0f));
                if (float.IsNaN(p.x) || float.IsNaN(p.y) || float.IsInfinity(p.x) || float.IsInfinity(p.y))
                {
                    fail = "infBounds";
                    return false;
                }
                node = raw;
                worldPos = new Vector2(p.x, p.y);
                fail = string.Empty;
                return true;
            }
            catch
            {
                fail = "zeroNode";
                return false;
            }
        }

        private static bool IsRealCompassNode(InventoryItemWideMapZone piece, Vector2 node, out string fail)
        {
            fail = string.Empty;
            try
            {
                if (_fWideCompassNodes == null) return true;
                if (_fWideCompassNodes.GetValue(piece) is not Vector2[] nodes || nodes.Length == 0)
                {
                    fail = "emptyNodes";
                    return false;
                }
                for (int i = 0; i < nodes.Length; i++)
                {
                    if (Mathf.Abs(nodes[i].x - node.x) <= 1e-3f && Mathf.Abs(nodes[i].y - node.y) <= 1e-3f)
                        return true;
                }
                fail = "zeroNode";
                return false;
            }
            catch
            {
                // Node list unavailable; accept the closest-node result as-is.
                return true;
            }
        }

        private static bool ContainsZone(InventoryItemWideMapZone piece, MapZone zone)
        {
            try
            {
                foreach (MapZone z in piece.EnumerateMapZones())
                {
                    if (z == zone) return true;
                }
            }
            catch
            {
                // ignore
            }
            return false;
        }

        private bool ShowWideMarkerAt(InventoryWideMap wideMap, NetworkPeerId peer, int peerIndex, Vector2 worldPos,
            ref WideDebugInfo dbg)
        {
            var marker = EnsureWideMarkerClone(wideMap, peer.Value, peerIndex, out string cloneWhy);
            if (marker == null)
            {
                dbg.Why = string.IsNullOrEmpty(cloneWhy) ? "cloneDead" : cloneWhy;
                return false;
            }
            if (!_wideMarkerVisuals.TryGetValue(peer.Value, out var visual) || visual == null)
            {
                visual = BuildVisual(marker, peerIndex, null);
                _wideMarkerVisuals[peer.Value] = visual;
            }

            var t = marker.transform;
            t.position = new Vector3(worldPos.x, worldPos.y, t.position.z);
            try
            {
                var compass = _fWideCompassIcon?.GetValue(wideMap) as Transform;
                if (compass != null)
                {
                    t.localScale = compass.localScale;
                    t.localRotation = compass.localRotation;
                }
            }
            catch
            {
                // ignore: scale sync is cosmetic
            }
            if (!marker.activeSelf) marker.SetActive(true);
            AssertVisualReady(marker, visual, peerIndex, true);
            _shownWidePeers.Add(peer.Value);
            dbg.Why = "ok";
            return true;
        }

        private GameObject? EnsureWideMarkerClone(InventoryWideMap wideMap, ulong peerKey, int peerIndex, out string why)
        {
            why = string.Empty;
            if (!ReferenceEquals(_wideOwnerMap, wideMap))
            {
                DestroyAllWideMarkers();
                _wideOwnerMap = wideMap;
            }
            if (!TryResolveWideReflection() || _fWideCompassIcon == null)
            {
                why = "noReflect";
                return null;
            }
            var compass = _fWideCompassIcon.GetValue(wideMap) as Transform;
            if (compass == null)
            {
                why = "compassNull";
                return null;
            }
            if (_wideMarkers.TryGetValue(peerKey, out var existing))
            {
                bool valid = existing != null &&
                             existing.scene.IsValid() &&
                             existing.transform.parent == compass.parent;
                if (valid && _wideMarkerVisuals.TryGetValue(peerKey, out var existingVisual) && existingVisual != null)
                    return existing;
                if (existing != null) UnityEngine.Object.Destroy(existing);
                _wideMarkers.Remove(peerKey);
                _wideMarkerVisuals.Remove(peerKey);
            }

            var clone = Instantiate(compass.gameObject, compass.parent);
            clone.name = GetMarkerName(peerIndex, true);
            clone.transform.position = compass.position;
            clone.transform.localScale = compass.localScale;
            clone.transform.localRotation = compass.localRotation;
            var visual = BuildVisual(clone, peerIndex, compass.gameObject);
            clone.SetActive(true);
            AssertVisualReady(clone, visual, peerIndex, true);
            _wideMarkers[peerKey] = clone;
            _wideMarkerVisuals[peerKey] = visual;
            return clone;
        }

        private void HideStaleWideMarkers()
        {
            foreach (var pair in _wideMarkers)
            {
                var marker = pair.Value;
                if (marker == null) continue;
                if (!_shownWidePeers.Contains(pair.Key) && marker.activeSelf)
                    marker.SetActive(false);
            }
        }

        private void HideWideMarkers()
        {
            try
            {
                foreach (var pair in _wideMarkers)
                {
                    var marker = pair.Value;
                    if (marker != null && marker.activeSelf) marker.SetActive(false);
                }
            }
            catch
            {
                // ignore
            }
        }

        private void DestroyAllWideMarkers()
        {
            foreach (var pair in _wideMarkers)
            {
                if (pair.Value != null) UnityEngine.Object.Destroy(pair.Value);
            }
            _wideMarkers.Clear();
            _wideMarkerVisuals.Clear();
            _shownWidePeers.Clear();
        }

        /// <summary>
        /// Resolves the scene-map position of a peer: exact position in the local room via
        /// GameMap.GetMapPosition (same-scene clone), or the centre of the partner's room
        /// when the room is really visible on the currently displayed map.
        /// </summary>
        private bool TryResolveSameScenePos(GameMap gameMap, RemoteHornetSpawner spawner, NetworkPeerId peer,
            ref SceneDiag why, out Vector2 mapPos)
        {
            mapPos = default;
            if (!TryGetPeerWorldPos(spawner, peer, ref why, out Vector2 worldPos)) return false;

            SceneDiag currentWhy = SceneDiag.None;
            if (TryGetCurrentSceneMapPos(gameMap, worldPos, out mapPos, ref currentWhy)) return true;

            // Ordering guard: the map can open (ZoomIn -> WorldMap or TryOpenQuickMap) in the
            // same frame a scene/zone change left currentScene* stale; refresh once per scene.
            if (TryRefreshCurrentScene(gameMap))
            {
                SceneDiag retryWhy = SceneDiag.None;
                if (TryGetCurrentSceneMapPos(gameMap, worldPos, out mapPos, ref retryWhy)) return true;
                if (retryWhy != SceneDiag.None) currentWhy = retryWhy;
            }

            // Fallback: locate the local room through the room index and reuse GetMapPosition.
            if (TryGetLocalRoomMapPos(gameMap, worldPos, out mapPos, ref currentWhy)) return true;

            why |= currentWhy;
            return false;
        }

        private bool TryRefreshCurrentScene(GameMap gameMap)
        {
            try
            {
                var gm = GameManager.instance;
                string key = gm != null ? gm.GetSceneNameString() ?? string.Empty : string.Empty;
                if (key.Length == 0 || string.Equals(key, _refreshedSceneKey, StringComparison.Ordinal)) return false;
                _refreshedSceneKey = key;
                gameMap.UpdateCurrentScene();
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Computes the map-space position of a world position in the hero's current scene
        /// using the GameMap's already-resolved current-scene data (the same input the game
        /// feeds to its compass icon).
        /// </summary>
        private bool TryGetCurrentSceneMapPos(GameMap gameMap, Vector2 partnerPos, out Vector2 mapPos, ref SceneDiag why)
        {
            mapPos = default;
            try
            {
                var scene = _fCurrentScene!.GetValue(gameMap) as GameMapScene;
                var sceneObj = _fCurrentSceneObj!.GetValue(gameMap) as GameObject;
                var scenePos = _fCurrentScenePos!.GetValue(gameMap) is Vector2 sp ? sp : default;
                var sceneSize = _fCurrentSceneSize!.GetValue(gameMap) is Vector2 ss ? ss : default;

                if (sceneObj == null)
                {
                    why |= SceneDiag.CurSceneNull;
                    return false;
                }
                if (!TryResolveSceneSize(gameMap, ref sceneSize))
                {
                    why |= SceneDiag.SizeZero;
                    return false;
                }

                object? mapPosResult = _mGetMapPosition!.Invoke(
                    gameMap, new object?[] { partnerPos, scene, sceneObj, scenePos, sceneSize });
                if (mapPosResult is not Vector2 result || IsInvalidMapPos(result))
                {
                    why |= SceneDiag.GetMapPosSentinel;
                    return false;
                }

                mapPos = result;
                return true;
            }
            catch
            {
                why |= SceneDiag.SceneInfoMiss;
                return false;
            }
        }

        private static bool TryGetPeerWorldPos(RemoteHornetSpawner spawner, NetworkPeerId peer, ref SceneDiag why, out Vector2 pos)
        {
            pos = default;
            try
            {
                if (!spawner.IsRemoteInSameScene(peer))
                {
                    why |= SceneDiag.SameScene;
                    return false;
                }
                if (!spawner.TryGetRemotePosition(peer, out float x, out float y) ||
                    float.IsNaN(x) || float.IsNaN(y) || float.IsInfinity(x) || float.IsInfinity(y))
                {
                    why |= SceneDiag.WorldPos;
                    return false;
                }
                pos = new Vector2(x, y);
                return true;
            }
            catch
            {
                why |= SceneDiag.WorldPos;
                return false;
            }
        }

        private static bool TryResolveSceneSize(GameMap gameMap, ref Vector2 sceneSize)
        {
            if (sceneSize.x <= 0f || sceneSize.y <= 0f || sceneSize.x > 1e6f || sceneSize.y > 1e6f)
            {
                var gm = GameManager.instance;
                float w = gm != null ? gm.GetSceneWidth() : 0f;
                float h = gm != null ? gm.GetSceneHeight() : 0f;
                if (w > 0f && h > 0f) sceneSize = new Vector2(w, h);
            }
            return sceneSize.x > 0f && sceneSize.y > 0f && sceneSize.x <= 1e6f && sceneSize.y <= 1e6f;
        }

        /// <summary>
        /// Fallback for the same-scene path: resolves the local GameMapScene by scene name
        /// and feeds it to GameMap.GetMapPosition with the tilemap-derived scene size.
        /// </summary>
        private bool TryGetLocalRoomMapPos(GameMap gameMap, Vector2 partnerPos, out Vector2 mapPos, ref SceneDiag why)
        {
            mapPos = default;
            try
            {
                var gm = GameManager.instance;
                if (gm == null)
                {
                    why |= SceneDiag.CurSceneNull;
                    return false;
                }
                string sceneName = gm.GetSceneNameString();
                if (string.IsNullOrEmpty(sceneName))
                {
                    why |= SceneDiag.CurSceneNull;
                    return false;
                }

                var room = FindLocalRoom(sceneName);
                if (room == null || room.gameObject == null || !room.transform.IsChildOf(gameMap.transform))
                {
                    why |= SceneDiag.SceneInfoMiss;
                    return false;
                }
                if (!TryGetRoomLocalPos(gameMap, room, out Vector2 scenePos))
                {
                    why |= SceneDiag.SceneInfoMiss;
                    return false;
                }

                Vector2 sceneSize = _fCurrentSceneSize!.GetValue(gameMap) is Vector2 cached ? cached : default;
                if (!TryResolveSceneSize(gameMap, ref sceneSize))
                {
                    why |= SceneDiag.SizeZero;
                    return false;
                }

                object? result = _mGetMapPosition!.Invoke(
                    gameMap, new object?[] { partnerPos, room, room.gameObject, scenePos, sceneSize });
                if (result is not Vector2 mapResult || IsInvalidMapPos(mapResult))
                {
                    why |= SceneDiag.GetMapPosSentinel;
                    return false;
                }
                mapPos = mapResult;
                return true;
            }
            catch
            {
                why |= SceneDiag.SceneInfoMiss;
                return false;
            }
        }

        private GameMapScene? FindLocalRoom(string sceneName)
        {
            try
            {
                int hash = GameManager.GetBaseSceneName(sceneName).GetHashCode();
                if (!_roomsByHash.TryGetValue(hash, out var rooms) || rooms == null) return null;
                GameMapScene? fallback = null;
                for (int i = 0; i < rooms.Count; i++)
                {
                    var room = rooms[i];
                    if (room == null) continue;
                    string name = room.Name;
                    if (string.IsNullOrEmpty(name)) name = room.gameObject.name;
                    if (!string.Equals(name, sceneName, StringComparison.Ordinal)) continue;
                    if (room.gameObject != null && room.gameObject.activeInHierarchy) return room;
                    fallback ??= room;
                }
                return fallback;
            }
            catch
            {
                return null;
            }
        }

        private static bool IsInvalidMapPos(Vector2 p)
        {
            if (float.IsNaN(p.x) || float.IsNaN(p.y) || float.IsInfinity(p.x) || float.IsInfinity(p.y)) return true;
            return p.x <= -999f && p.y <= -999f;
        }

        /// <summary>
        /// Cross-room lookup: takes the partner's latest scene hash from the clone spawner,
        /// finds matching GameMapScene candidates by name hash, and returns the room's map
        /// centre plus whether the room is actually drawn on the open map (zone active and
        /// sprite visible; hidden/unmapped rooms are not shown on the scene map, but the
        /// centre is still resolved so the wide-map icon keeps using the real room position).
        /// </summary>
        private bool TryGetPeerRoomMapPos(GameMap gameMap, RemoteHornetSpawner spawner, NetworkPeerId peer,
            ref SceneDiag why, out Vector2 mapPos, out bool roomVisible, out MapZone roomZone)
        {
            mapPos = default;
            roomVisible = false;
            roomZone = MapZone.NONE;
            try
            {
                if (!spawner.TryGetRemoteSceneHash(peer, out int hash) || hash == 0)
                {
                    why |= SceneDiag.RoomHashMiss;
                    return false;
                }
                if (!_roomsByHash.TryGetValue(hash, out var rooms) || rooms == null || rooms.Count == 0)
                {
                    why |= SceneDiag.RoomHashMiss;
                    return false;
                }

                SceneDiag hiddenWhy = SceneDiag.None;
                bool foundPos = false;
                Vector2 bestPos = default;
                MapZone bestZone = MapZone.NONE;
                for (int i = 0; i < rooms.Count; i++)
                {
                    var room = rooms[i];
                    if (room == null || room.gameObject == null) continue;
                    if (!TryGetRoomCenter(gameMap, room, out Vector2 pos))
                    {
                        hiddenWhy |= SceneDiag.SceneInfoMiss;
                        continue;
                    }

                    bool visible = IsRoomObjectVisible(room.gameObject, out SceneDiag visWhy);
                    if (visible)
                    {
                        mapPos = pos;
                        roomVisible = true;
                        roomZone = TryGetRoomZone(gameMap, room.transform);
                        return true;
                    }

                    if (!foundPos)
                    {
                        foundPos = true;
                        bestPos = pos;
                        bestZone = TryGetRoomZone(gameMap, room.transform);
                        hiddenWhy |= visWhy;
                    }
                }

                if (foundPos)
                {
                    mapPos = bestPos;
                    roomVisible = false;
                    roomZone = bestZone;
                    why |= hiddenWhy;
                    return true;
                }

                why |= hiddenWhy != SceneDiag.None ? hiddenWhy : SceneDiag.SceneInfoMiss;
                return false;
            }
            catch
            {
                why |= SceneDiag.RoomHashMiss;
                return false;
            }
        }

        private static MapZone TryGetRoomZone(GameMap gameMap, Transform sceneTransform)
        {
            try { return gameMap.GetMapZoneForScene(sceneTransform); }
            catch { return MapZone.NONE; }
        }

        private bool IsCurrentSceneRoomVisible(GameMap gameMap, ref SceneDiag why, out MapZone zone)
        {
            zone = MapZone.NONE;
            try
            {
                GameObject? sceneObj = _fCurrentSceneObj?.GetValue(gameMap) as GameObject;
                if (sceneObj == null)
                {
                    var gm = GameManager.instance;
                    string? sceneName = gm != null ? gm.GetSceneNameString() : null;
                    if (!string.IsNullOrEmpty(sceneName))
                    {
                        var room = FindLocalRoom(sceneName);
                        if (room != null) sceneObj = room.gameObject;
                    }
                }
                if (sceneObj == null)
                {
                    why |= SceneDiag.CurSceneNull;
                    return false;
                }
                zone = TryGetRoomZone(gameMap, sceneObj.transform);
                if (!IsRoomObjectVisible(sceneObj, out SceneDiag visWhy))
                {
                    why |= visWhy;
                    return false;
                }
                return true;
            }
            catch
            {
                why |= SceneDiag.SceneInfoMiss;
                return false;
            }
        }

        private static bool IsRoomObjectVisible(GameObject? obj, out SceneDiag why)
        {
            why = SceneDiag.None;
            try
            {
                if (obj == null || !obj.activeInHierarchy)
                {
                    why = SceneDiag.RoomInactive;
                    return false;
                }
                // The detailed map only draws a room when its SpriteRenderer is enabled and
                // has a sprite: unmapped Hidden rooms get sprite = null, hideCondition
                // disables the renderer, while Rough rooms stay visible as outlines
                // (IsMapped is false for those and must not be used as the visibility gate).
                var sr = obj.GetComponent<SpriteRenderer>();
                if (sr == null || !sr.enabled || sr.sprite == null)
                {
                    why = SceneDiag.RoomUnmapped;
                    return false;
                }
                return true;
            }
            catch
            {
                why = SceneDiag.RoomUnmapped;
                return false;
            }
        }

        private static bool TryGetRoomCenter(GameMap gameMap, GameMapScene room, out Vector2 mapPos)
        {
            mapPos = default;
            try
            {
                if (room == null || room.gameObject == null) return false;
                if (!room.transform.IsChildOf(gameMap.transform)) return false;
                // Exact room centre in GameMap-local space (accounts for nested parents and
                // sprite bounds offset); falls back to the room transform origin.
                try
                {
                    if (room.TryGetSpriteBounds(gameMap.transform, out Bounds bounds))
                    {
                        Vector3 center = bounds.center;
                        if (!float.IsNaN(center.x) && !float.IsNaN(center.y) &&
                            !float.IsInfinity(center.x) && !float.IsInfinity(center.y))
                        {
                            mapPos = new Vector2(center.x, center.y);
                            return true;
                        }
                    }
                }
                catch
                {
                    // fall through to the transform origin
                }
                return TryGetRoomLocalPos(gameMap, room, out mapPos);
            }
            catch
            {
                return false;
            }
        }

        private static bool TryGetRoomLocalPos(GameMap gameMap, GameMapScene room, out Vector2 localPos)
        {
            localPos = default;
            try
            {
                Vector3 p = gameMap.transform.InverseTransformPoint(room.transform.position);
                if (float.IsNaN(p.x) || float.IsNaN(p.y) || float.IsInfinity(p.x) || float.IsInfinity(p.y)) return false;
                localPos = new Vector2(p.x, p.y);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// True while the detailed scene map (GameMap) is actually displayed: the quick map
        /// always shows it, the inventory Map tab shows it only after ZoomIn (isZoomed);
        /// while the zone-overview wide map is open GameMap is not the active screen.
        /// </summary>
        private bool IsSceneMapDisplayed(GameMap gameMap, bool quickOpen)
        {
            if (quickOpen) return true;
            try
            {
                if (_fInventoryMapZoomed == null) return true;
                var manager = _fGameMapMapManager?.GetValue(gameMap) as InventoryMapManager;
                if (manager == null)
                {
                    if (_inventoryMapManager == null) _inventoryMapManager = FindFirstObjectByType<InventoryMapManager>();
                    manager = _inventoryMapManager;
                }
                if (manager != null && _fInventoryMapZoomed.GetValue(manager) is bool zoomed) return zoomed;
            }
            catch
            {
                // fall back to the previous behaviour
            }
            return true;
        }

        private static bool IsMapPosInViewport(GameMap gameMap, Vector2 mapPos)
        {
            try
            {
                var viewport = gameMap.ViewportEdge;
                if (viewport == null) return true;
                Vector3 world = gameMap.transform.TransformPoint(new Vector3(mapPos.x, mapPos.y, 0f));
                return viewport.OverlapPoint(world);
            }
            catch
            {
                return true;
            }
        }

        private string DescribeCloneFlags(ulong peerKey, GameMap gameMap)
        {
            if (!_markers.TryGetValue(peerKey, out var marker) || marker == null) return "none";
            bool active = marker.activeInHierarchy;
            bool self = marker.activeSelf;
            _markerVisuals.TryGetValue(peerKey, out var visual);
            bool srOn = visual != null && visual.AnyRendererEnabled;
            bool sprite = visual != null && visual.HasSprite;
            bool visibleAlpha = visual != null && visual.VisibleAlpha;
            bool wasDisabled = _markerWasDisabled.TryGetValue(peerKey, out bool wd) && wd;
            int order = visual != null ? visual.Order : int.MinValue;
            string layer = visual != null ? visual.LayerName : string.Empty;
            bool parentRoot = marker.transform.parent == gameMap.transform;
            bool sceneValid = marker.scene.IsValid();
            return $"a{(active ? 1 : 0)}s{(self ? 1 : 0)}r{(srOn ? 1 : 0)}p{(sprite ? 1 : 0)}v{(visibleAlpha ? 1 : 0)}d{(wasDisabled ? 1 : 0)}o{order}l{layer}pr{(parentRoot ? 1 : 0)}sv{(sceneValid ? 1 : 0)}";
        }

        private string DescribeWideFlags(ulong peerKey, InventoryWideMap? wideMap)
        {
            string why = _wideDebug.TryGetValue(peerKey, out var dbg) && !string.IsNullOrEmpty(dbg.Why)
                ? dbg.Why!
                : "none";
            if (!_wideMarkers.TryGetValue(peerKey, out var marker) || marker == null)
                return $"none:{why}";
            bool active = marker.activeInHierarchy;
            bool self = marker.activeSelf;
            bool parentOk = false;
            if (wideMap != null && _fWideCompassIcon != null)
            {
                try
                {
                    var compass = _fWideCompassIcon.GetValue(wideMap) as Transform;
                    parentOk = compass != null && marker.transform.parent == compass.parent;
                }
                catch
                {
                    // ignore: diagnostics only
                }
            }
            _wideMarkerVisuals.TryGetValue(peerKey, out var visual);
            bool rendererOn = visual != null && visual.AnyRendererEnabled;
            bool sprite = visual != null && visual.HasSprite;
            bool visibleAlpha = visual != null && visual.VisibleAlpha;
            int order = visual != null ? visual.Order : int.MinValue;
            bool sceneValid = marker.scene.IsValid();
            return $"e1a{(active ? 1 : 0)}s{(self ? 1 : 0)}p{(parentOk ? 1 : 0)}r{(rendererOn ? 1 : 0)}sp{(sprite ? 1 : 0)}v{(visibleAlpha ? 1 : 0)}o{order}sv{(sceneValid ? 1 : 0)}w{why}";
        }

        private string BuildDiagDetails(GameMap gameMap, InventoryWideMap? wideMap, RemoteHornetSpawner spawner,
            IReadOnlyList<NetworkPeerId> peers, bool quickOpen)
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                sb.Append("dispZone=").Append(DescribeDisplayedZone(gameMap, wideMap, quickOpen));
                Vector3 mapLocal = gameMap.transform.localPosition;
                Vector3 mapScale = gameMap.transform.localScale;
                bool hasViewport = false;
                try { hasViewport = gameMap.ViewportEdge != null; } catch { }
                sb.Append(" mapT=(").Append(F(mapLocal.x)).Append(',').Append(F(mapLocal.y))
                  .Append(") scale=").Append(F(mapScale.x))
                  .Append(" vpEdge=").Append(hasViewport ? '1' : '0');
                var compass = _fCompassIcon?.GetValue(gameMap) as GameObject;
                if (compass != null)
                {
                    Vector3 cp = compass.transform.localPosition;
                    var compassVisual = BuildVisual(compass, 0, null);
                    sb.Append(" compass[active=").Append(compass.activeInHierarchy ? '1' : '0')
                      .Append(" local=(").Append(F(cp.x)).Append(',').Append(F(cp.y)).Append(") order=")
                      .Append(compassVisual.Order)
                      .Append(" sr=").Append(compassVisual.HasSprite && compassVisual.AnyRendererEnabled ? '1' : '0')
                      .Append(" col=").Append(FormatColor(compassVisual.PrimaryColor))
                      .Append(" tk=").Append(compassVisual.Tk2dSprites.Count)
                      .Append(" kl=").Append(compassVisual.FadeGroups.Count)
                      .Append(']');
                }
                else
                {
                    sb.Append(" compass=null");
                }

                for (int i = 0; i < peers.Count; i++)
                {
                    var peer = peers[i];
                    sb.Append(" p").Append(i).Append('[');
                    if (_peerDebug.TryGetValue(peer.Value, out var dbg))
                    {
                        sb.Append("path=").Append(dbg.SameScene ? "local" : (dbg.HavePos ? "room" : "none"))
                          .Append(" map=(").Append(F(dbg.MapPos.x)).Append(',').Append(F(dbg.MapPos.y)).Append(')')
                          .Append(" vis=").Append(dbg.Visible ? '1' : '0')
                          .Append(" vp=").Append(dbg.InViewport ? '1' : '0')
                          .Append(" zone=").Append(dbg.Zone)
                          .Append(" why=").Append(FormatSceneDiag(dbg.Why));
                        string? roomName = LookupRoomName(spawner, peer);
                        if (!string.IsNullOrEmpty(roomName)) sb.Append(" room=").Append(roomName);
                    }
                    if (_markers.TryGetValue(peer.Value, out var marker) && marker != null)
                    {
                        _markerVisuals.TryGetValue(peer.Value, out var visual);
                        Vector3 lp = marker.transform.localPosition;
                        bool wasDisabled = _markerWasDisabled.TryGetValue(peer.Value, out bool wd) && wd;
                        bool rendererOn = visual != null && visual.AnyRendererEnabled;
                        bool spriteOk = visual != null && visual.HasSprite;
                        sb.Append(" clone[active=").Append(marker.activeInHierarchy ? '1' : '0')
                          .Append(" self=").Append(marker.activeSelf ? '1' : '0')
                          .Append(" local=(").Append(F(lp.x)).Append(',').Append(F(lp.y)).Append(',').Append(F(lp.z)).Append(')')
                          .Append(" sr=").Append(rendererOn ? '1' : '0')
                          .Append(" sprite=").Append(spriteOk ? '1' : '0')
                          .Append(" visible=").Append(visual != null && visual.AnyRendererVisible ? '1' : '0')
                          .Append(" col=").Append(FormatColor(visual != null ? visual.PrimaryColor : Color.clear))
                          .Append(" tk=").Append(visual != null ? visual.Tk2dSprites.Count : 0)
                          .Append(" kl=").Append(visual != null ? visual.FadeGroups.Count : 0)
                          .Append(" prevDisabled=").Append(wasDisabled ? '1' : '0')
                          .Append(" order=").Append(visual != null ? visual.Order : int.MinValue)
                          .Append(" layer=").Append(visual != null ? visual.LayerName : string.Empty)
                          .Append(" parentRoot=").Append(marker.transform.parent == gameMap.transform ? '1' : '0')
                          .Append(']');
                    }
                    sb.Append(']');
                    sb.Append(" w").Append(i).Append('[');
                    AppendWideDebug(sb, peer.Value, wideMap);
                    sb.Append(']');
                }
            }
            catch
            {
                // diagnostics must never break the marker
            }
            return sb.ToString();
        }

        private string? LookupRoomName(RemoteHornetSpawner spawner, NetworkPeerId peer)
        {
            try
            {
                if (!spawner.TryGetRemoteSceneHash(peer, out int hash) || hash == 0) return null;
                if (!_roomsByHash.TryGetValue(hash, out var rooms) || rooms == null) return null;
                for (int i = 0; i < rooms.Count; i++)
                {
                    var room = rooms[i];
                    if (room == null || room.gameObject == null) continue;
                    string name = room.Name;
                    if (string.IsNullOrEmpty(name)) name = room.gameObject.name;
                    if (!string.IsNullOrEmpty(name)) return name;
                }
            }
            catch
            {
                // ignore
            }
            return null;
        }

        private static string DescribeDisplayedZone(GameMap gameMap, InventoryWideMap? wideMap, bool quickOpen)
        {
            try
            {
                MapZone current = gameMap.GetCurrentMapZone();
                if (quickOpen) return current.ToString();
                if (wideMap != null)
                {
                    var pieces = wideMap.DefaultSelectables;
                    if (pieces != null && pieces.Length > 0)
                    {
                        var piece = gameMap.GetClosestWideMapZone(pieces);
                        if (piece != null)
                        {
                            MapZone displayed = ContainsZone(piece, current) ? current : piece.ZoomToZone;
                            return $"{displayed}({piece.name})";
                        }
                    }
                }
            }
            catch
            {
                // ignore: diagnostics only
            }
            return "?";
        }

        private static string F(float value) => value.ToString("0.0", CultureInfo.InvariantCulture);

        private void AppendWideDebug(System.Text.StringBuilder sb, ulong peerKey, InventoryWideMap? wideMap)
        {
            try
            {
                _wideMarkers.TryGetValue(peerKey, out var marker);
                _wideMarkerVisuals.TryGetValue(peerKey, out var visual);
                _wideDebug.TryGetValue(peerKey, out var wd);
                bool exists = marker != null;
                bool parentOk = false;
                if (exists && wideMap != null && _fWideCompassIcon != null)
                {
                    try
                    {
                        var compass = _fWideCompassIcon.GetValue(wideMap) as Transform;
                        parentOk = compass != null && marker!.transform.parent == compass.parent;
                    }
                    catch
                    {
                        // ignore: diagnostics only
                    }
                }
                sb.Append("ex=").Append(exists ? '1' : '0')
                  .Append(" act=").Append(exists && marker!.activeSelf ? '1' : '0')
                  .Append(" actH=").Append(exists && marker!.activeInHierarchy ? '1' : '0')
                  .Append(" par=").Append(exists && parentOk ? '1' : '0')
                  .Append(" sr=").Append(visual != null ? visual.SpriteRenderers.Count : 0)
                  .Append(" srOn=").Append(visual != null ? visual.EnabledSpriteRendererCount : 0)
                  .Append(" spr=").Append(visual != null && visual.HasSprite ? '1' : '0')
                  .Append(" tk=").Append(visual != null ? visual.Tk2dSprites.Count : 0)
                  .Append(" col=").Append(FormatColor(visual != null ? visual.PrimaryColor : Color.clear))
                  .Append(" kl=").Append(visual != null ? visual.FadeGroups.Count : 0)
                  .Append(" order=").Append(visual != null ? visual.Order : int.MinValue)
                  .Append(" piece=").Append(!string.IsNullOrEmpty(wd.Piece) ? wd.Piece! : "-")
                  .Append(" node=(").Append(F(wd.Node.x)).Append(',').Append(F(wd.Node.y)).Append(')')
                  .Append(" bpos=(").Append(F(wd.BoundsPos.x)).Append(',').Append(F(wd.BoundsPos.y)).Append(')')
                  .Append(" wp=(").Append(F(wd.WorldPos.x)).Append(',').Append(F(wd.WorldPos.y)).Append(')')
                  .Append(" wfade=").Append(FormatWideFade(wideMap))
                  .Append(" wideWhy=").Append(string.IsNullOrEmpty(wd.Why) ? "none" : wd.Why);
            }
            catch
            {
                // ignore: diagnostics only
            }
        }

        private static string FormatWideFade(InventoryWideMap? wideMap)
        {
            if (wideMap == null || _fWideFadeGroup == null) return "-";
            try
            {
                object? fade = _fWideFadeGroup.GetValue(wideMap);
                if (fade == null) return "-";
                const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
                var alphaSelf = fade.GetType().GetProperty("AlphaSelf", flags);
                if (alphaSelf != null && alphaSelf.GetValue(fade) is float self) return F(self);
                var alphaTotal = fade.GetType().GetProperty("AlphaTotal", flags);
                if (alphaTotal != null && alphaTotal.GetValue(fade) is float total) return F(total);
            }
            catch
            {
                // ignore: diagnostics only
            }
            return "-";
        }

        private static string FormatColor(Color c)
        {
            Color32 c32 = c;
            return c32.r.ToString("X2", CultureInfo.InvariantCulture)
                 + c32.g.ToString("X2", CultureInfo.InvariantCulture)
                 + c32.b.ToString("X2", CultureInfo.InvariantCulture)
                 + c32.a.ToString("X2", CultureInfo.InvariantCulture);
        }

        private void EnsureRoomIndex(GameMap gameMap)
        {
            if (ReferenceEquals(_roomIndexMap, gameMap) && _roomsByHash.Count > 0) return;

            _roomIndexMap = gameMap;
            _roomsByHash.Clear();
            try
            {
                var rooms = FindObjectsByType<GameMapScene>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                for (int i = 0; i < rooms.Length; i++)
                {
                    var room = rooms[i];
                    if (room == null) continue;
                    string name = room.Name;
                    if (string.IsNullOrEmpty(name)) name = room.gameObject.name;
                    if (string.IsNullOrEmpty(name)) continue;
                    // GameManager hashes GetBaseSceneName(sceneName), so sub-scene suffixes
                    // must be stripped the same way for the hash to match the peer's hash.
                    int hash = GameManager.GetBaseSceneName(name).GetHashCode();
                    if (!_roomsByHash.TryGetValue(hash, out var list))
                    {
                        list = new List<GameMapScene>(1);
                        _roomsByHash[hash] = list;
                    }
                    if (!list.Contains(room)) list.Add(room);
                }
            }
            catch
            {
                // leave the index empty; the marker simply stays hidden for other rooms
            }
        }

        private static string FormatSceneDiag(SceneDiag diag)
        {
            if (diag == SceneDiag.None) return "none";
            var sb = new System.Text.StringBuilder();
            AppendDiagFlag(ref sb, diag, SceneDiag.SameScene, "sameScene");
            AppendDiagFlag(ref sb, diag, SceneDiag.WorldPos, "worldPos");
            AppendDiagFlag(ref sb, diag, SceneDiag.CurSceneNull, "curSceneNull");
            AppendDiagFlag(ref sb, diag, SceneDiag.SizeZero, "sizeZero");
            AppendDiagFlag(ref sb, diag, SceneDiag.GetMapPosSentinel, "getMapPos=-1000");
            AppendDiagFlag(ref sb, diag, SceneDiag.RoomHashMiss, "roomHashMiss");
            AppendDiagFlag(ref sb, diag, SceneDiag.RoomInactive, "roomInactive");
            AppendDiagFlag(ref sb, diag, SceneDiag.RoomUnmapped, "roomUnmapped");
            AppendDiagFlag(ref sb, diag, SceneDiag.SceneInfoMiss, "sceneInfoMiss");
            AppendDiagFlag(ref sb, diag, SceneDiag.WideView, "wideView");
            AppendDiagFlag(ref sb, diag, SceneDiag.Offscreen, "offscreen");
            return sb.ToString();
        }

        private static void AppendDiagFlag(ref System.Text.StringBuilder sb, SceneDiag all, SceneDiag flag, string name)
        {
            if ((all & flag) == 0) return;
            if (sb.Length > 0) sb.Append('|');
            sb.Append(name);
        }

        private void ShowMarkerAt(GameMap gameMap, NetworkPeerId peer, int peerIndex, Vector2 mapPos)
        {
            EnsureMarkerClone(gameMap, peer.Value, peerIndex);
            if (!_markers.TryGetValue(peer.Value, out var marker) || marker == null) return;
            if (!_markerVisuals.TryGetValue(peer.Value, out var visual) || visual == null)
            {
                visual = BuildVisual(marker, peerIndex, null);
                _markerVisuals[peer.Value] = visual;
            }

            bool wasDisabled = !marker.activeInHierarchy || visual.HasDisabledRenderer;
            _markerWasDisabled[peer.Value] = wasDisabled;

            // Re-assert each frame: DisableAllAreas() (called on map re-setup) deactivates any
            // child of the GameMap root that is not whitelisted; we simply turn it back on.
            // Match compassIcon's own positioning: the game uses SetLocalPosition2D(Vector2),
            // which preserves the icon's z from the prefab/clone.
            var t = marker.transform;
            t.localPosition = new Vector3(mapPos.x, mapPos.y, t.localPosition.z);
            if (!marker.activeSelf) marker.SetActive(true);
            AssertVisualReady(marker, visual, peerIndex, true);
            _shownPeers.Add(peer.Value);
        }

        private void HideStaleMarkers()
        {
            foreach (var pair in _markers)
            {
                var marker = pair.Value;
                if (marker == null) continue;
                if (!_shownPeers.Contains(pair.Key) && marker.activeSelf)
                    marker.SetActive(false);
            }
        }

        private static MethodInfo? MGetPane; // InventoryPaneList.GetPane(PaneTypes)
        private static FieldInfo? FPaneListInstance; // InventoryPaneList._instance
        private static PropertyInfo? PIsPaneActive; // InventoryPane.IsPaneActive

        private static object? GetPaneList()
        {
            if (FPaneListInstance == null)
            {
                FPaneListInstance = typeof(InventoryPaneList).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic);
                if (FPaneListInstance == null) return null;
            }
            return FPaneListInstance.GetValue(null) as InventoryPaneList;
        }

        private static object? InvokeGetPane(object list)
        {
            if (MGetPane == null)
            {
                MGetPane = typeof(InventoryPaneList).GetMethod("GetPane", new[] { typeof(InventoryPaneList.PaneTypes) });
                if (MGetPane == null) return null;
            }
            if (PIsPaneActive == null)
            {
                PIsPaneActive = typeof(InventoryPaneBase).GetProperty("IsPaneActive", BindingFlags.Public | BindingFlags.Instance);
            }
            try
            {
                return MGetPane.Invoke(list, new object[] { InventoryPaneList.PaneTypes.Map });
            }
            catch
            {
                return null;
            }
        }

        private static bool TryGetPartnerWorldPosition(out Vector2 pos)
        {
            pos = default;
            var plugin = SilksongCoopPlugin.Instance;
            var session = plugin?.SessionState;
            var spawner = plugin?.CloneSpawner;
            if (session == null || spawner == null || !session.IsConnected) return false;

            // Prefer all connected peers; fall back to the single RemotePeerId.
            var peers = session.RemotePeerIds;
            if (peers != null && peers.Count > 0)
            {
                for (int i = 0; i < peers.Count; i++)
                {
                    var peer = peers[i];
                    if (TryGetPeerPos(spawner, peer, out pos)) return true;
                }
                return false;
            }

            if (session.RemotePeerId is NetworkPeerId single)
                return TryGetPeerPos(spawner, single, out pos);

            return false;
        }

        private static bool TryGetPeerPos(RemoteHornetSpawner spawner, NetworkPeerId peer, out Vector2 pos)
        {
            pos = default;
            try
            {
                if (!spawner.IsRemoteInSameScene(peer)) return false;
                if (!spawner.TryGetRemotePosition(peer, out float x, out float y)) return false;
                if (float.IsNaN(x) || float.IsNaN(y) || float.IsInfinity(x) || float.IsInfinity(y)) return false;
                pos = new Vector2(x, y);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void EnsureMarkerClone(GameMap gameMap, ulong peerKey, int peerIndex)
        {
            if (!ReferenceEquals(_markerOwnerMap, gameMap))
            {
                DestroyAllMarkers();
                _markerOwnerMap = gameMap;
            }
            if (_fCompassIcon == null) return;
            var compass = _fCompassIcon.GetValue(gameMap) as GameObject;
            if (compass == null) return;

            if (_markers.TryGetValue(peerKey, out var existing))
            {
                bool valid = existing != null &&
                             existing.scene.IsValid() &&
                             existing.transform.parent == gameMap.transform;
                if (valid && _markerVisuals.TryGetValue(peerKey, out var existingVisual) && existingVisual != null)
                    return;
                if (existing != null) UnityEngine.Object.Destroy(existing);
                _markers.Remove(peerKey);
                _markerVisuals.Remove(peerKey);
            }

            // Clone the compass icon (same world-space sprite pipeline, survives map redraws
            // via per-frame re-activation).
            var clone = Instantiate(compass, gameMap.transform);
            clone.name = GetMarkerName(peerIndex, false);
            var visual = BuildVisual(clone, peerIndex, compass);
            clone.SetActive(true);
            AssertVisualReady(clone, visual, peerIndex, true);
            _markers[peerKey] = clone;
            _markerVisuals[peerKey] = visual;
        }

        private void DestroyAllMarkers()
        {
            foreach (var pair in _markers)
            {
                if (pair.Value != null) UnityEngine.Object.Destroy(pair.Value);
            }
            _markers.Clear();
            _markerVisuals.Clear();
            _shownPeers.Clear();
        }

        private void HideMarker()
        {
            try
            {
                foreach (var pair in _markers)
                {
                    var marker = pair.Value;
                    if (marker != null && marker.activeSelf) marker.SetActive(false);
                }
            }
            catch
            {
                // ignore
            }
            HideWideMarkers();
            _diagState = string.Empty;
        }

        private static bool TryResolveReflection()
        {
            if (_reflectionResolved) return _fCompassIcon != null && _mGetMapPosition != null;

            _reflectionResolved = true;
            try
            {
                const BindingFlags nonPublic = BindingFlags.Instance | BindingFlags.NonPublic;
                var t = typeof(GameMap);
                _fCompassIcon = t.GetField("compassIcon", nonPublic);
                _fCurrentScene = t.GetField("currentScene", nonPublic);
                _fCurrentSceneObj = t.GetField("currentSceneObj", nonPublic);
                _fCurrentScenePos = t.GetField("currentScenePos", nonPublic);
                _fCurrentSceneSize = t.GetField("currentSceneSize", nonPublic);
                _mGetMapPosition = t.GetMethod("GetMapPosition", nonPublic);
                _fGameMapMapManager = t.GetField("mapManager", nonPublic);
                _fInventoryMapZoomed = typeof(InventoryMapManager).GetField("isZoomed", nonPublic);

                if (_fCompassIcon == null || _fCurrentScene == null || _fCurrentSceneObj == null ||
                    _fCurrentScenePos == null || _fCurrentSceneSize == null || _mGetMapPosition == null)
                {
                    LogOnce($"{LogTag} required GameMap members not found; marker disabled");
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                LogOnce($"{LogTag} reflection resolution failed: {ex.Message}");
                return false;
            }
        }

        private static int NormalizeSlot(int slot)
        {
            if (slot == 0) return 0;
            if (slot == 1) return 1;
            return 2;
        }

        private static string GetMarkerName(int slot, bool wide)
        {
            switch (NormalizeSlot(slot))
            {
                case 0: return wide ? "CoopPartnerMarker_Wide_P1" : "CoopPartnerMarker_P1";
                case 1: return wide ? "CoopPartnerMarker_Wide_P2" : "CoopPartnerMarker_P2";
                default: return wide ? "CoopPartnerMarker_Wide_P3" : "CoopPartnerMarker_P3";
            }
        }

        private static Color GetSlotTint(int slot)
        {
            switch (NormalizeSlot(slot))
            {
                case 0: return new Color(1.00f, 0.72f, 0.25f, 1f); // P1 warm
                case 1: return new Color(0.25f, 0.75f, 1.00f, 1f); // P2 azure
                default: return new Color(1.00f, 0.35f, 0.95f, 1f); // P3 magenta
            }
        }

        private sealed class MarkerVisual
        {
            public readonly List<SpriteRenderer> SpriteRenderers = new List<SpriteRenderer>();
            public readonly List<tk2dSprite> Tk2dSprites = new List<tk2dSprite>();
            public readonly List<Renderer> Renderers = new List<Renderer>();
            public readonly List<Component> FadeGroups = new List<Component>();
            public Renderer? SourceRenderer;
            public Renderer? PrimaryRenderer;
            public SpriteRenderer? PrimarySprite;
            public tk2dSprite? PrimaryTk2d;
            public Color Tint = Color.white;

            public int EnabledSpriteRendererCount
            {
                get
                {
                    int count = 0;
                    for (int i = 0; i < SpriteRenderers.Count; i++)
                    {
                        var sr = SpriteRenderers[i];
                        if (sr != null && sr.enabled) count++;
                    }
                    return count;
                }
            }

            public bool HasDisabledRenderer
            {
                get
                {
                    for (int i = 0; i < Renderers.Count; i++)
                    {
                        var r = Renderers[i];
                        if (r != null && !r.enabled) return true;
                    }
                    return false;
                }
            }

            public bool AnyRendererEnabled
            {
                get
                {
                    for (int i = 0; i < Renderers.Count; i++)
                    {
                        var r = Renderers[i];
                        if (r != null && r.enabled) return true;
                    }
                    return false;
                }
            }

            public bool AnyRendererVisible
            {
                get
                {
                    for (int i = 0; i < Renderers.Count; i++)
                    {
                        var r = Renderers[i];
                        if (r != null && r.enabled && r.isVisible) return true;
                    }
                    return false;
                }
            }

            public bool HasSprite
            {
                get
                {
                    for (int i = 0; i < SpriteRenderers.Count; i++)
                    {
                        var sr = SpriteRenderers[i];
                        if (sr != null && sr.sprite != null) return true;
                    }
                    for (int i = 0; i < Tk2dSprites.Count; i++)
                    {
                        var sp = Tk2dSprites[i];
                        if (sp == null) continue;
                        try
                        {
                            if (sp.Collection != null) return true;
                        }
                        catch
                        {
                            // ignore
                        }
                    }
                    return false;
                }
            }

            public Color PrimaryColor
            {
                get
                {
                    try
                    {
                        if (PrimarySprite != null) return PrimarySprite.color;
                        if (PrimaryTk2d != null) return PrimaryTk2d.color;
                    }
                    catch
                    {
                        // ignore
                    }
                    return Color.white;
                }
            }

            public int Order => PrimaryRenderer != null ? PrimaryRenderer.sortingOrder : int.MinValue;

            public string LayerName => PrimaryRenderer != null ? PrimaryRenderer.sortingLayerName : string.Empty;

            public bool VisibleAlpha => PrimaryColor.a > 0.01f && AnyRendererEnabled;
        }

        private sealed class FadeGroupAccessor
        {
            public PropertyInfo? AlphaSelf;
            public MethodInfo? UpdateAndRefresh;
            public MethodInfo? UpdateAlpha;
            public bool RefreshTakesForce;
        }

        private static readonly Dictionary<Type, FadeGroupAccessor> _fadeAccessors = new Dictionary<Type, FadeGroupAccessor>();

        private static FadeGroupAccessor GetFadeAccessor(Type type)
        {
            if (_fadeAccessors.TryGetValue(type, out var cached)) return cached;
            var acc = new FadeGroupAccessor();
            try
            {
                const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
                acc.AlphaSelf = type.GetProperty("AlphaSelf", flags);
                if (acc.AlphaSelf != null && (!acc.AlphaSelf.CanWrite || acc.AlphaSelf.PropertyType != typeof(float)))
                    acc.AlphaSelf = null;
                acc.UpdateAndRefresh = type.GetMethod("UpdateAndRefresh", flags, null, new[] { typeof(bool) }, null);
                if (acc.UpdateAndRefresh != null)
                {
                    acc.RefreshTakesForce = true;
                }
                else
                {
                    acc.UpdateAndRefresh = type.GetMethod("UpdateAndRefresh", flags, null, Type.EmptyTypes, null);
                }
                acc.UpdateAlpha = type.GetMethod("UpdateAlpha", flags, null, new[] { typeof(float), typeof(bool) }, null);
            }
            catch
            {
                // ignore
            }
            _fadeAccessors[type] = acc;
            return acc;
        }

        private static bool IsNestedFadeGroupComponent(Component component)
        {
            try
            {
                for (Type? t = component.GetType(); t != null; t = t.BaseType)
                {
                    if (t.FullName == "TeamCherry.NestedFadeGroup.NestedFadeGroupBase") return true;
                    if (t == typeof(MonoBehaviour) || t == typeof(Component)) break;
                }
            }
            catch
            {
                // ignore
            }
            return false;
        }

        private static MarkerVisual BuildVisual(GameObject root, int slot, GameObject? source)
        {
            var visual = new MarkerVisual();
            visual.Tint = GetSlotTint(slot);
            try
            {
                var srs = root.GetComponentsInChildren<SpriteRenderer>(true);
                for (int i = 0; i < srs.Length; i++)
                {
                    if (srs[i] != null) visual.SpriteRenderers.Add(srs[i]);
                }
                var tk2ds = root.GetComponentsInChildren<tk2dSprite>(true);
                for (int i = 0; i < tk2ds.Length; i++)
                {
                    if (tk2ds[i] != null) visual.Tk2dSprites.Add(tk2ds[i]);
                }
                var renderers = root.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < renderers.Length; i++)
                {
                    if (renderers[i] != null) visual.Renderers.Add(renderers[i]);
                }
                var behaviours = root.GetComponentsInChildren<MonoBehaviour>(true);
                for (int i = 0; i < behaviours.Length; i++)
                {
                    var mb = behaviours[i];
                    if (mb != null && IsNestedFadeGroupComponent(mb)) visual.FadeGroups.Add(mb);
                }

                if (visual.SpriteRenderers.Count > 0) visual.PrimarySprite = visual.SpriteRenderers[0];
                if (visual.Tk2dSprites.Count > 0) visual.PrimaryTk2d = visual.Tk2dSprites[0];
                if (visual.PrimarySprite != null)
                {
                    visual.PrimaryRenderer = visual.PrimarySprite;
                }
                else if (visual.PrimaryTk2d != null)
                {
                    visual.PrimaryRenderer = visual.PrimaryTk2d.GetComponent<Renderer>();
                }
                if (visual.PrimaryRenderer == null && visual.Renderers.Count > 0)
                    visual.PrimaryRenderer = visual.Renderers[0];

                if (source != null)
                {
                    if (visual.PrimarySprite != null)
                    {
                        var sourceSprites = source.GetComponentsInChildren<SpriteRenderer>(true);
                        if (sourceSprites.Length > 0) visual.SourceRenderer = sourceSprites[0];
                    }
                    if (visual.SourceRenderer == null && visual.PrimaryTk2d != null)
                    {
                        var sourceTk2d = source.GetComponentsInChildren<tk2dSprite>(true);
                        if (sourceTk2d.Length > 0) visual.SourceRenderer = sourceTk2d[0].GetComponent<Renderer>();
                    }
                    if (visual.SourceRenderer == null)
                    {
                        var sourceRenderers = source.GetComponentsInChildren<Renderer>(true);
                        if (sourceRenderers.Length > 0) visual.SourceRenderer = sourceRenderers[0];
                    }
                }
            }
            catch
            {
                // ignore: the marker stays visually minimal but must not break the map
            }
            return visual;
        }

        private static void AssertVisualReady(GameObject clone, MarkerVisual visual, int slot, bool forceFadeVisible)
        {
            try
            {
                Color tint = GetSlotTint(slot);
                visual.Tint = tint;
                for (int i = 0; i < visual.SpriteRenderers.Count; i++)
                {
                    var sr = visual.SpriteRenderers[i];
                    if (sr == null) continue;
                    if (!sr.enabled) sr.enabled = true;
                    Color c = sr.color;
                    if (c.r != tint.r || c.g != tint.g || c.b != tint.b)
                        sr.color = new Color(tint.r, tint.g, tint.b, c.a);
                }
                for (int i = 0; i < visual.Tk2dSprites.Count; i++)
                {
                    var sp = visual.Tk2dSprites[i];
                    if (sp == null) continue;
                    try
                    {
                        if (!sp.enabled) sp.enabled = true;
                        Color c = sp.color;
                        if (c.r != tint.r || c.g != tint.g || c.b != tint.b)
                            sp.color = new Color(tint.r, tint.g, tint.b, c.a);
                    }
                    catch
                    {
                        // ignore: a collection-less tk2dSprite can throw while updating colours
                    }
                }
                for (int i = 0; i < visual.Renderers.Count; i++)
                {
                    var r = visual.Renderers[i];
                    if (r != null && !r.enabled) r.enabled = true;
                }
                SyncSorting(visual);
                for (int i = 0; i < visual.FadeGroups.Count; i++)
                {
                    var fg = visual.FadeGroups[i];
                    if (fg != null) ForceFadeGroupVisible(fg, forceFadeVisible);
                }
            }
            catch
            {
                // ignore: visual readiness is best-effort
            }
        }

        private static void SyncSorting(MarkerVisual visual)
        {
            try
            {
                var src = visual.SourceRenderer;
                if (src == null) return;
                int order = src.sortingOrder;
                int layerId = src.sortingLayerID;
                string layerName = src.sortingLayerName;
                for (int i = 0; i < visual.Renderers.Count; i++)
                {
                    var r = visual.Renderers[i];
                    if (r == null) continue;
                    if (r.sortingOrder != order) r.sortingOrder = order;
                    if (r.sortingLayerID != layerId)
                    {
                        if (!string.IsNullOrEmpty(layerName)) r.sortingLayerName = layerName;
                        else r.sortingLayerID = layerId;
                    }
                }
            }
            catch
            {
                // ignore
            }
        }

        private static void ForceFadeGroupVisible(Component component, bool forceParentAlphaOne)
        {
            try
            {
                if (component is Behaviour behaviour && !behaviour.enabled) behaviour.enabled = true;
                var acc = GetFadeAccessor(component.GetType());
                if (acc.AlphaSelf != null)
                {
                    try
                    {
                        object? current = acc.AlphaSelf.GetValue(component);
                        if (current is not float value || value < 0.999f)
                            acc.AlphaSelf.SetValue(component, 1f);
                    }
                    catch
                    {
                        try { acc.AlphaSelf.SetValue(component, 1f); } catch { /* ignore */ }
                    }
                }
                if (acc.UpdateAndRefresh != null)
                {
                    object?[] args = acc.RefreshTakesForce ? new object?[] { true } : Array.Empty<object?>();
                    acc.UpdateAndRefresh.Invoke(component, args);
                }
                if (forceParentAlphaOne && acc.UpdateAlpha != null)
                {
                    acc.UpdateAlpha.Invoke(component, new object?[] { 1f, true });
                }
            }
            catch
            {
                // ignore: NestedFadeGroup lives in an optional game assembly
            }
        }

        private static void LogOnce(string message)
        {
            try { SilksongCoopPlugin.LogInfo(message); } catch { /* ignore */ }
        }
    }
}
