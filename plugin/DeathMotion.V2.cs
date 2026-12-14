using EFT;
using EFT.Ballistics;
using UnityEngine;

namespace EuphoriaStylePhysics;

// 2026-11-06 (user: "add a euphoria v2 preset ... tuned only for that, so whoever wants the original still has euphoria v1"):
// behaviours that run only when the Style preset is "Euphoria v2", modelled on Euphoria's own behaviours as GTA V / RDR2
// describe them (their behaviour list and RDR2's shot-reaction tuning were read for reference; none of their files or text
// is used or shipped). Deaths only: knockdowns are not changed. With Euphoria v1 or Custom nothing here runs.
//  - initial weakness (RDR2 shot: initialWeaknessZeroDuration 0.1 s, ramp 0.2 s): the body goes slack for a tenth of a
//    second at the hit and buckles, then the muscles come back.
//  - whiplash (staggerFall start values for 0.2 s, spine 6 of 12): spine, neck and arms stay loose a little longer.
//  - shot snap (shotSnap snapMag 1-2, unSnapRatio 0.7, interval 0.01-0.05 s): the trunk tips with the round, then snaps back
//    part of the way.
//  - shock spin (shotShockSpin, scaled by the lever arm): an off-centre torso hit turns the body.
//  - weakening steps (staggerFall lowerBodyStiffness 13 to 9, less every step): each catch step leaves the legs and the
//    hold-up weaker, so a stagger runs out of legs instead of ending on a timer alone.
//  - catch fall (catchFall arms 15 / torso 9 / legs 6; setFallingReaction armReduceSpeed 2.5): once nothing holds it up, the
//    arms stiffen for the fall and the legs go loose; a hand that reaches the ground gives way over about 0.4 s.
//  - injured leg (configureShotInjuredLeg collapse after 0.1-0.2 s, injury 0.6): a leg hit keeps its strength for a moment,
//    then goes weak, instead of being weak from the start.
// 2026-11-06 retune (user: "v2 doesnt really feel any different"; raid log: snap tipped the trunk 2-4 deg, spin under 2 rad/s): the
// Euphoria values are in its own units, amplified by its balancer; here they are scaled up to read on our muscles: snap 6-10
// rad/s back 50% after 0.08 s, spin up to 6 rad/s, slack 0.15 s at a quarter tone with a third of the hold-up, legs 15% weaker
// per catch step and stumbles 35% faster, and headshots snap the head and neck back (12 rad/s) with the knees going sooner.
internal sealed partial class DeathMotion
{
    private bool _v2, _v2Kicked, _v2Unsnapped;
    private Vector3 _v2Snap;      // world angular velocity added to the trunk at the hit (tips the top the way the round went)
    private Vector3 _v2Spin;      // world angular velocity of the shock spin (about up)
    private Vector3 _v2HeadSnap;  // headshots: the head and neck snapped back on top of the trunk's snap
    private Vector3 _v2Dir;       // the round's way, flat
    private float _v2Push, _v2HeadPush;   // m/s added to the upper body / the head at the hit
    // what the body really did (log): chest up and pelvis facing at the hit, the most it tipped and turned in the first 0.6 s
    private Vector3 _v2Up0, _v2Fwd0;
    private float _v2MaxTip, _v2MaxTurn;
    private bool _v2Logged;
    private int _stepsDone;
    private readonly float[] _v2HandDown = { -1f, -1f };

    private bool _v1Way, _v1Rolled;

    private void SetupV2(DamageInfo info, EBodyPart part)
    {
        // 2026-11-10 (the same request): a share of the deaths under the v2 preset play the v1 way through: held up and let down by
        // the v1 hold, v1's one catch step, none of the v2 balance, snap, whiplash, grab or planted feet (setting, 0.2).
        if (!_knock && Plugin.V2Extras && !Plugin.CauseOn && !_v1Way && !_v1Rolled)
        {
            _v1Rolled = true;
            _v1Way = _rnd.NextDouble() < Plugin.V2V1Share.Value;
            if (_v1Way) Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: this one dies the v1 way");
        }
        _v2 = !_knock && Plugin.V2Extras && !_v1Way
              && _style is Style.Physical or Style.Stagger or Style.LegGives or Style.HeadRipple or Style.HeadLegsGo or Style.Slump or Style.Tumble or Style.Clutch;
        if (!_v2) return;
        Vector3 d = Flat(info.Direction);
        if (d == Vector3.zero) d = _stumbleDir;
        _v2Dir = d;
        float k = Mathf.Clamp(Plugin.EuphoriaV2Strength.Value, 0f, 3f);
        // 2026-11-06 second retune (user: "still not really noticing v2"; log: snap 6-7, spin up to 6, values in): a spin on the
        // trunk alone was taken back by the hold-up and the muscles within a few frames. The round now also pushes the upper body
        // (the chest, neck and head move with it, the pelvis a little) and the hold-up follows that push for 0.4 s.
        // 2026-11-06 fourth retune (log: hold-up 1.0 and still chests tipped 63-131 deg in 0.6 s, 0-1 catch steps): a push on the
        // upper body with the trunk let go tips it over before the feet can move. Now the whole body is moved (0.6-1.0 m/s) and the
        // trunk is held upright, so the hips travel and the feet have to step to stay under them.
        _v2Push = Mathf.Lerp(0.6f, 1.0f, Mathf.InverseLerp(30f, 120f, info.Damage)) * k * (part == EBodyPart.Head ? 0.4f : 1f);
        _v2HeadPush = part == EBodyPart.Head ? 1.0f * k : 0f;   // 2.5 threw heads at 9-11 m/s (log, 2026-11-06)
        // snap. RDR2's 1-2 are in Euphoria's units, which its balancer turns into a big reaction; on our muscles 1-2 rad/s tipped the
        // trunk 2-4 degrees (user 2026-11-06: "v2 doesnt really feel any different"). 6-10 rad/s for 0.08 s: about 20-30 degrees.
        float mag = Mathf.Lerp(3f, 5f, Mathf.InverseLerp(30f, 120f, info.Damage));   // was 6-10: with the push it tipped them over
        Vector3 axis = Vector3.Cross(Vector3.up, d);
        _v2Snap = axis * ((part == EBodyPart.Head ? 0.35f * mag : mag) * k);
        // a headshot: the head and neck go back hard, the knees go sooner (HeadRipple)
        if (part == EBodyPart.Head)
        {
            _v2HeadSnap = axis * (6f * k);   // was 12
            _legsGoAt = Mathf.Min(_legsGoAt, _dur * 0.5f);
        }
        // stumbles faster (the hips are carried along this), so it takes enough catch steps for the legs to run out
        _stumbleSpeed *= _style == Style.Physical ? 1.4f : 1.2f;   // 1.8 slid the body 1-2 m on two steps (log): fewer metres, the same steps
        if (DeathSteps) _stumbleSpeed = Mathf.Clamp(_stumbleSpeed, 0.5f, 1.6f);   // 2026-11-08: what its feet can follow, as a knockdown
        // shock spin: torso hits only, by how far off the trunk's centre line the round went in (lever arm)
        if (part is EBodyPart.Chest or EBodyPart.Stomach && info.HitPoint != Vector3.zero && _chest >= 0)
        {
            Vector3 r = Flat3(info.HitPoint - _bodies[_chest].Rb.position);
            float turn = Vector3.Dot(Vector3.Cross(r, d), Vector3.up);   // + = turns clockwise seen from above
            _v2Spin = Vector3.up * (Mathf.Clamp(turn * 25f, -3f, 3f) * k);   // 40 / 6 spun bodies 60-100 deg (log)
        }
    }

    // the hit itself: slack, then the muscles come back. Not fully limp (0.25): fully limp let the round's push throw single
    // parts (raid log 2026-11-06: heads and chests at 9-20 m/s 0.02 s after the hit, capped)
    private float V2Weakness() => _t < 0.15f ? 0.25f : Mathf.Lerp(0.25f, 1f, Smooth(0.15f, 0.35f, _t));

    private void V2Tone(ref float tone, ref float support)
    {
        float w = V2Weakness();
        tone *= w;
        // 2026-11-07 (log: V3's balance held only 0.3-0.9 s, 1-2 steps): V1's types end the hold-up by about half their dying time
        // (made for the outside hand). Standing on its own balance, it keeps its strength through the first half and drains to
        // nothing at the end, so the controller has time to step; the knees still give on the death type's own curve.
        if (BalanceOn && _style is Style.Stagger or Style.LegGives or Style.Clutch or Style.Slump)
            support = Mathf.Max(support, 0.9f * (1f - Smooth(0.45f * _dur, _dur, _t)));
        // 2026-11-06 third retune (log: chests tipped 40-76 deg in 0.6 s with 0-1 catch steps: they folded and dropped instead of
        // fighting to stay up): the slack is in the muscles only, the hold-up stays; the legs and the drain take it away later
        // every catch step costs the legs: 13 -> 9 over four steps (staggerFall)
        support *= LegStrengthV2();
    }

    private float LegStrengthV2() => Mathf.Max(0.5f, 1f - 0.15f * _stepsDone);   // 15% per full catch step (was ~8%)

    private float V2RegionTone(Body b, float support)
    {
        float rt = 1f;
        bool upper = b.Role is Role.Spine or Role.Neck or Role.Head;
        int arm = ArmOf(b.Role);
        // whiplash: trunk and arms half strength for 0.2 s after the slack, then back over 0.15 s
        if (upper || arm >= 0) rt *= Mathf.Lerp(0.5f, 1f, Smooth(0.35f, 0.5f, _t));
        if (b.Role is Role.ThighL or Role.ThighR or Role.CalfL or Role.CalfR or Role.FootL or Role.FootR) rt *= LegStrengthV2();
        // catch fall: nothing holds it up any more and it is not lying hurt yet
        if (support < 0.05f && _t > 0.3f && !_groundSnapped)
        {
            if (arm >= 0)
            {
                rt *= 1.15f;
                var palm = _arms[arm].Palm;
                if (palm != null && _v2HandDown[arm] < 0f && HeightAboveGround(palm.position) < 0.12f) _v2HandDown[arm] = _t;
                if (_v2HandDown[arm] >= 0f) rt *= Mathf.Max(0.2f, 1f - 2.5f * (_t - _v2HandDown[arm]));
            }
            else if (upper) rt *= 0.7f;
            else if (b.Role is Role.ThighL or Role.ThighR or Role.CalfL or Role.CalfR or Role.FootL or Role.FootR) rt *= 0.5f;
        }
        return rt;
    }

    // a leg hit: full strength for 0.1 s, then the leg goes to 0.4 by 0.3 s (v1: 0.35 from the start)
    private float V2InjuredLeg() => Mathf.Lerp(1f, 0.4f, Smooth(0.1f, 0.3f, _t));

    // the snap and the shock spin at the hit, the reverse snap 0.03 s later
    private void V2Kick()
    {
        if (!_v2Kicked)
        {
            _v2Kicked = true;
            var pel = _bodies[_pelvis].Rb;
            if (_chest >= 0) _v2Up0 = _bodies[_chest].Rb.rotation * _chestUpLocal;
            _v2Fwd0 = Flat(pel.rotation * _fwdLocal);
            // the trunk is NOT let go here (no _yieldUntil): the stumble speed carries the hips, the hold keeps it upright
            foreach (var b in _bodies)
            {
                // the whole body moves together (the feet stay where they are, so they fall behind and have to step)
                float f = b.Role switch
                {
                    Role.CalfL or Role.CalfR or Role.FootL or Role.FootR => 0f,
                    Role.ThighL or Role.ThighR => 0.7f,
                    _ => 1f
                };
                if (f > 0f) b.Rb.velocity += _v2Dir * (_v2Push * f);
                if (b.Role is Role.Head or Role.Neck) b.Rb.velocity += _v2Dir * (_v2HeadPush * (b.Role == Role.Head ? 1f : 0.6f));
            }
            foreach (var b in _bodies)
                if (b.Role is Role.Spine or Role.Neck or Role.Head) b.Rb.angularVelocity += _v2Snap;
            foreach (var b in _bodies)
                if (b.Role is Role.Pelvis or Role.Spine) b.Rb.angularVelocity += _v2Spin * (b.Role == Role.Pelvis ? 0.5f : 1f);
            foreach (var b in _bodies)
                if (b.Role is Role.Neck or Role.Head) b.Rb.angularVelocity += _v2HeadSnap;
        }
        else if (!_v2Unsnapped && _t >= 0.08f)
        {
            // the reverse snap, half as strong (RDR2 unSnapRatio 0.5-0.7), after 0.08 s so the first one shows
            _v2Unsnapped = true;
            foreach (var b in _bodies)
                if (b.Role is Role.Spine or Role.Neck or Role.Head) b.Rb.angularVelocity -= _v2Snap * 0.5f;
        }
    }

    // what v2 really did to this body: logged once at 0.6 s (how far the chest tipped from where it pointed at the hit, how far
    // the pelvis turned, catch steps taken)
    private void V2Measure()
    {
        if (_v2Logged || !_v2Kicked || _chest < 0) return;
        Vector3 up = _bodies[_chest].Rb.rotation * _chestUpLocal;
        _v2MaxTip = Mathf.Max(_v2MaxTip, Vector3.Angle(_v2Up0, up));
        Vector3 f = Flat(_bodies[_pelvis].Rb.rotation * _fwdLocal);
        if (f != Vector3.zero && _v2Fwd0 != Vector3.zero) _v2MaxTurn = Mathf.Max(_v2MaxTurn, Vector3.Angle(_v2Fwd0, f));
        if (_t < 0.6f) return;
        _v2Logged = true;
        Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: Euphoria v2 in the first 0.6 s: chest tipped up to {_v2MaxTip:F0} deg, turned up to {_v2MaxTurn:F0} deg, "
                           + $"pushed {_v2Push + _v2HeadPush:F1} m/s, {_stepsDone} catch steps (legs at {LegStrengthV2():F2})");
    }

    // ---------------------------------------------------------------- the Physical death model (ported from the 0.20 line)
    // what kind of wound, how far it folds, which arm flings out and until when; the last support and speed (balancing arms)
    private bool _physHead, _physTorso;
    private float _foldAmt, _flingTo, _lastSupport, _lastSpeed;
    private int _flingArm = -1;

    // 2026-11-06 (user: "i dont want EVERY single death to have steps ... i just want the ragdolls to behave naturally like rdr2"):
    // in RDR2 a hit does not always make a stagger: many just go, some drop to their knees around the wound, some reel a few steps.
    // Which one is picked from the hit (where, how hard, running or not), then physics plays it out. Head shots always go at once.
    private string _v2Intent = "";
    private bool _v2NoSteps;

    private void PickIntent(EBodyPart part, float dmg, bool running)
    {
        // weights: collapse, knees, stagger
        (float c, float k, float s) w = part switch
        {
            EBodyPart.Head => (1f, 0f, 0f),
            EBodyPart.Chest => (0.35f, 0.15f, 0.5f),
            EBodyPart.Stomach => (0.2f, 0.45f, 0.35f),
            EBodyPart.LeftArm or EBodyPart.RightArm => (0.2f, 0.1f, 0.7f),
            EBodyPart.LeftLeg or EBodyPart.RightLeg => (0.2f, 0.45f, 0.35f),
            _ => (0.35f, 0.25f, 0.4f)
        };
        if (running) w = (w.c + 0.4f, w.k * 0.5f, w.s * 0.5f);   // at a run the legs just go and it pitches with its momentum
        if (dmg >= 90f) w = (w.c, w.k, w.s + 0.3f);              // a heavy round carries it back further
        float r = (float)_rnd.NextDouble() * (w.c + w.k + w.s);
        _v2Intent = r < w.c ? "collapses" : r < w.c + w.k ? "drops to its knees" : "staggers";
        if (_v2Intent == "collapses")
        {
            // the legs go almost at once; the push still shows, no steps
            _dur = Mathf.Max(0.35f, _dur * 0.45f);
            _stumbleSpeed *= 0.35f;
            _v2NoSteps = true;
            _foldAmt *= 0.5f;
            if (_rnd.NextDouble() < 0.5) _flingArm = -1;
        }
        else if (_v2Intent == "drops to its knees")
        {
            // folds around the wound and sinks onto its knees where it stands, then over
            _dur *= 0.8f;
            _stumbleSpeed *= 0.3f;
            _v2NoSteps = true;
            _foldAmt = 1f;
            _kneelAmount = 1f;
            _leanMax = Rand(30f, 45f);
        }
        else if (dmg >= 90f) _stumbleSpeed *= 1.25f;
    }

    private void SetupPhysical(DamageInfo info, EBodyPart part, bool weapon, bool melee, Rigidbody pelvisRb, Vector3 fwd, Vector3 dir, Vector3 right)
    {
        // knees give fully once strength is gone; the push is the round's (a run carries on as momentum)
        _kneelAmount = 0.95f;
        _leanMax = Rand(20f, 35f);
        _stumbleDir = dir == Vector3.zero ? -fwd : dir;
        _stumbleSpeed = (weapon ? Mathf.Clamp(0.4f + Mathf.Max(info.Damage, Flinch.RoundDamage(info)) / 55f, 0.4f, 1.8f) : 0.3f)
                        * (melee ? 0.6f : 1f) * (_physHead ? 0.5f : 1f) * Rand(0.8f, 1.2f) * Plugin.StumbleScale.Value;
        // a chest or stomach hit folds it forward around the wound first, then it partly straightens
        _foldAmt = _physTorso ? (melee ? 1f : Rand(0.6f, 1f)) : 0f;
        // the arm on the side of the hit flings out for a moment (not after a headshot: everything just goes)
        if (weapon && !_physHead && info.HitPoint != Vector3.zero)
        {
            float hs = Vector3.Dot(info.HitPoint - pelvisRb.position, right);
            _flingArm = Mathf.Abs(hs) < 0.05f ? _rnd.Next(2) : hs > 0f ? 1 : 0;
            if (!_arms[_flingArm].Ok) _flingArm = -1;
            _flingTo = _style == Style.Physical ? Rand(0.4f, 0.65f) : Rand(0.25f, 0.45f);
        }
        if (_style == Style.Physical)
        {
            if (Plugin.CauseOn) CauseIntent(part, info, _runVel.magnitude > 2.5f);   // 2026-11-10: from the hit, not drawn (DeathMotion.Cause.cs)
            else PickIntent(part, Mathf.Max(info.Damage, Flinch.RoundDamage(info)), _runVel.magnitude > 2.5f);
        }
    }

    // seconds until its strength is gone (full strength for the first fifth: the shock), by where it was hit, scaled by
    // "Dying time min/max" (their middle at 1.5 s is 1x). A headshot drops it almost at once whatever they say.
    private float PhysicalStrengthTime(EBodyPart part, bool weapon, bool crouched, float min, float max, float byCause)
    {
        float scale = Mathf.Max(0.3f, 0.5f * (min + max) / 1.5f);
        float tc = part == EBodyPart.Head ? byCause / scale : byCause * scale;
        if (part != EBodyPart.Head) tc *= 1.3f;
        return crouched ? tc * 0.7f : tc;
    }

    private float PhysicalStrengthTime(EBodyPart part, bool weapon, bool crouched, float min, float max)
    {
        float scale = Mathf.Max(0.3f, 0.5f * (min + max) / 1.5f);
        float t = !weapon ? Rand(0.8f, 1.6f) * scale : part switch
        {
            EBodyPart.Head => Rand(0.12f, 0.45f) / scale,
            EBodyPart.Chest => Rand(0.9f, 2f),
            EBodyPart.Stomach => Rand(1.6f, 3.2f),
            EBodyPart.LeftArm or EBodyPart.RightArm => Rand(1.4f, 2.8f),
            EBodyPart.LeftLeg or EBodyPart.RightLeg => Rand(1f, 2.2f),
            _ => Rand(0.9f, 2f)
        } * scale;
        if (_style == Style.Physical && part != EBodyPart.Head) t *= 1.3f;   // v2: it fights longer before it goes down
        return crouched ? t * 0.7f : t;
    }

    // strength drains to nothing at d; it holds itself up with what is left, the knees give as it goes, the muscles hold the pose
    // until late and then let go. Nothing here says how it falls: the push, the catch steps and the balance decide that.
    private void PhysicalTone(float d, out float tone, out float support, out float kneel, out float fold)
    {
        // the drain starts at 45% of the time (was 20%): it holds itself up through the stagger, then runs out
        float strength = 1f - Smooth(0.5f * d, d, _t);
        tone = _t < d ? Mathf.Lerp(1f, 0.15f, Smooth(0.5f * d, d, _t)) : Mathf.Lerp(0.15f, 0f, Smooth(d, d + 0.3f, _t));
        support = 0.9f * strength;
        kneel = _kneelAmount * (1f - strength);
        // a torso wound folds it forward at once, then it partly straightens while it still can
        fold = _foldAmt * Smooth(0.05f, 0.35f, _t) * (1f - 0.6f * Smooth(0.7f, 1.3f, _t));
    }
}
