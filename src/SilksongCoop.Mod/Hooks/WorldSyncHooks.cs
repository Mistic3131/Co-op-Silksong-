using System;
using System.Reflection;
using HarmonyLib;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Mod.State;
using UnityEngine;

namespace SilksongCoop.Mod.Hooks
{
    /// <summary>
    /// Hooks that feed local world changes into <see cref="SilksongCoop.Mod.State.EnemySyncController"/>:
    /// enemy damage, physical currency pickups, breakable walls and gates.
    /// </summary>
    [HarmonyPatch]
    public static class WorldSyncHooks
    {
        // Re-entrancy guards for scripted lever hooks: a normal nail hit invokes
        // JoinedLevers.OnAnyLeverHit -> Lever.SetActivatedInert on every member, and the
        // JoinedLevers group methods call SetActivatedInert / PlayHitAnim themselves. Only
        // the outermost explicit call may broadcast a scripted state action.
        [ThreadStatic] private static int _leverHitDepth;
        [ThreadStatic] private static int _joinedLeversCallDepth;

        /// <summary>State captured by the hit prefix and consumed by the postfix.</summary>
        public struct HitHookState
        {
            public HealthManager? Target;
            public int HpBefore;
            public bool Valid;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(HealthManager), nameof(HealthManager.Hit))]
        public static void PrefixHit(HealthManager __instance, out HitHookState __state)
        {
            __state = default;
            if (RemoteApplyScope.IsActive) return;

            var target = __instance?.SendDamageTo ?? __instance;
            if (target == null) return;

            __state = new HitHookState
            {
                Target = target,
                HpBefore = target.hp,
                Valid = true
            };
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(HealthManager), nameof(HealthManager.Hit))]
        public static void PostfixHit(HealthManager __instance, HitInstance hitInstance, HitHookState __state)
        {
            if (!__state.Valid || __state.Target == null) return;
            if (RemoteApplyScope.IsActive) return;

            // Only hero-originated damage is replicated. Environmental/scripted damage is
            // simulated independently on both machines; broadcasting it would apply it twice.
            if (!hitInstance.IsHeroDamage) return;

            var target = __state.Target;
            if (target == null) return;

            int hpAfter = target.hp;
            bool dead = target.GetIsDead() || hpAfter <= 0;

            // A hit that was fully blocked (invincibility/tink) leaves HP unchanged.
            if (!dead && hpAfter >= __state.HpBefore) return;

            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalHit(target, hitInstance, hpAfter, dead);
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(CurrencyObjectBase), nameof(CurrencyObjectBase.DoCollect))]
        public static void PrefixDoCollect(CurrencyObjectBase __instance, out (ulong Key, float X, float Y) __state)
        {
            __state = (PickupContext.CurrentKey, PickupContext.CurrentX, PickupContext.CurrentY);
            PickupContext.End();
            if (RemoteApplyScope.IsActive) return;
            if (SilksongCoopPlugin.Instance?.CanTrackCurrency != true) return;

            ulong key = SilksongCoopPlugin.Instance?.EnemySync?.GetLocalPickupClaimKey(__instance) ?? 0;
            if (key == 0) return;

            var position = __instance.transform.position;
            PickupContext.Begin(key, position.x, position.y);
        }

        [HarmonyFinalizer]
        [HarmonyPatch(typeof(CurrencyObjectBase), nameof(CurrencyObjectBase.DoCollect))]
        public static void FinishDoCollect((ulong Key, float X, float Y) __state)
        {
            if (__state.Key == 0) PickupContext.End();
            else PickupContext.Begin(__state.Key, __state.X, __state.Y);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Breakable), nameof(Breakable.Break))]
        public static void PostfixBreakableBreak(Breakable __instance)
        {
            if (RemoteApplyScope.IsActive) return;

            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalWorldEvent(WorldEventType.BreakableBroken, __instance?.transform);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Gate), nameof(Gate.Open))]
        public static void PostfixGateOpen(Gate __instance)
        {
            if (RemoteApplyScope.IsActive) return;

            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalWorldEvent(WorldEventType.GateOpened, __instance?.transform);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(PersistentPressurePlate), "Activate")]
        public static void PostfixPersistentPressurePlateActivate(PersistentPressurePlate __instance)
        {
            if (RemoteApplyScope.IsActive || __instance == null) return;
            // Only the playerDataBool variant is unsynced: the PersistentBoolItem variant
            // already persists through SceneData, which the SetValue hook replicates.
            string? boolName = null;
            try { boolName = AccessTools.Field(typeof(PersistentPressurePlate), "playerDataBool")?.GetValue(__instance) as string; }
            catch { /* ignore */ }
            if (string.IsNullOrEmpty(boolName)) return;
            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalCosmeticWorldEvent(WorldEventType.PressurePlateActivated, __instance.transform);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Gate), nameof(Gate.ForceClose))]
        public static void PostfixGateForceClose(Gate __instance)
        {
            if (RemoteApplyScope.IsActive || __instance == null) return;
            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalCosmeticWorldEvent(WorldEventType.GateClosed, __instance.transform);
        }
        private static readonly FieldInfo? CollectableActivatedReadField =
            AccessTools.Field(typeof(CollectableItemPickup), "activatedRead");

        /// <summary>
        /// A remote-drop pickup that was already collected locally must not be granted a
        /// second time when the partner's CollectablePickupTaken event arrives (both peers
        /// picked their copy simultaneously). Skip DoPickupAction for such pickups.
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(CollectableItemPickup), "DoPickupAction")]
        public static bool PrefixCollectablePickup(CollectableItemPickup __instance, ref bool __result)
        {
            if (!RemoteApplyScope.IsActive || __instance == null) return true;
            try
            {
                if (CollectableActivatedReadField?.GetValue(__instance) is bool alreadyTaken && alreadyTaken)
                {
                    __result = false;
                    return false;
                }
            }
            catch { /* ignore */ }
            return true;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(CollectableItemPickup), "DoPickupAction")]
        public static void PostfixCollectablePickup(CollectableItemPickup __instance, bool __result)
        {
            if (!__result || __instance == null) return;
            if (RemoteApplyScope.IsActive)
            {
                // Partner's CollectablePickupTaken applied locally: hide/deactivate the
                // pickup object too, otherwise this peer can collect the same item again.
                SilksongCoopPlugin.Instance?.EnemySync?.OnRemoteCollectablePickupApplied(__instance);
                return;
            }
            var plugin = SilksongCoopPlugin.Instance;
            if (plugin?.SessionState?.IsConnected != true) return;
            if ((plugin.SessionSaveSharing & SilksongCoop.Core.Protocol.Packets.SaveSharing.Inventory) == 0) return;
            plugin.EnemySync?.OnLocalCosmeticWorldEvent(WorldEventType.CollectablePickupTaken, __instance.transform);
        }
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Lever), nameof(Lever.Hit))]
        public static void PrefixLeverHit(Lever __instance, out bool __state)
        {
            __state = false;
            _leverHitDepth++;
            if (__instance == null || RemoteApplyScope.IsActive) return;
            __state = ReadBoolField(__instance, typeof(Lever), "activated");
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Lever), nameof(Lever.Hit))]
        public static void PostfixLeverHit(Lever __instance, bool __state, IHitResponder.HitResponse __result)
        {
            if (_leverHitDepth > 0) _leverHitDepth--;
            if (RemoteApplyScope.IsActive || __instance == null) return;
            // Hit() returns None for every early-out (not a nail hit, already active,
            // blocked, out of range). A real hit returns GenericHit. Checking the result
            // instead of the activated flag also catches doesNotActivate levers (Trapdoor
            // levers): their Hit() never sets activated, so the old activated-only guard
            // silently dropped every such lever hit.
            if (__result.response == IHitResponder.Response.None) return;
            bool activatedNow = ReadBoolField(__instance, typeof(Lever), "activated");
            bool transient = !activatedNow;
            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalCosmeticWorldEvent(
                WorldEventType.LeverActivated, __instance.transform, transient);
        }

        /// <summary>Restores the hit guard when Lever.Hit exits through an exception.</summary>
        public static void FinalizeLeverHit(Exception __exception)
        {
            if (__exception != null && _leverHitDepth > 0) _leverHitDepth--;
        }

        public static void PostfixLeverSetActivatedInert(Lever __instance, bool value)
        {
            OnLocalLeverInertChanged(__instance, value, withAnim: false);
        }

        public static void PostfixLeverSetActivatedInertWithAnim(Lever __instance, bool value)
        {
            OnLocalLeverInertChanged(__instance, value, withAnim: true);
        }

        /// <summary>
        /// Lever.SetActivated(bool fromStart) is the scripted activation path (FSM / UnityEvent,
        /// e.g. the Greymoor levers driven by SetActivated): the lever opens its unlockables and
        /// sends "ACTIVATE" to its FSM gates instead of the hit path. A nail hit sets the
        /// private activated flag directly and is broadcast by PostfixLeverHit instead.
        /// </summary>
        public static void PostfixLeverSetActivated(Lever __instance, bool fromStart)
        {
            if (__instance == null || RemoteApplyScope.IsActive) return;
            // fromStart == true is the persistent-item scene-load restore, not a player action.
            if (fromStart) return;
            if (_leverHitDepth > 0 || _joinedLeversCallDepth > 0) return;
            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalLeverStateEvent(
                __instance.transform, WorldEventPacket.LeverSetActivatedRevision);
        }

        private static void OnLocalLeverInertChanged(Lever? lever, bool value, bool withAnim)
        {
            if (lever == null || RemoteApplyScope.IsActive) return;
            // Nested calls from a nail hit or from a JoinedLevers group method are already
            // covered by that outer event; broadcasting them would produce duplicate or
            // contradictory packets.
            if (_leverHitDepth > 0 || _joinedLeversCallDepth > 0) return;
            uint revision = withAnim
                ? (value ? WorldEventPacket.LeverInertAnimOnRevision : WorldEventPacket.LeverInertAnimOffRevision)
                : (value ? WorldEventPacket.LeverInertOnRevision : WorldEventPacket.LeverInertOffRevision);
            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalLeverStateEvent(lever.transform, revision);
        }

        public static void PrefixJoinedLeversMethod()
        {
            _joinedLeversCallDepth++;
        }

        public static void PostfixJoinedLeversMethod(JoinedLevers __instance, MethodBase __originalMethod)
        {
            if (_joinedLeversCallDepth > 0) _joinedLeversCallDepth--;
            if (_joinedLeversCallDepth > 0) return;
            if (RemoteApplyScope.IsActive || __instance == null || __originalMethod == null) return;

            string name = __originalMethod.Name;
            // ResetLevers is a no-op while ForceActivateLevers has locked the group
            // (isForced); mirroring a no-op would reset the partner's levers.
            if (name == nameof(JoinedLevers.ResetLevers) &&
                ReadBoolField(__instance, typeof(JoinedLevers), "isForced"))
                return;

            uint? revision = name switch
            {
                nameof(JoinedLevers.SetLeversActivated) => WorldEventPacket.JoinedLeversActivateRevision,
                nameof(JoinedLevers.ForceActivateLevers) => WorldEventPacket.JoinedLeversForceActivateRevision,
                nameof(JoinedLevers.ResetLevers) => WorldEventPacket.JoinedLeversResetRevision,
                nameof(JoinedLevers.ForceResetLevers) => WorldEventPacket.JoinedLeversForceResetRevision,
                nameof(JoinedLevers.PlayHitAnim) => WorldEventPacket.JoinedLeversPlayHitAnimRevision,
                _ => null
            };
            if (revision.HasValue)
            {
                SilksongCoopPlugin.Instance?.EnemySync?.OnLocalLeverStateEvent(
                    __instance.transform, revision.Value);
            }
        }

        public static void FinalizeJoinedLeversMethod(Exception __exception)
        {
            if (__exception != null && _joinedLeversCallDepth > 0) _joinedLeversCallDepth--;
        }

        // Lever_tk2d and BridgeLever are separate lever classes that do not derive from
        // Lever, so the binding-contract hook above never sees them. They use the same
        // LeverActivated event type; the receiver resolves the component by object key.
        [HarmonyPrefix]
        public static void PrefixLeverTk2dHit(Lever_tk2d __instance, out bool __state)
        {
            __state = false;
            if (__instance == null || RemoteApplyScope.IsActive) return;
            __state = ReadBoolField(__instance, typeof(Lever_tk2d), "activated");
        }

        [HarmonyPostfix]
        public static void PostfixLeverTk2dHit(Lever_tk2d __instance, bool __state, IHitResponder.HitResponse __result)
        {
            if (RemoteApplyScope.IsActive || __instance == null) return;
            if (__result.response == IHitResponder.Response.None) return;
            if (!ReadBoolField(__instance, typeof(Lever_tk2d), "activated")) return;
            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalCosmeticWorldEvent(WorldEventType.LeverActivated, __instance.transform);
        }

        [HarmonyPrefix]
        public static void PrefixBridgeLeverTrigger(BridgeLever __instance, out bool __state)
        {
            __state = false;
            if (__instance == null || RemoteApplyScope.IsActive) return;
            __state = ReadBoolField(__instance, typeof(BridgeLever), "activated");
        }

        [HarmonyPostfix]
        public static void PostfixBridgeLeverTrigger(BridgeLever __instance, bool __state)
        {
            if (__state || RemoteApplyScope.IsActive || __instance == null) return;
            if (!ReadBoolField(__instance, typeof(BridgeLever), "activated")) return;
            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalCosmeticWorldEvent(WorldEventType.LeverActivated, __instance.transform);
        }

        /// <summary>
        /// Installs hooks for lever classes outside the declared binding contract. Safe to
        /// call repeatedly; failures are logged and never block the session.
        /// </summary>
        internal static void InstallExtraWorldHooks(Harmony harmony)
        {
            InstallExtraHook(AccessTools.Method(typeof(Lever_tk2d), nameof(Lever_tk2d.Hit)),
                nameof(PrefixLeverTk2dHit), nameof(PostfixLeverTk2dHit), null);
            InstallExtraHook(AccessTools.Method(typeof(BridgeLever), "OnTriggerEnter2D", new[] { typeof(Collider2D) }),
                nameof(PrefixBridgeLeverTrigger), nameof(PostfixBridgeLeverTrigger), null);

            // Nested-call guards (see the depth counters above).
            InstallExtraHook(AccessTools.Method(typeof(Lever), nameof(Lever.Hit)),
                null, null, nameof(FinalizeLeverHit));
            InstallExtraHook(AccessTools.Method(typeof(Lever), "SetActivatedInert", new[] { typeof(bool) }),
                null, nameof(PostfixLeverSetActivatedInert), null);
            InstallExtraHook(AccessTools.Method(typeof(Lever), "SetActivatedInertWithAnim", new[] { typeof(bool) }),
                null, nameof(PostfixLeverSetActivatedInertWithAnim), null);
            InstallExtraHook(AccessTools.Method(typeof(Lever), "SetActivated", new[] { typeof(bool) }),
                null, nameof(PostfixLeverSetActivated), null);

            string[] joinedMethods =
            {
                nameof(JoinedLevers.SetLeversActivated),
                nameof(JoinedLevers.ForceActivateLevers),
                nameof(JoinedLevers.ResetLevers),
                nameof(JoinedLevers.ForceResetLevers),
                nameof(JoinedLevers.PlayHitAnim)
            };
            for (int i = 0; i < joinedMethods.Length; i++)
            {
                InstallExtraHook(AccessTools.Method(typeof(JoinedLevers), joinedMethods[i]),
                    nameof(PrefixJoinedLeversMethod), nameof(PostfixJoinedLeversMethod),
                    nameof(FinalizeJoinedLeversMethod));
            }

            void InstallExtraHook(MethodInfo? target, string? prefixName, string? postfixName, string? finalizerName)
            {
                if (target == null) return;
                try
                {
                    var prefix = prefixName == null ? null : typeof(WorldSyncHooks).GetMethod(prefixName,
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    var postfix = postfixName == null ? null : typeof(WorldSyncHooks).GetMethod(postfixName,
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    var finalizer = finalizerName == null ? null : typeof(WorldSyncHooks).GetMethod(finalizerName,
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    if ((prefixName != null && prefix == null) ||
                        (postfixName != null && postfix == null) ||
                        (finalizerName != null && finalizer == null))
                        return;
                    harmony.Patch(target,
                        prefix: prefix != null ? new HarmonyMethod(prefix) : null,
                        postfix: postfix != null ? new HarmonyMethod(postfix) : null,
                        finalizer: finalizer != null ? new HarmonyMethod(finalizer) : null);
                }
                catch (Exception ex)
                {
                    SilksongCoopPlugin.LogWarn($"[WorldSyncHooks] Extra lever hook {target.Name} failed: {ex.Message}");
                }
            }
        }

        // ---- Cosmetically destructible trigger objects (vines / cuttable foliage / infected sacs) ----
        // These are NOT Breakable/HealthManager: the game pops them from OnTriggerEnter2D when hit by
        // the nail, a spell or the super-dash. The original method only mutates local state, so
        // without these hooks the partner kept seeing intact vines.

        private static bool ReadBoolField(object instance, Type type, string fieldName)
        {
            try
            {
                var field = AccessTools.Field(type, fieldName);
                return field != null && field.GetValue(instance) is bool value && value;
            }
            catch { return false; }
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(BreakableInfectedVine), "OnTriggerEnter2D")]
        public static void PrefixInfectedVineTrigger(BreakableInfectedVine __instance, out bool __state)
        {
            __state = false;
            if (__instance == null || RemoteApplyScope.IsActive) return;
            __state = ReadBoolField(__instance, typeof(BreakableInfectedVine), "activated");
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(BreakableInfectedVine), "OnTriggerEnter2D")]
        public static void PostfixInfectedVineTrigger(BreakableInfectedVine __instance, bool __state)
        {
            if (__state || RemoteApplyScope.IsActive || __instance == null) return;
            if (!ReadBoolField(__instance, typeof(BreakableInfectedVine), "activated")) return;
            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalCosmeticWorldEvent(WorldEventType.InfectedVinePopped, __instance.transform);
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(BreakableObject), "OnTriggerEnter2D")]
        public static void PrefixBreakableObjectTrigger(BreakableObject __instance, out bool __state)
        {
            __state = false;
            if (__instance == null || RemoteApplyScope.IsActive) return;
            __state = ReadBoolField(__instance, typeof(BreakableObject), "activated");
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(BreakableObject), "OnTriggerEnter2D")]
        public static void PostfixBreakableObjectTrigger(BreakableObject __instance, bool __state)
        {
            if (__state || RemoteApplyScope.IsActive || __instance == null) return;
            if (!ReadBoolField(__instance, typeof(BreakableObject), "activated")) return;
            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalCosmeticWorldEvent(WorldEventType.BreakableObjectCut, __instance.transform);
        }

        /// <summary>
        /// A hung vine/moss platform (<c>SuspendedPlatformCut</c>, typically a
        /// <c>VinePlatform</c>) was cut down by the local player. <c>Cut()</c> is the single
        /// funnel used by the final <c>Hit()</c> and by scripted cutters, so one postfix
        /// covers every way the vine breaks.
        /// </summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(SuspendedPlatformCut), nameof(SuspendedPlatformCut.Cut))]
        public static void PostfixSuspendedPlatformCut(SuspendedPlatformCut __instance)
        {
            if (RemoteApplyScope.IsActive || __instance == null) return;
            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalCosmeticWorldEvent(WorldEventType.SuspendedPlatformCut, __instance.transform);
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(InfectedBurstSmall), "OnTriggerEnter2D")]
        public static void PrefixInfectedBurstSmallTrigger(InfectedBurstSmall __instance, out bool __state)
        {
            __state = __instance != null && __instance.circleCollider != null && __instance.circleCollider.enabled;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(InfectedBurstSmall), "OnTriggerEnter2D")]
        public static void PostfixInfectedBurstSmallTrigger(InfectedBurstSmall __instance, bool __state)
        {
            if (!__state || RemoteApplyScope.IsActive || __instance == null) return;
            if (__instance.circleCollider != null && __instance.circleCollider.enabled) return;
            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalCosmeticWorldEvent(WorldEventType.InfectedBurstSmallPopped, __instance.transform);
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(InfectedBurstLarge), "OnTriggerEnter2D")]
        public static void PrefixInfectedBurstLargeTrigger(InfectedBurstLarge __instance, out bool __state)
        {
            __state = __instance != null && __instance.circleCollider != null && __instance.circleCollider.enabled;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(InfectedBurstLarge), "OnTriggerEnter2D")]
        public static void PostfixInfectedBurstLargeTrigger(InfectedBurstLarge __instance, bool __state)
        {
            if (!__state || RemoteApplyScope.IsActive || __instance == null) return;
            if (__instance.circleCollider != null && __instance.circleCollider.enabled) return;
            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalCosmeticWorldEvent(WorldEventType.InfectedBurstLargePopped, __instance.transform);
        }

        /// <summary>
        /// A cuttable <c>GrassCut</c> patch was cut by the local player (weapon hit or dash).
        /// DoCut is the single funnel used by the trigger and by BreakSelf/BreakFromBreaker, so
        /// one postfix covers every way the grass gets cut. The event is cosmetic: the cut patch
        /// is destroyed locally and nothing persists.
        /// </summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(GrassCut), "DoCut")]
        public static void PostfixGrassCutDoCut(GrassCut __instance)
        {
            if (RemoteApplyScope.IsActive || __instance == null) return;
            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalCosmeticWorldEvent(WorldEventType.GrassCutDone, __instance.transform);
        }

        /// <summary>
        /// Installs the two SceneData collection SetValue postfixes directly: the binding
        /// contract resolver cannot express the constructed nested generic type
        /// (SceneData+PersistentItemDataCollection&lt;bool, SerializableBoolData&gt;).
        /// Failures are logged and never block the session.
        /// </summary>
        internal static void InstallSceneDataSetValueHooks(Harmony harmony)
        {
            try
            {
                var sceneDataType = typeof(SceneData);
                // Generic nested types carry an arity suffix in metadata
                // ("PersistentItemDataCollection`2"): GetNestedType with the bare name returns
                // null and silently disabled every persistent SetValue hook (levers/doors
                // opened through PlayMaker SetPersistentBoolSaveData were never captured).
                var collectionDefinition = sceneDataType.GetNestedType("PersistentItemDataCollection`2", BindingFlags.Public)
                    ?? sceneDataType.GetNestedType("PersistentItemDataCollection", BindingFlags.Public);
                if (collectionDefinition == null)
                {
                    foreach (var nested in sceneDataType.GetNestedTypes(BindingFlags.Public))
                    {
                        if (nested.IsGenericTypeDefinition &&
                            string.Equals(nested.Name, "PersistentItemDataCollection`2", StringComparison.Ordinal))
                        {
                            collectionDefinition = nested;
                            break;
                        }
                    }
                }
                if (collectionDefinition == null)
                {
                    SilksongCoopPlugin.LogWarn("[WorldSyncHooks] SceneData collection type not found; persistent SetValue hooks disabled");
                    return;
                }

                InstallOne("SerializableBoolData", typeof(bool), nameof(PostfixSceneDataBoolSetValue));
                InstallOne("SerializableIntData", typeof(int), nameof(PostfixSceneDataIntSetValue));

                void InstallOne(string containerName, Type valueType, string patchName)
                {
                    var container = sceneDataType.GetNestedType(containerName, BindingFlags.Public);
                    if (container == null) return;
                    var collection = collectionDefinition.MakeGenericType(valueType, container);
                    var setValue = AccessTools.Method(collection, "SetValue");
                    var postfix = typeof(WorldSyncHooks).GetMethod(patchName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    if (setValue == null || postfix == null) return;
                    harmony.Patch(setValue, postfix: new HarmonyMethod(postfix));
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[WorldSyncHooks] SceneData SetValue hooks failed: {ex.Message}");
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(PersistentItem<bool>), "SaveState")]
        public static void PostfixPersistentBoolSave(PersistentItem<bool> __instance)
        {
            if (RemoteApplyScope.IsActive) return;
            if (__instance == null || !__instance.HasLoadedValue) return;

            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalPersistentState(
                __instance.GetSceneName(),
                __instance.GetId(),
                PersistentValueType.Bool,
                __instance.GetCurrentValue() ? 1 : 0);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(PersistentItem<int>), "SaveState")]
        public static void PostfixPersistentIntSave(PersistentItem<int> __instance)
        {
            if (RemoteApplyScope.IsActive) return;
            if (__instance == null || !__instance.HasLoadedValue) return;

            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalPersistentState(
                __instance.GetSceneName(),
                __instance.GetId(),
                PersistentValueType.Int,
                __instance.GetCurrentValue());
        }

        /// <summary>
        /// Catches every write to <c>SceneData.PersistentBools</c>, including records that
        /// are written directly without <c>PersistentItem.SaveState</c>
        /// (PersistentEnemyItemDrop pickup flags, LifebloodState.OnDeath). Values written
        /// through PersistentBoolItem.SaveState also land here; OnLocalPersistentState
        /// deduplicates identical values, so the double call is harmless.
        /// </summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(SceneData.PersistentItemDataCollection<bool, SceneData.SerializableBoolData>), "SetValue")]
        public static void PostfixSceneDataBoolSetValue(PersistentItemData<bool> itemData)
        {
            if (RemoteApplyScope.IsActive) return;
            if (itemData == null) return;
            if (string.IsNullOrEmpty(itemData.SceneName) || string.IsNullOrEmpty(itemData.ID)) return;

            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalPersistentState(
                itemData.SceneName,
                itemData.ID,
                PersistentValueType.Bool,
                itemData.Value ? 1 : 0);
        }

        /// <summary>
        /// Catches writes to the int collections. The same collection type backs both
        /// <c>SceneData.PersistentInts</c> and the private <c>SceneData.geoRocks</c> list
        /// (GeoRock.SaveState writes through SceneData.SaveMyState), so the instance tells
        /// them apart: anything that is not PersistentInts is the geo-rock collection.
        /// </summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(SceneData.PersistentItemDataCollection<int, SceneData.SerializableIntData>), "SetValue")]
        public static void PostfixSceneDataIntSetValue(
            SceneData.PersistentItemDataCollection<int, SceneData.SerializableIntData> __instance,
            PersistentItemData<int> itemData)
        {
            if (RemoteApplyScope.IsActive) return;
            if (__instance == null || itemData == null) return;
            if (string.IsNullOrEmpty(itemData.SceneName) || string.IsNullOrEmpty(itemData.ID)) return;

            var sceneData = SceneData.instance;
            PersistentValueType valueType;
            if (sceneData != null && ReferenceEquals(__instance, sceneData.PersistentInts))
                valueType = PersistentValueType.Int;
            else
                valueType = PersistentValueType.GeoRockHits;

            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalPersistentState(
                itemData.SceneName,
                itemData.ID,
                valueType,
                itemData.Value);
        }

        /// <summary>
        /// Intermediate hits of a multi-hit breakable only decrement its private
        /// <c>hitsLeft</c> counter and never reach SceneData; report the counter after
        /// every non-lethal hit so the partner needs the same number of hits.
        /// </summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Breakable), nameof(Breakable.Hit))]
        public static void PostfixBreakableHit(Breakable __instance)
        {
            if (RemoteApplyScope.IsActive) return;
            if (__instance == null || __instance.IsBroken) return;

            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalBreakableHits(__instance);
        }

        /// <summary>
        /// Arms the enemy-drop capture before Die() runs: the drop action can execute
        /// synchronously inside Die() (or a frame later from the corpse), so the capture
        /// must already be in place when the drop-spawn methods run.
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(HealthManager), nameof(HealthManager.Die), new Type[]
        {
            typeof(float?), typeof(AttackTypes), typeof(NailElements), typeof(UnityEngine.GameObject),
            typeof(bool), typeof(float), typeof(bool), typeof(bool)
        })]
        public static void PrefixDie(HealthManager __instance)
        {
            if (RemoteApplyScope.IsActive || __instance == null) return;
            try
            {
                // Die() early-returns for an already dead enemy; arming a capture for that
                // call would leave a stale capture that could intercept a later remote death.
                if (__instance.GetIsDead()) return;
                SilksongCoopPlugin.Instance?.EnemySync?.OnLocalEnemyDrops(__instance);
            }
            catch { }
        }

        /// <summary>
        /// HealthManager.SpawnCurrency prefix: the local kill's currency drops are captured
        /// and broadcast; a partner-replicated death must not emit its own random copy.
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(HealthManager), "SpawnCurrency", new Type[]
        {
            typeof(Transform), typeof(float), typeof(float), typeof(float), typeof(float),
            typeof(int), typeof(int), typeof(int), typeof(int), typeof(bool), typeof(int), typeof(bool)
        })]
        public static bool PrefixSpawnCurrency(HealthManager __instance, out DropHookState __state)
        {
            __state = default;
            var sync = SilksongCoopPlugin.Instance?.EnemySync;
            if (sync == null) return true;
            try { return sync.BeginCurrencyDropSpawn(__instance, out __state); }
            catch { __state = default; return true; }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(HealthManager), "SpawnCurrency", new Type[]
        {
            typeof(Transform), typeof(float), typeof(float), typeof(float), typeof(float),
            typeof(int), typeof(int), typeof(int), typeof(int), typeof(bool), typeof(int), typeof(bool)
        })]
        public static void PostfixSpawnCurrency(HealthManager __instance, DropHookState __state)
        {
            try { SilksongCoopPlugin.Instance?.EnemySync?.FinishCurrencyDropSpawn(__instance, __state); } catch { }
        }

        /// <summary>
        /// HealthManager.SpawnItemDrop prefix/postfix: same capture/suppression for item
        /// pickups dropped by enemies.
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(HealthManager), "SpawnItemDrop")]
        public static bool PrefixSpawnItemDrop(HealthManager __instance, CollectableItemPickup prefab, out DropHookState __state)
        {
            __state = default;
            var sync = SilksongCoopPlugin.Instance?.EnemySync;
            if (sync == null) return true;
            try { return sync.BeginItemDropSpawn(__instance, prefab, out __state); }
            catch { __state = default; return true; }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(HealthManager), "SpawnItemDrop")]
        public static void PostfixSpawnItemDrop(HealthManager __instance, DropHookState __state)
        {
            try { SilksongCoopPlugin.Instance?.EnemySync?.FinishItemDropSpawn(__instance, __state); } catch { }
        }

        /// <summary>
        /// Catches deaths that did not come from a hero hit (acid, scripted kills, enemy
        /// infighting). All shorter Die overloads chain to this one.
        /// </summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HealthManager), nameof(HealthManager.Die), new Type[]
        {
            typeof(float?), typeof(AttackTypes), typeof(NailElements), typeof(UnityEngine.GameObject),
            typeof(bool), typeof(float), typeof(bool), typeof(bool)
        })]
        public static void PostfixDie(HealthManager __instance)
        {
            if (RemoteApplyScope.IsActive) return;

            SilksongCoopPlugin.Instance?.EnemySync?.OnLocalEnemyDeath(__instance);
        }
    }
}
