using System;
using System.Collections.Generic;
using DrakiaXYZ.BigBrain.Brains;
using EFT;

namespace EuphoriaStylePhysics;

// 2026-11-10 (a tester, relayed by the user: knocked-down bots go on healing, one threw a grenade, and the healing shows as meds
// floating; "it will likely require a completely new type of bot mind that is able to be switched to and back"; user: "Build it
// now"): a bot's body is ours while it is knocked down, but its brain went on deciding: heal, throw, go somewhere. With BigBrain
// installed (SAIN needs it, so most people have it) the bot gets one more layer, above every other: active from the moment it is
// knocked down until it is handed back, except while it fights from EFT's own prone (there its AI is meant to aim, shoot and heal,
// with EFT's own animations). While the layer is active no other layer decides anything; its one action stands still. A heal or a
// throw already under way when it goes down is stopped once.
// Optional: without BigBrain nothing here is ever touched (Plugin only calls Register when its plugin is loaded).
internal static class DownedBrain
{
    internal static bool Registered;
    private static int _fails;
    internal static int Held, Stopped;

    // every brain the game has (BaseBrain.ShortName), found in its assembly; one that does not exist is simply never matched
    private static readonly List<string> Brains = new List<string>
    {
        "Assault", "PMC", "ExUsec", "PmcBot", "PmcBear", "PmcUsec", "CursAssault", "Marksman", "ArenaFighter", "Gifter", "Obdolbs",
        "BossBully", "FollowerBully", "Knight", "BigPipe", "BirdEye", "Tagilla", "TagillaFollower", "Killa", "Khorovod",
        "BossSanitar", "FollowerSanitar", "BossGluhar", "FollowerGluharAssault", "FollowerGluharProtect", "FollowerGluharScout",
        "BossKojaniy", "FollowerKojaniy", "SectantPriest", "SectantWarrior", "BossZryachiy", "Fl_Zraychiy",
        "BossBoar", "FlBoarCl", "FlBoarSt", "BossKolontay", "FlKlnAslt", "KolonSec", "BossPartisan", "InfectedFast", "Spirit",
    };

    internal static void Register()
    {
        if (Registered) return;
        BrainManager.AddCustomLayer(typeof(DownedLayer), Brains, 150);
        Registered = true;
        Plugin.Log.LogInfo($"[EuphoriaStylePhysics] downed brain layer added to {Brains.Count} brains (BigBrain found)");
    }

    // what it was in the middle of
    internal static void Quiet(BotOwner bot)
    {
        try
        {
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
            if (_fails++ == 0) Plugin.Log.LogWarning($"[EuphoriaStylePhysics] downed brain: could not stop what the bot was doing: {e.Message}");
        }
    }
}

internal class DownedLayer : CustomLayer
{
    public DownedLayer(BotOwner bot, int priority) : base(bot, priority) { }

    public override string GetName() => "ESP Downed";

    public override bool IsActive()
    {
        if (!Plugin.DownedBrainOn.Value || BotOwner == null) return false;
        return Knockdown.BrainHeld(BotOwner.GetPlayer);
    }

    public override Action GetNextAction() => new Action(typeof(DownedLogic), "knocked down");

    public override bool IsCurrentActionEnding() => false;

    public override void Start()
    {
        DownedBrain.Held++;
        DownedBrain.Quiet(BotOwner);
        if (Plugin.VerboseLog.Value) Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {BotOwner.Profile?.Nickname}: brain held while it is down");
    }
}

internal class DownedLogic : CustomLogic
{
    public DownedLogic(BotOwner bot) : base(bot) { }

    public override void Update(CustomLayer.ActionData data)
    {
        try { BotOwner.StopMove(); } catch (Exception) { }
    }
}
