# Developing Hit Chance Overlay

Notes for whoever works on this mod next. They describe how the mod is built and tested, not its current bugs.

## What it is

A Unity Mod Manager (UMM) mod for Pathfinder: Wrath of the Righteous. In turn-based combat, hovering a creature shows the
chance to hit it with the selected weapon or ability. Spells also show the chance to beat spell resistance, the chance
the target fails its save, and IMMUNE or HEAL when the spell won't do what you'd expect. Area spells can show a label over
every creature in the area. Outside turn-based combat it does nothing.

The odds are not re-implemented Pathfinder rules. Wherever possible the overlay asks the game's own rule system for the
numbers (attack bonus, AC, save bonus, DC, spell penetration), so every feat, buff, item and story effect the game knows
about is included for free. Hand-written logic only covers the parts the game computes during the dice roll itself:
concealment, d20 rerolls, flanking on arrival, immunity, and the full-attack sequence. Each of those mirrors a named
game method.

## Layout

| File | Job |
|---|---|
| `Main.cs` | UMM entry point, settings and the options UI. |
| `Overlay.cs` | The MonoBehaviour. `Update` recomputes every 0.15 s from the turn controller's hovered unit, selected unit and selected ability; `OnGUI` only draws. Styling and colours. |
| `OddsCalculator.cs` | Weapon and ability odds: attack roll, SR, saves, full attacks, rays; builds the headline and breakdown lines. |
| `RulePreview.cs` | "Half-triggers" rules that roll (saves, SR, buff immunity, damage immunity) to read their numbers without rolling. |
| `RuleScope.cs` | Puts stand-in parent rules on the rule context so handlers that look at "the current attack" see one. |
| `ArmedAttackBonuses.cs` | Whitelist of components that only add their bonus once an attack has started; arms and disarms them on stand-ins. |
| `MissChancePreview.cs` | Concealment and miss chance, including concealment rerolls (Blind-Fight). |
| `D20Rerolls.cs` | Effects on the d20 itself: roll twice and keep best or worst, set the roll, bonuses that come with a reroll. |
| `FlankingPredictor.cs` | Whether walking up will make the target flanked, and simulating that state while calculating. |
| `EffectAnalyzer.cs`, `BuffImmunity.cs` | What a spell does to the target (damage, buffs, healing, death, follow-up saves), for IMMUNE / HEAL. |
| `AreaLabels.cs` | Per-creature labels for area abilities. |
| `PendingToggles.cs` | Toggles (Fight Defensively, Power Attack...) that only apply their buff when the attack starts. |
| `HitDicePool.cs` | Exact odds for hit-dice-pool spells (Sleep, Hypnotism). |
| `AchievementsFix.cs` | Optional: keep achievements enabled with mods. |

## The core rule: hovering must never change the game

Everything else follows from this. A preview that rolls a die, spends an attack of opportunity, removes a buff or leaves a
modifier behind is a real bug that players notice (and they won't know it was the overlay).

1. **Never trigger a rule that rolls.** That means `RuleAttackRoll`, `RuleAttackWithWeapon`, `RuleSavingThrow`,
   `RuleSpellResistanceCheck`, `RuleRollD20`, any dice rule, damage, healing, combat maneuvers and skill checks. It is
   fine to trigger calculation rules: `RuleCalculateAC`, `RuleCalculateAttackBonus`, `RuleCalculateWeaponStats` and
   similar.
2. **Half-trigger, then clean up.** To read a rolling rule's numbers, run only its handlers' `OnEventAboutToTrigger`
   (where feats and buffs add bonuses), read the values, then call the rule's `OnDidTrigger()`. That removes every
   temporary modifier the handlers attached. See `RulePreview.RunAboutToTrigger`.
3. **Stand-ins for parent rules.** Many handlers read `Rulebook.CurrentContext.PreviousEvent` or `LastEvent<T>()` to find
   "the attack this belongs to". In a real attack, `RuleAttackWithWeapon` > `RuleAttackRoll` > the calculation rules are
   nested. Build the same parents (never triggered) and push them with `RuleScope.StandIn`. Without that, effects like
   Blind-Fight silently don't apply, and effects that attach modifiers to the parent leak them permanently.
4. **Whitelist, never broadcast.** When a component only contributes once an attack starts, call its handler directly
   on a stand-in, and only for component types listed in `ArmedAttackBonuses`. Then call its `OnEventDidTrigger` to
   disarm it. Raising the stand-in on the event bus would run every handler, including ones that roll, spend resources
   or remove buffs.
5. **Prefer reading over running.** For mechanics that happen during the roll (d20 rerolls, concealment rerolls), read
   the component's fields and mirror its logic rather than calling it. Calculate its `ContextValue`s inside
   `proxy.RequestEventContext()`, so they see the component's own context.
6. **Subscriber lists hold two kinds of entries.** An entry can be an `ISubscriptionProxy` (component delegates; call
   `GetSubscriber()`, and call inside its event context), or the handler itself (runtime components). Handle both.
7. **Fail quietly.** Each preview step is wrapped in try/catch and logs once (`Overlay.LogOnce`). An exception must never
   reach the game loop. When a step fails, show less, not something wrong.

## Matching the game

- **The game is the spec.** When the overlay and the game disagree, the overlay is wrong, even if the game contradicts
  the rules text or the ability's description. Some effects are implemented differently from what they say, and some
  checks run before every number they use is set. Mirror what the code does.
- **Name what you mirror.** Comments say `Mirrors RuleAttackRoll.IsSuccessRoll` (or similar), so the next person can diff
  against the game after a patch.
- **Size a mechanic before fixing it.** Scan `blueprints.zip` (in the game folder) for every blueprint using the
  component involved. A Python script that walks the JSON and prints each component's flags works well. That shows
  whether one fix covers 3 abilities or 60, and which flag combinations exist (conditional, chance-based, consumed after
  one use...).
- **Decompile to read the game.** Decompile `Wrath_Data/Managed/Assembly-CSharp.dll` with ICSharpCode.Decompiler 11.x
  (9.x stack-overflows on some classes) and grep it. Most answers are in `Kingmaker/RuleSystem/Rules`,
  `Kingmaker/Designers/Mechanics` and `TurnBased/Controllers`.

## Code conventions

- C# against a publicized `Assembly-CSharp` (BepInEx.AssemblyPublicizer), so private game members are accessible. Use
  that rather than reflection.
- Harmony patches are kept to a minimum: one getter override used while simulating flanking, and the optional
  achievements fix.
- Display text is short: a headline at the cursor plus dim breakdown lines (`Prediction`). The README stays short and
  simple, with no limitations list and no settings table.
- New options default to off unless deliberately decided otherwise. UMM settings XML falls back to the class default for
  any missing element, so a new default does reach players who update.
- Keep each file's existing line endings (some are CRLF, some LF). Tools like `sed -i` silently convert them and produce
  whole-file diffs.

## Building

`dotnet build -c Release` builds and copies the mod into the game's `Mods` folder (`-p:SkipDeploy=true` to only build).
The game must be closed to deploy (it locks the DLL). Paths to the game are in the `.csproj`.

## Releasing

1. Set the version in `HitChanceOverlay.csproj` and `Info.json`.
2. Make sure no test-only code is included: the test bench needs `CalculateAttack` to be `internal` and an
   `InternalsVisibleTo("OverlayTestBench")` attribute. Those stay local and are never committed.
3. Build, commit, push.
4. Zip `HitChanceOverlay.dll`, `Info.json` and `README.md` under a `HitChanceOverlay/` folder. **Entries must use forward
   slashes** (`HitChanceOverlay/Info.json`). UMM's installer fails on backslashes, which Windows PowerShell's
   `Compress-Archive` writes. Build the zip with Python's `zipfile` (or similar) and check it with `unzip -l`.
5. Upload to Nexus and GitHub.

## Testing strategy

The project's tests run inside the real game, using a separate dev-only mod, **OverlayTestBench**. It is not in this repo
and not shipped. See its own README for how to run it. The principles:

- **The game is the oracle.** For each scenario the bench asks the overlay for its prediction, then makes the game do
  the real thing many times (1000 real attacks, saves or SR checks) on a throwaway save. It compares:
  - exact numbers: attack bonus, AC, touch AC, DC, save bonus, automatic hit or miss
  - rates, statistically, within a tolerance from the binomial spread
- **Reproduce before fixing.** For every reported bug, first write scenarios that fail on the current code (the
  baseline). Include negative controls: cases where the effect must not apply. Then fix, and rerun the same scenarios.
  A quick way to get a baseline is a temporary switch that disables the new code path. Remove it before committing.
- **Residue soaks.** Hover-preview everything (every party member × every ability × a mix of enemies) for many rounds,
  and diff all stat modifiers, buffs and facts before and after. Variants cover:
  - the party
  - the whole area
  - story buffs on the party
  - buffs on enemies
  - a no-preview control, to see what changes on its own
- **Tripwire.** During every bench session, any dice roll or world-changing rule that runs while overlay code is on the
  stack is recorded with its stack trace. This catches violations of the core rule anywhere, not just in the scenarios
  someone thought of.
- **Battle test.** A real turn-based battle in which every party turn hovers every creature with every selection, using
  the real cursor. Each turn runs once with the mod switched off and once with it on. It checks that hovering changes
  nothing the game itself doesn't change: actions, attacks of opportunity, HP, buffs, resources, spell slots, turn
  order. It also compares frame times and garbage collections, mod on against mod off.
- **Before a release:** the full scenario suite, all soaks, a clean tripwire and the battle test.

### Test-design pitfalls worth knowing

- Spawned creatures that aren't in combat count as flat-footed. Scenarios that need Dex or dodge AC must put the target
  in combat and make it aware of the attacker.
- An ally holding a bow threatens no one, so "flanking" tests with one never flank. Check that the test actually
  produces the state it claims to test.
- Buffs that end after one use (one-roll buffs, Invisibility on attacking) must be put back before every trial, or only
  the first trial has them.
- If an effect's bonus depends on the die, don't compare "the save bonus" from a single trial; look at a trial without
  the reroll, or at the spread of values.
- Turn-based state can leak between scenarios (surprise rounds, "already moved"). Isolate scenarios that depend on
  action state, such as full attacks, or reset that state.
- Long sessions run out of render memory. Split the suite across game sessions (`shuffle` + `part=K/N`).
