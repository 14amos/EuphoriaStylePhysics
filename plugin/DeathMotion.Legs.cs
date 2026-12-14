using UnityEngine;

namespace EuphoriaStylePhysics;

// 2026-11-07 (user: "why do ragdolls float? ... it doesnt look like theyre stepping just floating by the pelvis" -> "lets start with
// it on v3 only"): Euphoria V3 only. The hold-up used to lift the pelvis from outside and push it along, with the legs dangling
// under it. Here the same lift and push go through the legs: each foot on the ground pushes along its leg (foot to hips) and the
// opposite force presses that foot into the ground, so the legs carry the body. A foot not under the hips pushes the hips away
// from it (the body tips over its feet and has to step); with no foot on the ground nothing holds it up at all. The sideways
// push is held to what the planted feet can grip (friction 0.8 of the weight they carry). The trunk's upright torques are kept.
internal sealed partial class DeathMotion
{
    // 2026-11-07: the plain struts toppled every V3 body (log: chest 100-160 deg in 0.6 s, no steps); the balance controller uses LegLift
    private bool LegStruts => false;
    private float _balFy;
    private float _lastLift, _strutFrames, _strutNoFoot;

    private bool StanceFoot(int i, out Rigidbody calf, out Vector3 ankle)
    {
        calf = null; ankle = Vector3.zero;
        if (_stepLeg == i) return false;   // swinging
        var c = i == 0 ? _calfL : _calfR;
        var a = i == 0 ? _ankleL : _ankleR;
        if (c < 0 || a == null) return false;
        calf = _bodies[c].Rb;
        ankle = a.position;
        return ankle.y - _groundY < 0.2f;
    }

    // the vertical hold-up fy (N), carried by the feet on the ground
    private void LegLift(Rigidbody pelvis, float fy)
    {
        _strutFrames++;
        int n = 0;
        for (int i = 0; i < 2; i++) if (StanceFoot(i, out _, out _)) n++;
        _lastLift = 0f;
        if (n == 0 || fy <= 0f) { if (n == 0) _strutNoFoot++; return; }
        float g = -Physics.gravity.y, share = fy / n;
        for (int i = 0; i < 2; i++)
        {
            if (!StanceFoot(i, out var calf, out var ankle)) continue;
            Vector3 leg = pelvis.position - ankle;
            float len = leg.magnitude;
            if (len < 0.2f) continue;
            Vector3 dir = leg / len;
            if (dir.y < 0.25f) continue;   // the leg lies nearly flat: it cannot hold anything up
            // 2026-11-07 (user: "they kinda get launched"; log: bodies 2-5 m from where they died, up to 2.8 m off their own feet):
            // pushing along a trailing leg shoved the hips forward harder the further the foot trailed (a catapult). The leg now only
            // lifts, straight up, less the more it slants; moving the body sideways is the balance controller's job.
            float upright = Mathf.InverseLerp(0.5f, 0.9f, dir.y);
            Vector3 f = Vector3.up * Mathf.Min(share * upright, 1.5f * _mass * g);
            pelvis.AddForce(f);
            // 2026-11-10 (user screenshot of a bot fighting to stay up: "the ragdoll sinks a tiny bit into the ground"): what lifts the
            // hips presses the foot down just as hard, and EFT's foot shapes give under that. Once the ankle is lower than it stands
            // (6 cm over the ground), the press eases off, to a third at 2 cm.
            // 2026-11-10 15:5x: THAT WAS A LAUNCHER, taken out. Easing the press on the foot while the lift on the hips stayed whole left
            // a net upward force of up to 65% of the lift (itself up to 1.5 x body weight a leg) whenever an ankle read as low: log
            // "Pelvis at 9.1 m/s (up 5.7) at 0.84 s", "RThigh1 at 9.0 (up 7.4) at 0.70 s", get-ups 6 m from where they stood, in every
            // session since it went in at 14:16. Lift and press are equal again, whatever the foot does.
            // 2026-11-10 15:5x (user screenshot, boots a little into the floor: "the feet still clip into the ground a tiny bit"): a
            // second go at it, fenced in so it cannot throw anything. The press eases by at most 30%, only while the ankle is within
            // 5 cm UNDER its standing height (further under is not this floor: a step, a slope, a fall) and is not moving up or down
            // faster than 0.5 m/s. A body that starts to rise takes its ankle out of that band and the easing is gone.
            float low = _groundY + 0.06f - ankle.y;
            float ease = low > 0f && low < 0.05f && Mathf.Abs(calf.GetPointVelocity(ankle).y) < 0.5f ? 0.3f * Mathf.Clamp01(low / 0.03f) : 0f;
            // 2026-11-10 16:3x (user: "also they look kinda floaty"): and floaty is what a lift with less than its full press under
            // it looks like. Out again; lift and press are equal. The feet sink a little: that is the lesser evil.
            ease = 0f;
            calf.AddForceAtPosition(-f * (1f - ease), ankle);
            _lastLift += f.y;
        }
    }

    // the sideways drive fh (N): only through feet that grip, never more than they can hold
    private void LegDrive(Rigidbody pelvis, Vector3 fh)
    {
        int n = 0;
        for (int i = 0; i < 2; i++) if (StanceFoot(i, out _, out _)) n++;
        if (n == 0 || _lastLift <= 0f) return;
        Vector3 f = Vector3.ClampMagnitude(fh, 0.8f * _lastLift);
        pelvis.AddForce(f);
        for (int i = 0; i < 2; i++)
            if (StanceFoot(i, out var calf, out var ankle)) calf.AddForceAtPosition(-f / n, ankle);
    }

    private string LegReport() => _strutFrames > 0
        ? $", legs carried it {100f * (1f - _strutNoFoot / _strutFrames):F0}% of the time it was held up"
        : "";
}
