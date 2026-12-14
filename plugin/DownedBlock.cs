using System;
using System.Collections.Generic;
using System.Reflection;
using EFT;
using HarmonyLib;

namespace EuphoriaStylePhysics;

// 2026-11-10 (user screenshot, a med kit floating over a knocked-down bot: "theyre also still healing while knocked down", on a build
// that already had the BigBrain layer): the layer stops the brain's layers from deciding, but a bot's healing is not decided there.
// EFT's own BotMedecine and SAIN's self-actions call BotFirstAid.ApplyToSelf (and the surgery kit, stims, grenades) from their own
// updates. So the calls themselves are refused while the bot's body is ours (Knockdown.BrainHeld: knocked down, not fighting from
// EFT's prone), and whatever it was using when it went down is put away. No BigBrain needed for this part.
internal static class DownedBlock
{
    private static readonly Dictionary<Type, FieldInfo> OwnerField = new Dictionary<Type, FieldInfo>();
    private static int _logged, _fails;
    internal static int Refused, Stopped;

    internal static void Install()
    {
        var h = new Harmony("amos.euphoriastylephysics.downed");
        var block = new HarmonyMethod(typeof(DownedBlock), nameof(Block));
        var blockBool = new HarmonyMethod(typeof(DownedBlock), nameof(BlockBool));
        int n = 0;
        n += Patch(h, typeof(BotFirstAid), "ApplyToSelf", block);
        n += Patch(h, typeof(BotFirstAid), "TryApplyToCurrentPart", block);
        n += Patch(h, typeof(BotSurgicalKit), "ApplyToCurrentPart", block);
        n += Patch(h, typeof(BotStimulators), "TryApply", block);
        n += Patch(h, typeof(BotStimulators), "StartApplyToTarget", block);
        n += Patch(h, typeof(BotGrenadeController), "DoThrow", blockBool);
        Patch(h, typeof(MovementContext), "TryJump", new HarmonyMethod(typeof(DownedBlock), nameof(BlockJump)));
        Plugin.Log.LogInfo($"[EuphoriaStylePhysics] knocked-down bots: {n} of 6 heal / stim / throw calls guarded");
    }

    private static int Patch(Harmony h, Type t, string name, HarmonyMethod prefix)
    {
        try
        {
            var m = AccessTools.Method(t, name);
            if (m == null) { Plugin.Log.LogWarning($"[EuphoriaStylePhysics] {t.Name}.{name} not found: not guarded while knocked down"); return 0; }
            h.Patch(m, prefix: prefix);
            return 1;
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning($"[EuphoriaStylePhysics] {t.Name}.{name} not guarded while knocked down: {e.Message}");
            return 0;
        }
    }

    private static BotOwner OwnerOf(object o)
    {
        if (o == null) return null;
        var t = o.GetType();
        if (!OwnerField.TryGetValue(t, out var f))
        {
            for (var b = t; b != null && f == null; b = b.BaseType)
                foreach (var x in b.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (x.FieldType == typeof(BotOwner)) { f = x; break; }
            OwnerField[t] = f;
        }
        return f?.GetValue(o) as BotOwner;
    }

    private static bool Held(object instance, string what)
    {
        try
        {
            if (!Plugin.DownedBrainOn.Value) return false;
            var owner = OwnerOf(instance);
            if (owner == null || !Knockdown.BrainHeld(owner.GetPlayer)) return false;
            Refused++;
            if (_logged++ < 12) Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {owner.Profile?.Nickname}: {what} refused, it is knocked down");
            return true;
        }
        catch (Exception e)
        {
            if (_fails++ == 0) Plugin.Log.LogWarning($"[EuphoriaStylePhysics] knocked-down guard failed: {e.Message}");
            return false;
        }
    }

    private static FieldInfo _mcPlayer;
    private static bool _mcLooked;
    internal static int JumpsRefused;

    // a bot that is down, or only just back on its feet, does not jump (Knockdown.NoJump)
    private static bool BlockJump(MovementContext __instance)
    {
        try
        {
            if (!_mcLooked)
            {
                _mcLooked = true;
                for (var t = typeof(MovementContext); t != null && _mcPlayer == null; t = t.BaseType)
                    foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        if (typeof(Player).IsAssignableFrom(f.FieldType)) { _mcPlayer = f; break; }
            }
            var p = _mcPlayer?.GetValue(__instance) as Player;
            if (p == null || p.IsYourPlayer || !Knockdown.NoJump(p)) return true;
            if (JumpsRefused++ < 8) Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {Plugin.Clock} {p.Profile?.Nickname}: a jump refused, it is only just back on its feet (or down)");
            return false;
        }
        catch (Exception) { return true; }
    }

    private static bool Block(object __instance, MethodBase __originalMethod) => !Held(__instance, __originalMethod.DeclaringType.Name + "." + __originalMethod.Name);

    private static bool BlockBool(object __instance, MethodBase __originalMethod, ref bool __result)
    {
        if (!Held(__instance, __originalMethod.DeclaringType.Name + "." + __originalMethod.Name)) return true;
        __result = false;
        return false;
    }

    // going down: whatever it had in its hands to use is put away
    internal static void StopNow(Player p)
    {
        try
        {
            if (!Plugin.DownedBrainOn.Value) return;
            var bot = p?.AIData?.BotOwner;
            if (bot == null) return;
            var med = bot.Medecine;
            if (med != null && med.Using && med.FirstAid != null)
            {
                med.FirstAid.StopUse();
                Stopped++;
                Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {bot.Profile?.Nickname}: knocked down while healing, the heal is stopped");
            }
            var gr = bot.WeaponManager?.Grenades;
            if (gr != null && gr.ThrowindNow)
            {
                gr.EndAll();
                Stopped++;
                Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {bot.Profile?.Nickname}: knocked down while throwing, the throw is stopped");
            }
        }
        catch (Exception e)
        {
            if (_fails++ == 0) Plugin.Log.LogWarning($"[EuphoriaStylePhysics] could not stop what a knocked-down bot was doing: {e.Message}");
        }
    }
}
