using UnityEngine;

namespace EuphoriaStylePhysics;

// 2026-11-09 (user: "Yes, muscles first"): the muscle torque worked out again, behind "Muscle maths v2 (test)", off by default.
// The old maths (still used with the setting off) had three weak spots:
//  - one inertia number per body, the mean of its three axes. A forearm or calf is long and thin: about its own long axis it has
//    around a tenth of that, so the twist was driven ten times too hard (forearms flipping their spin every step), and bending
//    was sized for the body turning about its own middle;
//  - but a limb turns about its joint, not its middle. About the joint it is several times heavier, so the bend was several
//    times weaker than its frequency (Body.Wn) says;
//  - a plain spring and damper worked out from this step's error, kept stable by clamps on the frequency and the damping that
//    depend on the step length (EFT steps 0.016-0.03 s).
// Here:
//  - the full inertia of the body about the joint, each axis its own (Sym3);
//  - the pair's reduced inertia (1/M = 1/child + 1/parent), since the same torque turns the parent back;
//  - the spring and damper are worked out for where the joint will be at the END of the step (implicit, "stable PD"): whatever
//    the step length and frequency it cannot overshoot, so no frequency clamp.
// The parent counts with its own inertia only (really it is held by the rest of the body and is heavier), so M is on the low
// side: the muscle is at most as strong as asked, never stronger, which is the stable side.
// A reaching arm or a clip-driven limb swings everything below it; it is sized for that, up to what its own body can take in a
// step (4/5 of its speed taken out at most).
// With this on the limbs really hold at their frequency, which is a good deal firmer than before in bending: "Muscle strength"
// around 0.3-0.5 is about the old firmness.
internal sealed partial class DeathMotion
{
    // a symmetric 3x3 (an inertia about a point, in world axes)
    private struct Sym3
    {
        public float Xx, Yy, Zz, Xy, Xz, Yz;

        public Vector3 Mul(Vector3 v) => new Vector3(
            Xx * v.x + Xy * v.y + Xz * v.z,
            Xy * v.x + Yy * v.y + Yz * v.z,
            Xz * v.x + Yz * v.y + Zz * v.z);

        public static Sym3 operator +(Sym3 a, Sym3 b) => new Sym3
        {
            Xx = a.Xx + b.Xx, Yy = a.Yy + b.Yy, Zz = a.Zz + b.Zz, Xy = a.Xy + b.Xy, Xz = a.Xz + b.Xz, Yz = a.Yz + b.Yz
        };

        // adds d * u u^T (u a unit axis)
        public void AddAxis(Vector3 u, float d)
        {
            Xx += d * u.x * u.x; Yy += d * u.y * u.y; Zz += d * u.z * u.z;
            Xy += d * u.x * u.y; Xz += d * u.x * u.z; Yz += d * u.y * u.z;
        }

        // adds a point mass m at r from the point the inertia is about
        public void AddPoint(float m, Vector3 r)
        {
            float r2 = r.sqrMagnitude;
            Xx += m * (r2 - r.x * r.x); Yy += m * (r2 - r.y * r.y); Zz += m * (r2 - r.z * r.z);
            Xy -= m * r.x * r.y; Xz -= m * r.x * r.z; Yz -= m * r.y * r.z;
        }

        public bool Inverse(out Sym3 inv)
        {
            float a = Yy * Zz - Yz * Yz, b = Xz * Yz - Xy * Zz, c = Xy * Yz - Xz * Yy;
            float det = Xx * a + Xy * b + Xz * c;
            inv = default;
            if (!(Mathf.Abs(det) > 1e-12f)) return false;
            float k = 1f / det;
            inv.Xx = a * k; inv.Xy = b * k; inv.Xz = c * k;
            inv.Yy = (Xx * Zz - Xz * Xz) * k;
            inv.Yz = (Xy * Xz - Xx * Yz) * k;
            inv.Zz = (Xx * Yy - Xy * Xy) * k;
            return true;
        }
    }

    // the body's inertia about a point, in world axes
    private static Sym3 InertiaAbout(Rigidbody rb, Vector3 point)
    {
        Quaternion q = rb.rotation * rb.inertiaTensorRotation;
        Vector3 d = rb.inertiaTensor;
        var s = new Sym3();
        s.AddAxis(q * Vector3.right, Mathf.Max(d.x, 0.0005f));
        s.AddAxis(q * Vector3.up, Mathf.Max(d.y, 0.0005f));
        s.AddAxis(q * Vector3.forward, Mathf.Max(d.z, 0.0005f));
        s.AddPoint(rb.mass, rb.worldCenterOfMass - point);
        return s;
    }

    // The torque on body i (the opposite goes on its parent) that turns it by err (axis * radians, world) with the joint's
    // relative spin wRel, at frequency wn, critically damped. carries: it swings everything below it and is sized for that.
    // False = could not be worked out (a body with no usable inertia): the caller uses the old maths.
    private bool MuscleTorque(int i, Vector3 err, Vector3 wRel, float wn, float dt, bool carries, float maxAccel, out Vector3 tau)
    {
        tau = Vector3.zero;
        var b = _bodies[i];
        var p = _bodies[b.Parent];
        Vector3 joint = b.Rb.position;
        Sym3 own = InertiaAbout(b.Rb, joint);
        if (!own.Inverse(out var minv)) return false;
        if (!p.Rb.isKinematic)
        {
            if (!InertiaAbout(p.Rb, joint).Inverse(out var pinv)) return false;
            minv += pinv;
        }
        if (!minv.Inverse(out var m)) return false;

        // where the joint will be at the end of this step
        float kp = wn * wn, kd = 2f * wn;
        float den = 1f + kd * dt + kp * dt * dt;
        Vector3 acc = Vector3.ClampMagnitude((kp * (err - wRel * dt) - kd * wRel) / den, maxAccel);
        tau = m.Mul(acc);
        if (!carries) return true;

        // the same turn for everything it swings: more torque, but its own body takes all of it if the joints below are slack
        Subtree(i, out float sm, out Vector3 scom);
        Sym3 all = own;
        float rest = sm - b.Rb.mass;
        if (rest > 0.01f) all.AddPoint(rest, (scom * sm - b.Rb.worldCenterOfMass * b.Rb.mass) / rest - joint);
        float a = acc.magnitude;
        if (a < 1e-5f) return true;
        float amp = minv.Mul(all.Mul(acc)).magnitude / a;   // how many times harder than its own body needs
        float x = (kp * dt * dt + kd * dt) / den;           // the share of its speed one step takes out as it is
        tau *= Mathf.Clamp(amp, 1f, Mathf.Max(1f, 0.8f / Mathf.Max(x, 1e-4f)));
        return true;
    }
}
