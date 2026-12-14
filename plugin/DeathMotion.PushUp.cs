using UnityEngine;

namespace EuphoriaStylePhysics;

// 2026-11-09 (user: "the main thing id like to try, is bodies animating themselves ... cant we just have the ragdoll attempt to get up on
// its own"): a knocked-down body on its front gets up as far as its hands and knees with no clip: one behaviour that reads how the body
// lies and what its hands touch, and picks its next goal. Setting "Get up on its own muscles (test)", off by default.
//   Plant: hands go to the ground under the shoulders.
//   Push:  the chest rises. It needs a hand on the ground: no hand, no lift, so a body cannot float up.
//   Knee:  the hips rise and the knees come under them, one leg leading.
//   Hold:  a moment on hands and knees, then Knockdown blends it up into EFT's standing pose.
//   Collapse: an arm gave way, a round hit it, or it could not lift: it drops, and tries again weaker (3 tries).
// Real muscle alone cannot lift this body reliably, so the lift is partly an assist: PushReaction of each force goes back down through the
// hand or knee, the rest is not paid for. Fika clients do not play it (they lie until the host says it is up).
internal sealed partial class DeathMotion
{
    private enum Pu { Off, Plant, Push, Knee, Hold, Foot, Rise, Stand, Collapse }

    private const int PuMaxTries = 3;
    private const float PuChestH = 0.48f, PuKneeChestH = 0.52f, PuHipsH = 0.40f, PuTimeout = 13f;
    // share of the lift that goes down through the hand or knee. 2026-11-10 (user: "sometimes they fall through the floor"; a body half
    // through a grate): it was 0.4, which is 100-250 N down on a 1.5 kg forearm, more than the push-out (capped at EFT's corpse speed)
    // gives back on a thin floor. Now a token, and never more on one part than PuDownMax times its own weight.
    private const float PushReaction = 0.12f, PuDownMax = 4f;
    private const float PuPalmDown = 0.18f;    // a palm this close to the ground counts as planted

    private Pu _pu;
    // 2026-11-10 (user's clip: 7 s lying still, a small push-up, then a snap to standing; "Yes, rework it"): from hands and knees it now
    // brings one foot under it (Foot), stands up on its legs (Rise) and is only handed back to EFT once upright (Stand).
    private float _puGyHips, _puLegLen, _puTrunk, _puRiseFrom, _puLag;
    private readonly Vector3[] _puPlant = new Vector3[2];
    private readonly bool[] _puPlantSet = new bool[2];
    private bool _puTried, _puOk;
    private int _puTry;
    private float _puT, _puStart, _puStr = 1f, _puFailAt = -1f, _puDur, _puFrom, _puHipsFrom, _puBestChest, _puBestHips, _puGy, _puNextRay, _puCollapseFor, _puMaxSpeed;
    private int _puLead;
    private Vector3 _puAlong;
    private readonly Vector3[] _puHand = new Vector3[2];
    private readonly bool[] _puHandSet = new bool[2];

    // it got to its hands and knees: Knockdown blends it up from there instead of a clip or EFT's prone
    internal bool PushedUp => _puOk;
    internal bool StoodUp => _puOk && _puStood;   // 2026-11-10: all the way to its feet, not only to hands and knees
    private bool _puStood;
    private bool _puBack, _puElbowLogged, _puPushLogged;
    private float _puFloat, _puFloatMax;   // how far the lower foot is off the ground while it stands up (smoothed; the most seen)
    private const float PuSitLong = 50f;   // sitting, how far the long leg is swung forward at the hip
    private bool _puDeath, _dieTrying;
    private int _puDeathTries = 1;
    private float _puHoldFor = 0.25f;   // 2026-11-10: getting up from its back

    // its time on the ground is over: true = the push-up starts and the motion goes on
    private bool PushUpStart()
    {
        // 2026-11-10 16:5x (user's clip: a knocked-down bot that failed three tries to get up "looks and sounds like hes dying, then he
        // gets up ... some of the knockdowns in here are good, but as deaths"): so it is a death too. A dying body that lies hurt may,
        // at the end of that, try once or twice to get up (_dieTrying, setting "Dying: tries to get up chance"); its arms always
        // give way, and it stays where it drops.
        if (_puTried || (!_knock && !_dieTrying) || _remote || _sitFor > 0f || _kbStayedUp || !Plugin.PhysicalGetUp.Value) return false;
        _puTried = true;
        _puDeath = !_knock;
        _puDeathTries = _rnd.Next(1, 3);
        if (_puDeath) Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {Plugin.Clock} {_name}: dying, it tries to get up ({_puDeathTries} tries in it)");
        if (_chest < 0 || _pelvis < 0 || !_arms[0].Ok && !_arms[1].Ok) return false;
        var chest = _bodies[_chest].Rb;
        var pelvis = _bodies[_pelvis].Rb;
        float front = (chest.rotation * _chestFwdLocal).y;
        // 2026-11-10: on its back (or more on its back than on its front) it gets up the other way: hands on the ground beside its
        // hips, sits up on them, draws its feet in, rocks forward onto them and stands. Same stages, other numbers (_puBack).
        _puBack = front > 0f;
        float lying = HeightAboveGround(pelvis.position);
        if (lying > 0.6f)
        {
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: no push-up, hips {lying:F2} m off the ground");
            return false;
        }
        Vector3 along = Flat3((_head >= 0 ? _bodies[_head].Rb.position : chest.position) - pelvis.position);
        if (along.sqrMagnitude < 0.01f) return false;
        _puAlong = along.normalized;
        _puStart = _t;
        _puStr = Rand(0.85f, 1.15f);
        _puLead = _rnd.Next(2);
        _puHoldFor = Rand(0.2f, 0.7f);
        _puGy = _puGyHips = pelvis.position.y - Mathf.Min(lying, 0.4f);
        _puNextRay = 0f;
        _puLegLen = 0f;
        if (_thighL >= 0 && _calfL >= 0 && _ankleL != null)
            _puLegLen = Vector3.Distance(_bodies[_thighL].Rb.position, _bodies[_calfL].Rb.position) + Vector3.Distance(_bodies[_calfL].Rb.position, _ankleL.position) + 0.07f;
        _puLegLen = Mathf.Clamp(_puLegLen, 0.75f, 1.05f);
        _puTrunk = Mathf.Clamp(Vector3.Distance(chest.position, pelvis.position), 0.25f, 0.6f);
        PuEnter(Pu.Plant);
        Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {Plugin.Clock} {_name}: {(_puBack ? "sits up from its back" : "push-up starts")}, front {front:F2}, strength {_puStr:F2}");
        return true;
    }

    private void PuEnter(Pu stage)
    {
        _pu = stage;
        _puT = 0f;
        if (stage == Pu.Rise) _puPlantSet[0] = _puPlantSet[1] = false;
        if (stage == Pu.Plant || stage == Pu.Collapse) _puLag = 0f;
        if (stage == Pu.Foot && _puBack) { _puHandSet[0] = _puHandSet[1] = false; _puPushLogged = false; }
        if (stage != Pu.Plant) return;
        _puHandSet[0] = _puHandSet[1] = false;
    }

    // how far the more folded knee is bent, in degrees (0 = straight leg)
    private float PuKneeBend()
    {
        float best = 0f;
        for (int i = 0; i < 2; i++)
        {
            int ti = i == 0 ? _thighL : _thighR, ci = i == 0 ? _calfL : _calfR;
            var ankle = i == 0 ? _ankleL : _ankleR;
            if (ti < 0 || ci < 0 || ankle == null) continue;
            Vector3 upper = _bodies[ci].Rb.position - _bodies[ti].Rb.position, lower = ankle.position - _bodies[ci].Rb.position;
            if (upper.sqrMagnitude < 1e-4f || lower.sqrMagnitude < 1e-4f) continue;
            best = Mathf.Max(best, Vector3.Angle(upper, lower));
        }
        return best;
    }

    private bool PuFinish(bool ok, string how)
    {
        _puOk = ok;
        PuUnpinAll();
        _pu = Pu.Off;
        _endReason = "done";
        if (_puFloatMax > 0.03f) Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: standing up, its lower foot was up to {_puFloatMax * 100f:F0} cm off the ground; the hips were held that much lower");
        _puFloatMax = 0f;
        Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: push-up {(ok ? "reached hands and knees" : "gave up")} ({how}), try {_puTry + 1}, {_t - _puStart:F1} s, " +
                           $"chest up to {_puBestChest:F2} m, hips up to {_puBestHips:F2} m, fastest part {_puMaxSpeed:F1} m/s");
        return false;
    }

    private bool PuFail(string why)
    {
        Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: push-up try {_puTry + 1} fails: {why} at {_t - _puStart:F1} s");
        _puCollapseFor = Rand(0.5f, 0.9f);
        PuEnter(Pu.Collapse);
        return true;
    }

    // Where this palm goes: under its shoulder, a little out and back toward the hips (the shoulders swing back as the chest rises).
    private Vector3 PuHandTarget(int i, Arm a, Vector3 right)
    {
        if (_puHandSet[i]) return _puHand[i];
        Vector3 p = _puBack
            ? _bodies[a.Up].Rb.position + right * (0.16f * a.Side) - _puAlong * 0.30f   // beside the hips, a little behind them once it sits
            : _bodies[a.Up].Rb.position + right * (0.06f * a.Side) - _puAlong * 0.10f;
        float gy = _puGy;
        if (Physics.Raycast(p + Vector3.up * 0.6f, Vector3.down, out var hit, 1.6f, WorldMask, QueryTriggerInteraction.Ignore)) gy = hit.point.y;
        p.y = gy + 0.04f;
        _puHand[i] = p;
        _puHandSet[i] = true;
        return p;
    }

    // the ground under a point: from just above it, never a surface over it; the last reading when there is none
    private static float PuGround(Vector3 p, float last)
    {
        return Physics.Raycast(p + Vector3.up * 0.25f, Vector3.down, out var hit, 1.8f, WorldMask, QueryTriggerInteraction.Ignore) && hit.point.y <= p.y + 0.12f
            ? hit.point.y : last;
    }

    // a thigh's turn about the hips' right, from the standing pose: the trunk leans pitchHips up from flat, the rear thigh hangs straight
    // down under the hips, the leading one is fwd degrees forward of that
    private float PuThigh(int leg, float pitchHips, float leadFwd) => -(Mathf.Max(0f, 90f - pitchHips) + (leg == _puLead ? leadFwd : 0f));
    // the same from its back: there it faces the other way along the ground, so a trunk past 90 deg is leaning FORWARD and the thigh
    // that hangs straight down is turned forward by that much (and a little back when the trunk still leans back)
    private float PuThighB(int leg, float pitchHips, float leadFwd) => -(Mathf.Clamp(pitchHips - 90f, -15f, 60f) + (leg == _puLead ? leadFwd : 0f));

    private static void PuDown(Rigidbody rb, float f)
    {
        rb.AddForce(Vector3.down * Mathf.Min(f, PuDownMax * rb.mass * -Physics.gravity.y));
    }

    private Vector3 PuPalm(Arm a)
    {
        Vector3 e = _bodies[a.Fore].Rb.position;
        return a.Palm != null ? a.Palm.position : e + (e - _bodies[a.Up].Rb.position).normalized * a.ForeLen;
    }

    private bool StepPushUp(float dt, Rigidbody pelvis)
    {
        _puT += dt * Mathf.Clamp(Plugin.GetUpSpeed.Value, 0.6f, 2.5f);   // 2026-11-10: the stages run on this clock (setting "Get-up speed")
        if (_t - _puStart > PuTimeout) return PuFinish(false, "out of time");

        var chest = _bodies[_chest].Rb;
        if (_t >= _puNextRay)
        {
            _puNextRay = _t + 0.1f;
            // 2026-11-10 (log: Bastion "chest up to 2.35 m, hips up to 2.60 m" at 8 m/s; user: "some knockdowns also start flying like crazy"):
            // one ray from half a metre over the chest read whatever was above a body lying under something, and the hips were measured
            // from the chest's ground (stairs). Each now reads the ground under itself, from just above itself, and never one above it.
            _puGy = PuGround(chest.position, _puGy);
            _puGyHips = PuGround(pelvis.position, _puGyHips);
        }
        float g = -Physics.gravity.y;
        float chestH = chest.position.y - _puGy, hipsH = pelvis.position.y - _puGyHips;
        _puBestChest = Mathf.Max(_puBestChest, chestH);
        _puBestHips = Mathf.Max(_puBestHips, hipsH);
        float fastest = 0f;
        foreach (var b in _bodies) fastest = Mathf.Max(fastest, b.Rb.velocity.magnitude);
        _puMaxSpeed = Mathf.Max(_puMaxSpeed, fastest);
        float standH = 0.95f * _puLegLen;
        // nothing here may carry it off: far over where it could stand, or a part far faster than a body getting up moves
        if (hipsH > standH + 0.35f || chestH > standH + _puTrunk + 0.45f || fastest > 7f && _pu != Pu.Collapse)
            return PuFinish(false, $"thrown (hips {hipsH:F2} m, chest {chestH:F2} m, {fastest:F1} m/s)");

        // a round into it while it is up on its arms puts it down
        if (_pu != Pu.Collapse && _pu != Pu.Plant)
            foreach (var b in _bodies)
                if (_t < b.RelaxTo) return PuFail("hit by a round");

        Vector3 right = Vector3.Cross(Vector3.up, _puAlong);
        Vector3 rightBody = _puBack ? -right : right;   // its own right side: on its back that is the other way
        float wnMax = 0.4f / dt;

        // the hands: which are on the ground, where they want to be
        int okArms = 0, planted = 0;
        bool armsOn = _pu != Pu.Collapse && _pu != Pu.Rise && _pu != Pu.Stand;
        for (int i = 0; i < 2; i++)
        {
            var a = _arms[i];
            a.Goal = Goal.None;
            a.W = 0f;
            if (!a.Ok || Shrunk(_bodies[a.Fore].Rb.transform)) continue;
            okArms++;
            if (PuRiseArm(a, i, rightBody)) continue;   // 2026-11-10: standing up, the hands work (DeathMotion.Support.cs)
            if (!armsOn) continue;
            a.Goal = Goal.Ground;
            a.Target = PuHandTarget(i, a, rightBody);
            a.W = _pu == Pu.Plant ? Smooth(0f, 0.25f, _puT) : 1f;
            Vector3 palm = PuPalm(a);
            if (palm.y - a.Target.y < PuPalmDown && Flat3(palm - a.Target).magnitude < 0.2f) planted++;
        }
        if (okArms == 0) return PuFinish(false, "no arm left");

        // the goal for now
        float chestT = 0f, hipsT = 0f, pitchChest = 0f, pitchHips = 0f, legs = 0.3f, trunk = 0.8f, s = 0f;
        // standing up (Foot, Rise, Stand): each leg by how far its thigh is forward of straight down and how far its shin is folded back
        bool standing = false;
        float leadFwd = 0f, leadCalf = 0f, rearCalf = 0f, armsK = 0f, backSquat = -1f, backKneel = 0f;
        switch (_pu)
        {
            case Pu.Plant:
                if (planted >= okArms || _puT > 1.2f)
                {
                    // 2026-11-10 (log: 3 tries lost to "no hand reached the ground"): a palm that is down but not on its spot pushes from
                    // where it is
                    if (planted == 0)
                        for (int i = 0; i < 2; i++)
                        {
                            var a = _arms[i];
                            if (a.Goal != Goal.Ground) continue;
                            Vector3 palm = PuPalm(a);
                            float gy = PuGround(palm, _puGy);
                            if (palm.y - gy > 0.2f) continue;
                            _puHand[i] = new Vector3(palm.x, gy + 0.04f, palm.z);
                            _puHandSet[i] = true;
                            planted++;
                        }
                    if (planted == 0) return PuFail("no hand reached the ground");
                    _puFrom = chestH;
                    _puDur = Rand(0.9f, 1.3f) / Mathf.Max(0.5f, _puStr);
                    // 2026-11-10 21:3x: from its back this stage is two moves (elbows, then hands): it had the time of one
                    if (_puBack) _puDur *= 2.1f;
                    // it may simply not have the strength this time; less likely on a later try, the last always holds
                    // 2026-11-10 (clip: two failed tries read as 7 s of lying still): only the first try may be planned to fail, and late,
                    // with the chest already well up, so the failure is seen
                    // 2026-11-10 16:5x (user: knockdowns "just look like theyre humping the floor or doing half assed sit ups"): a failed
                    // try on a bot that is going to get up reads as exactly that; one in eight now (was three in ten). Dying: always.
                    _puFailAt = _puDeath ? Rand(0.45f, 0.85f) : _puTry == 0 && _rnd.NextDouble() < 0.12 ? Rand(0.6f, 0.9f) : -1f;
                    Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: hands planted ({planted} of {okArms}) after {_t - _puStart:F1} s, pushes");
                    PuEnter(Pu.Push);
                }
                break;
            case Pu.Push:
                s = Mathf.Clamp01(_puT / _puDur);
                if (_puFailAt >= 0f && s >= _puFailAt) return PuFail($"arm gave way at {chestH:F2} m");
                chestT = Mathf.Lerp(_puFrom, PuChestH, Mathf.SmoothStep(0f, 1f, s));
                pitchChest = 45f * s;
                legs = 0.4f;
                if (_puBack)
                {
                    // 2026-11-10 21:2x (user: "for the get up, have them push off their elbows or near their environment"): it came
                    // straight up onto its hands in one move. Now in two: first onto its elbows (shoulders a forearm's length off
                    // the ground, forearms flat, a beat there), then it pushes on up onto its hands and sits.
                    float e1 = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(s / 0.3f));
                    float e2 = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.55f, 1f, s));
                    pitchChest = Mathf.Lerp(32f * e1, 65f, e2);
                    pitchHips = 30f * e2;
                    chestT = Mathf.Lerp(Mathf.Lerp(_puFrom, Mathf.Max(_puFrom, 0.32f), e1), PuChestH, e2);
                    if (!_puElbowLogged && s >= 0.5f)
                    {
                        _puElbowLogged = true;
                        Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: up on its elbows after {_t - _puStart:F1} s (chest {chestH:F2} m)");
                    }
                }
                if (chestH >= PuChestH - 0.09f && _puT >= 0.6f && (!_puBack || s >= 0.85f))   /* 2026-11-10 21:3x: from its back, not before the elbows have had their time */
                {
                    _puHipsFrom = hipsH;
                    PuEnter(Pu.Knee);
                }
                else if (_puT > _puDur + 1.2f) return PuFail($"could not lift its chest (got to {chestH:F2} m)");
                break;
            case Pu.Knee:
                s = Mathf.Clamp01(_puT / 1f);
                chestT = PuKneeChestH;
                hipsT = Mathf.Lerp(_puHipsFrom, PuHipsH, Mathf.SmoothStep(0f, 1f, s));
                pitchChest = Mathf.Lerp(45f, 25f, s);
                pitchHips = 15f * s;
                legs = 0.9f;
                if (_puBack)
                {
                    // 2026-11-10 21:2x (user: "after they sit up, can they bring one knee up, then try to use that to get up"): it drew
                    // BOTH knees up at once and came up out of that. Now, sitting, one knee comes up with its foot planted flat by
                    // the hips; the other leg stays long on the ground (see the legs below). It holds that a moment.
                    chestT = PuChestH;
                    hipsT = 0f;
                    pitchChest = Mathf.Lerp(65f, 80f, s);
                    pitchHips = Mathf.Lerp(30f, 50f, s);
                    legs = 1f;
                    if (_puT >= 1.5f && (PuKneeBend() >= 85f || _puT >= 2.6f))
                    {
                        Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: sitting up after {_t - _puStart:F1} s (chest {chestH:F2} m), one knee up, foot planted (knee folded {PuKneeBend():F0} deg)");
                        PuEnter(Pu.Hold);
                    }
                    break;
                }
                // 2026-11-10 (user, after the knee change: "idk the get up looks about the same"; log: this stage still over after its
                // shortest 0.7 s with the hips at 0.45-0.49 m): the hips being up says nothing about the knees. It now waits for a knee
                // folded 55 degrees (or 1.6 s), and the line says how far the knee did fold, so the next log settles it.
                if (hipsH >= PuHipsH - 0.10f && _puT >= 0.7f && (PuKneeBend() >= 55f || _puT >= 1.6f))
                {
                    Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: knees under it after {_t - _puStart:F1} s (hips {hipsH:F2} m, chest {chestH:F2} m, knee folded {PuKneeBend():F0} deg)");
                    PuEnter(Pu.Hold);
                }
                else if (_puT > 2.5f) return PuFail($"could not get its knees under it (hips {hipsH:F2} m)");
                break;
            case Pu.Hold:
                chestT = PuKneeChestH;
                hipsT = PuHipsH;
                pitchChest = 25f;
                pitchHips = 15f;
                legs = 0.9f;
                // 2026-11-10 21:2x: sitting with one knee up, it leans in over that knee before it pushes
                if (_puBack) { chestT = PuChestH; hipsT = 0f; pitchChest = Mathf.Lerp(80f, 96f, Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(_puT / 0.9f))); pitchHips = 50f; legs = 1f; }
                if (_puT >= (_puBack ? Mathf.Max(0.9f, _puHoldFor) : _puHoldFor))   // 2026-11-10: was always 0.25 s: it gathers itself for a moment, not the same moment every time
                {
                    if (_puLegLen <= 0f || _thighL < 0 || _thighR < 0 || _calfL < 0 || _calfR < 0) return PuFinish(true, "up, on hands and knees");
                    PuFindSupport(chest, right);
                    PuEnter(Pu.Foot);
                }
                break;
            case Pu.Foot:
                // one foot comes forward under the hips, the hands still down, the chest starting up
                s = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(_puT / 0.7f));
                standing = true;
                pitchHips = Mathf.Lerp(15f, 40f, s);
                pitchChest = Mathf.Lerp(25f, 62f, s);
                hipsT = Mathf.Lerp(PuHipsH, 0.46f, s);
                chestT = hipsT + _puTrunk * Mathf.Sin(pitchChest * Mathf.Deg2Rad);
                leadFwd = 75f * s;
                leadCalf = Mathf.Lerp(100f, 75f, s);
                rearCalf = 100f;
                legs = 1f;
                if (_puBack)
                {
                    // 2026-11-10 16:2x (user: "instead of them just coming up to their feet, can they try to like, plant a leg, and then
                    // get back up using their actual limbs and realistic physics like rdr2"): it used to come up off both feet at
                    // once, out of a squat. Now it gets up the way a person does from sitting: one foot planted flat in front of
                    // it with that knee up, the other leg folded under so that knee is on the ground, one hand still down beside
                    // that hip, the other on the raised knee; its hips come up and forward onto the kneeling knee (this stage),
                    // and then it stands up through the planted leg (the Rise, the same one a body on its front uses).
                    float sb = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(_puT / 1.4f));
                    // 2026-11-10 21:2x: it pushes off the planted foot: already leaning over that knee, its hips come up and forward
                    // over the foot (from a quarter of the way in), and the long leg folds under it onto its knee
                    float lift = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.25f, 1f, Mathf.Clamp01(_puT / 1.4f)));
                    pitchHips = Mathf.Lerp(50f, 92f, sb);
                    pitchChest = Mathf.Lerp(96f, 100f, sb);
                    hipsT = Mathf.Lerp(0.14f, 0.46f, lift);
                    chestT = hipsT + _puTrunk * Mathf.Sin(pitchChest * Mathf.Deg2Rad);
                    leadFwd = 85f;
                    leadCalf = Mathf.Lerp(100f, 80f, sb);
                    rearCalf = 110f;
                    backKneel = sb;
                    if (_puT >= 1.4f && hipsH >= 0.3f)
                    {
                        _puRiseFrom = Mathf.Max(hipsH, 0.3f);
                        Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: up on one knee, a foot planted, after {_t - _puStart:F1} s (hips {hipsH:F2} m), stands up");
                        PuEnter(Pu.Rise);
                    }
                    else if (_puT > 3f) return PuFail($"could not get up onto its knee (hips {hipsH:F2} m)");
                    break;
                }
                if (_puT >= 0.7f)
                {
                    _puRiseFrom = Mathf.Max(hipsH, 0.3f);
                    Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: a foot under it after {_t - _puStart:F1} s (hips {hipsH:F2} m), stands up");
                    PuEnter(Pu.Rise);
                }
                else if (_puT > 0.4f && hipsH < 0.2f) return PuFail($"dropped while bringing a foot up (hips {hipsH:F2} m)");
                break;
            case Pu.Rise:
                // it pushes up through that leg, the other follows, the trunk comes upright, the hands leave the ground
                s = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(_puT / (1.3f / Mathf.Max(0.7f, _puStr))));
                standing = true;
                // 2026-11-10 (the get-up seen in the user's clip: from hands and feet the trunk and the legs straightened together, so
                // half way up it stood bent double with its hands near the ground, then swung upright). A person comes up trunk first:
                // the chest is upright by the first 45% of the rise, and only then do the hips come up and the legs straighten.
                {
                    float trunkUp = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(s / 0.45f));
                    float legsUp = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.2f, 1f, s));
                    pitchHips = Mathf.Lerp(40f, 86f, trunkUp);
                    pitchChest = Mathf.Lerp(62f, 86f, trunkUp);
                    hipsT = Mathf.Lerp(_puRiseFrom, standH, legsUp);
                    chestT = hipsT + _puTrunk * Mathf.Sin(pitchChest * Mathf.Deg2Rad);
                    leadFwd = Mathf.Lerp(75f, 3f, legsUp);
                    leadCalf = Mathf.Lerp(75f, 3f, legsUp);
                    rearCalf = Mathf.Lerp(100f, 0f, legsUp);
                }
                legs = 1f;
                armsK = s;   // 2026-11-10: was 0.5 s: the arms are back how it held them by the time it stands
                if (_puBack)
                {
                    float trunkUpB = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(s / 0.45f));
                    float legsUpB = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.2f, 1f, s));
                    pitchHips = Mathf.Lerp(92f, 88f, trunkUpB);
                    pitchChest = Mathf.Lerp(100f, 88f, trunkUpB);
                    hipsT = Mathf.Lerp(_puRiseFrom, standH, legsUpB);
                    chestT = hipsT + _puTrunk * Mathf.Sin(pitchChest * Mathf.Deg2Rad);
                    leadFwd = Mathf.Lerp(85f, 3f, legsUpB);
                    leadCalf = Mathf.Lerp(80f, 3f, legsUpB);
                    rearCalf = Mathf.Lerp(110f, 0f, legsUpB);
                    backKneel = 1f;
                }
                if (s >= 1f && hipsH >= standH - 0.10f - _puFloat) PuEnter(Pu.Stand);   // 2026-11-11: less the height given up to keep its feet down
                else if (_puT > 0.5f && hipsH < 0.22f) return PuFail($"its legs gave way (hips {hipsH:F2} m)");
                else if (_puT > 3.2f) return PuFail($"could not stand up (hips {hipsH:F2} of {standH:F2} m)");
                break;
            case Pu.Stand:
                standing = true;
                pitchHips = pitchChest = 86f;
                hipsT = standH;
                chestT = hipsT + _puTrunk;
                leadFwd = leadCalf = 3f;
                legs = 1f;
                armsK = 1f;
                if (_puBack) backKneel = 1f;
                if (_puT >= 0.15f /* 2026-11-10 21:5x (user: "end it maybe half a second sooner, they were moving before the animation ended"): was 0.45; before that, 2026-11-10: was 0.2: it settles on its feet, arms in, before it is handed back */) { _puStood = true; return PuFinish(true, "on its feet"); }
                break;
            case Pu.Collapse:
                legs = 0.12f;
                trunk = 0.12f;
                if (_puT >= _puCollapseFor)
                {
                    _puTry++;
                    if (_puTry >= (_puDeath ? _puDeathTries : PuMaxTries)) { _puTry--; return PuFinish(false, _puDeath ? "it does not get up" : "out of tries"); }
                    float front = (chest.rotation * _chestFwdLocal).y;
                    if (_puBack ? front < 0.2f : front > -0.2f) return PuFinish(false, $"rolled off its {(_puBack ? "back" : "front")} ({front:F2})");
                    _puStr *= 0.9f;
                    PuEnter(Pu.Plant);
                }
                break;
        }

        // 2026-11-11 (user, clip of a bot getting up in a doorway: "he looks like hes floating for a second at the end of the getup,
        // then he blends back to normal"): standing up, the hips are raised to a fixed height (0.95 of the leg's length over the
        // ground under the hips) whatever the feet are doing. Where that is more than its legs reach (a sill, a slope, legs not
        // quite straight under it) the body hangs there with its feet off the ground until the game's pose takes over. Now the
        // lower foot is watched: as far as it is off the ground, the hips and the chest are asked to be that much lower.
        if (standing && (_pu == Pu.Rise || _pu == Pu.Stand) && _ankleL != null && _ankleR != null)
        {
            float lowFoot = Mathf.Min(_ankleL.position.y - PuGround(_ankleL.position, _puGyHips), _ankleR.position.y - PuGround(_ankleR.position, _puGyHips));
            float gap = Mathf.Clamp(lowFoot - 0.08f, 0f, 0.4f);   // an ankle is 6-8 cm over the ground when the foot is flat on it
            _puFloat = Mathf.Lerp(_puFloat, gap, 0.25f);
            _puFloatMax = Mathf.Max(_puFloatMax, gap);
            hipsT -= _puFloat;
            chestT -= _puFloat;
        }
        else _puFloat = 0f;

        // the leg that leads comes up first
        float kneeL = 0f, kneeR = 0f;
        if (standing) kneeL = kneeR = 1f;
        else if (_pu == Pu.Knee || _pu == Pu.Hold)
        {
            float t = _pu == Pu.Hold ? 2f : _puT;
            float lead = Smooth(0f, 0.6f, t), other = Smooth(0.25f, 0.85f, t);
            kneeL = _puLead == 0 ? lead : other;
            kneeR = _puLead == 0 ? other : lead;
        }

        // 2026-11-10 21:2x: what each leg does, worked out once (thigh: how far it is swung forward at the hip, negative = forward;
        // shin: how far it is folded back at the knee). From its back, sitting: the leading leg's knee comes right up with the foot
        // flat by the hips, the other leg lies long on the ground (swung forward by as much as the hips are tipped up). Standing up
        // from there, the leading leg goes from that to its planted place, the other from long to folded under it.
        float[] thighDeg = new float[2], shinDeg = new float[2];
        for (int leg = 0; leg < 2; leg++)
        {
            bool isLead = leg == _puLead;
            float knee = leg == 0 ? kneeL : kneeR;
            if (_puBack && standing)
            {
                thighDeg[leg] = Mathf.Lerp(isLead ? -98f : -PuSitLong, PuThighB(leg, pitchHips, leadFwd), backKneel);
                shinDeg[leg] = Mathf.Lerp(isLead ? 108f : 12f, isLead ? leadCalf : rearCalf, backKneel);
            }
            else if (standing)
            {
                thighDeg[leg] = PuThigh(leg, pitchHips, leadFwd);
                shinDeg[leg] = isLead ? leadCalf : rearCalf;
            }
            else if (_puBack && (_pu == Pu.Knee || _pu == Pu.Hold))
            {
                float t = _pu == Pu.Hold ? 2f : _puT;
                float up = Smooth(0f, 1.1f, t);
                thighDeg[leg] = isLead ? -98f * up : -Mathf.Clamp(pitchHips, 0f, PuSitLong) * up;
                shinDeg[leg] = isLead ? 108f * up : 12f * up;
            }
            else
            {
                thighDeg[leg] = -90f * knee;
                shinDeg[leg] = 100f * knee;
            }
        }

        // muscles
        Vector3 bodyRight = pelvis.rotation * _rightLocal;
        for (int i = 0; i < _bodies.Count; i++)
        {
            var b = _bodies[i];
            if (b.Parent < 0) continue;
            var p = _bodies[b.Parent];
            Quaternion des = p.Rb.rotation * b.Rel0;
            float k = trunk;
            int arm = ArmOf(b.Role);
            switch (b.Role)
            {
                case Role.ThighL: des = Quaternion.AngleAxis(thighDeg[0], bodyRight) * des; k = legs; break;
                case Role.ThighR: des = Quaternion.AngleAxis(thighDeg[1], bodyRight) * des; k = legs; break;
                case Role.CalfL: des = Quaternion.AngleAxis(shinDeg[0], bodyRight) * des; k = legs; break;
                case Role.CalfR: des = Quaternion.AngleAxis(shinDeg[1], bodyRight) * des; k = legs; break;
                case Role.FootL: case Role.FootR: k = Mathf.Min(legs, 0.25f); break;
                // 2026-11-10 (same report): getting up, it holds its head: looking ahead along the ground while it is on its front
                // (chin up, less as the trunk comes upright), chin tucked a little while it sits up from its back
                // 2026-11-10 16:1x (user screenshot of a bot coming up out of the squat: chin on its chest, arms hanging dead at its sides,
                // knees and feet pressed together; "not exactly good. his hands are like limp stuck to his sides"): coming up from its
                // back the trunk leans forward over the knees (past 80 deg), and there the head had no pose at all. It looks ahead.
                case Role.Head:
                    des = Quaternion.AngleAxis(_puBack && pitchChest > 80f ? -1.1f * (pitchChest - 80f) : (_puBack ? 15f : -28f) * Mathf.Clamp01(1f - pitchChest / 80f), bodyRight) * des;
                    k = 0.9f * trunk; break;
                case Role.Neck: k = 0.9f * trunk; break;
            }
            bool reaching = arm >= 0 && _arms[arm].Goal != Goal.None && _arms[arm].W > 0f;
            if (arm >= 0) k = armsK;   // standing up: the arms come back to how it held them
            if (reaching) des = Reach(b, _arms[arm], des, right, _puAlong, ref k);
            // 2026-11-10 (the user's clip of a get-up, seen at 8 frames a second at last: chest up on straight arms, then the hips jacked
            // up over STRAIGHT legs into an upside-down V, then the trunk swung upright from there: a folding ruler; the user: "looks
            // weird and uncanny"). The knees never came under it: the lift on the hips is a force that does not care about the Muscle
            // strength setting (0.35 here), and the leg muscles that should fold the knees were scaled by it, so the lift won. The legs
            // of a body getting up are not scaled below 0.85 (0.5 with muscle maths v2, which is firmer).
            bool legPart = b.Role is Role.ThighL or Role.ThighR or Role.CalfL or Role.CalfR;
            bool neckPart = b.Role is Role.Head or Role.Neck;
            // knees apart while it is on its feet: 14 deg a side out of the squat, 8 otherwise (they were pressed together)
            if (standing && b.Role is Role.ThighL or Role.ThighR)
                des = Quaternion.AngleAxis((b.Role == Role.ThighR ? 1f : -1f) * (backSquat >= 0f ? Mathf.Lerp(8f, 14f, backSquat) : 8f), pelvis.rotation * _fwdLocal) * des;
            k *= neckPart ? Mathf.Max(Plugin.MuscleScale.Value, 0.9f)
               : legPart ? Mathf.Max(Plugin.MuscleScale.Value, Plugin.MuscleMathsV2.Value ? 0.5f : 0.85f) : Plugin.MuscleScale.Value;
            if (k <= 0.001f) continue;
            float wn = Mathf.Min(b.Wn * Mathf.Sqrt(k), wnMax);
            Vector3 err = RotErr(des, b.Rb.rotation);
            Vector3 wRel = b.Rb.angularVelocity - p.Rb.angularVelocity;
            Vector3 tau;
            // 2026-11-09: "Muscle maths v2 (test)" (DeathMotion.Muscles.cs)
            if (Plugin.MuscleMathsV2.Value && MuscleTorque(i, err, wRel, b.Wn * Mathf.Sqrt(k), dt, reaching, 400f, out tau))
            {
                if (reaching) tau = Vector3.ClampMagnitude(tau, 60f);
                b.Rb.AddTorque(tau);
                p.Rb.AddTorque(-tau);
                continue;
            }
            float inertia = Inertia(b.Rb);
            if (reaching)
            {
                // as in Step: an arm is sized for what it swings, its step-to-step limits by its own inertia
                Subtree(i, out float m, out Vector3 com);
                inertia += m * (com - b.Rb.position).sqrMagnitude;
                float own = Inertia(b.Rb);
                tau = Vector3.ClampMagnitude(Mathf.Min(wn * wn * inertia, 0.3f * own / (dt * dt)) * err - Mathf.Min(2f * wn * inertia, 0.8f * own / dt) * wRel, 60f);
            }
            else
            {
                float wd = Mathf.Min(wn, 0.4f / (dt * (1f + inertia / Mathf.Max(Inertia(p.Rb), 1e-5f))));
                tau = Vector3.ClampMagnitude(wn * wn * err - 2f * wd * wRel, 400f) * inertia;
            }
            b.Rb.AddTorque(tau);
            p.Rb.AddTorque(-tau);
        }

        if (_pu == Pu.Collapse) PuUnpinAll(); else PuPins();   // 2026-11-10: what is planted is held to the ground
        if (_pu != Pu.Collapse)
        {
            // the trunk: its long axis tilts up from flat, its right side stays level, it stays where it is
            float w = _pu == Pu.Plant ? 0.3f : 0.9f;
            Vector3 chestWant = (_puAlong * Mathf.Cos(pitchChest * Mathf.Deg2Rad) + Vector3.up * Mathf.Sin(pitchChest * Mathf.Deg2Rad)).normalized;
            Vector3 hipsWant = (_puAlong * Mathf.Cos(pitchHips * Mathf.Deg2Rad) + Vector3.up * Mathf.Sin(pitchHips * Mathf.Deg2Rad)).normalized;
            Upright(chest, chest.rotation * _chestUpLocal, chestWant, w, wnMax, 0.3f * _mass);
            Upright(pelvis, pelvis.rotation * _pelvisUpLocal, hipsWant, w * (_pu == Pu.Knee || _pu == Pu.Hold || standing ? 1f : 0.5f), wnMax, 0.5f * _mass);
            // 2026-11-10 (user: "can you make the get up feel more realistic and natural? looks weird and uncanny rn"): the shoulders and
            // hips were held dead level the whole way up, both at once: a plank on a jack. They are held half as hard and what they
            // are held to rocks: the weight goes onto one hand, then the other, the hips against the shoulders, slower as it tires.
            float rock = 0.16f * Mathf.Sin(_puT * (1.7f + 0.5f * _puStr) + (_puLead == 0 ? 0f : Mathf.PI));
            Vector3 levelChest = (rightBody + Vector3.up * rock).normalized, levelHips = (rightBody - Vector3.up * (0.6f * rock)).normalized;
            Upright(chest, chest.rotation * Vector3.Cross(_chestUpLocal, _chestFwdLocal), levelChest, 0.28f * w, wnMax, 0.3f * _mass);
            Upright(pelvis, bodyRight, levelHips, 0.28f * w, wnMax, 0.5f * _mass);
            pelvis.AddForce(Vector3.ClampMagnitude(-0.5f * _mass * 3f * Flat3(pelvis.velocity), 0.5f * _mass * 4f));
            chest.AddForce(Vector3.ClampMagnitude(-0.3f * _mass * 3f * Flat3(chest.velocity), 0.3f * _mass * 4f));

            // the lift: through the hands that are on the ground, and nothing without one
            // 2026-11-10: what stands on the ground. The hips' lift had no such test at all (it lifted a body with nothing under it:
            // the flying ones); now nothing is lifted without a knee or a foot down, and the chest, once the hands have left, the same.
            bool[] legDown = new bool[2];
            int legsDown = 0;
            for (int i = 0; i < 2; i++)
            {
                int ci = i == 0 ? _calfL : _calfR;
                var ankle = i == 0 ? _ankleL : _ankleR;
                if (ci < 0) continue;
                float low = Mathf.Min(_bodies[ci].Rb.position.y, ankle != null ? ankle.position.y : 99f);
                legDown[i] = low - _puGyHips < 0.22f;
                if (legDown[i]) legsDown++;
            }
            if (chestT > 0f && (planted > 0 || standing && legsDown > 0))
            {
                Subtree(_chest, out float upper, out _);
                // 2026-11-10 (log: "could not lift its chest" 10 times, stuck at 0.39-0.43 of 0.48 m; at the old 45 / 1.5 g it was 0.33-0.37):
                // the chest carries part of the trunk under it as well as itself, so a spring sized for its own weight settles short by
                // that much. The shortfall is added back as it shows (_puLag), and the spring and its cap are larger.
                _puLag = Mathf.Clamp(_puLag + (chestT - chestH) * 6f * dt, 0f, 0.25f);
                float f = upper * (0.9f * g + 110f * (chestT + _puLag - chestH) - 16f * chest.velocity.y);
                f = Mathf.Clamp(f, 0f, 2.8f * upper * g * _puStr) * (planted >= okArms || standing ? 1f : 0.75f);
                // 2026-11-10 16:4x (user's clip of the first raid on "limbs carry the body": "i think it looks awful"; log: of 8 get-ups
                // 3 failed all three tries with "could not lift its chest (got to 0.32 m)" and went back to EFT's prone get-up after
                // 8-10 s on the ground, where before 9 of 9 had stood): the arms' joints alone do not get the chest up. The joints still
                // do their part, and half of the old lift is kept under the chest so it gets there.
                if (PuArmsCarry(chest, Vector3.up * f, dt)) f *= 0.5f;
                chest.AddForce(Vector3.up * f);
                if (planted == 0)
                    for (int i = 0; i < 2; i++)
                        if (legDown[i]) PuDown(_bodies[i == 0 ? _calfL : _calfR].Rb, f * PushReaction / legsDown);
                foreach (var a in _arms)
                {
                    if (a.Goal != Goal.Ground) continue;
                    Vector3 palm = PuPalm(a);
                    if (palm.y - a.Target.y < PuPalmDown) PuDown(_bodies[a.Fore].Rb, f * PushReaction / planted);
                }
            }
            // and through the knees that have come forward
            if (hipsT > 0f && legsDown > 0)
            {
                Subtree(_chest, out float upper, out _);
                float lower = Mathf.Max(1f, _mass - upper);
                float f = lower * (0.9f * g + 60f * (hipsT - hipsH) - 12f * pelvis.velocity.y);
                f = Mathf.Clamp(f, 0f, 1.6f * lower * g * _puStr) * Mathf.Max(kneeL, kneeR);
                // the hips only come up as the knees fold (same clip): on straight legs there is nothing to come up onto
                if (!standing) f *= Mathf.InverseLerp(25f, 70f, PuKneeBend());
                if (PuLegsCarry(pelvis, Vector3.up * f, dt)) f *= 0.35f;   // 2026-11-10 16:4x: as for the chest: the legs' joints plus a third of the old lift
                pelvis.AddForce(Vector3.up * f);
                for (int i = 0; i < 2; i++)
                    if (legDown[i]) PuDown(_bodies[i == 0 ? _calfL : _calfR].Rb, f * PushReaction / legsDown);
            }
            // 2026-11-10: on its front, getting its knees under it: each knee is drawn forward along the ground to under its hip, against
            // the hips (a pair), as the leg's own muscles fold it. Without this the feet stayed where they lay and the legs stayed long.
            if (!_puBack && (_pu == Pu.Knee || _pu == Pu.Hold) && _thighL >= 0 && _thighR >= 0 && _calfL >= 0 && _calfR >= 0)
            {
                for (int i = 0; i < 2; i++)
                {
                    float kw = i == 0 ? kneeL : kneeR;
                    if (kw <= 0.01f) continue;
                    var thigh = _bodies[i == 0 ? _thighL : _thighR].Rb;
                    var calf = _bodies[i == 0 ? _calfL : _calfR].Rb;
                    Vector3 knee = calf.position;
                    Vector3 want = pelvis.position + _puAlong * 0.05f + rightBody * (i == 0 ? -0.11f : 0.11f);
                    Vector3 err = Flat3(want - knee);
                    float legM = thigh.mass + calf.mass;
                    Vector3 pull = Vector3.ClampMagnitude(legM * (35f * err - 7f * Flat3(thigh.GetPointVelocity(knee))), legM * 28f) * kw;
                    thigh.AddForceAtPosition(pull, knee);
                    pelvis.AddForce(-pull);
                }
            }
            // standing up: the feet stay where they stand and the hips come over them
            if (_pu == Pu.Rise || _pu == Pu.Stand)
            {
                Vector3 mid = Vector3.zero;
                float wSum = 0f;
                for (int i = 0; i < 2; i++)
                {
                    int ci = i == 0 ? _calfL : _calfR;
                    var ankle = i == 0 ? _ankleL : _ankleR;
                    if (ci < 0 || ankle == null) continue;
                    var calf = _bodies[ci].Rb;
                    Vector3 p = ankle.position;
                    if (!_puPlantSet[i])
                    {
                        if (p.y - _puGyHips > 0.16f) continue;
                        _puPlant[i] = p;
                        _puPlantSet[i] = true;
                    }
                    Vector3 err = Flat3(_puPlant[i] - p), v = Flat3(calf.GetPointVelocity(p));
                    if (err.sqrMagnitude > 0.35f * 0.35f) { _puPlantSet[i] = false; continue; }
                    float wFoot = i == _puLead ? 1.5f : 1f;   // the leg it pushes up on carries more
                    mid += _puPlant[i] * wFoot;
                    wSum += wFoot;
                    calf.AddForceAtPosition(Vector3.ClampMagnitude(0.25f * _mass * (40f * err - 8f * v), 0.4f * _mass * g), p);
                }
                if (wSum > 0f)
                {
                    mid /= wSum;
                    Vector3 off = Flat3(mid - pelvis.position);
                    Vector3 over = Vector3.ClampMagnitude(_mass * (14f * off - 4f * Flat3(pelvis.velocity)), _mass * 5f);
                    if (!PuLegsCarry(pelvis, over, 0f)) pelvis.AddForce(over);
                    chest.AddForce(Vector3.ClampMagnitude(0.3f * _mass * 14f * Flat3(pelvis.position - chest.position), 0.3f * _mass * 5f) * Mathf.Clamp01((pitchChest - 50f) / 30f));
                }
            }
        }
        PuLean(chest, dt);
        PullHands(dt);
        return true;
    }
}
