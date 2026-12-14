using UnityEngine;

namespace EuphoriaStylePhysics;

// 2026-11-10 (user's clips: a body face down by a wall, another on the rubble watched and shot for a minute, neither moving; "Yes,
// ground life"): Euphoria v2, setting "Euphoria v2: life on the ground". A body lying hurt (dying, or knocked down) was one fixed curl
// held for 2-5 s, with a kick to the hips every few seconds on knockdowns. It is now alive for as long as it has strength:
//  - it shifts: a slow roll of hips and chest about the body's length, never a kick, each body on its own period;
//  - its legs work: each knee draws up and pushes out on its own slow cycle, around the curl it lies in;
//  - it drags itself: lying on its front or side with a hand out on the ground, it pulls its chest toward that hand, a hand's
//    breadth at a time, away from whoever shot it when it knows where that is (the reach itself is the existing ReachOut);
//  - a round into it while it lies: it jolts into a tighter curl for half a second, and (dying, not knocked down) the round takes
//    some of what time it had left;
//  - its strength drains: all of the above slow and shrink over its time on the ground instead of stopping at the end.
// Dying bodies lie hurt longer for it (4-8 s, was 2-5). Hand on the wound, head toward the shooter and the reach are unchanged.
internal sealed partial class DeathMotion
{
    private bool _lifeOn, _lifeLogged;
    private float _lifeRollPhase, _lifeRollRate, _lifeJolt, _lifeLeft = 1f, _lifePullT = -1f, _lifeNextPull, _lifeMoved;
    private readonly float[] _lifeLegPhase = new float[2], _lifeLegRate = new float[2];
    private int _lifeHits, _lifePulls;
    private Vector3 _lifeStart;

    private bool LifeAllowed => Plugin.V2GroundLife.Value && Plugin.EuphoriaV2 && !_remote && _sitFor <= 0f;

    private string LifeReport() => _lifeLogged ? $", on the ground: dragged itself {_lifePulls} times ({_lifeMoved:F2} m), {_lifeHits} rounds while down" : "";

    // dying bodies lie hurt longer when there is something to see
    private void LifeSetup()
    {
        if (!LifeAllowed) return;
        _lifeRollRate = Rand(1.4f, 2.4f);
        _lifeRollPhase = Rand(0f, 6.28f);
        for (int i = 0; i < 2; i++) { _lifeLegRate[i] = Rand(1.1f, 2.1f); _lifeLegPhase[i] = Rand(0f, 6.28f); }
        if (!_knock && _lieHurt) _hurtTo = _hurtFrom + Rand(4f, 8f);
        _dieTrying = !_knock && _lieHurt && (Plugin.CauseOn ? _causeTries : _rnd.NextDouble() < Plugin.DieTryingChance.Value);   // 2026-11-10: see DeathMotion.PushUp.cs
    }

    // how much a leg's curl is right now, as a multiple of the curl it lies in (1 = as before)
    private float LifeCurl(Role role)
    {
        if (!_lifeOn) return 1f;
        float jolt = 1f + 0.9f * _lifeJolt;
        int leg = role is Role.ThighL or Role.CalfL ? 0 : role is Role.ThighR or Role.CalfR ? 1 : -1;
        if (leg < 0) return Mathf.Min(jolt, 1.5f);
        // the curl itself is up to 1 (60 deg at the hip, 70 at the knee): never past 1.7 of it, or a knee goes through the chest
        return Mathf.Clamp(jolt * (1f + 0.6f * _lifeLeft * Mathf.Sin(_lifeLegPhase[leg])), 0.3f, 1.7f);
    }

    private void GroundLife(float dt, float hurt, Rigidbody pelvis)
    {
        _lifeOn = false;
        if (!LifeAllowed || hurt < 0.25f || _pu != Pu.Off || _chest < 0) return;
        var chest = _bodies[_chest].Rb;
        if (HeightAboveGround(pelvis.position) > 0.45f) return;   // not lying yet
        _lifeOn = true;
        if (!_lifeLogged)
        {
            _lifeLogged = true;
            _lifeStart = pelvis.position;
        }
        // strength drains over its time on the ground: a dying body's to nothing, a knocked-down bot keeps half (it will get up)
        float gone = Mathf.InverseLerp(_hurtFrom, _hurtTo, _t);
        _lifeLeft = _knock ? Mathf.Lerp(1f, 0.5f, gone) : 1f - gone * gone;
        float s = hurt * _lifeLeft * Plugin.MuscleScale.Value;
        _lifeJolt = Mathf.Max(0f, _lifeJolt - dt / 0.5f);

        // the slow shift of weight
        _lifeRollPhase += _lifeRollRate * dt * Mathf.Lerp(0.5f, 1f, _lifeLeft);
        for (int i = 0; i < 2; i++) _lifeLegPhase[i] += _lifeLegRate[i] * dt * Mathf.Lerp(0.4f, 1f, _lifeLeft);
        Vector3 along = pelvis.rotation * _pelvisUpLocal;
        float roll = 2.2f * s * Mathf.Sin(_lifeRollPhase);
        pelvis.AddTorque(along * roll, ForceMode.Acceleration);
        chest.AddTorque(along * (0.7f * 2.2f * s * Mathf.Sin(_lifeRollPhase - 0.6f)), ForceMode.Acceleration);

        // dragging itself: on its front or side, a hand out on the ground ahead, the chest is drawn toward it
        float front = (chest.rotation * _chestFwdLocal).y;
        int arm = ReachOutArm();
        if (front > 0.3f || arm < 0 || !_arms[arm].Ok || _lifeLeft < 0.25f) { _lifePullT = -1f; return; }
        var a = _arms[arm];
        Vector3 palm = a.Palm != null ? a.Palm.position : _bodies[a.Fore].Rb.position;
        Vector3 to = Flat3(palm - chest.position);
        bool handDown = HeightAboveGround(palm) < 0.14f && to.magnitude > 0.3f;
        if (_lifePullT < 0f)
        {
            if (_t < _lifeNextPull || !handDown) return;
            // not toward the one who shot it
            if (_hasShooter && Vector3.Dot(to.normalized, Flat3(_shooterPos - chest.position).normalized) > 0.5f) { _lifeNextPull = _t + 1f; return; }
            _lifePullT = 0f;
            _lifePulls++;
        }
        _lifePullT += dt;
        float pullFor = 0.7f;
        if (_lifePullT > pullFor || !handDown)
        {
            _lifePullT = -1f;
            _lifeNextPull = _t + Rand(0.9f, 1.8f) / Mathf.Max(0.3f, _lifeLeft);
            _lifeMoved = Flat3(pelvis.position - _lifeStart).magnitude;
            return;
        }
        // a pull that swells and fades; what the chest gains the forearm pays part of, down and back, as a hand on the ground would
        float env = Mathf.Sin(Mathf.PI * _lifePullT / pullFor);
        Vector3 dir = to.normalized;
        float f = Mathf.Min(0.45f * _mass * 3.2f * s * env, 0.45f * _mass * 4f);
        chest.AddForce(dir * f);
        pelvis.AddForce(dir * (0.5f * f));
        var fore = _bodies[a.Fore].Rb;
        fore.AddForce(-dir * Mathf.Min(0.25f * f, 4f * fore.mass * -Physics.gravity.y));
    }

    // a round into it while it lies
    private void LifeHit()
    {
        if (!_lifeOn) return;
        _lifeHits++;
        _lifeJolt = 1f;
        _lifePullT = -1f;
        _lifeNextPull = _t + Rand(0.6f, 1.2f);
        // dying: each round takes some of what it had left (a knocked-down bot's time is its own, and its health decides the rest)
        if (!_knock && _hurtTo - _t > 1.2f)
        {
            float cut = Mathf.Min(1.5f, _hurtTo - _t - 1.2f);
            _hurtTo -= cut;
            if (_throesTo > 0f) { _throesFrom -= cut; _throesTo -= cut; }
        }
    }
}
