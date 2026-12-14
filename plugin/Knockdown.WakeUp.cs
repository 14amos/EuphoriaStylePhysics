using System;
using System.Collections.Generic;
using EFT;
using UnityEngine;

namespace EuphoriaStylePhysics;

// 2026-12-13 (user: bots "become vegetables when they get back up"): what a bot was doing with its hands when it went down can be left
// marked as still going on. Read from EFT and SAIN: BotReload.Reloading is only cleared by the reload's own callback. While it is set, SAIN
// does not aim, shoot, or start another reload, and after 8 s it stops looking at it without clearing it, so a reload that never reports
// back leaves the bot standing there for good. Medicine and grenades have the same kind of mark. New reloads are refused while down
// (BlocksReload), but one already running when the bot is hit is not. For a while after the hand-back, a mark that nothing in the bot's
// hands backs up any more is cleared. A reload, heal or throw that is really going on is left alone.
// Likely, not proven in a raid: the log says what was cleared, and what a bot that still does nothing is stuck on.
internal static partial class Knockdown
{
    private sealed class Wake
    {
        public Player P;
        public string Name;
        public float At;
        public Vector3 Pos;
        public float Reload = -1f, Meds = -1f, Throw = -1f, Hands = -1f;   // since when each has been stale (-1: it is not)
    }
    private static readonly List<Wake> Waking = new List<Wake>();
    private static float _nextWake;
    private static int _wakeFails;
    private const float WakeFor = 12f, StaleReload = 1.5f, StaleHands = 3f;   // changing what is in the hands takes a second or two

    private static void WakeUp(Player p)
    {
        for (int i = Waking.Count - 1; i >= 0; i--) if (Waking[i].P == p) Waking.RemoveAt(i);
        Waking.Add(new Wake { P = p, Name = p.Profile?.Nickname, At = Time.time, Pos = p.Position });
    }

    private static void StepWakeUp()
    {
        if (Waking.Count == 0 || Time.time < _nextWake) return;
        _nextWake = Time.time + 0.25f;
        for (int i = Waking.Count - 1; i >= 0; i--)
        {
            var w = Waking[i];
            // gone, dead, or knocked down again (it is added again when it is back up)
            if (w.P == null || w.P.HealthController == null || !w.P.HealthController.IsAlive || States.ContainsKey(w.P)) { Waking.RemoveAt(i); continue; }
            try
            {
                var bot = w.P.AIData?.BotOwner;
                if (bot == null) { Waking.RemoveAt(i); continue; }
                ClearStale(w, bot);
                if (Time.time - w.At < WakeFor) continue;
                Waking.RemoveAt(i);
                if (Vector3.Distance(w.P.Position, w.Pos) < 0.3f)
                    Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {w.Name}: has not moved in the {WakeFor:F0} s since it got up: {Doing(w.P, bot)}");
            }
            catch (Exception e)
            {
                Waking.RemoveAt(i);
                if (_wakeFails++ < 3) Plugin.Log.LogWarning($"[EuphoriaStylePhysics] {w.Name}: check after getting up failed: {e.Message}");
            }
        }
    }

    // true once "stale" has held for "over" seconds without a break
    private static bool Held(bool stale, ref float since, float over)
    {
        if (!stale) { since = -1f; return false; }
        if (since < 0f) since = Time.time;
        if (Time.time - since < over) return false;
        since = -1f;
        return true;
    }

    private static void ClearStale(Wake w, BotOwner bot)
    {
        var hands = w.P.HandsController;
        var wm = bot.WeaponManager;
        var med = bot.Medecine;
        var gr = wm?.Grenades;

        bool reloadRuns = hands is Player.FirearmController fc && fc.IsInReloadOperation();
        if (Held(wm?.Reload != null && wm.Reload.Reloading && !reloadRuns, ref w.Reload, StaleReload))
        {
            wm.Reload.Reloading = false;
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {w.Name}: was still marked as reloading after the knockdown with no reload going on, cleared");
        }

        bool medsMarked = med != null && (med.Using || med.FirstAid?.Using == true || med.SurgicalKit?.Using == true || med.Stimulators?.Using == true);
        bool medsHeld = hands is Player.MedsController;
        if (Held(medsMarked && !medsHeld, ref w.Meds, StaleHands))
        {
            if (med.SurgicalKit != null) med.SurgicalKit.Using = false;
            if (med.Stimulators != null) med.Stimulators.Using = false;
            med.FirstAid?.StopUse();
            med.Using = false;
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {w.Name}: was still marked as healing after the knockdown with nothing in use, cleared");
        }

        bool throwMarked = gr != null && gr.ThrowindNow;
        bool throwHeld = hands is IGrenadeController;
        if (Held(throwMarked && !throwHeld, ref w.Throw, StaleHands))
        {
            gr.EndAll();
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {w.Name}: was still marked as throwing after the knockdown with no grenade in hand, cleared");
        }

        // the other way round: the heal or throw was stopped, but what it used is still in the hands
        if (Held(medsHeld && !medsMarked || throwHeld && !throwMarked, ref w.Hands, StaleHands) && wm?.Selector != null)
        {
            wm.Selector.TakePrevWeapon();
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {w.Name}: still held a {(medsHeld ? "med" : "grenade")} it was not using after the knockdown, takes its gun again");
        }
    }

    private static string Doing(Player p, BotOwner bot)
    {
        var wm = bot.WeaponManager;
        var med = bot.Medecine;
        return $"layer {bot.Brain?.ActiveLayerName()}, doing {bot.Brain?.Agent?.LastResult().Action} ({bot.Brain?.GetActiveNodeReason()}), bot {bot.BotState}, " +
               $"stand-by {bot.StandBy?.StandByType}, enemy {(bot.Memory?.GoalEnemy != null ? "yes" : "no")}, mover paused {bot.Mover?.Pause}, " +
               $"hands {p.HandsController?.GetType().Name}, reloading {wm?.Reload?.Reloading}, healing {med?.Using}, throwing {wm?.Grenades?.ThrowindNow}, " +
               $"changing weapon {wm?.Selector?.IsChanging}, state {p.MovementContext?.CurrentState?.Name}";
    }
}
