using Kingmaker.ElementsSystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Stats;
using Kingmaker.PubSubSystem;
using Kingmaker.RuleSystem;
using Kingmaker.RuleSystem.Rules;
using Kingmaker.RuleSystem.Rules.Damage;
using Kingmaker.UnitLogic.Mechanics;
using Kingmaker.UnitLogic.FactLogic;
using Kingmaker.UnitLogic.Mechanics.Components;
using Kingmaker.UnitLogic.Parts;
using Kingmaker.Utility;

namespace HitChanceOverlay;

/// <summary>
/// "Half-triggers" a rolling rule to read the exact numbers without rolling anything.
///
/// The game's Rulebook.TriggerEventInternal runs, in order: before-handlers, OnEventAboutToTrigger (where feats,
/// buffs and items add their situational bonuses / DC changes), OnTrigger (the actual dice roll + consequences),
/// after-handlers, OnEventDidTrigger. We run ONLY the OnEventAboutToTrigger step, read the result, then call
/// OnDidTrigger(), which is what removes the temporary stat modifiers handlers attached (RulebookEvent.OnDidTrigger).
/// Nothing is rolled, logged, or reported as "failed".
/// </summary>
internal static class RulePreview {
    internal readonly record struct SaveNumbers(int Bonus, int DC, bool AutoPass, int SuccessBonus, bool Precise, D20Rerolls.Roll D20 = null);

    internal readonly record struct SpellResistanceNumbers(int Penetration, bool Precise, D20Rerolls.Roll D20 = null);

    /// <param name="firstRoll">False for a further save in the same spell: effects that end after one roll are used up.</param>
    public static SaveNumbers SavingThrow(MechanicsContext context, UnitEntityData target, SavingThrowType type, int dc, bool firstRoll = true) {
        try {
            return PreciseSavingThrow(context, target, type, dc, firstRoll);
        } catch (Exception e) {
            Overlay.LogOnce("Precise saving throw preview failed, using plain stat: " + e);
        }
        var stat = target.Stats.GetStat(RuleSavingThrow.GetStatFromSavingThrow(type));
        return new SaveNumbers(stat?.ModifiedValue ?? 0, dc, false, 0, false);
    }

    public static SpellResistanceNumbers SpellPenetration(MechanicsContext context, UnitEntityData target) {
        int casterLevel = context.Params.CasterLevel;
        try {
            var evt = new RuleSpellResistanceCheck(context, target) { Reason = context };
            RunAboutToTrigger(evt, context, target);
            int extra = evt.m_AdditionalSpellPenetration != null ? (int)evt.m_AdditionalSpellPenetration : 0;
            return new SpellResistanceNumbers(casterLevel + extra, true, D20Rerolls.For(evt.Initiator, evt, firstRoll: true));
        } catch (Exception e) {
            Overlay.LogOnce("Precise spell resistance preview failed, using caster level: " + e);
        }
        return new SpellResistanceNumbers(casterLevel, false);
    }

    /// <summary>Mirrors the immunity part of RuleCanApplyBuff (BuffDescriptorImmunity, SpecificBuffImmunity, ...).</summary>
    public static bool BuffImmunity(MechanicsContext buffContext, UnitEntityData target, Kingmaker.UnitLogic.Buffs.Blueprints.BlueprintBuff buff) {
        var evt = new RuleCanApplyBuff(target, buff, buffContext, null) { Reason = buffContext };
        RunAboutToTrigger(evt, buffContext, target);
        return evt.Immunity && !evt.IgnoreImmunity;
    }

    /// <summary>
    /// Mirrors RuleDealDamage up to RuleCalculateDamage's immunity step: true when every part of the damage would be cut to 0
    /// (swarms vs weapons, incorporeal vs mundane weapons, energy immunity, physical immunity, ...). Nothing is rolled.
    /// </summary>
    /// <param name="pendingTypes">Damage-type changes the attack will put in place first (see PreAttackBuffs).</param>
    /// <param name="extraDamage">Damage the attack may add that the bundle doesn't have yet (see PreAttackBuffs.ExtraDice).</param>
    public static bool DamageImmunity(RuleDealDamage dealDamage, MechanicsContext context, List<ChangeOutgoingDamageType> pendingTypes = null,
        List<BaseDamage> extraDamage = null) {
        if (!dealDamage.DamageBundle.Any()) {
            return false;
        }
        foreach (var damage in extraDamage ?? new List<BaseDamage>()) {
            dealDamage.Add(damage);
        }
        foreach (var change in pendingTypes ?? new List<ChangeOutgoingDamageType>()) {
            // As ChangeOutgoingDamageType.OnEventAboutToTrigger: every part of the damage becomes the new type.
            var changed = dealDamage.DamageBundle.Select(change.ChangeType).ToList();
            dealDamage.Remove(_ => true);
            foreach (var damage in changed) {
                dealDamage.Add(damage);
            }
        }
        // RuleDealDamage's own handlers convert the damage type first (Lich's Death of Elements / Consuming Elements, Black Blade).
        RunSelected(RulebookEventBus.InitiatorRulebookSubscribers.Get(dealDamage.Initiator), dealDamage, s_DealDamageAboutToTrigger, context, dealDamage.Target, didTrigger: false);
        RunSelected(RulebookEventBus.TargetRulebookSubscribers.Get(dealDamage.Target), dealDamage, s_DealDamageAboutToTrigger, context, dealDamage.Target, didTrigger: false);
        // RulePrepareDamage handlers shape the damage next: ghost touch, "counts as magic" (Ki Strike, Magic Fang-style
        // buffs), materials, alignments, extra damage dice from enchantments. Its OnTrigger only adds sneak attack dice.
        var prepare = new RulePrepareDamage(dealDamage) { Reason = dealDamage.Reason };
        RunAboutToTrigger(prepare, context, dealDamage.Target);
        RunSelected(RulebookEventBus.InitiatorRulebookSubscribers.Get(dealDamage.Initiator), prepare, s_PrepareDamageDidTrigger, context, dealDamage.Target, didTrigger: true);
        var evt = new RuleCalculateDamage(dealDamage) { Reason = dealDamage.Reason };
        RunAboutToTrigger(evt, context, dealDamage.Target);
        // Mirrors RuleCalculateDamage.OnTrigger / CalculateDamageValue: easier difficulties soften enemies' declines, and
        // IgnoreImmunities resets them (except Absolute).
        evt.ApplyDifficultyBeforeCalculated();
        foreach (var damage in dealDamage.DamageBundle) {
            if (damage.IgnoreImmunities) {
                damage.ResetDecline();
            }
            if (!damage.Immune) {
                return false;
            }
        }
        return true;
    }

    private static SaveNumbers PreciseSavingThrow(MechanicsContext context, UnitEntityData target, SavingThrowType type, int dc, bool firstRoll) {
        var evt = new RuleSavingThrow(target, type, dc) { Reason = context };
        try {
            RunAboutToTriggerNoCleanup(evt, context, target);

            // Mirrors RuleSavingThrow.OnTrigger / SetStatValueFromThrow, minus the roll.
            var stat = target.Stats.GetStat(evt.StatType);
            var replace = target.Get<UnitPartSavingThrowsReplace>();
            if (replace != null && replace.SavingThrowStat == evt.StatType) {
                var replacement = target.Stats.GetStat(replace.ReplaceToStat);
                if (replacement.ModifiedValue > stat.ModifiedValue) {
                    stat = replacement;
                }
            }
            // The die and what its roll adds (Fortune, Misfortune, Blessing of Luck and Resolve's +4), as RollD20 does first.
            var d20 = D20Rerolls.For(target, evt, firstRoll, evt.D20);
            D20Rerolls.ApplySaveBonuses(d20, evt, stat, conditional: false);
            int bonus;
            using (stat.GetTemporaryModifiersScope(evt.AllBonuses)) {
                bonus = stat.ModifiedValue;
            }
            if (d20.SaveBonuses.Any(b => b.Conditional)) {
                D20Rerolls.ApplySaveBonuses(d20, evt, stat, conditional: true);
                using (stat.GetTemporaryModifiersScope(evt.AllBonuses)) {
                    d20.ConditionalBonus = stat.ModifiedValue - bonus;
                }
            }
            return new SaveNumbers(bonus, evt.DifficultyClass, evt.AutoPass, evt.SuccessBonusSource != null ? evt.SuccessBonus : 0, true, d20);
        } finally {
            evt.OnDidTrigger();
        }
    }

    // RulePrepareDamage handlers that reshape the damage in OnEventDidTrigger and do nothing else. Elementalist's half-untyped
    // adds an untyped half there, which energy immunity doesn't stop.
    private static readonly HashSet<Type> s_PrepareDamageDidTrigger = new() { typeof(ChangeSpellElementalDamageHalfUntyped) };

    // RuleDealDamage handlers that only change the damage type, in OnEventAboutToTrigger (their OnEventDidTrigger is empty).
    private static readonly HashSet<Type> s_DealDamageAboutToTrigger = new() { typeof(ChangeOutgoingDamageType), typeof(ChangeIncomingDamageType) };

    /// <summary>
    /// Calls OnEventAboutToTrigger (or OnEventDidTrigger) on the handlers of <typeparamref name="T"/> in <paramref name="manager"/>
    /// whose type is in <paramref name="allowed"/>.
    /// </summary>
    private static void RunSelected<T, TSubscriber>(RulebookSubscriptionManager<TSubscriber> manager, T evt, HashSet<Type> allowed,
        MechanicsContext context, UnitEntityData target, bool didTrigger) where T : RulebookEvent where TSubscriber : class {
        if (manager == null || !manager.m_Listeners.TryGetValue(typeof(T), out var list) || list is not RulebookSubscribersList<T> typed) {
            return;
        }
        using (RuleScope.Current(evt))
        using (context != null ? ContextData<MechanicsContext.Data>.Request().Setup(context, new TargetWrapper(target)) : null) {
            foreach (var entry in typed.List.ToArray()) {
                var proxy = entry as ISubscriptionProxy;
                if ((proxy != null ? proxy.GetSubscriber() : entry) is not IRulebookHandler<T> handler || !allowed.Contains(handler.GetType())) {
                    continue;
                }
                try {
                    using (proxy?.RequestEventContext()) {
                        if (didTrigger) {
                            handler.OnEventDidTrigger(evt);
                        } else {
                            handler.OnEventAboutToTrigger(evt);
                        }
                    }
                } catch (Exception e) {
                    Overlay.LogOnce($"Could not run {handler.GetType().Name}: {e.Message}");
                }
            }
        }
    }

    private static void RunAboutToTrigger(RulebookEvent evt, MechanicsContext context, UnitEntityData target) {
        try {
            RunAboutToTriggerNoCleanup(evt, context, target);
        } finally {
            evt.OnDidTrigger();
        }
    }

    private static void RunAboutToTriggerNoCleanup(RulebookEvent evt, MechanicsContext context, UnitEntityData target) {
        // The rule is the current event while its handlers run, as in Rulebook.TriggerEvent.
        using (RuleScope.Current(evt)) {
            RunHandlers(evt, context, target);
        }
    }

    private static void RunHandlers(RulebookEvent evt, MechanicsContext context, UnitEntityData target) {
        if (context == null) {
            // Weapon attacks run outside any mechanics context.
            RulebookEventBus.OnEventAboutToTrigger(evt);
            return;
        }
        using (ContextData<MechanicsContext.Data>.Request().Setup(context, new TargetWrapper(target))) {
            RulebookEventBus.OnEventAboutToTrigger(evt);
        }
    }
}
