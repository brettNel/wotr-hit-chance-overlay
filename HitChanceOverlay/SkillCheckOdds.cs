using Kingmaker.Designers.Mechanics.Buffs;
using Kingmaker.Designers.Mechanics.Facts;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Stats;
using Kingmaker.PubSubSystem;
using Kingmaker.RuleSystem;
using Kingmaker.RuleSystem.Rules;
using Kingmaker.UnitLogic.Mechanics;

namespace HitChanceOverlay;

/// <summary>
/// The chance a skill check (RuleSkillCheck) succeeds, without rolling it: d20 + skill + bonuses against the DC, which the
/// game adjusts by the difficulty setting's skill check DC (unless the check ignores that). No natural 1 or 20 for skill
/// checks themselves. Counts what can change the check before the roll: roll bonuses (BuffAbilityRollsBonus), Take 10
/// (Take10ForSuccess), a success bonus (SkillSuccessIfBonus), Trickster's Knowledge (World) bonus, and d20 rerolls.
/// </summary>
internal static class SkillCheckOdds {
    internal sealed class Check {
        public int Total, Dc, SuccessBonus;
        public bool TakesTen;           // Take 10 and that already succeeds: the die is a 10
        public D20Rerolls.Roll D20;
        public StatType Stat;

        // RuleSkillCheck.IsSuccessRoll, with SuccessBonus when only it makes the difference.
        public bool Passes(int d) => d + Total >= Dc || SuccessBonus != 0 && d + Total + SuccessBonus >= Dc;

        /// <summary>Chance (0-100) that <paramref name="succeeds"/> holds for the die (default: the check passes).</summary>
        public double Percent(Func<int, bool> succeeds = null) {
            succeeds ??= Passes;
            if (TakesTen) {
                return succeeds(10) ? 100 : 0;
            }
            return D20 != null ? D20.Percent(succeeds) : Enumerable.Range(1, 20).Count(succeeds) * 5.0;
        }

        public string Describe() => $"{Stat} {OddsCalculator.FormatBonus(Total)} vs DC {Dc}" + (TakesTen ? ", takes 10" : "")
            + (D20?.Note is string note ? ", " + note : "");
    }

    // Handlers that only change the check's bonus or let it take 10, with no after-effect.
    private static readonly HashSet<Type> s_Allowed = new() { typeof(BuffAbilityRollsBonus), typeof(Take10ForSuccess) };

    /// <summary>
    /// <paramref name="extraBonus"/>: what the caller's action adds to the check (temporary stat modifiers, CMB bonuses).
    /// </summary>
    public static Check Calculate(UnitEntityData roller, StatType stat, int dc, MechanicsContext context, int extraBonus = 0,
        bool ignoreDifficulty = false, Action<RuleSkillCheck> setup = null) {
        var rule = new RuleSkillCheck(roller, stat, dc) { IgnoreDifficultyBonusToDC = ignoreDifficulty, Reason = context };
        // The constructor already applied the difficulty adjustment; set again so IgnoreDifficultyBonusToDC counts.
        int adjusted = ignoreDifficulty ? dc : RuleSkillCheck.AdjustDCByDifficulty(dc, out _);
        setup?.Invoke(rule);
        var result = new Check { Stat = rule.StatType };
        int extra = extraBonus;
        using (RuleScope.StandIn(rule))
        using (var disarm = new ArmedAttackBonuses.Disarm()) {
            ArmedAttackBonuses.Run(RulebookEventBus.InitiatorRulebookSubscribers.Get(roller), rule, s_Allowed, disarm);
            foreach (var (fact, component) in Components(roller)) {
                // Sets SuccessBonus before the roll; its after-roll part removes the buff, so it's read rather than run.
                if (component is SkillSuccessIfBonus successIf && fact.MaybeContext != null) {
                    rule.SuccessBonus = successIf.Value.Calculate(fact.MaybeContext);
                }
            }
            // TricksterKnowledgeWorldSkillBonus (global): a party member's check gets half the owner's mythic level, as a
            // temporary stat modifier; added here rather than run, as the real one changes the stat. Every subscribed one
            // counts, whoever owns it (an enemy Trickster's too, as in the game).
            if (Kingmaker.Game.Instance.Player.PartyAndPets.Contains(roller) && roller.Stats.GetStat(rule.StatType) != null) {
                extra += TricksterKnowledgeWorldBonus();
            }
            try {
                result.D20 = D20Rerolls.For(roller, rule, firstRoll: true);
            } catch (Exception e) {
                Overlay.LogOnce("d20 reroll preview failed for a skill check: " + e.Message);
            }
        }
        result.Total = rule.TotalBonus + extra;
        result.Dc = adjusted;
        result.SuccessBonus = rule.SuccessBonus;
        result.TakesTen = rule.Take10ForSuccess && 10 + result.Total >= result.Dc;
        if (result.TakesTen) {
            result.D20 = null;
        }
        return result;
    }

    // The global RuleSkillCheck handlers that are TricksterKnowledgeWorldSkillBonus: half each owner's mythic level.
    private static int TricksterKnowledgeWorldBonus() {
        int bonus = 0;
        var manager = RulebookEventBus.GlobalRulebookSubscribers;
        if (manager == null || !manager.m_Listeners.TryGetValue(typeof(RuleSkillCheck), out var list) || list is not RulebookSubscribersList<RuleSkillCheck> typed) {
            return 0;
        }
        foreach (var entry in typed.List.ToArray()) {
            var proxy = entry as ISubscriptionProxy;
            if ((proxy != null ? proxy.GetSubscriber() : entry) is not TricksterKnowledgeWorldSkillBonus trickster) {
                continue;
            }
            try {
                using (proxy?.RequestEventContext()) {
                    bonus += trickster.Owner.Progression.MythicLevel / 2;
                }
            } catch (Exception e) {
                Overlay.LogOnce("Trickster Knowledge (World) preview failed: " + e.Message);
            }
        }
        return bonus;
    }

    internal static IEnumerable<(Kingmaker.EntitySystem.EntityFact Fact, Kingmaker.Blueprints.BlueprintComponent Component)> Components(UnitEntityData unit) =>
        unit.Facts.List.Where(f => f.Active).SelectMany(f => f.Blueprint.ComponentsArray.Select(c => (f, c)));
}
