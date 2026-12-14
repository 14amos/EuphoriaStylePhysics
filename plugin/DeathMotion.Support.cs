using UnityEngine;

namespace EuphoriaStylePhysics;

// 2026-11-10 (user: "maybe he can push himself back up with his hand? instead of just kinda rising up"; earlier: "could you also make
// them leverage their environment to get up?"; "continue"): the last part of getting up (a foot under it, then standing) had the arms
// hanging while the body rose. Now the hands work:
//  - a hand goes onto the knee of the leg it stands up on and pushes down on it while the trunk comes up (the push is a pair: up on
//    the chest, down on that knee, so it goes into the ground through that foot);
//  - the other hand stays on the ground for the first part of the rise, then lets go;
//  - with a crate, a ledge, a railing or a wall in reach (the top of something 0.45-1.05 m high, or an upright face at 0.8 m, within
//    about 0.65 m to either side or ahead), that side's hand goes onto it instead and leans on it until the body is nearly up. The
//    lean is a lift on the chest of at most 14% of its weight, only while the palm is on the spot.
internal sealed partial class DeathMotion
{
    private int _puSupportArm = -1;
    private Vector3 _puSupport;
    private float _puLeaned, _puKneed;

    private string SupportReport() => _puLeaned + _puKneed > 0f ? $", hand on a support {_puLeaned:F1} s, hand on its knee {_puKneed:F1} s" : "";

    private float PuRiseQ() => _pu == Pu.Rise ? Mathf.Clamp01(_puT / (1.3f / Mathf.Max(0.7f, _puStr))) : _pu == Pu.Stand ? 1f : 0f;

    private void PuFindSupport(Rigidbody chest, Vector3 right)
    {
        _puSupportArm = -1;
        float gy = _puGy, best = 0f;
        Vector3 o = chest.position;
        string what = null;
        for (int k = 0; k < 4; k++)
        {
            Vector3 dir = k == 0 ? right : k == 1 ? -right : k == 2 ? (_puAlong + right).normalized : (_puAlong - right).normalized;
            int arm = Vector3.Dot(dir, right) >= 0f ? 1 : 0;
            if (!_arms[arm].Ok) continue;
            float reach = (_arms[arm].UpLen + _arms[arm].ForeLen) * 1.1f + 0.3f;
            Vector3 shoulder = _bodies[_arms[arm].Up].Rb.position;
            // the top of something
            Vector3 from = o + dir * 0.45f;
            from.y = gy + 1.25f;
            if (Physics.Raycast(from, Vector3.down, out var top, 1f, WorldMask, QueryTriggerInteraction.Ignore) && top.normal.y > 0.7f)
            {
                float h = top.point.y - gy;
                float score = 2f - Mathf.Abs(h - 0.75f);
                if (h >= 0.45f && h <= 1.05f && score > best && Flat3(top.point - shoulder).magnitude < reach)
                {
                    best = score; _puSupportArm = arm; _puSupport = top.point + Vector3.up * 0.03f; what = top.collider.name;
                }
            }
            // an upright face
            if (Physics.Raycast(new Vector3(o.x, gy + 0.8f, o.z), dir, out var wall, 0.65f, WorldMask, QueryTriggerInteraction.Ignore) && Mathf.Abs(wall.normal.y) < 0.4f)
            {
                float score = 1f - wall.distance;
                if (score > best && Flat3(wall.point - shoulder).magnitude < reach)
                {
                    best = score; _puSupportArm = arm; _puSupport = wall.point + wall.normal * 0.03f; what = wall.collider.name;
                }
            }
        }
        if (_puSupportArm >= 0)
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: puts its {(_puSupportArm == 0 ? "left" : "right")} hand on {what} to get up ({_puSupport.y - gy:F2} m up)");
    }

    private int PuKneeArm()
    {
        int arm = _puSupportArm >= 0 ? 1 - _puSupportArm : _puLead;
        return arm >= 0 && arm < 2 && _arms[arm].Ok ? arm : -1;
    }

    private Vector3 PuKnee(int side) => _bodies[side == 0 ? _calfL : _calfR].Rb.position;

    // true = this arm's goal is set here (standing up); false = the caller's rule applies
    private bool PuRiseArm(Arm a, int i, Vector3 right)
    {
        if (_pu != Pu.Foot && _pu != Pu.Rise && _pu != Pu.Stand) return false;
        float q = PuRiseQ();
        if (i == _puSupportArm)
        {
            a.Goal = Goal.Wall;
            a.Target = _puSupport;
            a.W = (_pu == Pu.Foot ? Smooth(0f, 0.3f, _puT) : 1f) * (1f - Smooth(0.75f, 1f, q));
            return true;
        }
        // 2026-11-10 16:1x (same screenshot): from its back, the hands were sent to the ground beside the hips until the stand, then
        // dropped: as the hips came up they hung straight down. Rocking forward and rising out of the squat, both hands go onto the
        // knees and push there (as anyone standing up out of a squat does), and leave them as it straightens.
        if (_puBack && _calfL >= 0 && _calfR >= 0)
        {
            if (i == _puLead)
            {
                // the hand on the side of the planted leg: onto that knee, and it pushes there as the leg straightens
                // 2026-11-10 21:5x (user: "not on knee, on ground"): it went onto the raised knee. Down on the ground beside that
                // hip, as the other one is; it leaves the ground a little sooner (that side comes up first).
                a.Goal = Goal.Ground;
                a.Target = PuHandTarget(i, a, right);
                a.W = _pu == Pu.Foot ? 1f : _pu == Pu.Rise ? 1f - Smooth(0.3f, 0.55f, q) : 0f;
                if (a.W <= 0.01f) { a.Goal = Goal.None; a.W = 0f; }
                return true;
            }
            // the other hand: down on the ground beside that hip, pushing, until the planted leg is half straight
            a.Goal = Goal.Ground;
            a.Target = PuHandTarget(i, a, right);
            a.W = _pu == Pu.Foot ? 1f : _pu == Pu.Rise ? 1f - Smooth(0.4f, 0.65f, q) : 0f;
            if (!_puPushLogged && _pu == Pu.Foot && _puT > 0.4f)
            {
                _puPushLogged = true;
                Vector3 palm = PuPalm(a);
                Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: {(i == 0 ? "left" : "right")} hand down beside its hip to push up: {Flat3(palm - a.Target).magnitude * 100f:F0} cm from its spot, {(palm.y - a.Target.y) * 100f:F0} cm over it");
            }
            if (a.W <= 0.01f) { a.Goal = Goal.None; a.W = 0f; }
            return true;
        }
        if (_pu == Pu.Foot) return false;   // still on the ground
        if (_calfL < 0 || _calfR < 0) return false;
        // 2026-11-10 21:5x (user: "not on knee, on ground"): no hand goes onto a knee any more. Both stay on the ground and push;
        // the one on the side of the leading leg lets go first.
        a.Goal = Goal.Ground;
        a.Target = PuHandTarget(i, a, right);
        a.W = i == PuKneeArm() ? 1f - Smooth(0.04f, 0.18f, q) : 1f - Smooth(0.12f, 0.3f, q);
        if (a.W <= 0.01f) { a.Goal = Goal.None; a.W = 0f; }
        return true;
    }

    // what the hands give it while it stands up
    private void PuLean(Rigidbody chest, float dt)
    {
        if (_pu != Pu.Foot && _pu != Pu.Rise) return;
        float g = -Physics.gravity.y, k = Plugin.MuscleScale.Value;
        if (_puSupportArm >= 0)
        {
            var a = _arms[_puSupportArm];
            if (a.Goal == Goal.Wall && a.W > 0.05f && Vector3.Distance(PuPalm(a), _puSupport) < 0.18f)
            {
                chest.AddForce(Vector3.up * (0.14f * _mass * g * a.W * k));
                _puLeaned += dt;
            }
        }
        int ka = PuKneeArm();
        if (_pu == Pu.Rise && ka >= 0 && _calfL >= 0 && _calfR >= 0)
        {
            var a = _arms[ka];
            Vector3 knee = PuKnee(ka);
            if (a.Goal == Goal.Guard && a.W > 0.05f && Vector3.Distance(PuPalm(a), knee) < 0.2f)
            {
                float f = 0.1f * _mass * g * a.W * k;
                chest.AddForce(Vector3.up * f);
                _bodies[ka == 0 ? _calfL : _calfR].Rb.AddForceAtPosition(Vector3.down * f, knee);
                _puKneed += dt;
            }
        }
    }
}
