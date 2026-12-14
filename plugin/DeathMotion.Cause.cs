using EFT;
using EFT.Ballistics;
using UnityEngine;

namespace EuphoriaStylePhysics;

// 2026-11-10 (user: "ugh i hate all the chance settings" ... "it should always just feel natural, and that doesnt feel natural" ...
// "take what we have from the physical model and just get rid of that entirely, make it work in this new idea youve just named and
// lets try it"): under the Euphoria v2 preset nothing a body does is rolled for any more. What happens follows from the hit and from
// the state the bot was in, so the same shot on the same bot gives the same kind of result, and a different result means something
// was different. What is left of chance is the small spread of the "Variety" slider on timings and angles, so two bodies are not
// frame-for-frame copies.
//   shock     how hard the hit was: the larger of the damage done and the round's own damage, 0 at 25, 1 at 110, over "Toughness"
//   deaths    every death on its feet is the physical model; its random "intent" (collapses / knees / staggers) is replaced by:
//             head: everything goes; chest: folds and staggers back on its steps, a very heavy round takes its legs; stomach and
//             legs: folds and sinks to its knees, a heavy round carries it off them first; arm: staggers longest; running with the
//             legs hit or a heavy round: pitches over with its momentum
//   strength  how long it holds itself up: by where it was hit, shorter the harder the hit, longer with "Grit"
//   headshot  lights out when the round went in clean (most of its damage arrived) and was a real round; turned by a helmet or a
//             weak round, the head snaps and the body follows
//   lying hurt, the last try to get up, last twitches: by the shock and the place, see the methods
// Knockdowns (Knockdown.cs, DeathMotion.cs): a hit knocks a bot down when it is stronger than the bot is steady (still, crouched,
// running, already hurt), with no roll; every knocked bot fights to stay up; it only loses outright to a hit over twice that.
internal sealed partial class DeathMotion
{
    private float _shock;
    private bool _causeTries;

    private static float HitOf(DamageInfo info) => Mathf.Max(info.Damage, Flinch.RoundDamage(info));

    internal static float ShockOf(DamageInfo info) =>
        Mathf.Clamp01((HitOf(info) - 25f) / 85f / Mathf.Max(0.3f, Plugin.Toughness.Value));

    // a headshot that went in clean: nothing to see but the fall
    private static bool HeadClean(DamageInfo info)
    {
        float round = Flinch.RoundDamage(info);
        return round >= 40f * Plugin.Toughness.Value && info.Damage >= 0.7f * round;
    }

    // what the physical death does, from the hit (in place of PickIntent's weighted draw)
    private void CauseIntent(EBodyPart part, DamageInfo info, bool running)
    {
        _shock = ShockOf(info);
        bool legs = part is EBodyPart.LeftLeg or EBodyPart.RightLeg;
        if (_physHead)
        {
            _v2Intent = "collapses (head)";
            _dur = Mathf.Max(0.35f, _dur * 0.45f);
            _stumbleSpeed *= 0.35f;
            _v2NoSteps = true;
            _foldAmt *= 0.5f;
            _flingArm = -1;
        }
        else if (running && (legs || _shock > 0.6f))
        {
            _v2Intent = "pitches over at a run";
            _dur = Mathf.Max(0.35f, _dur * 0.45f);
            _v2NoSteps = true;
            _flingArm = -1;
        }
        else if (part == EBodyPart.Chest)
        {
            _foldAmt = 0.8f;
            if (_shock > 0.85f)
            {
                _v2Intent = "is thrown back, legs gone";
                _dur = Mathf.Max(0.4f, _dur * 0.55f);
                _stumbleSpeed *= 1.25f;
                _v2NoSteps = true;
            }
            else _v2Intent = "folds and staggers";
        }
        else if (part == EBodyPart.Stomach || legs)
        {
            _foldAmt = part == EBodyPart.Stomach ? 1f : 0.3f;
            _kneelAmount = 1f;
            if (_shock < 0.6f)
            {
                _v2Intent = "sinks to its knees";
                _dur *= 0.8f;
                _stumbleSpeed *= 0.3f;
                _v2NoSteps = true;
                _leanMax = Rand(34f, 40f);
            }
            else _v2Intent = "staggers folded, then its knees";
        }
        else
        {
            _v2Intent = "staggers";
            _foldAmt = 0f;
            _stumbleSpeed *= 0.85f;
        }
        // with strength left when it is down (a light hit, not to the chest or head), it will try to get up
        _causeTries = !_physHead && part != EBodyPart.Chest && _shock < 0.45f;
    }

    // how long its strength lasts, in seconds, before the scale of the "Dying time" settings
    private float CauseStrength(EBodyPart part, bool weapon, DamageInfo info)
    {
        if (!weapon) return 1.2f;
        float t = part switch
        {
            EBodyPart.Head => 0.25f,
            EBodyPart.Chest => 1.4f,
            EBodyPart.Stomach => 2.3f,
            EBodyPart.LeftArm or EBodyPart.RightArm => 2.1f,
            EBodyPart.LeftLeg or EBodyPart.RightLeg => 1.6f,
            _ => 1.4f
        };
        return t * Mathf.Lerp(1.3f, 0.6f, ShockOf(info)) * Mathf.Clamp(Plugin.Grit.Value, 0.3f, 3f) * Rand(0.9f, 1.1f);
    }

    // it lies hurt (alive on the ground for a few seconds) unless the hit was to the head or simply too much
    private static bool LiesHurtByCause(DamageInfo info, EBodyPart part) => part != EBodyPart.Head && ShockOf(info) < 0.75f;

    // last twitches: a head hit, or a very heavy one
    private static bool TwitchesByCause(DamageInfo info, EBodyPart part) => part == EBodyPart.Head || ShockOf(info) > 0.8f;
}
