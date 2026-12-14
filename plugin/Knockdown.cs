using System;
using System.Collections.Generic;
using EFT;
using EFT.AssetsManager;
using EFT.Ballistics;
using UnityEngine;

namespace EuphoriaStylePhysics;

// 0.9.0 physics knockdown (user: "physics only"; local raids first, the headless host later). A living bot hit hard goes
// down on its own ragdoll and gets back up:
// - every living player already carries its ragdoll: EFT creates the RigidbodySpawner bodies (which are its hit colliders)
//   and their CharacterJoints at spawn and keeps the bodies kinematic (PlayerPoolObject.CreateRigidbodiesForRagdoll);
//   a knockdown makes them dynamic and drives them with the dying muscles (DeathMotion in knockdown mode: stumble, arms
//   out, fall, lie hurt), so rounds still hit the body where it lies;
// - nothing else may move the bones meanwhile: CustomAnimationsAreProcessing (EFT's own switch, used by the hideout gym)
//   skips VisualPass (IK, procedural aim), and our prefixes skip Player.BodyUpdate (body animator) and MovementUpdate;
// - the bot cannot fire: a prefix on FirearmController.SetTriggerPressed (the call vanilla bots and SAIN both end in);
// - 0.9.3 (user: "knocked down, then floated back up to his floating gun", and a scav that would not shoot after it):
//   the weapon code is left running (pausing ArmsUpdate/ArmsLateUpdate dropped its animation events and could leave the
//   gun unable to fire), the gun follows the right hand while down, and the bot gets up through EFT's own prone: the body
//   holds where it lies while EFT goes prone, blends into the prone pose on the ground, then stands up with EFT's own
//   stand-up animation. Where prone is refused (no room), the old blend from lying to standing is used.
// Only where the bot's AI runs (it has a BotOwner).
internal static partial class Knockdown
{
    private enum Phase { Down, ToProne, Standing, Blend, Downed, Clip }   // Clip: 2026-11-06 get-up clip (Knockdown.GetUpClip.cs)

    private sealed class State
    {
        public Player Player;
        public Phase Phase;
        public DeathMotion Motion;
        public readonly List<Rigidbody> Bodies = new List<Rigidbody>();
        public readonly List<(GameObject go, int layer)> Layers = new List<(GameObject, int)>();
        public readonly List<Collider> Ignored = new List<Collider>();
        public readonly List<Collider> Volumes = new List<Collider>();   // world shapes this body was found inside (see InsideVolumes)
        public float VolumesAt;
        public Collider[] AllCols;   // every collider under the player, for the shapes it must not collide with
        public bool CapLogged, CapWasOn, CapOffLogged;
        public Collider Capsule;
        public bool CapsuleOff, CapsuleSolid;
        public CharacterController Cc;
        public CapsuleCollider Cap;   // 2026-11-10: what bots really have (log: "EFT gives CapsuleCollider on Bot1")   // 2026-11-10: Unity's own capsule, however EFT wraps it
        public Vector3 CapsuleCenter;   // 2026-11-10: where the capsule sits on the root when nothing of ours has moved it   // 2026-11-10: see where Capsule is read
        public bool PrevCustom, AnimatorWasOn, AnimatorTouched;
        public float DownAt, T, BlendFrom, BlendDur;
        // 0.9.5 (user: "just 1 or 2 misfires is fine"): a reflex pull as it goes down, then the trigger is let go
        public float MisfireUntil;
        public bool Released;
        public bool StandAsked;
        public bool Supported;          // our bodies registered with EFT's physics (only ours: a corpse registers its own)
        public bool WorldOn;            // holds a share of the hit-layer/world collision switch
        // 0.13.0 (user: a badly hurt leg -> stays down and fires back): lies in EFT's prone and fights a while
        public bool StayDown;
        public float DownedUntil;
        public bool SpeedTouched;
        public bool Sits;               // 0.14.0: sits up and fights instead of getting up at once
        public bool Remote;             // 0.15.0: a client's copy of a bot the host knocked down (visual only)
        public int OwnColliders;
        public float NextBurst, TriggerUntil;
        public bool TriggerHeld;
        public int Bursts;
        public float NextVoice;
        // the gun, kept in the right hand while down (EFT places it in VisualPass, which is off then)
        public Transform Weapon, Palm;
        public Vector3 WeaponOffPos;
        public Quaternion WeaponOffRot;
        public Quaternion AimFix = Quaternion.identity;   // weapon root rotation relative to where its muzzle points
        public Vector3 WeaponLayPos;
        public Quaternion WeaponLayRot;
        // the pose it lay in, for the blend back
        public Transform[] Bones;
        public Quaternion[] LayRot;
        public Vector3 LayPelvis;
        public Quaternion[] AnimRot;
        // 0.16.0 (user: "they just kinda warp there"): where the root was put to get up, to log how far the AI moved it after
        public Vector3 UpRoot;
        public float HeldBack;   // 0.21.2: how far the AI tried to move it while getting up (HoldRoot)
        public int HeldN;
        public bool Paused;
        public int Refused;   // AI trigger presses blocked while down
        public int ReloadsRefused;
        public int HoldLogs;  // 2026-11-08 (user: "they sit like this and are unable to shoot"; log: 3 sitting, 0 bursts): why it holds fire
        // 2026-11-10: how the gun's root sat on its parent before we moved it (see SettleWeapon)
        // 2026-11-10 (log: "held back 5-66 times" in a 0.45 s blend): the hold is for a body still on the ground while EFT goes prone. A
        // bot that stood up or never fell is on its feet: teleporting it back every frame its AI moved was the "freak out".
        public bool NoHold;
        public Vector3 WeaponLocalPos;
        public Quaternion WeaponLocalRot;
        public bool WeaponLocalSet;
        public Vector3 WeaponGrip;   // 2026-11-08: where the right hand holds the gun, in the gun's own frame
        public List<Collider> Own;   // 2026-11-08: its own colliders, set not to collide with each other while down
        public GetUpClip Up;   // 2026-11-06: the get-up clip it plays (Phase.Clip)
        public IPlayer Shooter;   // 2026-11-08: who knocked it down, if the AI has no enemy of its own to shoot at
        public bool Aiming;       // 2026-11-08: lying in EFT's prone with a target: DownedFire turns it, not the AI's steering
        public float NextSpread;
        public Vector2 Spread;
    }

    // 0.13.0 (user: get up more smoothly): EFT's prone transition is sped up, the blend into it is longer
    private const float ProneWaitMax = 1.6f, ProneBlend = 1.1f, StandWaitMax = 2.5f, ProneTransitionBoost = 3f;

    private static readonly Dictionary<Player, State> States = new Dictionary<Player, State>();
    // 2026-11-10 (user: "can it track damage overtime? like 3 bullets that add up to 80 damage would then trigger the knockdown?
    // instead of counting each bullet?"): every hit of the last "Damage adds up over" seconds, with its time. It was one sum that
    // started over 0.4 s after its first hit, so only a burst or a shotgun ever added up.
    private static readonly Dictionary<Player, List<(float at, float dmg, float raw)>> Impact = new Dictionary<Player, List<(float, float, float)>>();
    // the hardest single round of the hits that added up to the knockdown being started right now (0 outside of that): what
    // "Light hit: quick stumble under" goes by, or the last small round of a sum would make every such knockdown a quick stumble
    internal static float StartPeak;
    private static readonly Dictionary<Player, float> Peak = new Dictionary<Player, float>();
    private static readonly Dictionary<Player, float> LastDown = new Dictionary<Player, float>();
    private static readonly List<(Player p, DamageInfo info, EBodyPart part)> Pending = new List<(Player, DamageInfo, EBodyPart)>();
    private static readonly List<Player> Drop = new List<Player>();
    private static System.Random _rnd = new System.Random();
    private static int _count, _errors;
    private static bool _loggedLayers;
    // 0.14.1 (user: could not shoot them while down): the colliders keep EFT's hit layer (moving them to Deadbody may have kept
    // rounds from counting); instead the hit layer is made to collide with the world while any knockdown is on, then restored
    private static int _worldUsers;
    private static readonly List<(int a, int b)> _worldPairs = new List<(int, int)>();

    internal static bool IsFrozen(Player p) => p != null && States.TryGetValue(p, out var s) && s.Phase == Phase.Down;
    // a time between min and max; 4. Knockdowns / Variety 0 = always the middle, 1 = anywhere (0.20.0)
    private static float Spread(float min, float max)
    {
        float mid = 0.5f * (min + max), half = 0.5f * (max - min) * Mathf.Clamp01(Plugin.KnockdownVariety.Value);
        return mid + ((float)_rnd.NextDouble() * 2f - 1f) * half;
    }

    internal static bool IsActive(Player p) => p != null && States.ContainsKey(p);
    // 2026-11-10 (the user's clip, pulled by the log's times at 8 frames a second: a bot gets to its feet, stands for a third of a
    // second, then leaps a metre into the air with its knees tucked and lands running; "they seem to jump alot when they get back
    // up"): that is a real jump, asked for by its AI (SAIN's rush at an enemy jumps while it sprints), the instant it has its body
    // back. A bot that is down, or has been on its feet for under 3 s, does not jump.
    private static readonly Dictionary<Player, float> UpAt = new Dictionary<Player, float>();
    internal static bool NoJump(Player p) => p != null && (States.ContainsKey(p) || UpAt.TryGetValue(p, out float t) && Time.time - t < 3f);
    // 2026-11-10: its brain is held (DownedBrain.cs): ours, and not fighting from EFT's own prone
    internal static bool BrainHeld(Player p) => p != null && States.TryGetValue(p, out var s) && !s.Remote && s.Phase != Phase.Downed;
    internal static int Count => States.Count;
    internal static string PhaseOf(Player p) => p != null && States.TryGetValue(p, out var s) ? s.Phase.ToString() : "-";

    // Firing is blocked from the knockdown until it is fully up, except a short reflex window right after it goes down
    // ("Misfire chance": one or two rounds where the falling gun points).
    // 0.16.0 (user: they "continue to shoot at me while their head is buried in the ground"): sitting no longer lets the AI's
    // own trigger through (it fired wherever the slumped gun pointed); only SitFire's aimed bursts pass (OwnPress).
    internal static bool OwnPress;
    // 2026-11-15 (user: "floating guns while knocked down and they reload"): the bot's weapon code keeps running while it is down, so one
    // whose magazine ran dry reloaded on the ground, with the reload animation on arms that are a ragdoll. Refused until it is handed
    // back. Not for a bot that fights from EFT's own prone (BrainHeld): it has its own arms and has to be able to reload there.
    internal static bool BlocksReload(Player p)
    {
        if (p == null || States.Count == 0 || !Plugin.DownedBrainOn.Value || !BrainHeld(p) || !States.TryGetValue(p, out var s)) return false;
        if (++s.ReloadsRefused == 1 || Plugin.VerboseLog.Value)
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {p.Profile?.Nickname}: reload held off while down ({s.Phase})");
        return true;
    }

    internal static bool BlocksFire(Player p)
    {
        if (p == null || OwnPress || !States.TryGetValue(p, out var s) || s.Phase == Phase.Downed || Time.time < s.MisfireUntil) return false;
        if (++s.Refused == 1 || Plugin.VerboseLog.Value)
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {p.Profile?.Nickname}: AI trigger blocked while down ({s.Phase}{(s.Motion != null && s.Motion.Sitting ? ", sitting" : "")})");
        return true;
    }

    // 0.16.0: between lying and EFT's prone the AI may not turn or crawl the bot (its pose would slide away from the body)
    internal static bool HoldsStill(Player p) => p != null && Plugin.KnockdownHoldStill.Value && States.TryGetValue(p, out var s) && !s.Remote &&
                                                 (s.Phase == Phase.ToProne || s.Phase == Phase.Blend || s.Phase == Phase.Standing || s.Phase == Phase.Clip || s.Aiming);

    // 2026-11-08 (user: "when you get close to them their legs disappear", "they come back when i step away", screenshot of a corpse): a
    // skinned mesh is drawn or skipped by a box made for the standing pose around its root bone. On a ragdoll that box can be somewhere
    // the body is not; close up it leaves the view and the legs go with it. The box is now wide enough to hold a body in any pose. No cost
    // per frame (updateWhenOffscreen would redo the bones of every corpse every frame).
    private static int _widened;
    internal static void WideBounds(Transform root)
    {
        if (root == null) return;
        try
        {
            int n = 0;
            foreach (var sk in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (sk == null) continue;
                sk.localBounds = new Bounds(Vector3.zero, Vector3.one * 8f);
                n++;
            }
            if (_widened++ < 3) Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {root.name}: drawing box of {n} meshes widened");
        }
        catch (Exception e) { Plugin.Log.LogWarning($"[EuphoriaStylePhysics] drawing box not widened: {e.Message}"); }
    }

    internal static bool KeepsProne(Player p) => p != null && States.TryGetValue(p, out var s) && !s.Remote && s.StayDown && (s.Phase == Phase.ToProne || s.Phase == Phase.Downed);

    // ---------------------------------------------------------------- trigger

    // how steady a bot is on its feet when it is hit: what a hit has to beat is "Hit strength to go down" times this
    private static float Steady(Player p)
    {
        float k = 1f;
        try
        {
            var mc = p.MovementContext;
            if (mc != null)
            {
                if (mc.IsInPronePose) return 99f;                 // nothing to knock down
                if (mc.PoseLevel < 0.5f) k *= 1.25f;               // crouched: low and braced
                if (p.Velocity.magnitude > 2.5f) k *= 0.8f;        // at a run: easier off its feet
            }
            var h = p.HealthController?.GetBodyPartHealth(EBodyPart.Common);
            if (h.HasValue && h.Value.Maximum > 0f && h.Value.Current / h.Value.Maximum < 0.5f) k *= 0.85f;   // already hurt
        }
        catch { /* a player half torn down */ }
        return k;
    }

    internal static void OnHit(Player player, DamageInfo shot, EBodyPart part)
    {
        if (!Plugin.KnockdownEnabled.Value || _errors > 20) return;
        if (player == null || player.IsYourPlayer || !player.IsAI || player.AIData?.BotOwner == null || IsActive(player)) return;
        if (player.HealthController == null || !player.HealthController.IsAlive) return;
        float now = Time.time;
        if (LastDown.TryGetValue(player, out float last) && now - last < Plugin.KnockdownCooldown.Value) return;
        // hits add up over the last "Damage adds up over" seconds; a leg hit counts half again
        float window = Mathf.Max(0.1f, Plugin.KnockdownAddUp.Value);
        if (!Impact.TryGetValue(player, out var hits)) { if (Impact.Count > 128) Impact.Clear(); Impact[player] = hits = new List<(float, float, float)>(); }
        hits.RemoveAll(h => now - h.at > window);
        hits.Add((now, Mathf.Max(shot.Damage, 8f) * (part is EBodyPart.LeftLeg or EBodyPart.RightLeg ? 1.5f : 1f), shot.Damage));
        float add = 0f, peak = 0f;
        foreach (var h in hits) { add += h.dmg; peak = Mathf.Max(peak, h.raw); }
        // 2026-11-10: under the v2 preset the hit has to beat how steady the bot is, and then there is no roll (DeathMotion.Cause.cs)
        if (add < Plugin.KnockdownImpact.Value * (Plugin.CauseOn ? Steady(player) * Plugin.Toughness.Value : 1f)) return;
        Impact.Remove(player);
        Prune(LastDown);
        LastDown[player] = now;   // a failed roll also waits for the cooldown, or every next round would roll again
        if (!Plugin.CauseOn && _rnd.NextDouble() >= Plugin.KnockdownChance.Value) return;
        Prune(Peak);
        Peak[player] = peak;
        if (hits.Count > 1) Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {Plugin.Clock} {player.Profile?.Nickname}: knockdown from {hits.Count} hits that added up to {add:F0} within {now - hits[0].at:F1} s (hardest {peak:F0})");
        // start next frame: the hit may still kill it this frame (then the corpse takes over)
        Pending.Add((player, shot, part));
    }

    // 2026-11-10 (user: "grab onto them and push them down too"): a dying body that has hold of this bot drags it down. Bots only, alive,
    // not already down; no cooldown and no roll here (the one that pulls rolled). Starts next frame, as a hit does.
    internal static bool PullDown(Player player, Vector3 at, Vector3 dir)
    {
        if (!Plugin.KnockdownEnabled.Value || _errors > 20) return false;
        if (player == null || player.IsYourPlayer || !player.IsAI || player.AIData?.BotOwner == null || IsActive(player)) return false;
        if (player.HealthController == null || !player.HealthController.IsAlive) return false;
        Prune(LastDown);
        LastDown[player] = Time.time;
        Pending.Add((player, new DamageInfo { DamageType = EDamageType.Blunt, Damage = 30f, HitPoint = at, Direction = dir }, EBodyPart.Chest));
        return true;
    }

    // 0.10.0: an explosion close to a bot that survives it can knock it down (closeness 1 at the blast .. 0 at the edge).
    internal static bool OnBlast(Player player, Vector3 at, float closeness)
    {
        if (!Plugin.KnockdownEnabled.Value || !Plugin.BlastKnockdown.Value || _errors > 20) return false;
        if (player == null || player.IsYourPlayer || !player.IsAI || player.AIData?.BotOwner == null || IsActive(player)) return false;
        // 0.17.5: "inner half of the blast reach", as described (was a quarter)
        if (player.HealthController == null || !player.HealthController.IsAlive || closeness < 0.5f) return false;
        float now = Time.time;
        if (LastDown.TryGetValue(player, out float last) && now - last < Plugin.KnockdownCooldown.Value) return false;
        Prune(LastDown);
        LastDown[player] = now;   // 0.17.5: a failed roll waits for the cooldown too, as hits do
        if (!Plugin.CauseOn && _rnd.NextDouble() >= Plugin.BlastKnockdownChance.Value) return false;   // v2: inside the inner half of a blast it goes down
        Vector3 away = player.Position - at;
        away.y = 0f;
        if (away.sqrMagnitude < 1e-4f) away = player.Transform.rotation * Vector3.back;
        var info = new DamageInfo
        {
            DamageType = EDamageType.Explosion,
            Damage = 60f * closeness,
            HitPoint = player.Position + Vector3.up * 1.2f,
            Direction = (away.normalized + Vector3.up * 0.3f).normalized
        };
        Pending.Add((player, info, EBodyPart.Chest));
        return true;
    }

    // Plugin.Update: start pending knockdowns, walk the getting-up phases.
    internal static void Tick()
    {
        // first: below, nothing runs while no bot is down, and the last one to get up was only looked at when the next one went down
        // (raid logs: "3 s after getting up" lines up to two minutes late)
        WatchAfterUp();
        StepWakeUp();
        if (Pending.Count > 0)
        {
            var list = Pending.ToArray();
            Pending.Clear();
            foreach (var (p, info, part) in list)
            {
                StartPeak = p != null && Peak.TryGetValue(p, out float pk) ? pk : 0f;
                if (p != null) Peak.Remove(p);
                try { Start(p, info, part); }
                catch (Exception e) { Fail(p, e); }
                StartPeak = 0f;
            }
        }
        if (States.Count == 0) return;
        Drop.Clear();
        foreach (var kv in States)
        {
            var s = kv.Value;
            if (kv.Key == null || s.Player == null) { Drop.Add(kv.Key); continue; }
            if (s.Phase == Phase.Down && s.Sits && !s.Remote) SitFire(s);
            if (s.Phase == Phase.Downed && !s.Remote)
            {
                try { DownedFire(s); }
                catch (Exception e) { s.Aiming = false; if (s.HoldLogs++ < 6) Plugin.Log.LogWarning($"[EuphoriaStylePhysics] {s.Player.Profile?.Nickname}: firing from prone failed: {e.Message}"); }
            }
            if (s.Phase == Phase.Down && Time.time >= s.NextVoice)
            {
                s.NextVoice = Time.time + 2.5f + (float)_rnd.NextDouble() * 1.5f;
                Say(s.Player, EPhraseTrigger.OnAgony);
            }
            if (!s.Released && !s.Remote && Time.time >= s.MisfireUntil)
            {
                // let the trigger go: a held trigger (full auto) would keep firing without a new press
                s.Released = true;
                try { (s.Player.HandsController as Player.FirearmController)?.SetTriggerPressed(false); }
                catch (Exception e) { Plugin.Log.LogWarning($"[EuphoriaStylePhysics] trigger release failed: {e.Message}"); }
                if (s.MisfireUntil > 0f) Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {s.Player.Profile?.Nickname}: misfire window over, trigger released");
            }
            try { StepGetUp(s, Time.deltaTime); }
            catch (Exception e) { Drop.Add(kv.Key); Plugin.Log.LogError($"[EuphoriaStylePhysics] getting up failed: {e}"); }
        }
        foreach (var p in Drop)
            if (States.TryGetValue(p, out var s) && (s.Phase == Phase.Standing || s.Phase == Phase.Blend || s.Phase == Phase.Clip || s.Player == null))
            {
                States.Remove(p);
                Resume(s);
                if (s.Player != null) SettleWeapon(s);
                // 2026-11-10 (raid log 10:27: one bot knocked down six times in a raid, hit again within seconds of standing up, until the user
                // switched knockdowns off): the cooldown ran from going DOWN, so after 8-10 s on the ground it was already over. It now runs
                // from being back on its feet.
                if (s.Player != null) LastDown[s.Player] = Time.time;
                if (s.Player != null) UpAt[s.Player] = Time.time;   // 2026-11-10: no jumping for a moment after (see NoJump)
                if (s.Player != null && !s.Remote)
                {
                    ResyncMover(s.Player);
                    WakeUp(s.Player);
                    Watch.Add(new AfterUp { P = s.Player, Name = s.Player.Profile?.Nickname, At = Time.time, Pos = s.Player.Position, Rot = s.Player.Rotation });
                }
                if (s.Player == null) Abandon(s);   // despawned mid-knockdown: undo the world switch and the rest
                if (p != null && s.Player != null) Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {Plugin.Clock} {p.Profile?.Nickname} is back on its feet ({Time.time - s.DownAt:F1} s after going down, " +
                                                                      $"root moved {(s.UpRoot != Vector3.zero ? Vector3.Distance(s.UpRoot, p.Position) : 0f):F2} m while getting up" +
                                                                      $"{(s.HeldN > 0 ? $", held back {s.HeldN} times, {s.HeldBack:F1} m in all" : "")})");
            }
            else { if (States.TryGetValue(p, out var d)) { Resume(d); Abandon(d); } States.Remove(p); }
    }

    // 0.17.5: a knockdown dropped without its normal end (the bot despawned, the raid ended, getting up threw) only resumed the AI:
    // the global world-collision switch stayed on for the rest of the session, our physics registrations and the 3x transition
    // speed stayed, and a held trigger kept firing. Everything it changed is undone here; a body that is a corpse now keeps the
    // corpse's colliders (as OnDeath).
    private static void Abandon(State s)
    {
        try
        {
            WorldOff(s);   // first: the global switch must come back even if a destroyed body throws below
            if (s.Motion != null) s.Motion.Abort();
            ReleaseTrigger(s);
            Unsupport(s);
            bool alive = s.Player != null && s.Player.HealthController != null && s.Player.HealthController.IsAlive;
            if (alive)
            {
                RestoreSpeed(s, s.Player.MovementContext);
                Restore(s);
            }
        }
        catch (Exception e) { Plugin.Log.LogWarning($"[EuphoriaStylePhysics] knockdown clean-up after a drop failed: {e.Message}"); }
    }

    // the sitting gun's trigger, if it holds it (0.17.5: a motion ending early left it held; the paused brain never lets go)
    private static void ReleaseTrigger(State s)
    {
        if (!s.TriggerHeld) return;
        s.TriggerHeld = false;
        try { (s.Player?.HandsController as Player.FirearmController)?.SetTriggerPressed(false); }
        catch (Exception e) { Plugin.Log.LogWarning($"[EuphoriaStylePhysics] trigger release failed: {e.Message}"); }
    }

    // drops entries for bots that no longer exist, once the map grows (0.17.5: per-bot maps kept dead bots' whole profiles alive
    // for the session)
    internal static void Prune<T>(Dictionary<Player, T> map)
    {
        if (map.Count < 64) return;
        PruneKeys.Clear();
        foreach (var k in map.Keys) if (k == null || k.HealthController == null || !k.HealthController.IsAlive) PruneKeys.Add(k);
        foreach (var k in PruneKeys) map.Remove(k);
    }
    private static readonly List<Player> PruneKeys = new List<Player>();

    // the AI keeps its path while down; without a pause it walks (or crawls) off along it, and the body glides with it
    private static void PauseMover(State s, float seconds)
    {
        if (s.Remote || !Plugin.KnockdownHoldStill.Value) return;
        try
        {
            var mover = s.Player?.AIData?.BotOwner?.Mover;
            if (mover == null) return;
            mover.Stop();
            mover.MovementPause(seconds, false);
            s.Paused = true;
        }
        catch (Exception e) { Plugin.Log.LogWarning($"[EuphoriaStylePhysics] bot movement not paused: {e.Message}"); }
    }

    // 2026-11-10 (user: "when they get back up i think their movement or aim breaks maybe both"): the root is teleported to where the
    // body lay with Player.Teleport, which tells EFT's bot mover nothing: it went on steering from the spot the bot was hit at
    // (BotMover._positionOnWay and its last nav-mesh points), up to metres away after a long knockdown. EFT's own BotMover.Teleport sets
    // these, and SAIN sets the same ones when it hands a bot back to EFT's layers (SAINLayer.OnLayerChanged). By name: the fields are
    // not public in the game's own assembly.
    private static int _resyncFails;
    private static void ResyncMover(Player p)
    {
        try
        {
            var mover = p?.AIData?.BotOwner?.Mover;
            if (mover == null) return;
            Vector3 pos = p.Position;
            var t = HarmonyLib.Traverse.Create(mover);
            t.Field("_positionOnWay").SetValue(pos);
            t.Field("_lastGoodCastPoint").SetValue(pos);
            t.Field("_prevSuccessLinkedFrom").SetValue(pos);
            t.Field("_prevLinkPos").SetValue(pos);
            t.Field("_lastGoodCastPointTime").SetValue(Time.time);
            t.Field("_prevPosLinkedTime").SetValue(0f);
        }
        catch (Exception e)
        {
            if (_resyncFails++ == 0) Plugin.Log.LogWarning($"[EuphoriaStylePhysics] bot mover not told where the bot got up: {e.Message}");
        }
    }

    // what a bot does in the 3 s after it is back on its feet, once per get-up, so a bot left standing there shows in the log
    private sealed class AfterUp
    {
        public Player P;
        public string Name;
        public float At;
        public Vector3 Pos;
        public Vector2 Rot;
    }
    private static readonly List<AfterUp> Watch = new List<AfterUp>();

    private static void WatchAfterUp()
    {
        for (int i = Watch.Count - 1; i >= 0; i--)
        {
            var w = Watch[i];
            if (w.P == null || w.P.HealthController == null || !w.P.HealthController.IsAlive) { Watch.RemoveAt(i); continue; }
            if (Time.time - w.At < 3f) continue;
            Watch.RemoveAt(i);
            try
            {
                var p = w.P;
                var mc = p.MovementContext;
                var bot = p.AIData?.BotOwner;
                var pb = p.PlayerBones;
                Transform weapon = pb?.WeaponRoot?.Original, palm = pb?.RightPalm;
                Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {w.Name}: 3 s after getting up: moved {Vector3.Distance(p.Position, w.Pos):F2} m, turned {Mathf.Abs(Mathf.DeltaAngle(p.Rotation.x, w.Rot.x)):F0} deg, " +
                                   $"state {(mc?.CurrentState != null ? mc.CurrentState.Name.ToString() : "?")}, prone {(mc != null && mc.IsInPronePose)}, " +
                                   $"mover {(bot?.Mover == null ? "none" : $"moving {bot.Mover.IsMoving} paused {bot.Mover.Pause}")}, " +
                                   $"enemy {(bot?.Memory?.GoalEnemy != null ? "yes" : "no")}, body animator {(p.BodyAnimatorCommon != null && p.BodyAnimatorCommon.enabled ? "on" : "OFF")}, " +
                                   $"custom animations {p.CustomAnimationsAreProcessing}, gun {(weapon != null && palm != null ? $"{Vector3.Distance(weapon.position, palm.position):F2} m from the palm" : "?")}");
            }
            catch (Exception e) { Plugin.Log.LogWarning($"[EuphoriaStylePhysics] {w.Name}: after-get-up check failed: {e.Message}"); }
        }
    }

    // 2026-11-10: just put on the ground by us: not falling, whatever the last frames in the air (or lying) left behind
    private static void Grounded(Player p)
    {
        try
        {
            var mc = p.MovementContext;
            if (mc == null) return;
            mc.FreefallTime = 0f;
            mc.IsGrounded = true;
            // 2026-11-10 (user: "right before they get up it sounds like they make a jumping noise"): EFT plays its landing (OnGrounded)
            // the frame a player is on the ground and was not the frame before; moving the root is exactly that. It was on the ground.
            mc._previousGroundResult = true;
            mc.ResetFlying();
            mc.PlayerAnimatorEnableFallingDown(false);
        }
        catch (Exception e) { if (_groundedFails++ == 0) Plugin.Log.LogWarning($"[EuphoriaStylePhysics] falling state not cleared at get-up: {e.Message}"); }
    }
    private static int _groundedFails;

    private static void Resume(State s)
    {
        if (!s.Paused) return;
        s.Paused = false;
        try { s.Player?.AIData?.BotOwner?.Mover?.MovementResume(); }
        catch (Exception e) { Plugin.Log.LogWarning($"[EuphoriaStylePhysics] bot movement not resumed: {e.Message}"); }
    }

    // On a Fika client: the host knocked this bot down; play it on our copy (no AI here, the host moves it).
    internal static void StartRemote(Player p, Vector3 hitPoint, Vector3 dir, float damage, EBodyPart part, bool blast, float sitFor, Vector3? shooter)
    {
        if (!Plugin.IsOn || !Plugin.KnockdownEnabled.Value) return;
        var info = new DamageInfo
        {
            DamageType = blast ? EDamageType.Explosion : EDamageType.Bullet,
            Damage = damage,
            HitPoint = hitPoint,
            Direction = dir
        };
        try { Start(p, info, part, true, sitFor, shooter); }
        catch (Exception e) { Fail(p, e); }
    }

    // On a Fika client: the host says this bot gets up now.
    internal static void RemoteGetUp(Player p)
    {
        if (p == null || !States.TryGetValue(p, out var s) || !s.Remote || s.Phase != Phase.Down) return;
        if (s.Motion != null) s.Motion.FinishNow();
        else GetUp(s);
    }

    private static void Start(Player p, DamageInfo info, EBodyPart part, bool remote = false, float remoteSit = 0f, Vector3? shooter = null)
    {
        if (p == null || IsActive(p) || p.HealthController == null || !p.HealthController.IsAlive) return;
        var mc = p.MovementContext;
        if (mc == null) return;
        if (!remote && (mc.IsInPronePose || mc.StationaryWeapon != null || mc.IsInMountedState))
        {
            // 2026-11-10 (user: "like 3 bots are broken, theyre just prone and moving in place"; log: three knockdowns decided and not
            // started, without a word): say so, and what state the bot is in, to tell whose doing a bot stuck in prone is
            var cap = p.CharacterController?.GetCollider();
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {Plugin.Clock} knockdown of {p.Profile?.Nickname} skipped: {(mc.IsInPronePose ? "prone" : "at a mounted or stationary weapon")}, " +
                $"state {mc.CurrentState?.Name}, speed {p.Velocity.magnitude:F1} m/s, capsule {(cap == null ? "none" : cap.enabled ? "on" : "OFF")}, " +
                $"held by the downed layer: {BrainHeld(p)}");
            return;
        }
        string state = mc.CurrentState != null ? mc.CurrentState.Name.ToString() : "";
        foreach (var busy in new[] { "Ladder", "Climb", "Vault", "Jump", "Fall", "Transit", "Breach", "Sit" })
            if (!remote && state.IndexOf(busy, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Plugin.Log.LogInfo($"[EuphoriaStylePhysics] knockdown of {p.Profile?.Nickname} skipped: busy ({state})");
                return;
            }
        var pool = p.GetComponent<PlayerPoolObject>();
        if (pool == null || pool.RigidbodySpawners == null) return;

        WideBounds(((Component)p).transform);
        var s = new State { Player = p, Phase = Phase.Down, DownAt = Time.time, Remote = remote };
        try { s.Shooter = info.Player?.iPlayer; } catch { /* a shooter that is already gone */ }
        // a misfire: the trigger may be pulled for 0.12-0.22 s (one round semi-auto, about two full-auto)
        s.MisfireUntil = (Plugin.CauseOn ? info.Damage >= Plugin.KnockdownImpact.Value : _rnd.NextDouble() < Plugin.KnockdownMisfireChance.Value) ? Time.time + 0.12f + (float)_rnd.NextDouble() * 0.1f : 0f;
        foreach (var sp in pool.RigidbodySpawners)
        {
            var rb = sp != null ? sp.Rigidbody : null;
            if (rb == null)
            {
                Plugin.Log.LogWarning($"[EuphoriaStylePhysics] knockdown of {p.Profile?.Nickname} skipped: a ragdoll body is missing");
                return;
            }
            s.Bodies.Add(rb);
        }

        // ragdoll colliders must hit the world: EFT's hit-collider layer does not, so that layer pair is switched on while bots are down
        int terrain = LayerMask.NameToLayer("Terrain"), highPoly = LayerMask.NameToLayer("HighPolyCollider");
        s.Capsule = p.CharacterController?.GetCollider();
        // 2026-11-10 (user, dev panel screenshot: the movement capsule standing where the bot was hit, the body lying 2 m from it;
        // "that cylinder hitbox around him is what i mean"): the root stays where the bot stood while its body is ours, and its
        // capsule went on blocking people there: an unseen post to walk into. Nobody collides with it while the bot is down; it is
        // solid again when the bot is handed back, by which time the root is under the body.
        // 2026-11-10 (user's dev-panel screenshot on the build that was to move it: the capsule still standing beside a knocked-down
        // body): what EFT's wrapper hands out as "the collider" need not be Unity's CharacterController itself, and then neither the
        // not-blocking nor the following ever ran, without a word. It is looked for on the player directly, and what was found is said.
        s.Cc = s.Capsule as CharacterController;
        if (s.Cc == null) s.Cc = p.GetComponent<CharacterController>();
        if (s.Cc == null) s.Cc = p.GetComponentInChildren<CharacterController>();
        if (!_loggedCapsule)
        {
            _loggedCapsule = true;
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] knockdown: movement capsule: EFT gives {(s.Capsule != null ? s.Capsule.GetType().Name + " on " + s.Capsule.name : "nothing")}, " +
                               $"Unity's CharacterController {(s.Cc != null ? "found on " + s.Cc.name : "not found")}: {(s.Cc != null || CapsuleColliderFollow && s.Capsule is CapsuleCollider ? "the capsule follows the body while down" : "the capsule stays where the bot stood")}");
        }
        // 2026-11-10 15:4x: OFF AGAIN. The first raid on the build that moved a bot's CapsuleCollider ended about a minute in, right as
        // the shooting started, with no error anywhere (BepInEx log, Player.log, EFT's errors.log, Windows event log): the mark of a
        // hang or a stack overflow, and this was the one change in that build that touches what EFT's own mover works with every
        // frame. Not proven; the capsule is left alone until it can be tried on its own.
        if (CapsuleColliderFollow && s.Cc == null && s.Capsule is CapsuleCollider plain)
        {
            s.Cap = plain;
            s.CapsuleCenter = plain.center;
            s.CapsuleOff = true;
            // 2026-11-10 (user: "can you just make it so we can walk through the movement cylinder"): the capsule of a bot whose body
            // is a ragdoll is switched off, as a CharacterController's collisions already were above. Nothing can bump into it or
            // be pushed by it, wherever it stands, and it is switched back on when the bot is handed back to the game.
            s.CapWasOn = plain.enabled;
            plain.enabled = false;
        }
        if (s.Cc is CharacterController capsule)
        {
            s.CapsuleSolid = capsule.detectCollisions;
            s.CapsuleCenter = capsule.center;
            capsule.detectCollisions = false;
            s.CapsuleOff = true;
        }
        if (!s.Remote) DownedBlock.StopNow(p);   // 2026-11-10: a heal or a throw it was in the middle of
        foreach (var rb in s.Bodies)
        {
            foreach (var c in rb.GetComponents<Collider>())
            {
                if (c == null || c.isTrigger) continue;
                int layer = c.gameObject.layer;
                bool noWorld = (terrain >= 0 && Physics.GetIgnoreLayerCollision(layer, terrain)) ||
                               (highPoly >= 0 && Physics.GetIgnoreLayerCollision(layer, highPoly));
                if (!_loggedLayers)
                {
                    _loggedLayers = true;
                    Plugin.Log.LogInfo($"[EuphoriaStylePhysics] knockdown: hit collider layer {LayerMask.LayerToName(layer)} " +
                                       $"{(noWorld ? "does not collide with the world -> made to while knockdowns are on (colliders stay hittable)" : "collides with the world")}");
                }
                // 2026-11-10 (user: "they still fall trhough the floor sometimes"): the world layers are switched on for the first bot that
                // goes down and off when the count of bots that asked for them reaches zero. A second bot going down while they were
                // already on saw "collides with the world", did not ask, and was not counted: when the first one got up the layers
                // went off under the second, and it dropped through the floor. Every bot down while they are on is counted now.
                if ((noWorld || _worldUsers > 0) && !s.WorldOn) WorldOn(s, layer);
                if (s.Capsule != null)
                {
                    Physics.IgnoreCollision(c, s.Capsule, true);
                    s.Ignored.Add(c);
                }
            }
        }

        InsideVolumes(s, "at the hit");

        // the gun rides in the right hand while down
        var pb = p.PlayerBones;
        var pelvisBone = pb?.Pelvis?.Original;
        var weapon = pb?.WeaponRoot?.Original;
        var palm = pb?.RightPalm;
        if (weapon != null && palm != null && (pelvisBone == null || !weapon.IsChildOf(pelvisBone)))
        {
            s.Weapon = weapon;
            s.Palm = palm;
            s.WeaponLocalPos = weapon.localPosition;
            s.WeaponLocalRot = weapon.localRotation;
            s.WeaponLocalSet = true;
            s.WeaponOffRot = Quaternion.Inverse(palm.rotation) * weapon.rotation;
            s.WeaponOffPos = Quaternion.Inverse(palm.rotation) * (weapon.position - palm.position);
            s.WeaponGrip = Quaternion.Inverse(weapon.rotation) * (palm.position - weapon.position);
            // which way the muzzle points in the weapon root's frame (EFT's fireport axes are not the root's forward)
            var fp = pb.Fireport?.Original;
            Vector3 muzzle = fp != null ? fp.position - weapon.position : weapon.forward;
            if (fp != null && muzzle.sqrMagnitude > 1e-4f)
                s.AimFix = Quaternion.Inverse(Quaternion.LookRotation(muzzle.normalized, weapon.up)) * weapon.rotation;
        }

        // a body's own hit colliders (and armour plates) overlap each other: they must not push each other apart
        var bodySet = new HashSet<Rigidbody>(s.Bodies);
        var own = new List<Collider>();
        foreach (var c in p.GetComponentsInChildren<Collider>())
            if (c != null && !c.isTrigger && c.attachedRigidbody != null && bodySet.Contains(c.attachedRigidbody)) own.Add(c);
        for (int i = 0; i < own.Count; i++)
            for (int j = i + 1; j < own.Count; j++)
                Physics.IgnoreCollision(own[i], own[j], true);
        s.OwnColliders = own.Count;
        s.Own = own;

        // nothing but physics moves the bones while down (the weapon code keeps running: its trigger is blocked instead)
        s.PrevCustom = p.CustomAnimationsAreProcessing;
        p.CustomAnimationsAreProcessing = true;
        if (p.BodyUpdateMode == Player.EUpdateMode.Auto && p.BodyAnimatorCommon != null)
        {
            s.AnimatorTouched = true;
            s.AnimatorWasOn = p.BodyAnimatorCommon.enabled;
            p.BodyAnimatorCommon.enabled = false;
        }
        States[p] = s;

        Vector3 vel = Vector3.zero;
        try { vel = p.Velocity; } catch { }
        foreach (var rb in s.Bodies)
        {
            rb.isKinematic = false;
            rb.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;   // 2026-11-08 (user: "some get stuck under the ground"): a fast limb does not pass through a floor
            rb.velocity = vel;
            // 0.15.1 (log: a knocked-down bot got up 17 m from where it stood; user: bodies elsewhere, can't loot): the same
            // push-apart cap EFT gives its corpses, or overlapping hit colliders blow the body apart
            rb.maxDepenetrationVelocity = EFTHardSettings.Instance.CorpseMaxDepenetrationVelocity;
            rb.WakeUp();
            // 0.12.1 (user: ragdolls away from where the bot is, limbs doing nothing, 15-21 s knockdowns): EFT steps physics only
            // while it has registered moving bodies (corpses register theirs); unregistered, a knocked-down body froze
            PhysicsExtensions.UpdateController.SupportRigidbody(rb, 0f);
        }
        s.Supported = true;
        // down but alive: it says so (EFT's own pain lines); a dead body is silent
        Say(p, EPhraseTrigger.OnBeingHurt);
        s.NextVoice = Time.time + 2f + (float)_rnd.NextDouble() * 1.5f;
        if (info.HitPoint != Vector3.zero && info.Direction.sqrMagnitude > 1e-6f)
        {
            var hitRb = info.HitCollider != null ? info.HitCollider.attachedRigidbody : null;
            if (hitRb == null || !s.Bodies.Contains(hitRb)) hitRb = s.Bodies[0];
            hitRb.AddForceAtPosition(info.Direction.normalized * Mathf.Clamp(10f + info.Damage * 0.2f, 10f, 30f), info.HitPoint, ForceMode.Impulse);
        }

        // a badly hurt leg: sit and fight (or stay prone, see GetUp)
        float sitFor = remote ? remoteSit : 0f;
        if (remote) s.Sits = sitFor > 0f;
        else if (Plugin.StayDownEnabled.Value && Plugin.BadLegPose.Value == Plugin.LegPose.Sit && LegBad(p) && _rnd.NextDouble() < Plugin.StayDownChance.Value)
        {
            float min = Plugin.StayDownMin.Value, max = Mathf.Max(min, Plugin.StayDownMax.Value);
            sitFor = Spread(min, max);
            s.Sits = true;
        }
        s.Motion = DeathMotion.BeginKnockdown(p, pool, info, part, ok => OnDown(p, ok), sitFor, remote, shooter);
        if (s.Motion == null)
        {
            Plugin.Log.LogWarning($"[EuphoriaStylePhysics] knockdown of {p.Profile?.Nickname}: muscles could not start, getting up at once");
            GetUp(s);
            return;
        }
        _count++;
        // the host tells every client (the shooter's position too: a client's DamageInfo has no player in it)
        if (!remote && Net.IsServer())
            Net.Knock(p, info.HitPoint, info.Direction, info.Damage, part, (info.DamageType & EDamageType.Explosion) != 0, sitFor, ShooterOf(info));
        Plugin.Log.LogInfo($"[EuphoriaStylePhysics] knockdown #{_count}{(remote ? " (from the host)" : "")}: {p.Profile?.Nickname} ({info.DamageType}/{part}, dmg {info.Damage:F0}), " +
                           $"{s.Bodies.Count} bodies, {s.OwnColliders} own colliders kept apart, body animator {(s.AnimatorTouched ? "off" : "manual (skipped)")}, " +
                           $"gun {(s.Weapon != null ? "held in the right hand" : "not moved")}{(s.Sits ? ", leg too hurt: sits up and fights" : "")}");
    }

    // ---------------------------------------------------------------- down -> up

    // DeathMotion (knockdown mode) is over: true = it lay its time, false = interrupted (turned off, a part gone).
    private static void OnDown(Player p, bool lay)
    {
        if (p == null || !States.TryGetValue(p, out var s) || s.Phase != Phase.Down) return;
        if (p.HealthController == null || !p.HealthController.IsAlive) return;   // OnDeath handles it
        ReleaseTrigger(s);
        try { GetUp(s); }
        catch (Exception e) { Fail(p, e); }
    }

    private static void GetUp(State s)
    {
        var p = s.Player;
        var pb = p.PlayerBones;
        var pelvis = pb?.Pelvis?.Original;

        // the pose it lay in
        if (pelvis != null)
        {
            var bones = new List<Transform>();
            Collect(pelvis, bones);
            s.Bones = bones.ToArray();
            s.LayRot = new Quaternion[s.Bones.Length];
            s.AnimRot = new Quaternion[s.Bones.Length];
            for (int i = 0; i < s.Bones.Length; i++) s.LayRot[i] = s.Bones[i].rotation;
            s.LayPelvis = pelvis.position;
        }
        if (s.Weapon != null)
        {
            s.WeaponLayPos = s.Weapon.position;
            s.WeaponLayRot = s.Weapon.rotation;
        }

        Unsupport(s);
        foreach (var rb in s.Bodies)
            if (rb != null) { rb.isKinematic = true; rb.collisionDetectionMode = CollisionDetectionMode.Discrete; }
        WorldOff(s);
        Restore(s);

        Vector3 headDir = Vector3.zero;
        if (pelvis != null)
        {
            var head = pb.Head?.Original;
            if (head != null)
            {
                headDir = head.position - pelvis.position;
                headDir.y = 0f;
            }
            // stand up where it lies: on the ground under the pelvis
            Vector3 at = pelvis.position;
            Vector3 ground = new Vector3(at.x, p.Position.y, at.z);
            // 2026-11-10 (user: "they jump when they get up and aim up or just freak out"; log: "state Jump" 3 s after getting up): the
            // ground under the body was looked for on the layers a BULLET hits. A bot does not stand on most of those (rubble, decals,
            // tent cloth, planks: HighPolyCollider), so its root was put on top of something it then fell through: not grounded, EFT
            // plays its falling and landing, and the AI steers a bot that is in the air. Now the layers the player's own capsule
            // collides with (EFT's PlayerStaticCollisionsMask), and the old ones only if that finds nothing.
            int standMask = LayersMaskController.PlayerStaticCollisionsMask;
            int shotMask = LayerMask.GetMask("HighPolyCollider", "LowPolyCollider", "Terrain");
            bool stoodOn = Physics.Raycast(at + Vector3.up * 0.5f, Vector3.down, out var hit, 3f, standMask, QueryTriggerInteraction.Ignore);
            if (!stoodOn) stoodOn = Physics.Raycast(at + Vector3.up * 0.5f, Vector3.down, out hit, 3f, shotMask, QueryTriggerInteraction.Ignore);
            if (stoodOn) ground = hit.point;
            // 2026-11-08 (user: "some get stuck under the ground"; log: Sova got up 15.6 m away with no sideways speed): the ray started at the
            // pelvis, so a body that had gone under the floor stood the bot on whatever was below. Under where it stood, look from above.
            // 2026-11-10 (log: "lay 1.70 m under the floor (Separator_platform_metal_bottom_COLLIDER), gets up on top of it"): a body that
            // went down a staircase or off a platform is lower than where it stood too, and was put back up on the platform. It is only
            // under the floor when there is nothing to stand on right under it.
            bool onGround = stoodOn && at.y - hit.point.y < 0.45f;
            if (at.y < p.Position.y - 0.3f && !onGround)
            {
                float top = p.Position.y + 1f;
                if (Physics.Raycast(new Vector3(at.x, top, at.z), Vector3.down, out var over, top - at.y + 0.5f,
                        standMask, QueryTriggerInteraction.Ignore) && over.point.y > at.y + 0.1f)
                {
                    ground = over.point;
                    Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {p.Profile?.Nickname} lay {over.point.y - at.y:F2} m under the floor ({over.collider.name}), gets up on top of it");
                }
            }
            if (s.LayPelvis.y < ground.y + 0.1f) s.LayPelvis.y = ground.y + 0.1f;   // no blending up from inside the floor
            float moved = Vector3.Distance(ground, p.Position);
            if (!s.Remote) p.Teleport(ground + Vector3.up * 0.05f);   // a hair above: exactly on the ground it counted as falling (Jump)
            if (!s.Remote) Grounded(p);
            if (!s.Remote) s.UpRoot = ground;
            if (!s.Remote) ResyncMover(p);
            PauseMover(s, ProneWaitMax + ProneBlend + 0.5f);
            if (s.Remote) moved = 0f;                                   // the host moves it; Fika brings the position
            // the bones hang off the root that just moved: put the body back where it lay for this frame
            if (s.Bones != null)
            {
                pelvis.position = s.LayPelvis;
                for (int i = 0; i < s.Bones.Length; i++)
                    if (s.Bones[i] != null) s.Bones[i].rotation = s.LayRot[i];
            }
            if (s.Weapon != null) s.Weapon.SetPositionAndRotation(s.WeaponLayPos, s.WeaponLayRot);
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {Plugin.Clock} {p.Profile?.Nickname} gets up after {Time.time - s.DownAt:F2} s, {moved:F2} m from where it stood");
        }
        if (!s.Remote) Net.GetUp(p);
        if (s.Bones == null)
        {
            States.Remove(p);
            return;
        }

        // face along the body, so EFT's prone lies the way the body lies, then go prone the EFT way
        bool stayedUp = s.Motion != null && s.Motion.StayedUp;
        // 2026-11-10: nor one that stood up on its own legs: its head is over its hips, "along the body" is no direction
        if (headDir.sqrMagnitude > 0.01f && !s.Remote && !stayedUp && !(s.Motion != null && s.Motion.StoodUp))
        {
            float yaw = Mathf.Atan2(headDir.x, headDir.z) * Mathf.Rad2Deg;
            p.Rotation = new Vector2(yaw, 0f);
        }
        // 2026-11-10 ("aim up"): firing from the ground leaves it looking up at whoever stood over it (DownedFire, SitFire set the pitch),
        // and its steering is blocked while it is down, so it got up still looking at the sky. Level; its AI aims from there.
        else if (!s.Remote)
        {
            // 2026-11-10 (user: "they seem to jump alot when they get back up"; log, 3 s after getting up: "turned 150 deg", "115 deg"):
            // a bot that stood up on its own legs was handed back facing wherever its root still faced from before it went down, so
            // in the 0.45 s blend the whole body spun round to that, up to half a turn: a hop and a twist. It is handed back facing
            // the way its body faces.
            float yawNow = p.Rotation.x;
            Vector3 facing = s.Motion != null && s.Motion.StoodUp ? s.Motion.FacingNow : Vector3.zero;
            if (facing.sqrMagnitude > 0.01f) yawNow = Mathf.Atan2(facing.x, facing.z) * Mathf.Rad2Deg;
            p.Rotation = new Vector2(yawNow, 0f);
        }
        s.T = 0f;
        s.StandAsked = false;
        var mc = p.MovementContext;
        // 2026-11-06: a get-up clip when one fits (not for a bot that stays down with a bad leg: that one lies in EFT's prone)
        // 2026-11-08 (user: "theyre still not shooting when down, they only pop stims"; log: 17 of 23 hold-fires "slumped"): the sit's own
        // firing needs an upright body and the AI's trigger is blocked, but in EFT's prone (Phase.Downed) the AI aims, shoots and heals
        // itself. Euphoria v2: bots with good legs fight from the ground too (2026-11-08, user: "they still cant shoot while down"; log: 2
        // of 14 knockdowns ever got here at a third of them, 5 more lost prone to the AI: now 60%, and they keep asking for prone).
        // 2026-11-09: it pushed itself up to its hands and knees (DeathMotion.PushUp.cs): no clip and no prone, it rises from there
        bool pushed = s.Motion != null && s.Motion.PushedUp;
        bool fightsProne = !stayedUp && !pushed && !s.Sits && Plugin.StayDownEnabled.Value && Plugin.BadLegPose.Value == Plugin.LegPose.Prone &&
                           (LegBad(p) ? _rnd.NextDouble() < Plugin.StayDownChance.Value : Plugin.EuphoriaV2 && _rnd.NextDouble() < 0.6);
        // 2026-11-10 (user: "get rid of the get up animation and have it just use our ragdolls"): no get-up clip any more. A body that
        // did not push itself up goes through EFT's prone (or the plain blend) below. TryGetUpClip and Phase.Clip are left in, unused.
        s.Up = null;
        if (stayedUp)
        {
            // 2026-11-08: it won the fight to stay up: never on the ground, straight back to EFT's pose from how it stands
            s.Phase = Phase.Blend;
            s.BlendFrom = 0f;
            s.BlendDur = 0.45f;
            s.NoHold = true;
            PauseMover(s, s.BlendDur + 0.1f);   // 2026-11-10: it was paused 3.2 s as if it had to get up through prone; it runs on at once
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {p.Profile?.Nickname}: stayed on its feet, {Time.time - s.DownAt:F1} s after the hit");
        }
        else if (pushed)
        {
            s.Phase = Phase.Blend;
            s.BlendFrom = 0f;
            // 2026-11-10: it stood up on its own legs: only the last of the pose is left to blend
            bool stood = s.Motion.StoodUp;
            // 2026-11-10 (user: "can you make it blend back into their regular poses better?"): 0.45 s was a snap from our pose to EFT's
            // 2026-11-10 21:5x (the same request): the hand-over to the game's pose, for a bot that stood up itself: 0.75 -> 0.45 s.
            // With the shorter stand before it, the end comes about half a second sooner.
            // (22:0x: a two-speed blend, legs in 0.3 s and the rest in 0.9, was tried in test 14 and taken out at the user's word.)
            s.BlendDur = stood ? 0.45f : 1f;
            s.NoHold = stood;
            PauseMover(s, s.BlendDur + 0.1f);
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {p.Profile?.Nickname}: {(stood ? "stood up on its own legs" : "rises from its hands and knees")}, {Time.time - s.DownAt:F1} s after the hit");
        }
        else if (s.Up != null)
        {
            mc.IsInPronePose = true;   // hit colliders low while it is on the ground; StepClip stands it up past the kneel
            PauseMover(s, s.Up.Dur + 0.5f);
            s.Phase = Phase.Clip;
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {p.Profile?.Nickname}: gets up with {s.Up.Clip.Name} ({s.Up.Dur:F1} s at {s.Up.Speed:F1}x)");
        }
        else if (Plugin.KnockdownProneGetUp.Value && mc != null && mc.StationaryWeapon == null)
        {
            s.StayDown = fightsProne;
            if (!s.Remote) mc.IsInPronePose = true;   // a client waits for the host's prone to arrive
            if (!s.Remote)
            try { mc.PlayerAnimatorTransitionSpeed = mc.TransitionSpeed * ProneTransitionBoost; s.SpeedTouched = true; }
            catch (Exception e) { Plugin.Log.LogWarning($"[EuphoriaStylePhysics] prone transition speed not set: {e.Message}"); }
            s.Phase = Phase.ToProne;
        }
        else
        {
            s.Phase = Phase.Blend;
            s.BlendFrom = 0f;
            s.BlendDur = Plugin.KnockdownRiseTime.Value;
        }
    }

    // 0.21.2 (user: "when he gets up [he] is suddenly teleporting across the room"; log: Tagilla's root moved 5.0, 5.0, 8.9 m while
    // getting up): when EFT refuses prone (the bot is mid Run or JumpLanding) the body blends straight up onto the root, and a
    // sprinting boss's AI kept running the root away during that blend, the mover pause and the steering block notwithstanding.
    // The root is now held where the bot got up (horizontally) from going prone until it stands, and while it stays down.
    private static void HoldRoot(State s, Player p)
    {
        if (s.Remote || !Plugin.KnockdownHoldStill.Value || s.UpRoot == Vector3.zero || s.NoHold) return;
        Vector3 pos = p.Position;
        Vector3 off = pos - s.UpRoot;
        off.y = 0f;
        if (off.sqrMagnitude < 0.12f * 0.12f) return;
        try
        {
            p.AIData?.BotOwner?.Mover?.Stop();
            p.Teleport(new Vector3(s.UpRoot.x, pos.y, s.UpRoot.z));
            Grounded(p);
            ResyncMover(p);
            s.HeldBack += off.magnitude;
            if (s.HeldN++ == 0)
                Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {p.Profile?.Nickname}: AI moved it {off.magnitude:F2} m while getting up ({s.Phase}), held in place");
        }
        catch (Exception e) { if (s.HeldN++ == 0) Plugin.Log.LogWarning($"[EuphoriaStylePhysics] {p.Profile?.Nickname}: not held in place: {e.Message}"); }
    }

    // Plugin.Update: the phases after the body lay its time.
    private static void StepGetUp(State s, float dt)
    {
        if (s.Phase == Phase.Down) return;
        s.T += dt;
        var p = s.Player;
        var mc = p.MovementContext;
        if (mc == null) { Drop.Add(p); return; }
        HoldRoot(s, p);
        string state = mc.CurrentState != null ? mc.CurrentState.Name.ToString() : "";
        switch (s.Phase)
        {
            case Phase.ToProne:
                if (!mc.IsInPronePose && s.T < (s.StayDown ? ProneWaitMax : 1.2f) && !s.Remote)
                {
                    // just teleported it may still count as airborne (Jump): keep asking for prone a moment
                    mc.IsInPronePose = true;
                    return;
                }
                if (!mc.IsInPronePose && (!s.Remote || s.T > ProneWaitMax))
                {
                    RestoreSpeed(s, mc);
                    // EFT refused prone here (no room): the old blend from lying to standing
                    Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {p.Profile?.Nickname}: no room to go prone ({state}), blending up instead");
                    s.Phase = Phase.Blend;
                    s.BlendFrom = s.T;
                    s.BlendDur = Plugin.KnockdownRiseTime.Value;
                    return;
                }
                bool proneNow = state == "ProneIdle" || state == "ProneMove";
                if (s.BlendFrom <= 0f && (proneNow || s.T > ProneWaitMax))
                {
                    s.BlendFrom = s.T;
                    s.BlendDur = ProneBlend;
                    if (!proneNow) Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {p.Profile?.Nickname}: not prone after {ProneWaitMax} s ({state}), blending anyway");
                }
                if (s.BlendFrom > 0f && s.T >= s.BlendFrom + s.BlendDur && !s.StandAsked && s.StayDown)
                {
                    RestoreSpeed(s, mc);
                    s.Phase = Phase.Downed;
                    float min = Plugin.StayDownMin.Value, max = Mathf.Max(min, Plugin.StayDownMax.Value);
                    s.DownedUntil = Time.time + Spread(min, max);
                    PauseMover(s, s.DownedUntil - Time.time + 0.2f);   // 0.21.2: fights from where it lies, no crawling off
                    Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {p.Profile?.Nickname}: {(LegBad(p) ? "leg too hurt, " : "")}stays down and fights for {s.DownedUntil - Time.time:F0} s");
                    break;
                }
                if (s.BlendFrom > 0f && s.T >= s.BlendFrom + s.BlendDur && !s.StandAsked)
                {
                    RestoreSpeed(s, mc);
                    // lying in EFT's prone now: stand up with EFT's own animation
                    s.StandAsked = true;
                    if (!s.Remote)
                    {
                        mc.IsInPronePose = false;
                        mc.UpdatePoseAfterProne();
                    }
                    // 0.21.2 (tester: "they can glide several meters" getting up from prone): the pause above ran out by now
                    PauseMover(s, StandWaitMax + 0.3f);
                    s.Phase = Phase.Standing;
                    s.T = 0f;
                    Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {p.Profile?.Nickname}: prone, standing up ({state})");
                }
                break;
            case Phase.Downed:
                // the AI may try to stand: keep it on the ground until its time is up, then it struggles up
                if (Time.time >= s.DownedUntil || !Plugin.StayDownEnabled.Value)
                {
                    s.Aiming = false;
                    s.StayDown = false;   // first: KeepsProne lets it stand from here
                    ReleaseTrigger(s);
                    Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {p.Profile?.Nickname}: fired {s.Bursts} bursts from prone");
                    if (!s.Remote)
                    {
                        mc.IsInPronePose = false;
                        mc.UpdatePoseAfterProne();
                    }
                    PauseMover(s, StandWaitMax + 0.3f);   // 0.21.2: no gliding while it struggles up
                    s.Phase = Phase.Standing;
                    s.T = 0f;
                    Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {p.Profile?.Nickname}: struggles back up");
                }
                else if (!mc.IsInPronePose && !s.Remote) mc.IsInPronePose = true;
                break;
            case Phase.Standing:
                bool up = !mc.IsInPronePose && state.IndexOf("Prone", StringComparison.OrdinalIgnoreCase) < 0 &&
                          state.IndexOf("Transit", StringComparison.OrdinalIgnoreCase) < 0;
                if ((up && s.T > 0.2f) || s.T > StandWaitMax) Drop.Add(p);
                break;
            case Phase.Blend:
                if (s.T >= s.BlendFrom + s.BlendDur) Drop.Add(p);
                break;
            case Phase.Clip:
                StepClip(s, p, mc);
                break;
        }
    }

    // 2026-11-08 (user screenshot: a leg folded through the body, "doesnt respect its own collision"): the knockdown switched collision
    // off between all of a body's own colliders and never back, so a bot that had ever been down had none for the rest of the raid,
    // its corpse included. Back on for every pair not touching now: pairs that overlap would shove the body apart.
    private static void RestoreOwnCollision(State s)
    {
        var own = s.Own;
        s.Own = null;
        if (own == null) return;
        try
        {
            int on = 0;
            for (int i = 0; i < own.Count; i++)
                for (int j = i + 1; j < own.Count; j++)
                {
                    Collider a = own[i], b = own[j];
                    if (a == null || b == null || !a.enabled || !b.enabled || a.attachedRigidbody == b.attachedRigidbody) continue;
                    if (Physics.ComputePenetration(a, a.transform.position, a.transform.rotation, b, b.transform.position, b.transform.rotation, out _, out _)) continue;
                    Physics.IgnoreCollision(a, b, false);
                    on++;
                }
            if (Plugin.VerboseLog.Value) Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {s.Player?.Profile?.Nickname}: {on} own collider pairs collide again");
        }
        catch (System.Exception e) { Plugin.Log.LogWarning($"[EuphoriaStylePhysics] own collision not restored: {e.Message}"); }
    }

    private static void Restore(State s)
    {
        RestoreOwnCollision(s);
        var p = s.Player;
        foreach (var (go, layer) in s.Layers)
            if (go != null) go.layer = layer;
        s.Layers.Clear();
        if (s.CapsuleOff && s.Cap != null) { s.Cap.center = s.CapsuleCenter; s.Cap.enabled = s.CapWasOn; s.CapsuleOff = false; }
        if (s.CapsuleOff && s.Cc is CharacterController solidAgain) { solidAgain.detectCollisions = s.CapsuleSolid; solidAgain.center = s.CapsuleCenter; s.CapsuleOff = false; }
        if (s.Capsule != null)
            foreach (var c in s.Ignored)
                if (c != null) Physics.IgnoreCollision(c, s.Capsule, false);
        s.Ignored.Clear();
        if (p != null)
        {
            p.CustomAnimationsAreProcessing = s.PrevCustom;
            if (s.AnimatorTouched && p.BodyAnimatorCommon != null) p.BodyAnimatorCommon.enabled = s.AnimatorWasOn;
        }
        s.AnimatorTouched = false;
    }

    // The bot died while down or getting up: EFT's corpse takes the bodies over as they are.
    internal static void OnDeath(Player p)
    {
        if (p == null || !States.TryGetValue(p, out var s)) return;
        States.Remove(p);
        s.Aiming = false;
        ReleaseTrigger(s);
        if (s.Motion != null) s.Motion.Abort();
        RestoreOwnCollision(s);
        Unsupport(s);   // our registrations only; the corpse registered the same bodies itself
        WorldOff(s);
        // no Restore: EFT has already turned the animators off and moved every collider to Deadbody for the corpse;
        // turning them back would fight the corpse. Only the capsule exceptions are dropped (the capsule is off anyway).
        if (s.CapsuleOff && s.Cap != null) { s.Cap.center = s.CapsuleCenter; s.CapsuleOff = false; }
        if (s.CapsuleOff && s.Cc is CharacterController solidAgain) { solidAgain.detectCollisions = s.CapsuleSolid; solidAgain.center = s.CapsuleCenter; s.CapsuleOff = false; }
        if (s.Capsule != null)
            foreach (var c in s.Ignored)
                if (c != null) Physics.IgnoreCollision(c, s.Capsule, false);
        s.Ignored.Clear();
        s.Layers.Clear();
        Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {p.Profile?.Nickname} died {(s.Phase == Phase.Down ? "while down" : "getting up")}");
    }

    // ---------------------------------------------------------------- visuals (Flinch's after-LateUpdate step)

    // 2026-11-10 (user: "when they get back up i think their movement or aim breaks"; log, 3 s after getting up: "gun 4.14 m from the
    // palm", "gun 9.64 m from the palm" on a bot that got up 9.8 m from where it was hit, 0.17-0.29 m on bots that had not moved): while a
    // bot is down we place its gun's root in the world every frame, and nothing of EFT's ever puts that root back on its parent. So
    // after it got up the gun, and with it the muzzle its rounds leave from, stayed as far from the bot as the body had travelled. The
    // root's place on its parent is saved when the bot goes down and put back when it is handed back, for a few frames running (the
    // flinch's own undo of our last frame runs once more after that).
    private sealed class Settle
    {
        public Transform Weapon;
        public Vector3 Pos;
        public Quaternion Rot;
        public int Frames;
        // 2026-11-10: held in the hand for a moment after the hand-back (see SettleWeapon)
        public Transform Palm;
        public Vector3 OffPos;
        public Quaternion OffRot;
        public float T;
    }
    private static readonly List<Settle> Settling = new List<Settle>();

    private static void SettleWeapon(State s)
    {
        if (s.Weapon == null || !s.WeaponLocalSet) return;
        if (s.Palm != null)
        {
            // 2026-11-10: left in the hand (see the blend), and that place on its parent is what is held for the next frames
            // 2026-11-10 (user's clip, its last second at 8 frames a second: the bot is on its feet with the rifle hanging in its right
            // hand; in the next frame the rifle is level at head height, where it will be aimed from, and only over the following
            // frames do the arms come up to it: "its not coming up with his arm instead its floating above"). Once the bot is handed
            // back, EFT puts the gun where its aim has it at once, while the arms take a moment to get there. For the first 0.6 s
            // after the hand-back the gun stays in the right hand as it was held, and is let go to EFT's place over the last 0.2 s
            // of that, by which time the hand is there.
            s.Weapon.SetPositionAndRotation(s.Palm.position + s.Palm.rotation * s.WeaponOffPos, s.Palm.rotation * s.WeaponOffRot);
            Settling.Add(new Settle { Weapon = s.Weapon, Palm = s.Palm, OffPos = s.WeaponOffPos, OffRot = s.WeaponOffRot, Frames = 0 });
            return;
        }
        s.Weapon.localPosition = s.WeaponLocalPos;
        s.Weapon.localRotation = s.WeaponLocalRot;
        Settling.Add(new Settle { Weapon = s.Weapon, Pos = s.WeaponLocalPos, Rot = s.WeaponLocalRot, Frames = 4 });
    }

    internal static void ApplyRise(float dt)
    {
        for (int i = Settling.Count - 1; i >= 0; i--)
        {
            var w = Settling[i];
            if (w.Weapon != null && w.Palm != null)
            {
                w.T += dt;
                if (w.T > 0.6f) { Settling.RemoveAt(i); continue; }
                float hold = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.4f, 0.6f, w.T));
                Vector3 inHand = w.Palm.position + w.Palm.rotation * w.OffPos;
                Quaternion inHandRot = w.Palm.rotation * w.OffRot;
                // what is there now is EFT's place for it this frame (or ours from the last one, if EFT has not moved it)
                w.Weapon.SetPositionAndRotation(Vector3.Lerp(w.Weapon.position, inHand, hold), Quaternion.Slerp(w.Weapon.rotation, inHandRot, hold));
                continue;
            }
            if (w.Weapon == null || w.Frames-- <= 0) { Settling.RemoveAt(i); continue; }
            w.Weapon.localPosition = w.Pos;
            w.Weapon.localRotation = w.Rot;
        }
        if (States.Count == 0) return;
        foreach (var kv in States)
        {
            var s = kv.Value;
            if (s.Player == null) continue;
            if (s.Phase == Phase.Down)
            {
                if (!s.Remote && Time.time >= s.VolumesAt) { s.VolumesAt = Time.time + 0.1f; InsideVolumes(s, "while down"); }
                // 2026-11-10 (user, again, after a bot fell down a staircase: "their movement capsule hitbox is still where they first
                // drop"): the root has to stay where it is while the body is ours (the body's parts hang under it), but the capsule
                // need not: it is moved on the root to stand over the hips, wherever the body has got to, and put back when the bot is
                // handed back (the root is under the body by then).
                if (s.CapsuleOff && s.Cap != null && s.Cap.enabled)
                {
                    s.Cap.enabled = false;   // something of the game's switched it back on
                    if (!s.CapOffLogged) { s.CapOffLogged = true; Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {s.Player.Profile?.Nickname}: movement capsule was switched back on while down, off again"); }
                }
                if (s.CapsuleOff && !s.Remote && s.Cap != null)
                {
                    var hipsBone = s.Player.PlayerBones?.Pelvis?.Original;
                    if (hipsBone != null)
                    {
                        // 2026-11-10 (user: "scav just went flying" ... "it seems its just in this room" ... "happened again"; three
                        // launches, all under the low ceiling of one room on Factory, all starting within 0.15 s of the hit, the
                        // root carried 14-18 m with the body, and no shape found with the body inside it): the capsule was put with
                        // its BOTTOM 10 cm above the hips. For a body on the ground that is over it; for a bot still on its feet,
                        // which every knockdown is at first, it is a 1.8 m capsule starting at chest height: its top is nearly 3 m up,
                        // inside a low ceiling. EFT's mover pushes a capsule that is inside something out of it, the root and the
                        // body hanging under it go along, the capsule follows the hips up, and so on through the roof. Likely, not
                        // proven. The capsule now stands ON THE GROUND under the hips (found with a ray; 0.9 m under the hips if
                        // there is none), as a standing bot's does, and only follows sideways and down stairs.
                        Vector3 hp = hipsBone.position;
                        int groundMask = LayerMask.GetMask("Terrain", "HighPolyCollider", "LowPolyCollider");
                        float bottom = Physics.Raycast(hp + Vector3.up * 0.1f, Vector3.down, out var under, 1.7f, groundMask, QueryTriggerInteraction.Ignore)
                            ? under.point.y + 0.02f : hp.y - 0.9f;
                        Vector3 local = s.Cap.transform.InverseTransformPoint(new Vector3(hp.x, bottom, hp.z));
                        s.Cap.center = new Vector3(local.x, local.y + s.Cap.height * 0.5f, local.z);
                        if (!s.CapLogged && hp.y - bottom > 0.6f)
                        {
                            s.CapLogged = true;
                            bool roof = Physics.Raycast(hp, Vector3.up, out var roofHit, 3f, groundMask, QueryTriggerInteraction.Ignore);
                            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {Plugin.Clock} {s.Player.Profile?.Nickname}: capsule stands on the ground {hp.y - bottom:F2} m under its hips, top {bottom + s.Cap.height - hp.y:F2} m over them; " +
                                (roof ? $"ceiling {roofHit.distance:F2} m over its hips ({roofHit.collider.name}): the old place had the capsule's top {s.Cap.height + 0.1f - roofHit.distance:F2} m {(s.Cap.height + 0.1f > roofHit.distance ? "INSIDE it" : "under it")}" : "no ceiling within 3 m"));
                        }
                    }
                }
                if (s.CapsuleOff && !s.Remote && s.Cc is CharacterController over)
                {
                    var hips = s.Player.PlayerBones?.Pelvis?.Original;
                    if (hips != null)
                    {
                        Vector3 local = over.transform.InverseTransformPoint(hips.position);
                        over.center = new Vector3(local.x, local.y + over.height * 0.5f + 0.1f, local.z);
                    }
                }
                // the gun stays in the right hand (persistent: nothing else places it while down)
                // 2026-11-08 (user screenshot and "their gun to stay with them when they fall, it currently floats"): sitting put the
                // weapon ROOT on the palm (the root is not the grip) and aimed it even with the body folded over, so the gun hung in the air
                if (s.Weapon != null && s.Palm != null && s.Motion != null && s.Motion.Sitting && s.Motion.HasShooter && s.Motion.UprightToFire(out _))
                {
                    // sitting up: the grip stays in the right hand, the gun turns about it toward the shooter
                    Vector3 aim = s.Motion.ShooterPos - s.Palm.position;
                    if (aim.sqrMagnitude > 0.01f)
                    {
                        Quaternion turned = Quaternion.Slerp(s.Weapon.rotation, Quaternion.LookRotation(aim.normalized, Vector3.up) * s.AimFix, 0.3f);
                        s.Weapon.SetPositionAndRotation(s.Palm.position - turned * s.WeaponGrip, turned);
                    }
                    continue;
                }
                if (s.Weapon != null && s.Palm != null)
                {
                    // half way to the hand each frame smooths the ragdoll hand's jitter, but in a fall the gun trailed behind in the air:
                    // anything past a small jitter goes straight to the hand
                    Vector3 pos = s.Palm.position + s.Palm.rotation * s.WeaponOffPos;
                    Quaternion rot = s.Palm.rotation * s.WeaponOffRot;
                    // 2026-11-10 (user: "some guns float"; clip at 1:05: a body on its side, the rifle fixed in its hand as it was when
                    // aiming, sticking up into the air): with the hand near the ground the gun turns about its grip until it lies about
                    // level, as a held gun rests, instead of keeping the angle of the aim.
                    if (s.AimFix.w != 0f || s.AimFix.x != 0f || s.AimFix.y != 0f || s.AimFix.z != 0f)
                    {
                        Vector3 muzzle = rot * Quaternion.Inverse(s.AimFix) * Vector3.forward;
                        Vector3 flat = new Vector3(muzzle.x, 0f, muzzle.z);
                        float el = Mathf.Asin(Mathf.Clamp(muzzle.y, -1f, 1f)) * Mathf.Rad2Deg;
                        // 2026-11-10 (user: "the gun also freaks out when theyre ragdolling and trying to hold it"): the levelling was all or
                        // nothing at 0.45 m of hand height, which is where the hand of a bot going down on its knees is, so the gun
                        // flipped between its aiming angle and level. It now comes in as the hand gets lower (none at 0.55 m, all at 0.2).
                        if ((el > 10f || el < -6f) && flat.sqrMagnitude > 0.01f &&
                            Physics.Raycast(s.Palm.position + Vector3.up * 0.1f, Vector3.down, out var low, 0.65f, LayerMask.GetMask("HighPolyCollider", "LowPolyCollider", "Terrain"), QueryTriggerInteraction.Ignore))
                        {
                            float to = Mathf.Clamp(el, -6f, 10f) * Mathf.Deg2Rad;
                            Quaternion level = Quaternion.FromToRotation(muzzle, flat.normalized * Mathf.Cos(to) + Vector3.up * Mathf.Sin(to)) * rot;
                            rot = Quaternion.Slerp(rot, level, Mathf.InverseLerp(0.55f, 0.2f, low.distance - 0.1f));
                        }
                    }
                    // the grip never leaves the hand; how the gun is turned follows the hand's turning with a short lag, so a ragdoll
                    // hand's shake is not the whole rifle's (a big turn, as in a fall, still goes at once)
                    float turn = Quaternion.Angle(s.Weapon.rotation, rot);
                    rot = Quaternion.Slerp(s.Weapon.rotation, rot, turn > 40f ? 1f : 0.3f);
                    pos = s.Palm.position - rot * s.WeaponGrip;
                    s.Weapon.SetPositionAndRotation(pos, rot);
                }
                continue;
            }
            if (s.Bones == null || s.Phase == Phase.Standing) continue;
            if (s.Phase == Phase.Clip) { if (s.Up != null) ApplyClip(s); continue; }

            // how far from where it lay toward the animated pose: 0 while EFT is still going prone, then up to 1
            float w = s.BlendFrom > 0f || s.Phase == Phase.Blend
                ? Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((s.T - s.BlendFrom) / Mathf.Max(0.05f, s.BlendDur)))
                : 0f;
            if (w >= 1f) continue;

            // read the whole animated pose first: writing a parent moves its children's world rotations
            for (int i = 0; i < s.Bones.Length; i++) s.AnimRot[i] = s.Bones[i] != null ? s.Bones[i].rotation : Quaternion.identity;
            var pelvis = s.Bones[0];
            Vector3 animWeaponPos = s.Weapon != null ? s.Weapon.position : Vector3.zero;
            Quaternion animWeaponRot = s.Weapon != null ? s.Weapon.rotation : Quaternion.identity;
            // 2026-11-10: nothing of EFT's puts the gun's root back once we have moved it, so "where the animation has it" read here was
            // where we left it. Its place on its parent from before the knockdown is the animation's.
            if (s.Weapon != null && s.WeaponLocalSet && s.Weapon.parent != null)
            {
                animWeaponPos = s.Weapon.parent.TransformPoint(s.WeaponLocalPos);
                animWeaponRot = s.Weapon.parent.rotation * s.WeaponLocalRot;
            }
            Vector3 animPalmPos = s.Palm != null ? s.Palm.position : Vector3.zero;
            Quaternion animPalmRot = s.Palm != null ? s.Palm.rotation : Quaternion.identity;
            // 2026-11-10 (user screenshot: a bot on its feet, hands held as on a rifle, the rifle level in the air above its head; "right
            // before they go back to normal their gun floats above their head"): the gun's place on its parent as it was when the bot
            // went down is not where the hands are now (it stood differently then), and the blend carried the gun to it. With a hand
            // to hold it, its place is in that hand, as it was held when it went down.
            if (s.Weapon != null && s.Palm != null)
            {
                animWeaponPos = animPalmPos + animPalmRot * s.WeaponOffPos;
                animWeaponRot = animPalmRot * s.WeaponOffRot;
            }
            if (pelvis != null)
            {
                Flinch.SavePos(pelvis);
                // 2026-11-10 (same report; log: "root moved 0.5-1.6 m while getting up" on bots that stood up, whose root is no longer
                // held): the blend started from where the hips WERE in the world, so when the AI walked the root off during it, the
                // body was dragged across to it in a fraction of a second. Where it started from now travels with the root.
                Vector3 from = s.LayPelvis;
                if (s.NoHold && !s.Remote && s.UpRoot != Vector3.zero) from += s.Player.Position - s.UpRoot;
                pelvis.position = Vector3.Lerp(from, pelvis.position, w);
            }
            for (int i = 0; i < s.Bones.Length; i++)
            {
                var t = s.Bones[i];
                if (t == null) continue;
                Flinch.SaveRot(t);
                t.rotation = Quaternion.Slerp(s.LayRot[i], s.AnimRot[i], w);
            }
            if (s.Weapon != null)
            {
                Flinch.SavePos(s.Weapon);
                Flinch.SaveRot(s.Weapon);
                if (s.Palm != null) GunInHand(s, animPalmPos, animPalmRot, animWeaponPos, animWeaponRot, w);
                else s.Weapon.SetPositionAndRotation(Vector3.Lerp(s.WeaponLayPos, animWeaponPos, w), Quaternion.Slerp(s.WeaponLayRot, animWeaponRot, w));
            }
        }
    }

    // 2026-11-08 (user: "their gun sometimes moves away from their hand when theyre down, then it floats back to them weirdly"): between
    // lying and EFT's pose the gun went in a straight line while the hand swung in an arc around the shoulder, so they parted half way
    // and met again at the end. The gun is now placed from the hand it is in; only how it sits in that hand blends.
    // Call after the bones are written; the anim* values are from before.
    private static void GunInHand(State s, Vector3 animPalmPos, Quaternion animPalmRot, Vector3 animPos, Quaternion animRot, float w)
    {
        Quaternion inv = Quaternion.Inverse(animPalmRot);
        Vector3 off = Vector3.Lerp(s.WeaponOffPos, inv * (animPos - animPalmPos), w);
        Quaternion offRot = Quaternion.Slerp(s.WeaponOffRot, inv * animRot, w);
        s.Weapon.SetPositionAndRotation(s.Palm.position + s.Palm.rotation * off, s.Palm.rotation * offRot);
    }

    // Sitting: short bursts at the shooter while there is a clear line from the gun to him.
    private static void SitFire(State s)
    {
        var fc = s.Player.HandsController as Player.FirearmController;
        if (fc == null || s.Motion == null) return;
        float now = Time.time;
        if (s.TriggerHeld && now >= s.TriggerUntil)
        {
            s.TriggerHeld = false;
            fc.SetTriggerPressed(false);
        }
        if (!s.Motion.Sitting || !s.Motion.HasShooter || s.TriggerHeld || now < s.NextBurst || s.Weapon == null) return;
        s.NextBurst = now + 0.7f + (float)_rnd.NextDouble() * 0.7f;
        Vector3 from = s.Weapon.position, to = s.Motion.ShooterPos;
        // 0.16.0: only sitting up (not slumped over, head not on the ground) with the muzzle on the shooter
        if (!s.Motion.UprightToFire(out string why))
        {
            if (Plugin.VerboseLog.Value || s.HoldLogs++ < 4) Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {s.Player.Profile?.Nickname}: holds fire, {why}");
            return;
        }
        Vector3 muzzle = s.Weapon.rotation * Quaternion.Inverse(s.AimFix) * Vector3.forward;
        float off = Vector3.Angle(muzzle, to - from);
        if (off > 20f)
        {
            if (Plugin.VerboseLog.Value || s.HoldLogs++ < 4) Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {s.Player.Profile?.Nickname}: holds fire, gun {off:F0} deg off the shooter");
            return;
        }
        if (Physics.Linecast(from, to, LayerMask.GetMask("HighPolyCollider", "LowPolyCollider", "Terrain"), QueryTriggerInteraction.Ignore))
        {
            if (Plugin.VerboseLog.Value || s.HoldLogs++ < 4) Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {s.Player.Profile?.Nickname}: holds fire, no clear line to the shooter");
            return;
        }
        // 2026-11-08: a bot's rounds follow where it LOOKS (AIFirearmController.WeaponDirection = Player.LookDirection), not the gun model
        Vector3 toShooter = (to - from).normalized;
        s.Player.Rotation = new Vector2(Mathf.Atan2(toShooter.x, toShooter.z) * Mathf.Rad2Deg, -Mathf.Asin(Mathf.Clamp(toShooter.y, -1f, 1f)) * Mathf.Rad2Deg);
        s.TriggerHeld = true;
        s.TriggerUntil = now + 0.12f + (float)_rnd.NextDouble() * 0.13f;
        OwnPress = true;
        try { fc.SetTriggerPressed(true); }
        finally { OwnPress = false; }
        s.Bursts++;
        if (s.Bursts <= 3 || Plugin.VerboseLog.Value)
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {s.Player.Profile?.Nickname}: firing from the ground (burst {s.Bursts})");
    }

    // 2026-11-08 (user: "they still cant shoot while down"; log: two bots lay 14-15 s with their trigger free and nothing shows they ever
    // fired; SAIN's decisions heal or run, and with the mover paused and steering free it never got round to it): lying in EFT's prone,
    // it turns to its enemy and fires short bursts itself. Hands busy (meds, a reload) come first, so it heals or reloads, then shoots.
    private static void DownedFire(State s)
    {
        var p = s.Player;
        float now = Time.time;
        if (s.TriggerHeld && now >= s.TriggerUntil) ReleaseTrigger(s);
        var fc = p.HandsController as Player.FirearmController;
        if (fc == null) { s.Aiming = false; DownedHold(s, now, "hands busy"); return; }
        if (!DownedTarget(s, out Vector3 to)) { s.Aiming = false; DownedHold(s, now, "no enemy known"); return; }
        var muzzle = p.PlayerBones?.Fireport?.Original;
        Vector3 from = muzzle != null ? muzzle.position : p.Position + Vector3.up * 0.3f;
        Vector3 dir = to - from;
        if (dir.sqrMagnitude < 0.25f) return;
        dir.Normalize();

        // turns to it at a body's pace, and is not a laser: a new small miss now and then
        s.Aiming = true;
        if (now >= s.NextSpread)
        {
            s.NextSpread = now + 0.6f;
            s.Spread = new Vector2(((float)_rnd.NextDouble() - 0.5f) * 5f, ((float)_rnd.NextDouble() - 0.5f) * 3f);
        }
        float yaw = Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg + s.Spread.x;
        float pitch = -Mathf.Asin(Mathf.Clamp(dir.y, -1f, 1f)) * Mathf.Rad2Deg + s.Spread.y;
        Vector2 cur = p.Rotation;
        p.Rotation = new Vector2(Mathf.MoveTowardsAngle(cur.x, yaw, 140f * Time.deltaTime), Mathf.MoveTowardsAngle(cur.y, pitch, 90f * Time.deltaTime));

        if (s.TriggerHeld || now < s.NextBurst) return;
        s.NextBurst = now + 0.7f + (float)_rnd.NextDouble() * 0.8f;
        float off = Vector3.Angle(p.LookDirection, dir);
        if (off > 12f) { DownedHold(s, now, $"still turning, {off:F0} deg off"); return; }
        var wm = p.AIData?.BotOwner?.WeaponManager;
        if (wm != null && wm.Reload != null)
        {
            if (wm.Reload.Reloading) { DownedHold(s, now, "reloading"); return; }
            if (!wm.HaveBullets) { wm.Reload.TryReload(); DownedHold(s, now, "out of rounds, reloads"); return; }
        }
        if (Physics.Linecast(from + Vector3.up * 0.05f, to, LayerMask.GetMask("HighPolyCollider", "LowPolyCollider", "Terrain"), QueryTriggerInteraction.Ignore))
        {
            DownedHold(s, now, "no clear line to its enemy");
            return;
        }
        s.TriggerHeld = true;
        s.TriggerUntil = now + 0.12f + (float)_rnd.NextDouble() * 0.2f;
        OwnPress = true;
        try { fc.SetTriggerPressed(true); }
        finally { OwnPress = false; }
        s.Bursts++;
        if (s.Bursts <= 3 || Plugin.VerboseLog.Value)
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {p.Profile?.Nickname}: firing from prone (burst {s.Bursts}, {Vector3.Distance(from, to):F0} m, {off:F0} deg off)");
    }

    private static void DownedHold(State s, float now, string why)
    {
        if (now < s.NextBurst && why == "hands busy") return;
        if (why == "hands busy") s.NextBurst = now + 1f;
        if (Plugin.VerboseLog.Value || s.HoldLogs++ < 6) Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {s.Player.Profile?.Nickname}: prone, holds fire: {why}");
    }

    // what the AI is fighting, else whoever knocked it down, else where that shot came from
    private static bool DownedTarget(State s, out Vector3 to)
    {
        to = Vector3.zero;
        var goal = s.Player.AIData?.BotOwner?.Memory?.GoalEnemy;
        if (goal != null && goal.Person != null && goal.Person.HealthController != null && goal.Person.HealthController.IsAlive)
        {
            to = goal.Person.Position + Vector3.up * 1.1f;
            try { to = goal.GetPartToShoot(); } catch { /* its own idea of a part: the body height above will do */ }
            return true;
        }
        if (s.Shooter != null && s.Shooter.HealthController != null && s.Shooter.HealthController.IsAlive)
        {
            to = s.Shooter.Position + Vector3.up * 1.1f;
            return true;
        }
        if (s.Motion != null && s.Motion.HasShooter)
        {
            to = s.Motion.ShooterPos;
            return true;
        }
        return false;
    }

    private static bool _loggedCapsule;
    private const bool CapsuleColliderFollow = true;   // 2026-11-10 15:5x: back on: the 15:40 session ran with it (log: "the capsule follows the body"), 6 knockdowns, no crash

    // 2026-11-10 (user: "scav just went flying", then with a second screenshot of two bodies up at the windows: "it seems its just in
    // this room they start flying when knocked down"; log: hips 0.33 m up 0.15 s after the hit with every speed held, got up 14 m
    // away with no ground under it): bodies moved with their speeds held to nothing are being moved by the physics engine pushing
    // them OUT of a shape they are inside of. A living bot's hit colliders do not collide with the world; we switch that on for the
    // three world layers while it is down (or it falls through the floor), and in that room one of those layers has a solid shape
    // filling space that bots walk through. The engine then pushes the body out of it, metres, through the wall.
    // Rule: a world shape that has the CENTRE of one of the body's parts inside it is not a wall (the part would already be
    // through it); this body stops colliding with that shape for good. Looked at when it is hit and ten times a second while down.
    // (Only boxes, spheres, capsules and convex meshes have an inside; a hollow triangle mesh, like the floor, never counts.)
    // 2026-11-10 20:5x FOUND (contact probe, log 20:50:59 on): the shapes are the map's spawn zones, "PMCspawn_exp_Area_03_D (1..5)":
    // solid SphereColliders 40 m across on the layer "Triggers", centred under the floor of that part of Factory. Five bodies in a
    // row left along the line from a sphere's centre through where they stood and met the sphere's surface exactly 20 m out. The
    // first version of this rule looked on the three world layers only, so it never saw them. It now looks on every layer the
    // body's own layer collides with, and leaves alone anything that has a physics body of its own (other people, doors, loot).
    private static readonly Collider[] VolumeHits = new Collider[64];
    private static int _volumeLogs;
    private static void InsideVolumes(State s, string when)
    {
        try
        {
            int own = -1;
            foreach (var rb in s.Bodies) if (rb != null) { own = rb.gameObject.layer; break; }
            if (own < 0) return;
            int mask = 0;
            for (int l = 0; l < 32; l++) if (!Physics.GetIgnoreLayerCollision(own, l)) mask |= 1 << l;
            if (mask == 0) return;
            // 2026-11-10 21:0x (log 21:02: the spheres were found and ignored "at the hit", and the body flew 13 m all the same; on the
            // next bot Spine2 still touched a sphere that had been ignored): the ignore was set only for colliders on the same
            // object as each physics body; the body also has colliders on objects under those. Now: EVERY collider under the
            // player, and set again on every pass (ten times a second), since Unity forgets it when a collider is switched
            // off and on.
            if (s.AllCols == null && s.Player != null) s.AllCols = s.Player.GetComponentsInChildren<Collider>(true);
            if (s.AllCols != null)
                foreach (var known in s.Volumes)
                {
                    if (known == null) continue;
                    foreach (var c in s.AllCols)
                        if (c != null && c != known) Physics.IgnoreCollision(c, known, true);
                }
            int before = s.Volumes.Count;
            foreach (var rb in s.Bodies)
            {
                if (rb == null) continue;
                Vector3 at = rb.worldCenterOfMass;
                int n = Physics.OverlapSphereNonAlloc(at, 0.03f, VolumeHits, mask, QueryTriggerInteraction.Ignore);
                for (int i = 0; i < n; i++)
                {
                    var w = VolumeHits[i];
                    if (w == null || s.Volumes.Contains(w) || w.attachedRigidbody != null) continue;
                    if (w is MeshCollider mesh && !mesh.convex) continue;
                    if (!(w is BoxCollider || w is SphereCollider || w is CapsuleCollider || w is MeshCollider)) continue;
                    if ((w.ClosestPoint(at) - at).sqrMagnitude > 1e-8f) continue;   // the centre is not inside it
                    s.Volumes.Add(w);
                    if (_volumeLogs++ < 40)
                        Plugin.Log.LogWarning($"[EuphoriaStylePhysics] {Plugin.Clock} {s.Player?.Profile?.Nickname}: {rb.name} is inside the world shape \"{w.name}\" " +
                            $"({w.GetType().Name}, layer {LayerMask.LayerToName(w.gameObject.layer)}, {w.bounds.size.x:F1} x {w.bounds.size.y:F1} x {w.bounds.size.z:F1} m, under {w.transform.parent?.name}) {when}: " +
                            "it would be pushed out of it, so this body does not collide with it any more");
                }
            }
            if (s.AllCols != null)
                for (int k = before; k < s.Volumes.Count; k++)
                    foreach (var c in s.AllCols)
                        if (c != null && c != s.Volumes[k]) Physics.IgnoreCollision(c, s.Volumes[k], true);
            if (s.Volumes.Count > before && _volumeLogs < 40)
                Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {s.Player?.Profile?.Nickname}: {s.Volumes.Count - before} shape(s) ignored by all {s.AllCols?.Length ?? 0} colliders under it");
        }
        catch (Exception e) { if (_volumeLogs++ < 40) Plugin.Log.LogWarning($"[EuphoriaStylePhysics] inside-a-shape check failed: {e.Message}"); }
    }

    private static void WorldOn(State s, int hitLayer)
    {
        s.WorldOn = true;
        if (_worldUsers++ > 0) return;
        _worldPairs.Clear();
        foreach (var name in new[] { "Terrain", "HighPolyCollider", "LowPolyCollider" })
        {
            int w = LayerMask.NameToLayer(name);
            if (w < 0 || !Physics.GetIgnoreLayerCollision(hitLayer, w)) continue;
            Physics.IgnoreLayerCollision(hitLayer, w, false);
            _worldPairs.Add((hitLayer, w));
        }
        Plugin.Log.LogInfo($"[EuphoriaStylePhysics] knockdown: {LayerMask.LayerToName(hitLayer)} now collides with {_worldPairs.Count} world layer(s) while bots are down");
    }

    private static void WorldOff(State s)
    {
        if (!s.WorldOn) return;
        s.WorldOn = false;
        if (--_worldUsers > 0) return;
        _worldUsers = 0;
        foreach (var (a, b) in _worldPairs) Physics.IgnoreLayerCollision(a, b, true);
        _worldPairs.Clear();
    }

    private static Vector3? ShooterOf(DamageInfo info)
    {
        try
        {
            var who = info.Player?.iPlayer;
            if (who != null) return who.Position + Vector3.up * 1.4f;
        }
        catch { }
        return null;
    }

    private static void Unsupport(State s)
    {
        if (!s.Supported) return;   // once only: a second call would take a corpse's own registrations
        s.Supported = false;
        foreach (var rb in s.Bodies)
            if (rb != null) PhysicsExtensions.UpdateController.UnsupportRigidbody(rb);
    }

    private static void RestoreSpeed(State s, MovementContext mc)
    {
        if (!s.SpeedTouched || mc == null) return;
        s.SpeedTouched = false;
        try { mc.PlayerAnimatorTransitionSpeed = mc.TransitionSpeed; } catch { }
    }

    // a leg destroyed, or below the set share of its health
    private static bool LegBad(Player p)
    {
        var hc = p.HealthController;
        if (hc == null) return false;
        foreach (var leg in new[] { EBodyPart.LeftLeg, EBodyPart.RightLeg })
        {
            if (hc.IsBodyPartDestroyed(leg)) return true;
            var h = hc.GetBodyPartHealth(leg);
            if (h.Maximum > 0f && h.Current / h.Maximum < Plugin.StayDownLegHealth.Value) return true;
        }
        return false;
    }

    private static void Say(Player p, EPhraseTrigger what)
    {
        if (!Plugin.KnockdownVoice.Value || p == null || p.Speaker == null) return;
        try { p.Speaker.Play(what, p.HealthStatus, true); }
        catch (Exception e) { Plugin.Log.LogWarning($"[EuphoriaStylePhysics] voice line failed: {e.Message}"); }
    }

    private static void Collect(Transform t, List<Transform> into)
    {
        into.Add(t);
        foreach (Transform c in t) Collect(c, into);
    }

    private static void Fail(Player p, Exception e)
    {
        _errors++;
        Plugin.Log.LogError($"[EuphoriaStylePhysics] knockdown failed ({_errors}{(_errors > 20 ? ", knockdowns off for this session" : "")}): {e}");
        if (p != null && States.TryGetValue(p, out var s))
        {
            States.Remove(p);
            try
            {
                if (s.Motion != null) s.Motion.Abort();
                Unsupport(s);
                foreach (var rb in s.Bodies)
                    if (rb != null) rb.isKinematic = true;
                WorldOff(s);
                Restore(s);
            }
            catch (Exception e2) { Plugin.Log.LogError($"[EuphoriaStylePhysics] knockdown clean-up failed: {e2}"); }
        }
    }
}
