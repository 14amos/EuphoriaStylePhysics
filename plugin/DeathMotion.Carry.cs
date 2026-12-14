using UnityEngine;

namespace EuphoriaStylePhysics;

// 2026-11-10 (user: "can they try to like, plant a leg, and then get back up using their actual limbs and realistic physics like rdr2";
// told that the body was still lifted by a helping force: "ok whatever, just do it"): setting "Get up: limbs carry the body".
// Until now a body getting up was raised by forces put straight onto its hips and chest, with 12% of them pressed back down through
// whatever stood on the ground (PushReaction): the other 88% came from nowhere. Here nothing comes from nowhere:
//  - a planted hand, knee or foot is held to its spot on the ground by a joint, as the grip holds a railing (EFT gives hands and feet
//    no shapes of their own, so without that there is nothing for a limb to push against). It holds up to 2.5 x the body's weight
//    and tears free past that, like a foot that slips;
//  - the lift that the hips and the chest need is produced as torques at the joints of the limbs that are planted (knee and hip for a
//    planted foot, hip for a planted knee, elbow and shoulder for a planted hand), each one equal and opposite on the two parts it
//    joins. What raises the body is then the ground pushing back on the planted limb, through that limb's joints.
// When no limb is planted for a lift, the old force is used for it, so a get-up never just hangs. What is NOT done here: keeping the
// trunk at its angle (Upright) is still a torque from outside.
internal sealed partial class DeathMotion
{
    // 0, 1: left and right leg; 2, 3: left and right arm
    private readonly ConfigurableJoint[] _puPin = new ConfigurableJoint[4];
    private readonly int[] _puPinKind = new int[4];   // legs: 1 = at the ankle (a foot), 2 = at the knee
    private int _puPinsMade, _puPinsTorn;
    private float _puCarried, _puAssisted;

    private bool CarryOn => Plugin.GetUpLimbs.Value;

    private string CarryReport() => _puCarried + _puAssisted > 0f
        ? $", limbs carried it {100f * _puCarried / (_puCarried + _puAssisted):F0}% of the lift ({_puPinsMade} holds on the ground, {_puPinsTorn} tore free)"
        : "";

    private void PuPin(int slot, int kind, Rigidbody rb, Vector3 at)
    {
        if (_puPin[slot] != null && _puPinKind[slot] == kind) return;
        PuUnpin(slot);
        var j = rb.gameObject.AddComponent<ConfigurableJoint>();
        j.autoConfigureConnectedAnchor = false;
        j.anchor = rb.transform.InverseTransformPoint(at);
        j.connectedAnchor = at;
        j.xMotion = j.yMotion = j.zMotion = ConfigurableJointMotion.Locked;
        j.angularXMotion = j.angularYMotion = j.angularZMotion = ConfigurableJointMotion.Free;
        j.breakForce = 2.5f * _mass * -Physics.gravity.y;
        j.breakTorque = Mathf.Infinity;
        _puPin[slot] = j;
        _puPinKind[slot] = kind;
        _puPinsMade++;
    }

    private void PuUnpin(int slot)
    {
        if (_puPin[slot] != null) Destroy(_puPin[slot]);
        else if (_puPinKind[slot] != 0) _puPinsTorn++;   // Unity removed it: it tore
        _puPin[slot] = null;
        _puPinKind[slot] = 0;
    }

    private void PuUnpinAll()
    {
        for (int i = 0; i < 4; i++)
        {
            if (_puPin[i] != null) Destroy(_puPin[i]);
            _puPin[i] = null;
            _puPinKind[i] = 0;
        }
    }

    // what is planted this step, and what has left the ground
    private void PuPins()
    {
        if (!CarryOn || _calfL < 0 || _calfR < 0 || _thighL < 0 || _thighR < 0) { PuUnpinAll(); return; }
        float q = PuRiseQ();
        for (int i = 0; i < 2; i++)
        {
            if (_puPin[i] == null && _puPinKind[i] != 0) { _puPinsTorn++; _puPinKind[i] = 0; }
            bool lead = i == _puLead;
            int want = 0;
            if ((_pu == Pu.Knee || _pu == Pu.Hold) && !_puBack) want = 2;
            else if (_pu == Pu.Foot) want = lead ? (_puBack || _puT > 0.5f ? 1 : 0) : 2;
            else if (_pu == Pu.Rise || _pu == Pu.Stand) want = lead ? 1 : q < 0.35f ? 2 : 1;
            var calf = _bodies[i == 0 ? _calfL : _calfR].Rb;
            var ankle = i == 0 ? _ankleL : _ankleR;
            if (want == 1 && ankle == null) want = 0;
            if (want == 0) { PuUnpin(i); continue; }
            if (_puPin[i] != null && _puPinKind[i] == want) continue;
            Vector3 at = want == 1 ? ankle.position : calf.position;
            // only once it is really down there, and not while it is still on its way
            if (at.y - _puGyHips > (want == 1 ? 0.14f : 0.2f) || calf.GetPointVelocity(at).magnitude > 1.2f) { if (_puPinKind[i] != want) PuUnpin(i); continue; }
            PuPin(i, want, calf, at);
        }
        for (int i = 0; i < 2; i++)
        {
            int slot = 2 + i;
            if (_puPin[slot] == null && _puPinKind[slot] != 0) { _puPinsTorn++; _puPinKind[slot] = 0; }
            var a = _arms[i];
            bool down = a.Ok && a.Goal == Goal.Ground && a.W > 0.5f;
            if (!down) { PuUnpin(slot); continue; }
            if (_puPin[slot] != null) continue;
            Vector3 palm = PuPalm(a);
            var fore = _bodies[a.Fore].Rb;
            if (palm.y - a.Target.y > 0.1f || Flat3(palm - a.Target).magnitude > 0.2f || fore.GetPointVelocity(palm).magnitude > 1.2f) continue;
            PuPin(slot, 1, fore, palm);
        }
    }

    // a torque at the joint at `at`, between the part on the body's side of it and the part on the ground's side, that pushes the
    // point `p` of the body with the force `f` (the limb's end being held to the ground)
    private static void PuJoint(Rigidbody bodySide, Rigidbody groundSide, Vector3 at, Vector3 p, Vector3 f, float max)
    {
        Vector3 tau = Vector3.ClampMagnitude(Vector3.Cross(p - at, f), max);
        bodySide.AddTorque(tau);
        groundSide.AddTorque(-tau);
    }

    // the force f on the hips, through the legs that are planted: true = done (nothing else may add it)
    private bool PuLegsCarry(Rigidbody pelvis, Vector3 f, float dt)
    {
        if (!CarryOn) return false;
        int n = 0;
        for (int i = 0; i < 2; i++) if (_puPin[i] != null) n++;
        if (n == 0) { _puAssisted += dt; return false; }
        Vector3 p = pelvis.worldCenterOfMass, share = f / n;
        for (int i = 0; i < 2; i++)
        {
            if (_puPin[i] == null) continue;
            var thigh = _bodies[i == 0 ? _thighL : _thighR].Rb;
            var calf = _bodies[i == 0 ? _calfL : _calfR].Rb;
            if (_puPinKind[i] == 1) PuJoint(thigh, calf, calf.position, p, share, 340f);   // the knee
            PuJoint(pelvis, thigh, thigh.position, p, share, 340f);                         // the hip
        }
        _puCarried += dt;
        return true;
    }

    // the force f on the chest, through the arms whose hands are planted
    private bool PuArmsCarry(Rigidbody chest, Vector3 f, float dt)
    {
        if (!CarryOn) return false;
        int n = 0;
        for (int i = 0; i < 2; i++) if (_puPin[2 + i] != null) n++;
        if (n == 0) { _puAssisted += dt; return false; }
        Vector3 p = chest.worldCenterOfMass, share = f / n;
        for (int i = 0; i < 2; i++)
        {
            if (_puPin[2 + i] == null) continue;
            var a = _arms[i];
            var up = _bodies[a.Up];
            var fore = _bodies[a.Fore];
            PuJoint(up.Rb, fore.Rb, fore.Rb.position, p, share, 140f);                                        // the elbow
            if (up.Parent >= 0) PuJoint(_bodies[up.Parent].Rb, up.Rb, up.Rb.position, p, share, 180f);        // the shoulder
        }
        _puCarried += dt;
        return true;
    }
}
