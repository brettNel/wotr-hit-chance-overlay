using Kingmaker.Blueprints;
using Kingmaker.Blueprints.Classes.Spells;
using Kingmaker.Blueprints.Items.Weapons;
using Kingmaker.Blueprints.Root;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Stats;
using Kingmaker.Enums;
using Kingmaker.Items;
using Kingmaker.Items.Slots;
using Kingmaker.UnitLogic.Commands;
using Kingmaker;
using TurnBased.Controllers;
using Kingmaker.RuleSystem;
using Kingmaker.RuleSystem.Rules;
using Kingmaker.Settings;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.UnitLogic.Abilities.Components.Base;
using Kingmaker.UnitLogic.Mechanics.Actions;
using Kingmaker.UnitLogic.Mechanics;
using Kingmaker.UnitLogic.Parts;
using Kingmaker.Utility;

namespace HitChanceOverlay;

internal enum Tone { Normal, Good, Okay, Bad, Immune, Dim }

internal readonly record struct Line(string Text, Tone Tone = Tone.Normal);

internal sealed class Prediction {
    public string Title;
    /// <summary>The one thing the overlay shows: a hit percentage, "IMMUNE" or "HEAL".</summary>
    public Line Headline;
    /// <summary>The breakdown behind the headline. Not drawn; written to the log for checking against the combat log.</summary>
    public readonly List<Line> Lines = new();
    public void SetPercent(int percent) => Headline = new Line($"{percent}%", OddsCalculator.ToneFor(percent));
    public void Add(string text, Tone tone = Tone.Normal) => Lines.Add(new Line(text, tone));
}

/// <summary>
/// Computes odds using the game's own calculation rules (RuleCalculateAttackBonus, RuleCalculateAC, ...).
/// We deliberately never trigger the "rolling" rules (RuleAttackRoll, RuleSavingThrow, RuleSpellResistanceCheck):
/// those roll dice, write to the combat log, and fire events other features react to. Instead we replicate their
/// success test (see RuleAttackRoll.IsSuccessRoll / RuleSavingThrow.IsSuccessRoll) over all 20 die faces.
/// </summary>
internal static class OddsCalculator {
    private static readonly Dictionary<BlueprintItemWeapon, ItemEntityWeapon> s_WeaponCache = new();

    // Every preview runs under a root rule (see RuleScope): handlers that attach temporary modifiers to "the current
    // attack" must have one, or the modifiers would stay on the unit.
    public static Prediction ForWeapon(UnitEntityData attacker, UnitEntityData target) {
        using (RuleScope.Root(attacker)) {
            return ForWeaponCore(attacker, target);
        }
    }

    private static Prediction ForWeaponCore(UnitEntityData attacker, UnitEntityData target) {
        var weapon = attacker.Body.PrimaryHand.MaybeWeapon ?? attacker.Body.EmptyHandWeapon;
        if (weapon == null) {
            return null;
        }
        var p = new Prediction { Title = $"{attacker.CharacterName}, {weapon.Name} vs {target.CharacterName}" };
        var first = CalculateAttack(attacker, target, weapon, 0, weaponAttack: true);
        AddAttackLines(p, first, "to hit");
        if (first.DamageImmune) {
            p.Headline = new Line("IMMUNE", Tone.Immune);
            p.Add("Immune to weapon damage", Tone.Dim);
            return p;
        }
        p.SetPercent(first.FinalPercent);
        if (Main.Settings?.FullAttack == true) {
            List<int> all = null;
            try {
                all = FullAttackPercents(attacker, target);
            } catch (Exception e) {
                Overlay.LogOnce("Full attack preview failed: " + e);
            }
            if (all != null) {
                p.Headline = new Line(GroupPercents(all), ToneFor(all[0]));
                p.Add("Full attack: " + string.Join(" / ", all.Select(x => x + "%")), Tone.Dim);
            }
        }
        return p;
    }

    /// <summary>
    /// The hit chance of every attack in a full attack, in the game's order (UnitAttack.EnumerateFullAttack: iteratives,
    /// haste, off hand, natural limbs, ...), or null when this attack wouldn't be a full attack (see CanFullAttack) or has
    /// only one attack.
    /// </summary>
    internal static List<int> FullAttackPercents(UnitEntityData attacker, UnitEntityData target) {
        if (!CanFullAttack(attacker, target)) {
            return null;
        }
        var attacks = UnitAttack.EnumerateFullAttack(attacker).ToList();
        if (attacks.Count <= 1) {
            return null;
        }
        var result = new List<int>();
        for (int i = 0; i < attacks.Count; i++) {
            var weapon = attacks[i].Hand.MaybeWeapon;
            if (weapon == null) {
                return null;
            }
            var odds = CalculateAttack(attacker, target, weapon, attacks[i].AttackBonusPenalty, weaponAttack: true, firstAttack: i == 0,
                fullAttack: new FullAttackSlot(i, attacks.Count, attacks[i].Hand));
            result.Add(odds.FinalPercent);
        }
        return result;
    }

    // Mirrors UnitAttack.InitAttacks / IsFullAttackRestricted and TurnController's attack mode: no full attack when
    // staggered, after a move action, in single-attack mode, or (melee) when the target is out of reach, since walking up
    // turns it into a single attack.
    private static bool CanFullAttack(UnitEntityData attacker, UnitEntityData target) {
        if (attacker.Descriptor.State.HasCondition(UnitCondition.Staggered) || attacker.CombatState.IsFullAttackRestrictedBecauseOfMoveAction) {
            return false;
        }
        if (CombatController.IsInTurnBasedCombat() && attacker.IsInCombat) {
            if (attacker.IsMoveActionRestricted()) {
                return false;
            }
            var turn = Game.Instance.TurnBasedCombatController?.CurrentTurn;
            if (turn != null && !turn.GetEnabledFullAttack(attacker)) {
                return false;
            }
        }
        var weapon = attacker.GetFirstWeapon();
        if (weapon != null && weapon.Blueprint.IsMelee
            && attacker.DistanceTo(target) > UnitAttack.GetApproachRadius(weapon, attacker, target)) {
            return false;
        }
        return true;
    }

    // 95, 95, 75, 50, 25 -> "95%×2 · 75%×1" / "50%×1 · 25%×1": two groups per line, so a long full attack (9 attacks
    // with haste and two weapons) stacks up instead of spreading across the screen.
    internal static string GroupPercents(List<int> percents) {
        var parts = new List<string>();
        for (int i = 0; i < percents.Count;) {
            int j = i;
            while (j < percents.Count && percents[j] == percents[i]) {
                j++;
            }
            parts.Add($"{percents[i]}%×{j - i}");
            i = j;
        }
        var text = new System.Text.StringBuilder();
        for (int k = 0; k < parts.Count; k++) {
            text.Append(k == 0 ? "" : k % 2 == 0 ? "\n" : " · ").Append(parts[k]);
        }
        return text.ToString();
    }

    /// <summary>
    /// How many attack-roll projectiles the ability fires at its one target, as AbilityDeliverProjectile.Deliver counts them:
    /// the rank it names (Scorching Ray: 1 to 3 by caster level) or its projectile list, at most the list's length.
    /// </summary>
    private static int RayCount(BlueprintAbility deliverBlueprint, MechanicsContext context) {
        var deliver = deliverBlueprint.GetComponent<AbilityDeliverProjectile>();
        if (deliver == null || !deliver.NeedAttackRoll || deliver.Type != AbilityProjectileType.Simple) {
            return 1;
        }
        int listed = deliver.Projectiles.Length;
        int count = deliver.UseMaxProjectilesCount ? context[deliver.MaxProjectilesCountRank] : listed;
        return Math.Max(1, Math.Min(count, listed));
    }

    /// <summary>One attack of a full attack, as UnitAttack sets it on its RuleAttackWithWeapon.</summary>
    internal sealed record FullAttackSlot(int Number, int Count, WeaponSlot Hand);

    /// <param name="inArea">The target is caught in the ability's area (not clicked), so it needn't be a valid target itself.</param>
    public static Prediction ForAbility(AbilityData ability, UnitEntityData target, bool inArea = false) {
        using (RuleScope.Root(ability.Caster?.Unit ?? target)) {
            return ForAbilityCore(ability, target, inArea);
        }
    }

    private static Prediction ForAbilityCore(AbilityData ability, UnitEntityData target, bool inArea) {
        var caster = ability.Caster?.Unit;
        if (caster == null) {
            return null;
        }
        // GetDeliverBlueprint resolves Magus "magic hack" combos; sticky-touch spells (Shocking Grasp etc.)
        // keep their real payload on a separate "delivery" ability.
        var blueprint = ability.GetDeliverBlueprint();
        var payload = blueprint.GetComponent<AbilityEffectStickyTouch>()?.TouchDeliveryAbility ?? blueprint;
        var p = new Prediction { Title = $"{caster.CharacterName}, {ability.Name} vs {target.CharacterName}" };

        if (!inArea && !ability.CanTarget(new TargetWrapper(target))) {
            return null;
        }

        var abilityParams = ability.CalculateParams();
        var context = ability.CreateExecutionContext(new TargetWrapper(target), abilityParams);
        ReplaceElementalDescriptor(context, caster);
        try {
            // Mirrors AbilityExecutionProcess.PrepareCast: ranks and shared values (e.g. Sleep's "4 HD") are filled in
            // before the spell's actions and conditions run, without rolling the dice. Only touches this throwaway context.
            DiceStats.Recalculate(context);
        } catch (Exception e) {
            Overlay.LogOnce($"Context recalculation failed for {payload.name}: {e.Message}");
        }
        // A dice-rolled HD pool (Hypnotism: 2d4 HD): analyse with the largest pool, and multiply in the exact chance the roll
        // covers this creature below, instead of whatever Recalculate happened to roll.
        HitDicePool hdPool = null;
        try {
            hdPool = HitDicePool.Find(blueprint, payload, context);
            if (hdPool != null) {
                context[hdPool.Type] = hdPool.Max;
            }
        } catch (Exception e) {
            Overlay.LogOnce($"HD pool preview failed for {payload.name}: {e.Message}");
        }

        // Mirrors AbilityExecutionProcess.DoApplyEffect + RuleSpellResistanceCheck: spell immunity (descriptors, golems, a
        // swarm's immunity to single-target spells) is only checked when the ability applies an effect to the target, and a
        // sticky-touch spell is checked as its touch delivery. Custom abilities (Charge, ...) never go through it.
        var spellResistancePart = target.Get<UnitPartSpellResistance>();
        bool checksImmunity = payload.GetComponent<AbilityApplyEffect>() != null;
        bool immune = false;
        if (spellResistancePart != null && checksImmunity) {
            immune = IsSpellImmune(spellResistancePart, context, payload, blueprint);
        }
        if (immune) {
            p.Headline = new Line("IMMUNE", Tone.Immune);
            return p;
        }

        var attackWeapon = GetAbilityAttackWeapon(payload);
        EffectSummary effects = null;
        try {
            effects = EffectAnalyzer.Analyze(context, payload, target, attackWeapon != null ? GetWeaponEntity(attackWeapon) : null);
        } catch (Exception e) {
            Overlay.LogOnce($"Effect analysis failed for {payload.name}: {e}");
        }
        if (effects != null) {
            bool hostile = caster.IsEnemy(target);
            if (effects.Heals && !effects.AnyHarm) {
                // Red when it would heal an enemy, green when healing a friend.
                p.Headline = new Line("HEAL", hostile ? Tone.Immune : Tone.Good);
                return p;
            }
            if (effects.ImmuneDamage.Count > 0 || effects.ImmuneBuffs.Count > 0) {
                string immuneTo = string.Join(", ", effects.ImmuneDamage.Concat(effects.ImmuneBuffs.Distinct()));
                // Every effect the spell has would be shrugged off, so hitting doesn't matter.
                if (!effects.AnyHarm && !effects.Heals) {
                    p.Headline = new Line("IMMUNE", Tone.Immune);
                    p.Add($"Immune to {immuneTo}", Tone.Dim);
                    return p;
                }
                p.Add($"Immune to {immuneTo}", Tone.Bad);
            }
            // The spell's own conditions say nothing happens to this target (Sleep on a creature above its HD limit).
            if (effects.DoesNothing && !effects.DependsOnUnknownCondition) {
                p.Headline = new Line("IMMUNE", Tone.Immune);
                p.Add("No effect on this target", Tone.Dim);
                return p;
            }
            if (effects.DependsOnUnknownCondition) {
                p.Add("   (some effects depend on conditions we couldn't check)", Tone.Dim);
            }
        }

        var chances = new List<int>();
        int? hitChance = null;
        // For the optional "lands · saves" display: the chance the spell lands at all (hit, beat spell resistance, a rolled HD
        // pool covers the target; SR stops the damage too) and each saving throw's own chance (ST: the target fails it, or for
        // a must-pass save passes it).
        double landsChance = 1.0;
        var checks = new List<string>();

        // 0. Use Magic Device: a scroll, wand or other item the caster can only use with it (RuleCastSpell): DC 20, or
        // 20 + the spell level for a scroll; a failed check and the cast fails.
        int? umdDc = null;
        try {
            umdDc = ability.UseMagicDeviceDC;
        } catch (Exception e) {
            Overlay.LogOnce($"Use Magic Device DC failed for {payload.name}: {e.Message}");
        }
        if (umdDc is int itemDc && !caster.Blueprint.IsCheater) {
            try {
                var itemType = ability.SourceItemUsableBlueprint?.Type;
                var check = SkillCheckOdds.Calculate(caster, StatType.SkillUseMagicDevice, itemDc, context, setup: r => r.UseMagicDeviceType = itemType);
                // Without a rank in it the cast just fails, with no check (RuleCastSpell: HasUMDSkill).
                bool trained = caster.Descriptor.HasUMDSkill;
                int chance = trained ? (int)Math.Round(check.Percent()) : 0;
                p.Add($"{chance}% Use Magic Device succeeds", ToneFor(chance));
                p.Add("   " + (trained ? check.Describe() : "no Use Magic Device ranks"), Tone.Dim);
                chances.Add(chance);
                landsChance *= chance / 100.0;
            } catch (Exception e) {
                Overlay.LogOnce($"Use Magic Device preview failed for {payload.name}: {e}");
            }
        }

        // 0. Counterspell: an enemy nearby with it (the DLC6 Llamolaek) can make the cast fail with a skill check.
        double notCountered = CounterspellOdds.NotCountered(context, caster, out string counterNote);
        if (counterNote != null) {
            int chance = (int)Math.Round(notCountered * 100);
            p.Add($"{chance}% not counterspelled", ToneFor(chance));
            p.Add("   " + counterNote, Tone.Dim);
            chances.Add(chance);
            landsChance *= notCountered;
        }

        // 0. Spell failure: Blink, curses, forbidden spells, and arcane spell failure from armor (RuleCastSpell, d100 each).
        try {
            double castSucceeds = SpellFailureOdds.CastSucceeds(ability, context, caster, inArea ? null : target, out string failureNote);
            if (failureNote != null) {
                int chance = (int)Math.Round(castSucceeds * 100);
                p.Add($"{chance}% cast doesn't fail", ToneFor(chance));
                p.Add("   " + failureNote, Tone.Dim);
                chances.Add(chance);
                landsChance *= castSucceeds;
            }
        } catch (Exception e) {
            Overlay.LogOnce($"Spell failure preview failed for {payload.name}: {e}");
        }

        // 1. Attack roll (touch / ray / attack-roll projectile)
        if (attackWeapon != null) {
            var approach = PendingToggles.SpellApproach(ability, target);
            var attack = CalculateAttack(caster, target, GetWeaponEntity(attackWeapon), 0, weaponAttack: false, approach.AttackBonus, approach.Names, spellContext: context);
            AddAttackLines(p, attack, attackWeapon.AttackType.IsTouch() ? "to hit (touch)" : "to hit");
            chances.Add(attack.FinalPercent);
            hitChance = attack.FinalPercent;
        } else {
            // 1b. Abilities that are a weapon attack (Charge, Vital Strike, Cleave, ...): the chance that attack hits.
            WeaponAbilities.Plan? plan = null;
            try {
                plan = WeaponAbilities.Detect(payload, caster, effects);
            } catch (Exception e) {
                Overlay.LogOnce($"Weapon ability detection failed for {payload.name}: {e}");
            }
            if (plan == null && (payload.GetComponent<AbilityCustomCharge>() != null || payload.GetComponent<AbilityDemonCharge>() != null)) {
                // AbilityCustomCharge.Deliver does nothing without a melee weapon (e.g. a bow in hand): nothing to show.
                return null;
            }
            if (plan is { } weaponPlan) {
                int chargeBonus = 0;
                if (weaponPlan.Charge) {
                    try {
                        chargeBonus = WeaponAbilities.ChargeBonus(ability, caster, target, weaponPlan.Weapon);
                    } catch (Exception e) {
                        Overlay.LogOnce("Charge bonus preview failed: " + e);
                    }
                }
                var attack = CalculateAttack(caster, target, weaponPlan.Weapon, weaponPlan.Penalty, weaponAttack: true,
                    chargeBonus, chargeBonus != 0 ? $"Charge {FormatBonus(chargeBonus)}" : null, charge: weaponPlan.Charge);
                AddAttackLines(p, attack, $"to hit ({weaponPlan.Weapon.Name})");
                if (attack.DamageImmune) {
                    // The weapon hit does nothing; IMMUNE unless the ability also does something else to the target.
                    if (effects == null || (!effects.HarmBesidesWeaponAttack && effects.ImmuneDamage.Count == 0 && effects.ImmuneBuffs.Count == 0)) {
                        p.Headline = new Line("IMMUNE", Tone.Immune);
                        p.Add("Immune to weapon damage", Tone.Dim);
                        return p;
                    }
                    p.Add("Immune to weapon damage", Tone.Bad);
                }
                chances.Add(attack.FinalPercent);
                hitChance = attack.FinalPercent;
            }
        }

        // 1c. Combat maneuvers (Trip, Disarm, Bull Rush, Dirty Trick, Sunder Armor): d20 + CMB against CMD.
        if (effects?.Maneuvers.Count > 0) {
            var results = new List<(string Name, ManeuverOdds.Result Odds)>();
            foreach (var maneuver in effects.Maneuvers) {
                try {
                    results.Add((ManeuverOdds.Name(maneuver.Type), ManeuverOdds.Calculate(maneuver, context, caster, target)));
                } catch (Exception e) {
                    Overlay.LogOnce($"Maneuver preview failed for {payload.name}: {e}");
                }
            }
            // Every maneuver would change nothing, and there's no damage or weapon attack besides: nothing happens.
            bool otherHarm = effects.OtherDamage || effects.EnergyDamage.Count > 0 || effects.Kills || effects.MeleeWeaponAttack || effects.RangedWeaponAttack;
            if (results.Count > 0 && results.All(r => r.Odds.ImmuneReason != null) && !otherHarm) {
                p.Headline = new Line("IMMUNE", Tone.Immune);
                foreach (var (name, odds) in results) {
                    p.Add($"{name}: {odds.ImmuneReason}", Tone.Dim);
                }
                return p;
            }
            foreach (var (name, odds) in results) {
                if (odds.ImmuneReason != null) {
                    p.Add($"{name}: {odds.ImmuneReason}", Tone.Bad);
                    continue;
                }
                int chance = (int)Math.Round(odds.Percent);
                p.Add($"{chance}% {name} succeeds", ToneFor(chance));
                p.Add($"   {odds.Check} {FormatBonus(odds.Cmb)} vs {(odds.Check == "CMB" ? "CMD" : "DC")} {odds.Cmd}{D20Suffix(odds.D20)}{(odds.Note != null ? ", " + odds.Note : "")}", Tone.Dim);
                chances.Add(chance);
            }
        }

        // 1d. Skill checks the effect depends on (Demoralize's Intimidate, Feint, a check that gives the caster the buff the
        // effect needs): each must go the right way.
        foreach (var gate in effects?.SkillGates ?? new List<SkillGate>()) {
            try {
                var check = SkillCheckOdds.Calculate(gate.Roller, gate.Stat, gate.Dc, context, gate.ExtraBonus);
                double pass = check.Percent();
                int chance = (int)Math.Round(gate.OnSuccess ? pass : 100 - pass);
                p.Add($"{chance}% {gate.Label}", ToneFor(chance));
                p.Add("   " + check.Describe(), Tone.Dim);
                chances.Add(chance);
            } catch (Exception e) {
                Overlay.LogOnce($"Skill check preview failed for {payload.name}: {e}");
            }
        }

        // 2. Spell resistance
        if (UsesSpellResistance(payload, caster, target) && spellResistancePart != null) {
            int sr = GetSpellResistance(spellResistancePart, context, payload, caster);
            if (sr > 0) {
                var penetration = RulePreview.SpellPenetration(context, target);
                // Mirrors RuleSpellResistanceCheck.IsSpellResisted: resisted when SR > penetration + d20 (no auto 1/20).
                Func<int, bool> beatsSR = d => penetration.Penetration + d >= sr;
                int chance = penetration.D20 != null ? (int)Math.Round(penetration.D20.Percent(beatsSR)) : D20Percent(beatsSR);
                p.Add($"{chance}% to beat SR", ToneFor(chance));
                string note = penetration.Precise ? "" : " (spell penetration feats not included)";
                p.Add($"   {FormatBonus(penetration.Penetration)} vs SR {sr}{D20Suffix(penetration.D20)}{note}", Tone.Dim);
                chances.Add(chance);
                landsChance *= chance / 100.0;
            }
        }

        // 3. Saving throw
        var saveType = payload.GetComponent<AbilityEffectRunAction>()?.SavingThrowType ?? SavingThrowType.Unknown;
        if (saveType == SavingThrowType.Unknown && effects != null) {
            saveType = effects.NestedSave;
        }
        if (saveType != SavingThrowType.Unknown && abilityParams.DC > 0) {
            var save = RulePreview.SavingThrow(context, target, saveType, abilityParams.DC);
            int passPercent = PassPercent(save, context, target, saveType, abilityParams.DC);
            int failPercent = 100 - passPercent;
            p.Add($"{failPercent}% to fail {saveType} save", ToneFor(failPercent));
            string note = save.Precise ? "" : " (situational bonuses not included)";
            p.Add($"   DC {save.DC} vs {saveType} {FormatBonus(save.Bonus)}{D20Suffix(save.D20)}{PersistentSuffix(save, context)}{note}", Tone.Dim);
            chances.Add(failPercent);
            checks.Add($"ST{failPercent}%");

            // More saves the full effect needs: further independent saves for other effects (Sickening Entanglement: Reflex,
            // then Fortitude for sickened), and saves only made after failing this one (Phantasmal Killer, Weird: then
            // Fortitude or die). Skipped when a branch we couldn't evaluate might hold them. DC as ContextActionSavingThrow.RunAction.
            var more = new List<ContextActionSavingThrow>();
            if (effects != null && !effects.DependsOnUnknownCondition) {
                bool mainIsNested = payload.GetComponent<AbilityEffectRunAction>()?.SavingThrowType is null or SavingThrowType.Unknown;
                more.AddRange(effects.IndependentSaves.Skip(mainIsNested ? 1 : 0));
            }
            more.AddRange(effects?.FollowUpSaves ?? new List<ContextActionSavingThrow>());
            foreach (var followUp in more) {
                int dc = followUp.UseDCFromContextSavingThrow ? save.DC
                    : followUp.HasCustomDC ? followUp.CustomDC.Calculate(context) : abilityParams.DC;
                var next = RulePreview.SavingThrow(context, target, followUp.Type, dc, firstRoll: false);
                int nextPass = PassPercent(next, context, target, followUp.Type, dc);
                int nextFail = 100 - nextPass;
                bool isFollowUp = effects.FollowUpSaves.Contains(followUp);
                if (effects.MustPassSaves.Contains(followUp)) {
                    // Failing would kill, but this target can't die: the effect it suffers comes from passing.
                    p.Add($"{nextPass}% to pass {followUp.Type} save (failing would kill, but it can't die)", ToneFor(nextPass));
                    p.Add($"   DC {next.DC} vs {followUp.Type} {FormatBonus(next.Bonus)}{PersistentSuffix(next, context)}", Tone.Dim);
                    chances.Add(nextPass);
                    checks.Add($"ST{nextPass}%");
                    continue;
                }
                p.Add($"{nextFail}% to fail {followUp.Type} save ({(isFollowUp ? "after failing the first" : "another effect")})", ToneFor(nextFail));
                p.Add($"   DC {next.DC} vs {followUp.Type} {FormatBonus(next.Bonus)}{PersistentSuffix(next, context)}", Tone.Dim);
                chances.Add(nextFail);
                checks.Add($"ST{nextFail}%");
            }
        }

        if (hdPool != null) {
            int cover = (int)Math.Round(hdPool.CoverChance(target) * 100);
            p.Add($"{cover}% the {hdPool.Dice} HD pool covers it", ToneFor(cover));
            p.Add($"   {target.Descriptor.Progression.CharacterLevel} HD vs the pool rolled for the cast", Tone.Dim);
            chances.Add(cover);
            landsChance *= cover / 100.0;
        }

        if (effects?.AreaEffect == true) {
            p.Add("   area effect: odds for one exposure (entering it, or one round inside)", Tone.Dim);
        }

        // Chance that every step goes our way (hit, beat SR, target fails save). No roll at all = 100%.
        int overall = (int)Math.Round(chances.Aggregate(1.0, (acc, c) => acc * c / 100.0) * 100);
        p.SetPercent(overall);
        // Optional: an attack roll followed by saves (Snowball: hit, then Fortitude or staggered) shows the chance it lands
        // (what the damage needs: hit, and beat SR if any) and each save's own chance, e.g. "95% · ST20%".
        // Several rays at this one target (Scorching Ray: up to 3), each with its own attack roll: with the multiple-attacks
        // option the count is shown like a full attack's, e.g. "90%×3".
        int rays = Main.Settings?.FullAttack == true && hitChance != null ? RayCount(blueprint, context) : 1;
        string count = rays > 1 ? $"×{rays}" : "";
        if (Main.Settings?.HitAndEffect == true && hitChance is int hit && checks.Count > 0) {
            int lands = (int)Math.Round(hit * landsChance);
            p.Headline = new Line($"{lands}%{count} · " + string.Join(" · ", checks), ToneFor(lands));
        } else if (rays > 1) {
            p.Headline = new Line($"{overall}%{count}", ToneFor(overall));
        }
        if (rays > 1) {
            p.Add($"{rays} rays, each with its own attack roll", Tone.Dim);
        }
        return p;
    }

    // ---------- attack rolls ----------

    internal readonly record struct AttackOdds(int AttackBonus, int TargetAC, double RollPercent, double MissPercent, int MirrorImages, bool AutoHit, bool TouchAC, string PendingToggles = null, bool DamageImmune = false, string MissNote = null, string D20Note = null) {
        // Concealment / miss chance is rolled first, then the d20; a hit then strikes the real target with chance 1/(images+1).
        public int FinalPercent => AutoHit ? 100 : (int)Math.Round(RollPercent * (100 - MissPercent) / 100.0 / (MirrorImages + 1));
    }

    private static AttackOdds CalculateAttack(UnitEntityData attacker, UnitEntityData target, ItemEntityWeapon weapon, int penalty, bool weaponAttack,
        int extraBonus = 0, string extraNote = null, bool firstAttack = true, bool charge = false, MechanicsContext spellContext = null,
        FullAttackSlot fullAttack = null) {
        // If walking up to the target will make it flanked, run the calculations with the game seeing that state, so the
        // flanking bonus and every flanking-dependent feature (Outflank, Back to Back, ...) apply as they will in the attack.
        HashSet<UnitEntityData> engagersOnArrival = null;
        try {
            engagersOnArrival = FlankingPredictor.PredictEngagers(attacker, target, weapon);
        } catch (Exception e) {
            Overlay.LogOnce("Flanking prediction failed: " + e);
        }
        bool flankedOnArrival = engagersOnArrival != null;
        int ac;
        AttackType attackType;
        RuleCalculateAttackBonus attackBonus;
        bool damageImmune = false;
        bool autoMiss;
        var preAttack = new PreAttackBuffs.Lookahead();
        var miss = default(MissChancePreview.Result);
        D20Rerolls.Roll d20 = null;
        using (flankedOnArrival ? FlankingPredictor.Simulate(target, engagersOnArrival) : null) {
            // Weapon attacks: hand the weapon calculation a stand-in for the attack (never triggered), as RuleAttackWithWeapon
            // does. Enchantments that depend on the target (Bane, "+2 vs evil outsiders", ModifyWeaponStatsConditional) only
            // apply when RuleCalculateWeaponStats.AttackWithWeapon tells them who is being attacked.
            var attackWithWeapon = weaponAttack
                ? new RuleAttackWithWeapon(attacker, target, weapon, penalty) { IsFirstAttack = firstAttack, IsCharge = charge }
                : null;
            if (attackWithWeapon != null && fullAttack != null) {
                // As UnitAttack does: two-weapon fighting penalties, "first attack" and per-attack effects read these.
                attackWithWeapon.IsFullAttack = true;
                attackWithWeapon.AttackNumber = fullAttack.Number;
                attackWithWeapon.AttacksCount = fullAttack.Count;
                attackWithWeapon.WeaponSlot = fullAttack.Hand;
            }
            // In the game these rules inherit the attack's reason, which names the weapon (or the spell's context). Handlers
            // read it: brilliant energy only ignores armor when Reason.Item is its weapon.
            RuleReason reason = attackWithWeapon != null ? attackWithWeapon : spellContext;
            // Buffs the attack itself will apply first (Black Blade energy, Furious Focus, Shatter Defenses, ...).
            if (attackWithWeapon != null) {
                try {
                    preAttack = PreAttackBuffs.For(attacker, attackWithWeapon);
                } catch (Exception e) {
                    Overlay.LogOnce("Before-attack buff preview failed: " + e);
                }
            }
            var weaponStats = attackWithWeapon?.WeaponStats ?? new RuleCalculateWeaponStats(attacker, weapon);
            // Mirrors RuleAttackRoll.OnTrigger step by step, with the attack roll's armed effects in place.
            var attackRoll = new RuleAttackRoll(attacker, target, weaponStats, penalty);
            // The stand-ins are the parents of the calculations, as in a real attack (RuleAttackWithWeapon > RuleAttackRoll >
            // RuleCalculateAC / RuleCalculateAttackBonus); on exit their temporary modifiers are removed.
            using (RuleScope.StandIn(attackWithWeapon))
            using (RuleScope.StandIn(attackRoll))
            using (ArmedAttackBonuses.Arm(attacker, target, attackWithWeapon, attackRoll)) {
                attackType = attackRoll.AttackType;
                // Attacking yourself, or touching a non-hostile, always hits.
                bool confused = target.Descriptor.State.HasCondition(UnitCondition.Confusion);
                bool friendly = !target.IsEnemy(attacker) && !target.Faction.Neutral && !confused;
                if (attacker == target || (attackType.IsTouch() && friendly) || attackRoll.AutoHit) {
                    return new AttackOdds(0, 0, 100, 0, 0, true, attackType.IsTouch());
                }
                autoMiss = attackRoll.AutoMiss;
                try {
                    miss = MissChancePreview.Calculate(attacker, target, attackRoll, weapon, weaponAttack, preAttack);
                } catch (Exception e) {
                    Overlay.LogOnce("Miss chance preview failed: " + e);
                }
                bool flatFooted = attackRoll.ForceFlatFooted || PreAttackBuffs.TargetFlatFooted(preAttack, target);
                ac = Rulebook.Trigger(new RuleCalculateAC(attacker, target, attackType) { Reason = reason, ForceFlatFooted = flatFooted }).Result
                    - PreAttackBuffs.RemovedAC(preAttack, target);
                var attackBonusRule = new RuleCalculateAttackBonus(attacker, target, weaponStats, penalty) { TargetIsFlanked = flankedOnArrival, Reason = reason };
                attackBonusRule.CopyModifiersFrom(attackRoll);
                attackBonus = Rulebook.Trigger(attackBonusRule);
                try {
                    d20 = D20Rerolls.For(attacker, attackRoll, firstAttack);
                } catch (Exception e) {
                    Overlay.LogOnce("d20 reroll preview failed: " + e);
                }
            }
            if (attackWithWeapon != null) {
                // The weapon stats are calculated now, so build the hit's damage the way the attack will (CreateRuleDealDamage
                // only constructs rules) and check whether the target would take any of it.
                try {
                    var dealDamage = attackWithWeapon.CreateRuleDealDamage(enablePrecisionAndCritical: false);
                    // The damage is for a hit: "on hit" extra dice (AdditionalDiceOnAttack) check the attack roll. Only this
                    // throwaway stand-in roll is marked.
                    dealDamage.AttackRoll?.SetFake(AttackResult.Hit);
                    damageImmune = RulePreview.DamageImmunity(dealDamage, null, PreAttackBuffs.DamageTypes(preAttack, attacker),
                        PreAttackBuffs.ExtraDice(preAttack, attacker, attackWithWeapon));
                } catch (Exception e) {
                    Overlay.LogOnce("Weapon damage immunity preview failed: " + e);
                }
            }
        }
        int ab = attackBonus.Result;

        // Toggles like Fight Defensively only apply their buff once a weapon attack starts; add what they will add.
        var pending = weaponAttack ? PendingToggles.AttackBonus(attacker, target, weapon, preAttack) : default;
        if (extraBonus != 0) {
            pending = new PendingToggles.Pending(pending.AttackBonus + extraBonus, pending.Names == null ? extraNote : pending.Names + ", " + extraNote);
        }
        if (pending.AttackBonus != 0) {
            // Mirrors the end of RuleCalculateAttackBonus.OnTrigger: on easier difficulties a party member's attack bonus
            // can't drop below BAB - penalty - 2 (added as a Difficulty modifier). Redo that floor with the toggle included.
            int floor = attackBonus.AllBonuses.Where(m => m.Descriptor == ModifierDescriptor.Difficulty).Sum(m => m.Value);
            ab = ab - floor + pending.AttackBonus;
            if (attacker.IsPlayerFaction && (bool)SettingsRoot.Difficulty.DeadCompanionsRiseAfterCombat) {
                ab = Math.Max(ab, attacker.Stats.BaseAttackBonus.ModifiedValue - penalty - 2);
            }
        }
        bool alwaysChance = attacker.State.Features.AlwaysChance;

        // Mirrors RuleAttackRoll.IsSuccessRoll, over the d20 as rerolls and overrides leave it.
        Func<int, bool> success = d => (d > 1 || alwaysChance) && (d == 20 || d + ab >= ac);
        double rollPercent = autoMiss ? 0 : d20 != null ? d20.Percent(success) : D20Percent(success);
        if (autoMiss) {
            miss = new MissChancePreview.Result(0, "automatic miss");
        }
        // Mirrors the mirror image block in RuleAttackRoll.OnTrigger (UnitPartMirrorImage.TryAbsorbHit).
        int images = attacker.Descriptor.IsImmuneToVisualEffects ? 0 : target.Get<UnitPartMirrorImage>()?.MechanicsImages.Count ?? 0;
        string notes = flankedOnArrival ? (pending.Names == null ? "flanked on arrival" : pending.Names + ", flanked on arrival") : pending.Names;
        return new AttackOdds(ab, ac, rollPercent, miss.MissPercent, images, false, attackType.IsTouch(), notes, damageImmune, miss.Note,
            autoMiss ? null : d20?.Note);
    }

    private static void AddAttackLines(Prediction p, AttackOdds odds, string label) {
        p.Add($"{odds.FinalPercent}% {label}", ToneFor(odds.FinalPercent));
        if (odds.AutoHit) {
            p.Add("   automatic hit", Tone.Dim);
            return;
        }
        string ac = odds.TouchAC ? "touch AC" : "AC";
        string text = $"   {FormatBonus(odds.AttackBonus)} vs {ac} {odds.TargetAC}";
        if (odds.MissNote != null) {
            text += $", {odds.MissNote}";
        }
        if (odds.MirrorImages > 0) {
            text += $", {odds.MirrorImages} mirror image{(odds.MirrorImages == 1 ? "" : "s")}";
        }
        if (odds.D20Note != null) {
            text += $", {odds.D20Note}";
        }
        if (odds.PendingToggles != null) {
            text += $" (incl. {odds.PendingToggles})";
        }
        p.Add(text, Tone.Dim);
    }

    private static BlueprintItemWeapon GetAbilityAttackWeapon(BlueprintAbility payload) {
        var touch = payload.GetComponent<AbilityDeliverTouch>();
        if (touch?.TouchWeapon != null) {
            return touch.TouchWeapon;
        }
        var projectile = payload.GetComponent<AbilityDeliverProjectile>();
        if (projectile != null && projectile.NeedAttackRoll) {
            return projectile.Weapon ?? BlueprintRoot.Instance.SystemMechanics.RayWeapon;
        }
        return null;
    }

    // Spell "weapons" (touch, ray) aren't items anyone owns, so we make one entity per blueprint and reuse it.
    private static ItemEntityWeapon GetWeaponEntity(BlueprintItemWeapon blueprint) {
        if (!s_WeaponCache.TryGetValue(blueprint, out var entity)) {
            entity = blueprint.CreateEntity<ItemEntityWeapon>();
            s_WeaponCache[blueprint] = entity;
        }
        return entity;
    }

    // ---------- spell resistance ----------

    // Mirrors RuleSpellResistanceCheck.HasResistanceRoll / IsSpellResisted preconditions.
    private static bool UsesSpellResistance(BlueprintAbility payload, UnitEntityData caster, UnitEntityData target) {
        if (!payload.SpellResistance || caster.Descriptor.State.Features.PrimalMagicEssence) {
            return false;
        }
        return !payload.IgnoreSpellResistanceForAlly || caster.Group.IsEnemy(target.Group);
    }

    // Mirrors ChangeSpellElementalDamage.ReplaceDescriptor (Elementalist element toggles), which the game runs on RuleCastSpell:
    // the spell's elemental descriptor becomes the chosen one, for spell immunity (wood golems), saves and DCs.
    private static void ReplaceElementalDescriptor(AbilityExecutionContext context, UnitEntityData caster) {
        var part = caster.Get<UnitPartChangeSpellElementalDamage>();
        if (part == null || !context.SpellDescriptor.IsElementalDescriptor() || part.ActualSpellDescriptor == SpellDescriptor.None) {
            return;
        }
        context.RemoveSpellDescriptor(SpellDescriptor.Fire | SpellDescriptor.Acid | SpellDescriptor.Cold | SpellDescriptor.Electricity | SpellDescriptor.Sonic);
        context.AddSpellDescriptor(part.ActualSpellDescriptor);
    }

    // Mirrors UnitPartSpellResistance.IsImmune(context). For a sticky touch the game checks the touch delivery ability, so
    // the delivery's own components decide (a touch gets past a swarm's single-target immunity) while the spell's
    // descriptors still count (a wood golem shrugs off every spell except fire ones).
    private static bool IsSpellImmune(UnitPartSpellResistance part, AbilityExecutionContext context, BlueprintAbility payload, BlueprintAbility blueprint) {
        if (payload == blueprint) {
            return part.IsImmune(context);
        }
        if (context.MaybeCaster == context.MainTarget) {
            return false;
        }
        foreach (var immunity in part.m_SpellImmunities) {
            if (part.CanApply(immunity, null, context.MaybeCaster, context.SpellDescriptor, payload)) {
                return true;
            }
        }
        return false;
    }

    private static int GetSpellResistance(UnitPartSpellResistance part, MechanicsContext context, BlueprintAbility payload, UnitEntityData caster) {
        try {
            // The context-aware overload also accounts for SR bonuses/penalties and Piercing metamagic.
            return part.GetValue(context);
        } catch (Exception e) {
            Overlay.LogOnce("SR via context failed, falling back: " + e.Message);
            return part.GetValue(payload, caster);
        }
    }

    // ---------- helpers ----------

    // Mirrors RuleSavingThrow.IsSuccessRoll (natural 1 fails, natural 20 passes), over the die as rerolls leave it.
    private static double SavePassPercent(RulePreview.SaveNumbers save) {
        Func<int, int, bool> passes = (d, extra) => d == 20 || (d > 1 && d + save.Bonus + extra + save.SuccessBonus >= save.DC);
        return save.D20 != null ? save.D20.Percent(passes) : D20Percent(d => passes(d, 0));
    }

    /// <summary>
    /// The chance to pass a spell's save, as ContextActionSavingThrow.RunAction rolls it: with Persistent Spell, a passed
    /// save is rolled again and must be passed again (the second roll is a fresh save, after one-roll effects are used up).
    /// </summary>
    private static int PassPercent(RulePreview.SaveNumbers save, MechanicsContext context, UnitEntityData target, SavingThrowType type, int dc) {
        if (save.AutoPass) {
            return 100;
        }
        double pass = WithAthletics(SavePassPercent(save), save, context, target);
        if (IsPersistent(context)) {
            var again = RulePreview.SavingThrow(context, target, type, dc, firstRoll: false);
            pass *= again.AutoPass ? 1 : WithAthletics(SavePassPercent(again), again, context, target) / 100;
        }
        return (int)Math.Round(pass);
    }

    // RuleSavingThrow.OnTrigger: a Trickster with the Athletics tier 2 feature who fails a save gets an Athletics check
    // against the save's DC + 20; passing it passes the save.
    private static double WithAthletics(double pass, RulePreview.SaveNumbers save, MechanicsContext context, UnitEntityData target) {
        if (!target.Descriptor.State.Features.TricksterAthleticsSavingThrows) {
            return pass;
        }
        try {
            double athletics = SkillCheckOdds.Calculate(target, StatType.SkillAthletics, save.DC + 20, context).Percent();
            return pass + (100 - pass) * athletics / 100;
        } catch (Exception e) {
            Overlay.LogOnce("Trickster Athletics save preview failed: " + e.Message);
            return pass;
        }
    }

    private static bool IsPersistent(MechanicsContext context) => context != null && context.HasMetamagic(Metamagic.Persistent);

    private static string PersistentSuffix(RulePreview.SaveNumbers save, MechanicsContext context) =>
        !save.AutoPass && IsPersistent(context) ? ", must pass twice (Persistent Spell)" : "";

    private static string D20Suffix(D20Rerolls.Roll d20) => d20?.Note is string note ? ", " + note : "";

    private static int D20Percent(Func<int, bool> success) {
        int count = 0;
        for (int d = 1; d <= 20; d++) {
            if (success(d)) {
                count++;
            }
        }
        return count * 5;
    }

    // Green above 70%, yellow 20-70%, red below 20%.
    internal static Tone ToneFor(int percent) => percent > 70 ? Tone.Good : percent >= 20 ? Tone.Okay : Tone.Bad;

    internal static string FormatBonus(int value) => value >= 0 ? "+" + value : value.ToString();
}
