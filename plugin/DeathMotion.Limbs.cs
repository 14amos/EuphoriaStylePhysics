using UnityEngine;

namespace EuphoriaStylePhysics;

// 2026-11-10 (user: "make the damn muscles/limbs respect themselves, theres so much collision and limbs inside limbs"): what was there:
//  - knocked down, a body's own colliders ignore each other for the whole knockdown (Knockdown.GoDown: EFT's hit shapes overlap by
//    design and buzzed when they collided), so nothing at all kept an arm out of a leg or a leg out of the trunk;
//  - dying, the corpse's own colliders do collide, but they are thinner than the clothes and a hand has none, and a muscle pulling a
//    limb to its pose pushes it through the little that is there.
// So while this motion drives a body, each arm and leg is a capsule of the thickness you see (thigh, calf to the ankle, upper arm,
// forearm to the palm), and two that come closer than their thicknesses are pushed apart: a one-sided spring and damper on the pair's
// reduced mass, capped, equal and opposite, so it adds no momentum and cannot buzz. Knocked down, the same for a hand, elbow, knee or
// ankle inside the trunk (a dying body already has JointGuard.Arms for that). Limp corpses afterwards are left to EFT's colliders.
internal sealed partial class DeathMotion
{
    private struct Seg
    {
        public Rigidbody Rb;
        public Vector3 A, B;
        public float R;
        public int Limb;      // 0/1 legs, 2/3 arms
        public bool Root;     // starts at the hip or shoulder
        public bool Ok;
    }

    private readonly Seg[] _segs = new Seg[8];
    private int _limbPushes;
    private float _limbDeepest;

    // 2026-11-10 (user screenshot: a body thrown up onto a tank, "they are getting launched when i shoot them"; log: 7 bodies with their feet
    // 0.3-0.4 m off the ground half a second into a knockdown, a thigh at 10 m/s going up, got up 10-15 m away; none in the raid before):
    // at 36 / 320 this was a launcher. A hand held on a hip or belly wound sits inside the thigh's and the trunk's thickness by design, so
    // the pair was pushed apart at the full cap for as long as the muscles held the hand there; the thigh's half went down the leg into
    // the ground, and what the ground gave back lifted the body. Back to the first build's 28 / 160 (0 launches in its raid), a shallower
    // spring, and an arm that is being held somewhere on purpose is left alone (see KeepLimbsApart).
    // 2026-11-10 (user: "still horrible collision with the body parts, they do not respect each other at all"): 160 N / 5 cm was my
    // halving of it for the launches, which turned out to be KbHit's kicks. Back up, past where it was (320 N / 10 cm).
    private const float LimbOmega = 45f, LimbMaxForce = 420f, LimbDepthMax = 0.1f;
    private const float ThighR = 0.085f, CalfR = 0.058f, UpperR = 0.052f, ForeR = 0.042f;

    private string LimbsReport() => _limbPushes > 0 ? $", limbs kept apart {_limbPushes} steps (deepest {_limbDeepest * 100f:F0} cm)" : "";

    private void KeepLimbsApart(float dt)
    {
        if (_t < 0.05f || dt <= 0f) return;
        // the pose it was hit in may have limbs together (both hands on the gun): eased in, so they part instead of jumping
        float ease = Smooth(0.05f, 0.45f, _t);
        float omega = Mathf.Min(LimbOmega, 0.6f / dt);

        for (int i = 0; i < 2; i++)
        {
            var thigh = _bodies[i == 0 ? _thighL : _thighR].Rb;
            var calf = _bodies[i == 0 ? _calfL : _calfR].Rb;
            var ankle = i == 0 ? _ankleL : _ankleR;
            bool legOk = thigh != null && calf != null && !Shrunk(thigh.transform) && !Shrunk(calf.transform);
            _segs[i * 2] = new Seg { Rb = thigh, A = legOk ? thigh.position : default, B = legOk ? calf.position : default, R = ThighR, Limb = i, Root = true, Ok = legOk };
            _segs[i * 2 + 1] = new Seg { Rb = calf, A = legOk ? calf.position : default, B = legOk && ankle != null ? ankle.position : default, R = CalfR, Limb = i, Ok = legOk && ankle != null };

            var a = _arms[i];
            bool armOk = a.Ok && a.Up >= 0 && a.Fore >= 0 && _bodies[a.Up].Rb != null && _bodies[a.Fore].Rb != null &&
                         !Shrunk(_bodies[a.Up].Rb.transform) && !Shrunk(_bodies[a.Fore].Rb.transform);
            // an arm with a job (hand on the wound, on the ground, on a wall, on a grip) is where its muscles put it, against a surface
            if (armOk && ((i == _woundArm || i == _woundArm2) && !_woundGaveUp[i] || i == _wallArm || i == _gripArm && !_gripDone)) armOk = false;
            if (armOk)
            {
                Rigidbody up = _bodies[a.Up].Rb, fore = _bodies[a.Fore].Rb;
                Vector3 palm = a.Palm != null ? a.Palm.position : fore.position + (fore.position - up.position).normalized * a.ForeLen;
                _segs[4 + i * 2] = new Seg { Rb = up, A = up.position, B = fore.position, R = UpperR, Limb = 2 + i, Root = true, Ok = true };
                _segs[5 + i * 2] = new Seg { Rb = fore, A = fore.position, B = palm, R = ForeR, Limb = 2 + i, Ok = true };
            }
            else
            {
                _segs[4 + i * 2] = default;
                _segs[5 + i * 2] = default;
            }
        }

        bool legsBusy = _pelvis >= 0 && _bodies[_pelvis].Rb.position.y - _groundY > 0.5f;
        bool pushed = false;
        for (int i = 0; i < _segs.Length; i++)
        {
            if (!_segs[i].Ok) continue;
            for (int j = i + 1; j < _segs.Length; j++)
            {
                if (!_segs[j].Ok || _segs[i].Limb == _segs[j].Limb) continue;
                Seg s1 = _segs[i], s2 = _segs[j];
                // legs under a body on its feet pass each other every step: only once it is down
                if (s1.Limb < 2 && s2.Limb < 2 && legsBusy) continue;
                // the two thighs meet at the hips: only what is past the first third of each counts
                if (s1.Root && s2.Root && s1.Limb < 2 && s2.Limb < 2)
                {
                    s1.A = Vector3.Lerp(s1.A, s1.B, 0.35f);
                    s2.A = Vector3.Lerp(s2.A, s2.B, 0.35f);
                }
                Closest(s1.A, s1.B, s2.A, s2.B, out Vector3 p1, out Vector3 p2);
                Vector3 n = p1 - p2;
                float dist = n.magnitude;
                float depth = s1.R + s2.R - dist;
                if (depth <= 0f) continue;
                if (dist < 1e-4f)
                {
                    // axes crossing: any way out across both will do
                    n = Vector3.Cross(s1.B - s1.A, s2.B - s2.A);
                    if (n.sqrMagnitude < 1e-6f) n = Vector3.up;
                    n.Normalize();
                }
                else n /= dist;
                if (PushPair(s1.Rb, p1, s2.Rb, p2, n, depth, omega, ease)) pushed = true;
            }
        }

        // knocked down: nothing else keeps a limb out of the trunk (own colliders are off)
        if (_chest >= 0 && _pelvis >= 0 && _segs[4].Ok && _segs[6].Ok)
        {
            var chest = _bodies[_chest].Rb;
            Vector3 top = _head >= 0 && _bodies[_head].Rb != null ? Vector3.Lerp(chest.position, _bodies[_head].Rb.position, 0.5f) : chest.position;
            if (JointGuard.Trunk.Make(_bodies[_pelvis].Rb.position, top, _segs[4].A, _segs[6].A, out var trunk))
                for (int i = 0; i < _segs.Length; i++)
                {
                    bool arm = _segs[i].Limb >= 2;
                    // forearms and calves; thighs start in it. 2026-11-10 (user screenshot, a body on its side with its arm coming
                    // out through its own chest: "another limb collision"): the upper arm starts in it too, but its elbow end has no
                    // business there, so that end is tested as well.
                    if (!_segs[i].Ok || _segs[i].Root && !arm) continue;
                    float hw = arm ? JointGuard.PalmHalfWidth : 0.17f, hd = arm ? JointGuard.PalmHalfDepth : 0.13f;
                    for (int k = 0; k < 2; k++)
                    {
                        if (_segs[i].Root && k == 1) continue;   // an upper arm: its elbow end only
                        Vector3 p = k == 0 ? _segs[i].B : Vector3.Lerp(_segs[i].A, _segs[i].B, 0.5f);
                        if (!trunk.Inside(p, hw, hd, out Vector3 outward, out float depth) || depth <= 0f) continue;
                        // the way out pointed into the ground (the body lies ON the arm): nothing could give, and the arm stayed in
                        // the chest. Out along the ground then, to whichever side it already leans.
                        if (outward.y < -0.3f && HeightAboveGround(p) < 0.2f)
                        {
                            Vector3 flatOut = Flat3(outward);
                            if (flatOut.sqrMagnitude < 0.01f) flatOut = Flat3(p - chest.position);
                            if (flatOut.sqrMagnitude > 1e-4f) outward = flatOut.normalized;
                        }
                        if (PushPair(_segs[i].Rb, p, chest, p, outward, depth, omega, ease)) pushed = true;
                    }
                }
        }
        if (pushed) _limbPushes++;
    }

    // a one-sided spring and damper along n (from b to a) on the pair's reduced mass; equal and opposite
    private bool PushPair(Rigidbody a, Vector3 pa, Rigidbody b, Vector3 pb, Vector3 n, float depth, float omega, float ease)
    {
        if (a == null || b == null || a == b || a.isKinematic || b.isKinematic) return false;
        float m = a.mass * b.mass / (a.mass + b.mass);
        float closing = Vector3.Dot(a.GetPointVelocity(pa) - b.GetPointVelocity(pb), n);   // < 0: still going in
        float f = m * (omega * omega * Mathf.Min(depth, LimbDepthMax) - 2f * omega * closing);
        // 2026-11-10 (user: "i did see some twitching before"): the full brake came on the instant two parts touched and went off the
        // instant they parted, so parts resting against each other chattered. It now comes in over the first 2 cm.
        f = Mathf.Min(f, LimbMaxForce) * ease * Mathf.Clamp01(depth / 0.02f);
        if (f <= 0f) return false;
        a.AddForceAtPosition(n * f, pa);
        b.AddForceAtPosition(-n * f, pb);
        if (depth > _limbDeepest) _limbDeepest = depth;
        return true;
    }

    // closest points of two line pieces
    private static void Closest(Vector3 a0, Vector3 a1, Vector3 b0, Vector3 b1, out Vector3 pa, out Vector3 pb)
    {
        Vector3 d1 = a1 - a0, d2 = b1 - b0, r = a0 - b0;
        float a = Vector3.Dot(d1, d1), e = Vector3.Dot(d2, d2), f = Vector3.Dot(d2, r);
        float s, t;
        if (a <= 1e-8f && e <= 1e-8f) { pa = a0; pb = b0; return; }
        if (a <= 1e-8f) { s = 0f; t = Mathf.Clamp01(f / e); }
        else
        {
            float c = Vector3.Dot(d1, r);
            if (e <= 1e-8f) { t = 0f; s = Mathf.Clamp01(-c / a); }
            else
            {
                float b = Vector3.Dot(d1, d2), den = a * e - b * b;
                s = den > 1e-8f ? Mathf.Clamp01((b * f - c * e) / den) : 0f;
                t = (b * s + f) / e;
                if (t < 0f) { t = 0f; s = Mathf.Clamp01(-c / a); }
                else if (t > 1f) { t = 1f; s = Mathf.Clamp01((b - c) / a); }
            }
        }
        pa = a0 + d1 * s;
        pb = b0 + d2 * t;
    }
}
