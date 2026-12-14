using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using UnityEngine;

namespace EuphoriaStylePhysics;

// 2026-11-10 (user: "can they have collision with other bodies? grab onto them and push them down too maybe? just like euphoria"):
// Euphoria v2, setting "Euphoria v2: bump into and grab people".
//  - A body this motion drives (dying, or knocked down) does not pass through people. EFT's layers cannot be counted on for that (a
//    living bot is a character capsule plus hit shapes that are not solid to each other), so, as with its own limbs, it is done here:
//    someone standing is an upright capsule, and a part inside it is pushed out with a one-sided spring; someone else's driven body
//    is its hips, chest and head as balls, and the push is equal and opposite on both.
//  - A dying body on its feet that would grab a railing (DeathMotion.Grip.cs) grabs a person in arm's reach first: the same joint,
//    on that person's body. Having hold of a bot, it may drag it down with it: that bot is knocked down (Knockdown.PullDown), toward
//    the one that pulls. A human player can be grabbed (the joint tears at 1400 N, as on a railing) but is never pulled down.
internal sealed partial class DeathMotion
{
    private Player _self;
    private Player _gripPerson;
    private bool _gripPulled;
    private float _nextPeople;
    private readonly List<Player> _near = new List<Player>();
    private int _peoplePushes, _bodyPushes;

    private const float PersonR = 0.27f, PartR = 0.08f, PeopleOmega = 30f, PeopleMaxForce = 260f;
    private static readonly Collider[] PeopleHits = new Collider[48];
    private static int _hitLayer = -2;

    private string PeopleReport() => _peoplePushes + _bodyPushes > 0 ? $", against people {_peoplePushes} steps, against other bodies {_bodyPushes} steps" : "";

    private static bool Alive(Player p) => p != null && p.HealthController != null && p.HealthController.IsAlive;

    private void KeepOffPeople(float dt)
    {
        if (_self == null || _pelvis < 0 || dt <= 0f || !Singleton<GameWorld>.Instantiated) return;
        var pelvis = _bodies[_pelvis].Rb;
        if (_t >= _nextPeople)
        {
            _nextPeople = _t + 0.25f;
            _near.Clear();
            var all = Singleton<GameWorld>.Instance.AllAlivePlayersList;
            if (all != null)
                foreach (var p in all)
                {
                    if (p == null || p == _self || !Alive(p)) continue;
                    if ((p.Position - pelvis.position).sqrMagnitude > 2.2f * 2.2f) continue;
                    _near.Add(p);
                }
        }
        float omega = Mathf.Min(PeopleOmega, 0.6f / dt);
        float ease = Smooth(0.05f, 0.3f, _t);
        bool pushed = false;

        // someone standing: an upright capsule from the shins to the head
        foreach (var p in _near)
        {
            if (!Alive(p) || Knockdown.IsActive(p)) continue;   // a knocked-down bot is a body of its own motion (below)
            var mc = p.MovementContext;
            if (mc != null && mc.IsInPronePose) continue;
            Vector3 foot = p.Position;
            float top = 1.55f * Mathf.Lerp(0.65f, 1f, mc != null ? Mathf.Clamp01(mc.PoseLevel) : 1f);
            Vector3 a = foot + Vector3.up * 0.3f, b = foot + Vector3.up * top;
            foreach (var body in _bodies)
            {
                var rb = body.Rb;
                if (rb == null || rb.isKinematic) continue;
                // the arm that has hold of this person reaches into it by design
                if (_gripPerson == p && !_gripDone && _gripArm >= 0 && (ArmOf(body.Role) == _gripArm)) continue;
                Vector3 c = rb.worldCenterOfMass;
                Vector3 ab = b - a;
                float s = Mathf.Clamp01(Vector3.Dot(c - a, ab) / ab.sqrMagnitude);
                Vector3 n = c - (a + ab * s);
                n.y *= 0.3f;   // out sideways, not up over the head
                float dist = n.magnitude;
                float depth = PersonR + PartR - dist;
                if (depth <= 0f) continue;
                n = dist > 1e-3f ? n / dist : Flat3(c - foot).normalized;
                if (n == Vector3.zero) n = _stumbleDir;
                float closing = Vector3.Dot(rb.velocity - p.Velocity, n);
                float f = rb.mass * (omega * omega * Mathf.Min(depth, 0.05f) - 2f * omega * closing);
                // not equal and opposite (the one standing is not moved), so it adds momentum: never more than a firm shove on any part
                f = Mathf.Min(f, Mathf.Min(PeopleMaxForce, rb.mass * 15f)) * ease;
                if (f <= 0f) continue;
                rb.AddForce(n * f);
                pushed = true;
            }
        }
        if (pushed) _peoplePushes++;

        // another driven body: its hips, chest and head as balls; one of each pair does the work for both
        pushed = false;
        foreach (var other in Active)
        {
            if (other == null || other == this || other.GetInstanceID() < GetInstanceID() || other._pelvis < 0) continue;
            var op = other._bodies[other._pelvis].Rb;
            if (op == null || (op.position - pelvis.position).sqrMagnitude > 2f * 2f) continue;
            for (int k = 0; k < 3; k++)
            {
                int idx = k == 0 ? other._pelvis : k == 1 ? other._chest : other._head;
                if (idx < 0) continue;
                var ball = other._bodies[idx].Rb;
                if (ball == null || ball.isKinematic) continue;
                float r = k == 2 ? 0.11f : 0.17f;
                Vector3 centre = ball.worldCenterOfMass;
                foreach (var body in _bodies)
                {
                    var rb = body.Rb;
                    if (rb == null || rb.isKinematic) continue;
                    Vector3 n = rb.worldCenterOfMass - centre;
                    float dist = n.magnitude;
                    float depth = r + PartR - dist;
                    if (depth <= 0f || dist < 1e-3f) continue;
                    if (PushPair(rb, rb.worldCenterOfMass, ball, centre, n / dist, depth, omega, ease)) pushed = true;
                }
            }
        }
        if (pushed) _bodyPushes++;
    }

    // someone in arm's reach to grab hold of: true = found, the reach has begun
    private bool LookForPerson()
    {
        if (_self == null || _chest < 0) return false;
        if (_hitLayer == -2) _hitLayer = LayerMask.NameToLayer("HitCollider");
        if (_hitLayer < 0) return false;
        var chest = _bodies[_chest].Rb.position;
        int n = Physics.OverlapSphereNonAlloc(chest, 1.0f, PeopleHits, 1 << _hitLayer, QueryTriggerInteraction.Ignore);
        float bestD = float.MaxValue;
        Collider best = null;
        Vector3 bestPoint = Vector3.zero;
        Player bestP = null;
        for (int i = 0; i < n; i++)
        {
            var c = PeopleHits[i];
            if (c == null || c.attachedRigidbody == null || Driven.ContainsKey(c.attachedRigidbody)) continue;
            Player p;
            Vector3 point;
            try
            {
                p = c.GetComponentInParent<Player>();
                if (p == null || p == _self || !Alive(p) || Knockdown.IsActive(p)) continue;
                point = c.ClosestPoint(chest);
            }
            catch (Exception) { continue; }   // a shape ClosestPoint cannot do
            float h = point.y - _groundY;
            if (h < 0.8f || h > 1.6f) continue;   // the trunk, shoulders and arms of someone standing
            float d = Vector3.Distance(point, chest);
            if (d < bestD) { bestD = d; best = c; bestPoint = point; bestP = p; }
        }
        if (best == null) return false;
        float side = Vector3.Dot(bestPoint - chest, bodyRightNow());
        int arm = side >= 0f ? 1 : 0;
        bool Free(int a) => a >= 0 && _arms[a].Ok && a != _woundArm && a != _woundArm2 && a != _wallArm;
        if (!Free(arm)) arm = 1 - arm;
        if (!Free(arm)) return false;
        var shoulder = _bodies[_arms[arm].Up].Rb.position;
        if (Vector3.Distance(shoulder, bestPoint) > (_arms[arm].UpLen + _arms[arm].ForeLen) * 1.05f + 0.2f) return false;
        _gripArm = arm;
        _gripOn = best.transform;
        _gripLocal = _gripOn.InverseTransformPoint(bestPoint);
        _gripBody = best.attachedRigidbody;
        _gripPerson = bestP;
        _gripName = bestP.Profile?.Nickname ?? "someone";
        _gripSeenAt = _t;
        Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: reaches for {_gripName} with the {(arm == 0 ? "left" : "right")} hand " +
                           $"({bestD:F2} m away, {bestPoint.y - _groundY:F2} m up, {best.name}) at {_t:F2} s");
        return true;
    }

    // it has hold of someone: a moment later it may take them down with it
    private void PullPerson(Vector3 at)
    {
        if (_gripPerson == null || _gripPulled || _gripHeldAt < 0f || _t - _gripHeldAt < 0.25f) return;
        _gripPulled = true;
        if (_rnd.NextDouble() >= 0.6) return;
        Vector3 toMe = Flat3(_bodies[_pelvis].Rb.position - _gripPerson.Position);
        if (toMe.sqrMagnitude < 1e-4f) toMe = _stumbleDir;
        bool down = Knockdown.PullDown(_gripPerson, at, (toMe.normalized + Vector3.down * 0.3f).normalized);
        Plugin.Log.LogInfo($"[EuphoriaStylePhysics] {_name}: pulls on {_gripName} at {_t:F2} s{(down ? ", and takes it down with it" : ", who stays up")}");
    }
}
