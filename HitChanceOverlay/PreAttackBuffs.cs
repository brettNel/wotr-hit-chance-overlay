using Kingmaker.Blueprints;
using Kingmaker.Blueprints.Items.Ecnchantments;
using Kingmaker.Blueprints.Items.Weapons;
using Kingmaker.Designers.EventConditionActionSystem.Actions;
using Kingmaker.ElementsSystem;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Enums;
using Kingmaker.Items;
using Kingmaker.RuleSystem.Rules;
using Kingmaker.UnitLogic.Buffs.Blueprints;
using Kingmaker.RuleSystem;
using Kingmaker.RuleSystem.Rules.Damage;
using Kingmaker.UnitLogic;
using Kingmaker.Designers.Mechanics.Facts;
using Kingmaker.Blueprints.Facts;
using Kingmaker.EntitySystem.Stats;
using Kingmaker.UnitLogic.FactLogic;
using Kingmaker.UnitLogic.Mechanics;
using Kingmaker.UnitLogic.Mechanics.Actions;
using Kingmaker.UnitLogic.Mechanics.Components;
using Kingmaker.UnitLogic.Parts;
using Kingmaker.Utility;

namespace HitChanceOverlay;

/// <summary>
/// Buffs that only appear once the attack starts: an AddInitiatorAttackWithWeaponTrigger(TriggerBeforeAttack) applies them
/// right before each attack, and many remove themselves after it. The Black Blade's energy attunement (damage type), Power
/// Attack and Furious Focus (attack bonus), Shatter Defenses (the target loses Dex to AC), a Small Dragon familiar's energy
/// dice. We find what those triggers would apply, without applying anything, so the preview sees the attack the game makes.
/// </summary>
internal static class PreAttackBuffs {
    /// <summary>A buff the attack will apply: on the attacker or the target, with the context it would be created from.</summary>
    /// <summary>Chance: below 1 when a random branch applies it (a Druchite weapon's invisibility, a Small Dragon's element).</summary>
    internal readonly record struct Pending(BlueprintBuff Buff, UnitEntityData Owner, MechanicsContext Parent, EntityFact Source, double Chance = 1);

    /// <summary>A fact the attack will remove from its owner first (the Midnight Arrow quiver strips Deskari's Armor of Flies).</summary>
    internal readonly record struct Removal(BlueprintUnitFact Fact, UnitEntityData Owner);

    /// <summary>What the attack's before-attack triggers will do: buffs applied, facts removed.</summary>
    internal sealed class Lookahead {
        public readonly List<Pending> Applied = new();
        public readonly List<Removal> Removed = new();

        /// <summary>The owner's active facts that the attack will remove.</summary>
        public List<EntityFact> RemovedFacts(UnitEntityData owner) => Removed.Where(r => r.Owner == owner)
            .SelectMany(r => owner.Facts.List.Where(f => f.Blueprint == r.Fact)).ToList();
    }

    public static Lookahead For(UnitEntityData attacker, RuleAttackWithWeapon attack) {
        var lookahead = new Lookahead();
        var result = lookahead.Applied;
        var facts = attacker.Facts.List.Concat(attack.Weapon.Enchantments);
        foreach (var fact in facts) {
            if (!fact.Active) {
                continue;
            }
            foreach (var component in fact.Components) {
                if (!component.IsActive || component.SourceBlueprintComponent is not AddInitiatorAttackWithWeaponTrigger trigger
                    || !trigger.TriggerBeforeAttack || trigger.Action == null || !Suitable(trigger, fact, attack)) {
                    continue;
                }
                var unit = trigger.ActionsOnInitiator ? attacker : attack.Target;
                Collect(trigger.Action, fact.MaybeContext, unit, fact, lookahead, 0, 1);
            }
        }
        // A buff already on its owner (an earlier attack this round applied it) is in the game's own numbers already.
        result.RemoveAll(p => p.Owner.Buffs.GetBuff(p.Buff) != null);
        return lookahead;
    }

    /// <summary>The target will not benefit from concealment against this attack (DoNotBenefitFromConcealment on a buff it gets).</summary>
    public static bool TargetLosesConcealment(Lookahead lookahead, UnitEntityData target) =>
        lookahead.Applied.Any(p => p.Owner == target && p.Chance >= 1 && p.Buff.GetComponent<DoNotBenefitFromConcealment>() != null);

    /// <summary>
    /// The AC the target loses with the facts the attack removes: their AC modifiers, keeping the stacking rules (a removed
    /// +10 deflection leaves the best other deflection bonus).
    /// </summary>
    public static int RemovedAC(Lookahead lookahead, UnitEntityData target) {
        var removed = lookahead.RemovedFacts(target);
        if (removed.Count == 0) {
            return 0;
        }
        var all = target.Stats.AC.Modifiers.ToList();
        int loss = 0;
        foreach (var group in all.GroupBy(m => m.ModDescriptor)) {
            var kept = group.Where(m => m.Source == null || !removed.Contains(m.Source)).ToList();
            if (kept.Count == group.Count()) {
                continue;
            }
            int Sum(List<ModifiableValue.Modifier> mods) => group.Key.IsStackable() ? mods.Sum(m => m.ModValue)
                : mods.Where(m => m.ModValue > 0).Select(m => m.ModValue).DefaultIfEmpty(0).Max() + mods.Where(m => m.ModValue < 0).Sum(m => m.ModValue);
            loss += Sum(group.ToList()) - Sum(kept);
        }
        return loss;
    }

    /// <summary>
    /// The target will lose its Dex bonus to AC against this attack (Shatter Defenses: AddCondition LoseDexterityToAC), for sure.
    /// </summary>
    public static bool TargetFlatFooted(Lookahead lookahead, UnitEntityData target) =>
        lookahead.Applied.Any(p => p.Owner == target && p.Chance >= 1
            && p.Buff.GetComponents<AddCondition>().Any(c => c.Condition is UnitCondition.LoseDexterityToAC or UnitCondition.Helpless));

    /// <summary>
    /// Extra dice the attack may add (AdditionalDiceOnAttack on a buff it applies: a Small Dragon familiar's energy dice), as
    /// one-die damage of each possible type, for the immunity check. Mirrors the weapon checks of AdditionalDiceOnAttack.CheckCondition;
    /// hit and crit conditions count as possible.
    /// </summary>
    public static List<BaseDamage> ExtraDice(Lookahead lookahead, UnitEntityData attacker, RuleAttackWithWeapon attack) {
        var result = new List<BaseDamage>();
        var blueprint = attack.Weapon.Blueprint;
        foreach (var p in lookahead.Applied.Where(p => p.Owner == attacker)) {
            foreach (var dice in p.Buff.GetComponents<AdditionalDiceOnAttack>()) {
                if (dice.AttackType == AdditionalDiceOnAttack.WeaponOptions.OnlyNonWeaponAttacks
                    || (dice.WeaponType != null && dice.WeaponType != blueprint.Type)
                    || (dice.CheckWeaponCategory && dice.Category != blueprint.Category)
                    || (dice.CheckWeaponRangeType && !dice.RangeType.IsSuitableWeapon(attack.Weapon))
                    || (dice.CheckWeaponGroup && !blueprint.FighterGroup.Contains(dice.Group))
                    || (dice.OnlyOnFirstAttack && !attack.IsFirstAttack) || (dice.OnlyOnFullAttack && !attack.IsFullAttack)) {
                    continue;
                }
                var types = dice.m_RandomizeDamage ? dice.m_DamageEntries.Where(e => !e.MainDamageTypeUse).Select(e => e.DamageType)
                    : dice.MainDamageTypeUse ? Enumerable.Empty<DamageTypeDescription>() : new[] { dice.DamageType };
                result.AddRange(types.Select(t => t.CreateDamage(new DiceFormula(1, DiceType.D6), 0)));
            }
        }
        return result;
    }

    /// <summary>The damage-type changes among them (ChangeOutgoingDamageType on the attacker).</summary>
    public static List<ChangeOutgoingDamageType> DamageTypes(Lookahead lookahead, UnitEntityData attacker) =>
        lookahead.Applied.Where(p => p.Owner == attacker).SelectMany(p => p.Buff.GetComponents<ChangeOutgoingDamageType>()).ToList();

    // Mirrors AbstractWeaponTrigger.IsSuitable for a trigger that runs before the attack (the roll-dependent checks don't apply),
    // reading the damage grace part instead of creating it.
    private static bool Suitable(AbstractWeaponTrigger t, EntityFact fact, RuleAttackWithWeapon evt) {
        if ((fact as ItemEnchantment)?.Owner is { } item && item != evt.Weapon) {
            return false;
        }
        var blueprint = evt.Weapon.Blueprint;
        if (!t.CheckWeaponBlueprint) {
            if (t.WeaponType != null && t.WeaponType != blueprint.Type) {
                return false;
            }
            if (t.CheckWeaponCategory && t.Category != blueprint.Category) {
                return false;
            }
            if (t.CheckWeaponRangeType && !t.RangeType.IsSuitableWeapon(evt.Weapon)) {
                return false;
            }
            if (t.CheckWeaponGroup && !blueprint.FighterGroup.Contains(t.Group)) {
                return false;
            }
            if (t.AllNaturalAndUnarmed && !blueprint.Type.IsNatural && !blueprint.Type.IsUnarmed) {
                return false;
            }
            if (t.DuelistWeapon) {
                bool duelist = blueprint.Category.HasSubCategory(WeaponSubCategory.Light) || blueprint.Category.HasSubCategory(WeaponSubCategory.OneHandedPiercing)
                    || (evt.Initiator.Descriptor.State.Features.DuelingMastery && blueprint.Category == WeaponCategory.DuelingSword)
                    || (evt.Initiator.Descriptor.Get<UnitPartDamageGrace>()?.HasEntry(blueprint.Category) ?? false);
                if (!duelist) {
                    return false;
                }
            }
        } else if (blueprint != t.WeaponBlueprint) {
            return false;
        }
        return (!t.OnlyOnFullAttack || evt.IsFullAttack) && (!t.OnlyOnFirstAttack || evt.IsFirstAttack)
            && (!t.CheckDistance || evt.Target.DistanceTo(evt.Initiator) <= t.DistanceLessEqual.Meters)
            && (!t.NotExtraAttack || !evt.ExtraAttack) && (!t.OnCharge || evt.IsCharge)
            && (!t.OnAttackOfOpportunity || evt.IsAttackOfOpportunity);
    }

    // The buffs the actions would apply, and to whom. Conditionals are checked as the game would (read-only conditions such as
    // "has the bladebound feature"); one we can't check counts both ways.
    private static void Collect(ActionList list, MechanicsContext context, UnitEntityData unit, EntityFact source, Lookahead lookahead, int depth, double chance) {
        if (list?.Actions == null || depth > 8) {
            return;
        }
        var result = lookahead.Applied;
        foreach (var action in list.Actions) {
            switch (action) {
                case ContextActionApplyBuff apply when apply.Buff != null:
                    var owner = apply.ToCaster ? context?.MaybeCaster : unit;
                    if (owner != null) {
                        result.Add(new Pending(apply.Buff, owner, context, source, chance));
                    }
                    break;
                // Only a sure removal of the target's fact counts (it takes away AC and miss chances).
                case RemoveFact remove when remove.Fact != null && chance >= 1:
                    UnitEntityData from = null;
                    try {
                        using (ContextData<MechanicsContext.Data>.Request().Setup(context, new TargetWrapper(unit))) {
                            from = remove.Unit?.GetValue();
                        }
                    } catch (Exception e) {
                        Overlay.LogOnce($"Could not resolve a before-attack fact removal: {e.Message}");
                    }
                    if (from != null) {
                        lookahead.Removed.Add(new Removal(remove.Fact, from));
                    }
                    break;
                case Conditional conditional:
                    bool? passed = null;
                    if (context != null) {
                        try {
                            using (ContextData<MechanicsContext.Data>.Request().Setup(context, new TargetWrapper(unit))) {
                                passed = conditional.ConditionsChecker.Check();
                            }
                        } catch (Exception e) {
                            Overlay.LogOnce($"Could not check a before-attack condition: {e.Message}");
                        }
                    }
                    if (passed != false) {
                        Collect(conditional.IfTrue, context, unit, source, lookahead, depth + 1, chance);
                    }
                    if (passed != true) {
                        Collect(conditional.IfFalse, context, unit, source, lookahead, depth + 1, chance);
                    }
                    break;
                // One branch by weight, or any one alike when no weights are set (ContextActionRandomize.RunAction).
                case ContextActionRandomize randomize when randomize.m_Actions.Length > 0:
                    int total = randomize.m_Actions.Sum(a => a.Weight);
                    foreach (var branch in randomize.m_Actions) {
                        double share = total < 1 ? 1.0 / randomize.m_Actions.Length : (double)branch.Weight / total;
                        if (share > 0) {
                            Collect(branch.Action, context, unit, source, lookahead, depth + 1, chance * share);
                        }
                    }
                    break;
            }
        }
    }
}
