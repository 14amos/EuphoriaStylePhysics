using UnityEngine;

namespace EuphoriaStylePhysics;

// 2026-11-10 (user's clip, a bot shot at the top of a staircase: "can you make the getting up look better? and maybe if there are stairs
// they go falling down towards them? ... maybe he can push himself back up with his hand? instead of just kinda rising up or going
// prone then getting up"; log of that raid: 5 of 12 get-ups "no push-up, not on its front", which then go through EFT's prone).
//  - RollToFront: a knocked-down bot whose time on the ground is over and that lies on its back or side turns over onto its front
//    first: hips lead, chest follows, the far arm comes over and lands on the ground beside it. Then the push-up runs from its hands
//    as for a body that fell on its front. 2.2 s at most; a body that cannot turn (against a wall) gets up the old way.
//  - LeanToDrop: when the ground drops away within about a metre of the way it is going to stumble (stairs, a ledge, a ramp), the
//    stumble turns toward the drop. Nothing pushes it down: its steps and its fall simply go that way, and the stairs do the rest.
internal sealed partial class DeathMotion
{
    private bool _rolling, _rollTried, _rollLogged;
    private float _rollFrom = -1f, _rollSign, _rollOnFront;
    private int _rollArm = -1;
    private Vector3 _rollHandTo;

    private bool RollToFront(float dt, Rigidbody pelvis)
    {
        if (_rollTried || _puTried || !_knock || _remote || _sitFor > 0f || _kbStayedUp || !Plugin.PhysicalGetUp.Value || !Plugin.EuphoriaV2) return false;
        if (_chest < 0 || _pelvis < 0 || !_arms[0].Ok && !_arms[1].Ok) return false;
        var chest = _bodies[_chest].Rb;
        Vector3 f = chest.rotation * _chestFwdLocal;
        if (_rollFrom < 0f)
        {
            if (f.y <= -0.35f || HeightAboveGround(pelvis.position) > 0.6f) { _rollTried = true; return false; }   // on its front already, or not lying
            _rollFrom = _t;
        }
        Vector3 along = Flat3((_head >= 0 ? _bodies[_head].Rb.position : chest.position) - pelvis.position);
        if (along.sqrMagnitude < 0.01f) { _rollTried = true; return false; }
        along.Normalize();
        float tIn = _t - _rollFrom;
        if (_rollSign == 0f)
        {
            // the short way round; flat on its back: over the side that is already lower
            float s = Vector3.Dot(Vector3.Cross(f, Vector3.down), along);
            if (Mathf.Abs(s) < 0.15f) s = (chest.rotation * _rightLocal).y < 0f ? -1f : 1f;
            _rollSign = Mathf.Sign(s);
            Vector3 side = Vector3.Cross(along, Vector3.up) * _rollSign;   // the way its front travels
            float d0 = _arms[0].Ok ? Vector3.Dot(_bodies[_arms[0].Up].Rb.position - chest.position, side) : float.MaxValue;
            float d1 = _arms[1].Ok ? Vector3.Dot(_bodies[_arms[1].Up].Rb.position - chest.position, side) : float.MaxValue;
            _rollArm = d0 < d1 ? 0 : 1;   // the arm that has to come over
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: turns over onto its front (front {f.y:F2}), {(_rollArm == 0 ? "left" : "right")} arm over");
        }
        Vector3 sideNow = Vector3.Cross(along, Vector3.up) * _rollSign;
        float gy = chest.position.y - HeightAboveGround(chest.position);
        Vector3 to = chest.position + sideNow * 0.45f + along * 0.2f;
        _rollHandTo = new Vector3(to.x, gy + 0.04f, to.z);

        // hips first, chest a moment later: a turn of about 2.4 rad/s, eased in, and it slows as the front comes down
        float left = Mathf.InverseLerp(-0.75f, 0.2f, f.y);   // 1 = still on its back, 0 = nearly face down
        float want = _rollSign * 2.4f * Mathf.Lerp(0.35f, 1f, left);
        // 2026-11-10 (log of the first raid with it: 12 tried, 1 got over, 11 "could not turn over"): the turn was a torque on the hips
        // and the chest alone, scaled by Muscle strength (0.35 in that raid), against the weight of every limb. Now the whole body is
        // turned as one about the line through its hips and chest (each part its share of the turn and of the way round), hips a
        // little ahead of the rest, at up to 14 rad/s2 whatever the muscle setting; the ground under it does the rest.
        float alpha = Mathf.Clamp((want - Vector3.Dot(pelvis.angularVelocity, along)) * 9f, -14f, 14f) * Smooth(0f, 0.3f, tIn);
        Vector3 axisAt = 0.5f * (pelvis.worldCenterOfMass + chest.worldCenterOfMass);
        float late = Smooth(0.1f, 0.45f, tIn);
        for (int i = 0; i < _bodies.Count; i++)
        {
            var rb = _bodies[i].Rb;
            if (rb == null || rb.isKinematic) continue;
            float w = i == _pelvis ? 1f : late;
            Vector3 r = rb.worldCenterOfMass - axisAt;
            r -= along * Vector3.Dot(r, along);
            rb.AddTorque(along * (alpha * w), ForceMode.Acceleration);
            rb.AddForce(Vector3.ClampMagnitude(Vector3.Cross(along * alpha, r), 9f) * w, ForceMode.Acceleration);
        }

        _rollOnFront = f.y < -0.5f ? _rollOnFront + dt : 0f;
        bool done = _rollOnFront > 0.2f, tooLong = tIn > 2.6f;
        if (done || tooLong)
        {
            _rollTried = true;
            if (!_rollLogged)
            {
                _rollLogged = true;
                Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: {(done ? "is on its front" : "could not turn over")} after {tIn:F1} s (front {f.y:F2})");
            }
            return false;
        }
        return true;
    }

    // while it turns over: the far arm comes across to the ground on the side it turns to; the other one lets go of whatever it had
    private void RollArm(Arm a, int i)
    {
        if (i == _rollArm)
        {
            a.Goal = Goal.Ground;
            a.Target = _rollHandTo;
            a.W = 0.9f;
        }
        else
        {
            a.Goal = Goal.None;
            a.W = 0f;
        }
    }

    private bool _dropLogged;

    private void LeanToDrop()
    {
        if (!Plugin.EuphoriaV2 || _remote || _pelvis < 0 || _stumbleDir.sqrMagnitude < 0.01f || _style == Style.Blast) return;
        Vector3 o = _bodies[_pelvis].Rb.position;
        Vector3 d0 = Flat3(_stumbleDir).normalized;
        float best = 0f, bestDrop = 0f;
        Vector3 bestDir = Vector3.zero;
        for (int k = -2; k <= 2; k++)
        {
            float ang = 35f * k;
            Vector3 dir = Quaternion.AngleAxis(ang, Vector3.up) * d0;
            for (int j = 0; j < 2; j++)
            {
                float dist = j == 0 ? 0.7f : 1.2f;
                // nothing in the way at hip height (a wall or a railing is not a way down)
                if (Physics.Raycast(new Vector3(o.x, _groundY + 0.6f, o.z), dir, dist, WorldMask, QueryTriggerInteraction.Ignore)) break;
                Vector3 from = new Vector3(o.x, _groundY + 0.6f, o.z) + dir * dist;
                if (!Physics.Raycast(from, Vector3.down, out var hit, 3.2f, WorldMask, QueryTriggerInteraction.Ignore)) continue;
                float drop = _groundY - hit.point.y;
                if (drop < 0.18f || drop > 2.5f) continue;
                float score = Mathf.Min(drop, 1f) * (1f - Mathf.Abs(ang) / 140f) / dist;
                if (score > best) { best = score; bestDir = dir; bestDrop = drop; }
            }
        }
        if (best <= 0f) return;
        _stumbleDir = (d0 + bestDir * 0.9f).normalized;
        if (!_dropLogged)
        {
            _dropLogged = true;
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: the ground drops {bestDrop:F2} m that way: it stumbles toward the drop");
        }
    }
}
