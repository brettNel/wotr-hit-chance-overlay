using Kingmaker.EntitySystem.Entities;
using Kingmaker.RuleSystem;
using Kingmaker.RuleSystem.Rules.Abilities;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.FactLogic;
using Kingmaker.Blueprints.Items.Equipment;
using Kingmaker.Blueprints.Classes.Spells;
using Kingmaker.Utility;

namespace HitChanceOverlay;

/// <summary>
/// The chance a cast doesn't fail on its own (RuleCastSpell): first the spell failure chance from facts (Blink, oracle
/// curses, Dimensional Anchor's forbidden spells, a blinking target), then arcane spell failure from armor and shields.
/// Each is a d100 that fails at or below the chance. Mirrors the handlers' OnEventAboutToTrigger, without rolling.
/// </summary>
internal static class SpellFailureOdds {
    /// <summary>
    /// The chance (0-1) the cast goes off. <paramref name="target"/> is the unit the cast targets (its Blink makes the
    /// caster's spells fail), or null when the odds are for a unit the cast doesn't target.
    /// </summary>
    public static double CastSucceeds(AbilityData ability, AbilityExecutionContext context, UnitEntityData caster, UnitEntityData target, out string note) {
        note = null;
        if (caster.Blueprint.IsCheater) {
            return 1;
        }
        bool spell = ability.Blueprint.IsSpell && ability.StickyTouch == null;
        int failure = 0;
        string source = null;
        void Raise(int chance, Kingmaker.EntitySystem.EntityFact fact) {
            if (chance > failure) {
                failure = chance;
                source = fact.Blueprint.name;
            }
        }
        foreach (var (fact, component) in SkillCheckOdds.Components(caster)) {
            try {
                switch (component) {
                    case AddSpellFailureChance c when spell && ability.SourceItemUsableBlueprint?.Type != UsableItemType.Potion:
                        Raise(c.Chance, fact);
                        break;
                    case AddCasterSpellFailureChance c when spell:
                        using (fact.MaybeContext?.GetDataScope(caster)) {
                            if (c.Conditions.Check()) {
                                Raise(c.Chance, fact);
                            }
                        }
                        break;
                    case AddSpellTypeFailureChance c when spell && ability.Spellbook is { } book
                                                         && (c.Arcane && book.Blueprint.IsArcane
                                                             || c.Divine && !book.Blueprint.IsArcane && !book.Blueprint.IsAlchemist
                                                             || c.Alchemist && book.Blueprint.IsAlchemist):
                        Raise(c.Chance, fact);
                        break;
                    case ForbidSpecificSpellsCast c when c.UseSpellDescriptor && ability.SpellDescriptor.HasAnyFlag(c.SpellDescriptor)
                                                       || c.m_Spells.Length > 0 && c.Spells.Contains(ability.Blueprint):
                        Raise(100, fact);
                        break;
                }
            } catch (Exception e) {
                Overlay.LogOnce($"Spell failure preview failed for {fact.Blueprint.name}: {e.Message}");
            }
        }
        if (target != null && spell) {
            foreach (var (fact, component) in SkillCheckOdds.Components(target)) {
                if (component is not AddAttackerSpellFailureChance c) {
                    continue;
                }
                try {
                    using (fact.MaybeContext?.GetDataScope(caster)) {
                        if (c.Conditions.Check()) {
                            Raise(c.UseContextInstead ? c.ContextValue.Calculate(context) : c.Chance, fact);
                        }
                    }
                } catch (Exception e) {
                    Overlay.LogOnce($"Spell failure preview failed for {fact.Blueprint.name}: {e.Message}");
                }
            }
        }
        double succeeds = 1 - Math.Min(failure, 100) / 100.0;
        if (failure > 0) {
            note = $"{Math.Min(failure, 100)}% spell failure ({source})";
        }

        if (succeeds > 0 && ability.IsAffectedByArcaneSpellFailure) {
            int arcane = Rulebook.Trigger(new RuleCalculateArcaneSpellFailureChance(caster)).Result;
            if (arcane > 0) {
                succeeds *= 1 - Math.Min(arcane, 100) / 100.0;
                string what = $"{arcane}% arcane spell failure";
                note = note == null ? what : note + "; " + what;
            }
        }
        return succeeds;
    }
}
