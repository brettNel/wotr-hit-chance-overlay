using System.Reflection;
using Kingmaker.Designers.EventConditionActionSystem.Actions;
using Kingmaker.ElementsSystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Stats;
using Kingmaker.Enums.Damage;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.UnitLogic.Abilities.Components.Base;
using Kingmaker.UnitLogic.Abilities.Components.AreaEffects;
using Kingmaker.UnitLogic.Buffs.Blueprints;
using Kingmaker.UnitLogic.Mechanics.Components;
using Kingmaker.Blueprints.Classes.Spells;
using Kingmaker.UnitLogic.Mechanics;
using Kingmaker.UnitLogic.Mechanics.Actions;
using Kingmaker.UnitLogic.Parts;
using Kingmaker.Utility;
using Kingmaker.Blueprints;
using Kingmaker.Items;
using Kingmaker.RuleSystem;
using Kingmaker.RuleSystem.Rules.Damage;
using Kingmaker.UnitLogic.Mechanics.Conditions;

namespace HitChanceOverlay;

/// <summary>
/// What a spell's action tree would do to one specific target.
/// </summary>
internal sealed class EffectSummary {
    public bool Heals;
    public bool OtherDamage;                       // physical / untyped / ability damage / energy drain
    public readonly HashSet<DamageEnergyType> EnergyDamage = new();
    public readonly HashSet<string> ImmuneDamage = new(); // damage the target would take none of ("Fire damage", ...)
    public int Buffs;                              // buffs that would take effect
    public bool Kills;                             // an instant-death effect that would work on this target
    public readonly List<string> ImmuneBuffs = new(); // buffs the target would shrug off (immunity)
    public bool DependsOnUnknownCondition;
    public SavingThrowType NestedSave = SavingThrowType.Unknown;
    // Saves the target only makes after failing an earlier one (Phantasmal Killer: Will, then Fortitude or die).
    public readonly List<ContextActionSavingThrow> FollowUpSaves = new();
    // Follow-up saves whose failure would only kill a target that can't die: the effect it still suffers comes from passing.
    public readonly HashSet<ContextActionSavingThrow> MustPassSaves = new();
    // Every save the target makes on the way in, in order (Sickening Entanglement: Reflex for entangled, Fortitude for
    // sickened). Separate saves for separate effects: the full effect needs each one failed.
    public readonly List<ContextActionSavingThrow> IndependentSaves = new();
    public bool MeleeWeaponAttack;                 // the effect makes the caster attack the target with a weapon
    public bool RangedWeaponAttack;
    public bool AreaEffect;                        // the effect comes from an area the spell leaves (Grease, Stinking Cloud, ...)

    public int OtherEffects;                       // actions we don't model, but which do something
    public readonly List<ContextActionCombatManeuver> Maneuvers = new(); // combat maneuvers: their odds are a separate step
    public ItemEntityWeapon AttackWeapon;          // the touch/ray "weapon" the spell is delivered with, if any
    // Skill checks the harm depends on (Demoralize's Intimidate, Feint's check): each is its own step in the odds.
    public readonly List<SkillGate> SkillGates = new();
    // Buffs the caster gives itself with its own skill check, by that check (Vindictive Soliloquy: Persuasion DC 30, then
    // "if the caster has the buff" the target saves or takes damage).
    public readonly Dictionary<Kingmaker.Blueprints.Facts.BlueprintUnitFact, SkillGate> CasterCheckBuffs = new();

    public bool AnyHarm => HarmBesidesWeaponAttack || MeleeWeaponAttack || RangedWeaponAttack;

    public bool HarmBesidesWeaponAttack => OtherDamage || EnergyDamage.Count > 0 || Buffs > 0 || Kills || Maneuvers.Count > 0;

    /// <summary>Nothing at all would happen to the target, not even something it's immune to.</summary>
    public bool DoesNothing => !AnyHarm && !Heals && OtherEffects == 0 && ImmuneBuffs.Count == 0 && ImmuneDamage.Count == 0;
}

/// <summary>A skill check the harm depends on: it must pass (<see cref="OnSuccess"/>) or fail for the harm to happen.</summary>
internal sealed record SkillGate(string Label, UnitEntityData Roller, StatType Stat, int Dc, int ExtraBonus, bool OnSuccess);

/// <summary>
/// Walks an ability's action tree (AbilityEffectRunAction.Actions) the way the game would run it, but only
/// *evaluating conditions*, never running actions. Conditions are checked inside a real execution context with
/// the hovered unit as target, so e.g. Cure/Inflict spells correctly take their "target is undead → heal" branch.
/// </summary>
internal static class EffectAnalyzer {
    private const int MaxDepth = 12;
    private static readonly Dictionary<Type, FieldInfo[]> s_ActionListFields = new();

    public static EffectSummary Analyze(AbilityExecutionContext context, BlueprintAbility payload, UnitEntityData target, ItemEntityWeapon attackWeapon) {
        var run = payload.GetComponent<AbilityEffectRunAction>();
        if (run?.Actions == null || !run.Actions.HasActions) {
            return null;
        }
        var summary = new EffectSummary { AttackWeapon = attackWeapon };
        var wrapper = new TargetWrapper(target);
        using (ContextData<MechanicsContext.Data>.Request().Setup(context, wrapper)) {
            Walk(run.Actions, summary, target, 0);
        }
        return summary;
    }

    private static void Walk(ActionList list, EffectSummary summary, UnitEntityData target, int depth, bool afterFailedSave = false) {
        if (list?.Actions == null || depth > MaxDepth) {
            return;
        }
        foreach (var action in list.Actions) {
            if (action == null) {
                continue;
            }
            switch (action) {
                case Conditional conditional when CasterCheckGate(conditional, summary) is SkillGate gate:
                    // "If the caster has the buff its own skill check gives": the harm happens when that check passes.
                    summary.SkillGates.Add(gate);
                    Walk(conditional.IfTrue, summary, target, depth + 1, afterFailedSave);
                    break;

                case Conditional conditional:
                    bool? result = TryCheck(conditional.ConditionsChecker);
                    if (result == null) {
                        summary.DependsOnUnknownCondition = true;
                        Walk(conditional.IfTrue, summary, target, depth + 1, afterFailedSave);
                        Walk(conditional.IfFalse, summary, target, depth + 1, afterFailedSave);
                    } else {
                        Walk(result.Value ? conditional.IfTrue : conditional.IfFalse, summary, target, depth + 1, afterFailedSave);
                    }
                    break;

                case ContextActionSavingThrow save:
                    // A save whose failure only brings effects the target is immune to doesn't stand between the caster and
                    // anything (the Babau shrugs off Sickening Entanglement's sickened): leave it out of the odds.
                    if (OnlyImmuneOnFailure(save, target, depth)) {
                        Walk(save.Actions, summary, target, depth + 1);
                        break;
                    }
                    if (afterFailedSave) {
                        summary.FollowUpSaves.Add(save);
                        if (target.Descriptor.State.Features.Infallible && OnlyKillsOnFailure(save)) {
                            summary.MustPassSaves.Add(save);
                        }
                    } else {
                        if (summary.NestedSave == SavingThrowType.Unknown) {
                            summary.NestedSave = save.Type;
                        }
                        if (!summary.IndependentSaves.Contains(save)) {
                            summary.IndependentSaves.Add(save);
                        }
                    }
                    Walk(save.Actions, summary, target, depth + 1);
                    break;

                case ContextActionConditionalSaved saved:
                    // We care about what happens when the save is failed (the spell's "real" effect). A save found in
                    // there is a second hurdle for the full effect. If failing would only kill a target that can't die
                    // (Infallible bosses), what it actually suffers is the "saved" outcome (Phantasmal Killer's damage).
                    if (target.Descriptor.State.Features.Infallible && OnlyKills(saved.Failed)) {
                        summary.ImmuneBuffs.Add("instant death");
                        Walk(saved.Succeed, summary, target, depth + 1, afterFailedSave: true);
                    } else {
                        Walk(saved.Failed, summary, target, depth + 1, afterFailedSave: true);
                    }
                    break;

                case ContextActionDealDamage damage:
                    if (damage.IsSimpleDamage && damage.DamageType != null) {
                        if (IsImmuneToDamage(damage.DamageType, target, summary.AttackWeapon)) {
                            summary.ImmuneDamage.Add(DamageLabel(damage.DamageType));
                        } else if (damage.DamageType.IsEnergy) {
                            summary.EnergyDamage.Add(damage.DamageType.Energy);
                        } else {
                            summary.OtherDamage = true;
                        }
                    } else {
                        summary.OtherDamage = true;
                    }
                    break;

                case ContextActionHealTarget:
                    summary.Heals = true;
                    break;

                case ContextActionKill:
                    // ContextActionKill only marks the target; UnitLifeController then spares anyone Infallible (bosses with a
                    // health guard): they "fail to die".
                    if (target.Descriptor.State.Features.Infallible) {
                        summary.ImmuneBuffs.Add("instant death");
                    } else {
                        summary.Kills = true;
                    }
                    break;

                case ContextActionMeleeAttack:
                    summary.MeleeWeaponAttack = true;
                    break;

                case ContextActionRangedAttack ranged when !ranged.AutoHit:
                    summary.RangedWeaponAttack = true;
                    break;

                case ContextActionApplyBuff buff:
                    // A buff with no components is a marker (e.g. a hex's "already used on this target" cooldown), not harm.
                    if (buff.ToCaster || (buff.Buff != null && buff.Buff.ComponentsArray.Length == 0)) {
                        summary.OtherEffects++;
                    } else if (buff.Buff != null) {
                        var parent = buff.IgnoreParentContext ? null : ContextData<MechanicsContext.Data>.Current?.Context;
                        bool immune;
                        try {
                            immune = BuffImmunity.IsImmune(target, buff.Buff, parent);
                        } catch (Exception e) {
                            Overlay.LogOnce($"Buff immunity check failed for {buff.Buff.name}: {e}");
                            immune = false;
                        }
                        if (immune) {
                            summary.ImmuneBuffs.Add(string.IsNullOrEmpty(buff.Buff.Name) ? buff.Buff.name : buff.Buff.Name);
                        } else {
                            summary.Buffs++;
                        }
                    }
                    break;

                case ContextActionSpawnAreaEffect spawn when spawn.AreaEffect != null:
                    summary.AreaEffect = true;
                    WalkArea(spawn.AreaEffect, summary, target, depth + 1);
                    break;

                case ContextActionCombatManeuver maneuver:
                    // The maneuver itself trips, disarms, pushes or blinds (RuleCombatManeuver.ApplyManeuver); OnSuccess is only
                    // what comes on top, and is often empty. Whether it works is its own step (ManeuverOdds).
                    summary.Maneuvers.Add(maneuver);
                    Walk(maneuver.OnSuccess, summary, target, depth + 1, afterFailedSave);
                    break;

                case Demoralize demoralize:
                    WalkDemoralize(demoralize, summary, target);
                    break;

                case ContextActionSkillCheck check when check.Stat.ToSavingThrowType() == SavingThrowType.Unknown:
                    WalkSkillCheck(check, summary, target, depth, afterFailedSave);
                    break;

                case ContextActionOnContextCaster onCaster:
                    NoteCasterChecks(onCaster, summary);
                    summary.OtherEffects++; // acts on the caster: not harm, but the ability still does something
                    break;

                default:
                    // Unknown action types: follow any nested action lists (randomizers, "on targets around", ...),
                    // except ones that obviously act on the caster or cast a different spell.
                    var typeName = action.GetType().Name;
                    if (typeName.Contains("Caster")) {
                        summary.OtherEffects++; // acts on the caster: not harm, but the ability still does something
                        break;
                    }
                    var fields = GetActionListFields(action.GetType());
                    // A plain action we don't model (knockdown, dispel, casting another spell, ...): it still does something.
                    if (fields.Length == 0 || typeName.Contains("CastSpell")) {
                        summary.OtherEffects++;
                        break;
                    }
                    foreach (var field in fields) {
                        Walk(field.GetValue(action) as ActionList, summary, target, depth + 1, afterFailedSave);
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// Demoralize (Intimidate, Dazzling Display, Shatter Confidence, ...): the caster's Intimidate check against
    /// 10 + the target's level + its Wisdom bonus; on success the target is shaken (or worse).
    /// </summary>
    private static void WalkDemoralize(Demoralize demoralize, EffectSummary summary, UnitEntityData target) {
        var context = ContextData<MechanicsContext.Data>.Current?.Context;
        var caster = context?.MaybeCaster;
        var buff = demoralize.Buff;
        if (caster == null || buff == null) {
            summary.OtherEffects++;
            return;
        }
        bool immune;
        try {
            immune = BuffImmunity.IsImmune(target, buff, context);
        } catch (Exception e) {
            Overlay.LogOnce($"Buff immunity check failed for {buff.name}: {e}");
            immune = false;
        }
        if (immune) {
            summary.ImmuneBuffs.Add(string.IsNullOrEmpty(buff.Name) ? buff.name : buff.Name);
            return;
        }
        summary.Buffs++;
        int dc = 10 + target.Descriptor.Progression.CharacterLevel + target.Stats.Wisdom.Bonus;
        // Temporary Intimidate modifiers Demoralize adds before the check: its Bonus, and Swordlord's Weapon Prowess with
        // Dazzling Display (+1 per dueling sword feature).
        int extra = demoralize.Bonus;
        if (demoralize.DazzlingDisplay && caster.Descriptor.State.Features.SwordlordWeaponProwess) {
            foreach (var feature in caster.Descriptor.Progression.Features) {
                if (feature.Param?.WeaponCategory == Kingmaker.Enums.WeaponCategory.DuelingSword) {
                    extra++;
                }
            }
        }
        summary.SkillGates.Add(new SkillGate("Demoralize succeeds", caster, StatType.CheckIntimidate, dc, extra, OnSuccess: true));
    }

    /// <summary>
    /// ContextActionSkillCheck (Feint, Arcane Spirit, areas that hold you until you break free): a check by the caster or
    /// the target against the custom DC or the spell's DC. When the harm is only on one side of it, the check is a step in
    /// the odds; otherwise something happens either way and both sides are walked as before.
    /// </summary>
    private static void WalkSkillCheck(ContextActionSkillCheck check, EffectSummary summary, UnitEntityData target, int depth, bool afterFailedSave) {
        var context = ContextData<MechanicsContext.Data>.Current?.Context;
        var roller = check.CheckForCaster ? context?.MaybeCaster : ContextData<MechanicsContext.Data>.Current?.CurrentTarget?.Unit;
        bool successHarm = Harms(check.Success, summary, target, depth, afterFailedSave);
        var failures = check.CalculateDCDifference
            ? new[] { check.FailureDiffMoreOrEqual5Less10, check.FailureDiffMoreOrEqual10 }
            : new[] { check.Failure };
        bool failureHarm = failures.Any(f => Harms(f, summary, target, depth, afterFailedSave));
        int? dc = roller != null && context != null ? SkillCheckDc(check, context) : null;
        if (dc != null && successHarm != failureHarm && (successHarm || !check.CalculateDCDifference)) {
            string who = roller == target ? "target" : roller.CharacterName;
            summary.SkillGates.Add(successHarm
                ? new SkillGate($"{who} passes {check.Stat} check", roller, check.Stat, dc.Value, 0, OnSuccess: true)
                : new SkillGate($"{who} fails {check.Stat} check", roller, check.Stat, dc.Value, 0, OnSuccess: false));
            Walk(successHarm ? check.Success : check.Failure, summary, target, depth + 1, afterFailedSave);
            return;
        }
        Walk(check.Success, summary, target, depth + 1, afterFailedSave);
        foreach (var failure in check.CalculateDCDifference ? failures : new[] { check.Failure }) {
            Walk(failure, summary, target, depth + 1, afterFailedSave);
        }
    }

    // ContextActionSkillCheck.RunAction: the custom DC or the spell's DC, plus conditional increases whose condition holds.
    private static int? SkillCheckDc(ContextActionSkillCheck check, MechanicsContext context) {
        try {
            int dc = check.UseCustomDC ? check.CustomDC.Calculate(context) : context.Params.DC;
            foreach (var increase in check.m_ConditionalDCIncrease ?? Array.Empty<ContextActionSkillCheck.ConditionalDCIncrease>()) {
                if (increase.Condition.Check()) {
                    dc += increase.Value.Calculate(context);
                }
            }
            return dc;
        } catch (Exception e) {
            Overlay.LogOnce($"Skill check DC failed: {e.Message}");
            return null;
        }
    }

    // Whether walking the list would harm the target (walked into a scratch summary).
    private static bool Harms(ActionList list, EffectSummary summary, UnitEntityData target, int depth, bool afterFailedSave) {
        var scratch = new EffectSummary { AttackWeapon = summary.AttackWeapon };
        Walk(list, scratch, target, depth + 1, afterFailedSave);
        return scratch.AnyHarm;
    }

    // The caster's own skill check that gives it a buff (inside "on the caster").
    private static void NoteCasterChecks(ContextActionOnContextCaster onCaster, EffectSummary summary) {
        var context = ContextData<MechanicsContext.Data>.Current?.Context;
        var caster = context?.MaybeCaster;
        if (caster == null || onCaster.Actions?.Actions == null) {
            return;
        }
        foreach (var check in onCaster.Actions.Actions.OfType<ContextActionSkillCheck>()) {
            if (check.Stat.ToSavingThrowType() != SavingThrowType.Unknown || check.Success?.Actions == null || SkillCheckDc(check, context) is not int dc) {
                continue;
            }
            foreach (var apply in check.Success.Actions.OfType<ContextActionApplyBuff>()) {
                if (apply.Buff != null) {
                    summary.CasterCheckBuffs[apply.Buff] = new SkillGate($"{caster.CharacterName} passes {check.Stat} check", caster, check.Stat, dc, 0, OnSuccess: true);
                }
            }
        }
    }

    // A condition that is only "the caster has buff X", X from the caster's own check above, and the caster doesn't have
    // it yet: then the true branch happens exactly when that check passes. Only with nothing in the false branch.
    private static SkillGate CasterCheckGate(Conditional conditional, EffectSummary summary) {
        if (summary.CasterCheckBuffs.Count == 0 || conditional.IfFalse?.HasActions == true
            || conditional.ConditionsChecker?.Conditions is not { Length: 1 } conditions
            || conditions[0] is not ContextConditionCasterHasFact { Not: false } hasFact || hasFact.Fact == null
            || !summary.CasterCheckBuffs.TryGetValue(hasFact.Fact, out var gate)) {
            return null;
        }
        var caster = ContextData<MechanicsContext.Data>.Current?.Context?.MaybeCaster;
        return caster != null && !caster.Descriptor.HasFact(hasFact.Fact) ? gate : null;
    }

    /// <summary>
    /// What one exposure to an area does to the target: AbilityAreaEffectRunAction's UnitEnter actions (or, for areas that
    /// only act on their turn, the Round actions), and the buff AbilityAreaEffectBuff puts on whoever stands inside, with the
    /// actions that buff runs when it starts (Grease: Reflex save or fall prone). The actions run in the spell's context, so
    /// saves use the spell's DC (AreaEffectEntityData).
    /// </summary>
    // The save's failure branch does nothing but kill (Phantasmal Killer's Fortitude save).
    private static bool OnlyKillsOnFailure(ContextActionSavingThrow save) =>
        OnlyKills(save.Actions?.Actions?.OfType<ContextActionConditionalSaved>().FirstOrDefault()?.Failed);

    private static bool OnlyKills(ActionList list) =>
        list?.Actions != null && list.Actions.Length > 0 && list.Actions.All(a => a is ContextActionKill);

    private static void WalkArea(BlueprintAbilityAreaEffect area, EffectSummary summary, UnitEntityData target, int depth) {
        foreach (var logic in area.ComponentsArray.OfType<AbilityAreaEffectLogic>()) {
            if (logic is AreaEffectPit pit) {
                WalkPit(pit, summary, target, depth);
            } else if (logic is not AbilityAreaEffectRunAction && logic is not AbilityAreaEffectBuff && logic is not AbilityAreaEffectMovement) {
                // Area logic we don't model: it does something, so never call the target immune because of it.
                summary.OtherEffects++;
                summary.DependsOnUnknownCondition = true;
            }
        }
        foreach (var run in area.GetComponents<AbilityAreaEffectRunAction>()) {
            // Entering, else one round inside, else moving inside (Spike Growth hurts as you move).
            Walk(FirstThatActs(FirstThatActs(run.UnitEnter, run.Round, target, depth), run.UnitMove, target, depth), summary, target, depth);
        }
        foreach (var inside in area.GetComponents<AbilityAreaEffectBuff>()) {
            bool? applies = TryCheck(inside.Condition);
            if (applies == false || inside.Buff == null) {
                continue;
            }
            if (applies == null) {
                summary.DependsOnUnknownCondition = true;
            }
            WalkAreaBuff(inside.Buff, summary, target, depth);
        }
    }

    /// <summary>
    /// Pits (Create Pit, Acid Pit, ...), as UnitInPitController.HandleEvade decides it: immune facts or being too big means
    /// no fall; otherwise a Reflex save against the spell's DC (none if helpless), and falling runs OnFallAction.
    /// </summary>
    private static void WalkPit(AreaEffectPit pit, EffectSummary summary, UnitEntityData target, int depth) {
        bool immune = pit.EvadingImmunityFacts.Concat(pit.EffectsImmunityFacts).Any(f => f?.Get() != null && target.Descriptor.HasFact(f.Get()))
                      || target.Descriptor.State.Size > pit.MaxUnitSize;
        var caster = ContextData<MechanicsContext.Data>.Current?.Context?.MaybeCaster;
        // ReflexCheck: units friendly to the caster (outside its group) step aside automatically.
        if (caster != null && !caster.IsEnemy(target) && !caster.GroupId.Equals(target.GroupId) && !target.Faction.Neutral) {
            immune = true;
        }
        if (immune) {
            summary.ImmuneBuffs.Add("falling into the pit");
            return;
        }
        if (!target.Descriptor.State.IsHelpless && summary.NestedSave == SavingThrowType.Unknown) {
            summary.NestedSave = SavingThrowType.Reflex;
        }
        // Falling in is the effect (stuck in the pit); OnFallAction adds what the fall does (damage).
        summary.Buffs++;
        Walk(pit.OnFallAction, summary, target, depth + 1);
    }

    private static bool OnlyImmuneOnFailure(ContextActionSavingThrow save, UnitEntityData target, int depth) {
        var probe = new EffectSummary();
        Walk(save.Actions, probe, target, depth + 1);
        return !probe.AnyHarm && !probe.Heals && probe.ImmuneBuffs.Count + probe.ImmuneDamage.Count > 0;
    }

    // One exposure: what happens on entering, unless that does nothing to this target (Stinking Cloud's entry actions only
    // cover a re-entry case), in which case one round inside.
    private static ActionList FirstThatActs(ActionList onEnter, ActionList eachRound, UnitEntityData target, int depth) {
        if (onEnter == null || !onEnter.HasActions) {
            return eachRound;
        }
        if (eachRound == null || !eachRound.HasActions) {
            return onEnter;
        }
        var probe = new EffectSummary();
        Walk(onEnter, probe, target, depth);
        return probe.DoesNothing && probe.NestedSave == SavingThrowType.Unknown ? eachRound : onEnter;
    }

    private static void WalkAreaBuff(BlueprintBuff buff, EffectSummary summary, UnitEntityData target, int depth) {
        var parent = ContextData<MechanicsContext.Data>.Current?.Context;
        bool immune;
        try {
            immune = BuffImmunity.IsImmune(target, buff, parent);
        } catch (Exception e) {
            Overlay.LogOnce($"Buff immunity check failed for {buff.name}: {e}");
            immune = false;
        }
        if (immune) {
            summary.ImmuneBuffs.Add(string.IsNullOrEmpty(buff.Name) ? buff.name : buff.Name);
            return;
        }
        // The buff itself counts as an effect if it does more than run actions (e.g. an entangle or a penalty).
        if (buff.ComponentsArray.Any(c => c is not AddFactContextActions && c is not SpellDescriptorComponent)) {
            summary.Buffs++;
        }
        foreach (var actions in buff.GetComponents<AddFactContextActions>()) {
            Walk(FirstThatActs(actions.Activated, actions.NewRound, target, depth + 1), summary, target, depth + 1);
        }
    }

    // Builds the damage like ContextActionDealDamage.GetDamageRule (dice don't matter) and asks the game whether all of it
    // would be declined. The delivery weapon matters: e.g. swarms only shrug off damage that comes with a weapon.
    private static bool IsImmuneToDamage(DamageTypeDescription type, UnitEntityData target, ItemEntityWeapon attackWeapon) {
        var context = ContextData<MechanicsContext.Data>.Current?.Context;
        var caster = context?.MaybeCaster;
        if (caster == null) {
            return false;
        }
        try {
            var bundle = new DamageBundle(type.CreateDamage(new DiceFormula(1, DiceType.D6), 0)) { Weapon = attackWeapon };
            var dealDamage = new RuleDealDamage(caster, target, bundle) { SourceAbility = context.SourceAbility, Reason = context };
            return RulePreview.DamageImmunity(dealDamage, context);
        } catch (Exception e) {
            Overlay.LogOnce($"Damage immunity check failed for {type}: {e}");
            return false;
        }
    }

    private static string DamageLabel(DamageTypeDescription type) => type.Type switch {
        DamageType.Energy => $"{type.Energy} damage",
        DamageType.Physical => "physical damage",
        _ => $"{type.Type} damage",
    };

    private static bool? TryCheck(ConditionsChecker checker) {
        if (checker == null || !checker.HasConditions) {
            return true;
        }
        try {
            return checker.Check();
        } catch (Exception e) {
            Overlay.LogOnce("Condition check failed: " + e.Message);
            return null;
        }
    }

    private static FieldInfo[] GetActionListFields(Type type) {
        if (!s_ActionListFields.TryGetValue(type, out var fields)) {
            fields = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(f => f.FieldType == typeof(ActionList)).ToArray();
            s_ActionListFields[type] = fields;
        }
        return fields;
    }
}
