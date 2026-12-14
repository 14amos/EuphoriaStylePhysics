using System;
using System.Collections.Generic;
using EFT.Interactive;
using UnityEngine;

namespace EuphoriaStylePhysics;

// 2026-11-05 (Discord, BustleBarder: "necks can be pretty floppy", "legs tend to bend the other way when kicked around"):
// EFT's corpse CharacterJoints let the knee open past straight and the head swing far over. We never changed those joints and
// still don't (CorpseWake rebuilds them, and their reference pose is wherever the body spawned). Instead, before every physics
// step, a one-sided stop on each live corpse (dying ones too, they are the same ragdoll):
//  - knee: bend measured in the leg's own hinge plane; past straight (+ a little) a torque pair pushes calf and thigh back.
//    Hinge = the thigh's local axis closest to the hip line (right thigh - left thigh), picked once per set of bodies.
//  - neck: the head's long axis kept within a cone around the chest's (or the neck body's); inside it a little damping only.
// Unilateral PD with the reduced inertia of the pair, gains small enough to stay stable at EFT's 0.016-0.03 s steps.
internal static class JointGuard
{
    private sealed class Rig
    {
        public Corpse Corpse;
        public Rigidbody Pelvis;
        public Leg[] Legs = new Leg[2];
        public Rigidbody Head, HeadParent;
        public Vector3 HeadUpLocal, ParentUpLocal;
        public bool NeckOk;
        public bool Resolved;
        // 2026-11-08: the trunk stop for the arms
        public Rigidbody Chest, UpperL, UpperR, ForeL, ForeR;
        public Transform PalmL, PalmR;
        public bool ArmsOk;
        public float ArmsUntil;
    }

    // 2026-11-08 (user screenshot: a hand sunk into the chest, "this still happens"; log: 12 bodies, none of them a hand): a hand has
    // no collider at all, EFT's hit colliders are thinner than the clothes, and the wound target sat 5 cm off the hit collider. This
    // is the visible trunk as an oval tube around the spine, shifted forward because the spine sits behind the body's centre.
    internal struct Trunk
    {
        private Vector3 _a, _axis, _right, _fwd;
        private float _len2;

        internal static bool Make(Vector3 pelvis, Vector3 top, Vector3 upperL, Vector3 upperR, out Trunk t)
        {
            t = default;
            t._a = pelvis;
            t._axis = top - pelvis;
            t._len2 = t._axis.sqrMagnitude;
            if (t._len2 < 1e-4f) return false;
            Vector3 right = Vector3.ProjectOnPlane(upperR - upperL, t._axis);
            if (right.sqrMagnitude < 1e-4f) return false;
            t._right = right.normalized;
            t._fwd = Vector3.Cross(t._right, t._axis.normalized).normalized;
            return true;
        }

        // inside the oval: the way out and how far
        internal bool Inside(Vector3 p, float halfWidth, float halfDepth, out Vector3 outward, out float depth)
        {
            outward = Vector3.zero;
            depth = 0f;
            float s = Vector3.Dot(p - _a, _axis) / _len2;
            if (s < -0.1f || s > 1f) return false;
            Vector3 off = p - (_a + _axis * s + _fwd * 0.03f);
            float dx = Vector3.Dot(off, _right), dz = Vector3.Dot(off, _fwd);
            float x = dx / halfWidth, z = dz / halfDepth;
            float r2 = x * x + z * z;
            if (r2 >= 1f) return false;
            if (r2 < 1e-4f) { outward = _fwd; depth = halfDepth; return true; }
            Vector3 flat = _right * dx + _fwd * dz;
            float len = flat.magnitude;
            outward = flat / len;
            depth = len * (1f / Mathf.Sqrt(r2) - 1f);
            return true;
        }
    }

    internal const float PalmHalfWidth = 0.19f, PalmHalfDepth = 0.15f;
    private const float ForearmHalfWidth = 0.17f, ForearmHalfDepth = 0.13f, ArmOmega = 30f, ArmMaxForce = 120f;
    private static int _armStops;

    private sealed class Leg
    {
        public Rigidbody Thigh, Calf;
        public Transform Foot;
        public Vector3 HingeLocal;   // in the thigh's space; + = the way a knee bends
    }

    private static readonly List<Rig> Rigs = new List<Rig>();
    private static readonly Dictionary<Corpse, Rig> ByCorpse = new Dictionary<Corpse, Rig>();
    private static int _kneeStops, _neckStops, _logged;

    private const float KneeOmega = 25f, NeckOmega = 20f, KneeSlackDeg = 3f;

    internal static void Track(Corpse corpse)
    {
        if (corpse == null || ByCorpse.ContainsKey(corpse)) return;
        var r = new Rig { Corpse = corpse, ArmsUntil = Time.time + 8f };
        Rigs.Add(r);
        ByCorpse[corpse] = r;
    }

    internal static void Step(float dt)
    {
        if (!Plugin.IsOn || Rigs.Count == 0 || dt <= 0f) return;
        bool knees = Plugin.KneeGuard.Value;
        float cone = Plugin.NeckLimit.Value, steady = Plugin.NeckSteady.Value;
        bool arms = Plugin.EuphoriaV2 && Plugin.HandsOutOfBody.Value;
        if (!knees && cone <= 0f && steady <= 0f && !arms) return;
        for (int i = Rigs.Count - 1; i >= 0; i--)
        {
            var r = Rigs[i];
            if (r.Corpse == null) { Rigs.RemoveAt(i); continue; }
            try
            {
                if (CorpseLeases.IsLeased(r.Corpse)) continue;   // another mod is carrying it
                if (!r.Resolved || r.Pelvis == null) { if (!Resolve(r)) continue; }
                if (r.Pelvis.isKinematic || r.Pelvis.IsSleeping()) continue;
                if (knees)
                    foreach (var leg in r.Legs)
                        if (leg != null && leg.Thigh != null && leg.Calf != null && leg.Foot != null) Knee(leg);
                if (r.NeckOk && r.Head != null && r.HeadParent != null && !r.Head.isKinematic) Neck(r, cone, steady);
                if (arms && r.ArmsOk) Arms(r);
            }
            catch (Exception e)
            {
                ByCorpse.Remove(r.Corpse);
                Rigs.RemoveAt(i);
                Plugin.Log.LogWarning($"[EuphoriaStylePhysics] joint guard dropped a corpse: {e.Message}");
            }
        }
    }

    // ------------------------------------------------------------------ setup (again whenever EFT rebuilt the bodies)

    private static bool Resolve(Rig r)
    {
        r.Resolved = false;
        var spawners = r.Corpse.Ragdoll?._rigidbodySpawners;
        if (spawners == null) return false;
        var set = new HashSet<Rigidbody>();
        Rigidbody pelvis = null, tl = null, tr = null, cl = null, cr = null, fl = null, fr = null, head = null;
        Rigidbody chest = null, ul = null, ur = null, al = null, ar = null;
        foreach (var sp in spawners)
        {
            var rb = sp != null ? sp.Rigidbody : null;
            if (rb == null) continue;
            set.Add(rb);
            string n = rb.name.ToLowerInvariant();
            if (n.Contains("pelvis")) pelvis = rb;
            else if (n.Contains("lthigh")) tl = rb;
            else if (n.Contains("rthigh")) tr = rb;
            else if (n.Contains("lcalf")) cl = rb;
            else if (n.Contains("rcalf")) cr = rb;
            else if (n.Contains("lfoot")) fl = rb;
            else if (n.Contains("rfoot")) fr = rb;
            else if (n.Contains("head")) head = rb;
            else if (n.Contains("lupperarm")) ul = rb;
            else if (n.Contains("rupperarm")) ur = rb;
            else if (n.Contains("lforearm")) al = rb;
            else if (n.Contains("rforearm")) ar = rb;
            else if (n.Contains("spine") && (chest == null || n.Contains("spine3"))) chest = rb;
        }
        if (pelvis == null) return false;
        r.Pelvis = pelvis;
        r.Chest = chest; r.UpperL = ul; r.UpperR = ur; r.ForeL = al; r.ForeR = ar;
        r.PalmL = al != null ? FindChild(al.transform, "palm") : null;
        r.PalmR = ar != null ? FindChild(ar.transform, "palm") : null;
        r.ArmsOk = chest != null && ul != null && ur != null && al != null && ar != null;
        string legs = "no legs";
        if (tl != null && tr != null && cl != null && cr != null)
        {
            Vector3 right = tr.position - tl.position;
            r.Legs[0] = MakeLeg(tl, cl, fl, right);
            r.Legs[1] = MakeLeg(tr, cr, fr, right);
            legs = $"knees {(r.Legs[0] != null ? "L" : "-")}{(r.Legs[1] != null ? "R" : "-")}";
        }
        r.NeckOk = false;
        if (head != null)
        {
            Rigidbody parent = null;
            for (var t = head.transform.parent; t != null && parent == null; t = t.parent)
            {
                var prb = t.GetComponent<Rigidbody>();
                if (prb != null && set.Contains(prb)) parent = prb;
            }
            Vector3 d0 = head.position - (parent != null ? parent.position : Vector3.zero);
            if (parent != null && d0.sqrMagnitude > 1e-4f)
            {
                d0.Normalize();
                r.Head = head;
                r.HeadParent = parent;
                r.ParentUpLocal = parent.transform.InverseTransformDirection(d0);
                Vector3 hl = head.transform.InverseTransformDirection(d0);
                r.HeadUpLocal = Snap(hl, out bool snapped) ?? hl;
                r.NeckOk = true;
                if (!snapped && _logged < 20) Plugin.Log.LogInfo($"[EuphoriaStylePhysics] joint guard: head axis not on a bone axis ({hl}), using the pose as it lies");
            }
        }
        r.Resolved = true;
        if (_logged++ < 20 && Plugin.VerboseLog.Value)
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] joint guard on {r.Corpse.name}: {legs}, neck {(r.NeckOk ? r.HeadParent.name + " -> " + r.Head.name : "-")}");
        return true;
    }

    private static Leg MakeLeg(Rigidbody thigh, Rigidbody calf, Rigidbody footRb, Vector3 right)
    {
        var foot = footRb != null ? footRb.transform : FindChild(calf.transform, "foot");
        if (foot == null) return null;
        Vector3 along = (calf.position - thigh.position).normalized;
        Vector3 hint = right - along * Vector3.Dot(right, along);
        if (hint.sqrMagnitude < 1e-4f) return null;
        var local = Snap(thigh.transform.InverseTransformDirection(hint.normalized), out bool ok);
        if (!ok || local == null) return null;   // the bone's axes don't line up with the hip line: leave this knee to EFT
        return new Leg { Thigh = thigh, Calf = calf, Foot = foot, HingeLocal = local.Value };
    }

    // nearest local unit axis (signed), when the direction is within ~40 deg of it
    private static Vector3? Snap(Vector3 v, out bool ok)
    {
        ok = false;
        float ax = Mathf.Abs(v.x), ay = Mathf.Abs(v.y), az = Mathf.Abs(v.z), m = v.magnitude;
        if (m < 1e-4f) return null;
        Vector3 s = ax >= ay && ax >= az ? new Vector3(Mathf.Sign(v.x), 0, 0)
                  : ay >= az ? new Vector3(0, Mathf.Sign(v.y), 0) : new Vector3(0, 0, Mathf.Sign(v.z));
        ok = Mathf.Max(ax, Mathf.Max(ay, az)) >= 0.75f * m;
        return ok ? s : (Vector3?)null;
    }

    private static Transform FindChild(Transform t, string part)
    {
        foreach (Transform c in t)
        {
            if (c.name.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0) return c;
            var deeper = FindChild(c, part);
            if (deeper != null) return deeper;
        }
        return null;
    }

    // ------------------------------------------------------------------ per step

    private static void Knee(Leg leg)
    {
        var thigh = leg.Thigh;
        var calf = leg.Calf;
        if (calf.isKinematic) return;
        Vector3 h = thigh.transform.TransformDirection(leg.HingeLocal);
        Vector3 knee = calf.position;
        Vector3 a = Vector3.ProjectOnPlane(knee - thigh.position, h);
        Vector3 b = Vector3.ProjectOnPlane(leg.Foot.position - knee, h);
        if (a.sqrMagnitude < 1e-6f || b.sqrMagnitude < 1e-6f) return;
        float bend = Vector3.SignedAngle(a, b, h);   // + = bent the right way, - = past straight
        if (bend >= -KneeSlackDeg) return;
        float err = (-KneeSlackDeg - bend) * Mathf.Deg2Rad;
        float wRel = Vector3.Dot(calf.angularVelocity - thigh.angularVelocity, h);
        float I = Reduced(calf, thigh, knee);
        float tau = I * (KneeOmega * KneeOmega * err - 2f * KneeOmega * wRel);
        if (tau <= 0f) return;
        tau = Mathf.Min(tau, 400f);
        calf.AddTorque(h * tau, ForceMode.Force);
        if (!thigh.isKinematic) thigh.AddTorque(-h * tau, ForceMode.Force);
        if (++_kneeStops == 1 || _kneeStops % 2000 == 0)
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] joint guard: knee {-bend:F0} deg past straight pushed back ({_kneeStops} steps so far)");
    }

    // A one-sided stop like the knee's: the hand and the middle of the forearm are pushed out of the trunk, the chest takes the
    // opposite push. Only while the body is settling, so a hand pinned under a body lying on it cannot keep the corpse awake.
    private static void Arms(Rig r)
    {
        float now = Time.time;
        if (r.Pelvis.velocity.sqrMagnitude > 0.25f) r.ArmsUntil = Mathf.Max(r.ArmsUntil, now + 3f);
        if (now > r.ArmsUntil) return;
        Vector3 top = r.Head != null ? Vector3.Lerp(r.Chest.position, r.Head.position, 0.5f) : r.Chest.position;
        if (!Trunk.Make(r.Pelvis.position, top, r.UpperL.position, r.UpperR.position, out var trunk)) return;
        ArmStop(r.ForeL, r.PalmL, r.Chest, trunk);
        ArmStop(r.ForeR, r.PalmR, r.Chest, trunk);
        // 2026-11-08 (user screenshot: a leg folded through the body): the same for the knee, shin and foot. The hip end of the thigh
        // belongs at the trunk, so it is not checked.
        foreach (var leg in r.Legs)
        {
            if (leg == null || leg.Thigh == null || leg.Calf == null || leg.Foot == null || leg.Calf.isKinematic) continue;
            Vector3 knee = leg.Calf.position, foot = leg.Foot.position;
            PushOut(leg.Calf, r.Chest, knee, trunk, ForearmHalfWidth, ForearmHalfDepth);
            PushOut(leg.Calf, r.Chest, Vector3.Lerp(knee, foot, 0.5f), trunk, ForearmHalfWidth, ForearmHalfDepth);
            PushOut(leg.Calf, r.Chest, foot, trunk, ForearmHalfWidth, ForearmHalfDepth);
        }
    }

    private static void ArmStop(Rigidbody fore, Transform palm, Rigidbody chest, Trunk trunk)
    {
        if (fore.isKinematic) return;
        if (palm != null)
        {
            PushOut(fore, chest, palm.position, trunk, PalmHalfWidth, PalmHalfDepth);
            PushOut(fore, chest, Vector3.Lerp(fore.position, palm.position, 0.5f), trunk, ForearmHalfWidth, ForearmHalfDepth);
        }
        else PushOut(fore, chest, fore.worldCenterOfMass, trunk, ForearmHalfWidth, ForearmHalfDepth);
    }

    private static void PushOut(Rigidbody fore, Rigidbody chest, Vector3 p, Trunk trunk, float halfWidth, float halfDepth)
    {
        if (!trunk.Inside(p, halfWidth, halfDepth, out var n, out float depth)) return;
        float vOut = Vector3.Dot(fore.GetPointVelocity(p) - chest.GetPointVelocity(p), n);
        // 0.4: a point at the end of a forearm moves as if it were lighter than the whole forearm
        float f = 0.4f * fore.mass * (ArmOmega * ArmOmega * depth - 2f * ArmOmega * vOut);
        if (f <= 0f) return;
        f = Mathf.Min(f, ArmMaxForce);
        fore.AddForceAtPosition(n * f, p);
        if (!chest.isKinematic) chest.AddForceAtPosition(-n * f, p);
        if (++_armStops == 1 || _armStops % 2000 == 0)
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] joint guard: {fore.name} {depth * 100f:F0} cm inside the trunk pushed out ({_armStops} steps so far)");
    }

    private static void Neck(Rig r, float coneDeg, float steady)
    {
        var head = r.Head;
        var parent = r.HeadParent;
        Vector3 joint = head.position;
        float I = Reduced(head, parent, joint);
        Vector3 wRel = head.angularVelocity - parent.angularVelocity;
        Vector3 tau = Vector3.zero;
        // a dead neck still has some give in it: damp the swing a little (6/s at 1), never a spring toward a pose
        if (steady > 0f) tau -= I * 6f * steady * wRel;
        if (coneDeg > 0f)
        {
            Vector3 pu = parent.transform.TransformDirection(r.ParentUpLocal);
            Vector3 hu = head.transform.TransformDirection(r.HeadUpLocal);
            float ang = Vector3.Angle(pu, hu);
            if (ang > coneDeg)
            {
                Vector3 c = Vector3.Cross(hu, pu);
                if (c.sqrMagnitude > 1e-8f)
                {
                    c.Normalize();
                    float err = (ang - coneDeg) * Mathf.Deg2Rad;
                    float t = I * (NeckOmega * NeckOmega * err - 2f * NeckOmega * Vector3.Dot(wRel, c));
                    if (t > 0f)
                    {
                        tau += c * Mathf.Min(t, 150f);
                        if (++_neckStops == 1 || _neckStops % 2000 == 0)
                            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] joint guard: head {ang:F0} deg off the chest, held at {coneDeg:F0} ({_neckStops} steps so far)");
                    }
                }
            }
        }
        if (tau.sqrMagnitude < 1e-10f) return;
        head.AddTorque(tau, ForceMode.Force);
        if (!parent.isKinematic) parent.AddTorque(-tau, ForceMode.Force);
    }

    // inertia of the pair about the joint they share, as each would feel it alone, combined (1/I = 1/Ia + 1/Ib)
    private static float Reduced(Rigidbody a, Rigidbody b, Vector3 joint)
    {
        float ia = About(a, joint), ib = b.isKinematic ? float.PositiveInfinity : About(b, joint);
        return float.IsPositiveInfinity(ib) ? ia : ia * ib / (ia + ib);
    }

    private static float About(Rigidbody rb, Vector3 joint)
    {
        Vector3 it = rb.inertiaTensor;
        return (it.x + it.y + it.z) / 3f + rb.mass * (rb.worldCenterOfMass - joint).sqrMagnitude;
    }
}
