using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using EFT.Interactive;
using UnityEngine;

namespace EuphoriaStylePhysics;

// 0.17.3 (user: "make the ragdolls continue to move, only when you're nearby they turn back on"): EFT freezes a corpse once it
// sleeps (or after 15 s): CorpseRagdoll.WorkingCycle makes every body kinematic, and once the corpse is out of sight it removes
// the joints and rigidbodies. Near the local player a corpse stays (or becomes again) a live ragdoll, so rounds, blasts and
// other bodies still move it; when the player walks away EFT's own freeze takes over again. Local only (nothing is sent to Fika).
//  - not frozen yet: CorpseRagdoll._checkCorpseIsStill is wrapped to say "not still" while the player is near
//  - frozen, bodies still there (waiting until it is out of sight): the bodies are made dynamic again by us, frozen by us later
//  - bodies removed: CorpseRagdoll.Start() builds them again (spawners are idempotent) with no start velocity
internal static class CorpseWake
{
    private sealed class Entry
    {
        public Corpse Corpse;
        public string Name;
        public bool WokenByUs;     // our dynamic bodies on a frozen corpse (we freeze them again)
        public bool Near;
        public Rigidbody Pelvis;   // 0.17.5: the body can lie metres from the corpse root
        public bool Failed;        // 0.20.1: waking or rebuilding this corpse threw; left to EFT from then on
        // 2026-11-06 (user screenshot: Tagilla's right arm stretched metres across the floor; log: woken and rebuilt 7 times, then
        // "some of its joints are already gone"): each body part's place on its parent bone, to put a loose part back
        public readonly Dictionary<Transform, (Vector3 pos, Quaternion rot)> Rest = new Dictionary<Transform, (Vector3, Quaternion)>();
        public int Pinned;
        public float BornAt;       // when it died, or when another mod last let go of it
        public bool Expired;       // past the time limit: frozen for good, never woken or rebuilt by us again
    }

    private static readonly List<Entry> Corpses = new List<Entry>();
    private static readonly Dictionary<Corpse, Entry> ByCorpse = new Dictionary<Corpse, Entry>();
    private static float _next;
    private static int _awake, _wakes, _rebuilds, _errors, _pinErrors, _pinned;

    // 2026-11-06: a body part that is moving but has lost its joint (EFT taking the corpse apart, a rebuild caught half way) is free:
    // it slides off and the skin stretches after it. Such a part is frozen, put back on its parent bone where it was at death, and
    // stays frozen; EFT removes it with the rest. Corpses left to EFT (Failed) are checked too: that is where it happened. The
    // dying motion's bodies are never touched (they always have their joints).
    private static void PinLoose(Entry e)
    {
        var rag = e.Corpse.Ragdoll;
        if (rag?._rigidbodySpawners == null || e.Corpse.GetComponent<DeathMotion>() != null) return;
        foreach (var sp in rag._rigidbodySpawners)
        {
            if (sp == null) continue;
            // 2026-11-12 (tester clip: limbs stretched into spikes, no Rupture; log: 11 parts "with no physics body" at settle, then
            // "some of its joints are already gone"): the spawner can lose track of its rigidbody while the component is still on
            // the bone, moving and jointless. Nothing else ever freezes such a part (EFT's settle sees null), so it is looked up here.
            var rb = sp.Rigidbody != null ? sp.Rigidbody : sp.GetComponent<Rigidbody>();
            if (rb == null || rb.isKinematic) continue;
            var t = sp.transform;
            if (t.name.IndexOf("Pelvis", StringComparison.OrdinalIgnoreCase) >= 0) continue;   // the root part has no joint
            var j = rb.GetComponent<Joint>();
            if (j != null && j.connectedBody != null) continue;
            rb.velocity = Vector3.zero;
            rb.angularVelocity = Vector3.zero;
            rb.isKinematic = true;
            if (e.Rest.TryGetValue(t, out var rest))
            {
                t.localPosition = rest.pos;
                t.localRotation = rest.rot;
            }
            e.Pinned++;
            if (++_pinned <= 10 || Plugin.VerboseLog.Value)
                Plugin.Log.LogInfo($"[EuphoriaStylePhysics] corpse of {e.Name}: {t.name} had lost its joint and was sliding off, put back on its bone and frozen ({_pinned} so far)");
        }
    }

    internal static void Track(Corpse corpse, string name)
    {
        if (corpse == null || corpse.Ragdoll == null || ByCorpse.ContainsKey(corpse)) return;
        var e = new Entry { Corpse = corpse, Name = name, BornAt = Time.time };
        if (corpse.Ragdoll._rigidbodySpawners != null)
            foreach (var sp in corpse.Ragdoll._rigidbodySpawners)
                if (sp != null) e.Rest[sp.transform] = (sp.transform.localPosition, sp.transform.localRotation);
        Corpses.Add(e);
        ByCorpse[corpse] = e;
        SmoothCollisions(corpse.Ragdoll);
        var orig = corpse.Ragdoll._checkCorpseIsStill;
        if (orig != null)
            // 2026-11-03 (issues with Smoothie only): Smoothie's "Corpses stop moving after (s)" (5 s) reports every corpse still, so
            // EFT froze bodies we were still moving (dying, lying wounded) and rounds no longer pushed them. Smoothie exempts Rupture;
            // a corpse our motion drives is never still, whatever reports it.
            // leased: EFT's own answer (2026-11-04, awnova: it was "&& !IsLeased", so a leased corpse always read "not still")
            corpse.Ragdoll._checkCorpseIsStill = (sleeping, t) => orig(sleeping, t) && (CorpseLeases.IsLeased(corpse) ||
                !(Plugin.IsOn && (Plugin.CorpseWakeOn.Value && e.Near && !e.Failed || corpse != null && corpse.GetComponent<DeathMotion>() != null)));
    }

    private static Vector3 BodyPos(Entry e)
    {
        if (e.Pelvis == null && e.Corpse.Ragdoll?._rigidbodySpawners != null)
            foreach (var sp in e.Corpse.Ragdoll._rigidbodySpawners)
                if (sp != null && sp.Rigidbody != null && sp.Rigidbody.name.IndexOf("pelvis", System.StringComparison.OrdinalIgnoreCase) >= 0) { e.Pelvis = sp.Rigidbody; break; }
        return e.Pelvis != null ? e.Pelvis.position : e.Corpse.transform.position;
    }

    // 0.17.5 (corpses moved, then froze): EFT's cycle puts each part to sleep once slow and marks it MustBeSleeping, then sleeps
    // it again every frame, so a corpse kept physical went stiff right after it settled. Not for corpses we keep live.
    internal static bool KeepsLive(Rigidbody rb)
    {
        if (rb == null || Corpses.Count == 0) return false;
        // EFT asks every corpse body to sleep every frame; a GetComponentInParent per ask added up. Looked up once.
        if (!CorpseOf.TryGetValue(rb, out var c) || c == null)
        {
            if (CorpseOf.Count > 4096) CorpseOf.Clear();
            c = rb.GetComponentInParent<Corpse>();
            CorpseOf[rb] = c;
        }
        return c != null && ByCorpse.TryGetValue(c, out var e) && e.Near && !e.Failed && !CorpseLeases.IsLeased(c) && Plugin.IsOn && Plugin.CorpseWakeOn.Value;
    }

    // the corpse a body part belongs to (cached; null for a part of no corpse)
    internal static Corpse CorpseOfBody(Rigidbody rb)
    {
        if (rb == null) return null;
        if (!CorpseOf.TryGetValue(rb, out var c) || c == null)
        {
            if (CorpseOf.Count > 4096) CorpseOf.Clear();
            c = rb.GetComponentInParent<Corpse>();
            CorpseOf[rb] = c;
        }
        return c;
    }

    internal static bool Knows(Corpse corpse) => corpse != null && ByCorpse.ContainsKey(corpse);

    // leased or given back (CorpseLeases): not woken by us any more, so we never freeze it; decided again on the next tick
    internal static void Forget(Corpse corpse)
    {
        if (corpse == null || !ByCorpse.TryGetValue(corpse, out var e)) return;
        e.WokenByUs = false;
        e.Near = false;
        e.Pelvis = null;   // a carried or rebuilt body has new parts: find the pelvis again
        e.BornAt = Time.time;   // carried and put down: the time limit starts over, or it would freeze where it was let go, in the air
        e.Expired = false;
    }
    private static readonly Dictionary<Rigidbody, Corpse> CorpseOf = new Dictionary<Rigidbody, Corpse>();

    internal static void Tick()
    {
        if (Corpses.Count == 0 || Time.time < _next || _errors > 20) return;
        _next = Time.time + 0.25f;
        try
        {
            Player me = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance.MainPlayer : null;
            bool on = Plugin.IsOn && Plugin.CorpseWakeOn.Value && me != null;
            // 0.20.0 (user: "i dont want frozen ragdolls at all if possible"): every corpse counts as near, so EFT never freezes one
            bool always = on && Plugin.CorpseNeverFreeze.Value;
            float r = Plugin.CorpseWakeDistance.Value;
            Vector3 at = me != null ? me.Position : Vector3.zero;
            _awake = 0;
            for (int i = Corpses.Count - 1; i >= 0; i--)
            {
                var e = Corpses[i];
                if (e.Corpse == null || e.Corpse.Ragdoll == null)
                {
                    ByCorpse.Remove(e.Corpse);
                    Corpses.RemoveAt(i);
                    continue;
                }
                if (CorpseLeases.IsLeased(e.Corpse)) { e.Near = false; continue; }   // another mod has it (CorpseLeaseV1)
                try { PinLoose(e); } catch (Exception ex) { if (_pinErrors++ < 5) Plugin.Log.LogWarning($"[EuphoriaStylePhysics] loose part check on {e.Name} failed: {ex.Message}"); }
                if (e.Failed || e.Expired) continue;
                try
                {
                    if (on && PastLimit(e)) Expire(e);
                    else TickOne(e, on, always, r, at);
                }
                catch (Exception ex)
                {
                    // 0.20.1 (user log: EFT's RigidbodySpawner.Create threw on one corpse's rebuild every tick, and after 21 errors
                    // keeping corpses physical went off for the whole session): only that corpse is left to EFT now
                    e.Failed = true;
                    e.Near = false;
                    e.WokenByUs = false;
                    Plugin.Log.LogWarning($"[EuphoriaStylePhysics] corpse of {e.Name} could not be kept physical, left to EFT: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            _errors++;
            Plugin.Log.LogError($"[EuphoriaStylePhysics] corpse wake failed ({_errors}{(_errors > 20 ? ", off for this session" : "")}): {ex}");
        }
    }

    // 2026-12-13, from a community patch to 0.21.1 (its "Corpse physics lifetime"): raids with very many bodies keep paying for corpses
    // near you for as long as you stay there. After the limit a corpse is frozen for good, "Never freeze corpses" or not.
    // Not while our dying motion drives it, and a body still moving gets up to 15 s more to come to rest first.
    private const float LimitGrace = 15f;
    private static int _expired;

    private static bool PastLimit(Entry e)
    {
        float limit = Plugin.CorpseLifetime.Value;
        if (limit <= 0f) return false;
        float over = Time.time - e.BornAt - limit;
        if (over < 0f || e.Corpse.GetComponent<DeathMotion>() != null) return false;
        return over >= LimitGrace || !Moving(e.Corpse.Ragdoll);
    }

    private static bool Moving(CorpseRagdoll rag)
    {
        if (rag._rigidbodySpawners == null) return false;
        foreach (var s in rag._rigidbodySpawners)
        {
            var rb = s != null ? s.Rigidbody : null;
            if (rb != null && !rb.isKinematic && rb.velocity.sqrMagnitude > 0.09f) return true;   // 0.3 m/s
        }
        return false;
    }

    // Near and WokenByUs off: the still check is EFT's own again, so its cycle finishes and cleans the corpse up as usual
    private static void Expire(Entry e)
    {
        e.Expired = true;
        e.Near = false;
        e.WokenByUs = false;
        FreezeAll(e.Corpse.Ragdoll);
        if (++_expired <= 5 || Plugin.VerboseLog.Value)
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] corpse of {e.Name} frozen for good after {Time.time - e.BornAt:F0} s (time limit; {_expired} so far)");
    }

    private static void TickOne(Entry e, bool on, bool always, float r, Vector3 at)
    {
        var rag = e.Corpse.Ragdoll;
        e.Near = always || on && (BodyPos(e) - at).sqrMagnitude < r * r;   // 0.17.5: where the body lies, not where it died
        if (e.WokenByUs)
        {
            // EFT's first cycle removes the bodies once the corpse is out of sight, awake or not: build them again next time
            if (AllRemoved(rag)) { e.WokenByUs = false; return; }
            if (!e.Near) Freeze(e);
            else _awake++;
            return;
        }
        // EFT's cycle still runs (kept going by the wrapper). 2026-11-04 (user: after dragging a body, walking into it did not move it
        // until they walked away and back): a mod that carried it (KMA Body Drag stops the corpse's coroutines) can leave it frozen
        // with the cycle unfinished, so "not done" no longer means it moves. Frozen parts near us: woken below like any frozen corpse.
        if (!rag._isPhysicsDone && !AnyFrozen(rag)) { if (e.Near) _awake++; return; }
        if (!e.Near || !always && _awake >= Plugin.CorpseWakeMax.Value) return;
        if (AllRemoved(rag)) Rebuild(e);
        else Wake(e);
        _awake++;
    }

    // 0.17.4 (user clip: a body rolling down metal stairs jitters; logs: parts at 9-12 m/s): EFT runs corpses with Discrete
    // collisions, so a falling part sinks into a thin stair tread between steps and is popped out at up to 4 m/s
    // (CorpseMaxDepenetrationVelocity), step after step. Speculative contacts, more solver iterations and a softer push-out
    // keep it on the surface. EFT sets Discrete again when it freezes the corpse.
    internal static void SmoothCollisions(CorpseRagdoll rag)
    {
        if (rag == null || !Plugin.SmoothCollisions.Value || !Plugin.IsOn) return;   // 0.17.5: master switch too
        foreach (var s in rag._rigidbodySpawners)
            if (s != null && s.Rigidbody != null && !s.Rigidbody.isKinematic) Smooth(s.Rigidbody);
    }

    private static void Smooth(Rigidbody rb)
    {
        if (!Plugin.SmoothCollisions.Value || !Plugin.IsOn) return;
        rb.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
        rb.solverIterations = Mathf.Max(rb.solverIterations, 12);
        rb.solverVelocityIterations = Mathf.Max(rb.solverVelocityIterations, 4);
        rb.maxDepenetrationVelocity = Mathf.Min(rb.maxDepenetrationVelocity, 1.5f);
    }

    // Postfix on GameWorld.FindInteractable (user: "cant search him until i move to the other side"): EFT drops a hit when the
    // line from the eye to the hit point crosses HighPolyCollider/TransparentCollider. A body resting on (or a little in) a
    // stair tread fails that from above. A body part hit within 0.25 m behind such a surface still counts; walls stay walls.
    internal static void FindInteractablePostfix(Ray ray, ref RaycastHit hit, ref GameObject __result)
    {
        if (__result != null || !Plugin.IsOn || !Plugin.SearchThroughFloor.Value) return;
        try
        {
            float dist = Mathf.Max(EFTHardSettings.Instance.LOOT_RAYCAST_DISTANCE, EFTHardSettings.Instance.PLAYER_RAYCAST_DISTANCE + EFTHardSettings.Instance.BEHIND_CAST);
            if (!Physics.Raycast(ray, out var h, dist, 1 << LayersMaskController.DeadbodyLayer, QueryTriggerInteraction.Ignore)) return;
            if (h.collider.GetComponentInParent<Corpse>() == null) return;
            Vector3 near = h.point - ray.direction * 0.25f;
            if (Vector3.Dot(near - ray.origin, ray.direction) <= 0f) return;
            if (Physics.Linecast(ray.origin, near, GameWorld.LootMaskObstruction, QueryTriggerInteraction.Ignore)) return;
            __result = h.collider.gameObject;
            hit = h;
            _searchFixes++;
            if (_searchFixes == 1 || Plugin.VerboseLog.Value && _searchFixes % 200 == 0)
                Plugin.Log.LogInfo($"[EuphoriaStylePhysics] search: body found through a floor/stair surface ({h.collider.name}, {h.distance:F2} m)");
        }
        catch (Exception ex)
        {
            _errors++;
            Plugin.Log.LogError($"[EuphoriaStylePhysics] search fix failed ({_errors}): {ex.Message}");
        }
    }

    private static int _searchFixes;

    // every joint there and connected, and every body part there (a ragdoll that holds together)
    private static bool JointsWhole(CorpseRagdoll rag)
    {
        if (rag._jointSpawners == null || rag._rigidbodySpawners == null) return false;
        foreach (var js in rag._jointSpawners)
        {
            if (js == null) return false;
            var j = js.GetComponent<Joint>();
            if (j == null || j.connectedBody == null) return false;
        }
        foreach (var s in rag._rigidbodySpawners)
            if (s == null || s.Rigidbody == null) return false;
        return true;
    }

    // every body this corpse has (those of a half-made rebuild too) still and kinematic, as EFT leaves a frozen corpse
    private static void FreezeAll(CorpseRagdoll rag)
    {
        try
        {
            if (rag._rigidbodySpawners != null)
                foreach (var s in rag._rigidbodySpawners)
                {
                    var rb = s != null ? s.GetComponent<Rigidbody>() : null;
                    if (rb == null || rb.isKinematic) continue;
                    rb.velocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                    rag.StopRigidbody(rb);
                }
            if (rag._jointSpawners != null)
                foreach (var js in rag._jointSpawners)
                {
                    var rb = js != null ? js.GetComponent<Rigidbody>() : null;
                    if (rb != null && !rb.isKinematic) { rb.velocity = Vector3.zero; rag.StopRigidbody(rb); }
                }
        }
        catch (Exception ex) { Plugin.Log.LogWarning($"[EuphoriaStylePhysics] freezing a broken corpse failed: {ex.Message}"); }
    }

    // some body part there and kinematic (frozen)
    private static bool AnyFrozen(CorpseRagdoll rag)
    {
        if (rag._rigidbodySpawners == null) return false;
        foreach (var sp in rag._rigidbodySpawners)
            if (sp != null && sp.Rigidbody != null && sp.Rigidbody.isKinematic) return true;
        return false;
    }

    private static bool AllRemoved(CorpseRagdoll rag)
    {
        foreach (var s in rag._rigidbodySpawners)
            if (s != null && s.Rigidbody != null) return false;
        return true;
    }

    // frozen but its bodies still exist: make them dynamic again, EFT's physics stepping included
    private static void Wake(Entry e)
    {
        var rag = e.Corpse.Ragdoll;
        // 2026-11-04 (user: a Black Division body's arm stretched when dragged; log: woken 4 times while EFT was taking it apart;
        // a friend's HollywoodFX log the same): EFT takes a corpse apart joints first, one per frame, then the bodies. Woken in
        // between, the loose parts fell away and dragged the skin into spikes. Only a corpse with every joint whole is woken.
        // 2026-11-12: frozen first, as Rebuild does: a corpse left to EFT here could keep dynamic parts with no joint (spikes)
        if (!JointsWhole(rag))
        {
            FreezeAll(rag);
            throw new InvalidOperationException("some of its joints are already gone (EFT was taking it apart)");
        }
        foreach (var s in rag._rigidbodySpawners)
        {
            var rb = s != null ? s.Rigidbody : null;
            if (rb == null) continue;
            rb.isKinematic = false;
            rb.collisionDetectionMode = rag._collisionDetectionMode;
            Smooth(rb);
            rb.velocity = Vector3.zero;
            rb.angularVelocity = Vector3.zero;
            PhysicsExtensions.UpdateController.SupportRigidbody(rb, 0f);
        }
        Hush(rag);
        e.WokenByUs = true;
        _wakes++;
        if (Plugin.VerboseLog.Value || _wakes <= 5)
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] corpse of {e.Name} awake again (you are near; {_wakes} wakes so far)");
    }

    // Prefix on JointSpawner.Remove: EFT's first cycle of a corpse we woke takes it apart once it is out of sight (joints one per
    // frame, then the bodies). Dynamic bodies without joints would fall apart, so the corpse is frozen first, as EFT expects.
    internal static void BeforeJointRemove(JointSpawner __instance)
    {
        if (ByCorpse.Count == 0 || __instance == null) return;
        try
        {
            var c = __instance.GetComponentInParent<Corpse>();
            if (c != null && ByCorpse.TryGetValue(c, out var e) && e.WokenByUs && !CorpseLeases.IsLeased(c)) Freeze(e);
        }
        catch (Exception ex) { Plugin.Log.LogWarning($"[EuphoriaStylePhysics] corpse freeze before joint removal failed: {ex.Message}"); }
    }

    private static void Freeze(Entry e)
    {
        foreach (var s in e.Corpse.Ragdoll._rigidbodySpawners)
        {
            var rb = s != null ? s.Rigidbody : null;
            if (rb != null && !rb.isKinematic) e.Corpse.Ragdoll.StopRigidbody(rb);
        }
        e.WokenByUs = false;
        if (Plugin.VerboseLog.Value) Plugin.Log.LogInfo($"[EuphoriaStylePhysics] corpse of {e.Name} frozen again (you left)");
    }

    // 0.17.5, GitHub #1 ("Bodies Move After Dead"): the frozen pose is not quite a physics rest pose (joints a little off, parts
    // a little in the ground), so a body made physical again settled with a twitch when you walked up to it. It comes back asleep
    // instead: it lies still until a round, a blast or another body touches it, which wakes it as usual.
    private static void Hush(CorpseRagdoll rag)
    {
        foreach (var s in rag._rigidbodySpawners)
        {
            var rb = s != null ? s.Rigidbody : null;
            if (rb == null || rb.isKinematic) continue;
            rb.velocity = Vector3.zero;
            rb.angularVelocity = Vector3.zero;
            rb.Sleep();
        }
    }

    // EFT already removed its bodies: build them again, no start velocity (EFT would give it the death velocity again)
    private static void Rebuild(Entry e)
    {
        var rag = e.Corpse.Ragdoll;
        rag._velocity = Vector3.zero;
        // same reports: a rebuild that threw half way, or came out without all its joints, left loose dynamic parts (spikes).
        // Such a corpse is frozen where it lies in the same step, before anything can move, and left to EFT.
        try { rag.Start(); }
        catch { FreezeAll(rag); throw; }
        if (!JointsWhole(rag))
        {
            FreezeAll(rag);
            throw new InvalidOperationException("rebuilt without all its joints");
        }
        SmoothCollisions(rag);
        Hush(rag);
        _rebuilds++;
        if (Plugin.VerboseLog.Value || _rebuilds <= 5)
            Plugin.Log.LogInfo($"[EuphoriaStylePhysics] corpse of {e.Name} rebuilt as a ragdoll (you are near; {_rebuilds} so far)");
    }
}
