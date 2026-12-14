using System.Collections.Generic;
using UnityEngine;

namespace EuphoriaStylePhysics;

// 2026-11-10 (user screenshot: a head half in the ground, a hand in the chest; "they still clip into the ground as well"; "still
// horrible collision with the body parts"):
//  - KeepOffGround: every part of a body this motion drives is held out of the ground it lies on, as its limbs are held out of each
//    other: the ground under each part is read ten times a second, and a part whose surface is under it is pushed up by a one-sided
//    spring (never pulled down, never more than 6 g on that part). A part more than 0.45 m under is left to the floor rescue.
//  - Limp: a death used to hand the body back the moment its motion was over, and from there nothing kept its limbs out of each
//    other or out of the ground. The motion now stays on for 5 s more doing only those two things.
internal sealed partial class DeathMotion
{
    private bool _limp;
    private float _limpTo;
    private readonly Dictionary<Rigidbody, float> _floorUnder = new Dictionary<Rigidbody, float>();
    private float _floorNext, _floorDeepest;
    private int _floorPushes;

    private string FloorReport() => _floorPushes > 0 ? $", kept off the ground {_floorPushes} steps (deepest {_floorDeepest * 100f:F0} cm)" : "";

    private float PartRadius(int i, Role role)
    {
        if (i == _pelvis) return 0.11f;
        if (i == _chest) return 0.12f;
        return role switch
        {
            Role.Head => 0.1f,
            Role.Spine or Role.Neck => 0.1f,
            Role.ThighL or Role.ThighR => 0.075f,
            _ => 0.045f,
        };
    }

    private void KeepOffGround(float dt)
    {
        if (dt <= 0f || _remote) return;
        bool read = _t >= _floorNext;
        if (read) _floorNext = _t + 0.1f;
        float omega = Mathf.Min(30f, 0.6f / dt);
        bool pushed = false;
        for (int i = 0; i < _bodies.Count; i++)
        {
            var rb = _bodies[i].Rb;
            if (rb == null || rb.isKinematic) continue;
            Vector3 c = rb.worldCenterOfMass;
            float radius = PartRadius(i, _bodies[i].Role);
            if (read)
            {
                // 2026-11-10 (user's clip: a knocked-down bot up in the roof; log: "Spine2 at 9.5 m/s (up 7.6) at 0.95 s", "Pelvis at 9.3
                // (up 6.7)", bots getting up 9-17 m from where they stood): the ground was looked for from 35 cm ABOVE each part, so the
                // top of a crate, a forklift, a railing or a table beside a falling body was taken for the ground it had sunk into, and
                // the part was pushed up at 6 g until it cleared it. The ground is now only what is under the part's own middle (from
                // 2 cm above it), so nothing a part is merely next to or under can count.
                if (Physics.Raycast(c + Vector3.up * 0.02f, Vector3.down, out var hit, 0.6f, WorldMask, QueryTriggerInteraction.Ignore)) _floorUnder[rb] = hit.point.y;
                else _floorUnder.Remove(rb);
            }
            if (!_floorUnder.TryGetValue(rb, out float floor)) continue;
            float depth = floor + radius - c.y;
            // only a part resting in the surface (its middle still above it), and never one that is already on its way up
            if (depth <= 0f || depth > radius + 0.02f || rb.velocity.y > 0.8f) continue;
            float f = rb.mass * (omega * omega * Mathf.Min(depth, 0.08f) - 2f * omega * rb.velocity.y);
            if (f <= 0f) continue;
            rb.AddForce(Vector3.up * (Mathf.Min(f, rb.mass * 25f) * Mathf.Clamp01(depth / 0.02f)));
            pushed = true;
            if (depth > _floorDeepest) _floorDeepest = depth;
        }
        if (pushed) _floorPushes++;
    }
}
