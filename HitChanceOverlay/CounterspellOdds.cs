using Kingmaker.EntitySystem.Entities;
using Kingmaker.PubSubSystem;
using Kingmaker.RuleSystem;
using Kingmaker.RuleSystem.Rules.Abilities;
using Kingmaker.UnitLogic.FactLogic;
using Kingmaker.UnitLogic.Mechanics;
using Kingmaker.Utility;

namespace HitChanceOverlay;

/// <summary>
/// Counterspell (the DLC6 Llamolaek's Warping Reality, Magic Deceiver's Most Trusted Follower): when an enemy of its owner
/// casts an ability of its type within range, the owner makes a skill check against 11 + the caster level, and on success
/// the cast fails (RuleCastSpell.ForceFail). Mirrors Counterspell.OnEventAboutToTrigger, without rolling.
/// </summary>
internal static class CounterspellOdds {
    /// <summary>The chance (0-1) the cast is not countered, and what could counter it.</summary>
    public static double NotCountered(Kingmaker.UnitLogic.Abilities.AbilityExecutionContext context, UnitEntityData caster, out string note) {
        note = null;
        double survives = 1;
        var manager = RulebookEventBus.GlobalRulebookSubscribers;
        if (manager == null || context?.AbilityBlueprint == null
            || !manager.m_Listeners.TryGetValue(typeof(RuleCastSpell), out var list) || list is not RulebookSubscribersList<RuleCastSpell> typed) {
            return survives;
        }
        foreach (var entry in typed.List.ToArray()) {
            var proxy = entry as ISubscriptionProxy;
            if ((proxy != null ? proxy.GetSubscriber() : entry) is not Counterspell counterspell) {
                continue;
            }
            try {
                using (proxy?.RequestEventContext()) {
                    var owner = counterspell.Fact?.Owner;
                    if (owner == null || !counterspell.Data.FeatureEnabled || context.AbilityBlueprint.Type != counterspell.m_AbilityType
                        || owner == caster || !caster.IsEnemy(owner)) {
                        continue;
                    }
                    bool applies;
                    using (new MechanicsContext(owner, owner, counterspell.Fact.Blueprint).GetDataScope(caster)) {
                        applies = counterspell.m_ConditionsChecker.Check() && caster.DistanceTo(owner) <= counterspell.m_FeetsRadius.Feet().Meters;
                    }
                    if (!applies) {
                        continue;
                    }
                    var check = SkillCheckOdds.Calculate(owner, counterspell.m_Skill, 11 + context.Params.CasterLevel, context);
                    double counters = check.Percent() / 100;
                    survives *= 1 - counters;
                    string what = $"{owner.CharacterName} counters {Math.Round(counters * 100)}% ({check.Describe()})";
                    note = note == null ? what : note + "; " + what;
                }
            } catch (Exception e) {
                Overlay.LogOnce("Counterspell preview failed: " + e.Message);
            }
        }
        return survives;
    }
}
