using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using Jotunn.Utils;
using UnityEngine;

namespace StationTimers
{
    [BepInPlugin(Guid, Name, Version)]
    [BepInDependency(Jotunn.Main.ModGuid)]
    // Timers run on whichever machine owns the station (any player), so everyone needs the mod
    // and the server's multipliers are synced to all clients.
    [NetworkCompatibility(CompatibilityLevel.EveryoneMustHaveMod, VersionStrictness.Minor)]
    public class StationTimersPlugin : BaseUnityPlugin
    {
        public const string Guid = "andrei.valheim.stationtimers";
        public const string Name = "StationTimers";
        public const string Version = "1.0.0";

        internal static BepInEx.Logging.ManualLogSource Log;

        internal static ConfigEntry<bool> ShowTimers;
        internal static ConfigEntry<bool> DebugLogging;

        // Station key -> time multiplier.
        internal static readonly Dictionary<string, ConfigEntry<float>> Multipliers = new Dictionary<string, ConfigEntry<float>>();

        // Vanilla prefab name -> station key.
        internal static readonly Dictionary<string, string> PrefabKeys = new Dictionary<string, string>
        {
            { "windmill", "Windmill" },
            { "charcoal_kiln", "CharcoalKiln" },
            { "smelter", "Smelter" },
            { "blastfurnace", "BlastFurnace" },
            { "piece_spinningwheel", "SpinningWheel" },
            { "eitrrefinery", "EitrRefinery" },
            { "piece_cookingstation", "CookingStation" },
            { "piece_cookingstation_iron", "CookingStation" },
            { "piece_oven", "Oven" },
            { "fermenter", "Fermenter" },
            { "piece_beehive", "Beehive" },
            { "piece_sapcollector", "SapExtractor" },
        };

        internal const string OtherKey = "OtherStations";

        private Harmony _harmony;

        private void Awake()
        {
            Log = Logger;

            ShowTimers = Config.Bind("1 - Display", "ShowTimers", true,
                "Show the remaining time in the hover text of stations that are working.");

            var admin = new ConfigurationManagerAttributes { IsAdminOnly = true };
            int order = 100;
            void Mult(string key, string what)
            {
                Multipliers[key] = Config.Bind("2 - Time multipliers", key, 1f,
                    new ConfigDescription(
                        $"Multiplies the time {what}. 1 = vanilla, 0.5 = twice as fast, 2 = twice as slow. Synced from the server; admins can change it in game.",
                        new AcceptableValueRange<float>(0.05f, 10f),
                        new ConfigurationManagerAttributes { IsAdminOnly = true, Order = order-- }));
            }
            Mult("Windmill", "the windmill takes to grind barley into flour");
            Mult("CharcoalKiln", "the charcoal kiln takes to burn wood into coal");
            Mult("Smelter", "the smelter takes to smelt one ore");
            Mult("BlastFurnace", "the blast furnace takes to smelt one ore");
            Mult("SpinningWheel", "the spinning wheel takes to spin flax into linen thread");
            Mult("EitrRefinery", "the eitr refinery takes to refine one sap");
            Mult("CookingStation", "food takes to cook (and burn) on cooking stations and iron cooking stations");
            Mult("Oven", "food takes to bake (and burn) in the stone oven. Its wood burns faster or slower to match, so each item costs the same wood");
            Mult("Fermenter", "the fermenter takes to ferment a mead base");
            Mult("Beehive", "a beehive takes to make one honey");
            Mult("SapExtractor", "a sap extractor takes to collect one sap");
            Mult(OtherKey, "stations from other mods (smelter-type stations, cooking stations, fermenters, beehives and sap extractors) take to work");

            DebugLogging = Config.Bind("3 - Debug", "DebugLogging", false,
                new ConfigDescription("Log which setting each station uses to BepInEx/LogOutput.log.", null, admin));

            _harmony = Harmony.CreateAndPatchAll(typeof(TimerPatches), Guid);
            Log.LogInfo($"{Name} {Version} loaded");
        }

        private void OnDestroy()
        {
            _harmony?.UnpatchSelf();
        }

        internal static void Debug(string msg)
        {
            if (DebugLogging.Value) Log.LogInfo(msg);
        }
    }

    // Applies the multipliers to station instances. The original values are captured the first
    // time each instance is seen (before anything changed them), so the multiplier can be changed
    // at any time and simply reapplied to the originals.
    internal static class Scaling
    {
        internal class Info
        {
            public string Key;   // null = not handled (e.g. the bathtub)
            public float[] Orig;
        }

        private static readonly ConditionalWeakTable<Component, Info> Infos = new ConditionalWeakTable<Component, Info>();
        private static readonly HashSet<string> LoggedPrefabs = new HashSet<string>();

        internal static Info Get(Component c, Func<float[]> capture)
        {
            if (Infos.TryGetValue(c, out var info)) return info;
            info = new Info { Key = ResolveKey(c), Orig = capture() };
            Infos.Add(c, info);
            return info;
        }

        private static string ResolveKey(Component c)
        {
            var nview = c.GetComponentInParent<ZNetView>();
            string prefab = Utils.GetPrefabName((nview ? nview.gameObject : c.gameObject).name);
            if (c is Smelter s && s.m_maxOre == 0) return null; // bathtub: only burns fuel, nothing to process
            string key = StationTimersPlugin.PrefabKeys.TryGetValue(prefab, out var k) ? k : StationTimersPlugin.OtherKey;
            if (LoggedPrefabs.Add(prefab))
                StationTimersPlugin.Debug($"{c.GetType().Name} prefab '{prefab}' uses setting {key ?? "(none)"}");
            return key;
        }

        internal static float Mult(Info info)
        {
            if (info.Key == null) return 1f;
            float m = StationTimersPlugin.Multipliers[info.Key].Value;
            return m > 0.01f ? m : 0.01f;
        }

        internal static void Apply(Smelter s)
        {
            var info = Get(s, () => new[] { s.m_secPerProduct });
            s.m_secPerProduct = info.Orig[0] * Mult(info);
        }

        internal static void Apply(CookingStation cs)
        {
            var info = Get(cs, () =>
            {
                var orig = new float[cs.m_conversion.Count + 1];
                for (int i = 0; i < cs.m_conversion.Count; i++) orig[i] = cs.m_conversion[i].m_cookTime;
                orig[orig.Length - 1] = cs.m_secPerFuel;
                return orig;
            });
            float m = Mult(info);
            // Another mod could add conversions later; only touch the ones we captured.
            int n = Math.Min(cs.m_conversion.Count, info.Orig.Length - 1);
            for (int i = 0; i < n; i++) cs.m_conversion[i].m_cookTime = info.Orig[i] * m;
            cs.m_secPerFuel = Mathf.Max(1, Mathf.RoundToInt(info.Orig[info.Orig.Length - 1] * m));
        }

        internal static void Apply(Fermenter f)
        {
            var info = Get(f, () => new[] { f.m_fermentationDuration });
            f.m_fermentationDuration = info.Orig[0] * Mult(info);
        }

        internal static void Apply(Beehive b)
        {
            var info = Get(b, () => new[] { b.m_secPerUnit });
            b.m_secPerUnit = info.Orig[0] * Mult(info);
        }

        internal static void Apply(SapCollector sc)
        {
            var info = Get(sc, () => new[] { sc.m_secPerUnit });
            sc.m_secPerUnit = info.Orig[0] * Mult(info);
        }
    }

    [HarmonyPatch]
    internal static class TimerPatches
    {
        // ---- Apply the multipliers right before each station's timer logic runs ----

        [HarmonyPatch(typeof(Smelter), "UpdateSmelter")]
        [HarmonyPrefix]
        private static void Smelter_Update(Smelter __instance) => Scaling.Apply(__instance);

        [HarmonyPatch(typeof(CookingStation), "UpdateCooking")]
        [HarmonyPrefix]
        private static void Cooking_Update(CookingStation __instance) => Scaling.Apply(__instance);

        // Every fermenter check (ready? tap? hover?) goes through GetStatus.
        [HarmonyPatch(typeof(Fermenter), "GetStatus")]
        [HarmonyPrefix]
        private static void Fermenter_GetStatus(Fermenter __instance) => Scaling.Apply(__instance);

        [HarmonyPatch(typeof(Beehive), "UpdateBees")]
        [HarmonyPrefix]
        private static void Beehive_Update(Beehive __instance) => Scaling.Apply(__instance);

        [HarmonyPatch(typeof(SapCollector), "UpdateTick")]
        [HarmonyPrefix]
        private static void Sap_Update(SapCollector __instance) => Scaling.Apply(__instance);

        // ---- Hover text ----

        private static readonly Func<CookingStation, bool> CookingIsFireLit =
            AccessTools.MethodDelegate<Func<CookingStation, bool>>(AccessTools.Method(typeof(CookingStation), "IsFireLit"));
        private static readonly Func<Beehive, bool> BeehiveCheckBiome =
            AccessTools.MethodDelegate<Func<Beehive, bool>>(AccessTools.Method(typeof(Beehive), "CheckBiome"));
        private static readonly Func<Beehive, bool> BeehiveHaveFreeSpace =
            AccessTools.MethodDelegate<Func<Beehive, bool>>(AccessTools.Method(typeof(Beehive), "HaveFreeSpace"));
        private static readonly AccessTools.FieldRef<Fermenter, bool> FermenterHasRoof =
            AccessTools.FieldRefAccess<Fermenter, bool>("m_hasRoof");
        private static readonly AccessTools.FieldRef<Fermenter, bool> FermenterExposed =
            AccessTools.FieldRefAccess<Fermenter, bool>("m_exposed");
        private static readonly AccessTools.FieldRef<SapCollector, ResourceRoot> SapRoot =
            AccessTools.FieldRefAccess<SapCollector, ResourceRoot>("m_root");

        [HarmonyPatch(typeof(Smelter), "OnHoverAddOre")]
        [HarmonyPostfix]
        private static void Smelter_Hover(Smelter __instance, ref string __result)
        {
            if (!StationTimersPlugin.ShowTimers.Value) return;
            var zdo = Zdo(__instance);
            if (zdo == null) return;
            Scaling.Apply(__instance);

            int queued = zdo.GetInt(ZDOVars.s_queued);
            float sec = __instance.m_secPerProduct;
            if (queued <= 0 || sec <= 0f) return;

            float bake = Mathf.Clamp(zdo.GetFloat(ZDOVars.s_bakeTimer), 0f, sec);
            float power = __instance.m_windmill ? __instance.m_windmill.GetPowerOutput() : 1f;
            bool active = __instance.IsActive() && power > 0.01f;
            float rate = active ? power : 1f;
            float next = (sec - bake) / rate;
            float all = next + (queued - 1) * sec / rate;
            float progress = bake / sec;

            string line = queued > 1
                ? $"Next in {Colored(next, progress, active)}, all in {Colored(all, progress, active)}"
                : $"Ready in {Colored(next, progress, active)}";

            if (!active)
            {
                line += Gray(__instance.m_windmill && power <= 0.01f ? " (no wind)" : " (paused)");
            }
            else if (__instance.m_maxFuel > 0 && __instance.m_fuelPerProduct > 0)
            {
                // Fuel per product is fixed, so check whether what's loaded covers the whole queue.
                float needed = (sec - bake + (queued - 1) * sec) * __instance.m_fuelPerProduct / sec;
                if (zdo.GetFloat(ZDOVars.s_fuel) + 0.001f < needed)
                    line += " <color=orange>(not enough " + Localization.instance.Localize(__instance.m_fuelItem.m_itemData.m_shared.m_name) + ")</color>";
            }
            __result = InsertAfterTitle(__result, "(" + line + ")");
        }

        // HoverText builds the text for both the cooking station (GetHoverText) and the oven
        // (switch hover text, refreshed once per second by UpdateCooking).
        [HarmonyPatch(typeof(CookingStation), "HoverText")]
        [HarmonyPostfix]
        private static void Cooking_Hover(CookingStation __instance, ref string __result)
        {
            if (!StationTimersPlugin.ShowTimers.Value) return;
            var zdo = Zdo(__instance);
            if (zdo == null || __instance.m_slots == null) return;
            Scaling.Apply(__instance);

            bool active = CachedBool(__instance, () =>
                (__instance.m_requireFire && CookingIsFireLit(__instance)) ||
                (__instance.m_useFuel && zdo.GetFloat(ZDOVars.s_fuel) > 0f));

            var lines = new List<string>();
            for (int i = 0; i < __instance.m_slots.Length; i++)
            {
                string item = zdo.GetString("slot" + i);
                if (item == "") continue;
                int status = zdo.GetInt("slotstatus" + i);
                if (status == 2) continue; // burnt
                var conv = FindConversion(__instance, item);
                if (conv == null || conv.m_cookTime <= 0f) continue;
                float cooked = zdo.GetFloat("slot" + i);

                if (status == 0)
                {
                    float left = Mathf.Max(0f, conv.m_cookTime - cooked);
                    lines.Add($"{conv.m_from.m_itemData.m_shared.m_name}: ready in {Colored(left, cooked / conv.m_cookTime, active)}");
                }
                else if (__instance.m_canOvercookItems)
                {
                    float left = Mathf.Max(0f, conv.m_cookTime * 2f - cooked);
                    lines.Add($"{conv.m_to.m_itemData.m_shared.m_name}: burns in " + (active ? $"<color=orange>{FormatTime(left)}</color>" : Gray(FormatTime(left))));
                }
            }
            if (lines.Count == 0) return;
            string block = "(" + string.Join(")\n(", lines) + ")";
            if (!active) block += "\n" + Gray("(paused: no fire)");
            // GetHoverText localizes the result; the oven's switch text is localized by the switch.
            __result = InsertAfterTitle(__result, block);
        }

        [HarmonyPatch(typeof(Fermenter), nameof(Fermenter.GetHoverText))]
        [HarmonyPostfix]
        private static void Fermenter_Hover(Fermenter __instance, ref string __result)
        {
            if (!StationTimersPlugin.ShowTimers.Value) return;
            var zdo = Zdo(__instance);
            if (zdo == null || zdo.GetInt(ZDOVars.s_content) == 0) return;
            Scaling.Apply(__instance);

            long start = zdo.GetLong(ZDOVars.s_startTime, 0L);
            float dur = __instance.m_fermentationDuration;
            if (start == 0L || dur <= 0f) return;
            double elapsed = (ZNet.instance.GetTime() - new DateTime(start)).TotalSeconds;
            if (elapsed > dur) return; // ready; vanilla already says so

            bool active = FermenterHasRoof(__instance) && !FermenterExposed(__instance);
            float left = (float)(dur - elapsed);
            string line = "Ready in " + Colored(left, (float)(elapsed / dur), active);
            if (!active) line += Gray(" (paused)");
            __result = InsertAfterTitle(__result, "(" + line + ")");
        }

        [HarmonyPatch(typeof(Beehive), nameof(Beehive.GetHoverText))]
        [HarmonyPostfix]
        private static void Beehive_Hover(Beehive __instance, ref string __result)
        {
            if (!StationTimersPlugin.ShowTimers.Value) return;
            var zdo = Zdo(__instance);
            if (zdo == null || !PrivateArea.CheckAccess(__instance.transform.position, 0f, flash: false)) return;
            Scaling.Apply(__instance);
            if (zdo.GetInt(ZDOVars.s_level) >= __instance.m_maxHoney) return;

            bool active = CachedBool(__instance, () => BeehiveCheckBiome(__instance) && BeehiveHaveFreeSpace(__instance));
            string line;
            if (active)
            {
                float left = UnitTimeLeft(zdo, __instance.m_secPerUnit, out float progress);
                line = "Next " + __instance.m_honeyItem.m_itemData.m_shared.m_name + " in " + Colored(left, progress, true);
            }
            else
            {
                line = Gray("Not producing (wrong biome or too much cover)");
            }
            __result = InsertAfterTitle(__result, Localization.instance.Localize("(" + line + ")"));
        }

        [HarmonyPatch(typeof(SapCollector), nameof(SapCollector.GetHoverText))]
        [HarmonyPostfix]
        private static void Sap_Hover(SapCollector __instance, ref string __result)
        {
            if (!StationTimersPlugin.ShowTimers.Value) return;
            var zdo = Zdo(__instance);
            if (zdo == null) return;
            Scaling.Apply(__instance);
            var root = SapRoot(__instance);
            if (!root || zdo.GetInt(ZDOVars.s_level) >= __instance.m_maxLevel || !root.CanDrain(1f)) return;

            float left = UnitTimeLeft(zdo, __instance.m_secPerUnit, out float progress);
            string line = "Next " + __instance.m_spawnItem.m_itemData.m_shared.m_name + " in " + Colored(left, progress, true);
            __result = InsertAfterTitle(__result, Localization.instance.Localize("(" + line + ")"));
        }

        // ---- Helpers ----

        private static ZDO Zdo(Component c)
        {
            var nview = c.GetComponentInParent<ZNetView>();
            return nview && nview.IsValid() ? nview.GetZDO() : null;
        }

        // Beehive and sap extractor: progress is stored in s_product and only advanced by the owner
        // every few seconds, so add the time since its last update.
        private static float UnitTimeLeft(ZDO zdo, float secPerUnit, out float progress)
        {
            long last = zdo.GetLong(ZDOVars.s_lastTime, 0L);
            double since = last == 0L ? 0.0 : Math.Max(0.0, (ZNet.instance.GetTime() - new DateTime(last)).TotalSeconds);
            float done = zdo.GetFloat(ZDOVars.s_product) + (float)since;
            if (secPerUnit <= 0f) { progress = 1f; return 0f; }
            progress = Mathf.Clamp01(done / secPerUnit);
            return Mathf.Max(0f, secPerUnit - done);
        }

        private static CookingStation.ItemConversion FindConversion(CookingStation cs, string itemName)
        {
            foreach (var c in cs.m_conversion)
                if (c.m_from && c.m_to && (c.m_from.gameObject.name == itemName || c.m_to.gameObject.name == itemName))
                    return c;
            return null;
        }

        // Puts the timer right under the station name, above the key hints (whatever other mods appended).
        private static string InsertAfterTitle(string text, string block)
        {
            if (string.IsNullOrEmpty(text)) return block;
            int nl = text.IndexOf('\n');
            return nl < 0 ? text + "\n" + block : text.Substring(0, nl + 1) + block + text.Substring(nl);
        }

        // Hover text is rebuilt every frame; physics-based checks (fire, cover) are cached briefly.
        private class CachedFlag { public float Time = -100f; public bool Value; }
        private static readonly ConditionalWeakTable<Component, CachedFlag> Flags = new ConditionalWeakTable<Component, CachedFlag>();

        private static bool CachedBool(Component c, Func<bool> compute)
        {
            var f = Flags.GetOrCreateValue(c);
            if (Time.time - f.Time > 1f)
            {
                f.Value = compute();
                f.Time = Time.time;
            }
            return f.Value;
        }

        // Same look as PlantEverything's growth timers: red -> orange -> yellow -> green -> cyan.
        private static Gradient _gradient;
        private static Gradient Gradient
        {
            get
            {
                if (_gradient != null) return _gradient;
                _gradient = new Gradient();
                _gradient.SetKeys(new[]
                {
                    new GradientColorKey(Color.red, 0f),
                    new GradientColorKey(new Color(1f, 0.647f, 0f), 0.3f),
                    new GradientColorKey(Color.yellow, 0.6f),
                    new GradientColorKey(Color.green, 0.9f),
                    new GradientColorKey(Color.cyan, 1f),
                }, new GradientAlphaKey[0]);
                return _gradient;
            }
        }

        private static string Colored(float seconds, float progress, bool active)
        {
            if (!active) return Gray(FormatTime(seconds));
            string hex = ColorUtility.ToHtmlStringRGB(Gradient.Evaluate(Mathf.Clamp01(progress)));
            return $"<color=#{hex}>{FormatTime(seconds)}</color>";
        }

        private static string Gray(string s) => "<color=#A0A0A0>" + s + "</color>";

        private static string FormatTime(float seconds)
        {
            var t = TimeSpan.FromSeconds(Mathf.Max(0f, Mathf.Ceil(seconds)));
            if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h {t.Minutes:D2}m {t.Seconds:D2}s";
            if (t.Minutes > 0) return $"{t.Minutes:D2}m {t.Seconds:D2}s";
            return $"{t.Seconds:D2}s";
        }
    }
}
