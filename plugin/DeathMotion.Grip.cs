using UnityEngine;

namespace EuphoriaStylePhysics;

// 2026-11-06 (user: "id like to see is them grabbing onto the railing or something if its nearby, and maybe using it to hold
// themselves up"): Euphoria v2 only. A dying body on its feet looks for something it can close a hand on within arm's reach at
// hand height (a railing, a ledge, the edge of a table or a crate: a surface that does not go on above the point, unlike a wall
// face), reaches for it, and once the hand is there, holds on with a real joint, so the arm carries part of its weight while the
// legs go. It hangs on about a second longer than it would stand, then the grip gives (strength gone, the joint pulled apart, or
// it is down) and it falls. V1's "Hand on walls" (a hand pressed flat on a wall or a cover top) is unchanged.
internal sealed partial class DeathMotion
{
    private int _gripArm = -1;
    private Vector3 _gripLocal;          // the grip point in its collider's space (a moving object carries it)
    private Transform _gripOn;
    private Rigidbody _gripBody;         // the thing held, when it has a physics body (null: the world)
    private ConfigurableJoint _gripJoint;
    private float _gripSeenAt, _gripHeldAt = -1f, _nextGripLook;
    private bool _gripDone;
    private string _gripName;

    private const float GripHoldExtra = 1.6f;   // seconds it hangs on longer than it would have stood

    // V2: a Physical death (not a headshot); V3: the V1 death types that stay on their feet a while
    private bool GripStyle() => _style == Style.Physical ? !_physHead : _style is Style.Stagger or Style.LegGives or Style.Clutch;
    private bool PlantStyle() => _style is Style.Physical or Style.Stagger or Style.LegGives or Style.Clutch or Style.Slump || _kb;

    private Vector3 GripPoint() => _gripOn != null ? _gripOn.TransformPoint(_gripLocal) : _gripLocal;

    // a graspable spot in reach: horizontal rays at railing heights all around, and the near edge of a top
    private void LookForGrip(float support)
    {
        if (_gripArm >= 0 || _gripDone || _t < _nextGripLook || support < 0.3f || _landed || !GripStyle()) return;
        _nextGripLook = _t + 0.1f;
        if (Plugin.V2People.Value && LookForPerson()) return;   // 2026-11-10: someone in reach comes before a railing (DeathMotion.People.cs)
        var chest = _bodies[_chest].Rb.position;
        Vector3 fwd = _stumbleDir, right = Vector3.Cross(Vector3.up, fwd);
        Vector3[] dirs = { fwd, (fwd + right).normalized, (fwd - right).normalized, right, -right, (-fwd + right).normalized, (-fwd - right).normalized, -fwd };
        float bestD = float.MaxValue;
        RaycastHit best = default;
        bool found = false;
        foreach (float h in new[] { 0.85f, 1.0f, 1.15f })
        {
            Vector3 from = new Vector3(chest.x, _groundY + h, chest.z);
            foreach (var d in dirs)
            {
                if (!Physics.Raycast(from, d, out var hit, 1.1f, WorldMask, QueryTriggerInteraction.Ignore)) continue;   // it steps toward it too
                if (hit.rigidbody != null && !hit.rigidbody.isKinematic && hit.rigidbody.mass < 40f) continue;   // not a bottle or a box
                // a wall face goes on above the point; a railing, a ledge or a table edge does not
                Vector3 above = hit.point + Vector3.up * 0.18f - d * 0.06f;
                if (Physics.Raycast(above, d, 0.16f, WorldMask, QueryTriggerInteraction.Ignore)) continue;
                if (hit.distance < bestD) { bestD = hit.distance; best = hit; found = true; }
            }
        }
        if (!found) return;
        // the hand on that side, unless it is on the wound or the wall
        float side = Vector3.Dot(best.point - chest, bodyRightNow());
        int arm = side >= 0f ? 1 : 0;
        bool Free(int a) => a >= 0 && _arms[a].Ok && a != _woundArm && a != _woundArm2 && a != _wallArm;
        if (!Free(arm)) arm = 1 - arm;
        if (!Free(arm)) return;
        var shoulder = _bodies[_arms[arm].Up].Rb.position;
        if (Vector3.Distance(shoulder, best.point) > (_arms[arm].UpLen + _arms[arm].ForeLen) * 1.05f + 0.35f) return;   // a step closer counts
        _gripArm = arm;
        _gripOn = best.collider.transform;
        _gripLocal = _gripOn.InverseTransformPoint(best.point);
        _gripBody = best.rigidbody;
        _gripName = best.collider.name;
        _gripSeenAt = _t;
        Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: reaches for {_gripName} with the {(arm == 0 ? "left" : "right")} hand " +
                           $"({bestD:F2} m away, {best.point.y - _groundY:F2} m up) at {_t:F2} s");
    }

    // the hand reaches the spot: a joint holds it there; it lets go when its strength is gone, when pulled apart or once down
    private void StepGrip()
    {
        if (_gripArm < 0 || _gripDone) return;
        var a = _arms[_gripArm];
        var fore = _bodies[a.Fore].Rb;
        Vector3 hand = a.Palm != null ? a.Palm.position : fore.position;
        Vector3 at = GripPoint();
        if (_gripJoint == null && _gripHeldAt >= 0f) { ReleaseGrip("the grip was pulled loose"); return; }
        if (_gripJoint == null)
        {
            if (_t - _gripSeenAt > 1.0f) { ReleaseGrip("could not reach it"); return; }
            if ((hand - at).sqrMagnitude > 0.14f * 0.14f) return;
            var j = fore.gameObject.AddComponent<ConfigurableJoint>();
            j.autoConfigureConnectedAnchor = false;
            j.anchor = fore.transform.InverseTransformPoint(hand);
            j.connectedBody = _gripBody;
            j.connectedAnchor = _gripBody != null ? _gripBody.transform.InverseTransformPoint(at) : at;
            j.xMotion = j.yMotion = j.zMotion = ConfigurableJointMotion.Limited;
            j.angularXMotion = j.angularYMotion = j.angularZMotion = ConfigurableJointMotion.Free;
            j.linearLimit = new SoftJointLimit { limit = 0.03f };
            j.linearLimitSpring = new SoftJointLimitSpring { spring = 6000f, damper = 300f };
            j.breakForce = 1400f;   // about twice the body's weight: a hard push or a fall pulls it loose
            j.enableCollision = false;
            _gripJoint = j;
            _gripHeldAt = _t;
            _dur += GripHoldExtra;   // it hangs on: strength drains over a longer time
            ShiftAfterFeet(GripHoldExtra);
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: grabs {_gripName} at {_t:F2} s and holds on");
            return;
        }
        float h = _bodies[_pelvis].Rb.position.y - _groundY;
        PullPerson(at);
        if (_t > _dur - 0.15f) ReleaseGrip("strength gone");
        else if (h < 0.3f) ReleaseGrip("it is down");
    }

    private void ReleaseGrip(string why)
    {
        if (_gripDone) return;
        _gripDone = true;
        if (_gripJoint != null) Destroy(_gripJoint);
        _gripJoint = null;
        if (_gripHeldAt >= 0f || why != "over")
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: lets go of {_gripName ?? "it"} at {_t:F2} s ({why}" +
                               $"{(_gripHeldAt >= 0f ? $", held {_t - _gripHeldAt:F1} s" : "")})");
    }
}

// 2026-11-06 (user: v2 "looks bad" -> "Sliding / skating"; log: bodies carried 1.1-2.2 m on two steps): Euphoria v2 only. A foot on
// the ground is planted where it landed: a friction-like force holds it there (no more than its share of the weight can hold),
// so the hips travel and the body has to step instead of skating on both feet. The foot that is stepping is free; a planted foot
// left more than 0.4 m behind lets go (the next catch step picks it up).
internal sealed partial class DeathMotion
{
    private readonly Vector3[] _plant = new Vector3[2];
    private readonly bool[] _planted = new bool[2];
    private int _plantSlips;

    private void PlantFeet(float support)
    {
        if (_landed || support < 0.15f || !PlantStyle() || _calfL < 0 || _calfR < 0) return;
        if (_groundSnapped || _bodies[_pelvis].Rb.position.y - _groundY < 0.5f) return;   // down: nothing to stand on
        float g = -Physics.gravity.y;
        for (int i = 0; i < 2; i++)
        {
            var calf = _bodies[i == 0 ? _calfL : _calfR].Rb;
            var ankle = i == 0 ? _ankleL : _ankleR;
            if (calf == null || ankle == null) continue;
            if (_stepLeg == i) { _planted[i] = false; continue; }   // swinging: free
            Vector3 p = ankle.position;
            if (!_planted[i])
            {
                if (p.y - _groundY > 0.16f) continue;   // still in the air
                _plant[i] = new Vector3(p.x, 0f, p.z);
                _planted[i] = true;
            }
            Vector3 err = _plant[i] - new Vector3(p.x, 0f, p.z);
            if (err.sqrMagnitude > 0.4f * 0.4f) { _planted[i] = false; _plantSlips++; continue; }
            Vector3 v = calf.GetPointVelocity(p); v.y = 0f;
            // half the body's weight on this foot, a friction of about 1: what the ground could hold, no more
            float cap = 0.5f * _mass * g * Mathf.Clamp01(support + 0.3f);
            // 2026-11-10 (user: "it feels like both calves are planted or something idk it feels weird"): each foot was held with up to
            // half the body's weight whatever it carried, and a held foot never moved the 0.4 m that lets it go, so both shins stood
            // like stakes while the body went over them. A foot now grips only with what the legs really carry (under the balance
            // controller), and lets go as the hips leave it behind: a trailing foot comes free and drags or steps.
            if (BalanceOn) cap = Mathf.Min(cap, 0.5f * Mathf.Max(_lastLift, 0f) + calf.mass * g);
            float away = Flat3(_bodies[_pelvis].Rb.position - p).magnitude;
            float hold = 1f - Smooth(0.28f, 0.5f, away);
            if (hold <= 0.02f) { _planted[i] = false; _plantSlips++; continue; }
            cap *= hold;
            Vector3 f = Vector3.ClampMagnitude(calf.mass * (500f * err - 45f * v) + _mass * 0.5f * (-v) * 4f * hold, cap);
            calf.AddForceAtPosition(f, p);
        }
    }
}
