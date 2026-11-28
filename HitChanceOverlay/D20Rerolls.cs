using Kingmaker;
using Kingmaker.Blueprints;
using Kingmaker.Blueprints.Classes.Spells;
using Kingmaker.Designers.Mechanics.Facts;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Stats;
using Kingmaker.Enums;
using Kingmaker.PubSubSystem;
using Kingmaker.RuleSystem;
using Kingmaker.RuleSystem.Rules;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Mechanics;

namespace HitChanceOverlay;

/// <summary>
/// Effects that change a d20 roll itself rather than the bonus: roll twice and keep the better (Perfect Strike, Fortune) or
/// the worse (Misfortune), or set the roll (Trick Fate). Used for attack rolls, saving throws and spell resistance checks.
/// Mirrors ModifyD20.OnEventAboutToTrigger and RuleRollDice: each reroll adds one to a count (take best) or subtracts one
/// (take worst), the count's sign picks max or min over that many extra dice, and an override replaces the roll.
/// Conditions on the roll are checked against the first die. Nothing is triggered or called on the components: their
/// fields are read, and their context values calculated in their own context.
/// </summary>
internal static class D20Rerolls {
    internal sealed record Source(string Name, int Amount, int? Override, double Chance, bool Consumed,
        bool OnlyIfFailed, bool OnlyIfSuccess, ModifyD20.RollConditionType Condition, int CompareTo, bool AddsSaveBonus = false) {
        public bool Unconditional => Chance >= 1 && !OnlyIfFailed && !OnlyIfSuccess && Condition == ModifyD20.RollConditionType.None;

        public bool Applies(int firstDie, Func<int, bool> passes) {
            if (OnlyIfFailed) {
                return !passes(firstDie);
            }
            if (OnlyIfSuccess) {
                return passes(firstDie);
            }
            return Condition switch {
                ModifyD20.RollConditionType.ShouldBeLessThan => firstDie < CompareTo,
                ModifyD20.RollConditionType.ShouldBeMoreThan => firstDie > CompareTo,
                ModifyD20.RollConditionType.ShouldBeLessOrEqualThan => firstDie <= CompareTo,
                ModifyD20.RollConditionType.ShouldBeMoreOrEqualThan => firstDie >= CompareTo,
                ModifyD20.RollConditionType.Equal => firstDie == CompareTo,
                _ => true,
            };
        }
    }

    /// <summary>
    /// A bonus ModifyD20 adds to a saving throw when the die is rolled (AddSavingThrowBonus, AddBonus). A conditional one
    /// only comes when its reroll does (Blessing of Luck and Resolve: after a failed roll).
    /// </summary>
    internal readonly record struct SaveBonus(int Value, ModifierDescriptor Descriptor, bool AnyStat, bool Conditional);

    /// <summary>
    /// A reroll made after the die has landed, by a handler told of the roll (IWasRoll: Azata Favorable Magic, Socothbenoth
    /// aspect). RuleRollDice.Reroll(fact, takeBest) adds it to the reroll count and rolls one more die, keeping the lower of
    /// the two when the count is now negative, the higher otherwise.
    /// </summary>
    internal readonly record struct AfterRoll(string Name, bool TakeBest);

    internal sealed class Roll {
        private readonly List<Source> m_Sources;
        private readonly List<AfterRoll> m_After;
        private readonly bool m_OneIsMax;
        // How "only if failed / succeeded" judge the first die, when not by the final success test.
        private readonly Func<int, bool> m_ConditionPasses;
        public readonly List<SaveBonus> SaveBonuses;

        /// <summary>What the conditional save bonuses add to the save, with stacking (set by the save preview).</summary>
        public int ConditionalBonus { get; set; }

        internal Roll(List<Source> sources, bool oneIsMax, List<SaveBonus> saveBonuses, Func<int, bool> conditionPasses, List<AfterRoll> after = null) {
            m_Sources = sources;
            m_After = after ?? new List<AfterRoll>();
            m_OneIsMax = oneIsMax;
            m_ConditionPasses = conditionPasses;
            SaveBonuses = saveBonuses;
        }

        /// <summary>"rolled twice, best (Perfect Strike)", or null when nothing changes the roll.</summary>
        public string Note {
            get {
                var changing = m_Sources.Where(s => s.Amount != 0 || s.Override.HasValue).ToList();
                if (changing.Count == 0 && m_After.Count == 0 && !m_OneIsMax) {
                    return null;
                }
                string names = string.Join(", ", changing.Select(s => s.Name).Concat(m_After.Select(a => a.Name)).Distinct());
                if (changing.Any(s => !s.Unconditional)) {
                    return $"may reroll ({names})";
                }
                var set = changing.LastOrDefault(s => s.Override.HasValue);
                if (set != null) {
                    return $"roll set to {set.Override} ({set.Name})";
                }
                int net = changing.Sum(s => s.Amount) + m_After.Sum(a => a.TakeBest ? 1 : -1);
                if (m_After.Count > 0 && changing.Count > 0) {
                    // Rerolls before and after the roll don't simply add up (each after-roll keeps the higher or lower of
                    // two); just name them.
                    return $"rerolled ({names})";
                }
                return net switch {
                    _ when changing.Count == 0 && m_After.Count == 0 => "natural 1 counts as 20",
                    0 => $"rerolls cancel out ({names})",
                    > 0 => $"rolled {(net == 1 ? "twice" : net + 1 + " times")}, best ({names})",
                    _ => $"rolled {(net == -1 ? "twice" : -net + 1 + " times")}, worst ({names})",
                };
            }
        }

        /// <summary>The chance in percent that the final roll passes <paramref name="success"/>.</summary>
        public double Percent(Func<int, bool> success) => Percent((d, _) => success(d));

        /// <summary>
        /// As <see cref="Percent(Func{int, bool})"/>, for a save: <paramref name="success"/> also takes the extra bonus the
        /// roll brings (<see cref="ConditionalBonus"/> when a source with a save bonus fires, else 0).
        /// </summary>
        public double Percent(Func<int, int, bool> success) {
            // Sources that fire only with some chance: weigh every combination of them firing or not (bit k of the mask is
            // the k-th such source; past six they're left out).
            var chanceBit = new int[m_Sources.Count];
            int chancy = 0;
            for (int i = 0; i < m_Sources.Count; i++) {
                chanceBit[i] = m_Sources[i].Chance < 1 && chancy < 6 ? chancy++ : -1;
            }
            var conditionPasses = m_ConditionPasses ?? (d => success(d, 0));
            double total = 0;
            for (int first = 1; first <= 20; first++) {
                for (int mask = 0; mask < 1 << chancy; mask++) {
                    double weight = 1;
                    int net = 0;
                    int? set = null;
                    bool bonus = false;
                    for (int i = 0; i < m_Sources.Count; i++) {
                        var s = m_Sources[i];
                        int bit = chanceBit[i];
                        bool fires = bit < 0 ? s.Chance >= 1 : (mask & (1 << bit)) != 0;
                        if (bit >= 0) {
                            weight *= fires ? s.Chance : 1 - s.Chance;
                        }
                        if (!fires || !s.Applies(first, conditionPasses)) {
                            continue;
                        }
                        if (s.Override.HasValue) {
                            set = s.Override;
                        } else {
                            net += s.Amount;
                        }
                        bonus |= s.AddsSaveBonus && !s.Unconditional;
                    }
                    int extra = bonus ? ConditionalBonus : 0;
                    total += weight * PassChance(first, net, set, d => success(d, extra));
                }
            }
            return 100 * total / 20;
        }

        // Mirrors RuleRollDice.OnTrigger / Roll / Reroll / Result for one first die.
        private double PassChance(int first, int net, int? set, Func<int, bool> success) {
            if (set is > 0) {
                return success(set.Value) ? 1 : 0;
            }
            var dist = new double[21];
            dist[first] = 1;
            for (int r = 0; r < Math.Abs(net); r++) {
                var next = new double[21];
                for (int m = 1; m <= 20; m++) {
                    if (dist[m] == 0) {
                        continue;
                    }
                    for (int d = 1; d <= 20; d++) {
                        int v = d == 1 && m_OneIsMax ? 20 : d;
                        next[net > 0 ? Math.Max(m, v) : Math.Min(m, v)] += dist[m] / 20;
                    }
                }
                dist = next;
            }
            // Then the rerolls made once the die has landed (RuleRollDice.Reroll(fact, takeBest)).
            int count = net;
            foreach (var after in m_After) {
                count += after.TakeBest ? 1 : -1;
                var next = new double[21];
                for (int m = 1; m <= 20; m++) {
                    if (dist[m] == 0) {
                        continue;
                    }
                    for (int d = 1; d <= 20; d++) {
                        int v = d == 1 && m_OneIsMax ? 20 : d;
                        next[count < 0 ? Math.Min(m, v) : Math.Max(m, v)] += dist[m] / 20;
                    }
                }
                dist = next;
            }
            double pass = 0;
            for (int m = 1; m <= 20; m++) {
                if (dist[m] > 0 && success(m == 1 && m_OneIsMax ? 20 : m)) {
                    pass += dist[m];
                }
            }
            return pass;
        }
    }

    /// <summary>
    /// What will change <paramref name="roller"/>'s d20 for <paramref name="rule"/>: a stand-in RuleAttackRoll, or a
    /// previewed RuleSavingThrow / RuleSpellResistanceCheck, whose die (<paramref name="die"/>) may already carry rerolls its
    /// handlers added. <paramref name="firstRoll"/> false leaves out sources that remove themselves after one roll (Perfect
    /// Strike's buff), as for the later attacks of a full attack.
    /// </summary>
    public static Roll For(UnitEntityData roller, RulebookEvent rule, bool firstRoll, RuleRollD20 die = null) {
        var sources = new List<Source>();
        var bonuses = new List<SaveBonus>();
        var manager = roller != null ? RulebookEventBus.InitiatorRulebookSubscribers.Get(roller) : null;
        if (manager != null && manager.m_Listeners.TryGetValue(typeof(RuleRollD20), out var list) && list is RulebookSubscribersList<RuleRollD20> typed) {
            foreach (var entry in typed.List.ToArray()) {
                var proxy = entry as ISubscriptionProxy;
                if ((proxy != null ? proxy.GetSubscriber() : entry) is not ModifyD20 modify) {
                    continue;
                }
                try {
                    using (proxy?.RequestEventContext()) {
                        var source = Read(modify, rule);
                        if (source == null || (!firstRoll && source.Consumed)) {
                            continue;
                        }
                        if (rule is RuleSavingThrow && AddSaveBonuses(modify, bonuses, !source.Unconditional)) {
                            source = source with { AddsSaveBonus = true };
                        }
                        sources.Add(source);
                    }
                } catch (Exception e) {
                    Overlay.LogOnce($"Could not read ModifyD20 on {roller.CharacterName}: {e.Message}");
                }
            }
        }
        // Rerolls and overrides the rule's own handlers already put on its die (BuffDescriptorImmunity on saves).
        foreach (var reroll in die?.Rerolls ?? Enumerable.Empty<RuleRollDice.RerollData>()) {
            sources.Add(new Source(reroll.Source?.Name ?? "reroll", reroll.Amount, null, 1, false, false, false, ModifyD20.RollConditionType.None, 0));
        }
        if (die?.ResultOverride is int fixedRoll) {
            sources.Add(new Source("set roll", 0, fixedRoll, 1, false, false, false, ModifyD20.RollConditionType.None, 0));
        }
        // ModifyD20 judges "failed" with the rule's own IsSuccessRoll while the die rolls. A save's StatValue is only set
        // after its roll, so at that moment only the bare die counts against the DC; ask the (never triggered) preview rule.
        Func<int, bool> conditionPasses = rule is RuleSavingThrow save ? d => save.IsSuccessRoll(d) : null;
        return new Roll(sources, roller != null && OneIsMax(roller), bonuses, conditionPasses, AfterRolls(rule));
    }

    /// <summary>
    /// The IWasRoll handlers that reroll once the die has landed, as their WasRoll / CheckReroll decide. Saves against a
    /// caster's spells: Azata Favorable Magic (any ability) and the Socothbenoth aspect (any spell, or only spells with its
    /// descriptors) keep the worse roll. The Azata's own spell resistance checks keep the better one.
    /// </summary>
    private static List<AfterRoll> AfterRolls(RulebookEvent rule) {
        var after = new List<AfterRoll>();
        try {
            if (rule is RuleSavingThrow save && save.Reason?.Caster is { } caster) {
                foreach (var (fact, component) in Components(caster)) {
                    if (component is AzataFavorableMagic && save.Reason.Ability != null) {
                        after.Add(new AfterRoll(fact.Name, TakeBest: false));
                    } else if (component is DemonSocothbenothAspect aspect
                               && (!aspect.UseSpellDescriptor || HasDescriptor(save.Reason.Context, aspect.SpellDescriptor))) {
                        after.Add(new AfterRoll(fact.Name, TakeBest: false));
                    }
                }
            } else if (rule is RuleSpellResistanceCheck && rule.Initiator is { } initiator) {
                foreach (var (fact, component) in Components(initiator)) {
                    if (component is AzataFavorableMagic) {
                        after.Add(new AfterRoll(fact.Name, TakeBest: true));
                    }
                }
            }
        } catch (Exception e) {
            Overlay.LogOnce("Could not read after-roll rerolls: " + e.Message);
        }
        return after;
    }

    private static IEnumerable<(EntityFact Fact, BlueprintComponent Component)> Components(UnitEntityData unit) =>
        unit.Facts.List.Where(f => f.Active).SelectMany(f => f.Blueprint.ComponentsArray.Select(c => (f, c)));

    // Mirrors DemonSocothbenothAspect.CheckReroll: the spell's descriptor components against the aspect's.
    private static bool HasDescriptor(MechanicsContext context, SpellDescriptorWrapper descriptor) =>
        context?.AssociatedBlueprint?.ComponentsArray.OfType<SpellDescriptorComponent>().Any(c => c.Descriptor.HasAnyFlag(descriptor)) == true;

    /// <summary>
    /// Puts the unconditional or the conditional save bonuses on <paramref name="stat"/> as temporary modifiers of
    /// <paramref name="save"/>, as ModifyD20 does when the die is rolled; the save's OnDidTrigger removes them.
    /// </summary>
    public static void ApplySaveBonuses(Roll roll, RuleSavingThrow save, ModifiableValue stat, bool conditional) {
        bool isSave = stat.Type is StatType.SaveFortitude or StatType.SaveReflex or StatType.SaveWill;
        foreach (var bonus in roll.SaveBonuses) {
            if (bonus.Conditional == conditional && (bonus.AnyStat || isSave)) {
                save.AddTemporaryModifier(stat.AddModifier(bonus.Value, bonus.Descriptor));
            }
        }
    }

    // The checks of ModifyD20.OnEventAboutToTrigger that don't depend on the die.
    private static Source Read(ModifyD20 m, RulebookEvent rule) {
        if (!m.CheckRule(rule)) {
            return null;
        }
        if (m.AgainstAlignment && !rule.Initiator.Alignment.ValueRaw.HasComponent(m.Alignment)
            && ((m.TargetAlignment && !rule.GetRuleTarget().Alignment.ValueRaw.HasComponent(m.Alignment))
                || (!m.TargetAlignment && !rule.Initiator.Alignment.ValueRaw.HasComponent(m.Alignment)))) {
            return null;
        }
        int? set = m.Replace ? m.RollResult.Calculate(m.Context) : null;
        double chance = m.WithChance ? Math.Max(0, Math.Min(100, m.Chance.Calculate(m.Fact.MaybeContext))) / 100.0 : 1;
        if (chance <= 0) {
            return null;
        }
        int compare = m.RollCondition != ModifyD20.RollConditionType.None && m.ValueToCompareRoll != null
            ? m.ValueToCompareRoll.Calculate(m.Context) : 0;
        bool successable = rule is ISuccessable;
        return new Source(m.Fact.Name, m.Replace ? 0 : m.TakeBest ? m.RollsAmount : -m.RollsAmount, set, chance, m.DispellOnRerollFinished,
            successable && m.RerollOnlyIfFailed, successable && !m.RerollOnlyIfFailed && m.RerollOnlyIfSuccess,
            m.RollCondition, compare);
    }

    private static bool AddSaveBonuses(ModifyD20 m, List<SaveBonus> bonuses, bool conditional) {
        if (m.AddSavingThrowBonus) {
            bonuses.Add(new SaveBonus(m.Value.Calculate(m.Fact.MaybeContext), m.ModifierDescriptor, AnyStat: false, conditional));
        }
        if (m.AddBonus) {
            bonuses.Add(new SaveBonus(m.Bonus.Calculate(m.Fact.MaybeContext), m.BonusDescriptor, AnyStat: true, conditional));
        }
        return m.AddSavingThrowBonus || m.AddBonus;
    }

    // TricksterKnowledgeWorldD20 (Trickster's Knowledge: World) makes a party member's natural 1 count as a 20.
    private static bool OneIsMax(UnitEntityData roller) {
        var global = RulebookEventBus.GlobalRulebookSubscribers;
        if (global == null || !global.m_Listeners.TryGetValue(typeof(RuleRollD20), out var list) || list is not RulebookSubscribersList<RuleRollD20> typed) {
            return false;
        }
        return typed.List.Any(e => ((e as ISubscriptionProxy)?.GetSubscriber() ?? e) is TricksterKnowledgeWorldD20)
            && Game.Instance.Player.PartyAndPets.Contains(roller);
    }
}
