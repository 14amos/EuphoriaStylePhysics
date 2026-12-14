using System.Collections.Generic;
using Comfort.Common;
using EFT;
using UnityEngine;

namespace EuphoriaStylePhysics;

// 0.21.0 (user: "why dont bodies move when we run into them?"): EFT's character controller never pushes physics bodies, and
// corpses sit on their own layer, so you walked through them. Body parts within your legs' reach (ankle to hip, 0.3 m around
// you) are now pushed the way you walk, a little out of your path, at up to your speed. Only bodies that are already physical
// move (5. Corpses: "Corpses stay physical near you"); a frozen corpse stays put. Local only, like the rest of 5. Corpses.
internal static class CorpseBump
{
    private static readonly Collider[] Hits = new Collider[32];
    private static readonly HashSet<Rigidbody> Done = new HashSet<Rigidbody>();
    private static Vector3 _last;
    private static bool _has;
    private static int _bumps;

    internal static void Tick()
    {
        float dt = Time.deltaTime;
        if (!Plugin.IsOn || !Plugin.WalkPush.Value || dt <= 0f || !Singleton<GameWorld>.Instantiated) { _has = false; return; }
        var me = Singleton<GameWorld>.Instance.MainPlayer;
        if (me == null || me.HealthController == null || !me.HealthController.IsAlive) { _has = false; return; }

        Vector3 pos = me.Position;
        Vector3 v = _has ? (pos - _last) / dt : Vector3.zero;   // how you really moved (walk, sprint, crouch, slide)
        _last = pos;
        _has = true;
        v.y = 0f;
        float speed = v.magnitude;
        if (speed < 0.4f || speed > 12f) return;   // standing still, or a teleport / vehicle jump
        Vector3 dir = v / speed;

        // 0.21.2 (user: "make it look smoother when you walk through bodies"): the push was half the missing speed in one go, every
        // frame, on whichever part the 0.3 m capsule touched. Physics steps at most 60 times a second (Smoothie) while frames come
        // faster, and the body's speed only changes on a step, so at 144 FPS two or three of those kicks landed per step: limbs popped
        // and flailed, and a part just outside the capsule got nothing while its neighbour got all of it. Now the push eases in by
        // time, not by frame (the same per second at any frame rate), reaches a little wider and fades out toward the edge, so the
        // parts next to the one you touch go along and the body slides as one; pushed parts lose some of their spin.
        const float Reach = 0.5f, Full = 0.2f, Ease = 9f;   // m, m, 1/s
        int n = Physics.OverlapCapsuleNonAlloc(pos + Vector3.up * 0.1f, pos + Vector3.up * 0.8f, Reach, Hits,
            1 << LayersMaskController.DeadbodyLayer, QueryTriggerInteraction.Ignore);
        if (n == 0) return;
        Done.Clear();
        float want = speed * Plugin.WalkPushScale.Value;
        float k = 1f - Mathf.Exp(-Ease * dt);
        for (int i = 0; i < n; i++)
        {
            var rb = Hits[i] != null ? Hits[i].attachedRigidbody : null;
            if (rb == null || rb.isKinematic || !Done.Add(rb) || DeathMotion.IsDriven(rb) || Plugin.DroppedWeapons.Contains(rb)
                || CorpseLeases.IsLeased(CorpseWake.CorpseOfBody(rb))) continue;   // frozen, still dying on our muscles, a dropped gun, or a body another mod holds
            Vector3 side = Vector3.ProjectOnPlane(rb.worldCenterOfMass - pos, Vector3.up);
            float near = 1f - Mathf.Clamp01((side.magnitude - Full) / (Reach - Full));
            near = near * near * (3f - 2f * near);   // full against your legs, nothing at the edge of the reach
            if (near <= 0.01f) continue;
            side = Vector3.ProjectOnPlane(side, dir);
            Vector3 push = side.sqrMagnitude > 1e-4f ? (dir + 0.4f * side.normalized).normalized : dir;
            float add = Mathf.Clamp(want * near - Vector3.Dot(rb.velocity, push), 0f, 3f) * k;
            if (add <= 0.002f) continue;
            rb.AddForce(push * add + Vector3.up * (0.1f * add), ForceMode.VelocityChange);   // a little lift so it slides, not digs in
            rb.angularVelocity *= 1f - 0.5f * k * near;   // pushed, not flung: a limb loses some spin instead of whipping round
            _bumps++;
            if (_bumps == 1 || Plugin.VerboseLog.Value && _bumps % 100 == 0)
                Plugin.Log.LogInfo($"[EuphoriaStylePhysics] walked into a body ({rb.name}) at {speed:F1} m/s: pushed ({_bumps} so far)");
        }
    }
}
