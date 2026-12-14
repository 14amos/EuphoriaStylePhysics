using System.Collections.Generic;
using EFT;
using UnityEngine;

namespace EuphoriaStylePhysics;

// 2026-11-06 (user: "add the getup animations only for knockdowns" -> "Make new get-up clips"): a knocked-down bot gets up by
// playing a MotionBricks get-up clip (motionbricks-work/getups.py: getup_from_front, getup_from_back) instead of blending into
// EFT's prone. Knockdowns only; deaths never use them. Visual, like the old blend: the clip is written onto the bones after
// EFT's animation each frame (Flinch's after-LateUpdate step) and taken off again before the next, so AI, aiming and hit
// colliders never see it. Underneath, EFT is asked to go prone (hit colliders low while it is on the ground) and to stand up
// once the clip is past its kneel, so EFT's own standing pose is there when the clip ends and the last 0.4 s blend into it.
internal static partial class Knockdown
{
    // EFT bone, the EFT joint its direction points at, the clip joints of the same bone (from, to); parents first
    private static readonly (string bone, string child, string from, string to)[] ClipMap =
    {
        ("Spine1", "Spine2", "Spine1", "Spine2"), ("Spine2", "Spine3", "Spine2", "Chest"), ("Spine3", "Neck", "Chest", "Neck1"),
        ("Neck", "Head", "Neck1", "Head"),
        ("LThigh1", "LCalf", "LeftLeg", "LeftShin"), ("LCalf", "LFoot", "LeftShin", "LeftFoot"), ("LFoot", "LToe", "LeftFoot", "LeftToeBase"),
        ("RThigh1", "RCalf", "RightLeg", "RightShin"), ("RCalf", "RFoot", "RightShin", "RightFoot"), ("RFoot", "RToe", "RightFoot", "RightToeBase"),
        ("LUpperarm", "LForearm1", "LeftArm", "LeftForeArm"), ("LForearm1", "LPalm", "LeftForeArm", "LeftHand"),
        ("RUpperarm", "RForearm1", "RightArm", "RightForeArm"), ("RForearm1", "RPalm", "RightForeArm", "RightHand"),
    };

    private sealed class ClipFoot
    {
        public Transform Thigh, Calf, Foot, Toe;
        public int FootJ, ToeJ;
        public bool Locked, Started;
        public Vector3 LockAt, Now;
    }

    private sealed class GetUpClip
    {
        public MotionClip Clip;
        public float Speed, Dur;
        public float Cut;   // 2026-11-08: where the clip stops (on its knees), in clip time
        public ClipFoot[] Feet;   // 2026-11-08: the legs solved onto planted feet
        public Quaternion Yaw;            // clip space -> world, about up
        public Vector3 Hips0;             // the clip's hips in its first frame (ground at y 0)
        public Vector3 Origin;            // where the clip's hips (x, z) and ground (y) go in the world
        public Transform Pelvis, LThigh, RThigh, Spine1;
        public Transform[] Bone, Child;
        public int[] From, To;
        public int HipsJ, Spine1J, LegLJ, LegRJ;
        public Quaternion[] ClipRot;
        public bool Stood;
        public float MaxUncross;   // how far a foot had to be moved back to its own side (log)
    }

    // a get-up clip fits: the setting is on, the clip is there and the bones are found; picks front or back by how it lies
    private static GetUpClip TryGetUpClip(State s, Vector3 headDir, Vector3 ground)
    {
        if (s.Remote || !Plugin.KnockdownClipGetUp.Value || s.Bones == null || headDir.sqrMagnitude < 0.01f) return null;
        Transform Find(string token)
        {
            foreach (var t in s.Bones) if (t != null && t.name.EndsWith(token, System.StringComparison.Ordinal)) return t;
            return null;
        }
        var g = new GetUpClip
        {
            Pelvis = Find("Pelvis"), LThigh = Find("LThigh1"), RThigh = Find("RThigh1"), Spine1 = Find("Spine1"),
        };
        if (g.Pelvis == null || g.LThigh == null || g.RThigh == null || g.Spine1 == null) return null;
        // face down or up: the body's front (spine up x left) against the world's up
        Vector3 up = g.Spine1.position - g.Pelvis.position, left = g.LThigh.position - g.RThigh.position;
        float faceUp = Vector3.Dot(Vector3.Cross(up, left).normalized, Vector3.up);
        g.Clip = ClipLibrary.Get(faceUp > 0.3f ? "getup_from_back" : "getup_from_front") ?? ClipLibrary.Get("getup_from_front");
        if (g.Clip == null) return null;
        var bones = new List<Transform>(); var childs = new List<Transform>(); var from = new List<int>(); var to = new List<int>();
        foreach (var (bone, child, f, t) in ClipMap)
        {
            Transform b = Find(bone), c = Find(child);
            int fi = g.Clip.Index(f), ti = g.Clip.Index(t);
            if (b == null || c == null || fi < 0 || ti < 0) continue;
            bones.Add(b); childs.Add(c); from.Add(fi); to.Add(ti);
        }
        if (bones.Count < 10) return null;
        g.Bone = bones.ToArray(); g.Child = childs.ToArray(); g.From = from.ToArray(); g.To = to.ToArray();
        g.HipsJ = g.Clip.Index("Hips"); g.Spine1J = g.Clip.Index("Spine1"); g.LegLJ = g.Clip.Index("LeftLeg"); g.LegRJ = g.Clip.Index("RightLeg");
        if (g.HipsJ < 0 || g.Spine1J < 0 || g.LegLJ < 0 || g.LegRJ < 0) return null;
        g.Speed = Mathf.Clamp(Plugin.KnockdownClipSpeed.Value, 0.5f, 4f);
        // 2026-11-08 (user: "the animations legs specifically look really really bad during getting up"; clip frames and footage: past the
        // kneel it stands with a leg kicked out behind and off the ground, drops into a deep squat, then stands again). The clip now
        // stops on its knees and blends into EFT's own stand-up from there.
        // 2026-11-08: measured frame by frame, both clips jump just before the old stops (front 3.4, back 5.1: feet 30 cm further across and
        // toes turning away in a quarter of a second), so they stop before that, still on their knees
        g.Cut = Mathf.Min(g.Clip.Length, g.Clip.Name == "getup_from_back" ? 4.7f : 3.0f);
        g.Dur = g.Cut / g.Speed + ClipBlendOut;
        // the clip lies the way the body lies: its first frame's head direction turned onto the body's
        g.Hips0 = g.Clip.At(g.HipsJ, 0f);
        Vector3 hd0 = g.Clip.At(g.Clip.Index("Head"), 0f) - g.Hips0; hd0.y = 0f;
        Vector3 hd = headDir; hd.y = 0f;
        g.Yaw = Quaternion.FromToRotation(hd0.normalized, hd.normalized);
        g.Origin = new Vector3(s.LayPelvis.x, ground.y, s.LayPelvis.z);
        g.ClipRot = new Quaternion[s.Bones.Length];
        ClipFoot MakeFoot(string side, string clipSide)
        {
            var f = new ClipFoot
            {
                Thigh = Find(side + "Thigh1"), Calf = Find(side + "Calf"), Foot = Find(side + "Foot"), Toe = Find(side + "Toe"),
                FootJ = g.Clip.Index(clipSide + "Foot"), ToeJ = g.Clip.Index(clipSide + "ToeBase")
            };
            return f.Thigh != null && f.Calf != null && f.Foot != null && f.FootJ >= 0 ? f : null;
        }
        ClipFoot footL = MakeFoot("L", "Left"), footR = MakeFoot("R", "Right");
        if (footL != null && footR != null) g.Feet = new[] { footL, footR };
        return g;
    }

    // 2026-11-08 (user: "fix their leg animation ... the animation really sucks"): aiming each bone along the clip leaves the feet wherever
    // this body's leg lengths put them, so they slid and floated. Each leg is now solved to reach its foot's spot (knee on the side
    // the clip has it), a foot the clip keeps low and still stays planted where it came down, and no foot goes below the ground.
    private static void SolveClipLegs(GetUpClip g, float t)
    {
        const float AnkleHeight = 0.07f, LowEnough = 0.16f, StillEnough = 0.5f, CatchUp = 2.5f;
        float ground = g.Origin.y;
        // 2026-11-08 (user: "the feet are planted on the wrong side, left planted on right"; the clips really do that: the left foot ends up
        // to 60 cm right of the hips' centre line, front clip from 2.4 s, back clip from 3.9 s): each foot is kept on its own side
        const float OwnSide = 0.09f;
        Vector3 hips = ClipWorld(g, g.HipsJ, t);
        Vector3 hipAxis = ClipWorld(g, g.LegLJ, t) - ClipWorld(g, g.LegRJ, t);
        hipAxis = hipAxis.sqrMagnitude > 1e-6f ? hipAxis.normalized : Vector3.zero;
        for (int side = 0; side < g.Feet.Length; side++)
        {
            var f = g.Feet[side];
            Vector3 outward = side == 0 ? hipAxis : -hipAxis;   // Feet[0] is the left foot
            Vector3 want = ClipWorld(g, f.FootJ, t), later = ClipWorld(g, f.FootJ, t + 0.1f);
            float short0 = OwnSide - Vector3.Dot(want - hips, outward);
            if (short0 > 0f)
            {
                want += outward * short0;
                later += outward * short0;
                g.MaxUncross = Mathf.Max(g.MaxUncross, short0);
            }
            float speed = new Vector2(later.x - want.x, later.z - want.z).magnitude / 0.1f;
            if (want.y - ground < LowEnough && speed < StillEnough)
            {
                if (!f.Locked) { f.Locked = true; f.LockAt = new Vector3(want.x, Mathf.Max(want.y, ground + AnkleHeight), want.z); }
                // the hips can turn over a planted foot: planted on the wrong side, it picks up again
                float offSide = OwnSide - Vector3.Dot(f.LockAt - hips, outward);
                if (offSide > 0.05f) f.LockAt += outward * offSide;
                want = f.LockAt;
            }
            else
            {
                f.Locked = false;
                want.y = Mathf.Max(want.y, ground + AnkleHeight);
            }
            // no jump when a foot lets go or comes down
            f.Now = f.Started ? Vector3.MoveTowards(f.Now, want, CatchUp * Time.deltaTime) : want;
            f.Started = true;
            SolveLeg(f, f.Now);
            if (f.Toe == null || f.ToeJ < 0) continue;
            Vector3 toeWant = ClipWorld(g, f.ToeJ, t) - ClipWorld(g, f.FootJ, t), toeHave = f.Toe.position - f.Foot.position;
            if (f.Locked) toeWant.y = 0f;   // a planted foot lies flat
            if (toeWant.sqrMagnitude > 1e-6f && toeHave.sqrMagnitude > 1e-6f)
                f.Foot.rotation = Quaternion.FromToRotation(toeHave, toeWant) * f.Foot.rotation;
        }
    }

    private static void SolveLeg(ClipFoot f, Vector3 target)
    {
        Vector3 hip = f.Thigh.position, knee = f.Calf.position;
        float a = Vector3.Distance(hip, knee), b = Vector3.Distance(knee, f.Foot.position);
        Vector3 to = target - hip;
        if (a < 0.05f || b < 0.05f || to.sqrMagnitude < 1e-4f) return;
        Vector3 dir = to.normalized;
        float d = Mathf.Clamp(to.magnitude, Mathf.Abs(a - b) + 0.02f, a + b - 0.005f);
        Vector3 pole = Vector3.ProjectOnPlane(knee - hip, dir);
        if (pole.sqrMagnitude < 1e-5f) pole = Vector3.ProjectOnPlane(Vector3.up, dir);
        if (pole.sqrMagnitude < 1e-5f) return;
        pole.Normalize();
        float cos = Mathf.Clamp((a * a + d * d - b * b) / (2f * a * d), -1f, 1f);
        Vector3 newKnee = hip + dir * (a * cos) + pole * (a * Mathf.Sqrt(1f - cos * cos));
        f.Thigh.rotation = Quaternion.FromToRotation(knee - hip, newKnee - hip) * f.Thigh.rotation;
        Vector3 kneeNow = f.Calf.position;
        f.Calf.rotation = Quaternion.FromToRotation(f.Foot.position - kneeNow, hip + dir * d - kneeNow) * f.Calf.rotation;
    }

    private const float ClipBlendOut = 0.9f;

    private static Vector3 ClipWorld(GetUpClip g, int j, float t)
    {
        Vector3 c = g.Clip.At(j, t);
        Vector3 off = g.Yaw * new Vector3(c.x - g.Hips0.x, 0f, c.z - g.Hips0.z);
        return new Vector3(g.Origin.x + off.x, g.Origin.y + c.y, g.Origin.z + off.z);
    }

    // StepGetUp: EFT goes prone under the clip, and stands up once the clip is past its kneel
    private static void StepClip(State s, Player p, EFT.MovementContext mc)
    {
        var g = s.Up;
        if (!g.Stood && s.T >= 0.55f * g.Dur)
        {
            g.Stood = true;
            mc.IsInPronePose = false;
            mc.UpdatePoseAfterProne();
            PauseMover(s, g.Dur - s.T + 0.5f);
        }
        else if (!g.Stood && !mc.IsInPronePose) mc.IsInPronePose = true;
        if (s.T >= g.Dur)
        {
            if (g.MaxUncross > 0f) Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {p.Profile?.Nickname}: get-up feet kept on their own sides, up to {g.MaxUncross * 100f:F0} cm");
            Drop.Add(p);
        }
    }

    // ApplyRise: the clip pose onto the bones, eased in from where it lay over 0.5 s and out into EFT's pose over the last ClipBlendOut s
    private static void ApplyClip(State s)
    {
        var g = s.Up;
        float t = Mathf.Min(s.T * g.Speed, g.Cut);
        float wIn = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(s.T / 0.5f));
        float wOut = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((s.T - (g.Dur - ClipBlendOut)) / ClipBlendOut));

        // EFT's animated pose this frame, before anything is written
        for (int i = 0; i < s.Bones.Length; i++) s.AnimRot[i] = s.Bones[i] != null ? s.Bones[i].rotation : Quaternion.identity;
        Vector3 animPelvis = g.Pelvis.position;
        Vector3 animWeaponPos = s.Weapon != null ? s.Weapon.position : Vector3.zero;
        Quaternion animWeaponRot = s.Weapon != null ? s.Weapon.rotation : Quaternion.identity;
        Vector3 animPalmPos = s.Palm != null ? s.Palm.position : Vector3.zero;
        Quaternion animPalmRot = s.Palm != null ? s.Palm.rotation : Quaternion.identity;
        Flinch.SavePos(g.Pelvis);
        foreach (var b in s.Bones) if (b != null) Flinch.SaveRot(b);

        // the clip pose: the pelvis turned so its up (hips to spine) and left (right leg to left leg) match the clip's
        Vector3 hips = ClipWorld(g, g.HipsJ, t);
        Vector3 cUp = ClipWorld(g, g.Spine1J, t) - hips, cLeft = ClipWorld(g, g.LegLJ, t) - ClipWorld(g, g.LegRJ, t);
        Vector3 bUp = g.Spine1.position - g.Pelvis.position, bLeft = g.LThigh.position - g.RThigh.position;
        if (cUp.sqrMagnitude > 1e-6f && cLeft.sqrMagnitude > 1e-6f && bUp.sqrMagnitude > 1e-6f && bLeft.sqrMagnitude > 1e-6f)
        {
            Quaternion want = Quaternion.LookRotation(Vector3.Cross(cLeft, cUp), cUp), have = Quaternion.LookRotation(Vector3.Cross(bLeft, bUp), bUp);
            g.Pelvis.rotation = want * Quaternion.Inverse(have) * g.Pelvis.rotation;
        }
        g.Pelvis.position = hips;
        // every mapped bone aimed along its clip bone, parents first
        for (int i = 0; i < g.Bone.Length; i++)
        {
            Vector3 want = ClipWorld(g, g.To[i], t) - ClipWorld(g, g.From[i], t);
            Vector3 have = g.Child[i].position - g.Bone[i].position;
            if (want.sqrMagnitude < 1e-6f || have.sqrMagnitude < 1e-6f) continue;
            g.Bone[i].rotation = Quaternion.FromToRotation(have, want) * g.Bone[i].rotation;
        }
        if (g.Feet != null) SolveClipLegs(g, t);
        for (int i = 0; i < s.Bones.Length; i++) g.ClipRot[i] = s.Bones[i] != null ? s.Bones[i].rotation : Quaternion.identity;

        // from where it lay -> the clip -> EFT's pose
        g.Pelvis.position = Vector3.Lerp(Vector3.Lerp(s.LayPelvis, hips, wIn), animPelvis, wOut);
        for (int i = 0; i < s.Bones.Length; i++)
        {
            var b = s.Bones[i];
            if (b == null) continue;
            b.rotation = Quaternion.Slerp(Quaternion.Slerp(s.LayRot[i], g.ClipRot[i], wIn), s.AnimRot[i], wOut);
        }
        // the gun stays in the right hand until EFT's pose takes over
        if (s.Weapon != null && s.Palm != null)
        {
            Flinch.SavePos(s.Weapon);
            Flinch.SaveRot(s.Weapon);
            GunInHand(s, animPalmPos, animPalmRot, animWeaponPos, animWeaponRot, wOut);
        }
    }
}
