using UnityEngine;

namespace EuphoriaStylePhysics;

// 2026-11-07 (user: "what if we had our own balance controller?" -> "go ahead and start on the balance controller"): Euphoria V3
// only, deaths only (knockdowns may use it later). Replaces V3's outside hold-up, its catch steps and the plain leg struts (which
// toppled: legs carried the weight but nothing kept the body over them). Every physics step:
//  1. the whole body's centre of mass and its speed; from them the capture point, where a foot would have to be to stop the fall
//     (centre of mass + speed / sqrt(g / height), the linear inverted pendulum);
//  2. the planted legs hold the hips up (LegLift: along each leg, the foot pressed into the ground);
//  3. small corrections through the feet push the centre of mass back over them (what ankles and hips can do: weak, the feet are
//     short), held to what the feet can grip;
//  4. when the capture point leaves the feet, the free leg steps to it; once that foot is down it stands, and the check runs again;
//  5. dying weakens all of it: the strength (the death type's support curve) scales the corrections, how far it lets the capture
//     point go before it steps (later), how long a step may be (shorter) and how fast it swings (slower). Below a quarter it no longer
//     steps and falls.
// The stumble a death type wants (its push direction and speed) is a capture point held that far ahead: it keeps stepping that
// way while the push lasts, instead of being dragged by the hips.
internal sealed partial class DeathMotion
{
    // 2026-11-08 (user: "can you also add steps to knockdowns too? they just kinda go limp"; log: 0.47 s on its feet): _kb is a knockdown
    // that stands on this controller for about a second and a half and steps before it goes down
    private bool BalanceOn => (_v2 && !_knock && _style != Style.Physical || _kb) && Plugin.EuphoriaV2;   // 2026-11-10: not for a Physical death
    private bool _kb;
    // a death that tries to step gets what a knockdown's steps get (Slump and Clutch drop to their knees, they keep their own timing)
    private bool DeathSteps => BalanceOn && !_knock && _style is Style.Stagger or Style.LegGives;
    private float _balTravel, _balLift;   // what the feet really did (the step count alone is a timer)

    // 2026-11-08 (user: "make them not always fall over during a knockdown, make them fight to stay up, like in rdr2"): a knockdown may be
    // a fight. The balance controller keeps it up; the knees sag and come back. It is lost when the body really is going over (chest
    // past 60 deg, hips half way down, feet off the ground), when more rounds hit it, or (three in ten) when its strength just runs
    // out, and then it falls as any knockdown does. Won, it is handed back standing (Knockdown.GetUp).
    private bool _kbFight, _kbStayedUp, _kbRun;
    private bool _kbLight;   // 2026-11-10: a light hit: only a quick stumble
    private float _kbLoseAt = -1f, _kbFallFrom;
    private int _kbHits, _kbKicks;
    private float _kbKicked, _kbLastKick = -1f;
    internal bool StayedUp => _kbStayedUp;

    private void KbFightCurve(float d, out float tone, out float support, out float kneel)
    {
        float sag = Smooth(0.05f * d, 0.35f * d, _t) * (1f - Smooth(0.45f * d, 0.9f * d, _t));
        if (_kbLight) sag *= 0.45f;   // it buckles a little and is back
        tone = 1f;
        support = Mathf.Max(0.35f, (0.95f - 0.4f * sag) * (1f - 0.2f * _kbHits));
        kneel = 0.4f * _kneelAmount * sag;
    }

    private bool KbFightOver(Rigidbody pelvis)
    {
        if (!_kbFight) return false;
        var chest = _bodies[_chest].Rb;
        float tilt = Vector3.Angle(chest.rotation * _chestUpLocal, Vector3.up);
        if (_kbLoseAt > 0f && _t >= _kbLoseAt) KbLose("its strength ran out");
        // 2026-11-10 (log: lost at "chest 60/61 deg over" with 1-2 steps taken): a stumble folds that far and is still caught
        else if (_t > 0.2f && tilt > (_kbRun || _kbLight ? 78f : 68f)) KbLose($"chest {tilt:F0} deg over");
        else if (pelvis.position.y - _groundY < (_kbRun || _kbLight ? 0.4f : 0.45f) * (_pelvisY0 - _groundY)) KbLose("its hips went down");
        else if (_t > 0.4f && _contact < 0.5f) KbLose("its feet left the ground");
        else if (_t >= _dur && (Flat3(pelvis.velocity).magnitude < 1.2f || _t >= _dur + 0.25f))
        {
            _kbStayedUp = true;
            _endReason = "stayed up";
            return true;
        }
        return false;
    }

    private void KbLose(string why)
    {
        Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: loses the fight at {_t:F2} s, {why} ({_balSteps} steps)");
        _kbFight = false;
        _kbFallFrom = _t;
        float nd = _t + Rand(0.3f, 0.55f);
        ShiftAfterFeet(nd - _dur);
        _dur = nd;
    }

    // another round while it fights: it is knocked along, weaker, and may lose it
    private void KbHit(Vector3 dir)
    {
        if (!_kbFight) return;
        _kbHits++;
        Vector3 d = Flat(dir);
        // 2026-11-10 (user: "they are getting launched when i shoot them"; raid log 10:27: 8 of 11 knockdowns "whole body at 3.5-3.8 m/s"
        // 0.15-0.45 s in, feet 0.3-0.55 m off the ground a moment later, got up 5-10 m away; all of them bots that fought to stay up and were
        // still being shot): every further round added 0.35 m/s to everything above the knees, with no limit. Ten rounds of full auto is
        // 3.5 m/s on the trunk with the feet left behind: thrown, not knocked. Each round now adds half of what the one before did, 0.7 m/s
        // in all, and rounds closer together than 0.07 s count as one. (Last time I blamed the limb guard for this; that was wrong.)
        if (_t - _kbLastKick >= 0.07f && _kbKicked < 0.7f)
        {
            float kick = Mathf.Min(0.35f * Mathf.Pow(0.5f, _kbKicks), 0.7f - _kbKicked);
            _kbKicks++;
            _kbKicked += kick;
            _kbLastKick = _t;
            foreach (var b in _bodies)
                if (b.Role is not (Role.CalfL or Role.CalfR or Role.FootL or Role.FootR)) b.Rb.velocity += d * kick;
        }
        // 2026-11-08 (log: 5 of 8 lost fights went at 0.00-0.20 s, 3 of 12 won): the rest of the same burst that knocked it was ending the fight
        // before it began. The first 0.4 s of rounds only push it, and a round after that is a smaller risk.
        if (_t < 0.4f) return;
        // 2026-11-10: under the v2 preset not a growing chance a round, but a count: it takes three more (by Toughness), the fourth ends it
        if (Plugin.CauseOn ? _kbHits > Mathf.Max(1, Mathf.RoundToInt(3f * Plugin.Toughness.Value)) : _kbHits >= 5 || _rnd.NextDouble() < 0.12f * _kbHits)
            KbLose($"{_kbHits} more rounds");
    }

    private Vector3 _balWantV;                 // the stumble it wants this step (m/s, flat)
    private int _balSteps;
    private float _balMaxErr, _balMaxErrStand, _balTime, _balRest, _balSwingT, _balSwing;
    private Vector3 _balFrom, _balTo;
    private bool _balFellLogged;

    private void Balance(Rigidbody pelvis, float fy, float strength, float dt)
    {
        float g = -Physics.gravity.y;
        float m = 0f;
        Vector3 c = Vector3.zero, v = Vector3.zero;
        foreach (var b in _bodies)
        {
            var rb = b.Rb;
            m += rb.mass;
            c += rb.worldCenterOfMass * rb.mass;
            v += rb.velocity * rb.mass;
        }
        if (m <= 0f) return;
        c /= m;
        v /= m;
        float h = Mathf.Clamp(c.y - _groundY, 0.4f, 1.3f);
        float w0 = Mathf.Sqrt(g / h);
        Vector3 cp = new Vector3(c.x + v.x / w0, 0f, c.z + v.z / w0);
        Vector3 want = new Vector3(_balWantV.x, 0f, _balWantV.z) / w0;

        LegLift(pelvis, fy);   // the planted legs hold the hips up (DeathMotion.Legs.cs)
        _balTime += dt;

        int n = 0;
        Vector3 feet = Vector3.zero;
        for (int i = 0; i < 2; i++)
            if (StanceFoot(i, out _, out var a)) { feet += new Vector3(a.x, 0f, a.z); n++; }
        if (n > 0)
        {
            feet /= n;
            Vector3 e = cp - (feet + want);   // for stepping: where it wants to be relative to the feet
            Vector3 eb = cp - feet;           // for steadying: only back over the feet, never toward the stumble (that dragged it)
            _balMaxErr = Mathf.Max(_balMaxErr, eb.magnitude);
            if (strength > 0.25f) _balMaxErrStand = Mathf.Max(_balMaxErrStand, eb.magnitude);   // the collapse runs ahead of the feet anyway
            // 2026-11-08 (user: "maybe it just feels unsycned?"; log: 1.34 m ahead of its feet on average): the feet could not catch
            // what the hips were doing. While it still stands, the ground holds its speed to what its legs can follow.
            Vector3 vFlat = new Vector3(v.x, 0f, v.z);
            float vMax = Mathf.Lerp(0.6f, 1.4f, strength);
            float over = vFlat.magnitude - vMax;
            if (strength > 0.25f && over > 0f)
                pelvis.AddForce(-vFlat.normalized * Mathf.Min(m * 6f * over, 0.6f * Mathf.Max(_lastLift, 0f)));
            // the ankles and hips: a small push back over the feet, through the feet
            Vector3 fb = -eb * (m * w0 * w0 * 0.6f * strength);
            fb = Vector3.ClampMagnitude(fb, Mathf.Min(0.25f * m * g * strength, 0.8f * Mathf.Max(_lastLift, 0f)));
            if (fb.sqrMagnitude > 1e-4f)
            {
                pelvis.AddForce(fb);
                for (int i = 0; i < 2; i++)
                    if (StanceFoot(i, out var calf, out var a)) calf.AddForceAtPosition(-fb / n, a);
            }
            // a step when the capture point is past what it can hold (weaker: lets it go further first)
            // 2026-11-10 (user: "can you also make the stepping look more natural? ... it looks kinda bad"; log, 81 bodies: 3.8 steps
            // each, 0.41 m a step, one every 0.3 s, ankles 3-10 cm off the ground): a shuffle. It now waits a little longer before it
            // steps, steps past where it has to (one step that settles it instead of three that chase it), and stands on both feet
            // for a moment between steps.
            float holdable = Mathf.Lerp(0.2f, 0.12f, strength);
            // aimed at where the body will be when the foot lands, not where it is now
            if (_stepLeg < 0 && _balRest <= 0f && strength > 0.25f && e.magnitude > holdable)
                StartBalanceStep(cp + want * 0.5f + e.normalized * 0.1f + vFlat * (0.7f * (BalanceSwingTime(strength) + 0.07f)), strength);
        }
        if (_stepLeg >= 0) SwingBalanceStep(dt, strength);
        _balRest -= dt;
        if (strength <= 0.25f && !_balFellLogged && _balTime > 0.2f)
        {
            _balFellLogged = true;
            if (Plugin.VerboseLog.Value) Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: balance gave out at {_t:F2} s after {_balSteps} steps");
        }
    }

    private void StartBalanceStep(Vector3 target, float strength)
    {
        // the foot that is farther from where it has to go steps (the trailing one); the other one stands
        float dl = Flat3(_ankleL.position - target).sqrMagnitude, dr = Flat3(_ankleR.position - target).sqrMagnitude;
        int leg = dl > dr ? 0 : 1;
        // 2026-11-07 (review): with only one foot down, that one stands and the other steps (never lift the only stance foot)
        bool downL = StanceFoot(0, out _, out _), downR = StanceFoot(1, out _, out _);
        if (downL != downR) leg = downL ? 1 : 0;
        var stand = leg == 0 ? _ankleR : _ankleL;
        Vector3 st = new Vector3(stand.position.x, 0f, stand.position.z);
        float maxLen = Mathf.Lerp(0.35f, 0.75f, strength);
        Vector3 to = st + Vector3.ClampMagnitude(new Vector3(target.x, 0f, target.z) - st, maxLen);
        // not onto the other foot: at least a foot's width beside it
        Vector3 side = to - st;
        if (side.magnitude < 0.14f) to = st + (side.sqrMagnitude > 1e-6f ? side.normalized : bodyRightNow() * (leg == 0 ? -1f : 1f)) * 0.14f;
        // 2026-11-10 (same screenshot: "the legs are too close to each other"): a step only had to end a foot's width from the other
        // foot in ANY direction, so the feet lined up one behind the other with the knees together. It ends at least 20 cm out on
        // its own side of the standing foot.
        {
            Vector3 r0 = Flat3(bodyRightNow());
            if (r0.sqrMagnitude > 1e-4f)
            {
                r0.Normalize();
                float own = leg == 0 ? -1f : 1f;
                float lat = Vector3.Dot(to - st, r0) * own;
                if (lat < 0.2f) to += r0 * (own * (0.2f - lat));
            }
        }
        var a = leg == 0 ? _ankleL : _ankleR;
        _stepLeg = leg;
        _balFrom = new Vector3(a.position.x, 0f, a.position.z);
        // a step is a step: never a 10 cm shuffle of the foot (unless that would cross the standing one)
        Vector3 go = to - _balFrom;
        float minLen = Mathf.Lerp(0.2f, 0.3f, strength);
        if (go.magnitude < minLen && go.sqrMagnitude > 1e-4f)
        {
            Vector3 longer = _balFrom + go.normalized * minLen;
            if ((longer - st).magnitude >= 0.14f && (longer - st).magnitude <= maxLen + 0.1f) to = longer;
        }
        _balTo = to;
        go = to - _balFrom;
        _balLen = go.magnitude;
        Vector3 f0 = Flat3(_bodies[_pelvis].Rb.rotation * _fwdLocal);
        _balFwd = go.sqrMagnitude > 1e-4f && f0.sqrMagnitude > 1e-4f ? Vector3.Dot(go.normalized, f0.normalized) : 0f;
        _balSwingT = 0f;
        // a long step takes longer than a short one (0.2 s for 0.75 m was a snap)
        _balSwing = BalanceSwingTime(strength) + 0.14f * Mathf.Clamp01(_balLen / 0.75f);
    }

    private float _balLen, _balFwd;

    private static float BalanceSwingTime(float strength) => Mathf.Lerp(0.3f, 0.24f, strength);

    // 2026-11-10: the leg that steps LIFTS: the knee bends and comes up through the swing and the thigh goes the way the foot is
    // going, on the leg's own muscles. Before, only the ankle was pulled along a low arc with the leg's muscles at a quarter, so the
    // knee stayed nearly straight and the foot skimmed the ground. Angles are world, about the body's right (as Curl): thigh
    // forward is negative, the shin is the thigh's angle plus the knee's bend.
    private Quaternion SwingPose(Role role, Vector3 bodyRight)
    {
        if (_balSwing <= 0f) return Quaternion.identity;
        float s = Mathf.Clamp01(_balSwingT / _balSwing);
        float lift = Mathf.Sin(Mathf.PI * s);
        float big = Mathf.Lerp(0.6f, 1f, Mathf.Clamp01(_balLen / 0.6f));
        float dirF = Mathf.Max(_balFwd, -0.3f);                  // a step back: the thigh barely goes back, the knee still bends
        float thigh = -(26f * lift + 14f * s) * dirF * big;
        float knee = 58f * lift * big * (1f - 0.3f * Mathf.Max(0f, _balFwd) * s);
        switch (role)
        {
            case Role.ThighL: case Role.ThighR: return Quaternion.AngleAxis(thigh, bodyRight);
            case Role.CalfL: case Role.CalfR: return Quaternion.AngleAxis(thigh + knee, bodyRight);
            default: return Quaternion.identity;
        }
    }

    private void SwingBalanceStep(float dt, float strength)
    {
        _balSwingT += dt;
        float s = Mathf.Clamp01(_balSwingT / _balSwing);
        var calf = _bodies[_stepLeg == 0 ? _calfL : _calfR].Rb;
        var ankle = _stepLeg == 0 ? _ankleL : _ankleR;
        Vector3 flat = Vector3.Lerp(_balFrom, _balTo, s * s * (3f - 2f * s));
        Vector3 goal = new Vector3(flat.x, _groundY + 0.06f + (0.1f + 0.1f * Mathf.Clamp01(_balLen / 0.75f)) * Mathf.Sin(Mathf.PI * s), flat.z);
        Vector3 vb = Flat3(_bodies[_pelvis].Rb.velocity);
        Vector3 vf = calf.GetPointVelocity(ankle.position) - vb;
        Vector3 f = calf.mass * (450f * (goal - ankle.position) - 42f * vf);   // firmer: the swing is shorter now
        calf.AddForceAtPosition(Vector3.ClampMagnitude(f, calf.mass * (80f + 120f * strength)), ankle.position);
        _balLift = Mathf.Max(_balLift, ankle.position.y - _groundY - 0.06f);
        if (s >= 1f)
        {
            _balTravel += Flat3(ankle.position - _balFrom).magnitude;
            _stepLeg = -1;
            _balSteps++;
            _stepsDone++;   // every step costs the legs (V2's weakening)
            _balRest = Mathf.Lerp(0.1f, 0.05f, strength);   // both feet down for a moment (was 0.02: the next foot left at once)
        }
    }

    private string BalanceReport() => _balTime > 0f
        ? $", balance: {_balSteps} steps, feet moved {_balTravel:F2} m in all, lifted up to {_balLift * 100f:F0} cm, worst {_balMaxErr:F2} m off its feet ({_balMaxErrStand:F2} m while standing), held {_balTime:F1} s"
        : "";
}
