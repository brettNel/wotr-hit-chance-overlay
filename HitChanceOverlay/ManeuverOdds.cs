using Kingmaker.Blueprints.Root;
using Kingmaker.Designers.Mechanics.Facts;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Stats;
using Kingmaker.Enums;
using Kingmaker.PubSubSystem;
using Kingmaker.RuleSystem;
using Kingmaker.RuleSystem.Rules;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Buffs.Blueprints;
using Kingmaker.UnitLogic.Mechanics.Actions;
using Kingmaker.UnitLogic.Parts;
using Kingmaker.UnitLogic.Class.Kineticist;

namespace HitChanceOverlay;

/// <summary>
/// The chance a combat maneuver (Trip, Disarm, Bull Rush, Dirty Trick, Sunder Armor, ...) works, mirroring
/// ContextActionCombatManeuver.RunAction and RuleCombatManeuver.OnTrigger / ApplyManeuver: concealment, then d20 + CMB
/// against CMD (natural 1 fails, natural 20 succeeds), then whether success changes anything for this target. Nothing is
/// rolled; the calculation rules run under a stand-in maneuver rule, like a real one, so their temporary modifiers go away.
/// </summary>
internal static class ManeuverOdds {
    // Cmb/Cmd: the bonus and the number to reach (for Weapon Snatcher, the Thievery bonus and the check's DC); Check says which.
    internal sealed record Result(double Percent, int Cmb, int Cmd, string Note, string ImmuneReason, D20Rerolls.Roll D20, string Check = "CMB");

    // Handlers that change the maneuver before it rolls and do nothing else: CMB bonuses and immunities.
    private static readonly HashSet<Type> s_Initiator = new() {
        typeof(CMBBonus), typeof(CMBBonusAgainstSize), typeof(CMBBonusForManeuver), typeof(WeaponSnatcher),
    };

    private static readonly HashSet<Type> s_Target = new() {
        typeof(ManeuverImmunity), typeof(WeaponMasteryParametrized),
    };

    public static Result Calculate(ContextActionCombatManeuver action, AbilityExecutionContext context, UnitEntityData caster, UnitEntityData target) {
        var type = action.Type;
        // ContextActionCombatManeuver: nothing happens against a target that's already down.
        if ((type == CombatManeuver.Trip || type == CombatManeuver.AwesomeBlow) && (target.Descriptor.State.Prone.Active || target.View?.IsGetUp == true)) {
            return Immune("already prone");
        }
        if (target.Descriptor.State.HasCondition(UnitCondition.ImmuneToCombatManeuvers)) {
            return Immune("immune to combat maneuvers");
        }
        if (NothingToDo(type, target, context) is string nothing) {
            return Immune(nothing);
        }

        var maneuver = new RuleCombatManeuver(caster, target, type) { IgnoreConcealment = action.IgnoreConcealment, Reason = context };
        ApplyStatReplacement(action, maneuver, context, caster);
        int cmb, cmd;
        string note = null;
        D20Rerolls.Roll d20 = null;
        using (RuleScope.StandIn(maneuver))
        using (var disarm = new ArmedAttackBonuses.Disarm()) {
            ArmedAttackBonuses.Run(RulebookEventBus.TargetRulebookSubscribers.Get(target), maneuver, s_Target, disarm);
            ArmedAttackBonuses.Run(RulebookEventBus.InitiatorRulebookSubscribers.Get(caster), maneuver, s_Initiator, disarm);
            if (maneuver.AutoFailure) {
                return Immune($"immune to {Name(type)}");
            }
            if (maneuver.IsWeaponSnatcher) {
                return ThieveryCheck(action, context, caster, target, type);
            }
            // As OnTrigger: the untyped attack bonuses of an unarmed attack against this target count toward the CMB.
            var cmbRule = new RuleCalculateCMB(caster, target, type) { Reason = context };
            if (maneuver.ReplaceBaseStat is { } stat) {
                cmbRule.ReplaceStrength = stat;
            }
            if (maneuver.ReplaceAttackBonus is { } bab) {
                cmbRule.ReplaceBAB = bab;
            }
            if (caster.Body.EmptyHandWeapon != null) {
                var attackRule = Rulebook.Trigger(new RuleCalculateAttackBonus(caster, target, caster.Body.EmptyHandWeapon, 0) { Reason = context });
                foreach (var bonus in attackRule.AllBonuses) {
                    if (bonus.Stat == StatType.Unknown) {
                        maneuver.AddModifierCopy(bonus);
                    }
                }
            }
            cmbRule.CopyModifiersFrom(maneuver);
            cmb = Rulebook.Trigger(cmbRule).Result;
            cmd = Rulebook.Trigger(new RuleCalculateCMD(caster, target, type) { Reason = context }).Result;
            try {
                d20 = D20Rerolls.For(caster, maneuver, firstRoll: true);
            } catch (Exception e) {
                Overlay.LogOnce("d20 reroll preview failed for a maneuver: " + e.Message);
            }
        }

        // RuleCombatManeuver.GetResultFromRoll.
        bool alwaysChance = caster.Descriptor.State.Features.AlwaysChance;
        Func<int, bool> succeeds = d => d == 20 || (d != 1 || alwaysChance) && d + cmb >= cmd;
        double percent = d20 != null ? d20.Percent(succeeds) : Enumerable.Range(1, 20).Count(succeeds) * 5.0;
        percent = Conceal(action, caster, target, percent, ref note);
        return new Result(percent, cmb, cmd, note, null, d20);
    }

    // The maneuver's concealment check comes first (unless the ability ignores concealment).
    private static double Conceal(ContextActionCombatManeuver action, UnitEntityData caster, UnitEntityData target, double percent, ref string note) {
        if (!action.IgnoreConcealment) {
            var concealment = MissChancePreview.ForManeuver(caster, target);
            if (concealment.MissPercent > 0) {
                percent *= 1 - concealment.MissPercent / 100.0;
                note = note == null ? concealment.Note : concealment.Note + "; " + note;
            }
        }
        return percent;
    }

    /// <summary>
    /// Weapon Snatcher (rogue talent): the disarm is one Thievery check instead of the CMB roll (RuleCombatManeuver.OnTrigger):
    /// DC = the target's CMD (adjusted by the difficulty's skill check DC setting), bonus = Thievery plus the untyped bonuses
    /// of a fresh CMB calculation. The check's d20 still gets the maneuver's natural 1 (fails) and natural 20 (succeeds).
    /// Called inside Calculate's stand-in maneuver scope.
    /// </summary>
    private static Result ThieveryCheck(ContextActionCombatManeuver action, AbilityExecutionContext context, UnitEntityData caster, UnitEntityData target, CombatManeuver type) {
        int cmd = Rulebook.Trigger(new RuleCalculateCMD(caster, target, type) { Reason = context }).Result;
        var cmbRule = Rulebook.Trigger(new RuleCalculateCMB(caster, target, type) { Reason = context });
        int untyped = cmbRule.AllBonuses.Where(b => b.Descriptor == ModifierDescriptor.UntypedStackable).Sum(b => b.Value);
        var check = SkillCheckOdds.Calculate(caster, StatType.SkillThievery, cmd, context, untyped);
        // RuleCombatManeuver.GetResultFromRoll on the check's die: natural 1 fails, natural 20 succeeds, else the check decides.
        bool alwaysChance = caster.Descriptor.State.Features.AlwaysChance;
        double percent = check.Percent(d => d == 20 || (d != 1 || alwaysChance) && check.Passes(d));
        string note = "Weapon Snatcher: Thievery check" + (check.TakesTen ? ", takes 10" : "");
        percent = Conceal(action, caster, target, percent, ref note);
        return new Result(percent, check.Total, check.Dc, note, null, check.D20, "Thievery");
    }

    private static Result Immune(string reason) => new(0, 0, 0, null, reason, null);

    // RuleCombatManeuver.ApplyManeuver: a success that changes nothing for this target.
    private static string NothingToDo(CombatManeuver type, UnitEntityData target, AbilityExecutionContext context) {
        var mechanics = BlueprintRoot.Instance.SystemMechanics;
        switch (type) {
            case CombatManeuver.Trip:
                return target.Descriptor.State.HasConditionImmunity(UnitCondition.Prone) ? "can't be knocked prone" : null;
            case CombatManeuver.Disarm:
                return Disarmable(target.Body.PrimaryHand.MaybeWeapon) || Disarmable(target.Body.SecondaryHand.MaybeWeapon) ? null : "nothing to disarm";
            case CombatManeuver.DirtyTrickBlind:
                return ImmuneTo(target, mechanics.DirtyTrickBlindnessBuff, context, "blinded");
            case CombatManeuver.DirtyTrickEntangle:
                return ImmuneTo(target, mechanics.DirtyTrickEntangledBuff, context, "entangled");
            case CombatManeuver.DirtyTrickSickened:
                return ImmuneTo(target, mechanics.DirtyTrickSickenedBuff, context, "sickened");
            default:
                return null;
        }
    }

    private static bool Disarmable(Kingmaker.Items.ItemEntityWeapon weapon) =>
        weapon != null && !weapon.Blueprint.IsUnarmed && !weapon.Blueprint.IsNatural;

    private static string ImmuneTo(UnitEntityData target, BlueprintBuff buff, AbilityExecutionContext context, string what) {
        try {
            return buff != null && BuffImmunity.IsImmune(target, buff, context) ? $"can't be {what}" : null;
        } catch (Exception e) {
            Overlay.LogOnce($"Maneuver buff immunity check failed for {buff?.name}: {e.Message}");
            return null;
        }
    }

    // ContextActionCombatManeuver.RunAction: abilities that use another stat (or the caster level) for the CMB.
    private static void ApplyStatReplacement(ContextActionCombatManeuver action, RuleCombatManeuver maneuver, AbilityExecutionContext context, UnitEntityData caster) {
        if (!action.ReplaceStat) {
            return;
        }
        var stat = action.NewStat;
        if (action.UseKineticistMainStat) {
            stat = caster.Get<UnitPartKineticist>()?.MainStatType ?? action.NewStat;
        }
        if (action.UseCastingStat) {
            stat = context.SourceAbilityContext?.Ability.Spellbook?.Blueprint.CastingAttribute ?? StatType.Charisma;
        }
        if (action.UseCasterLevelAsBaseAttack) {
            maneuver.ReplaceAttackBonus = context.Params.CasterLevel;
        }
        if (action.UseBestMentalStat) {
            var stats = caster.Stats;
            int cha = stats.Charisma, intel = stats.Intelligence, wis = stats.Wisdom;
            stat = cha >= intel && cha >= wis ? StatType.Charisma : wis > intel ? StatType.Wisdom : StatType.Intelligence;
        }
        maneuver.ReplaceBaseStat = stat;
    }

    public static string Name(CombatManeuver type) => type switch {
        CombatManeuver.BullRush => "Bull Rush",
        CombatManeuver.SunderArmor => "Sunder Armor",
        CombatManeuver.DirtyTrickBlind or CombatManeuver.DirtyTrickEntangle or CombatManeuver.DirtyTrickSickened => "Dirty Trick",
        CombatManeuver.AwesomeBlow => "Awesome Blow",
        CombatManeuver.PullToPointSpell => "Pull",
        _ => type.ToString(),
    };
}
