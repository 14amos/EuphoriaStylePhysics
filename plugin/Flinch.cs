using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using EFT.Ballistics;
using EFT.InventoryLogic;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;

namespace EuphoriaStylePhysics;

// Living hit flinch: each hit spins the spine chain (and a hit leg) on damped springs around the point the round pushed.
// The spring rotations are put on the bones after every LateUpdate, right before Unity skins the meshes, and taken off
// again at the very start of the next frame, so the game itself (AI, aiming, fireports, hit colliders, physics) never
// sees them: purely visual, on top of EFT's own HitReaction.
internal static class Flinch
{
    private struct ApplyStep { }
    private struct UndoStep { }

    private sealed class Bone
    {
        public Transform T;
        public int Parent = -1;     // index in the rig, -1 for the pelvis
        public float Wn;
        public float Max = 0.6f;
        public bool Torso;           // 0.17.5: pelvis, spine, neck, head: a hit tips the bone's top the way the round went     // largest bend, rad
        public Vector3 Theta, Omega; // rotation vector (rad, world space) and its rate
        public Vector3 Hold;         // 0.16.1: where the spring rests this frame (a held lean); zero = the animated pose
    }

    private sealed class Rig
    {
        public Player Player;
        public readonly List<Bone> Bones = new List<Bone>();
        public int Pelvis = -1, Spine1 = -1, Spine2 = -1, Spine3 = -1, Neck = -1, Head = -1, ThighL = -1, ThighR = -1, CalfL = -1, CalfR = -1;
        public int UpperL = -1, UpperR = -1, ForeL = -1, ForeR = -1;
        public float Quiet;
        public Vector3 LastPoint;
        public float LastHitAt;
        public Cloth[] Cloths;   // 2026-11-10: see TouchCloth
        public bool ClothLooked;
    }

    // 2026-11-10 (user's clip: a long pale thing on a scav's head stretching and whipping about while it flinches; "look at the thing
    // on the scavs head ... and the flinches can we fix that too"): the flinch turns the head for the picture and turns it back before
    // the next frame, every frame. Anything on that bot simulated as cloth sees its anchor snap away and back twice a frame and is
    // thrown about by it. Cloth on a flinching bot is told, after each of those two moves, that its anchor did not move.
    // Whether the thing in the clip IS cloth is not known: the log says what was found on the first flinch of each bot.
    private static readonly List<Cloth> ClothTouched = new List<Cloth>(8);
    private static int _clothLogged;

    private static void TouchCloth(Rig rig, Player p)
    {
        if (!rig.ClothLooked)
        {
            rig.ClothLooked = true;
            try { rig.Cloths = p.GetComponentsInChildren<Cloth>(true); } catch { rig.Cloths = null; }
            if (rig.Cloths != null && rig.Cloths.Length > 0 && _clothLogged++ < 12)
                Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {p.Profile?.Nickname}: {rig.Cloths.Length} cloth part(s) on it ({rig.Cloths[0].name})");
        }
        if (rig.Cloths == null) return;
        foreach (var c in rig.Cloths) if (c != null && c.enabled) ClothTouched.Add(c);
    }

    private static void CalmCloth(bool clear)
    {
        // 2026-11-10: no longer told to hold still (that left it behind the head); it now sees the flinched head itself (Install)
        if (clear) ClothTouched.Clear();
        if (ClothTouched.Count >= 0) return;
        for (int i = 0; i < ClothTouched.Count; i++)
        {
            var c = ClothTouched[i];
            if (c != null) c.ClearTransformMotion();
        }
        if (clear) ClothTouched.Clear();
    }

    private const float SubStep = 1f / 120f;
    // 2026-11-06: Euphoria v2 (shotSnap unSnapRatio 0.7): less damping, so the snap swings back further before it settles.
    // Euphoria v1 and Custom keep 0.4.
    private static float Zeta => Plugin.V2Extras ? 0.25f : 0.4f;

    private static readonly Dictionary<Player, Rig> Rigs = new Dictionary<Player, Rig>();
    private static readonly List<KeyValuePair<Transform, Quaternion>> Saved = new List<KeyValuePair<Transform, Quaternion>>(64);
    private static readonly List<KeyValuePair<Transform, Vector3>> SavedPos = new List<KeyValuePair<Transform, Vector3>>(8);

    // For other visual-only writers in this step (Knockdown's blend back): remember a bone so Undo puts it back.
    internal static void SaveRot(Transform t) => Saved.Add(new KeyValuePair<Transform, Quaternion>(t, t.localRotation));
    internal static void SavePos(Transform t) => SavedPos.Add(new KeyValuePair<Transform, Vector3>(t, t.localPosition));
    private static readonly List<Player> Drop = new List<Player>();
    private static float _lastCheck;
    private static bool _noLoop;   // 0.17.5: the player loop could not be set up this session (was saved as Hit flinch = false)
    private static bool SpringsOn => Plugin.FlinchEnabled.Value || Plugin.BlastFlinch.Value;   // 0.17.5: Explosion flinch has its own switch
    private static int _hits, _errors;

    // ---------------------------------------------------------------- player loop

    internal static void Install()
    {
        try
        {
            var root = PlayerLoop.GetCurrentPlayerLoop();
            if (Has(root, typeof(ApplyStep))) return;
            bool undo = Insert(ref root, typeof(EarlyUpdate), null, new PlayerLoopSystem { type = typeof(UndoStep), updateDelegate = Undo });
            // 2026-11-10 (user, after cloth was told to hold still: "cloth didnt move but the head did, so the head went through the
            // cloth"): that was the fault all along, not a cure. Unity reads where cloth's anchors are (PhysicsSkinnedClothBeginUpdate)
            // BEFORE it updates the skinned meshes, and the flinch was applied in between: the cloth was simulated on the head where
            // the animation had it, the head was drawn where the flinch put it. The flinch now goes in before cloth looks, when that
            // step comes before the meshes (it does in this Unity); cloth then hangs from the head it is drawn on.
            Type before = typeof(PostLateUpdate.UpdateAllSkinnedMeshes);
            foreach (var ph in root.subSystemList)
            {
                if (ph.type != typeof(PostLateUpdate) || ph.subSystemList == null) continue;
                int iCloth = Array.FindIndex(ph.subSystemList, x => x.type == typeof(PostLateUpdate.PhysicsSkinnedClothBeginUpdate));
                int iSkin = Array.FindIndex(ph.subSystemList, x => x.type == typeof(PostLateUpdate.UpdateAllSkinnedMeshes));
                if (iCloth >= 0 && (iSkin < 0 || iCloth < iSkin)) before = typeof(PostLateUpdate.PhysicsSkinnedClothBeginUpdate);
            }
            bool apply = Insert(ref root, typeof(PostLateUpdate), before,
                new PlayerLoopSystem { type = typeof(ApplyStep), updateDelegate = Apply });
            PlayerLoop.SetPlayerLoop(root);
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] flinch steps in the player loop: undo at EarlyUpdate start {undo}, apply before " +
                               $"{before.Name} {apply}");
        }
        catch (Exception e)
        {
            Plugin.Log.LogError($"[EuphoriaStylePhysics] player loop install failed, no hit flinch this session: {e}");
            _noLoop = true;   // 0.17.5: was saved as Hit flinch = false, silently off on every later launch
        }
    }

    // Another mod (or the game) may set its own player loop later: put ours back.
    internal static void KeepInstalled()
    {
        if (Time.unscaledTime - _lastCheck < 1f) return;   // 0.17.5: was 5 s: another mod swaps the loop now and then
        _lastCheck = Time.unscaledTime;
        if (_noLoop || Has(PlayerLoop.GetCurrentPlayerLoop(), typeof(ApplyStep))) return;
        Undo();   // 2026-11-07 (review): always, or a pose left by the last Apply stays on the bones while the springs are off
        if (!SpringsOn) return;
        Plugin.Log.LogWarning("[EuphoriaStylePhysics] flinch steps were gone from the player loop (replaced by someone), putting them back");
        Install();
    }

    private static bool Has(PlayerLoopSystem sys, Type t)
    {
        if (sys.type == t) return true;
        if (sys.subSystemList == null) return false;
        foreach (var s in sys.subSystemList)
            if (Has(s, t)) return true;
        return false;
    }

    // Puts `add` into the phase `phase`, before `before` (or first when null / not found).
    private static bool Insert(ref PlayerLoopSystem root, Type phase, Type before, PlayerLoopSystem add)
    {
        for (int i = 0; i < root.subSystemList.Length; i++)
        {
            if (root.subSystemList[i].type != phase) continue;
            var p = root.subSystemList[i];
            var list = new List<PlayerLoopSystem>(p.subSystemList ?? new PlayerLoopSystem[0]);
            int at = before == null ? 0 : list.FindIndex(s => s.type == before);
            bool found = before == null || at >= 0;
            list.Insert(at < 0 ? 0 : at, add);
            p.subSystemList = list.ToArray();
            root.subSystemList[i] = p;
            return found;
        }
        return false;
    }

    // ---------------------------------------------------------------- hits

    internal static void OnHit(Player player, DamageInfo shot, EBodyPart part)
    {
        if (player == null || player.IsYourPlayer || player.HealthController == null || !player.HealthController.IsAlive) return;
        if (_noLoop || _errors > 20 || Knockdown.IsActive(player)) return;
        var cam = Camera.main;
        if (cam != null && (cam.transform.position - player.Position).sqrMagnitude > Plugin.FlinchMaxDistance.Value * Plugin.FlinchMaxDistance.Value) return;
        Vector3 dir = shot.Direction;
        if (dir.sqrMagnitude < 1e-6f || shot.HitPoint == Vector3.zero) return;
        dir.Normalize();

        if (!Rigs.TryGetValue(player, out var rig))
        {
            rig = Build(player);
            if (rig == null) return;
            Rigs[player] = rig;
        }
        // Fika may report one hit twice (the shooter's own hit, then the host's damage packet)
        if (Time.time - rig.LastHitAt < 0.25f && (rig.LastPoint - shot.HitPoint).sqrMagnitude < 0.0025f) return;
        rig.LastHitAt = Time.time;
        rig.LastPoint = shot.HitPoint;

        int hit = part switch
        {
            EBodyPart.Head => rig.Head,
            EBodyPart.LeftArm when Plugin.FlinchArms.Value => Lower(rig, rig.UpperL, rig.ForeL, shot.HitPoint),
            EBodyPart.RightArm when Plugin.FlinchArms.Value => Lower(rig, rig.UpperR, rig.ForeR, shot.HitPoint),
            EBodyPart.Chest or EBodyPart.LeftArm or EBodyPart.RightArm => rig.Spine3,
            EBodyPart.Stomach => rig.Spine1,
            EBodyPart.LeftLeg => Lower(rig, rig.ThighL, rig.CalfL, shot.HitPoint),
            EBodyPart.RightLeg => Lower(rig, rig.ThighR, rig.CalfR, shot.HitPoint),
            _ => rig.Spine2
        };
        if (hit < 0) hit = rig.Spine3 >= 0 ? rig.Spine3 : rig.Pelvis;
        if (hit < 0) return;

        bool melee = (shot.DamageType & (EDamageType.Melee | EDamageType.Blunt)) != 0;
        // 0.17.5 (user: "does hit flinch do anything at all?"): shot.Damage is what got through the armor, 0 for a blocked round,
        // so armored chests barely moved. The round hits just as hard either way: scale by the ammo's own damage.
        float dmg = RoundDamage(shot);
        float s = Plugin.FlinchScale.Value * Mathf.Clamp(0.35f + dmg / 50f, 0.35f, 1.6f) * (melee ? 0.8f : 1f);
        float gain = 7f * s * (hit == rig.Head && Plugin.FlinchHeadSnap.Value ? 1.4f : 1f), fall = 1f;
        Vector3 up = player.Transform.up;
        for (int i = hit, guard = 0; i >= 0 && guard < 16; i = rig.Bones[i].Parent, guard++)
        {
            var b = rig.Bones[i];
            Vector3 r = shot.HitPoint - b.T.position;
            Vector3 axis;
            if (b.Torso)
            {
                // 0.17.5: the old lever (hit point x direction) bent a bone whose pivot sat above the hit point TOWARD the shooter
                // while its parents bent away: an S that cancelled on screen. The whole chain tips the way the round went (as the
                // blast does), plus a twist about the spine from how far off-centre the round landed.
                Vector3 tip = Vector3.Cross(up, dir);
                Vector3 lat = r - up * Vector3.Dot(r, up) - dir * Vector3.Dot(r, dir);
                Vector3 twist = Vector3.Cross(lat, dir) / 0.15f;   // full twist 15 cm off the bone's line
                if (twist.sqrMagnitude > 1f) twist.Normalize();
                axis = tip + twist;
            }
            else axis = Vector3.Cross(r, dir);   // a limb hangs from its joint: the round pushes the hit point along its way
            if (axis.sqrMagnitude > 1e-6f) b.Omega += axis.normalized * (gain * fall);
            fall *= 0.6f;
        }
        // whiplash: the head lags behind a torso hit
        if (Plugin.FlinchWhiplash.Value && rig.Head >= 0 && hit != rig.Head && part is EBodyPart.Chest or EBodyPart.Stomach)
        {
            var h = rig.Bones[rig.Head];
            Vector3 axis = Vector3.Cross(Vector3.up, dir);
            if (axis.sqrMagnitude > 1e-6f) h.Omega -= axis.normalized * (0.35f * gain);
        }
        // a leg hit: the knee gives for a moment (no hip drop: the feet hang off the pelvis and would sink into the floor)
        if (Plugin.FlinchLegDip.Value && part is EBodyPart.LeftLeg or EBodyPart.RightLeg)
        {
            Vector3 fwd = player.Transform.rotation * Vector3.forward;
            fwd.y = 0f;
            Vector3 right = fwd.sqrMagnitude > 1e-6f ? Vector3.Cross(Vector3.up, fwd.normalized) : Vector3.right;
            bool left = part == EBodyPart.LeftLeg;
            int calf = left ? rig.CalfL : rig.CalfR, thigh = left ? rig.ThighL : rig.ThighR;
            if (calf >= 0) rig.Bones[calf].Omega += right * (2.5f * s);    // foot back = knee bends
            if (thigh >= 0) rig.Bones[thigh].Omega -= right * (1.2f * s);  // knee forward
        }
        rig.Quiet = 0f;

        _hits++;
        if (Plugin.VerboseLog.Value || _hits <= 3)
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] flinch #{_hits}: {player.Profile?.Nickname} {part} on {rig.Bones[hit].T.name}, " +
                               $"dmg {shot.Damage:F0} {shot.DamageType}, strength {s:F2}");
    }

    // the round's own damage (its ammo template), or what got through when the ammo is not known
    private static readonly Dictionary<string, float> AmmoDamage = new Dictionary<string, float>();
    internal static float RoundDamage(DamageInfo shot)
    {
        float through = shot.Damage;
        string id = shot.SourceId;
        if (string.IsNullOrEmpty(id)) return through;
        if (!AmmoDamage.TryGetValue(id, out float round))
        {
            round = 0f;
            try
            {
                if (Singleton<ItemFactory>.Instantiated && Singleton<ItemFactory>.Instance.ItemTemplates.TryGetValue(id, out var t) &&
                    t is AmmoTemplate ammo)
                    round = ammo.Damage;
            }
            catch (Exception e) { Plugin.Log.LogWarning($"[EuphoriaStylePhysics] ammo template {id} not read: {e.Message}"); }
            AmmoDamage[id] = round;
        }
        return Mathf.Max(through, round);
    }

    // An explosion the player survives: the spine and head recoil away from it, the knees give a little.
    internal static bool OnBlast(Player player, Vector3 at, float strength)
    {
        if (player == null || player.IsYourPlayer || player.HealthController == null || !player.HealthController.IsAlive || strength <= 0.05f) return false;
        if (Knockdown.IsActive(player)) return false;
        if (_noLoop || _errors > 20) return false;
        var cam = Camera.main;
        if (cam != null && (cam.transform.position - player.Position).sqrMagnitude > Plugin.FlinchMaxDistance.Value * Plugin.FlinchMaxDistance.Value) return false;
        if (!Rigs.TryGetValue(player, out var rig))
        {
            rig = Build(player);
            if (rig == null) return false;
            Rigs[player] = rig;
        }
        Vector3 away = player.Position - at;
        away.y = 0f;
        if (away.sqrMagnitude < 1e-4f) away = player.Transform.rotation * Vector3.back;
        away.Normalize();
        Vector3 axis = Vector3.Cross(Vector3.up, away);   // turning about this tips "up" toward "away"
        float s = strength * Plugin.FlinchScale.Value;
        void Spin(int i, float rad) { if (i >= 0) rig.Bones[i].Omega += axis * rad; }
        Spin(rig.Spine1, 3f * s);
        Spin(rig.Spine2, 3f * s);
        Spin(rig.Spine3, 4f * s);
        Spin(rig.Head, 6f * s);
        Vector3 fwd = player.Transform.rotation * Vector3.forward;
        fwd.y = 0f;
        Vector3 right = fwd.sqrMagnitude > 1e-6f ? Vector3.Cross(Vector3.up, fwd.normalized) : Vector3.right;
        if (rig.CalfL >= 0) rig.Bones[rig.CalfL].Omega += right * (1.5f * s);
        if (rig.CalfR >= 0) rig.Bones[rig.CalfR].Omega += right * (1.5f * s);
        rig.Quiet = 0f;
        if (Plugin.VerboseLog.Value)
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] blast flinch: {player.Profile?.Nickname} strength {s:F2}");
        return true;
    }

    private static int Lower(Rig rig, int thigh, int calf, Vector3 p)
    {
        if (thigh < 0) return calf;
        if (calf < 0) return thigh;
        return (p - rig.Bones[calf].T.position).sqrMagnitude < (p - rig.Bones[thigh].T.position).sqrMagnitude ? calf : thigh;
    }

    private static Rig Build(Player player)
    {
        var pb = player.PlayerBones;
        if (pb == null) return null;
        var rig = new Rig { Player = player };
        Transform pelvis = pb.Pelvis?.Original;
        Transform spine1 = pb.Spine1;
        Transform spine3 = pb.Spine3?.Original;
        Transform spine2 = spine1 != null ? Find(spine1, "spine2") : null;
        Transform neck = pb.Neck;
        Transform head = pb.Head?.Original;
        Transform thighL = pb.LeftThigh1?.Original, thighR = pb.RightThigh1?.Original;
        if (pelvis == null || spine3 == null)
        {
            Plugin.Log.LogWarning($"[EuphoriaStylePhysics] {player.Profile?.Nickname}: pelvis/spine bones not found, no flinch");
            return null;
        }
        rig.Pelvis = Add(rig, pelvis, -1, 12f, torso: true);
        rig.Spine1 = Add(rig, spine1, rig.Pelvis, 13f, torso: true);
        rig.Spine2 = Add(rig, spine2, Last(rig.Spine1, rig.Pelvis), 13f, torso: true);
        rig.Spine3 = Add(rig, spine3, Last(rig.Spine2, rig.Spine1, rig.Pelvis), 13f, torso: true);
        rig.Neck = Add(rig, neck, rig.Spine3, 11f, torso: true);
        rig.Head = Add(rig, head, Last(rig.Neck, rig.Spine3), 11f, torso: true);
        rig.ThighL = Add(rig, thighL, rig.Pelvis, 16f);
        rig.ThighR = Add(rig, thighR, rig.Pelvis, 16f);
        rig.CalfL = Add(rig, thighL != null ? Find(thighL, "calf") : null, rig.ThighL, 16f);
        rig.CalfR = Add(rig, thighR != null ? Find(thighR, "calf") : null, rig.ThighR, 16f);
        // arms last: a child bone comes after its parents in the list, and the arms hang off the upper spine
        Transform upL = null, upR = null, foL = null, foR = null;
        foreach (var t in pb.Upperarms ?? new Transform[0])
            if (t != null) { string n = t.name.ToLowerInvariant(); if (n.Contains("lupperarm")) upL = t; else if (n.Contains("rupperarm")) upR = t; }
        foreach (var t in pb.Forearms ?? new Transform[0])
            if (t != null) { string n = t.name.ToLowerInvariant(); if (n.Contains("lforearm")) foL = t; else if (n.Contains("rforearm")) foR = t; }
        rig.UpperL = Add(rig, upL, rig.Spine3, 14f, 0.3f);
        rig.ForeL = Add(rig, foL, rig.UpperL, 14f, 0.3f);
        rig.UpperR = Add(rig, upR, rig.Spine3, 14f, 0.3f);
        rig.ForeR = Add(rig, foR, rig.UpperR, 14f, 0.3f);
        if (_hits == 0)
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] flinch rig: {string.Join(", ", rig.Bones.ConvertAll(b => b.T.name))}");
        return rig;
    }

    private static int Add(Rig rig, Transform t, int parent, float wn, float max = 0.6f, bool torso = false)
    {
        if (t == null) return -1;
        rig.Bones.Add(new Bone { T = t, Parent = parent, Wn = wn, Max = max, Torso = torso });
        return rig.Bones.Count - 1;
    }

    private static int Last(params int[] candidates)
    {
        foreach (int c in candidates)
            if (c >= 0) return c;
        return -1;
    }

    private static Transform Find(Transform root, string token)
    {
        foreach (Transform c in root)
        {
            if (c.name.ToLowerInvariant().Contains(token)) return c;
            var d = Find(c, token);
            if (d != null) return d;
        }
        return null;
    }

    // ---------------------------------------------------------------- per frame

    private static void Apply()
    {
        try
        {
            float dt = Mathf.Min(Time.deltaTime, 0.1f);
            if (dt <= 0f) return;
            Knockdown.ApplyRise(dt);
            if (Rigs.Count == 0) return;
            var cam = Camera.main;
            float maxD2 = Plugin.FlinchMaxDistance.Value * Plugin.FlinchMaxDistance.Value;
            Drop.Clear();
            foreach (var kv in Rigs)
            {
                var rig = kv.Value;
                var p = rig.Player;
                if (p != null) TouchCloth(rig, p);
                if (p == null || p.HealthController == null || !p.HealthController.IsAlive || !SpringsOn || !Plugin.IsOn ||
                    Knockdown.IsActive(p))
                {
                    Drop.Add(kv.Key);
                    continue;
                }
                if (!Simulate(rig, dt))
                {
                    Drop.Add(kv.Key);
                    continue;
                }
                if (cam != null && (cam.transform.position - p.Position).sqrMagnitude > maxD2) continue;
                // 2026-11-07 (user: "would it be possible to make the gun move with the flinch?"): EFT places the gun on its own
                // (not under the spine), so it stood still while the body flinched around it. It follows the right hand by however
                // far the flinch moved the hand, and is put back with the bones before the next frame (aim and shots never see it).
                Transform gun = null, palm = null;
                Vector3 palmP0 = Vector3.zero, gunP0 = Vector3.zero;
                Quaternion palmR0 = Quaternion.identity;
                if (Plugin.FlinchGun.Value)
                {
                    var pb = p.PlayerBones;
                    gun = pb?.WeaponRoot?.Original;
                    palm = pb?.RightPalm;
                    var pelvisT = pb?.Pelvis?.Original;
                    if (gun == null || palm == null || pelvisT != null && gun.IsChildOf(pelvisT)) gun = null;   // already rides on the body
                    else { palmP0 = palm.position; palmR0 = palm.rotation; gunP0 = gun.position; }
                }
                // 2026-11-07 (user: "make helmet and other head items move with head flinch"): EFT parents helmets, headsets, face
                // covers and eyewear to the head bone (PlayerBody.GetSlotBone) or skins them to the rig, so they follow the head on
                // their own. Any head gear that is NOT under the head bone (a mod's own attach point, a model EFT re-parented) gets
                // the head's flinch delta here, like the gun gets the palm's.
                Transform headT = rig.Head >= 0 ? rig.Bones[rig.Head].T : null;
                Vector3 headP0 = headT != null ? headT.position : Vector3.zero;
                Quaternion headR0 = headT != null ? headT.rotation : Quaternion.identity;
                HeadGear.Clear();
                GearWatch.Clear();
                if (headT != null && Plugin.FlinchHeadGear.Value) CollectHeadGear(p, headT, rig.Pelvis >= 0 ? rig.Bones[rig.Pelvis].T : null);
                bool moved = false;
                foreach (var b in rig.Bones)   // parents first: a child adds its own spin on top of its parent's
                {
                    if (b.T == null) continue;
                    float ang = b.Theta.magnitude;
                    if (ang < 1e-4f) continue;
                    Saved.Add(new KeyValuePair<Transform, Quaternion>(b.T, b.T.localRotation));
                    b.T.rotation = Quaternion.AngleAxis(ang * Mathf.Rad2Deg, b.Theta / ang) * b.T.rotation;
                    moved = true;
                }
                if (gun != null && moved)
                {
                    Quaternion d = palm.rotation * Quaternion.Inverse(palmR0);
                    SavedPos.Add(new KeyValuePair<Transform, Vector3>(gun, gun.localPosition));
                    Saved.Add(new KeyValuePair<Transform, Quaternion>(gun, gun.localRotation));
                    gun.SetPositionAndRotation(palm.position + d * (gunP0 - palmP0), d * gun.rotation);
                }
                if (moved && headT != null && HeadGear.Count > 0)
                {
                    Quaternion d = headT.rotation * Quaternion.Inverse(headR0);
                    foreach (var g in HeadGear)
                    {
                        SavedPos.Add(new KeyValuePair<Transform, Vector3>(g, g.localPosition));
                        Saved.Add(new KeyValuePair<Transform, Quaternion>(g, g.localRotation));
                        g.SetPositionAndRotation(headT.position + d * (g.position - headP0), d * g.rotation);
                    }
                }
                if (moved && headT != null && (headT.rotation * Quaternion.Inverse(headR0)) != Quaternion.identity)
                    foreach (var w in GearWatch)
                        if (w.Key != null && GearMovedLogged.Count < 20) GearLeft.Add(new KeyValuePair<Transform, Vector3>(w.Key, w.Key.position));
            }
            foreach (var k in Drop) Rigs.Remove(k);
            CalmCloth(false);
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    private static readonly List<Transform> HeadGear = new List<Transform>(4);
    private static readonly EquipmentSlot[] HeadSlots = { EquipmentSlot.Headwear, EquipmentSlot.Earpiece, EquipmentSlot.FaceCover, EquipmentSlot.Eyewear };
    private static readonly HashSet<string> GearLogged = new HashSet<string>();

    // the head-gear models that would not follow the head bone by themselves (not under it, not skinned to the rig)
    private static void CollectHeadGear(Player p, Transform head, Transform pelvis)
    {
        var body = p.PlayerBody;
        if (body?.SlotViews == null) return;
        foreach (var slot in HeadSlots)
        {
            if (!body.SlotViews.TryGetByKey(slot, out var view) || view?.Model == null) continue;
            var t = view.Model.transform;
            bool under = t.IsChildOf(head), skinned = view.Dresses != null && view.Dresses.Length > 0 && !under && t.GetComponentInChildren<SkinnedMeshRenderer>(true) != null;
            if (GearLogged.Add(slot + "|" + view.Model.name))
                Plugin.Log.LogInfo($"[EuphoriaStylePhysics] head gear {slot} {view.Model.name}: parent {(t.parent != null ? t.parent.name : "none")}, " +
                                   (under ? "under the head bone (follows the flinch)" : skinned ? "skinned to the rig (follows the flinch)" : "moved with the head flinch"));
            // under the neck or spine (a mod's attach point): it already turned with that bone, the head's delta would double it
            bool onBody = !under && pelvis != null && t.IsChildOf(pelvis);
            bool inOther = false;
            foreach (var g in HeadGear) if (t.IsChildOf(g)) { inOther = true; break; }
            if (!under && !skinned && !onBody && !inOther) HeadGear.Add(t);
            if (!skinned) GearWatch.Add(new KeyValuePair<Transform, Vector3>(t, Vector3.zero));
        }
    }

    // 2026-11-07 (user has seen helmets stay put while the head flinches, though EFT parents them to the head): where each head-gear
    // model was left after the flinch, checked at the next frame's start. If something moved it in between (a camera callback, another
    // mod), the log says so once per model.
    private static readonly List<KeyValuePair<Transform, Vector3>> GearWatch = new List<KeyValuePair<Transform, Vector3>>(8);
    private static readonly List<KeyValuePair<Transform, Vector3>> GearLeft = new List<KeyValuePair<Transform, Vector3>>(8);
    private static readonly HashSet<string> GearMovedLogged = new HashSet<string>();

    private static void CheckGearLeft()
    {
        foreach (var kv in GearLeft)
        {
            var t = kv.Key;
            if (t == null) continue;
            float d = (t.position - kv.Value).magnitude;
            if (d > 0.005f && GearMovedLogged.Add(t.name))
                Plugin.Log.LogWarning($"[EuphoriaStylePhysics] head gear {t.name} was moved {d * 100f:F1} cm by something else after the flinch " +
                                      $"put it with the head (parent {(t.parent != null ? t.parent.name : "none")})");
        }
        GearLeft.Clear();
    }

    // Steps every spring of a rig; false when it has been at rest for a while (the rig is dropped).
    private static bool Simulate(Rig rig, float dt)
    {
        int n = Mathf.Max(1, Mathf.CeilToInt(dt / SubStep));
        float h = dt / n;
        bool moving = false;
        foreach (var b in rig.Bones)
        {
            for (int s = 0; s < n; s++)
            {
                b.Omega += (-b.Wn * b.Wn * (b.Theta - b.Hold) - 2f * Zeta * b.Wn * b.Omega) * h;
                b.Theta += b.Omega * h;
                // 0.17.5: the bend limit grows with Flinch strength up to 2x, or past ~1.3 the hit bone only met its limit and the
                // slider did little more
                float max = Mathf.Max(b.Max * Mathf.Clamp(Plugin.FlinchScale.Value, 1f, 2f), b.Hold.magnitude + 0.15f);   // a held pose (a flailing arm) may go past the flinch limit
                if (b.Theta.sqrMagnitude > max * max)
                {
                    b.Theta = b.Theta.normalized * max;
                    b.Omega -= Vector3.Project(b.Omega, b.Theta);
                }
            }
            if (b.Theta.sqrMagnitude > 4e-6f || b.Omega.sqrMagnitude > 4e-4f || b.Hold.sqrMagnitude > 1e-6f) moving = true;
            b.Hold = Vector3.zero;   // a held pose is set again every frame it lasts
        }
        if (moving) rig.Quiet = 0f;
        else rig.Quiet += dt;
        return rig.Quiet < 0.5f;
    }

    private static void Undo()
    {
        try { if (GearLeft.Count > 0) CheckGearLeft(); } catch { GearLeft.Clear(); }
        for (int i = Saved.Count - 1; i >= 0; i--)
        {
            var t = Saved[i].Key;
            if (t != null) t.localRotation = Saved[i].Value;
        }
        Saved.Clear();
        for (int i = SavedPos.Count - 1; i >= 0; i--)
        {
            var t = SavedPos[i].Key;
            if (t != null) t.localPosition = SavedPos[i].Value;
        }
        SavedPos.Clear();
        try { CalmCloth(true); } catch { ClothTouched.Clear(); }
    }

    internal static void Fail(Exception e)
    {
        _errors++;
        Plugin.Log.LogError($"[EuphoriaStylePhysics] flinch failed ({_errors}{(_errors > 20 ? ", flinch off for this session" : "")}): {e}");
        Rigs.Clear();
    }
}
