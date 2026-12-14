using System.Collections.Generic;
using UnityEngine;

namespace EuphoriaStylePhysics;

// 2026-11-10 (user: "scav just went flying" ... "it seems its just in this room" ... "happened again" ... "nope."): four builds, three
// wrong guesses (a kick, a shape it stood inside, the movement capsule in the ceiling). What the logs do say: a knocked-down body in
// one part of Factory rises a metre in half a second and travels 12-18 m while its speed is held to nothing every physics step. So
// it is moved inside the physics step, by contact with something. This asks the engine what: from the moment a body is seen rising,
// every part reports what it touches. Each thing is logged once with all there is to know about it. A thing that pushes a part UP
// while the body is above where its hips were when it was hit (and it is not getting up) cannot be the floor it stood on: the
// body stops colliding with it.
internal sealed class ContactProbe : MonoBehaviour
{
    internal DeathMotion Owner;
    private void OnCollisionEnter(Collision c) { if (Owner != null) Owner.ProbeContact(c, this); }
    private void OnCollisionStay(Collision c) { if (Owner != null) Owner.ProbeContact(c, this); }
}

internal sealed partial class DeathMotion
{
    private readonly List<ContactProbe> _probes = new List<ContactProbe>();
    private readonly HashSet<Collider> _probeSeen = new HashSet<Collider>();
    private readonly HashSet<Collider> _probeIgnored = new HashSet<Collider>();
    private Vector3 _prevHipsPos, _prevHipsVel;
    private bool _prevHipsSet;
    private float _stepJump;      // how far the hips moved in the last step beyond what their speed accounts for
    private int _riseLogs;
    private float _riseLogAt;

    private void ProbeStart()
    {
        if (_probes.Count > 0) return;
        foreach (var b in _bodies)
        {
            if (b.Rb == null) continue;
            var pr = b.Rb.gameObject.AddComponent<ContactProbe>();
            pr.Owner = this;
            _probes.Add(pr);
        }
    }

    private void ProbeStop()
    {
        foreach (var pr in _probes) if (pr != null) Destroy(pr);
        _probes.Clear();
    }

    internal void ProbeContact(Collision c, ContactProbe from)
    {
        var other = c.collider;
        if (other == null || c.contactCount == 0) return;
        var orb = other.attachedRigidbody;
        if (orb != null && Driven.TryGetValue(orb, out var owner) && owner == this) return;   // its own parts
        var cp = c.GetContact(0);
        bool first = _probeSeen.Add(other);
        bool high = _pelvis >= 0 && _bodies[_pelvis].Rb != null && _bodies[_pelvis].Rb.position.y > _pelvisY0 + 0.3f;
        bool pushesUp = cp.normal.y > 0.3f;
        // not the floor it stood on, not while it gets up, and only what is at or above where its hips were
        // 2026-11-10 20:5x: reports only. The cause was found with it (spawn-zone spheres, Knockdown.InsideVolumes deals with them);
        // what this rule itself dropped in that raid was real: the top of a container, a forklift, a funnel, under a body that had
        // been carried up onto them. Only a sphere, box or capsule with the part's centre inside it is still dropped here.
        bool drop = high && pushesUp && _pu == Pu.Off && cp.point.y > _pelvisY0 - 0.25f && !_probeIgnored.Contains(other)
                    && orb == null && !(other is MeshCollider) && from.TryGetComponent<Rigidbody>(out var mineRb)
                    && (other.ClosestPoint(mineRb.worldCenterOfMass) - mineRb.worldCenterOfMass).sqrMagnitude < 1e-8f;
        if (drop)
        {
            _probeIgnored.Add(other);
            foreach (var mine in transform.GetComponentsInChildren<Collider>(true))
                if (mine != null && mine != other) Physics.IgnoreCollision(mine, other, true);
        }
        // 2026-11-10 21:0x: say which of its colliders it is, and on which object: the ignore missed some
        string mineName = cp.thisCollider != null ? $"{cp.thisCollider.name} ({cp.thisCollider.GetType().Name}{(cp.thisCollider.gameObject != from.gameObject ? ", on a child object" : "")})" : "?";
        if (!first && !drop) return;
        if (_probeSeen.Count > 14 && !drop) return;
        string kind = other.GetType().Name + (other is MeshCollider m ? (m.convex ? " convex" : " hollow") : "");
        Plugin.Log.LogWarning($"[EuphoriaStylePhysics] {Plugin.Clock} {_name}: {from.name} [{mineName}] touches \"{other.name}\" ({kind}, layer {LayerMask.LayerToName(other.gameObject.layer)}, " +
            $"{other.bounds.size.x:F1} x {other.bounds.size.y:F1} x {other.bounds.size.z:F1} m, centre {other.bounds.center}, " +
            $"{(orb != null ? $"on body {orb.name}{(orb.isKinematic ? " (kinematic)" : "")}" : "static")}, under {other.transform.parent?.name ?? "-"} / {other.transform.root.name}): " +
            $"pushes {cp.normal} at {cp.point}, {-cp.separation * 100f:F0} cm deep, {c.contactCount} contacts, hips {(_pelvis >= 0 ? _bodies[_pelvis].Rb.position.y - _pelvisY0 : 0f):F2} m up" +
            (drop ? " -> PUSHES IT UP: this body does not collide with it any more" : ""));
    }
}
