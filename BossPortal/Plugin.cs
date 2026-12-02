using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using Jotunn.Utils;
using UnityEngine;

namespace BossPortal
{
    [BepInPlugin(Guid, Name, Version)]
    [BepInDependency(Jotunn.Main.ModGuid)]
    // The portal item check runs only on the teleporting player's machine (Inventory.IsTeleportable),
    // so the server and other players don't need the mod.
    [NetworkCompatibility(CompatibilityLevel.NotEnforced, VersionStrictness.None)]
    public class BossPortalPlugin : BaseUnityPlugin
    {
        public const string Guid = "andrei.valheim.bossportal";
        public const string Name = "BossPortal";
        public const string Version = "1.0.0";

        internal static BepInEx.Logging.ManualLogSource Log;
        internal static ConfigEntry<string> Bosses;
        internal static ConfigEntry<string> ExtraItems;
        internal static ConfigEntry<bool> DebugLogging;

        private Harmony _harmony;

        private void Awake()
        {
            Log = Logger;
            Bosses = Config.Bind("1 - General", "Bosses", "defeated_frozenking",
                "Comma-separated boss defeat keys. Everything these bosses drop may go through portals. " +
                "defeated_frozenking = the Deep North boss. Others: defeated_eikthyr, defeated_gdking, " +
                "defeated_bonemass, defeated_dragon, defeated_goblinking, defeated_queen, defeated_fader.");
            ExtraItems = Config.Bind("1 - General", "ExtraItems", "$item_frozenking_drop, $item_crownjewel",
                "Comma-separated extra items that may go through portals, as prefab names (e.g. BellFragment) " +
                "or item name tokens (e.g. $item_frozenking_drop). Turn on DebugLogging to list candidates.");
            DebugLogging = Config.Bind("2 - Debug", "DebugLogging", false,
                "Log each boss's drops and every item that can't go through portals (prefab name, token, display name).");
            Bosses.SettingChanged += (_, __) => Teleportable.Apply();
            ExtraItems.SettingChanged += (_, __) => Teleportable.Apply();
            _harmony = Harmony.CreateAndPatchAll(typeof(Teleportable), Guid);
            Log.LogInfo($"{Name} {Version} loaded");
        }

        private void OnDestroy()
        {
            Teleportable.RestoreAll();
            _harmony?.UnpatchSelf();
        }
    }

    [HarmonyPatch]
    internal static class Teleportable
    {
        // Vanilla value of m_teleportable for each shared data we changed, so items removed from the
        // config (or the mod unloading) get their original value back.
        private static readonly Dictionary<ItemDrop.ItemData.SharedData, bool> Originals =
            new Dictionary<ItemDrop.ItemData.SharedData, bool>();

        // Every item the config allows, including ones vanilla already marks teleportable but still
        // blocks through the m_toolTier >= 1000 check (e.g. the Deep North boss's Sacrificial Blood).
        // Matched by item name token / prefab name, not SharedData reference: an inventory stack's
        // m_shared isn't always the same object as the ObjectDB prefab's (seen in game).
        private static readonly HashSet<string> Allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static bool IsAllowed(ItemDrop.ItemData item) =>
            Allowed.Contains(item.m_shared.m_name) || (item.m_dropPrefab && Allowed.Contains(item.m_dropPrefab.name));

        // Vanilla Inventory.IsTeleportable: any item with m_toolTier >= 1000 blocks portals outright
        // (even with the TeleportAll world modifier); otherwise allowAllItems/TeleportAll, then every
        // item's m_teleportable. Same logic, except allowed items skip the tool tier block.
        [HarmonyPatch(typeof(Inventory), nameof(Inventory.IsTeleportable)), HarmonyPrefix]
        private static bool IsTeleportable(Inventory __instance, bool allowAllItems, ref bool __result)
        {
            var items = __instance.GetAllItems();
            __result = true;
            foreach (var item in items)
                if (item.m_shared.m_toolTier >= 1000 && !IsAllowed(item))
                { __result = false; ReportBlocker(item, "tool tier block"); return false; }
            if (allowAllItems || (ZoneSystem.instance && ZoneSystem.instance.GetGlobalKey(GlobalKeys.TeleportAll))) return false;
            foreach (var item in items)
                if (!item.m_shared.m_teleportable && !IsAllowed(item))
                { __result = false; ReportBlocker(item, "not teleportable"); return false; }
            return false;
        }

        // IsTeleportable is polled every frame near a portal, so log each blocking item only once.
        private static readonly HashSet<string> Reported = new HashSet<string>();

        private static void ReportBlocker(ItemDrop.ItemData item, string why)
        {
            string prefab = item.m_dropPrefab ? item.m_dropPrefab.name : "?";
            if (Reported.Add(prefab + why))
                BossPortalPlugin.Log.LogInfo(
                    $"Portal blocked by {Describe(prefab, item.m_shared)} ({why}); add it to ExtraItems to allow it");
        }

        // Every item stack (inventory, chest, ground) points at its prefab's SharedData, so changing the
        // prefab's flag is enough. ObjectDB and ZNetScene load in either order, so hook both.
        [HarmonyPatch(typeof(ObjectDB), "Awake"), HarmonyPostfix, HarmonyPriority(Priority.Last)]
        private static void ObjectDBAwake() => Apply();

        [HarmonyPatch(typeof(ObjectDB), nameof(ObjectDB.CopyOtherDB)), HarmonyPostfix, HarmonyPriority(Priority.Last)]
        private static void CopyOtherDB() => Apply();

        [HarmonyPatch(typeof(ZNetScene), "Awake"), HarmonyPostfix, HarmonyPriority(Priority.Last)]
        private static void ZNetSceneAwake() => Apply();

        private static HashSet<string> ParseList(string s) => new HashSet<string>(
            s.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0),
            StringComparer.OrdinalIgnoreCase);

        internal static void Apply()
        {
            var db = ObjectDB.instance;
            if (!db || db.m_items == null || db.m_items.Count == 0) return;
            RestoreAll();

            bool debug = BossPortalPlugin.DebugLogging.Value;
            var wanted = ParseList(BossPortalPlugin.ExtraItems.Value); // prefab names or $tokens
            foreach (var drop in BossDrops(ParseList(BossPortalPlugin.Bosses.Value), debug))
                wanted.Add(drop);

            var changed = new List<string>();
            foreach (var prefab in db.m_items)
            {
                if (!prefab) continue;
                var shared = prefab.GetComponent<ItemDrop>()?.m_itemData?.m_shared;
                if (shared == null) continue;

                if (debug && (!shared.m_teleportable || shared.m_toolTier >= 1000))
                    BossPortalPlugin.Log.LogInfo($"Not teleportable: {Describe(prefab.name, shared)}" +
                        (shared.m_toolTier >= 1000 ? $" (tool tier {shared.m_toolTier} block)" : ""));

                if (!wanted.Contains(prefab.name) && !wanted.Contains(shared.m_name)) continue;
                Allowed.Add(prefab.name);
                if (!Allowed.Add(shared.m_name)) continue;
                changed.Add(Describe(prefab.name, shared));
                if (shared.m_teleportable) continue;
                Originals[shared] = shared.m_teleportable;
                shared.m_teleportable = true;
            }

            if (changed.Count > 0)
                BossPortalPlugin.Log.LogInfo($"Allowed through portals: {string.Join(", ", changed)}");
        }

        // Item prefab names dropped by bosses whose defeat key is listed. Needs ZNetScene (in world);
        // before that, only ExtraItems apply, and Apply runs again from ZNetScene.Awake.
        private static IEnumerable<string> BossDrops(HashSet<string> keys, bool debug)
        {
            var scene = ZNetScene.instance;
            if (!scene || keys.Count == 0) yield break;
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var prefab in scene.m_prefabs)
            {
                if (!prefab) continue;
                var character = prefab.GetComponent<Character>();
                if (!character || !keys.Contains(character.m_defeatSetGlobalKey ?? "")) continue;
                found.Add(character.m_defeatSetGlobalKey);

                var drops = new List<GameObject>();
                AddDrops(prefab, drops);
                // Loot can also come from whatever spawns on death (ragdoll, crystal, ...).
                foreach (var effect in character.m_deathEffects?.m_effectPrefabs ?? Array.Empty<EffectList.EffectData>())
                    if (effect?.m_prefab) AddDrops(effect.m_prefab, drops);

                if (debug)
                    BossPortalPlugin.Log.LogInfo(
                        $"Boss {prefab.name} ({character.m_defeatSetGlobalKey}) drops: {string.Join(", ", drops.Select(d => d.name).Distinct())}");
                foreach (var d in drops) yield return d.name;
            }

            foreach (var key in keys.Where(k => !found.Contains(k)))
                BossPortalPlugin.Log.LogWarning($"No creature sets '{key}' when defeated (check Bosses)");
        }

        private static void AddDrops(GameObject go, List<GameObject> into)
        {
            var cd = go.GetComponent<CharacterDrop>();
            if (cd?.m_drops != null)
                into.AddRange(cd.m_drops.Where(d => d?.m_prefab).Select(d => d.m_prefab));
            var dod = go.GetComponentInChildren<DropOnDestroyed>(true);
            if (dod?.m_dropWhenDestroyed?.m_drops != null)
                into.AddRange(dod.m_dropWhenDestroyed.m_drops.Where(d => d.m_item).Select(d => d.m_item));
        }

        private static string Describe(string prefab, ItemDrop.ItemData.SharedData shared)
        {
            string display = Localization.instance != null ? Localization.instance.Localize(shared.m_name) : shared.m_name;
            return $"{prefab} [{shared.m_name}] \"{display}\"";
        }

        internal static void RestoreAll()
        {
            foreach (var kv in Originals) kv.Key.m_teleportable = kv.Value;
            Originals.Clear();
            Allowed.Clear();
        }
    }
}
