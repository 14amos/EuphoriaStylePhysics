using BepInEx.Bootstrap;
using BepInEx.Configuration;

namespace EuphoriaStylePhysics
{
    // 2026-11-11 (player report via the user: a corpse's arms and legs stretched into long strands, with Rupture 1.2.2 installed;
    // log: Rupture "External PhysX ... phase=joint publication" and our "the body was flying apart" on the same death, at 12 FPS).
    // Rupture's "Localized Ragdoll Physics" (on by default) makes the corpse's real rigidbodies kinematic, simulates a shadow copy
    // in its own PhysX scene and writes that pose back onto the bones every frame. Our dying motion, CorpseWake, the walk push and
    // the joint guard move those same bones, so the two poses pulled the skinned mesh apart (worst when a frame hitches).
    // While Rupture owns corpses, every corpse counts as leased (CorpseLeases.IsLeased): we leave bodies to Rupture entirely,
    // including the dropped weapon. Live-bot features (flinch, stagger, knockdown) are unaffected.
    internal static class RuptureCompat
    {
        internal const string Guid = "com.rootdarkarchon.rupture";
        private static bool _present;
        private static ConfigEntry<bool> _ruptureLocalized;   // Rupture: "Ragdolls | Performance" / "Localized Ragdoll Physics"
        private static ConfigEntry<bool> _leaveToRupture;     // ours

        /// <summary>True while Rupture simulates corpse ragdolls itself: we must not touch corpse bodies.</summary>
        internal static bool OwnsCorpses =>
            _present && (_leaveToRupture == null || _leaveToRupture.Value) && (_ruptureLocalized == null || _ruptureLocalized.Value);

        internal static void Install(ConfigFile ours)
        {
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info.Instance == null) return;
            _present = true;
            // 2026-12-15 (user: "i want our ragdolls to still happen if rupture is installed"; 0.21.1 had no Rupture check): off by default
            _leaveToRupture = ours.Bind("Compatibility", "Leave corpses to Rupture", false,
                "Off: our dying motion and corpse physics run with Rupture installed too. With Rupture's \"Localized Ragdoll Physics\" on, " +
                "both mods move the same corpse and its limbs can stretch apart; if you see that, turn this on (Rupture then handles corpses).");
            try { info.Instance.Config.TryGetEntry("Ragdolls | Performance", "Localized Ragdoll Physics", out _ruptureLocalized); }
            catch { _ruptureLocalized = null; }   // other Rupture version: assume it owns corpses (the safe side)
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] Rupture {info.Metadata.Version} found: " + (OwnsCorpses
                ? "it simulates corpses itself, so we leave corpses to it (no dying motion, corpse wake, walk push or weapon drop on bodies); flinch, stagger and knockdown stay on"
                : "its localized ragdoll physics is off (or \"Leave corpses to Rupture\" is off): our corpse physics stays on") +
                (_ruptureLocalized == null ? " [Rupture setting not found, assumed on]" : ""));
        }
    }
}
