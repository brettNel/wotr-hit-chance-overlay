using Kingmaker.Blueprints;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Properties;
using Kingmaker.RuleSystem;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Mechanics;
using Kingmaker.UnitLogic.Mechanics.Components;

namespace HitChanceOverlay;

/// <summary>
/// Dice values worked out statistically instead of rolled. The game computes a ContextDiceValue by triggering a real
/// RuleRollDice (ContextValueHelper.CalculateDiceValue), which draws from the game's random generator even for "fixed"
/// values; a preview must never do that. This gives the exact distribution of what that function would return, and a
/// version of MechanicsContext.Recalculate that fills shared values from it (their mean) without rolling.
/// </summary>
internal static class DiceStats {
    // Beyond this many dice the convolution stays exact but gets slow; no blueprint comes close.
    private const int MaxDice = 200;

    /// <summary>
    /// Exact probability of each value ContextValueHelper.CalculateDiceValue(value) returns in this context, after
    /// <paramref name="modifier"/> is applied the way ContextCalculateSharedValue does: (int)(result * modifier).
    /// </summary>
    public static Dictionary<int, double> Distribution(ContextDiceValue value, MechanicsContext context, double modifier = 1) {
        int count = value.DiceCountValue?.Calculate(context) ?? 0;
        int bonus = value.BonusValue?.Calculate(context) ?? 0;
        int sides = value.DiceType.Sides();
        bool realDice = value.DiceType > DiceType.One;
        bool maximize = realDice && context.HasMetamagic(Metamagic.Maximize);
        bool empower = realDice && context.HasMetamagic(Metamagic.Empower);

        // The dice: Maximize takes the top of every die; otherwise each die is Random.Range(1, sides + 1), which is
        // always 1 for zero- or one-sided "dice" (a fixed value).
        var sums = new Dictionary<int, double>();
        int dice = Math.Min(Math.Max(0, count), MaxDice);
        if (maximize) {
            sums[sides * count] = 1;
        } else if (sides <= 1) {
            sums[dice] = 1;
        } else {
            sums[0] = 1;
            for (int d = 0; d < dice; d++) {
                var next = new Dictionary<int, double>();
                foreach (var kv in sums) {
                    for (int face = 1; face <= sides; face++) {
                        next.TryGetValue(kv.Key + face, out double p);
                        next[kv.Key + face] = p + kv.Value / sides;
                    }
                }
                sums = next;
            }
        }

        // Then bonus, Empower (half the total, integer division) and the modifier, as the game applies them.
        var result = new Dictionary<int, double>();
        foreach (var kv in sums) {
            int total = kv.Key + bonus;
            if (empower) {
                total += total / 2;
            }
            int final = (int)(total * modifier);
            result.TryGetValue(final, out double p);
            result[final] = p + kv.Value;
        }
        return result;
    }

    /// <summary>The mean of <see cref="Distribution"/>, rounded: one number for a preview that needs one.</summary>
    public static int Expected(ContextDiceValue value, MechanicsContext context, double modifier = 1) =>
        (int)Math.Round(Distribution(value, context, modifier).Sum(kv => kv.Key * kv.Value));

    /// <summary>
    /// Mirrors MechanicsContext.Recalculate (ability params, ranks, shared values, saved properties), with every shared value
    /// computed by <see cref="Expected"/> instead of rolled. Only for throwaway preview contexts.
    /// </summary>
    public static void Recalculate(MechanicsContext context) {
        if (context.MaybeCaster == null) {
            return;
        }
        context.RecalculateAbilityParams(skipParamsSet: true);
        context.RecalculateRanks();
        var blueprint = context.AssociatedBlueprint;
        // In blueprint order, as RecalculateSharedValues: a later value may use an earlier one.
        foreach (var source in blueprint.GetComponents<ContextCalculateSharedValue>()) {
            context[source.ValueType] = source.Value != null ? Expected(source.Value, context, source.Modifier) : 0;
        }
        foreach (var component in blueprint.ComponentsArray) {
            if (component is PropertyCalculatorComponent { SaveToContext: not PropertyCalculatorComponent.SaveToContextType.No } property) {
                UnitEntityData unit = property.SaveToContext == PropertyCalculatorComponent.SaveToContextType.ForCaster ? context.MaybeCaster : context.MainTarget.Unit;
                if (unit != null) {
                    context[property.Name] = property.GetValue(new PropertyContext(unit, context));
                }
            }
        }
    }
}
