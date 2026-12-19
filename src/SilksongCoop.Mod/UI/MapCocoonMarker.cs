using System;
using System.Collections.Generic;
using System.Reflection;
using GlobalEnums;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.State;
using UnityEngine;

namespace SilksongCoop.Mod.UI
{
    /// <summary>
    /// Draws shared wallet cocoon icons on the in-game map (scene map / quick map and the wide
    /// zone overview).
    /// - Own cocoon: the game already draws it at the exact spot (GameMap.shadeMarker and
    ///   InventoryWideMap.corpseIcon from PlayerData.HeroCorpseScene); both are tinted with the
    ///   own colour (gold) so it differs from a partner's cocoon.
    /// - Partner cocoons: clones of the map compass icon tinted with the friend colour (blue),
    ///   placed at the cocoon's own position: in the local room via GameMap.GetMapPosition with
    ///   the cocoon's world position (same call the game uses for its compass); in another room
    ///   via GameMap.GetSceneInfo + GetMapPosition with the room's scene size sent in the
    ///   additive WalletCocoonExtra packet (0x6A), falling back to the room centre.
    /// </summary>
    public sealed class MapCocoonMarker : MonoBehaviour
    {
        private const string LogTag = "[MapCocoon]";

        private static MapCocoonMarker? _instance;

        // GameMap / InventoryWideMap reflection (resolved lazily, cached once).
        private static bool _reflectionResolved;
        private static FieldInfo? _fCompassIcon;       // GameMap.compassIcon (GameObject)
        private static FieldInfo? _fCurrentScene;      // GameMap.currentScene (GameMapScene)
        private static FieldInfo? _fCurrentSceneObj;   // GameMap.currentSceneObj (GameObject)
        private static FieldInfo? _fCurrentScenePos;   // GameMap.currentScenePos (Vector2)
        private static FieldInfo? _fCurrentSceneSize;  // GameMap.currentSceneSize (Vector2)
        private static MethodInfo? _mGetMapPosition;   // Vector2 GetMapPosition(Vector2, GameMapScene, GameObject, Vector2, Vector2)
        private static MethodInfo? _mGetSceneInfo;     // void GetSceneInfo(string, MapZone, out GameMapScene, out GameObject, out Vector2)
        private static MethodInfo? _mGetMapZoneFromSceneName; // MapZone GetMapZoneFromSceneName(string)
        private static MethodInfo? _mGetPositionLocalBounds; // Vector2 GetPositionLocalBounds(Vector2, MapZone)
        private static FieldInfo? _fShadeMarker;       // GameMap.shadeMarker (ShadeMarkerArrow)
        private static FieldInfo? _fWideCompassIcon;   // InventoryWideMap.compassIcon (Transform)
        private static FieldInfo? _fWideCorpseIcon;    // InventoryWideMap.corpseIcon (Transform)
        private static FieldInfo? _fWideCompassNodes;  // InventoryItemWideMapZone.compassNodes (Vector2[])
        private static FieldInfo? _fMapManager;        // GameMap.mapManager
        private static FieldInfo? _fInventoryMapZoomed; // InventoryMapManager.isZoomed
        private static MethodInfo? _mGetPane;          // InventoryPaneList.GetPane(PaneTypes)
        private static FieldInfo? _fPaneListInstance;  // InventoryPaneList._instance
        private static PropertyInfo? _pIsPaneActive;   // InventoryPaneBase.IsPaneActive

        private GameMap? _subscribedMap;
        private bool _quickMapActive;
        private InventoryWideMap? _wideMap;
        private InventoryMapManager? _inventoryMapManager;
        private bool _failed;

        private GameMap? _sceneOwnerMap;
        private InventoryWideMap? _wideOwnerMap;
        private readonly Dictionary<Guid, GameObject> _sceneMarkers = new Dictionary<Guid, GameObject>();
        private readonly Dictionary<Guid, MarkerVisual> _sceneVisuals = new Dictionary<Guid, MarkerVisual>();
        private readonly HashSet<Guid> _shownScene = new HashSet<Guid>();
        private readonly Dictionary<Guid, GameObject> _wideMarkers = new Dictionary<Guid, GameObject>();
        private readonly Dictionary<Guid, MarkerVisual> _wideVisuals = new Dictionary<Guid, MarkerVisual>();
        private readonly HashSet<Guid> _shownWide = new HashSet<Guid>();
        private readonly Dictionary<Component, Color> _ownOriginals = new Dictionary<Component, Color>();
        private bool _ownTinted;
        private string _diagState = string.Empty;

        public static void EnsureExists()
        {
            try
            {
                if (_instance != null) return;
                var existing = FindFirstObjectByType<MapCocoonMarker>();
                if (existing != null)
                {
                    _instance = existing;
                    return;
                }
                var go = new GameObject("SilksongCoop_MapCocoonMarker");
                DontDestroyOnLoad(go);
                _instance = go.AddComponent<MapCocoonMarker>();
            }
            catch (Exception ex)
            {
                LogOnce($"{LogTag} EnsureExists failed: {ex.Message}");
            }
        }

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

        private void OnDisable()
        {
            Unsubscribe();
            HideAll();
        }

        private void OnDestroy()
        {
            Unsubscribe();
            HideAll();
            DestroyAllSceneMarkers();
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

        private void OnQuickMapDisplay(bool isQuickMap, MapZone mapZone) => _quickMapActive = isQuickMap;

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
                try { HideAll(); } catch { /* ignore */ }
            }
        }

        private void Tick()
        {
            var gm = GameManager.instance;
            var gameMap = gm != null ? gm.gameMap : null;
            if (gameMap == null)
            {
                if (_subscribedMap != null) Unsubscribe();
                HideAll();
                return;
            }

            if (!ReferenceEquals(_subscribedMap, gameMap))
            {
                Unsubscribe();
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
                HideAll();
                return;
            }
            if (!TryResolveReflection())
            {
                HideAll();
                return;
            }

            var plugin = SilksongCoopPlugin.Instance;
            var session = plugin?.SessionState;
            if (plugin == null || session?.IsConnected != true)
            {
                HideAll();
                return;
            }
            ulong localOwner = session.LocalPeerId?.Value ?? 0;

            var entries = WalletCocoonController.SnapshotEntries();
            bool ownActive = false;
            for (int i = 0; i < entries.Length; i++)
                if (entries[i] != null && entries[i].Owner == localOwner) { ownActive = true; break; }

            InventoryWideMap? wideMap = paneActive ? ResolveWideMap() : null;
            TintOwnVanillaMarkers(gameMap, wideMap, ownActive);

            bool sceneMapShown = IsSceneMapDisplayed(gameMap, quickOpen);
            string sceneName = string.Empty;
            try { sceneName = gm != null ? gm.GetSceneNameString() ?? string.Empty : string.Empty; } catch { }

            _shownScene.Clear();
            _shownWide.Clear();
            var present = new HashSet<Guid>();
            int shownScene = 0, shownWide = 0;

            for (int i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                if (entry == null) continue;
                present.Add(entry.CocoonId);
                // The local player's own cocoon is drawn by the game's own corpse markers.
                if (entry.Owner == localOwner) continue;

                if (!TryResolveCocoonMapPos(gameMap, sceneName, entry, out Vector2 mapPos, out bool roomVisible, out MapZone zone))
                    continue;

                bool inViewport = IsMapPosInViewport(gameMap, mapPos);
                if (sceneMapShown && roomVisible && inViewport)
                {
                    if (ShowSceneMarker(gameMap, entry, mapPos)) shownScene++;
                }

                if (wideMap != null && !sceneMapShown && zone != MapZone.NONE &&
                    TryGetWideWorldPos(gameMap, wideMap, mapPos, zone, out Vector2 widePos))
                {
                    if (ShowWideMarker(wideMap, entry, widePos)) shownWide++;
                }
            }

            CleanupRemoved(_sceneMarkers, _sceneVisuals, present);
            CleanupRemoved(_wideMarkers, _wideVisuals, present);
            HideStaleMarkers(_sceneMarkers, _shownScene);
            HideStaleMarkers(_wideMarkers, _shownWide);

            string diag = $"map_open pane={paneActive} quick={quickOpen} scene={shownScene} wide={shownWide} own={ownActive} smap={sceneMapShown}";
            if (diag != _diagState)
            {
                _diagState = diag;
                LogOnce($"{LogTag} {diag}");
            }
        }

        private void HideAll()
        {
            try
            {
                foreach (var pair in _sceneMarkers)
                    if (pair.Value != null && pair.Value.activeSelf) pair.Value.SetActive(false);
                foreach (var pair in _wideMarkers)
                    if (pair.Value != null && pair.Value.activeSelf) pair.Value.SetActive(false);
            }
            catch
            {
                // ignore
            }
            _shownScene.Clear();
            _shownWide.Clear();
            RestoreOwnTint();
            _diagState = string.Empty;
        }

        // ---- Position resolution -------------------------------------------------------------

        /// <summary>
        /// Map-space position (GameMap local space) of a cocoon and whether its room is drawn
        /// on the scene map. Same room: exact world position through GameMap.GetMapPosition
        /// with the current-scene data (identical to the game's compass). Other room:
        /// GetSceneInfo + GetMapPosition using the room size from WalletCocoonExtra; when the
        /// size is unknown the room's map centre (GetSceneInfo position) is used.
        /// </summary>
        private bool TryResolveCocoonMapPos(GameMap gameMap, string currentSceneName, WalletCocoonEntry entry,
            out Vector2 mapPos, out bool roomVisible, out MapZone zone)
        {
            mapPos = default;
            roomVisible = false;
            zone = MapZone.NONE;
            try
            {
                Vector3 world = WalletCocoonController.ResolveCocoonWorldPosition(entry);
                var world2 = new Vector2(world.x, world.y);

                if (string.Equals(entry.Scene, currentSceneName, StringComparison.Ordinal))
                {
                    var scene = _fCurrentScene!.GetValue(gameMap) as GameMapScene;
                    var sceneObj = _fCurrentSceneObj!.GetValue(gameMap) as GameObject;
                    var scenePos = _fCurrentScenePos!.GetValue(gameMap) is Vector2 sp ? sp : default;
                    var sceneSize = _fCurrentSceneSize!.GetValue(gameMap) is Vector2 ss ? ss : default;
                    if (sceneObj == null) return false;
                    if (!TryResolveSceneSize(ref sceneSize)) return false;
                    if (!InvokeGetMapPosition(gameMap, world2, scene, sceneObj, scenePos, sceneSize, out mapPos)) return false;
                    roomVisible = IsRoomObjectVisible(sceneObj);
                    zone = TryGetRoomZone(gameMap, sceneObj.transform);
                    if (zone == MapZone.NONE)
                    {
                        try { zone = gameMap.GetCurrentMapZone(); } catch { }
                    }
                    return true;
                }

                if (_mGetMapZoneFromSceneName == null || _mGetSceneInfo == null) return false;
                object? zoneResult = _mGetMapZoneFromSceneName.Invoke(gameMap, new object?[] { entry.Scene });
                if (zoneResult is not MapZone z || z == MapZone.NONE) return false;
                zone = z;

                var args = new object?[] { entry.Scene, z, null, null, Vector2.zero };
                _mGetSceneInfo.Invoke(gameMap, args);
                var room = args[2] as GameMapScene;
                var roomObj = args[3] as GameObject;
                Vector2 roomPos = args[4] is Vector2 rp ? rp : default;

                if (roomObj == null)
                {
                    // Fallback through the GameMapScene index (name hash) when GetSceneInfo
                    // could not resolve the room object.
                    if (!TryResolveRoomFromIndex(gameMap, entry.Scene, out room, out roomObj, out roomPos)) return false;
                }

                Vector2 result = roomPos;
                if (room != null && entry.SceneWidth > 0f && entry.SceneHeight > 0f)
                {
                    var sceneSize = new Vector2(entry.SceneWidth, entry.SceneHeight);
                    if (InvokeGetMapPosition(gameMap, world2, room, roomObj, roomPos, sceneSize, out Vector2 exact))
                        result = exact;
                }

                mapPos = result;
                roomVisible = IsRoomObjectVisible(roomObj);
                if (room != null && room.gameObject != null)
                {
                    var roomZone = TryGetRoomZone(gameMap, room.transform);
                    if (roomZone != MapZone.NONE) zone = roomZone;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool TryResolveSceneSize(ref Vector2 sceneSize)
        {
            if (sceneSize.x > 0f && sceneSize.y > 0f && sceneSize.x <= 1e6f && sceneSize.y <= 1e6f) return true;
            try
            {
                var gm = GameManager.instance;
                float w = gm != null ? gm.GetSceneWidth() : 0f;
                float h = gm != null ? gm.GetSceneHeight() : 0f;
                if (w > 0f && h > 0f) sceneSize = new Vector2(w, h);
            }
            catch { }
            return sceneSize.x > 0f && sceneSize.y > 0f && sceneSize.x <= 1e6f && sceneSize.y <= 1e6f;
        }

        private bool InvokeGetMapPosition(GameMap gameMap, Vector2 positionInScene, GameMapScene? scene, GameObject? sceneObj,
            Vector2 scenePos, Vector2 sceneSize, out Vector2 mapPos)
        {
            mapPos = default;
            if (_mGetMapPosition == null || sceneObj == null) return false;
            try
            {
                object? result = _mGetMapPosition.Invoke(gameMap, new object?[] { positionInScene, scene, sceneObj, scenePos, sceneSize });
                if (result is not Vector2 vector || IsInvalidMapPos(vector)) return false;
                mapPos = vector;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool TryResolveRoomFromIndex(GameMap gameMap, string sceneName, out GameMapScene? room,
            out GameObject? roomObj, out Vector2 roomPos)
        {
            room = null;
            roomObj = null;
            roomPos = default;
            try
            {
                int hash = GameManager.GetBaseSceneName(sceneName).GetHashCode();
                var rooms = FindObjectsByType<GameMapScene>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                for (int i = 0; i < rooms.Length; i++)
                {
                    var candidate = rooms[i];
                    if (candidate == null || candidate.gameObject == null) continue;
                    string name = candidate.Name;
                    if (string.IsNullOrEmpty(name)) name = candidate.gameObject.name;
                    if (string.IsNullOrEmpty(name)) continue;
                    if (GameManager.GetBaseSceneName(name).GetHashCode() != hash) continue;
                    room = candidate;
                    roomObj = candidate.gameObject;
                    try
                    {
                        if (room.TryGetSpriteBounds(gameMap.transform, out Bounds bounds))
                        {
                            roomPos = new Vector2(bounds.center.x, bounds.center.y);
                        }
                        else
                        {
                            Vector3 p = gameMap.transform.InverseTransformPoint(room.transform.position);
                            roomPos = new Vector2(p.x, p.y);
                        }
                    }
                    catch
                    {
                        try
                        {
                            Vector3 p = gameMap.transform.InverseTransformPoint(room.transform.position);
                            roomPos = new Vector2(p.x, p.y);
                        }
                        catch { return false; }
                    }
                    return true;
                }
            }
            catch { }
            return false;
        }

        // ---- Wide map position ---------------------------------------------------------------

        private bool TryGetWideWorldPos(GameMap gameMap, InventoryWideMap wideMap, Vector2 mapPos, MapZone zone, out Vector2 worldPos)
        {
            worldPos = default;
            try
            {
                if (_mGetPositionLocalBounds == null) return false;
                object? boundsResult = _mGetPositionLocalBounds.Invoke(gameMap, new object?[] { mapPos, zone });
                if (boundsResult is not Vector2 boundsPos) return false;
                if (float.IsNaN(boundsPos.x) || float.IsNaN(boundsPos.y) ||
                    float.IsInfinity(boundsPos.x) || float.IsInfinity(boundsPos.y)) return false;
                boundsPos.x = Mathf.Clamp01(boundsPos.x);
                boundsPos.y = Mathf.Clamp01(boundsPos.y);

                var pieces = wideMap.DefaultSelectables;
                if (pieces == null || pieces.Length == 0) return false;

                InventoryItemWideMapZone? firstZonePiece = null;
                for (int i = 0; i < pieces.Length; i++)
                {
                    var piece = pieces[i];
                    if (piece == null) continue;
                    if (!ContainsZone(piece, zone)) continue;
                    firstZonePiece = piece;
                    break;
                }

                if (firstZonePiece != null &&
                    TryResolveWidePieceWorldPos(firstZonePiece, boundsPos, out worldPos)) return true;

                for (int i = 0; i < pieces.Length; i++)
                {
                    var piece = pieces[i];
                    if (piece == null || ReferenceEquals(piece, firstZonePiece)) continue;
                    if (!piece.gameObject.activeInHierarchy) continue;
                    if (!ContainsZone(piece, zone)) continue;
                    if (TryResolveWidePieceWorldPos(piece, boundsPos, out worldPos)) return true;
                }
            }
            catch { }
            return false;
        }

        private static bool TryResolveWidePieceWorldPos(InventoryItemWideMapZone piece, Vector2 boundsPos, out Vector2 worldPos)
        {
            worldPos = default;
            try
            {
                if (piece == null || piece.transform == null) return false;
                Vector2 raw;
                try { raw = piece.GetClosestNodePosLocalBounds(boundsPos); }
                catch { return false; }
                if (float.IsNaN(raw.x) || float.IsNaN(raw.y) || float.IsInfinity(raw.x) || float.IsInfinity(raw.y)) return false;
                if (_fWideCompassNodes != null && _fWideCompassNodes.GetValue(piece) is Vector2[] nodes && nodes.Length > 0)
                {
                    bool real = false;
                    for (int i = 0; i < nodes.Length; i++)
                    {
                        if (Mathf.Abs(nodes[i].x - raw.x) <= 1e-3f && Mathf.Abs(nodes[i].y - raw.y) <= 1e-3f) { real = true; break; }
                    }
                    if (!real) return false;
                }
                Vector3 p = piece.transform.TransformPoint(new Vector3(raw.x, raw.y, 0f));
                if (float.IsNaN(p.x) || float.IsNaN(p.y) || float.IsInfinity(p.x) || float.IsInfinity(p.y)) return false;
                worldPos = new Vector2(p.x, p.y);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool ContainsZone(InventoryItemWideMapZone piece, MapZone zone)
        {
            try
            {
                foreach (MapZone z in piece.EnumerateMapZones())
                    if (z == zone) return true;
            }
            catch { }
            return false;
        }

        // ---- Scene map marker ----------------------------------------------------------------

        private bool ShowSceneMarker(GameMap gameMap, WalletCocoonEntry entry, Vector2 mapPos)
        {
            var marker = EnsureSceneMarker(gameMap, entry.CocoonId);
            if (marker == null) return false;
            if (!_sceneVisuals.TryGetValue(entry.CocoonId, out var visual) || visual == null)
            {
                visual = BuildVisual(marker, gameMap.transform);
                _sceneVisuals[entry.CocoonId] = visual;
            }
            var t = marker.transform;
            t.localPosition = new Vector3(mapPos.x, mapPos.y, t.localPosition.z);
            if (!marker.activeSelf) marker.SetActive(true);
            AssertVisualReady(marker, visual, WalletCocoonController.FriendCocoonColor);
            _shownScene.Add(entry.CocoonId);
            return true;
        }

        private GameObject? EnsureSceneMarker(GameMap gameMap, Guid cocoonId)
        {
            if (!ReferenceEquals(_sceneOwnerMap, gameMap))
            {
                DestroyAllSceneMarkers();
                _sceneOwnerMap = gameMap;
            }
            if (_fCompassIcon == null) return null;
            var compass = _fCompassIcon.GetValue(gameMap) as GameObject;
            if (compass == null) return null;

            if (_sceneMarkers.TryGetValue(cocoonId, out var existing))
            {
                bool valid = existing != null && existing.scene.IsValid() && existing.transform.parent == gameMap.transform;
                if (valid && _sceneVisuals.TryGetValue(cocoonId, out var v) && v != null) return existing;
                if (existing != null) UnityEngine.Object.Destroy(existing);
                _sceneMarkers.Remove(cocoonId);
                _sceneVisuals.Remove(cocoonId);
            }

            var clone = Instantiate(compass, gameMap.transform);
            clone.name = "CoopCocoonMarker_" + cocoonId.ToString("N").Substring(0, 8);
            var visual = BuildVisual(clone, compass.transform);
            clone.SetActive(true);
            AssertVisualReady(clone, visual, WalletCocoonController.FriendCocoonColor);
            _sceneMarkers[cocoonId] = clone;
            _sceneVisuals[cocoonId] = visual;
            return clone;
        }

        private void DestroyAllSceneMarkers()
        {
            foreach (var pair in _sceneMarkers)
                if (pair.Value != null) UnityEngine.Object.Destroy(pair.Value);
            _sceneMarkers.Clear();
            _sceneVisuals.Clear();
            _shownScene.Clear();
        }

        // ---- Wide map marker -----------------------------------------------------------------

        private bool ShowWideMarker(InventoryWideMap wideMap, WalletCocoonEntry entry, Vector2 worldPos)
        {
            var marker = EnsureWideMarker(wideMap, entry.CocoonId);
            if (marker == null) return false;
            if (!_wideVisuals.TryGetValue(entry.CocoonId, out var visual) || visual == null)
            {
                visual = BuildVisual(marker, null);
                _wideVisuals[entry.CocoonId] = visual;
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
            catch { }
            if (!marker.activeSelf) marker.SetActive(true);
            AssertVisualReady(marker, visual, WalletCocoonController.FriendCocoonColor);
            _shownWide.Add(entry.CocoonId);
            return true;
        }

        private GameObject? EnsureWideMarker(InventoryWideMap wideMap, Guid cocoonId)
        {
            if (!ReferenceEquals(_wideOwnerMap, wideMap))
            {
                DestroyAllWideMarkers();
                _wideOwnerMap = wideMap;
            }
            var compass = _fWideCompassIcon?.GetValue(wideMap) as Transform;
            if (compass == null) return null;

            if (_wideMarkers.TryGetValue(cocoonId, out var existing))
            {
                bool valid = existing != null && existing.scene.IsValid() && existing.transform.parent == compass.parent;
                if (valid && _wideVisuals.TryGetValue(cocoonId, out var v) && v != null) return existing;
                if (existing != null) UnityEngine.Object.Destroy(existing);
                _wideMarkers.Remove(cocoonId);
                _wideVisuals.Remove(cocoonId);
            }

            var clone = Instantiate(compass.gameObject, compass.parent);
            clone.name = "CoopCocoonMarker_Wide_" + cocoonId.ToString("N").Substring(0, 8);
            clone.transform.position = compass.position;
            clone.transform.localScale = compass.localScale;
            clone.transform.localRotation = compass.localRotation;
            var visual = BuildVisual(clone, compass);
            clone.SetActive(true);
            AssertVisualReady(clone, visual, WalletCocoonController.FriendCocoonColor);
            _wideMarkers[cocoonId] = clone;
            _wideVisuals[cocoonId] = visual;
            return clone;
        }

        private void DestroyAllWideMarkers()
        {
            foreach (var pair in _wideMarkers)
                if (pair.Value != null) UnityEngine.Object.Destroy(pair.Value);
            _wideMarkers.Clear();
            _wideVisuals.Clear();
            _shownWide.Clear();
        }

        private static void CleanupRemoved(Dictionary<Guid, GameObject> markers, Dictionary<Guid, MarkerVisual> visuals, HashSet<Guid> present)
        {
            if (markers.Count == 0) return;
            List<Guid>? dead = null;
            foreach (var pair in markers)
            {
                if (present.Contains(pair.Key)) continue;
                (dead ??= new List<Guid>()).Add(pair.Key);
            }
            if (dead == null) return;
            for (int i = 0; i < dead.Count; i++)
            {
                if (markers.TryGetValue(dead[i], out var go) && go != null) UnityEngine.Object.Destroy(go);
                markers.Remove(dead[i]);
                visuals.Remove(dead[i]);
            }
        }

        private static void HideStaleMarkers(Dictionary<Guid, GameObject> markers, HashSet<Guid> shown)
        {
            foreach (var pair in markers)
            {
                var marker = pair.Value;
                if (marker != null && !shown.Contains(pair.Key) && marker.activeSelf) marker.SetActive(false);
            }
        }

        // ---- Own vanilla marker tint ---------------------------------------------------------

        /// <summary>
        /// Tints the game's own corpse markers (GameMap.shadeMarker and InventoryWideMap.corpseIcon)
        /// with the own-cocoon colour (gold) while the local player has an own cocoon; restores
        /// their original colours when there is none or the map closes.
        /// </summary>
        private void TintOwnVanillaMarkers(GameMap gameMap, InventoryWideMap? wideMap, bool ownActive)
        {
            try
            {
                var shadeComp = _fShadeMarker != null ? _fShadeMarker.GetValue(gameMap) as Component : null;
                Transform? shade = shadeComp != null ? shadeComp.transform : null;
                Transform? corpse = wideMap != null && _fWideCorpseIcon != null ? _fWideCorpseIcon.GetValue(wideMap) as Transform : null;
                if (ownActive)
                {
                    if (shade != null) TintTree(shade, WalletCocoonController.OwnCocoonColor, _ownOriginals);
                    if (corpse != null) TintTree(corpse, WalletCocoonController.OwnCocoonColor, _ownOriginals);
                    _ownTinted = _ownOriginals.Count > 0;
                }
                else if (_ownTinted)
                {
                    RestoreOwnTint();
                }
            }
            catch { }
        }

        private static void TintTree(Transform root, Color tint, Dictionary<Component, Color> originals)
        {
            try
            {
                var sprites = root.GetComponentsInChildren<tk2dBaseSprite>(true);
                for (int i = 0; i < sprites.Length; i++)
                {
                    var sp = sprites[i];
                    if (sp == null) continue;
                    try
                    {
                        if (!originals.ContainsKey(sp)) originals[sp] = sp.color;
                        sp.color = new Color(tint.r, tint.g, tint.b, originals[sp].a);
                    }
                    catch { }
                }
                var srs = root.GetComponentsInChildren<SpriteRenderer>(true);
                for (int i = 0; i < srs.Length; i++)
                {
                    var sr = srs[i];
                    if (sr == null) continue;
                    if (!originals.ContainsKey(sr)) originals[sr] = sr.color;
                    sr.color = new Color(tint.r, tint.g, tint.b, originals[sr].a);
                }
            }
            catch { }
        }

        private void RestoreOwnTint()
        {
            if (!_ownTinted) return;
            _ownTinted = false;
            foreach (var pair in _ownOriginals)
            {
                var component = pair.Key;
                if (component == null) continue;
                try
                {
                    if (component is tk2dBaseSprite sp) sp.color = pair.Value;
                    else if (component is SpriteRenderer sr) sr.color = pair.Value;
                }
                catch { }
            }
            _ownOriginals.Clear();
        }

        // ---- Visual helpers ------------------------------------------------------------------

        private sealed class MarkerVisual
        {
            public readonly List<SpriteRenderer> SpriteRenderers = new List<SpriteRenderer>();
            public readonly List<tk2dSprite> Tk2dSprites = new List<tk2dSprite>();
            public readonly List<Renderer> Renderers = new List<Renderer>();
            public readonly List<Component> FadeGroups = new List<Component>();
            public Renderer? SourceRenderer;
        }

        private static MarkerVisual BuildVisual(GameObject root, Transform? source)
        {
            var visual = new MarkerVisual();
            try
            {
                var srs = root.GetComponentsInChildren<SpriteRenderer>(true);
                for (int i = 0; i < srs.Length; i++)
                    if (srs[i] != null) visual.SpriteRenderers.Add(srs[i]);
                var tk2ds = root.GetComponentsInChildren<tk2dSprite>(true);
                for (int i = 0; i < tk2ds.Length; i++)
                    if (tk2ds[i] != null) visual.Tk2dSprites.Add(tk2ds[i]);
                var renderers = root.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < renderers.Length; i++)
                    if (renderers[i] != null) visual.Renderers.Add(renderers[i]);
                var behaviours = root.GetComponentsInChildren<MonoBehaviour>(true);
                for (int i = 0; i < behaviours.Length; i++)
                {
                    var mb = behaviours[i];
                    if (mb != null && IsNestedFadeGroupComponent(mb)) visual.FadeGroups.Add(mb);
                }
                if (source != null)
                {
                    if (visual.SpriteRenderers.Count > 0)
                    {
                        var srcSprites = source.GetComponentsInChildren<SpriteRenderer>(true);
                        if (srcSprites.Length > 0) visual.SourceRenderer = srcSprites[0];
                    }
                    if (visual.SourceRenderer == null && visual.Tk2dSprites.Count > 0)
                    {
                        var srcTk2d = source.GetComponentsInChildren<tk2dSprite>(true);
                        if (srcTk2d.Length > 0) visual.SourceRenderer = srcTk2d[0].GetComponent<Renderer>();
                    }
                    if (visual.SourceRenderer == null)
                    {
                        var srcRenderers = source.GetComponentsInChildren<Renderer>(true);
                        if (srcRenderers.Length > 0) visual.SourceRenderer = srcRenderers[0];
                    }
                }
            }
            catch
            {
                // ignore: the marker stays visually minimal but must not break the map
            }
            return visual;
        }

        private static void AssertVisualReady(GameObject clone, MarkerVisual visual, Color tint)
        {
            try
            {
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
                    catch { }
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
                    if (fg != null) ForceFadeGroupVisible(fg);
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
            catch { }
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
            catch { }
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
            catch { }
            return false;
        }

        private static void ForceFadeGroupVisible(Component component)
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
                        try { acc.AlphaSelf.SetValue(component, 1f); } catch { }
                    }
                }
                if (acc.UpdateAndRefresh != null)
                {
                    object?[] args = acc.RefreshTakesForce ? new object?[] { true } : Array.Empty<object?>();
                    acc.UpdateAndRefresh.Invoke(component, args);
                }
                if (acc.UpdateAlpha != null)
                    acc.UpdateAlpha.Invoke(component, new object?[] { 1f, true });
            }
            catch { }
        }

        // ---- Map state helpers ---------------------------------------------------------------

        private static bool IsInventoryMapPaneActive()
        {
            try
            {
                var instance = _fPaneListInstance?.GetValue(null) as InventoryPaneList;
                if (instance != null && _mGetPane != null)
                {
                    var pane = _mGetPane.Invoke(instance, new object[] { InventoryPaneList.PaneTypes.Map });
                    if (pane != null && (bool)(_pIsPaneActive?.GetValue(pane) ?? false)) return true;
                }
            }
            catch { }
            return false;
        }

        private bool IsQuickMapOpen(GameMap gameMap)
        {
            bool invOpen = false;
            try { invOpen = PlayerData.instance != null && PlayerData.instance.isInventoryOpen; } catch { }
            return !invOpen && _quickMapActive && gameMap.gameObject.activeInHierarchy;
        }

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
            catch { }
            return _wideMap;
        }

        private bool IsSceneMapDisplayed(GameMap gameMap, bool quickOpen)
        {
            if (quickOpen) return true;
            try
            {
                if (_fInventoryMapZoomed == null) return true;
                var manager = _fMapManager?.GetValue(gameMap) as InventoryMapManager;
                if (manager == null)
                {
                    if (_inventoryMapManager == null) _inventoryMapManager = FindFirstObjectByType<InventoryMapManager>();
                    manager = _inventoryMapManager;
                }
                if (manager != null && _fInventoryMapZoomed.GetValue(manager) is bool zoomed) return zoomed;
            }
            catch { }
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

        private static bool IsInvalidMapPos(Vector2 p)
        {
            if (float.IsNaN(p.x) || float.IsNaN(p.y) || float.IsInfinity(p.x) || float.IsInfinity(p.y)) return true;
            return p.x <= -999f && p.y <= -999f;
        }

        private static bool IsRoomObjectVisible(GameObject? obj)
        {
            try
            {
                if (obj == null || !obj.activeInHierarchy) return false;
                var sr = obj.GetComponent<SpriteRenderer>();
                return sr != null && sr.enabled && sr.sprite != null;
            }
            catch
            {
                return false;
            }
        }

        private static MapZone TryGetRoomZone(GameMap gameMap, Transform sceneTransform)
        {
            try { return gameMap.GetMapZoneForScene(sceneTransform); }
            catch { return MapZone.NONE; }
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
                _mGetSceneInfo = t.GetMethod("GetSceneInfo", nonPublic);
                _mGetMapZoneFromSceneName = t.GetMethod("GetMapZoneFromSceneName", nonPublic);
                _mGetPositionLocalBounds = t.GetMethod("GetPositionLocalBounds", nonPublic);
                _fShadeMarker = t.GetField("shadeMarker", nonPublic);
                _fMapManager = t.GetField("mapManager", nonPublic);
                _fInventoryMapZoomed = typeof(InventoryMapManager).GetField("isZoomed", nonPublic);
                _fWideCompassIcon = typeof(InventoryWideMap).GetField("compassIcon", nonPublic);
                _fWideCorpseIcon = typeof(InventoryWideMap).GetField("corpseIcon", nonPublic);
                _fWideCompassNodes = typeof(InventoryItemWideMapZone).GetField("compassNodes", nonPublic);
                _fPaneListInstance = typeof(InventoryPaneList).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic);
                _mGetPane = typeof(InventoryPaneList).GetMethod("GetPane", new[] { typeof(InventoryPaneList.PaneTypes) });
                _pIsPaneActive = typeof(InventoryPaneBase).GetProperty("IsPaneActive", BindingFlags.Public | BindingFlags.Instance);

                if (_fCompassIcon == null || _fCurrentScene == null || _fCurrentSceneObj == null ||
                    _fCurrentScenePos == null || _fCurrentSceneSize == null || _mGetMapPosition == null)
                {
                    LogOnce($"{LogTag} required GameMap members not found; cocoon map markers disabled");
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

        private static void LogOnce(string message)
        {
            try { SilksongCoopPlugin.LogInfo(message); } catch { }
        }
    }
}
