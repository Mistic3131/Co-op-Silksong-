using System.Reflection;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Mod.State;
using UnityEngine;
using UnityEngine.SceneManagement;

internal static class PickupChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var sceneA = new Scene("room-a", 1);
        SceneManager.Active = sceneA;
        Time.unscaledTime = 1f;
        var sync = new EnemySyncController();
        var first = Drop(sceneA);
        UnityEngine.Object.ActiveObjects = new[] { first };
        ulong firstKey = sync.GetLocalPickupClaimKey(first);
        check(firstKey != 0, "a unique dynamic pickup keeps the v12 key");
        check(firstKey == (WorldObjectKey.HashString("room-a|0|3.00|4.00") & ~((1UL << 63) | DropKeyMarker.DropPickupBit)),
            "dynamic wire key is unchanged (position keys never overlap the persistent/drop bits)");

        var second = Drop(sceneA);
        UnityEngine.Object.ActiveObjects = new[] { first, second };
        sync.OnRemotePickupClaimed(CurrencyType.Rosaries, firstKey);
        check(first.gameObject.activeInHierarchy && second.gameObject.activeInHierarchy,
            "a same-position spawn inside the TTL prevents physical removal");
        check(sync.GetLocalPickupClaimKey(first) == 0,
            "simultaneous independent drops do not share a wallet claim key");
        check(sync.Vitals.Observed.Count == 0, "ambiguity is not marked observed");

        UnityEngine.Object.ActiveObjects = new[] { first, Drop(new Scene("room-a", 3)) };
        sync.OnRemotePickupClaimed(CurrencyType.Rosaries, firstKey);
        check(!first.gameObject.activeInHierarchy && sync.Vitals.Observed.Count == 1,
            "another scene instance cannot mask a unique active-scene pickup");

        var replacement = Drop(sceneA);
        UnityEngine.Object.ActiveObjects = new[] { replacement };
        sync.OnRemotePickupClaimed(CurrencyType.Rosaries, firstKey);
        check(replacement.gameObject.activeInHierarchy && sync.Vitals.Observed.Count == 1,
            "late claim cannot remove a replacement at a previously bound position");
        check(sync.GetLocalPickupClaimKey(replacement) == 0,
            "replacement at the same position uses its own transaction id");

        SceneManager.Active = new Scene("room-b", 2);
        var destination = Drop(SceneManager.Active);
        UnityEngine.Object.ActiveObjects = new[] { destination };
        sync.OnRemotePickupClaimed(CurrencyType.Rosaries, firstKey);
        check(destination.gameObject.activeInHierarchy, "old room key does not remove a drop in room B");
        SceneManager.Active = new Scene("room-a", 3);
        var returned = Drop(SceneManager.Active);
        UnityEngine.Object.ActiveObjects = new[] { destination, returned };
        sync.OnRemotePickupClaimed(CurrencyType.Rosaries, firstKey);
        check(!returned.gameObject.activeInHierarchy && destination.gameObject.activeInHierarchy,
            "A-B-A resolves the current scene instance");

        var persistent = new CurrencyObjectBase(new PersistentBoolItem("room-a", "placed-drop"));
        persistent.gameObject.scene = SceneManager.Active;
        ulong persistentKey = WorldObjectKey.ComputePickup(persistent);
        var parent = new Transform { name = "new-parent" };
        persistent.transform.name = "renamed-drop";
        persistent.transform.parent = parent;
        persistent.transform.SiblingIndex = 11;
        persistent.transform.position = new Vector3(90, 100, 0);
        check((persistentKey & (1UL << 63)) != 0 &&
            WorldObjectKey.ComputePickup(persistent) == persistentKey,
            "persistent id survives rename, reparent, sibling changes and movement");

        var prop = new Transform { name = "gate", gameObject = { scene = sceneA } };
        ulong original = WorldObjectKey.ComputeFresh(prop);
        prop.name = "gate-renamed";
        check(original != WorldObjectKey.ComputeFresh(prop), "fresh hierarchy key sees a rename");
        original = WorldObjectKey.ComputeFresh(prop);
        prop.parent = parent;
        check(original != WorldObjectKey.ComputeFresh(prop), "fresh hierarchy key sees a reparent");
        original = WorldObjectKey.ComputeFresh(prop);
        prop.SiblingIndex = 1;
        check(original != WorldObjectKey.ComputeFresh(prop), "fresh hierarchy key sees a sibling change");

        var ancestor = new Transform { name = "ancestor", gameObject = { scene = sceneA } };
        var child = new Transform { name = "child", parent = ancestor, gameObject = { scene = sceneA } };
        ulong cachedChild = WorldObjectKey.Compute(child);
        ancestor.name = "ancestor-renamed";
        check(cachedChild != WorldObjectKey.Compute(child), "cached hierarchy key sees an ancestor rename");
        check(WorldObjectKey.Compute(child) == WorldObjectKey.ComputeFresh(child),
            "cached hierarchy key matches fresh key after ancestor rename");

        // --- Proximity fallback for dynamic (enemy-dropped) pickups ---
        var sceneC = new Scene("room-c", 4);
        SceneManager.Active = sceneC;
        var proximitySync = new EnemySyncController();
        var geoNear = new GeoControl();
        geoNear.gameObject.scene = sceneC;
        geoNear.transform.position = new Vector3(10, 20, 0);
        var geoFar = new GeoControl();
        geoFar.gameObject.scene = sceneC;
        geoFar.transform.position = new Vector3(30, 20, 0);
        var shardNear = new ShellShard();
        shardNear.gameObject.scene = sceneC;
        shardNear.transform.position = new Vector3(10.2f, 20.1f, 0);
        var placed = new GeoControl(new PersistentBoolItem("room-c", "placed"));
        placed.gameObject.scene = sceneC;
        placed.transform.position = new Vector3(10.05f, 20.05f, 0);
        UnityEngine.Object.ActiveObjects = new CurrencyObjectBase[] { geoNear, geoFar, shardNear, placed };
        ulong foreignKey = WorldObjectKey.HashString("room-c|0|9.00|20.00") & ~((1UL << 63) | DropKeyMarker.DropPickupBit);
        proximitySync.OnRemotePickupClaimed(CurrencyType.Rosaries, foreignKey, 10f, 20f);
        check(!geoNear.gameObject.activeInHierarchy && geoFar.gameObject.activeInHierarchy,
            "proximity claim removes the nearest dynamic rosary drop");
        check(shardNear.gameObject.activeInHierarchy,
            "rosary proximity claim never removes a shell shard");
        check(placed.gameObject.activeInHierarchy,
            "proximity claim never removes a placed/persistent pickup");
        check(proximitySync.Vitals.Observed.Count == 1, "proximity claim is marked observed");

        var geoAfter = new GeoControl();
        geoAfter.gameObject.scene = sceneC;
        geoAfter.transform.position = new Vector3(10.5f, 20f, 0);
        UnityEngine.Object.ActiveObjects = new CurrencyObjectBase[] { geoAfter, shardNear };
        proximitySync.OnRemotePickupClaimed(CurrencyType.Rosaries, foreignKey, 10f, 20f);
        check(geoAfter.gameObject.activeInHierarchy,
            "replayed claim key does not remove a second drop");
        ulong shardKey = WorldObjectKey.HashString("room-c|1|10.20|20.10") & ~((1UL << 63) | DropKeyMarker.DropPickupBit);
        proximitySync.OnRemotePickupClaimed(CurrencyType.ShellShards, shardKey ^ 1UL, 10.2f, 20.1f);
        check(!shardNear.gameObject.activeInHierarchy,
            "proximity claim removes the nearest dynamic shell shard");

        int missedBefore = SyncDiagnostics.PickupClaimsMissed;
        ulong deferredDropKey = DropKeyMarker.DropPickupBit | 0x555UL;
        proximitySync.OnRemotePickupClaimed(CurrencyType.Rosaries, deferredDropKey);
        check(SyncDiagnostics.PickupClaimsMissed == missedBefore,
            "deferred enemy-drop claim is not counted as a miss");
    }

    private static CurrencyObjectBase Drop(Scene scene)
    {
        var drop = new CurrencyObjectBase();
        drop.gameObject.scene = scene;
        drop.transform.position = new Vector3(3, 4, 0);
        return drop;
    }
}

public class CurrencyObjectBase
{
    private readonly PersistentBoolItem? persistent;
    public Transform transform = new();
    public GameObject gameObject => transform.gameObject;
    public CurrencyObjectBase(PersistentBoolItem? item = null) => persistent = item;
    public void Disable(float _) => gameObject.activeInHierarchy = false;
}

public sealed class ShellShard : CurrencyObjectBase { }

public sealed class GeoControl : CurrencyObjectBase { public GeoControl(PersistentBoolItem? item = null) : base(item) { } }

public sealed class PersistentBoolItem(string scene, string id)
{
    public string GetSceneName() => scene;
    public string GetId() => id;
}

namespace HarmonyLib
{
    internal static class AccessTools
    {
        internal static FieldInfo? Field(Type type, string name) =>
            type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
    }
}

namespace SilksongCoop.Core.Networking { }
namespace SilksongCoop.Core.Protocol.Packets
{
    public enum CurrencyType { Rosaries, ShellShards }
}
namespace SilksongCoop.Core.State
{
    public sealed class VitalsSyncService
    {
        public const ulong PersistentPickupBit = 1UL << 63;
        public List<(CurrencyType, ulong)> Observed { get; } = new();
        public void MarkPickupObserved(CurrencyType currency, ulong key) => Observed.Add((currency, key));
    }
}
namespace SilksongCoop.Mod.State
{
    public partial class EnemySyncController
    {
        private const float PickupCacheTtl = .5f;
        private CurrencyObjectBase[]? _pickupCache;
        private string _pickupCacheScene = string.Empty;
        private int _pickupCacheSceneHandle = -1;
        private float _pickupCacheExpiresAt;
        private bool _pickupCacheDirty = true;
        private readonly PickupPlugin _plugin = new();
        public SilksongCoop.Core.State.VitalsSyncService Vitals => _plugin.VitalsSync;

        private bool RememberPendingDropClaim(ulong key) => false;
        private void ClearPendingDropClaim(ulong key) { }

        private sealed class PickupPlugin
        {
            public SilksongCoop.Core.State.VitalsSyncService VitalsSync { get; } = new();
        }
    }

    public static class DropKeyMarker
    {
        public const ulong DropPickupBit = 1UL << 62;
        public static bool TryGetKey(UnityEngine.GameObject? go, out ulong key) { key = 0; return false; }
    }
}
namespace UnityEngine
{
    public partial class GameObject
    {
        public bool activeInHierarchy = true;
        public Scene scene;
    }
    public partial class Transform
    {
        public GameObject gameObject = new();
        public string name = string.Empty;
        public int SiblingIndex;
        public int GetSiblingIndex() => SiblingIndex;
    }
    public static class Time { public static float unscaledTime; }
    public static class Mathf { public static float Round(float value) => MathF.Round(value); }
    public enum FindObjectsSortMode { None }
    public static class Object
    {
        public static CurrencyObjectBase[] ActiveObjects = Array.Empty<CurrencyObjectBase>();
        public static T[] FindObjectsByType<T>(FindObjectsSortMode _) =>
            ActiveObjects.OfType<T>().Where(o => ((CurrencyObjectBase)(object)o!).gameObject.activeInHierarchy).ToArray();
    }
}
namespace UnityEngine.SceneManagement
{
    public record struct Scene(string name, int handle);
    public static class SceneManager
    {
        public static Scene Active;
        public static Scene GetActiveScene() => Active;
    }
}

