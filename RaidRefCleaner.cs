using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using BepInEx.Logging;
using EFT;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Scripting;

namespace RaidRefCleaner
{
    [BepInPlugin("com.devon.raidrefcleaner", "RaidRefCleaner", "1.9.11")]
    public class RaidRefCleanerPlugin : BaseUnityPlugin
    {
        internal static RaidRefCleanerPlugin Instance;
        internal static ManualLogSource Log;
        internal static GameWorld ActiveRaidWorld;
        internal static ConfigEntry<bool> ForceGarbageCollection;

        // 1. Types scanned ONLY for direct EFT raid types (Player, IPlayer, BotOwner, GameWorld, EFT controllers)
        private static readonly string[] TargetTypeNames = new[]
        {
            "CustomSoundtrack.Plugin",
            "TraktorPerks.Client.Plugin",
            "AmandsSense.Components.AmandsSenseClass",
            "FOVFix.Plugin",
            "BotCensus.BotCensusPlugin",
            "NoMoreScopeRemote.HandDriver",
            "BotPlacementSystemClient.Utils.Utility",
            "SkillsExtended.Skills.Shared.Patches.OnGameStartedPatch",
            "WTTClientCommonLib.WTTClientCommonLib",
            "AishiKeys.AishiAnomalyCurrencyNetwork",
            "AishiKeys.AishiAnomalyPressNetwork",
            "ISBSpecialForces.Components.ISBAishiLoyaltyConditionState",
            "ISBSpecialForces.Components.ISBRevengeBridge",
            "ISBSpecialForces.Components.ISBEventPopulationQueue",
            "DrakiaXYZ.BigBrain.Brains.BrainManager",
            "RealismCommonLib.Plugin",
            "KeyTips.PluginsCore"

            // PERMANENTLY EXCLUDED (startup-initialized, Update()-polled, or HUD-coupled state):
            // "AmandsGraphics.AmandsGraphicsClass" -> Update() NREs every frame after raid 1 (no null check)
            // "tarkin.doordash.Plugin" -> breaks door-bashing on sprint in Raid 2
            // "PressurePads.Plugin" -> breaks attachment keybinds in Raid 2
            // "KeepMeAlive.Gameplay.Downed.BodyInteractableRuntime" -> breaks Raid 2 corpse interaction
            // "PackNStrap.PackNStrap" -> breaks Healthy Inventory combined layout in Raid 2
            // "Aftermath.BodyRegistry" -> corpse registry
            // "PlayerEncumbranceBar.PlayerEncumbranceBarComponent" -> breaks Healthy Inventory Raid 2 layout
            // "ImprovedSelfcare.Globals" -> breaks Healthy Inventory Raid 2 layout
        };

        // 2. Explicit "FullTypeName.fieldName" allowlist for delegates, inherited auto-properties & custom wrapper collections
        private static readonly HashSet<string> ExplicitFieldAllowlist = new HashSet<string>(StringComparer.Ordinal)
        {
            "AmandsSense.Components.AmandsSenseClass.DeadPlayers",
            "AmandsSense.Components.AmandsSenseClass.SenseWorlds",
            "WTTArmoryClient.Plugin.<You>k__BackingField",
            "WTTArmoryClient.Plugin.GameWorld",
            "RealismCommonLib.Plugin.PlayerStateInstance",
            "RealismCommonLib.Plugin.WeaponStateInstance",
            "RealismCommonLib.Plugin.AimStateInstance",
            "RealismCommonLib.Plugin.HealthStateInstance",
            "RealismCommonLib.Plugin.HazardsStateInstance",
            "RealismCommonLib.Plugin.GearStateInstance",
            "RealismCommonLib.Plugin.FiringStateInstance",
            "RealismCommonLib.Plugin.SkillStateInstance",
            "RealismCommonLib.Plugin.ReloadStateInstance",
            "DrakiaXYZ.BigBrain.Brains.BrainManager.ExcludedLayers"
        };

        private void Awake()
        {
            Instance = this;
            Log = Logger;
            ForceGarbageCollection = Config.Bind("Cleanup", "Force garbage collection", true,
                "Run GC.Collect() after the reference scrub, then Resources.UnloadUnusedAssets() and another GC about 13 seconds later. " +
                "On a large Mono heap each of these can freeze the game for a few seconds. " +
                "When off, only the reference scrub runs and the game's own cleanup on the way back to the main menu frees the memory.");
            var harmony = new Harmony("com.devon.raidrefcleaner");
            harmony.PatchAll();
            Log.LogInfo("RaidRefCleaner 1.9.11 loaded and watching GameWorld teardown.");
        }

        internal void ScheduleDelayedScrub(float delaySeconds)
        {
            StopAllCoroutines();
            StartCoroutine(DelayedScrubRoutine(delaySeconds));
        }

        internal void CancelPendingScrub(string reason)
        {
            StopAllCoroutines();
            Log.LogDebug($"[RaidRefCleaner] Cancelled pending scrub coroutine ({reason}).");
        }

        private static bool IsNewRaidActive()
        {
            return ActiveRaidWorld != null;
        }

        internal static bool IsHideoutWorld(GameWorld world)
        {
            if (world == null) return false;
            return world.GetType().Name.IndexOf("Hideout", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static bool IsNarrateWorld(GameWorld world)
        {
            if (world == null) return false;
            return world.GetType().Name.IndexOf("Narrate", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void RunSafeMonoGC()
        {
            if (GarbageCollector.GCMode != GarbageCollector.Mode.Enabled)
            {
                Log.LogDebug("[RaidRefCleaner] Skipped GC.Collect() because GarbageCollector.GCMode is not Enabled.");
                return;
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        private IEnumerator DelayedScrubRoutine(float delaySeconds)
        {
            // Phase 1 (2s): Sever managed mod references + initial Mono GC sweep
            yield return new WaitForSecondsRealtime(delaySeconds);
            if (IsNewRaidActive())
            {
                Log.LogInfo("[RaidRefCleaner] Aborted Phase 1 scrub because a new GameWorld is active.");
                yield break;
            }

            ScrubAllModReferences();
            if (!ForceGarbageCollection.Value)
            {
                Log.LogInfo("[RaidRefCleaner] Phase 1 reference scrub complete (forced GC disabled).");
                yield break;
            }

            RunSafeMonoGC();
            Log.LogInfo("[RaidRefCleaner] Phase 1 reference scrub and Mono GC sweep complete.");

            // Phase 2 (15s total): Unload unreferenced Unity native assets after MainMenu UI settles
            yield return new WaitForSecondsRealtime(13.0f);
            if (IsNewRaidActive())
            {
                Log.LogInfo("[RaidRefCleaner] Aborted Phase 2 unload because a new GameWorld is active.");
                yield break;
            }

            AsyncOperation unloadOp = Resources.UnloadUnusedAssets();
            if (unloadOp != null)
            {
                yield return unloadOp;
            }

            if (IsNewRaidActive())
            {
                Log.LogInfo("[RaidRefCleaner] Skipped Phase 2 post-unload GC because a new GameWorld became active.");
                yield break;
            }

            RunSafeMonoGC();
            Log.LogInfo("[RaidRefCleaner] Phase 2 Resources.UnloadUnusedAssets() and final GC sweep complete.");
        }

        private static Type FindTypeSilently(string fullName)
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    Type t = asm.GetType(fullName, throwOnError: false);
                    if (t != null) return t;
                }
                catch
                {
                }
            }
            return null;
        }

        private static FieldInfo FindFieldInHierarchy(Type type, string fieldName, BindingFlags flags)
        {
            Type current = type;
            while (current != null && current != typeof(object))
            {
                FieldInfo fi = current.GetField(fieldName, flags | BindingFlags.DeclaredOnly);
                if (fi != null) return fi;
                current = current.BaseType;
            }
            return null;
        }

        internal static void ScrubAllModReferences()
        {
            int clearedCount = 0;

            foreach (string typeName in TargetTypeNames)
            {
                try
                {
                    Type targetType = FindTypeSilently(typeName);
                    if (targetType == null) continue;

                    clearedCount += ScrubTypeStaticMembers(targetType);

                    object singleton = FindSingletonInstance(targetType);
                    if (singleton != null)
                    {
                        clearedCount += ScrubInstanceMembers(singleton, targetType.Assembly, depth: 0);
                    }
                }
                catch (Exception ex)
                {
                    Log.LogWarning($"[RaidRefCleaner] Skipped {typeName}: {ex.Message}");
                }
            }

            clearedCount += ScrubExplicitAllowlist();

            Log.LogInfo($"[RaidRefCleaner] Delayed raid teardown scrub complete. Cleared {clearedCount} reference targets.");
        }

        private static int ScrubExplicitAllowlist()
        {
            int count = 0;
            const BindingFlags anyFlags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            foreach (string entry in ExplicitFieldAllowlist)
            {
                try
                {
                    int lastDot = entry.LastIndexOf('.');
                    if (lastDot <= 0) continue;

                    string typeName = entry.Substring(0, lastDot);
                    string fieldName = entry.Substring(lastDot + 1);

                    Type targetType = FindTypeSilently(typeName);
                    if (targetType == null) continue;

                    FieldInfo field = FindFieldInHierarchy(targetType, fieldName, anyFlags);
                    if (field == null)
                    {
                        string propName = fieldName.Replace("<", "").Replace(">k__BackingField", "");
                        PropertyInfo prop = targetType.GetProperty(propName, anyFlags);
                        if (prop != null && prop.CanWrite)
                        {
                            MethodInfo accessor = prop.GetSetMethod(true) ?? prop.GetGetMethod(true);
                            bool isStatic = accessor != null && accessor.IsStatic;
                            object propOwner = isStatic ? null : FindSingletonInstance(targetType);
                            if (isStatic || propOwner != null)
                            {
                                prop.SetValue(propOwner, null, null);
                                Log.LogInfo($"[RaidRefCleaner] Nulled allowlisted property {entry}");
                                count++;
                            }
                        }
                        continue;
                    }

                    if (field.IsLiteral) continue;

                    object owner = field.IsStatic ? null : FindSingletonInstance(targetType);
                    if (!field.IsStatic && owner == null) continue;

                    object current = field.GetValue(owner);
                    if (current == null) continue;

                    if (TryForceClearCollection(current))
                    {
                        Log.LogInfo($"[RaidRefCleaner] Cleared allowlisted collection {entry}");
                        count++;
                    }
                    else if (!field.IsInitOnly)
                    {
                        field.SetValue(owner, null);
                        Log.LogInfo($"[RaidRefCleaner] Nulled allowlisted field {entry}");
                        count++;
                    }
                }
                catch (Exception ex)
                {
                    Log.LogWarning($"[RaidRefCleaner] Allowlist skip {entry}: {ex.Message}");
                }
            }

            return count;
        }

        private static object FindSingletonInstance(Type type)
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;
            foreach (FieldInfo field in type.GetFields(flags))
            {
                try
                {
                    if (field.FieldType == type || typeof(BaseUnityPlugin).IsAssignableFrom(field.FieldType))
                    {
                        object val = field.GetValue(null);
                        if (val != null) return val;
                    }
                }
                catch { }
            }

            foreach (PropertyInfo prop in type.GetProperties(flags))
            {
                try
                {
                    if (prop.CanRead && prop.GetIndexParameters().Length == 0 &&
                        (prop.PropertyType == type || typeof(BaseUnityPlugin).IsAssignableFrom(prop.PropertyType)))
                    {
                        object val = prop.GetValue(null, null);
                        if (val != null) return val;
                    }
                }
                catch { }
            }

            if (typeof(BaseUnityPlugin).IsAssignableFrom(type))
            {
                try
                {
                    foreach (var kvp in Chainloader.PluginInfos)
                    {
                        if (kvp.Value?.Instance != null && type.IsInstanceOfType(kvp.Value.Instance))
                        {
                            return kvp.Value.Instance;
                        }
                    }
                }
                catch { }
            }

            if (typeof(UnityEngine.Object).IsAssignableFrom(type))
            {
                try
                {
                    UnityEngine.Object found = UnityEngine.Object.FindObjectOfType(type);
                    if (found != null) return found;
                }
                catch { }
            }

            return null;
        }

        private static int ScrubTypeStaticMembers(Type type)
        {
            int count = 0;
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            foreach (FieldInfo field in type.GetFields(flags))
            {
                try
                {
                    if (field.IsLiteral) continue;
                    if (field.FieldType == type || typeof(BaseUnityPlugin).IsAssignableFrom(field.FieldType)) continue;

                    object current = field.GetValue(null);
                    if (current == null) continue;

                    if (TryClearDirectRaidCollection(current))
                    {
                        Log.LogInfo($"[RaidRefCleaner] Cleared static collection {type.Name}.{field.Name}");
                        count++;
                        continue;
                    }

                    if (field.IsInitOnly) continue;

                    if (IsRaidReferenceType(field.FieldType) || IsRaidReferenceType(current.GetType()))
                    {
                        field.SetValue(null, null);
                        Log.LogInfo($"[RaidRefCleaner] Nulled static field {type.Name}.{field.Name}");
                        count++;
                    }
                    else if (IsModOwnedWrapper(current, type.Assembly))
                    {
                        count += ScrubInstanceMembers(current, type.Assembly, depth: 1);
                    }
                }
                catch (Exception ex)
                {
                    Log.LogDebug($"[RaidRefCleaner] Static field skip {type.Name}.{field.Name}: {ex.Message}");
                }
            }

            foreach (PropertyInfo prop in type.GetProperties(flags))
            {
                try
                {
                    if (!prop.CanRead || prop.GetIndexParameters().Length > 0) continue;
                    if (prop.PropertyType == type || typeof(BaseUnityPlugin).IsAssignableFrom(prop.PropertyType)) continue;

                    object current = prop.GetValue(null, null);
                    if (current == null) continue;

                    if (TryClearDirectRaidCollection(current))
                    {
                        Log.LogInfo($"[RaidRefCleaner] Cleared static prop collection {type.Name}.{prop.Name}");
                        count++;
                    }
                    else if (prop.CanWrite && (IsRaidReferenceType(prop.PropertyType) || IsRaidReferenceType(current.GetType())))
                    {
                        prop.SetValue(null, null, null);
                        Log.LogInfo($"[RaidRefCleaner] Nulled static prop {type.Name}.{prop.Name}");
                        count++;
                    }
                    else if (IsModOwnedWrapper(current, type.Assembly))
                    {
                        count += ScrubInstanceMembers(current, type.Assembly, depth: 1);
                    }
                }
                catch (Exception ex)
                {
                    Log.LogDebug($"[RaidRefCleaner] Static prop skip {type.Name}.{prop.Name}: {ex.Message}");
                }
            }

            return count;
        }

        private static int ScrubInstanceMembers(object instance, Assembly modAssembly, int depth)
        {
            int count = 0;
            Type type = instance.GetType();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            foreach (FieldInfo field in type.GetFields(flags))
            {
                try
                {
                    if (field.IsLiteral) continue;
                    if (IsUnityBaseType(field.DeclaringType)) continue;

                    object current = field.GetValue(instance);
                    if (current == null) continue;

                    if (TryClearDirectRaidCollection(current))
                    {
                        Log.LogInfo($"[RaidRefCleaner] Cleared instance collection {type.Name}.{field.Name}");
                        count++;
                        continue;
                    }

                    if (field.IsInitOnly) continue;

                    if (IsRaidReferenceType(field.FieldType) || IsRaidReferenceType(current.GetType()))
                    {
                        field.SetValue(instance, null);
                        Log.LogInfo($"[RaidRefCleaner] Nulled instance field {type.Name}.{field.Name}");
                        count++;
                    }
                    else if (depth == 0 && IsModOwnedWrapper(current, modAssembly))
                    {
                        count += ScrubInstanceMembers(current, modAssembly, depth: 1);
                    }
                }
                catch (Exception ex)
                {
                    Log.LogDebug($"[RaidRefCleaner] Instance field skip {type.Name}.{field.Name}: {ex.Message}");
                }
            }

            foreach (PropertyInfo prop in type.GetProperties(flags))
            {
                try
                {
                    if (!prop.CanRead || prop.GetIndexParameters().Length > 0) continue;
                    if (IsUnityBaseType(prop.DeclaringType)) continue;

                    object current = prop.GetValue(instance, null);
                    if (current == null) continue;

                    if (TryClearDirectRaidCollection(current))
                    {
                        Log.LogInfo($"[RaidRefCleaner] Cleared instance prop collection {type.Name}.{prop.Name}");
                        count++;
                    }
                    else if (prop.CanWrite && (IsRaidReferenceType(prop.PropertyType) || IsRaidReferenceType(current.GetType())))
                    {
                        prop.SetValue(instance, null, null);
                        Log.LogInfo($"[RaidRefCleaner] Nulled instance prop {type.Name}.{prop.Name}");
                        count++;
                    }
                    else if (depth == 0 && IsModOwnedWrapper(current, modAssembly))
                    {
                        count += ScrubInstanceMembers(current, modAssembly, depth: 1);
                    }
                }
                catch (Exception ex)
                {
                    Log.LogDebug($"[RaidRefCleaner] Instance prop skip {type.Name}.{prop.Name}: {ex.Message}");
                }
            }

            return count;
        }

        private static bool IsModOwnedWrapper(object obj, Assembly modAssembly)
        {
            if (obj == null || obj is string || obj is ValueType) return false;
            Type t = obj.GetType();
            if (typeof(UnityEngine.Object).IsAssignableFrom(t)) return false;
            return t.Assembly == modAssembly;
        }

        private static bool IsUnityBaseType(Type t)
        {
            return t == typeof(MonoBehaviour) ||
                   t == typeof(Behaviour) ||
                   t == typeof(Component) ||
                   t == typeof(UnityEngine.Object) ||
                   t == typeof(BaseUnityPlugin);
        }

        private static bool IsRaidReferenceType(Type t)
        {
            if (t == null) return false;
            if (typeof(GameWorld).IsAssignableFrom(t)) return true;
            if (typeof(Player).IsAssignableFrom(t)) return true;
            if (typeof(IPlayer).IsAssignableFrom(t)) return true;
            if (typeof(BotOwner).IsAssignableFrom(t)) return true;

            string fullName = t.FullName ?? t.Name;
            if (fullName.Contains("HealthController") ||
                fullName.Contains("InventoryController") ||
                fullName.Contains("FirearmController") ||
                fullName.Contains("ItemHandsController") ||
                fullName.Contains("RaycastBreacher") ||
                fullName.Contains("PlayerDamager"))
            {
                return true;
            }

            return false;
        }

        private static bool TryClearDirectRaidCollection(object obj)
        {
            if (obj == null || obj is string) return false;
            Type t = obj.GetType();

            if (t.IsArray)
            {
                Type elem = t.GetElementType();
                if (IsRaidReferenceType(elem) && obj is Array arr && arr.Length > 0)
                {
                    Array.Clear(arr, 0, arr.Length);
                    return true;
                }
                return false;
            }

            foreach (Type iface in t.GetInterfaces())
            {
                if (!iface.IsGenericType) continue;
                Type[] args = iface.GetGenericArguments();
                foreach (Type arg in args)
                {
                    if (IsRaidReferenceType(arg))
                    {
                        return TryForceClearCollection(obj);
                    }
                }
            }

            return false;
        }

        private static bool TryForceClearCollection(object obj)
        {
            if (obj == null) return false;
            Type t = obj.GetType();

            if (obj is Array arr)
            {
                if (arr.Length > 0)
                {
                    Array.Clear(arr, 0, arr.Length);
                    return true;
                }
                return false;
            }

            MethodInfo clearMethod = t.GetMethod("Clear", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (clearMethod != null)
            {
                clearMethod.Invoke(obj, null);
                return true;
            }

            return false;
        }
    }

    [HarmonyPatch(typeof(GameWorld), nameof(GameWorld.Awake))]
    internal static class GameWorldAwakePatch
    {
        [HarmonyPostfix]
        private static void Postfix(GameWorld __instance)
        {
            if (RaidRefCleanerPlugin.IsHideoutWorld(__instance) || RaidRefCleanerPlugin.IsNarrateWorld(__instance)) return;

            RaidRefCleanerPlugin.ActiveRaidWorld = __instance;
            if (RaidRefCleanerPlugin.Instance != null)
            {
                RaidRefCleanerPlugin.Instance.CancelPendingScrub("GameWorld.Awake");
            }
        }
    }

    [HarmonyPatch(typeof(GameWorld), nameof(GameWorld.OnDestroy))]
    internal static class GameWorldOnDestroyPatch
    {
        [HarmonyPostfix]
        private static void Postfix(GameWorld __instance)
        {
            if (RaidRefCleanerPlugin.IsHideoutWorld(__instance) || RaidRefCleanerPlugin.IsNarrateWorld(__instance)) return;

            if (RaidRefCleanerPlugin.ActiveRaidWorld == __instance)
            {
                RaidRefCleanerPlugin.ActiveRaidWorld = null;
            }

            if (RaidRefCleanerPlugin.Instance != null)
            {
                RaidRefCleanerPlugin.Instance.ScheduleDelayedScrub(2.0f);
            }
            else
            {
                RaidRefCleanerPlugin.ScrubAllModReferences();
            }
        }
    }
}