-- Spell verbs: the LOGIC half of the data-driven spell system (the "verb"; SpellParams.csv is the "row").
-- Each verb is a function(ctx, row):
--   ctx = the SpellContext facade -> engine primitives (ctx:spendMana / ctx:damage / ctx:heal / ...) plus
--         read-only caster stats (ctx.will, ctx.level, ctx.might, ctx.hp, ctx.hasTarget, ...).
--   row = this spell's SpellParams.csv row, numbers already parsed (row.coeff, row.mana, row.amount, ...);
--         empty CSV cells are nil, so `row.base or 0` gives a safe default.
-- Bind a verb to a spell by adding a SpellParams.csv row whose `verb` column names it.
-- Edit THIS file or the CSV and run !reload to see changes live -- no server restart.

verbs = {}

-- =========================================================================================================
-- ARCHETYPE verbs (arch_*): the DEFAULT behaviour for a whole spell archetype, run for every spell of that
-- archetype (see Session.ApplyCast). The engine has already evaluated the spell's real formula and mana cost
-- from spell_effects.csv, so these read ctx.amount / ctx.mana rather than per-spell row params. A missing
-- arch_* verb makes that archetype fall back to its C# handler, so migration is one archetype at a time.
-- =========================================================================================================

-- Damage archetype: the standard direct magic attack. ctx:magicDamage does the whole sequence (mana check ->
-- resolve target -> spend mana -> deflect roll -> apply + XP). A DEFLECT still costs the mana: the spell was
-- cast, the target resisted it. Returns false only if the cast couldn't happen at all (no mana / no target),
-- so the cast animation is suppressed for those and those only. The target is the cast's one victim, and an NPC
-- is none (no blow can hurt it), so a cast at one is refused like a cast at nothing, silently and free.
function verbs.arch_damage(ctx, row)
  return ctx:magicDamage(ctx.amount, ctx.mana)
end

-- Heal archetype: restore the caster's own HP by the engine-evaluated amount (spell_effects.csv formula).
-- Mana is checked+spent first (return false on short mana so the cast animation is suppressed, matching C#);
-- ctx:heal caps at max HP and plays the sparkle/message.
function verbs.arch_heal(ctx, row)
  if not ctx:spendMana(ctx.mana) then return false end
  ctx:healTarget(ctx.amount)   -- lands on the AIMED target (player/mob/self); type-5 self-skills heal the caster
  return true
end

-- The refusal line for a blocked exclusivity slot, shared by four verbs: arch_buff, arch_targetbuff, arch_debuff
-- (through heldMsg, below) and curse. Not by every verb a slot can refuse: venom's and blind's lines are the engine's
-- (Session.PoisonRefusedMsg; Session.BlockedStatusMsg), and soften says its two itself.
-- `already` = the slot is held by THIS VERY SPELL, still running, whoever cast it. This server words that case differently
-- from another spell being in the way, for the spells that have not been given RTK's one line: mage Might, the blessings and
-- the other buffs. verbs.curse does not (it passes no `already`): every curse reads "Another spell of this type is in effect.",
-- its own spell or not. Sleep, Doze and their kin have RTK's one line, below, whatever holds the slot (the project owner,
-- 2026-12-29, as RTK; rtklua/Accepted/Spells/mage/sleep.lua:15-16, mage/doze.lua:20-21 and kin). OF_THAT_TYPE,
-- heldMsg and apply_buff, below, hold the other one-line spells' lines. A protection keeps its own more specific
-- line: that isn't a same-type collision, it's the target being immune, and it can never be the spell you just cast.
-- (Declared up here, not next to its curse caller, because a `local` further down the file would be
-- invisible to arch_buff/arch_debuff above it.)
local function blockMsg(cat, already)
  if cat == "protections" then return "The target is already protected." end
  if cat == "sleeps" then return "This spell is already in effect." end   -- Session.SleepRefusedMsg is the engine's copy
  if already then return "You already cast that spell." end
  return "Another spell of this type is in effect."
end

-- The one line RTK gives the Dishearten family, the wards (Bolster, Harden Armor), the Valor family, the Sanctuary family,
-- the rogue's Might and Tiger's might, whatever holds the slot and whoever cast it. The line is the refused spell's, not the
-- holder's.
local OF_THAT_TYPE = "Another spell of that type is already in effect."

-- What a hold (arch_debuff) says when its slot is taken. The mage's four Blinds, the four Paralyzes and Static have RTK's
-- one line each, whatever holds the slot and whoever cast it (the project owner, 2026-12-31, as RTK; under
-- rtklua/Accepted/Spells/mage/: blind.lua:25-26, :82-83, :139-140, :196-197; paralyze.lua:22-23, :78-79, :134-135,
-- :190-191; static.lua:20-21). Here is Static's; a Blind's and a Paralyze's are the engine's (Session.BlockedStatusMsg), since
-- those ask canHold first, which says it. The engine holds the NPC Blind's line too, and a copy of Static's for a slot that
-- fills after this look.
local function heldMsg(ctx, cat)
  if cat == "paras" then return "A more powerful spell is in effect." end
  return blockMsg(cat, ctx:alreadyCast(cat))
end

-- BUFF EXCLUSIVITY SLOTS -- RTK Spells/spellTables.lua, verbatim. Buffs were the ONE family that skipped the
-- checkIfCast guard every other status obeys: arch_buff only cleared its own key and re-applied, so Might was
-- spammable and, worse, Might + Spirit Strength (same slot in RTK, different keys) STACKED into +6 might. RTK
-- itself is inconsistent about which half of that it fixes -- rogue/might.lua refuses on checkIfCast(mights)
-- while mage/might.lua calls removeDuras(mights) and refreshes -- so the refusal wins for both, matching the
-- rest of this file and the player-visible rule "one spell of a type at a time".
--
-- Only the four slots whose members actually reach arch_buff / arch_targetbuff are listed. The rest of RTK's
-- tables (furies, invis, morphs, backstabs, flanks, enchants) belong to spells that Session.ApplyCast
-- intercepts BEFORE the archetype dispatch and that already own a dedicated timer slot with its own guard.
-- Cross-slot blocking (BLOCKS, further down) doesn't apply here: RTK gives none of these a cross-guard, so a
-- Might and a Bless deliberately still stack -- they're different slots.
--
-- The export ALREADY carries this for 17 of them, in spell_effects.csv's `cureCat` column: the extractor read
-- the list argument of RTK's `removeDuras(mights)` and wrote it there, and on a Buff row (which has nothing to
-- cure) that column can only mean the exclusivity slot -- so buff_slot() falls back to it. What the extractor
-- could NOT see is `checkIfCast(mights)`, the refusal half, which is why the whole rogue Might family and the
-- mage/poet Valor family come out blank; that gap is exactly this table.
local BUFF_CATEGORY = {}
local function set_slot(cat, keys) for _, k in ipairs(keys) do BUFF_CATEGORY[k] = cat end end
set_slot("mights", {
  "inspire_valor", "valor", "tigers_might",
  "might_rogue", "spirit_strength_rogue", "inner_blessing_rogue", "temper_rogue",
  "might_mage", "spirit_strength_mage", "inner_blessing_mage", "temper_mage",
  -- the mage/poet half is cast ON a target (arch_targetbuff), same slot
  "valor_poet", "strengthen_poet", "bless_muscles_poet", "power_burst_poet",
  "valor_mage", "strengthen_mage", "bless_muscles_mage", "power_burst_mage",
})
set_slot("blessings", {
  "greater_blessing", "bless_warrior", "sanctification_warrior",
  "tribal_gathering_warrior", "strength_of_purpose_warrior",
})
set_slot("potency", { "potence_warrior", "spirit_arm_warrior", "touch_of_the_bear_warrior", "sharpen_warrior" })
set_slot("shadowFigures", {
  "shadow_figure_rogue", "spirit_warrior_rogue", "natural_defense_rogue", "ohaengs_armor_rogue",
})
-- Every spell cast into "mights" says OF_THAT_TYPE when refused (the project owner, 2026-12-29, as RTK; under
-- rtklua/Accepted/Spells/: mage/valor.lua:17-18, poet/valor.lua:16-17, rogue/might.lua:14-15 and their kin,
-- Subpaths/Barbarian/tigers_might.lua:13-14) but these four: mage/might.lua refreshes and has no line to give, so they keep
-- blockMsg's two.
local REFRESHES_IN_RTK = { might_mage = true, spirit_strength_mage = true, inner_blessing_mage = true, temper_mage = true }
-- This spell's exclusivity slot, or nil for a buff that has none (and so keeps the old refresh behaviour).
local function buff_slot(ctx)
  local cat = BUFF_CATEGORY[ctx.spellKey]
  if cat then return cat end
  local cc = ctx.cureCat
  if cc ~= nil and cc ~= "" then return cc end
  return nil
end

-- HOW LONG A PROTECTION LASTS. Sanctuary, Harden Armor and Valor and their versions, mage's and poet's, 24 spells,
-- run their row's 300 s, and 185 s on a player where the caster may attack them, the caster themselves and their friends
-- included (the project owner, 2027-01-01, as RTK). Each script says so at its top, `if player:canPK(target) then duration =
-- 185000` (rtklua/Accepted/Spells/mage/ and poet/: sanctuary.lua, harden_armor.lua, valor.lua, in each of the four), and RTK's
-- canPK asks the target's map, or a player-killer's mark, which this server does not have (Accepted/player.lua:3734-3744),
-- and never whether they are the caster or a friend; this server's canPK is the PvP map.
-- On a creature, a boss too and on any map, Harden Armor and Valor hold as RTK's creature timer counts the 300,000: 450 s (the
-- project owner, 2027-01-02, "Harden Armor and Valor last 450 s on a creature instead of 300 s, by the same timer rule"). That
-- a Harden Armor lands on a creature at all is this server's, for a pet: its scripts stop there (harden_armor.lua:29-30 and
-- kin), where Valor's do not. A Sanctuary lands on none here.
local ARENA_PROTECTION_MS = 185000
local PROTECTION = {}
for _, k in ipairs({ "sanctuary", "protect_soul", "guard_life", "magic_shield",
                     "harden_armor", "thicken_skin", "shield_of_life", "elemental_armor",
                     "valor", "strengthen", "bless_muscles", "power_burst" }) do
  PROTECTION[k .. "_mage"] = true
  PROTECTION[k .. "_poet"] = true
end
local function protectionMs(ctx, dur, atPlayer)
  if not PROTECTION[ctx.spellKey] then return dur end
  if not atPlayer then return ctx:creatureTimerMs(dur) end
  return ctx:mapPvp(ctx.map) and ARENA_PROTECTION_MS or dur
end

-- Buff + TargetBuff: ONE body. The two archetypes differ only in WHO the buff lands on -- the caster (Buff has
-- no target arg on the wire at all) or whatever the cast is aimed at -- and in the duration a row with no
-- `durationMs` falls back to. Everything else is identical: the exclusivity slot, the mana ordering, the
-- deduction routing, the fx + flavor line. Running them as two parallel bodies is exactly how the slot guard
-- came to be enforced on one and not the other -- RTK has the same split, rogue/might.lua refusing where
-- mage/might.lua refreshes -- so they share a body and can no longer drift.
--
-- Mirrors verbs.ward, which has always covered its own self-cast (protections) and ally-cast (bolster/harden)
-- halves through one resolved-target primitive set: resolve once with ctx:buffTarget(mode), then every step
-- reads that resolution.
--
-- Mana is CHECKED up front but DEBITED only once the cast commits, so neither a no-target abort nor an
-- occupied slot spends anything.
local function apply_buff(ctx, mode, fallbackDur)
  if not ctx:enoughMana(ctx.mana) then return false end
  if not ctx:buffTarget(mode) then return false end   -- silent: a cast that finds nothing says nothing
  local cat = buff_slot(ctx)
  -- Slot check before the debit: a re-cast into an occupied slot is a plain "no", not a refresh you paid for.
  if cat and ctx:buffHasStatus(cat) then
    if cat == "mights" and not REFRESHES_IN_RTK[ctx.spellKey] then ctx:say(OF_THAT_TYPE)
    -- Second Sight and its three versions, over any of the four. The line is RTK's (the project owner, 2026-12-31; rtklua/
    -- Accepted/Spells/poet/second_sight.lua:15-16, :65-66, :115-116, :165-166), with the name as this server shows it. That
    -- the four share a slot is this server's: each of those scripts asks only for its own spell, so there Hear Spirits lands
    -- over Second Sight.
    elseif cat == "secondSights" then ctx:say("Not enough time has elapsed. Please try to cast " .. ctx.spellName .. " again.")
    else ctx:say(blockMsg(cat, ctx:buffAlreadyCast())) end
    return false
  end
  local dur = protectionMs(ctx, ctx.durationMs > 0 and ctx.durationMs or fallbackDur, ctx:buffTargetIsPlayer())
  -- Deduction (the Sanctuary family) is an incoming-damage MULTIPLIER in its own scalar slot, not a stat delta, and
  -- lands on players only. That slot is the family's exclusivity slot too, so the engine asks it and fills it in one
  -- step: a player already in a sanctuary, by one of these, a potion, a Muse's song or a Good earth trap, is refused
  -- and keeps the one they have (the project owner, 2026-12-29, "Refuse, as RTK"; rtklua/Accepted/Spells/
  -- mage/sanctuary.lua:24-25, poet/sanctuary.lua:24-25 and kin). Baekho's Cunning is no sanctuary. A dead player is
  -- refused before the slot is asked (the project owner, 2026-12-31, as RTK; mage/sanctuary.lua:19-20, :79-80, :139-140,
  -- :199-200, poet/sanctuary.lua:19-20, :83-84, :146-147, :209-210), in that same step. The debit comes after it lands, so
  -- no refusal spends anything.
  if ctx.buffStat == "deduction" then
    local got = ctx:applyDeduction(tonumber(ctx.buffAmt) or 1.0, dur)
    if got == "creature" then ctx:say(ctx.spellName .. " has no effect on that."); return false end
    if got == "dead" then ctx:say("You can't cast that now."); return false end
    if got == "held" then ctx:say(OF_THAT_TYPE); return false end
    ctx:debitMana(ctx.mana)
    return true
  end
  ctx:debitMana(ctx.mana)
  -- Raw '|'-separated row fields: a multi-stat buff is split engine-side, so one call covers refresh-then-add
  -- for every stat plus the single fx + flavor line (e.g. Might -> "Your muscles develop." then HandleCast's
  -- central "You cast Might.").
  ctx:applyBuff(ctx.buffStat, ctx.buffAmt, dur, cat or "")
  return true
end

-- BARRIERS (#334). Two buff slots raise a barrier on the four tiles beside the caster once the run is applied:
-- Barrier and its twins (spell_effects.csv cureCat `barriers`) close them to creatures, Human Barrier and its
-- twins (`humanBarriers`) to every player but the caster. What stands there at the cast is held until the
-- barrier wears off, and the tiles stay where they were cast. The Nexus Atlas Poet page (2002-12-30): "4 Way
-- Invisible Blockade surrounds the caster, disabling any animals [players] from walking next to them. If an
-- animal [a player] is in one of those spaces, they are paralyzed until the barrier wears off." The engine
-- half is Server/Session.Barrier.cs.
local BARRIER_KIND = { barriers = "creatures", humanBarriers = "players" }

-- The two archetype names both still have to exist: Session.ApplyCast dispatches on them by name, and
-- SpellScript.HasVerb is what decides whether the archetype falls back to its C# handler. The fallback
-- durations are the only per-archetype DATA, so they're arguments rather than a branch.
function verbs.arch_buff(ctx, row)
  if not apply_buff(ctx, "self", 60000) then return false end
  local barrier = BARRIER_KIND[buff_slot(ctx)]
  if barrier then ctx:raiseBarrier(barrier, ctx.durationMs) end
  return true
end
function verbs.arch_targetbuff(ctx, row) return apply_buff(ctx, "target", 300000) end

-- Debuff archetype: the hostile crowd-control family. The export row's `debuff` column says WHICH kind this
-- spell is, and the four behave differently in RTK -- before this they all ran one generic freeze, so Blind
-- froze a mob solid instead of blinding it and Doze was indistinguishable from Paralyze.
--
--   kind      category   holds?  blinds?  repeats its animation?   RTK source
--   blind     blinds       no      yes      no                     mage/blind.lua (+ dark_veil/winters_shadow/ice_glare)
--   paralyze  paras        yes     no       no                     mage/paralyze.lua (+ spirit_leash/cold_binds/lockup), static.lua
--   sleep     sleeps       yes     no       YES (see below)        mage/doze.lua + sleep.lua (while_cast -> sendAnimation(2))
--   slow      slows        yes     no       no                     the leftover Debuff rows with no verb of their own
--
-- How long: the row's durationMs is the script's figure. A player holds it as clock time; an ordinary creature as RTK's creature
-- timer counts it, 1.5 times as long (a Sleep 12 s, a Doze 15, a Paralyze 30, Static 22.5, a Blind 75; the project owner,
-- 2027-01-01, as RTK), which holdTarget and amplify do; a boss for its cap. A slow, which has no RTK hold, is clock time.
-- The figures are the scripts' own; Blind's 50 s and Static's 15 were 60 and 10 here until 2027-01-02 (the owner's word again).
--
-- The category is an EXCLUSIVITY slot (RTK checkIfCast): while one runs, the same kind cannot be re-applied --
-- no stacking, no refreshing, no chain-casting something into a permanent hold. It has to run its course (or
-- be cured) first. Different kinds are different slots, so blind+paralyze deliberately still stack.
-- `amp` is the DAMAGE AMPLIFIER the hold leaves on its victim: NexusAtlas gives both sleep spells one --
-- Doze "The next attack upon the target will do 1.3x the normal damage", Sleep 1.5x -- and that is what RTK's
-- `target.sleep = 1.3` and its `sd->sleep != 1.0f` guards have been all along: a float multiplier whose
-- default is 1.0, doubling as the "is held" flag. Read as a bool it looks like a no-op, which is how it got
-- missed. 1.0 = no amplification.
--
-- The sleep's graphic repeats every 1.5 s on a creature (mobRepeatMs), the rate RTK's creature timer runs a while_cast
-- (rtk/src/map/mob.c mob_duratimer; the project owner, 2026-12-23, "1.5 s, as RTK"). On a player, whom only the Doze
-- family can hold, repeatMs is set to RTK's 1 s (rtk/src/map/pc.c:192 bl_duratimer), but Session.TickSleep times each
-- redraw from the heartbeat that drew the last one, so at 333 ms a beat it comes about every 1.33 s. Only the graphic
-- repeats: the sound is the cast's, once (mage/sleep.lua:31 and :42-48; the project owner, 2026-12-28, "As RTK, play it
-- once").
local DEBUFF = {
  blind    = { cat = "blinds", hold = false, blind = true,  repeatMs = 0,    fallback = 50000, amp = 1.0 },
  paralyze = { cat = "paras",  hold = true,  blind = false, repeatMs = 0,    fallback = 20000, amp = 1.0 },
  sleep    = { cat = "sleeps", hold = true,  blind = false, repeatMs = 1000, mobRepeatMs = 1500, fallback = 10000, amp = 1.3 },
  slow     = { cat = "slows",  hold = true,  blind = false, repeatMs = 0,    fallback = 20000, amp = 1.0 },
}
-- Sleep (lvl 70) amplifies harder than Doze (lvl 82) per the atlas -- 1.5x against 1.3x -- so the per-kind
-- default above is overridden per spell here. RTK writes 1.3 in both scripts; the atlas distinguishes them.
local AMP_BY_SPELL = { sleep_mage = 1.5, sweet_musings_mage = 1.5, essence_of_poppies_mage = 1.5, stillness_mage = 1.5 }

-- Take-hold chance where the SPELL DATA doesn't state one. RTK gives a failure roll to exactly one member of
-- this family -- paralyze, at `70 + will*0.2307`, which the export captured in spell_effects.csv's `chance`
-- column and ctx.chance evaluates per cast. Everything else in RTK lands 100% of the time, which is why blind
-- could be held on a creature indefinitely and a curse never missed.
--
-- STATIC is the counter-example, and RTK has it backwards. static.lua carries no roll at all, yet the real
-- client table flags it SplCanFail=1 while paralyze_mage is SplCanFail=0 (Spells.csv) -- exactly inverted
-- from the scripts, so the original game failed statics and RTK dropped that and invented paralyze's roll
-- instead. Live measurement (2026-08-22), three samples: 19/96 at Will 18, 22/123 at Will 19, 19/111 at
-- Will 20 -- pooled 60/330 = 18.2% [95% CI 14.4-22.7%]. That kills RTK's 70+will*.2307 for this spell (it
-- predicts 74%, ~12 sigma out) and it kills the other candidate too: an 18% rate under the SplCanFail
-- RollDeflect staircase needs prot ~16, but every level<=25 mob sits at Protection 0-1 and Will <= 25, so
-- deflect gives them 100% (165 of 180), 90% (10) or 81% (1). The fail roll is CASTER-side.
--
-- WHAT THE DATA DOES NOT SHOW IS THE WILL SLOPE, and the column below is honest fiction on that axis. The
-- three samples span two Will points; they are homogeneous (chi2 0.26 on 2 df) and the fitted logistic slope
-- is -0.089 +/- 0.180 (z -0.49, pointing the WRONG way). That is not evidence against Will-dependence -- a
-- 1%/point slope moves the rate 2.0pp across Will 18-20 against a 5.4pp standard error, so this experiment
-- could never have seen it (z 0.37; it would take ~3000 casts per arm). `player.will` is therefore the
-- WORKING MODEL, chosen because it hits 18.2% dead-on at the measured Wills; flat 18% and 10+will/2 fit
-- equally well and disagree wildly at endgame (100% vs 18% vs 60% at Will 100). ONE sample at Will 40 --
-- ~40 casts -- separates them: `will` predicts 40%, flat predicts 18%, a 22pp gap. Until that exists this
-- cell is a fit to three points, not a law.
--
-- These numbers are OURS, not archive values: nothing in the scraped data or the Lua pins a rate for the
-- others. They are the balance surface for "an offensive status should sometimes just fail" -- edit and
-- @reload, no rebuild. A per-spell `chance` formula in spell_effects.csv always wins over the table.
local HOLD_CHANCE = { blind = 75, sleep = 80, paralyze = 100, slow = 90 }

-- A Blind and a Paralyze ask what they are aimed at before its slot, as their scripts do (the project owner, 2027-01-01, as
-- RTK; rtklua/Accepted/Spells/mage/blind.lua and paralyze.lua), so a living player always hears "It doesn't work.", whatever
-- holds their slot. Every other hold asks the slot first: Static's script does (static.lua:20-23), and so do Sleep's and
-- Doze's. But Static asks for the dead before the slot (static.lua:15-16), and canHold has its line for them.
local function asksTheTargetFirst(ctx, cat)
  if ctx.spellKey == "static_mage" then return ctx:curseTargetIsDead() end
  return cat == "blinds" or cat == "paras"
end

function verbs.arch_debuff(ctx, row)
  local kind = ctx.debuffKind
  local d = DEBUFF[kind] or DEBUFF.slow
  if ctx:dozeAtTheDead() then return false end   -- before the mana, as RTK (Session.LuaDozeAtTheDead)
  if not ctx:enoughMana(ctx.mana) then return false end

  -- targetKind (not hasTarget) because Doze can land on a PLAYER: hasTarget resolves MOBS only, so a doze
  -- aimed at someone would have answered "finds no target" before ever reaching holdTarget's player branch.
  if ctx.targetKind == "none" then return false end   -- silent: a cast that finds nothing says nothing

  -- Refuse an occupied slot BEFORE anything is charged, so a re-cast at something already held is a plain
  -- "no" rather than a roll you can lose and pay for. (holdTarget re-checks and is the real authority; this
  -- is the cheap early out.)
  if asksTheTargetFirst(ctx, d.cat) and not ctx:canHold(d.cat) then return false end
  if ctx:hasStatus(d.cat) then ctx:say(heldMsg(ctx, d.cat)); return false end

  -- Then the target itself, before the deflect and the roll below can charge, as curse asks canCurse before its
  -- roll: holdTarget's own refusals (a player for anything but the Doze family, a player off a PvP map, an NPC),
  -- each free. The roll used to come first, so a Doze at a player in a town lost it one time in five and paid for
  -- a target it could never have held: "Something went wrong.", the pose, 30 mana and Doze's aether.
  if not ctx:canHold(d.cat) then return false end

  -- A DEFLECT STILL COSTS THE MANA: the spell was cast and the power left you, and the target resisting it
  -- is their achievement, not a refund. (RTK returns before its debit; a free deflect would mean a resistant
  -- target costs nothing to keep hammering.)
  if ctx:deflected() then ctx:debitMana(ctx.mana); ctx:say("Your magic has been deflected."); return true end

  local dur = ctx.durationMs > 0 and ctx.durationMs or d.fallback
  -- A FIZZLE COSTS THE MANA for the same reason: re-casting until it lands would otherwise be free, which
  -- drains the failure rate of any meaning.
  local ch = ctx.chance
  if ch >= 100 then ch = HOLD_CHANCE[kind] or 100 end
  if ch < 100 and not ctx:roll(ch) then ctx:debitMana(ctx.mana); ctx:say("Something went wrong."); return true end

  -- holdTarget owns the boss cap, and asks canHold's questions again of the same target, in case its slot filled
  -- or it left since (a target that has left is nobody). It returns false without spending anything.
  local every = ctx.targetKind == "mob" and d.mobRepeatMs or d.repeatMs
  if not ctx:holdTarget(d.cat, dur, d.hold, d.blind, every) then return false end
  local amp = AMP_BY_SPELL[ctx.spellKey] or d.amp
  if amp > 1.0 then ctx:amplify(amp, dur) end   -- the next hit on them lands harder, then the hold breaks; it ends with the hold
  ctx:debitMana(ctx.mana)
  return true
end

-- Cure archetype: RTK removes a whole CATEGORY of durations from the target (the cure's CureCat, e.g. a
-- 'curses' cure like Atone clears pestilence; a 'venoms' cure clears poisons). Now that curses are real
-- categorized statuses (see the `curse` verb), this actually dispels them from the caster, not just spends mana.
function verbs.arch_cure(ctx, row)
  if not ctx:enoughMana(ctx.mana) then return false end
  ctx:debitMana(ctx.mana)
  ctx:cureCategory(ctx.cureCat)
  return true
end

-- =========================================================================================================
-- PER-SPELL verbs: bound to one spell by a SpellParams.csv row whose `verb` column names it (these take
-- precedence over the archetype path). Their numbers come from the row (row.coeff, row.base, ...).
-- =========================================================================================================

-- Direct magic damage to the current target. A row with numbers of its own strikes for base + Will*coeff and costs
-- `mana` (Freeze, the Poet whip's proc: a flat 112 for 800). A row that only binds the verb takes both from the
-- spell's spell_effects.csv row instead, ctx.spellAmount and ctx.spellMana, read as the Damage archetype reads them:
-- mage Bolt, on the Spark family's row since #200 (owner, 2026-10-22), 50 + level/2 for 20 mana, where its own row
-- used to say 2 + 1.5 x Will for 4, which no source gives. Bolt keeps this verb and not the archetype's because the
-- refusals below are Bolt's, by the project owner's decisions; the archetype answers several of them differently.
-- A row with a mana but no base or coeff mixes the two: its own mana, and the export row's amount (ctx.spellAmount).
-- No such row exists today. For a spell with no spell_effects.csv row, ctx.spellAmount has no amount to give and
-- raises, before the spend, so the cast fails free with "<spell> isn't working right now." (SpellScript.Run).
-- The amount goes to ctx:damage unrounded, to the one floor at the armour step (#78, #361).
-- (Target resolution, deflect, the HP-bar packet, death + XP are all handled inside ctx:damage.)
--
-- An NPC is refused first, silently and free: no blow can hurt it, so ctx:damage strikes nothing there, and this
-- verb used to charge for that (Bolt 4 mana, the Poet whip's Freeze proc 800). Silence is the answer the Damage
-- archetype and the generic damage spells give a cast that finds nothing.
--
-- A cast at nothing is refused the same way, on every map and whatever the caster's mana: no mana, no line, no pose.
-- RTK's zap returns at a missing target before anything else (Spells/common/global_zap.lua:8-10). Off a PvP map that
-- was the project owner's 2026-10-21 decision sheet item 9a, and it used to cost 4 or 800 mana, the pose and "You cast X." for a
-- blow that struck nothing. On a PvP map (owner, 2026-10-21) the unaimed cast used to land on its caster, by the
-- resolver's fallback, and a cast aimed at an id that found nobody paid for nothing; both are free and silent now.
-- With too little mana (the project owner: "silent like RTK") it used to say "Not enough mana to cast Bolt."; it says nothing.
-- An id aimed at the caster is not nothing, and still strikes them where PvP is on. ctx.castAtNothing asks it.
--
-- A player off a PvP map is refused before the spend too (item 9b): "You can't attack that target.", the line the
-- blow's own PvP gate sends, which it used to send after the debit, so the refusal cost the mana, the pose and
-- "You cast X." as well (the Poet whip's Freeze proc 800 at any player it faced in a town). RTK refuses there before
-- any cost (global_zap.lua:26-30).
--
-- At a real target that question is asked only when the cast can be paid for, so a caster short of mana hears
-- spendMana's own line, as RTK's zap orders it (mana at global_zap.lua:14-17, before the PvP refusal).
function verbs.magic_damage(ctx, row)
  if ctx.victimIsNpc then return false end                    -- silent, free: an NPC is no victim
  if ctx.castAtNothing then return false end                  -- silent, free, whatever the mana: nothing to strike
  local own = row.base or row.coeff                           -- numbers of its own, or only the binding (Bolt)
  local mana = row.mana or (own and 0 or ctx.spellMana)
  if ctx.mp >= mana and not ctx:canStrike() then return false end   -- a player it may not strike here: free, with its line
  local amount = own and (row.base or 0) + ctx.will * (row.coeff or 1.0) or ctx.spellAmount   -- read before the spend
  if not ctx:spendMana(mana) then return false end            -- declined (no mana) -> no "You cast X."
  ctx:damage(amount)
  return true
end

-- =========================================================================================================
-- Baekho's Cunning (RTK Spells/Subpaths/Baekho/baekhos_cunning.lua) — the showcase for COMPOSED verbs: a
-- single spell that is simultaneously a rage MULTIPLIER, a damage-REDUCTION (deduction), and positional
-- STANCE grants, plus a stateful tier machine. It fits NO single archetype; it just composes primitives.
-- Recast to climb Cunning 1->6, each tier stronger and far pricier; each cast supersedes the lesser furies
-- (ctx:rage overwrites the single rage slot). The tier TABLE is an RTK constant so it lives here in the verb.
-- CLASSIC (4.95-era) Cunning chart, from the Rogue Tutor Melalye "Baekho's Cunning" board post in the scraped
-- archive (canonical, > RTK per user). Per tier: mana, damage multiplier (rage), deduction (incoming-damage
-- mult), and cumulative special grants (Cun2 = Backstab, Cun3 adds Flank). ded goes 0/15/30/55/85% reduction
-- -> mult 1.00/0.85/0.70/0.45/0.15; at Cun4-5 this EXCEEDS Sanctuary's 50%, so casting Sanctuary DOWNGRADES a
-- high-Cunning rogue (Sanctuary overrides Cunning's slot; see ApplyCunningDeduction). The 6th cunning (~262k
-- mana) is "no better than the 5th" in the archive, so 5 is the real cap.
--
-- THE 55%/85% AT CUN4-5 CONFLICTS WITH NEXUS ATLAS, WHICH SAYS 45%/60%, and the board post wins. Both sources
-- are the SAME ERA -- identical mana and identical 4x-8x multipliers, and the 2004-05-05 archive news chart
-- still lists those multipliers, so nothing about this spell was rebalanced between them (the 6x/7x/9x/10x/12x
-- + 8/16/24/32/40% numbers in RTK and in the late Atlas mirror are the LATER rebalance, post-2004). Within one
-- era the tiebreak is method, not date: Melalye's post is a tutor's in-depth retest that opens by saying "many
-- previous charts were wrong in parts", and it states the reduction TWICE -- once as a chart and once as a
-- measured damage table (Cun1-5 = 100k/85k/70k/45k/15k taken against a fixed attacker), which is 0/15/30/55/85
-- read straight off the numbers, with named testers. The Atlas figure is a fan-site table with no method shown,
-- and is exactly the kind of "previous chart, wrong in parts" the post describes -- right in every column but
-- this one. Change it only if a DATED pre-2003 source turns up showing 45/60.
--
-- ONE 938s RUN, ARMED ONCE — same shape as Chung Ryong's Rage, and for the same reason: RTK's
-- baekhos_cunning.lua calls setDuration("baekhos_cunning", 938000) in its first-cast branch ONLY, and every
-- tier-up branch resets the AETHER and nothing else. A climb therefore inherits what REMAINS of the run.
--
-- THIS TABLE USED TO CARRY A PER-TIER `dur` (938000/788000/638000/488000/338000) taken from the archive chart,
-- re-armed fresh on every tier-up. Those five numbers are 938000 - 150000*(n-1), and 150000 is the aether:
-- the board post recorded the time REMAINING when each tier was reached in one fixed 938s run, climbing as
-- fast as the cooldown allows. It was a reading of RTK's model, not a contradiction of it. Re-arming them made
-- the run extendable without limit — climb slower than the aether and each tier opened a fresh window (cast at
-- t=0, climb at t=900 -> the run ends at 1688s instead of 938s, and so on up).
--
-- `msg` is again the CLIENT'S OWN text (Atlas npcsubpath 2003-08-22, and RTK's Lua agrees word for word):
-- the first cast reads differently and every climb after it repeats the same line. What was here before --
-- "Baekho sharpens your instincts (x5 damage)" -- was invented, and it printed ON TOP of the central
-- "You cast Baekho's cunning." because the verb never marked the cast narrated.
--
-- THE `four` COLUMN IS THE TIER-4 GRANT, and it was missing until Poet Tutor SkaDemon's "Rage and Cunning"
-- board post turned up naming what each tier actually GIVES you: "Fury / Backstab / Flank / 4 Way Attack /
-- Super Sanctuary". Cunning 4 opens the swing onto all four adjacent tiles at once, with no side roll.
-- Dalsichvedin's 2004-05-05 damage chart agrees from the other direction, listing targets per tier as
-- 1/2/3/4/4 -- and that 3 at Cunning 3 is only reachable if Flank is ONE side, which is exactly how
-- Session.SwingTargets rolls it. Tier 5's "Super Sanctuary" is the 85% deduction, not a targeting change,
-- so `four` simply stays on. (SkaDemon's mana column is rounded poet-facing guidance -- 4100/16000/42000/
-- 130000, "be ready to spire accordingly" -- so Melalye's measured minima below are kept.)
-- (Session.FlushDurations mirrors the tiers at which `back`, `flank` and `four` begin; change them there too.)
local CUNNING = {
  [1] = { mana = 3000,   rage = 4, ded = 1.00, back = false, flank = false, four = false,  --  0% reduction
          msg = "You feel your fighting skills improve." },
  [2] = { mana = 4200,   rage = 5, ded = 0.85, back = true,  flank = false, four = false,  -- 15%, +Backstab
          msg = "Baekho increases your awareness and skill." },
  [3] = { mana = 15634,  rage = 6, ded = 0.70, back = true,  flank = true,  four = false,  -- 30%, +Flank
          msg = "Baekho increases your awareness and skill." },
  [4] = { mana = 46658,  rage = 7, ded = 0.45, back = true,  flank = true,  four = true,   -- 55%, +4-way
          msg = "Baekho increases your awareness and skill." },
  [5] = { mana = 117667, rage = 8, ded = 0.15, back = true,  flank = true,  four = true,   -- 85% (max)
          msg = "Baekho increases your awareness and skill." },
}
local CUNNING_MAX      = 5
local CUNNING_AETHER   = 150000   -- ~2.5 min cooldown between tier-ups (RTK/archive setAether)
local CUNNING_DURATION = 938000   -- RTK `setDuration("baekhos_cunning", 938000)`, first cast only

function verbs.baekhos_cunning(ctx, row)
  if ctx:onCooldown("baekhos_cunning") then
    ctx:say("Baekho's power is not yet ready to grow.")
    return false
  end
  -- Only continue the ladder if the stance is still active; if it lapsed, hasDuration is false -> start fresh.
  local active = ctx:hasDuration("baekhos_cunning")
  local tier = active and ctx:reg("baekhos_cunning") or 0
  if tier < 0 or tier > CUNNING_MAX then tier = 0 end
  if active and tier >= CUNNING_MAX then
    ctx:say("You have reached your max potential.")
    return false
  end

  local nt = tier + 1
  local c = CUNNING[nt]
  if not ctx:spendMana(c.mana) then return false end        -- huge, tier-scaled cost

  -- A climb rides out the run already burning; only a fresh cast opens one. Every effect below is armed on
  -- that one deadline so the whole stance lapses together, exactly as RTK's single named duration does.
  local left = active and ctx:durationLeft("baekhos_cunning") or 0
  local dur  = left > 0 and left or CUNNING_DURATION
  if not active then ctx:setDuration("baekhos_cunning", dur) end
  ctx:setReg("baekhos_cunning", nt)
  ctx:rage(c.rage, dur)                                      -- whole-swing xN (supersedes lesser furies)
  ctx:deduction(c.ded, dur)                                  -- take less damage (own slot; Sanc overrides it)
  ctx:stance("backstab", c.back,  dur)                       -- extra reachable tile: behind you
  ctx:stance("flank",    c.flank, dur)                       -- extra reachable tile: ONE side, rolled blind
  ctx:stance("fourway",  c.four,  dur)                       -- Cun4+: every adjacent tile, no roll
  ctx:setCooldown("baekhos_cunning", ctx.spellAether > 0 and ctx.spellAether or CUNNING_AETHER)
  ctx:fxSelf()                                               -- graphic + sound from the spell_effects row, as in
                                                             -- chungryong_rage. animation 35 is the WIRE value,
                                                             -- so it draws Effect.tbl INDEX 34 -- the white
                                                             -- tiger. Baekho. Verified against the art.
  ctx:say("[Cunning " .. nt .. "] " .. c.msg)
  ctx:narrated()                                           -- this line REPLACES the central "You cast X."
  return true
end

-- Heal the AIMED target: flat `amount` plus optional Will scaling (`willcoeff`), costing `mana`. Both spells
-- that use this verb (heal_mage, mend_wounds_mage) are SplType 2 "Which target? >" spells, so the heal must
-- land on whoever the cast is aimed at (player/pet/self), not always the caster. healTarget routes by SplType:
-- a Type-5 self-skill would still heal the caster, a Type-2 lands on the target (self when nothing is aimed).
-- (Using ctx:heal here made both spells self-cast unconditionally, ignoring the selected target.)
function verbs.heal(ctx, row)
  if not ctx:spendMana(row.mana or 0) then return false end   -- declined (no mana) -> no "You cast X."
  ctx:healTarget((row.amount or 0) + ctx.will * (row.willcoeff or 0))
  return true
end

-- Restore the caster's own mana by a flat `amount` (no mana cost, obviously).
function verbs.restore_mana(ctx, row)
  ctx:restoreMana(row.amount or 0)
  return true
end

-- Timed self-buff: spend `mana`, then raise `stat` by `amount` for `duration` ms (default 60s). `stat` is one
-- of the Totals() keys: might/will/grace/hp/mp/armor/hit/dam. Re-casting the same spell refreshes, not stacks.
-- `armor` is the odd one out: it is an AC DELTA, and MORE AC = MORE DAMAGE TAKEN, so a ward is NEGATIVE
-- (bolster -4) and a curse POSITIVE (pestilence +5). Same units as items and mobs.
function verbs.buff(ctx, row)
  if not ctx:spendMana(row.mana or 0) then return false end   -- declined (no mana) -> no "You cast X."
  ctx:buff(row.stat, row.amount or 0, row.duration or 60000)
  return true
end

-- =========================================================================================================
-- TIER-2 COMBAT STANCES (rage / enchant / stealth / backstab / flank): each just ARMS a timed melee modifier
-- on the caster, so they share the CastArch-style dispatch (Session.CastStanceArch): the C# classifier
-- (Content.RageAmountFor / EnchantFor / IsStealthSpell / fx.CureCat) still identifies the spell and pre-computes
-- the RTK numbers into ctx.amount / ctx.mana / ctx.durationMs; the LOGIC (guard, debit, arm, fx) lives here.
-- No SpellParams row needed — these run for every spell the classifier recognises, falling back to the C#
-- CastRage / CastEnchant / CastStealth / CastStance handler if the verb is absent (migrate-one-at-a-time).
-- =========================================================================================================

-- Rage tier: a whole-swing damage MULTIPLIER (Wolf's/Tiger's/Dragon's Fury, Baekho's Rage). RTK blocks casting
-- ANY fury while one is already active — you wait it out, no overwrite to a stronger tier. amount = the tier's xN.
-- The line is RTK's, for all 24 (the project owner, 2026-12-31, as RTK; rtklua/Accepted/Spells/: warrior/ and rogue/
-- wolfs_fury.lua and tigers_fury.lua, warrior/dragons_fury.lua, dog/serpents_fury.lua:11-12, dog/spirit_fury.lua:15-16,
-- rogue/baekhos_rage.lua:14-15, Subpaths/Barbarian/barbarian_rage.lua:13-14). Each of those scripts asks the mana first, so
-- a caster short of it reads that line while a fury runs too (the project owner, 2027-01-01, as RTK).
function verbs.stance_rage(ctx, row)
  if not ctx:enoughMana(ctx.mana) then return false end
  if ctx.rageActive then ctx:say("This spell is already active."); return false end
  ctx:debitMana(ctx.mana)
  ctx:rage(math.floor(ctx.amount), ctx.durationMs > 0 and ctx.durationMs or 60000)
  ctx:fxSelf()
  return true
end

-- Enchant tier: multiplies ONLY the raw weapon-swing term (not the whole swing). Also blocked while one is
-- active. NO DURATION -- it lasts until the weapon is taken off or swapped, or the character logs off (the
-- tutor spell list says exactly that for all five tiers, and RTK's ingress.lua has an uncast hook rather than
-- a timer). This used to pass `ctx.durationMs > 0 and ctx.durationMs or 60000`, and since every enchant row
-- in spell_effects.csv has a BLANK durationMs, that fallback capped Ingress at 60s -- against a fury's 625s.
function verbs.stance_enchant(ctx, row)
  if ctx.enchantActive then ctx:say("This spell is already active."); return false end
  if not ctx:enoughMana(ctx.mana) then return false end
  ctx:debitMana(ctx.mana)
  ctx:armEnchant(ctx.amount)
  ctx:fxSelf()
  return true
end

-- Stealth (Rogue Invisible/Spirit's Form/…): arms a one-shot 9x sneak-attack burst; landing the next swing
-- strips it (handled engine-side in PlayerSwingDamage). Here we just spend mana and arm the timer.
function verbs.stance_stealth(ctx, row)
  if not ctx:enoughMana(ctx.mana) then return false end
  ctx:debitMana(ctx.mana)
  ctx:armStealth(ctx.durationMs > 0 and ctx.durationMs or 60000)
  ctx:fxSelf()
  return true
end

-- Backstab / Flank (Warrior positional stances): arm the free positional-crit angle for the duration.
local function arm_positional(ctx, which)
  if not ctx:enoughMana(ctx.mana) then return false end
  ctx:debitMana(ctx.mana)
  ctx:stance(which, true, ctx.durationMs > 0 and ctx.durationMs or 60000)
  ctx:fxSelf()
  return true
end
function verbs.stance_backstab(ctx, row) return arm_positional(ctx, "backstab") end
function verbs.stance_flank(ctx, row)    return arm_positional(ctx, "flank")    end

-- Venom (RTK mage/venom.lua & kin): a damage-over-time poison, on a CREATURE OR A PLAYER.
--
-- TWO SOURCES, and they agree once you do the arithmetic. Listed oldest first, which is also most-in-era:
--   tswolf.com, 2001-02-23 (4.83/4.95 era -- the closest source we have):
--     "Poisons Target for a Random amount of time. A Poisoned Person recieves a 160 second poison that will
--      bring them down to low health, but not kill them."
--   NexusAtlas, 2002-12 (later, but the only one that quotes a damage number):
--     "Poisons monster targets for a random amount of time. Does 1000 damage a second, disregarding armor
--      class, on other players. Does more damage per second to animals. Poison will not kill a target but
--      rather bring them to the lowest possible health."
--
-- So a CREATURE gets the random window; a PERSON gets a fixed 160s. 160s x 1000/s = 160,000 total against a
-- never-kill clamp, which means the rate only sets HOW FAST you reach the floor and tswolf's "brought down to
-- low health" is simply the steady state of sitting there. It is also self-scaling: anyone whose pool exceeds
-- ~160k rides the whole window out without ever flooring, so venom decides fights early and merely hurts at
-- cap -- no special case needed for level 99.
--
-- Neither target can ever take the killing blow: the tick is clamped to leave 1 vita and keeps flashing.
-- The creature half reuses the SAME poison engine the Rogue poison-dart trap drives (World.PoisonMob).
--
--   row.amount  per-tick cap, creature ("more damage per second to animals" -- MaxHp*1% per 1.5s tick)
--   row.base    random window lower bound (creature), as the script's setDuration figure
--   row.duration        upper bound, both included -- the mage scripts' 1 + random(1500, 30000) is 1501 to 30001;
--                 Burn's is a FIXED 75000 (base = duration). RTK's creature timer counts the figure, 1,000 off every
--                 1.5 s and a part second as a whole one (World.CreatureTimerMs), so 30001 lasts 46.5 s and Burn
--                 112.5 s (#446; the project owner, 2026-12-23, "As RTK, 1.5 times"). A player's window is row.pcDurMs.
--   row.flat    > 0 swaps the creature's MaxHp*1% for a fixed per-tick amount (Burn alone works that way)
--   row.pcDps     PLAYER damage per SECOND -- atlas 1000 read as a rate => 1500/tick. UNVERIFIED.
--   row.pcPerTick PLAYER damage per TICK, overrides pcDps when set. The rival reading of the same
--                 sentence: 1000 PER TICK (=667/s), which is the shape RTK's own code uses (MaxHp*1%
--                 per 1500ms tick, capped 2000/tick -- and a typical 1% lands near 1000, so the
--                 description may just be someone eyeballing the per-tick number). Set it to 1000 to
--                 switch readings. Only the never-kill floor moves: ~160k max HP vs ~107k.
--   row.pcDurMs   PLAYER window, ms       -- tswolf 160000, fixed, overrides the random roll
--
-- Both player numbers are one @reload away from being retuned once someone measures them on a live server.
-- Blocked if the target is already poisoned, by any poison and whoever's (checkIfCast(venoms); applyVenom says RTK's
-- "Another spell of this type is already cast."), and PvP-gated for another player.
function verbs.venom(ctx, row)
  local mana = row.mana or 60
  if not ctx:enoughMana(mana) then return false end
  if not ctx:applyVenom(row.amount or 1000, row.base or 1501, row.duration or 30001, row.flat or 0,
                        row.pcDps or 1000, row.pcDurMs or 160000, row.pcPerTick or 0) then return false end
  ctx:debitMana(mana)
  return true
end

-- Blind (RTK Spells/NPCs/blind.lua): the creature stops being able to find anything -- it drops whoever it
-- was fighting, never acquires anyone new, and stands still rather than wandering, though it will still swing
-- at somebody who walks into arm's reach. Shares the `blinds` slot (and so the no-re-cast rule) with the mage
-- blind family, which reaches the same primitive through arch_debuff. row.mana, row.duration, row.chance.
function verbs.blind(ctx, row)
  local mana = row.mana or 300
  if not ctx:enoughMana(mana) then return false end
  if not ctx:canHold("blinds") then return false end   -- the target first, free, before the roll (see arch_debuff)
  local ch = row.chance or 75
  if ch < 100 and not ctx:roll(ch) then ctx:debitMana(mana); ctx:say("Something went wrong."); return true end
  if not ctx:holdTarget("blinds", row.duration or 10000, false, true, 0) then return false end
  ctx:debitMana(mana)
  return true
end

-- =========================================================================================================
-- AREA (4-way) spells: the two ladders that hit the four tiles around you instead of a target.
--   mage  zap  -- Erupt / Ion Charge / Explode / Electrocute / Tempest (+ 3 alignment reskins each)
--   poet  heal -- Vital Spark / Anoint / Remedy / Heaven's Kiss (+ 3 each)
-- Classified in C# (Content.AreaSpellFor, which also carries the real per-family mana the formula export
-- couldn't see), so ctx.amount is the spell's own evaluated damage/heal and ctx.mana its cost.
--
-- The ORDER here is RTK's and it matters: the mana goes first, the sweep second, and the "You cast X." line
-- (printed by HandleCast on a true return) last and unconditionally. Casting into an empty room is a real
-- cast that costs full price -- which is the behaviour being asked for, and the opposite of the single-target
-- path's "finds no target" refusal that these were wrongly falling into.
-- =========================================================================================================

function verbs.area_zap(ctx, row)
  if not ctx:enoughMana(ctx.mana) then return false end
  ctx:debitMana(ctx.mana)
  ctx:areaZap(ctx.amount)          -- 0 targets is fine; each victim gets its own animation + HP bar
  return true
end

-- The dog (subpath) 5-way fire: Fissure (lvl 70, 120 mana) and Lava Surge (lvl 99, 210 mana).
-- Head Tutor Nussan's board entry is the spec: "Ranged, targetable 5 way attack. Cast on yourself or
-- monsters. Misses sometimes if you're too far away. When cast on the target, anything on the 4 sides gets
-- hit as well, full damage. Can be cast extremely fast."
-- Same order as the 4-way ladder -- mana first, sweep second, "You cast X." last and unconditional -- so a
-- cast that range-misses still costs full price. "Extremely fast" is honoured in C# by these two carrying no
-- cast delay (Content.CastDelayMs), which leaves them on the ordinary 3/sec action budget while every other
-- zap is held to 1/sec.
function verbs.target_area_zap(ctx, row)
  if not ctx:enoughMana(ctx.mana) then return false end
  ctx:debitMana(ctx.mana)
  ctx:targetAreaZap(ctx.amount)    -- 0 hits is fine: an empty room, or a miss at range
  return true
end

function verbs.area_heal(ctx, row)
  if not ctx:enoughMana(ctx.mana) then return false end
  ctx:debitMana(ctx.mana)
  ctx:areaHeal(ctx.amount)         -- players on the four adjacent tiles; never you, never pets (RTK BL_PC)
  return true
end

-- Sage ladder (RTK Spells/common/sage.lua: share_wisdom -> mentors -> apprentices -> adepts -> sages): the
-- game's only world-wide chat channel. You type a line at the spell's ">" prompt and every player on the
-- server sees "[<your name>]: <line>". The five tiers differ ONLY in what they charge and how long they make
-- you wait (row.mana / row.duration), so one verb covers all of them.
-- Casting with nothing typed is a no-op that costs nothing -- RTK guards the same way, and the client shows
-- its own prompt, so there is nothing useful to say about it.
-- The Sage ladder's world channel. Bought a rung at a time from npcs.SageNpc (npc_dialog.lua), which owns
-- the price, the wait and the replacement rule; this owns what the spell actually DOES.
--
-- REACH IS THE WHOLE PRODUCT. Only the top rung sages everywhere. Below it the spell works in the "4.0
-- designated areas" (Mythic, Wilderness, KaMing's Encampment, carnage and events -- ctx:sageReach() == "sage"),
-- rungs 3-4 add the caster's own kingdom ("home"), and ANYWHERE ELSE THE CAST DOES NOT FAIL: it becomes the
-- Mentor spell. That is not an inference. The Dream Weaver that introduced the rule says so outright --
-- "In the towns, your Sage spells will no longer broadcast your thoughts to the Kingdom. However, you will
-- now be able to use these spells to allow your wisdom to flow to those new to the Nexus. Indeed, the spells
-- Champion, Prince Charming, Sage, and Hierophant will operate identically to the spell Mentor when you are
-- in one of the towns of the Nexus." (Eldridge, "Sage in towns") -- and tswolf repeats it per spell, "Has
-- same effect as ""Mentor"" when casted in a NON Sage Area".
--
-- THE AETHER BURNS EITHER WAY, deliberately: a player asked for exactly that to be changed and was refused --
-- "block sage and mentor spell usage in non-saging areas instead of casting Aethers (Won't be changed. Was
-- written to be like that)". So the mana and the cooldown are charged on the Mentor branch too. Do not
-- "fix" this into a free cast; it is the documented behaviour and it is why rung 5 is worth 500,000 gold.
--
-- The client prompts for the wisdom text before the server ever sees the cast (Spells.csv SplQuestion ">"),
-- so on the Mentor branch the player types their line and THEN gets Mentor's own "Who would you like to
-- mentor?" prompt. Slightly odd, and faithful: the typed text is simply not used.
--
-- See docs/common/Deferred-Work.md and Sources.csv `atlas-2002-12-25-sage`. Still not modelled: rungs 3-4
-- are really four per-nation spells each, and carnage/event areas halve the aether.
local SAGE_RUNGS = {
  share_wisdom       = 1,
  mentors_wisdom     = 2,
  apprentices_wisdom = 3,
  adepts_wisdom      = 4,
  sages_wisdom       = 5,
}

-- Does this rung reach the kingdom from where the caster stands? Rung 5 always; rungs 3-4 from a sage area
-- or their own kingdom; rungs 1-2 from a sage area only. An unknown key reads as rung 1, the strictest.
local function sage_reaches(ctx)
  local rung = SAGE_RUNGS[ctx.spellKey] or 1
  if rung >= 5 then return true end
  local where = ctx:sageReach()
  return where == "sage" or (rung >= 3 and where == "home")
end

function verbs.sage_shout(ctx, row)
  local mana = row.mana or 600
  local cd   = row.duration or 900000
  if ctx:onCooldown(ctx.spellKey) then ctx:say(ctx.spellName .. " isn't ready yet."); return false end
  if not ctx:enoughMana(mana) then return false end

  if sage_reaches(ctx) then
    if not ctx:worldShout(ctx.answer) then return false end   -- empty text: nothing said, nothing charged
    ctx:narrated()               -- the shout IS the output; "You cast Share Wisdom." on top reads as noise
  else
    ctx:mentor()                 -- out of reach: the spell IS Mentor here, and still costs the full aether
  end

  ctx:debitMana(mana)
  ctx:setCooldown(ctx.spellKey, cd)
  return true
end

-- Endear / mind control (RTK poet/endear.lua + possess_soul/charm_life/align_follower, and NPCs/endear.lua
-- that the Charm weapons proc): the faced mob becomes YOURS for row.duration, counting against your pet cap.
-- When it lapses the creature reverts to a normal world mob rather than despawning (RTK's uncast just clears
-- owner/target). Bosses and already-owned mobs refuse. row.duration is the control time, row.base the cooldown
-- (RTK setAether 6000) so you can't perma-chain it.
--
-- The control time is a ROLL, not a flat timer: uniform in [row.duration, row.durationMax] ms. All three charm
-- spells share this verb and differ only by their row -- Endear 15-20s, Fascinate 30-35s, Enthrall (the Charm
-- weapon proc, key `endear`) 40-45s. These bands are PROVISIONAL tuning pending live measurement, not archive
-- values: the archive only pins Endear's floor (RTK's flat 15000) and NexusAtlas 4.x's "15-30 Seconds" range.
-- A row with no durationMax (or one not above duration) keeps the old flat behaviour.
local function charm_duration(ctx, row)
  local lo = tonumber(row.duration) or 15000
  local hi = tonumber(row.durationMax) or lo
  if hi <= lo then return lo end
  return ctx:rollRange(lo, hi)
end

function verbs.endear(ctx, row)
  local mana = row.mana or 300
  if ctx:onCooldown(ctx.spellKey) then ctx:say("Your will is too weak."); return false end
  if not ctx:enoughMana(mana) then ctx:say("Your will is too weak."); return false end
  if not ctx:charmTarget(charm_duration(ctx, row)) then return false end
  ctx:debitMana(mana)
  if (row.base or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.base) end
  return true
end

-- NO cotw_controller verb here on purpose. RTK's cotw_controller_poet is a threat-redirect + dismiss-all
-- toggle, and BOTH halves are later-server behaviour: its threat side rides AI/threat.lua (an aggro table
-- whose callers are Druid/Monk/Spy subpath spells, GM spells and a TESTING/ file), and 4.95 Call of the Wild
-- creatures only ever leave play by being KILLED or by their own timer -- there is no dismiss. RTK itself
-- ships the spell disabled (the only cotw row with SplActive=0). Don't re-add either half.

-- Kamikaze (RTK Spells/NPCs/kamikaze.lua): detonate yourself. The blast is ceil(your CURRENT hp * 1.75), so it
-- hits hardest at full health, and you are left on exactly 10 hp whether or not it killed anything. RTK shouts
-- "Kamikaze~!" over your head first. Deliberately NOT gated on hp — dropping to 10 is the cost, not a failure.
function verbs.kamikaze(ctx, row)
  local mana = row.mana or 120
  if not ctx:enoughMana(mana) then ctx:say("You do not have enough mana.") return false end
  if not ctx.hasTarget then return false end          -- silent, free: no creature to strike (an NPC is none)
  ctx:debitMana(mana)
  ctx:talk("Kamikaze~!")
  ctx:damage(math.ceil(ctx.hp * (row.coeff or 1.75)))
  ctx:setHp(row.amount or 10)
  return true
end

-- =========================================================================================================
-- TIER-3 UTILITY / TARGET verbs (mana transfer, cleanse, revive, leap, mana battery). Classified in C#
-- (Content.Is*Spell), so they run against an EMPTY row — RTK constants are the `row.x or <default>` fallbacks
-- (add a SpellParams row later to tune). The target.* primitives all act on the PC resolved by ctx:pcTarget(),
-- which takes an aimed id only to a player on the caster's own map (Session.ResolvePcCastTarget).
-- The sixteen poet spells here (mana_steal, mana_gift, cleanse, revive) end in ctx:fxPcTarget(): the graphic of the spell's
-- own spell_effects.csv row over the target, and the row's sound from the caster. They used to send graphic 6 over the
-- caster, which is the 6 of RTK's player:sendAction(6, 20): the cast pose, which HandleCast sends. The graphics are the ones
-- matched to the 2002-03 captures of the original client (docs/4.x/Protocol.md, "Animations identified against
-- nexusatlas"; the project owner, 2026-12-29, "Original client's"), and in seven rows not the number RTK's script has: Remove
-- Magic 71 (RTK 77), Restore Balance 58 (108), Share Energy 12 (33), and the Inspiration group's four, where RTK draws none.
-- The sounds are RTK's (Spells/poet/dispell.lua, inspire.lua, inspiration.lua; resurrect.lua plays none).
-- =========================================================================================================

-- Mana Steal (RTK poet inspiration): drain a GROUP member's entire mana into your own pool (capped at your max).
-- No cast cost — the "cost" is taking their mana. Target must be in your party and not a ghost.
-- Never yourself (owner, 2026-10-11: "Refuse self"). You are in your own group whenever you have one, so the group
-- test alone let a cast at your own id through: setMana(mp + targetMana) then setTargetMana(0) on the same player
-- left you at 0 with "You cast X." (#341's review, probe P6). Mana Gift's refusal, word for word and at the same
-- point: "It doesn't work.", nothing spent (RTK inspire.lua:23-26). RTK's inspiration.lua has no self test.
function verbs.mana_steal(ctx, row)
  if not ctx:pcTarget() then return false end
  if ctx.targetIsSelf then ctx:say("It doesn't work."); return false end
  if ctx.targetIsDead then ctx:say("That cannot save them now."); return false end
  if not ctx.targetInGroup then ctx:say("They must be in your group."); return false end
  -- One step inside the target's own monitor takes all they hold and sets them to 0 (Session.ReceiveTakeAllMana);
  -- the caster gets what it took. A read here and a set to 0 after it wiped a regen beat that landed between the
  -- two, and credited the caster with mana the target lost there (#345, follow-up 4).
  local taken = ctx:takeTargetMana()
  ctx:setMana(ctx.mp + taken)              -- setMana clamps to the caster's max
  ctx:tellTarget()
  ctx:fxPcTarget()
  return true
end

-- Mana Gift (RTK poet inspire): top off ANOTHER player's mana from your own (drains you). Needs >= 30 mana to
-- attempt; gives up to their missing mana, capped by whatever you actually have.
function verbs.mana_gift(ctx, row)
  local cost = row.mana or 30
  if not ctx:pcTarget() then return false end
  if ctx.targetIsSelf then ctx:say("It doesn't work."); return false end
  if ctx.targetIsDead then ctx:say("That cannot save them now."); return false end
  if ctx.mp < cost then ctx:say("Not enough mana."); return false end
  local give = math.min(ctx.mp, ctx.targetMaxMana - ctx.targetMana)
  ctx:setMana(ctx.mp - give)
  -- An add, not a set: the target's new mana is decided inside the target's own monitor, so a regen beat that
  -- lands after the read above is kept rather than overwritten (PR #341's review, probe P4).
  ctx:addTargetMana(give)
  ctx:tellTarget()
  ctx:fxPcTarget()
  return true
end

-- Cleanse (RTK poet dispell): chance-based FULL buff/debuff wipe on a targeted player (self-castable). Success =
-- (120 + clamp(targetAC,-60,70) - floor((targetWill-casterWill)/10)) / 2, floored at 10%. 200 mana, no cooldown.
-- It keeps three rules the project owner set on 2026-10-10 for a cast at another player, on the source survey
-- (briefs/reports/dispell-sources-survey-2026-10-10.md in the coordination workspace). On 2026-10-11 he made the
-- second and third hold on yourself too ("Same rules on self"): RTK's dispell.lua and its three twins treat
-- yourself as any target, but for the target's own line (dispell.lua:53-55).
--   * Staff are exempt. A cast at a GM fizzles: "Fizzle.", nothing spent, nothing cleared. The staff test is
--     Approach and Summon's (ctx.targetIsGm, the GM roster), but a GM caster is refused too: the exemption is about
--     the target. @ban and @mute refuse a GM target whoever asks; Approach and Summon's GM pass is RTK's rule for
--     moving staff (approach.lua, summon.lua), and RTK's dispell.lua has no staff rule at all. Another player
--     only: a GM's Dispell on themselves still lands.
--   * A won roll also ends the two holds that outlive their slot entries: a Doze's sleep (with the harder next hit
--     it armed) and a venom. tswolf and the Atlas say Dispell removes all spells on the target, and RTK's
--     flushDuration ends both. flushTarget(true) does it in the same section of the target's monitor; on yourself
--     that is the monitor the cast already holds.
--   * A lost roll is RTK's (dispell.lua:37-40 and its three twins): "Something went wrong." and nothing else, no
--     cast pose and no mana. So the roll comes before the spend, and the false return keeps HandleCast's "You cast
--     X." and pose back. No era source says a Dispell could fail at all; RTK is the only one for the line and cost.
-- Only the target's own line, "<caster> casts X on you.", is for another player.
-- What a won roll ends is RTK's flushDuration() at level 0 (#443): the wards, potions, single-tier furies, stances, buffs and
-- curses on the target, and the form they wear (a morph, a guise, a uniform, a disguise). What it leaves: a spell with a
-- dispel level above 0 in Spells.csv (SplDispel: Chung Ryong's rage and Baekho's cunning), the spell waits and the weapon
-- enchant; and, where RTK does not, Propose's wait and every other fury bound to chungryong_rage below (the project owner).
-- The rule is Session.FlushDurations.
function verbs.cleanse(ctx, row)
  local cost = row.mana or 200
  if ctx.mp < cost then ctx:say("You do not have enough mana."); return false end
  if not ctx:pcTarget() then return false end
  local other = not ctx.targetIsSelf
  if other and ctx.targetIsGm then ctx:say("Fizzle."); return false end
  local armor = math.max(-60, math.min(70, ctx.targetArmor))
  local prot  = math.floor((ctx.targetWill - ctx.will) / 10)
  local rate  = math.max(10, math.ceil((120 + armor - prot) / 2))
  local won   = ctx:roll(rate)
  if not won then ctx:say("Something went wrong."); return false end
  ctx:setMana(ctx.mp - cost)
  ctx:flushTarget(true)
  if other then ctx:tellTarget() end
  ctx:fxPcTarget()
  return true
end

-- Revive (RTK poet resurrect): bring a dead/ghost player back to full health in place. 3000 mana, 8s cooldown.
-- On the living it is cast all the same and does nothing for them (the project owner, 2026-12-29, "as RTK"): the pose, the
-- graphic, the mana, the wait and the caster's "You cast X.", and no line to the target (RTK Spells/poet/resurrect.lua:14-27,
-- where only the revival itself asks target.state == 1). On a PvP map, where the caster may fight them, nothing at all, and
-- free, for the living and the dead alike (:14, :61, :108, :155, player:canPK(target); the dead by the project owner's
-- answer of 2026-12-31). RTK's canPK also counts a marked player killer on any map; this server has no such mark.
-- Yourself is a living target like any other.
function verbs.revive(ctx, row)
  local cost = row.mana or 3000
  if ctx:onCooldown(ctx.spellKey) then ctx:say(ctx.spellName .. " isn't ready yet."); return false end
  if ctx.mp < cost then ctx:say("Your will is too weak."); return false end
  if not ctx:pcTarget() then return false end
  if ctx:mapPvp(ctx.map) then return false end      -- silent, free
  local dead = ctx.targetIsDead
  ctx:setMana(ctx.mp - cost)
  ctx:setCooldown(ctx.spellKey, 8000)
  if dead then ctx:reviveTarget() end
  ctx:fxPcTarget()                         -- no sound: RTK's resurrect.lua plays none
  return true
end

-- Leap (RTK rogue race): jump up to 3 tiles in the faced direction, stopping at the last passable tile. 1 mana,
-- 80s cooldown. ctx:leap does the collision walk + the actual move, returning tiles moved (0 = nowhere to go).
function verbs.leap(ctx, row)
  local cost = row.mana or 1
  if ctx:onCooldown(ctx.spellKey) then ctx:say(ctx.spellName .. " isn't ready yet."); return false end
  if ctx.mp < cost then ctx:say("You do not have enough mana."); return false end
  if ctx:leap(row.amount or 3) == 0 then ctx:say("There's nowhere to go."); return false end
  ctx:setMana(ctx.mp - cost)
  ctx:setCooldown(ctx.spellKey, 80000)
  return true
end

-- Mana Battery (RTK invoke): trade HP for a full mana refill — costs 40% of max mana as HP (floored at 100 HP),
-- refills mana to full. Needs >= 30 mana to invoke; 22s cooldown.
-- Harden Body (RTK poet/harden_body.lua + its Death's Guard / Life's Protection / Body of Alignment reskins):
-- "Grants temporary immortality." While it runs, Session.DamageImmune makes every blow simply not land —
-- RTK's Player.removeHealthExtend returns before it computes anything. That is not a stat delta, so the
-- generic arch_buff had no BuffStat/BuffAmt to apply and these four silently did nothing but cost mana.
-- Order is RTK's and it matters: the mana goes FIRST, then the roll, so a failure still costs you the cast.
-- Success scales with armour (better armour is more negative, so -armor/3 rewards it), and the Scroll of
-- Immortality grants the same ward through item_verbs.lua's `hardenbody`.
function verbs.harden_body(ctx, row)
  if ctx.immune then ctx:say("You already cast that spell."); return false end
  if not ctx:spendMana(row.mana or 300) then return false end
  ctx:castPose()
  if not ctx:roll(50 + math.floor(-ctx.armor / 3)) then ctx:say("Something went wrong."); return false end
  ctx:setDuration(ctx.spellKey, row.duration or 12000)
  ctx:fxSelf()
  ctx:say("You cast " .. ctx.spellName .. ".")
  return true
end

function verbs.mana_battery(ctx, row)
  local minMana = row.mana or 30
  if ctx:onCooldown(ctx.spellKey) then ctx:say(ctx.spellName .. " isn't ready yet."); return false end
  if ctx.mp < minMana then ctx:say("Not enough mana."); return false end
  ctx:setHp(math.max(100, ctx.hp - math.floor(ctx.maxMp * 0.4)))
  ctx:setMana(ctx.maxMp)
  ctx:setCooldown(ctx.spellKey, 22000)
  ctx:fxSelf()
  return true
end

-- =========================================================================================================
-- CATEGORIZED STATUS layer (curses + wards). RTK's checkIfCast() cross-guards live in spellTables.lua: a cast is
-- refused if the target already carries a status in its category's BLOCK list. These relationships are RTK
-- CONSTANTS (not per-spell data), so they live here keyed by the casting status's category:
--   curses/minorcurses : own family + protections  (a protection makes you immune to curses)
--   disheartens        : own + bolsters + protections   (bolster blocks dishearten and vice-versa)
--   bolsters           : own + disheartens
--   hardarmors         : own only (independent of bolster — you CAN stack harden + bolster)
--   protections        : NONE — RTK hoche/immunity/... have no checkIfCast guard, so re-cast just refreshes
-- minorcurses collapses into curses inside ctx:hasStatus (see Session.CatFamily), so listing "curses" catches it.
local BLOCKS = {
  curses      = { "curses", "protections" },
  minorcurses = { "curses", "protections" },
  disheartens = { "disheartens", "bolsters", "protections" },
  bolsters    = { "bolsters", "disheartens" },
  hardarmors  = { "hardarmors" },
  protections = {},
}
-- Return the FIRST blocking category present on the target (via `hasFn`), or nil. Unknown categories default to
-- own-category exclusivity. `hasFn` is the caller's status check (curses check the curse target; wards their own).
local function blockedBy(hasFn, category)
  local list = BLOCKS[category]
  if list == nil then list = { category } end
  for _, cat in ipairs(list) do
    if hasFn(cat) then return cat end
  end
  return nil
end
-- (blockMsg lives up by arch_buff, its first caller -- a local declared here would be invisible there.)

-- Curse (RTK Spells/*/pestilence.lua & kin): apply a MUTUALLY-EXCLUSIVE categorized status to a curse target.
-- Blocked if the target already carries a status in this category's BLOCK list (checkIfCast) — which is what
-- makes self-pestilence a real defense (occupy your own 'curses' slot with a mild curse; row.amount is the stat
-- effect, e.g. armor +5 -> raises effective AC -> take MORE damage) AND what makes a protection curse-immune.
-- A curse in the way answers "Another spell of this type is in effect.", whichever curse it is and whoever cast it (the
-- project owner, 2026-12-29, "RTK's lines"; mage/vex.lua:25-26, mage/pestilence.lua:25-26, poet/scourge.lua:25-26,
-- NPCs/curse.lua:25-26 and kin). mage/hindrance.lua:21 and mage/ju_jak_curse.lua:21 word it "Another spell of that type
-- is already in effect."; here they say what the other curses say. The Dishearten family says that second wording
-- (curseBlockMsg below).
-- Row: mana, category (curses/disheartens/...), stat, amount, duration. Removed later by a Cure of that category.
-- curseTargetIsDead, canCurse, hasStatus and applyCurse all read the cast's one target, resolved at the first of them
-- (#343's review, F1), so the slot checked is the slot written; a target that has left since is nobody.
-- Take-hold chance per curse category. Like HOLD_CHANCE above these are OURS: RTK's curse scripts have no
-- failure roll at all, so a curse always stuck. A per-spell `chance` column in SpellParams.csv overrides.
-- Note what this interacts with: because a landed curse OCCUPIES its category slot and blocks every other
-- curse until it lapses, a miss is the only way a second attempt is even possible -- so the rate is really
-- "how often does the first cast get to decide the slot", not a damage-style dps knob.
local CURSE_CHANCE = { curses = 75, minorcurses = 85, disheartens = 80 }

-- The beat (#447): on a creature a base curse redraws its script's while_cast graphic once a creature-timer beat for as
-- long as it holds, as the subpath curses' beat does (CURSE_AROUND_BEAT_* and SOFTEN_BEAT_ANIM below): RTK's
-- mob_timer_spawns runs every 50 ms (rtk/src/map/map.c:1863) and runs mob_duratimer, which calls a duration's
-- while_cast, on one step of its 30 (rtk/src/map/mob.c:644-655, :685-686, :488-492): every 1.5 s. Each key is
-- here only because its own script's while_cast draws the graphic, read spell by spell (rtklua/Accepted/Spells/):
-- mage/pestilence.lua:51-53; mage/hindrance.lua:51-57; mage/ju_jak_curse.lua:51-57; mage/vex.lua:51-57, :128-134,
-- :205-211, :282-288; poet/scourge.lua:55-61, :136-142, :217-223, :298-304; NPCs/curse.lua:55-61; NPCs/chill.lua:57-63;
-- NPCs/corrupt.lua:55-61; NPCs/taint.lua:55-61; NPCs/forsake.lua:55-61. A key not here draws none: the Dishearten
-- family's script (poet/dishearten.lua) has no while_cast, and suppress_mage and deteriorate_poet have no RTK script
-- at all (left for the project owner, so they stay as they were). Only a creature beats from here: a player's graphic is
-- the engine's, once a second by the curse's key (Session.CurseGraphicKeys, which must name these spells too).
local CURSE_BEAT_ANIM = {
  pestilence_mage = 34, hindrance_mage = 34, ju_jak_curse_mage = 34,
  vex_mage = 34, deaths_face_mage = 34, unnatural_selection_mage = 34, flaw_mage = 34,
  scourge_poet = 34, damage_will_poet = 34, drop_guard_poet = 34, unalign_armor_poet = 34,
  curse = 34, chill = 34, corrupt = 34, taint = 34, forsake = 34,
}
local CURSE_BEAT_MS = 1500   -- RTK's creature-timer beat, as CURSE_AROUND_BEAT_MS and CREATURE_BEAT_MS

-- HOW LONG A CREATURE HOLDS IT. row.duration is the script's setDuration figure: a player holds it as clock time, an ordinary
-- creature as RTK's creature timer counts it, 1,000 off every 1.5 s, so Vex's 425,000 is 637.5 s (the project owner,
-- 2027-01-01, as RTK; rtk/src/map/mob.c:479, :644-655; World.CreatureTimerMs). A boss keeps the clock time it had (the project
-- owner, 2027-01-02, who was offered RTK's and left it). These two have
-- no RTK script, so their figure is no script's: clock time, as before.
local CURSE_CLOCK_TIME = { suppress_mage = true, deteriorate_poet = true }

-- What a refused curse says: `category` is the curse's own, `by` what is in its way. The Dishearten family has one line for a
-- Bolster and for a Dishearten in the way, whichever it is and whoever cast it (the project owner, 2026-12-29, "As RTK";
-- poet/dishearten.lua:24-31, :90-97, :156-163, :222-229; deteriorate_poet has no script and takes the family's line).
-- Session.DisheartenRefusedMsg is the same line for the engine's own refusal.
local function curseBlockMsg(category, by)
  if category == "disheartens" and by ~= "protections" then return OF_THAT_TYPE end
  return blockMsg(by)
end

-- What a curse and a Dishearten say at a dead player, after the mana is asked and before anything else is, for free (the
-- project owner, 2027-01-01, as RTK: mage/vex.lua, pestilence.lua, hindrance.lua and ju_jak_curse.lua, poet/scourge.lua,
-- NPCs/curse.lua, chill.lua, corrupt.lua, taint.lua and forsake.lua; poet/dishearten.lua). suppress_mage and deteriorate_poet
-- have no script and take their slot's line. They used to land on a ghost for their whole price. applyCurse asks again
-- inside the target's own monitor, in the step that writes, so one who dies after the look here is refused too: hence it
-- takes the mana itself, once the curse is on.
local function curseDeadMsg(category)
  return category == "disheartens" and "It doesn't work." or "That is no longer useful."
end

function verbs.curse(ctx, row)
  local mana = row.mana or 0
  if not ctx:enoughMana(mana) then return false end
  if ctx:curseTargetIsDead() then ctx:say(curseDeadMsg(row.category)); return false end
  if not ctx:canCurse() then return false end                  -- PvP-legal PC (incl self) or a creature; not an NPC
  local by = blockedBy(function(c) return ctx:hasStatus(c) end, row.category)
  if by then ctx:say(curseBlockMsg(row.category, by)); return false end
  local ch = row.chance or CURSE_CHANCE[row.category] or 100
  if ch < 100 and not ctx:roll(ch) then ctx:debitMana(mana); ctx:say("Something went wrong."); return true end
  if not ctx:applyCurse(row.category, row.stat or "", math.floor(tonumber(row.amount) or 0), row.duration or 200000,
                        CURSE_BEAT_ANIM[ctx.spellKey] or 0, CURSE_BEAT_MS, mana, not CURSE_CLOCK_TIME[ctx.spellKey]) then
    ctx:say(curseDeadMsg(row.category)); return false
  end
  return true
end

-- Ward (RTK bolster/harden_armor/hoche & kin): the BENEFICIAL twin of curse — a mutually-exclusive categorized
-- status cast on yourself or an ally (never PvP-gated; a bolster raises AC via positive `amount` in our inverted
-- convention). Protections (hoche family) carry NO stat (amount 0) — they exist only to occupy the 'protections'
-- slot so curses bounce off. Same _buffs storage + category exclusivity as curse, so a warded ally shows up when
-- an enemy's curse checks hasStatus. category -> self vs ally target and any cooldown are RTK constants (below).
-- A refused ward says OF_THAT_TYPE, the same spell or not (the project owner, 2026-12-29, as RTK): a Bolster over a Dishearten
-- or a Bolster (poet/bolster.lua:20-27, :77-84, :134-141, :191-198; Ensure and its three versions have no RTK script, share
-- the slot and take its line), a Harden Armor over a Harden Armor (mage/harden_armor.lua:24-25, poet/harden_armor.lua:23-24
-- and kin). A protection is never refused (BLOCKS).
-- A Harden Armor or a Bolster on a dead player is refused for free, after the mana is asked and before the slot is, in its
-- script's own line (GHOST_LINE; the project owner, 2026-12-31, as RTK: mage/harden_armor.lua:19-20, :81-82, :143-144,
-- :205-206, poet/harden_armor.lua:18-19, :79-80, :140-141, :201-202, poet/bolster.lua:15-16, :72-73, :129-130, :186-187).
-- Ensure and its three versions have no script to follow, so they land on the dead as before. applyWard asks again inside
-- the target's own monitor, in the step that writes, so one who dies after the look here is refused too: hence the debit
-- after it.
local WARD_SELF     = { protections = true }        -- hoche/immunity/... are self-cast (no target arg)
local WARD_COOLDOWN = { protections = 180000 }      -- RTK setAether("hoche_warrior", 180000)
local GHOST_LINE = {}
for _, k in ipairs({ "harden_armor", "thicken_skin", "shield_of_life", "elemental_armor" }) do
  GHOST_LINE[k .. "_mage"] = "That is no longer useful."
  GHOST_LINE[k .. "_poet"] = "That is no longer useful."
end
for _, k in ipairs({ "bolster_poet", "dark_armor_poet", "life_armor_poet", "armor_of_elements_poet" }) do
  GHOST_LINE[k] = "It doesn't work."
end
function verbs.ward(ctx, row)
  local mana = row.mana or 0
  local cd = WARD_COOLDOWN[row.category]
  if cd and ctx:onCooldown(ctx.spellKey) then ctx:say(ctx.spellName .. " isn't ready yet."); return false end
  if not ctx:enoughMana(mana) then return false end
  if not ctx:wardTarget(WARD_SELF[row.category] and "self" or "ally") then return false end
  local ghost = GHOST_LINE[ctx.spellKey]
  if ghost and ctx:wardTargetIsDead() then ctx:say(ghost); return false end
  if blockedBy(function(c) return ctx:wardHasStatus(c) end, row.category) then ctx:say(OF_THAT_TYPE); return false end
  if not ctx:applyWard(row.category, row.stat or "", math.floor(tonumber(row.amount) or 0),
                       protectionMs(ctx, row.duration or 60000, ctx:wardTargetIsPlayer()), ghost ~= nil) then ctx:say(ghost); return false end
  ctx:debitMana(mana)
  if cd then ctx:setCooldown(ctx.spellKey, cd) end
  return true
end

-- =========================================================================================================
-- TIER 4 — WORLD-EFFECTING layer. These spells reach outside the caster/target stat model to touch the map,
-- world entities, or persistent state, so each leans on a `world`/`tile` facade primitive (ctx:gateway,
-- ctx:summonPet, ctx:placeTrap, ctx:warp-home, ...) whose heavy engine op stays in C#. The VERB owns the
-- guards, mana/cooldown, and player-facing messages (the moddable/hot-reloadable part); the primitive does
-- the irreducible engine work. These spells are classified in C# (no SpellParams row), so they run against an
-- empty row — data-bound constants (per-kind trap mana, pet caps, gate boxes) come from the primitives via
-- ctx.spellMana / ctx.petMana / etc., not row.*. Each still falls back to its C# CastX handler if unloaded.
-- =========================================================================================================

-- Gateway (RTK common/gateway.lua): teleport to a random tile in the answered N/E/S/W gate box of the caster's
-- kingdom city. No mana (RTK only state-checks). ctx:gateway does the region/gate lookup, landing + narration.
function verbs.gateway(ctx, row)
  if ctx.isDead then ctx:say("Spirits cannot use Gateway."); return false end
  if not ctx.canWarpOut then ctx:say("It doesn't work here."); return false end
  return ctx:gateway()                                   -- reads ctx.answer; self-narrates its own arrival line
end

-- Return (RTK common/return.lua): warp home to a random tavern in your nation. 30 mana; blocked on warp-locked maps.
function verbs.return_home(ctx, row)
  local cost = row.mana or 30
  if ctx.mp < cost then ctx:say("You do not have enough mana."); return false end
  if not ctx.canWarpOut then ctx:say("That does not work here."); return false end
  ctx:setMana(ctx.mp - cost)
  ctx:returnHome()
  return true
end

-- Approach and Summon (#313; RTK common/approach.lua + summon.lua): the Mage/Rogue/Poet travel spells. The
-- player TYPES a name into the prompt ("Approach who?>" / "Summon who?>", ctx.answer). Approach takes you to that
-- person; Summon brings them to you. Two era sources agree on what they did and what they asked:
--   tswolf.com/spells/{mage,poet,rogue}.shtml (Wayback 2001-02-23 to 2001-08-21): "Approach a Person" / "Brings
--     Someone to You", 30 Mana; "Person Must be In Group and Same Server. Must also be From Same Kingdom as
--     Person."
--   nexusatlas.com/spells/{mage,poet,rogue}.php (Wayback 2002-12-30): "Brings you to a person" / "Brings a
--     person to you", Mana Cost 30, Aethers 0, Target "Type in Name"; the person must be "in an area that allows
--     approaching, citizenship in the same kingdom, and be in your group ... or else a "Fizzle" message is seen."
-- The kingdom rule here is "the same nation", two Neutrals (0) included. Read literally, the lines above leave two
-- Neutrals out; the project owner chose to allow them (#325, 2026-10-06). His ruling, not a sourced fact (same_group_and_kingdom).
-- RTK agrees on the group, the 30 mana and "Fizzle.", and adds the map checks below. Its ORDER is kept: it decides
-- which line a player reads when more than one applies ("That does not work here." comes before the later fizzles).
-- The cost, animation and sound are the spell_effects.csv rows (ctx.spellMana, ctx:fxSelf()).
-- The "area that allows approaching" is Maps.csv MapCanSummon (RTK map[m].summon, which its scripts read as
-- canSummon), through ctx:mapCanSummon: 0 is "Fizzle." at no cost. Which map counts is the project owner's ruling
-- (2026-10-06, the follow-up to #325):
--   * Approach reads the person's map, where the caster would land: RTK approach.lua checks target.canSummon,
--     and the Atlas line asks that the PERSON be in such an area.
--   * Summon reads both maps: the caster's, where the person would land (RTK summon.lua checks
--     player.canSummon), and the person's own (the Atlas line).
-- All three sit where RTK checks the flag: after the self check, before the indoor check, and so before the
-- warp-out check too. That decides the line: #325's "That does not work here." becomes "Fizzle." in three groups
-- of casts (PR #336 review, F1):
--   * Summon of a person on a map that is both no-summon and warp-locked: Guol (1111-1116), the newbie tutorial
--     fields (4711-4718), the event halls and arenas 3001-3010, the Mythic zodiac rooms (3020-3031), Judge's
--     Chambers (3051) and the halls 3683-3694. Only this group rests on where the person's-map check sits;
--     placed after the warp-out check, it would keep #325's line.
--   * Summon cast from an outdoor no-summon area, of a person on a warp-locked map. RTK's own order: summon.lua
--     checks player.canSummon (L42) before the person's warpOut (L74).
--   * Approach cast from a warp-locked map, to a person in an outdoor no-summon area. RTK's own order:
--     approach.lua checks target.canSummon (L37) before the caster's warpOut (L65).
-- A map with no Maps.csv row, or a blank cell, allows.
-- Not checked, and why:
--   * "Same Server": this is one process, so everyone is on it.
--   * RTK's hardcoded map ids (jail 666, 1228, 3010/3011/33, 3042, 3034-3039, 4259, the two Kan Shops, the 59000+
--     instances): each is a map the 4.95 client cannot render, or an indoor map the indoor check already refuses.
--   * the PK-status and PK-grudge halves of RTK's canPK: not modelled. The PvP-map half is checked.
--   * Approach's dead-caster check: HandleCast refuses a ghost's cast before any verb runs.
-- The mover lands on @approach's and @bring's tile: the first free one north, east, south or west of the other
-- person, else that person's own tile. RTK searches in facing order instead; the project owner kept this one at #325's merge
-- (2026-10-06).
-- Neither verb tells the moved person anything: RTK's scripts send them no line. One exception, Summon's: a person
-- summoned mid-exchange has the exchange cancelled, and both traders see the client's "Exchange cancelled." box,
-- as for any move (#57). The project owner kept this at #325's merge (2026-10-06), rather than have Summon fizzle on a trader.

local function travel_fizzle(ctx) ctx:say("Fizzle."); return false end

-- The two people's own standing, checked last, where RTK checks the group. The kingdom half is "the same
-- nation", Neutral (0) included. Read literally, "citizenship in the same kingdom" excludes two Neutrals, since a
-- Neutral holds no citizenship; the project owner chose to allow them (2026-10-06). A Neutral and a citizen of a kingdom, or
-- citizens of two kingdoms, still fizzle.
local function same_group_and_kingdom(ctx)
  if not ctx.targetInGroup then return false end
  return ctx.nation == ctx.targetNation
end

function verbs.approach(ctx, row)
  local mana = row.mana or ctx.spellMana
  if not ctx:enoughMana(mana) then return false end                -- "You do not have enough mana."
  if not ctx:pcTargetNamed(ctx.answer) then return travel_fizzle(ctx) end
  if ctx.targetIsSelf then return travel_fizzle(ctx) end
  -- Where the caster would land: the person's map, its size and their tile, read once and together inside their
  -- monitor, and kept for the move. Every check below is about this map, and approachTarget moves the caster to this
  -- place, not to wherever the person stands by then (Session.LuaReadApproachPlace; #345, follow-up 2).
  local there = ctx:readTargetPlace()
  if not ctx:mapCanSummon(there) then return travel_fizzle(ctx) end  -- the person's area (RTK target.canSummon)
  if ctx:mapIndoor(there) then return travel_fizzle(ctx) end
  if not ctx:mapAdmits(there, "caster") then return travel_fizzle(ctx) end
  if not ctx.canWarpOut then ctx:say("That does not work here."); return false end
  if ctx.targetIsGm and not ctx.isGm then return travel_fizzle(ctx) end
  if ctx:mapPvp(there) or ctx:mapPvp(ctx.map) then return travel_fizzle(ctx) end
  if not same_group_and_kingdom(ctx) then return travel_fizzle(ctx) end
  ctx:debitMana(mana)
  ctx:fxSelf()
  ctx:approachTarget()
  return true
end

function verbs.summon(ctx, row)
  local mana = row.mana or ctx.spellMana
  if not ctx:enoughMana(mana) then return false end                -- "You do not have enough mana."
  if not ctx:pcTargetNamed(ctx.answer) then return travel_fizzle(ctx) end
  if ctx.targetIsSelf then return travel_fizzle(ctx) end
  local here = ctx.map                                             -- where the target would land
  if not ctx:mapCanSummon(here) then return travel_fizzle(ctx) end           -- RTK player.canSummon
  if not ctx:mapCanSummon(ctx.targetMap) then return travel_fizzle(ctx) end  -- the person's area (Atlas)
  if ctx:mapIndoor(here) then return travel_fizzle(ctx) end
  if ctx.targetIsDead then return travel_fizzle(ctx) end
  if not ctx:mapAdmits(here, "target") then return travel_fizzle(ctx) end
  if not ctx:mapWarpOut(ctx.targetMap) then ctx:say("That does not work here."); return false end
  if ctx.targetIsGm and not ctx.isGm then return travel_fizzle(ctx) end
  if ctx:mapPvp(ctx.targetMap) or ctx:mapPvp(here) then return travel_fizzle(ctx) end
  if not same_group_and_kingdom(ctx) then return travel_fizzle(ctx) end
  -- The move first, then the cost: unlike every check above, it can still be refused, by a target who logged out
  -- since the lookup or who keeps opening exchanges (Session.LuaSummonTarget). A refused cast costs nothing, so
  -- the mana and the effect wait until somebody has actually moved (PR #325 review, F3). RTK debits before its
  -- warp, but RTK has no logout to race.
  if not ctx:summonTarget() then return travel_fizzle(ctx) end
  ctx:debitMana(mana)
  ctx:fxSelf()
  return true
end

-- Divination (RTK rogue/judge.lua + spy.lua): inspect a lower-level player's class/name/level/stats (spy also
-- lists their inventory). 30 mana. Judge needs a STRICTLY lower target; spy allows equal level too.
function verbs.divine(ctx, row)
  local cost = row.mana or 30
  if ctx.mp < cost then ctx:say("You do not have enough mana."); return false end
  if not ctx:pcTarget() then return false end
  local ok
  if ctx.spyMode then ok = ctx.targetLevel <= ctx.level else ok = ctx.targetLevel < ctx.level end
  if not ok then ctx:say("Target player must be lower level than you for you to use this spell."); return false end
  ctx:setMana(ctx.mp - cost)
  ctx:divine(ctx.spyMode)                                -- builds + sends the inspect popup (self-narrates)
  return true
end

-- Spot Traps (RTK warrior/watchful_eye.lua + dog/spot_traps.lua): reveal every hidden trap within 15 tiles as a
-- caster-only marker sprite. The sense-result line IS the caster narration.
function verbs.spot_traps(ctx, row)
  local cost = row.mana or ctx.spellMana
  local cd = row.duration or (ctx.spellAether > 0 and ctx.spellAether or 25000)
  if ctx.spellAether > 0 and ctx:onCooldown(ctx.spellKey) then ctx:say(ctx.spellName .. " isn't ready yet."); return false end
  if ctx.mp < cost then ctx:say("You do not have enough mana."); return false end
  ctx:setMana(ctx.mp - cost)
  ctx:setCooldown(ctx.spellKey, cd)
  ctx:fxSelf()
  local n = ctx:revealTraps()
  if n > 0 then ctx:say("You sense " .. n .. " hidden trap" .. (n == 1 and "" or "s") .. " nearby.")
  else ctx:say("You sense nothing nearby.") end
  ctx:narrated()
  return true
end

-- Filch (RTK rogue/filch.lua family): grab the item on the faced tile into your pack (coins -> purse). The bark
-- + fx play unconditionally, before looking at the floor — same as RTK.
function verbs.filch(ctx, row)
  local cost = row.mana or ctx.spellMana
  if ctx.mp < cost then ctx:say("Your will is too weak."); return false end
  ctx:setMana(ctx.mp - cost)
  ctx:fxSelf()
  ctx:talk("I'll take that")          -- RTK player:talk(2, ...) -- an over-head bubble, not a status line
  ctx:filch()
  return true
end

-- Drain (RTK rogue/drain.lua + drink_of_souls/parasite/absorb): finish off a WEAK creature and take whatever
-- life it had left. Only works on a mob at or under row.amount HP (RTK 1000) -- "drains all animals/summons
-- less than 1000 vita and gives you their remaining life". Nothing scales off the caster, so a level-99 mage
-- and a level-80 one drain identically; the yield is entirely the victim's remaining HP.
-- The drained creature always dies, whatever its armour or sleep, and two refusals come before the mana, as the scripts
-- order them: a creature more than DRAIN_REACH tiles off on either axis (drain.lua:3-6, distanceSquare), then a poisoned
-- one, by any poison and whoever's (:13-16, checkIfCast(venoms)). The project owner, 2027-01-02: "Kill, and RTK's limits".
-- The blow used to be netted by the creature's armour, so one with good armour lived, its life already the caster's, and
-- could be drained again. (A mythic boss keeps its stand at a lethal blow, this one too, as in RTK: World.TryDrain.)
local DRAIN_REACH = 6
function verbs.drain(ctx, row)
  local mana = row.mana or 60
  -- Everything here reads ONE victim, resolved once (SpellContext.Victim). Only a creature is asked these two: an id that
  -- names none, a player, or an NPC (which no blow can hurt) is no victim, and hears the last line below.
  if ctx.hasTarget then
    if ctx.victimDistance > DRAIN_REACH then ctx:say("Target is too far away!"); return false end
    if ctx:victimHasStatus("venoms") then ctx:say("It doesn't work."); return false end
  end
  if not ctx:enoughMana(mana) then ctx:say("Your will is too weak."); return false end
  -- The blow, the mana, the caster's gain and the kill, in one step (Session.LuaDrain).
  if not ctx:drain(row.amount or 1000, mana) then ctx:say("It doesn't work."); return false end
  return true
end

-- Set Trap (RTK rogue/set_X_trap.lua + set_trap.lua dispatcher): place a hidden hazard on your own tile. Which
-- kind/level/mana is data-bound (per trap), so the primitive resolves it from the spell (or the typed answer for
-- the dispatcher) and owns the mana debit; the verb is just the entry point + fallback boundary.
function verbs.set_trap(ctx, row)
  return ctx:placeTrap()                                 -- resolves kind+mana, checks level/mana, places + fx
end

-- Bladestorm Trap (RTK rogue/bladestorm_trap.lua): place a hidden trap that detonates a facing-cone AoE when
-- a creature steps on it, or a player on a PvP map, and drains the caster 5,000 mana a second while it stands
-- (World.Bladestorm). 1520 mana, 125s cooldown, 21s lifetime (RTK constants; tunable via a row later).
function verbs.bladestorm(ctx, row)
  local cost = row.mana or 1520
  if ctx:onCooldown(ctx.spellKey) then ctx:say(ctx.spellName .. " isn't ready yet."); return false end
  if ctx.mp < cost then ctx:say("You do not have enough mana."); return false end
  ctx:setMana(ctx.mp - cost)
  ctx:setCooldown(ctx.spellKey, row.duration or 125000)
  ctx:placeBladestorm(row.amount or 21000)
  ctx:fxSelf()
  return true
end

-- Pet Summon (RTK Poet "Call of the Wild"): spawn a real owned world mob one tile ahead (or on your tile if
-- blocked), expiring in 300s. Mana/cooldown/mob are data-bound (per pet spell) so come via ctx.pet*.
function verbs.pet_summon(ctx, row)
  if ctx.petCooldown > 0 and ctx:onCooldown(ctx.spellKey) then ctx:say(ctx.spellName .. " isn't ready yet."); return false end
  if ctx.petMana > 0 and ctx.mp < ctx.petMana then ctx:say("Not enough mana."); return false end
  if ctx.petCount >= ctx.petCap then ctx:say("You cannot summon any more creatures right now."); return false end
  if not ctx:summonPet() then ctx:say("Something went wrong."); return false end
  if ctx.petMana > 0 then ctx:setMana(ctx.mp - ctx.petMana) end
  if ctx.petCooldown > 0 then ctx:setCooldown(ctx.spellKey, ctx.petCooldown) end
  return true
end

-- Morph (RTK disguise family): reskin the caster to an animal look for a duration, visible to self + peers. The
-- look/female-look/mana/duration are resolved in C# (answer-dispatched forms) and staged before the verb runs;
-- ctx.morph* read that staged plan.
function verbs.morph(ctx, row)
  if ctx:morphActive() then ctx:say("You already cast that spell."); return false end
  if ctx.mp < ctx.morphMana then ctx:say("You do not have enough mana."); return false end
  ctx:setMana(ctx.mp - ctx.morphMana)
  ctx:applyMorph()
  return true
end

-- Propose (RTK common/propose.lua): a marriage proposal — kicks off a scripted async dialog (ask beloved's name,
-- then prompt them). No mana; the real outcome resolves asynchronously. Blocked if already engaged/married.
-- A 20-minute wait from the cast, which RTK's script intends and this port enforces (owner, 2026-10-21, and again
-- for #358: "Keep the saved 20-minute limit as built"). propose.lua:11-12 sets setDuration and setAether, both
-- 1200000, at the cast, before the name is even asked. RTK never applies it: line 12 is a dot call
-- (player.setAether), so RTK's binding gets no player and does nothing (sl.c, typel_boundfunc), and its engine's
-- cast refusal reads only aethers (clif.c, "Wait %d second(s) for aethers to settle."), not line 11's duration.
-- Here the spell stays in the book until the beloved says "yes" (Session.PromptProposal), and this wait is what
-- keeps a proposer from asking again at once, or asking two people at the same moment. Checked first, where RTK's
-- engine would check an aether; the line is this file's own for a verb's aether. Set at the cast, so a name never
-- typed, or a refused one, costs the wait, as the script's order has it.
-- Two halves (PR #358 review, F1), and a cast is refused while either is running. setDuration is a status flag the
-- row captures and the arrival restores, as Baekho's Cunning and Harden Body set it and the warrior strikes read the
-- Black Potion's; it runs on clock time, logged off too. The aether is saved with the character as time left, as every
-- wait is, so it also survives a relog and runs down only while the proposer is logged in. A death or @dispel clears
-- the duration (they clear every status flag) but not the aether, so the aether half holds the 20 minutes across a
-- death and a relog together; and since it runs only while logged in, it is the half that decides how long the wait is.
-- A won Dispell clears neither half (#443, the project owner's one exception to RTK's flush).
local PROPOSE_AETHER = 1200000
function verbs.propose(ctx, row)
  if ctx:onCooldown(ctx.spellKey) or ctx:hasDuration(ctx.spellKey) then
    ctx:say(ctx.spellName .. " isn't ready yet."); return false
  end
  if ctx:hasLegend("engaged") or ctx:hasLegend("married") then
    ctx:forgetSpell()
    ctx:say("You are already committed to someone else!")
    return false
  end
  ctx:setDuration(ctx.spellKey, PROPOSE_AETHER)
  ctx:setCooldown(ctx.spellKey, PROPOSE_AETHER)
  ctx:propose()                                          -- fires RunProposeAsync; the cast anim plays regardless
  return true
end

-- Mentor (RTK common/mentor.lua): offer mentorship to a nearby low-level player, or culminate one already
-- running. Like propose, the whole exchange is a scripted async dialog and the outcome lands later; the
-- level windows and the "already mentored" guards live on the C# side because both parties must be tested.
function verbs.mentor(ctx, row)
  ctx:mentor()
  return true
end

-- =========================================================================================================
-- COMBAT STRAYS — physical facing-tile strikes (not archetype casts). Both hit whatever mob is directly in
-- front of the caster; the engine ops (swing damage, armor-net, overkill splash, teleport) stay C# primitives.
-- =========================================================================================================

-- Sacrifice strikes (RTK rogue/lethal_strike + desperate_attack, warrior/berserk + whirlwind & reskins): trade
-- the caster's OWN pre-cast HP/MP for one oversized facing-tile hit. Damage, mana, cooldown, and post-hit HP
-- cost all differ by family (ctx.sacrificeFamily); Baekho's Rage adds x1.5 to the warrior pair.
--
-- OVERKILL — the damage the killing blow did not need — is spent differently by class, and BOTH mechanisms
-- are ERA-GATED OFF at our 2001-07-09 target date, because both were added to the live game years later:
--   * ctx:overflow  warrior, 2007-04-10 — splashes it onto the tiles around the TARGET (era warrior_overflow)
--   * ctx:backflow  rogue,   2008-09-18 — refunds it to the caster as vita+mana  (era rogue_overkill)
-- Both primitives self-gate in C# (Session.LuaOverflow / LuaBackflow), so calling them unconditionally here
-- is correct: at an era that has them they fire, otherwise they are no-ops and the strike is a plain one-tile
-- hit. Do NOT add an era check here — the gate is deliberately not script-liftable. See Server/Era.cs.
--
-- ORDER: the strike's own HP/MP cost is charged BEFORE the refund. The rogue-board doc's arithmetic only
-- works this way round (LS takes 50% vita then overkill refills 50%; DA zeroes mana then overkill refills to
-- half). Refunding first — which this used to do — halved LS's refund and wiped DA's mana refund entirely.
--
-- NOTE: casting at empty air still spends the mana + arms the cooldown (RTK), but costs no HP (nothing landed).
-- An NPC in front is empty air too (ctx:sacFrontMob answers false for one): no blow can hurt it, and RTK's strikes
-- look for a BL_MOB only. So it costs the mana and aether, the swing and the shout, and strikes nothing: no HP cost,
-- and no overkill to splash or refund at a later era (owner, 2026-10-19).
--
-- FOCUSED BLOW and SIEGE (#328; owner, 2026-10-21, decision sheet item 6). RTK has no script for either, so their
-- numbers are the Nexus Atlas pages': Focused Blow "Takes 2/3 of current Vita in a Strong Attack. The attack does 2
-- times current vitality in damage at 0 AC", Mana Cost 3,000, Aethers 38 Seconds (live rogue page); Siege "leaves the
-- caster with 25% vita left. Damage to target is 1.875 times current vitality plus 0.5 current mana at 0 AC", Mana
-- Cost 8,000, Aethers 43 Seconds (live warrior page, fetched 2026-10-21). Siege's three alignment names run the same
-- branch, and so do Focused Blow's (Burial dance, Flowing energy, Freeform; owner, 2026-10-24, decision sheet item 7).
-- Before this both fell to the `else` arms: 60 mana, a 60 s wait, 0 damage (raised to 1) and no vita cost.
-- Their overkill still takes the ctx:overflow arm below, unchanged. That is off at our date; whether Focused Blow, a
-- rogue strike, refunded or splashed at a later era no source says, so it is left for that era's own decision.
function verbs.sacrifice(ctx, row)
  local fam = ctx.sacrificeFamily
  local mana, aether
  if     fam == "LethalStrike"    then mana, aether = 120, 23000
  elseif fam == "DesperateAttack" then mana, aether = 60, 11000
  elseif fam == "Berserk"         then mana, aether = 60, 12000
  elseif fam == "Whirlwind"       then mana, aether = 120, (ctx.alignment == 0 and 30000 or 25000)
  elseif fam == "FocusedBlow"     then mana, aether = 3000, 38000
  elseif fam == "Siege"           then mana, aether = 8000, 43000
  else                                 mana, aether = 60, 60000 end

  if ctx:onCooldown(ctx.spellKey) then ctx:say(ctx.spellName .. " isn't ready yet."); return false end
  if ctx.mp < mana then ctx:say("You do not have enough mana."); return false end

  local preHp, preMp = ctx.hp, ctx.mp
  -- Chin-Baek-Ho-Ryung: the Black Potion's 10s ward, x1.5 on Berserk and Whirlwind (RTK berserk.lua:45,
  -- whirlwind.lua:38). This used to read ctx.baekhoRage -- Baekho's RAGE, which is baekhos_rage_rogue, a
  -- ROGUE fury, on two warrior-only strikes. The bonus could therefore never fire. Different Baekho.
  local baekho = ctx:hasDuration("chin_baek_ho_ryung")
  local damage
  if     fam == "LethalStrike"    then damage = math.ceil(preHp / 2) + math.ceil(preMp * 2.5)
  elseif fam == "DesperateAttack" then damage = preHp + preMp
  elseif fam == "Berserk"         then damage = math.ceil(preHp * 0.75)
  elseif fam == "Whirlwind"       then damage = math.ceil(preHp * (ctx.alignment >= 2 and 1.525 or 1.75))
  elseif fam == "FocusedBlow"     then damage = preHp * 2
  elseif fam == "Siege"           then damage = math.ceil(preHp * 1.875) + math.ceil(preMp * 0.5)
  else                                 damage = 0 end
  if (fam == "Berserk" or fam == "Whirlwind") and baekho then damage = math.ceil(damage * 1.5) end

  ctx:setMana(ctx.mp - mana)                             -- spent even if nothing is in front (RTK)
  ctx:setCooldown(ctx.spellKey, aether)

  if ctx:sacFrontMob() then
    local overkill = ctx:sacApply(damage)

    -- 1. the strike's own cost. Charged FIRST -- see the ORDER note in the header.
    local newHp
    if     fam == "LethalStrike"    then newHp = math.ceil(ctx.hp / 2)
    elseif fam == "DesperateAttack" then newHp = math.ceil(ctx.hp / 2)
    elseif fam == "Berserk"         then newHp = math.ceil(ctx.hp / 3)
    elseif fam == "Whirlwind"       then newHp = (ctx.alignment >= 2 and math.ceil(ctx.hp * 0.10) or 10)
    elseif fam == "FocusedBlow"     then newHp = math.ceil(ctx.hp / 3)      -- takes 2/3, keeps a third
    elseif fam == "Siege"           then newHp = math.ceil(ctx.hp * 0.25)   -- leaves 25%
    else                                 newHp = ctx.hp end
    ctx:setHp(newHp)
    if fam == "DesperateAttack" then ctx:setMana(0) end

    -- 2. then spend the overkill. Both branches no-op outside their era (see header).
    if overkill > 0 then
      if fam == "LethalStrike" or fam == "DesperateAttack" then ctx:backflow(overkill, preHp, preMp)
      else ctx:overflow(overkill) end
    end
  end   -- nothing in front: the mana and cooldown are still spent (RTK), and nothing is said
  return true
end

-- Ambush (RTK rogue/ambush.lua + reskins): leap to the far side of the faced mob (its back if it faces you,
-- else a flank) and strike. No mana, no cooldown. ctx:ambushLeap does the tile pick + teleport; if the mob's
-- back and both flanks are occupied it can't land ("finds no opening"). The strike gets the free positional
-- backstab when it lands on the blind side (Combat.IsBehindTarget).
function verbs.ambush(ctx, row)
  if not ctx:ambushMob()  then return false end       -- silent
  if not ctx:ambushLeap() then ctx:say(ctx.spellName .. " finds no opening."); return false end
  ctx:ambushStrike()
  return true
end

-- Misc / catch-all (the Utility, Summon, Teleport and Dialog archetypes — 137 of the 640 exported spells).
-- These have no numeric effect the engine can express: RTK's own scripts for them are dialog or flavour, and
-- what the server owes the player is the mana debit plus the central "You cast X." line, which HandleCast
-- prints. Spending the mana in Lua rather than C# is the whole point — it makes the cost of every one of those
-- 137 spells tunable from spell_effects.csv/SpellParams.csv without a rebuild.
function verbs.misc(ctx, row)
  local cost = row.mana or ctx.mana
  if not ctx:spendMana(cost) then return false end       -- spendMana already sent "Not enough mana to cast X."
  return true
end

-- Not castable: a spell a character can learn but whose effect no source describes, so there is nothing true to
-- run. Bound per spell by a SpellParams.csv row (its notes say why). The cast is refused silently and for free: a
-- false return before anything is spent, so ApplyCast charges no mana, arms no aether and summons nothing, and
-- HandleCast prints no "You cast X." line and plays no pose. Today only Wind master (cotw_wind_master_poet): the
-- live Nexus Atlas poet page says "Summons a ??? vita creature", RTK has no script for it and mobs.csv no
-- creature, so it routed to `misc` and charged 10 mana and an 8-minute wait for nothing (owner, 2026-10-21,
-- decision sheet item 3: not castable until a source names its creature). Its three alignment names on that page
-- (Kwi-Sin master, Ming-Ken master, Ohaeng master) are bound here the same way (decision sheet item 7, 2026-10-24).
function verbs.not_castable(ctx, row)
  return false
end

-- Ju Jak's Evocation (RTK subpath guardian spell): refills the mana pool outright and converts what you were
-- ALREADY holding into vitality, capped at a third of your maximum mana. Cast on a full pool it is a big heal;
-- cast on an empty one it is only a refill, which is why the flavour line has two forms.
-- Order matters: the vita is computed from the mana you held BEFORE the refill, or it would always pay the cap.
function verbs.jujak_evocation(ctx, row)
  local preMp = ctx.mp
  local vita  = math.min(preMp, math.floor(ctx.maxMp / 3))
  ctx:setMana(ctx.maxMp)
  if vita > 0 then ctx:setHp(math.min(ctx.maxHp, ctx.hp + vita)) end
  ctx:fxSelf()
  if vita > 0 then ctx:say("Ju Jak's fire restores your magic and " .. vita .. " vitality.")
  else               ctx:say("Ju Jak's fire restores your magic.") end
  ctx:narrated()
  return true
end

-- Hyun Moo's Revival (RTK subpath guardian spell): a SELF revive that leaves you where you fell — unlike
-- Silver Thread or the poet Resurrect family, both of which relocate you to a Shaman. Restores full vita and
-- then leaves you holding everything except the spell's cost, which is why it reads "all mana EXCEPT for
-- 10,000" in the source. Castable alive too, as a full heal; the flavour line is the only difference.
-- ctx:reviveSelf (not ctx:setHp) is what actually drops ghost form — see its doc.
function verbs.hyunmoo_revival(ctx, row)
  local cost = row.mana or 10000
  if ctx.mp < cost then ctx:say("You do not have enough mana."); return false end
  local wasDead = ctx:reviveSelf()
  ctx:setMana(math.max(0, ctx.maxMp - cost))
  ctx:fxSelf()
  ctx:say(wasDead and "Hyun Moo returns your life." or "Hyun Moo restores you.")
  ctx:narrated()
  return true
end

-- Mend Equipment (RTK "Luster return"/"Spirit Salvation" reskins): repairs whatever sits in the FIRST pack
-- slot back to full durability. The first-slot rule is RTK's, not a simplification — the spell has no target
-- wire arg, so the slot IS the selection. Every refusal is its own line because the player otherwise has no
-- way to tell "wrong slot" from "already fine".
function verbs.mend_equipment(ctx, row)
  local slot  = row.amount or 0                          -- 0-based; tunable in case a reskin ever reads another slot
  local cost  = row.mana or (ctx.spellMana > 5 and ctx.spellMana or 50000)
  local state = ctx:packSlotState(slot)
  local name  = ctx:packSlotName(slot)

  if state == "empty"    then ctx:say("You have nothing in the first pack slot.");      return false end
  if state == "notgear"  then ctx:say(name .. " cannot be repaired.");                  return false end
  if state == "perfect"  then ctx:say("Your " .. name .. " is already in perfect repair."); return false end
  if not ctx:spendMana(cost) then return false end

  ctx:repairPackSlot(slot)
  ctx:say("Your " .. name .. " is restored to perfect condition.")
  ctx:narrated()
  return true
end

-- Chung Ryong's Rage: the one fury that CLIMBS. Recasting inside its window steps you 1 -> 6, each tier
-- costing more mana, multiplying the swing harder and hardening your armour (`ac` is an AC DELTA, so it is
-- NEGATIVE — more AC means more damage taken); letting it lapse charges a vita price
-- (applied by the engine's regen tick, which is why the TIER is recorded in C# rather than kept here).
--
-- THE WINDOW IS FIXED AND IT IS SET ONCE. RTK's chung_ryongs_rage.lua arms `setDuration(..., 938000)` in its
-- first-cast branch ONLY; every tier-up branch resets the AETHER (`setAether`, the 120s recast gate) and
-- nothing else. So one run is 938s no matter how you climb it: 120s per step means tier 6 lands at t=600s and
-- you hold it for the remaining ~5.6 minutes, then it wears out and takes its vita. Renewing does NOT extend
-- the run — the fury always ends in the drain, which is the whole shape of the spell. That is why the climb
-- passes durMs = 0 below (the engine reads it as "keep the deadline you already have").
--
-- The 938000 could not come from spell_effects.csv: the RTK export only ever captured durations that lived in
-- a TABLE, and this one is a `local duration` inside the script — the same class of drop as the in-script
-- spell costs. It sat at a made-up 135000 (barely longer than the aether, so the climb was nearly impossible)
-- until this was checked against RTK directly. The tier numbers below are NOT RTK's — they are Warrior Tutor
-- SoulHunter's board post (6/9/12/18/27/81, era-matched 2001-02); RTK's 8/14/20/26/36/81 is a later rebalance.
-- This table is the whole balance surface — edit it and !reload, no rebuild.
--
-- The `msg` strings are the CLIENT'S OWN, transcribed from the Nexus Atlas npcsubpath page (snapshot
-- 2003-08-22, the one whose multipliers are still the era-correct 6/9/12/18/27/81 -- later snapshots carry
-- the 8/14/... rebalance and are the wrong era for us). Note "grows IN you", which is what the archive and
-- the player both report; RTK's Lua says "within you" and is the paraphrase. The bracketed "[Rage N]" is
-- RTK's, kept because the buff box shows only the spell name -- this line is now the only tier readout.
local CHUNG_RYONG_RAGE = {
  { mult = 6,  mana =   2000, ac =   0, msg = "You cast Chung Ryong's rage." },
  { mult = 9,  mana =   7200, ac =   0, msg = "Chung Ryong's power grows in you." },
  { mult = 12, mana =  16200, ac =  -5, msg = "Great rage inspires you." },
  { mult = 18, mana =  28800, ac = -15, msg = "Your body trembles with incredible strength." },
  { mult = 27, mana =  64800, ac = -30, msg = "You enter a mindless frenzy." },
  -- tier 6 wear-out leaves you at 1 vita/mana
  { mult = 81, mana = 145800, ac = -50, msg = "Your body is torn apart with Chung Ryong's power." },
}
local CR_RAGE_DURATION_MS = 938000                        -- RTK `local duration = 938000`, first cast only

-- THE CLIMBING FURIES' LADDERS (the PC-subpath plan's V-rage). RTK's Crossing swords (Do), Sonhi rage (Barbarian) and
-- Spirit of war (Chongun) are copies of RTK's Chung ryong rage, each its own script with its own lines and graphic and
-- all three with the same numbers (RTK Spells/Subpaths/Do/crossing_swords.lua, Barbarian/sonhi_rage.lua,
-- Chongun/spirit_of_war.lua). A SpellParams.csv row binds each to chungryong_rage and names its ladder in `category`;
-- a row with none (Chung Ryong's own) climbs CHUNG_RYONG_RAGE above exactly as it always has. That binding is also what
-- makes a fury outlast a won Dispell (Session.ClimbingFuryRow; the project owner, 2026-12-23). The row's `duration` is
-- the run, armed by the first cast only; the wait is the spell's spell_effects.csv aether, as Chung Ryong's is.
--   * tiers: mult (the whole-swing rage), mana, and ac (an AC delta, RTK's sign: more AC is more damage taken, as
--     Session.Items.cs's ARMOR SIGN note keeps it). rtk_rage's climb costs defence: the scripts' recast adds armor 5 a
--     tier from tier 2 (crossing_swords.lua's `player.armor + armor`), RTK multiplies a blow by 1 + armor / 100
--     (Scripts/magicDamage.lua), and its calcStat runs recast every time it recomputes (rtk/src/map/pc.c), so a
--     tier-6 caster takes 25 AC more damage, as the script has it (#407's review, F1). Chung Ryong's own table keeps
--     its tutor-sourced hardening (negative), which predates this ladder.
--   * gated: a cast inside the wait is refused ("<name> isn't ready yet."), as RTK's engine refuses one inside its
--     aethers before the script runs. Both ladders are gated. Chung Ryong's was not until the project owner's word of 2026-10-26
--     (Q16, "As RTK"): it armed its 120 s wait and nothing checked it, so a climb could run 1 to 6 back to back.
--   * weak: the line for too little mana. Chung Ryong's is ctx:enoughMana's "You do not have enough mana.".
--   * top: what a cast at the top tier does. "hold": nothing, silently and for free (the scripts have no branch for
--     it). "say": the ladder's topLine, for free (Spy's Skill up, whose script has that branch). Chung Ryong's ladder
--     casts its top tier again, as it always has.
--   * A ladder's tiers may carry their own msg (Chung Ryong's do); otherwise each spell's own six lines are
--     RAGE_LINES[its key], shown after "[Rage N] ", or after "[<label> N] " for a ladder that names a label.
--   * A climb continues only the fury it climbed: on a row ladder, the running fury must be this spell
--     (ctx.rageName), else the cast starts at tier 1, as the scripts' hasDuration(<own key>) reads it.
-- What a lapsed climb costs in vita is the engine's, looked up by the same ladder name (Session.ChungRyongRageWearOff).
local RAGE_LADDERS = {
  chung_ryongs_rage = { tiers = CHUNG_RYONG_RAGE, gated = true, top = "again" },
  rtk_rage = {
    gated = true, weak = "Your will is too weak.", top = "hold",
    tiers = {
      { mult = 6,  mana =   3000, ac =   0 },
      { mult = 9,  mana =  10000, ac =   5 },
      { mult = 12, mana =  22000, ac =  10 },
      { mult = 18, mana =  38000, ac =  15 },
      { mult = 27, mana =  78000, ac =  20 },
      { mult = 50, mana = 150000, ac =  25 },
    },
  },
}

-- Each row-ladder fury's own lines, tier 1 to 6, as its script words them. Crossing swords' first line names Chung
-- Ryong's rage: the script's own line, copied with the body (Sonhi rage's has the same slip), kept as RTK has it.
local RAGE_LINES = {
  crossing_swords = {
    "You cast Chung Ryong's rage.",
    "Crossing swords grows within you.",
    "Crossing swords inspires you.",
    "Your body trembles with incredible strength.",
    "You enter a mindless frenzy.",
    "Your body is torn apart with Crossing swords.",
  },
  -- Sonhi rage (Barbarian; RTK Subpaths/Barbarian/sonhi_rage.lua). Its first line names Chung Ryong's rage too, as the
  -- script words it; kept as RTK has it (the project owner, 2026-10-30, Q4: "Yes, as RTK").
  sonhi_rage = {
    "You cast Chung Ryong's rage.",
    "Sonhi's rage grows within you.",
    "Sonhi's rage inspires you.",
    "Your body trembles with incredible strength.",
    "You enter a mindless frenzy.",
    "Your body is torn apart with Sonhi's rage.",
  },
}

function verbs.chungryong_rage(ctx, row)
  local name   = row.category or "chung_ryongs_rage"
  local ladder = RAGE_LADDERS[name]
  if not ladder then error("no rage ladder named '" .. tostring(name) .. "' for " .. ctx.spellKey) end
  local tiers  = ladder.tiers
  if ladder.gated and ctx:onCooldown(ctx.spellKey) then ctx:say(ctx.spellName .. " isn't ready yet."); return false end
  -- Climb from the live tier; if the fury has already lapsed (or never ran) start fresh at 1.
  local climbing = ctx.rageActive and (row.category == nil or ctx.rageName == ctx.spellName)
  local base = climbing and ctx.crRageTier or 0
  if base >= #tiers and ladder.top == "hold" then return false end   -- silent, free: the top tier holds
  if base >= #tiers and ladder.top == "say" then ctx:say(ladder.topLine); return false end   -- its line, free
  local tier = math.min(base + 1, #tiers)
  local t    = tiers[tier]
  local line = t.msg or (RAGE_LINES[ctx.spellKey] or {})[tier]
  if not line then error("no [Rage " .. tier .. "] line for " .. ctx.spellKey) end

  if ladder.weak then
    if ctx.mp < t.mana then ctx:say(ladder.weak); return false end
  elseif not ctx:enoughMana(t.mana) then return false end  -- sends its own "not enough mana" line
  ctx:debitMana(t.mana)
  -- durMs 0 on a climb: keep the run's existing deadline (RTK never re-arms it). Only a fresh cast starts one.
  ctx:setCrRage(tier, t.mult, t.ac, base > 0 and 0 or (row.duration or CR_RAGE_DURATION_MS))
  ctx:setCooldown(ctx.spellKey, ctx.spellAether > 0 and ctx.spellAether or 120000)
  ctx:fxSelf()
  ctx:say("[" .. (ladder.label or "Rage") .. " " .. tier .. "] " .. line)
  ctx:narrated()                                          -- this line REPLACES the central "You cast X."
  return true
end

-- Generic fallback: the ~266 spells the RTK formula export never covered have no spell_effects row at all, so
-- there is no archetype and no formula — only the keyword classifier's guess at what the spell is FOR
-- (ctx.effectKind). Power is a flat stat read, deliberately crude; this is the "we don't know this spell, do
-- something defensible" path, and it stays cheap on purpose. The 5-mana floor and the unaligned graphics
-- (heal 5/4, zap 4/56) are the engine's long-standing defaults, now editable here.
function verbs.generic(ctx, row)
  local cost  = row.mana or 5
  local power = math.max(1, 1 + ctx.will * 4 + ctx.grace * 3)
  local kind  = ctx.effectKind

  if kind == "damage" then
    -- hasDamageTarget, not hasTarget: the latter resolves MOBS only and would refuse a legal self-zap
    -- (unaimed in a PvP map resolves to you) before the damage path ever saw it. It reads the victim the blow
    -- strikes, so an NPC (which no blow can hurt) is no target here either.
    if not ctx.hasDamageTarget then return false end  -- silent
    if not ctx:spendMana(cost) then return false end
    ctx:fxRawTarget(4, 56)                                -- generic unaligned zap
    ctx:damage(power)                                     -- HP bar, death + exp are the engine's job
    return true
  end

  if not ctx:spendMana(cost) then return false end
  if kind == "heal" then
    ctx:setHp(math.min(ctx.maxHp, ctx.hp + power))
    ctx:fx(5, 4)                                          -- generic unaligned heal
  end
  -- "buff"/"other": mana is spent and HandleCast prints "You cast X." — nothing else is known about them.
  return true
end

-- =========================================================================================================
-- PC-SUBPATH DAMAGE SPELLS (RTK rtklua/Accepted/Spells/Subpaths/): Assassinate (Spy), Ki strike (Do), Hailstorm and
-- Ice bombardment (Geomancer), Phoenix flames (Shaman), Earth strike, Nature's smite and Lightning storm (Druid).
-- The project owner, 2026-10-22 ("the nine subpath spells get their RTK scripts") and 2026-10-24 (decision sheet item 18). They
-- have no spell_effects archetype, so they fell to `generic` above: 5 mana for 1 + 4*Will + 3*Grace at a creature.
-- Each is bound by its SpellParams.csv row, which carries its numbers; each verb below is the shape of one RTK
-- script, in that script's order. The graphic and sound over a victim are the spell's spell_effects.csv row, a
-- Utility row, so the cast takes no cast delay, as it took none before. RTK is weight 0 for balance; these numbers
-- are its scripts' by that decision.
--
-- Where the port parts from the scripts, on purpose:
--   * A cast aimed at a player the caster may not attack (off a PvP map, yourself included) is refused before
--     anything is spent: "You can't attack that target." and nothing else, the #351/#356 rule (sheet item 18).
--     RTK's Earth strike and Nature's smite spend their 600 mana first; that is not ported. Phoenix flames and
--     Lightning storm aim at nobody: like RTK they pass over a player they may not attack and strike the rest.
--   * A wait is checked first, with this file's own line, and armed under the spell's own key. Phoenix flames'
--     script arms `phoenix_flame`, a key no spell has, so its 1 s wait never held; here it is `phoenix_flames`.
--   * A player struck reads the engine's one line for every spell, "<caster> hits you with <spell>.", where the
--     scripts word it each their own way. Phoenix flames' says "casts Hailstorm on you", a copy slip.
--   * RTK waives Assassinate's mana and wait for a GM; no verb here waives anything for staff.
--   * Deflect. RTK's engine rolls it only for a cast with a target, free, before the script (clif_parsemagic), and
--     never for a self-cast (type 5) spell, though its table gives canfail 1 to most of these. So Assassinate's and
--     Phoenix flames' Spells.csv rows carry SplCanFail 0, which every deflect roll here reads first. The aimed spells
--     roll it at the blow, after the spend, so a deflect costs what a cast that lands costs (the server's rule for
--     every spell, kept by the project owner on 2026-10-24): Earth strike and Nature's smite inside ctx:damage after the 600, and
--     Ki strike and Ice bombardment through ctx:deflected() after the mana and Ki strike's wait, then strike nothing,
--     neither the target nor its four sides. Theirs is RTK's roll at whatever they strike: a creature by its protection
--     and its Will over the caster's, a player on a PvP map by their Will over the caster's (RTK adds a player's
--     protection too, a stat players here do not have), never the caster. Hailstorm shares their verb but carries
--     SplCanFail 0, as RTK's table does, so it is never deflected. Lightning storm's sweep rolls none.
-- Control flames (Druid) is not here: its acorn-drop hook is the Druid region's (flame_window, at the end of this
-- file), on the drop hook in the item-drop path (Session.RunDropHooks).
-- =========================================================================================================

-- The reach RTK's Earth strike, Nature's smite and Lightning storm test with distanceSquare(player, target, 10):
-- 10 tiles on the larger axis. The scripts' own note: "maximum 10 tiles away in either direction (verified on NTK)".
local SUBPATH_REACH = 10

-- RTK's damage line for six of the scripts: base + level*coeff + floor((will + 1) / 2 * willcoeff), from the
-- caster's effective Will. Earth strike wraps it in math.ceil, which an integer leaves as it is.
local function subpath_amount(ctx, row)
  return (row.base or 0) + ctx.level * (row.coeff or 0) + math.floor((ctx.will + 1) / 2 * (row.willcoeff or 0))
end

-- True, with the refusal said, while the spell's own wait (row.duration) runs. RTK's engine refuses a cast inside
-- its aethers before the script runs (clif_parsemagic), so this is every verb's first question.
local function subpath_waiting(ctx, row)
  if (row.duration or 0) > 0 and ctx:onCooldown(ctx.spellKey) then
    ctx:say(ctx.spellName .. " isn't ready yet.")
    return true
  end
  return false
end

-- Assassinate (Spy; RTK Subpaths/Spy/assassinate.lua). The faced creature, or the faced player on a PvP map, takes
-- ceil(coeff*vita + amount*mana) of the caster's own vita and mana as they stand before the spend, `flat` times
-- that on a `chance`% critical, and the caster keeps 2/3 of their vita (rounded up) only when it struck. The mana
-- and the wait go whatever stands there: at nothing, or at an NPC (no blow can hurt one, and RTK's strike looks for
-- a BL_MOB only), it is still a cast, as the script's own note says. Row: mana 4000, duration 50000, coeff 0.25,
-- amount 1.25, chance 5, flat 5.
function verbs.assassinate(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  local nothing = ctx.victimIsNpc or not ctx.hasDamageTarget or ctx.castAtNothing
  if not nothing and not ctx:canStrike() then return false end    -- a player it may not strike: free, with its line
  local damage = (row.coeff or 0) * ctx.hp + (row.amount or 0) * ctx.mp   -- before the spend, as the script reads it
  if ctx:roll(row.chance or 0) then damage = damage * (row.flat or 1) end
  ctx:debitMana(mana)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  if nothing then return true end
  ctx:setHp(math.ceil(ctx.hp * 2 / 3))
  ctx:damage(math.ceil(damage))
  return true
end

-- Ki strike (Do), Hailstorm and Ice bombardment (Geomancer) (RTK Subpaths/Do/ki_strike.lua,
-- Subpaths/Geomancer/hailstorm.lua and ice_bombardment.lua, one body): the target and whatever stands on its four
-- sides take subpath_amount each, a player only on a PvP map. An id that names nobody, or an NPC, casts nothing,
-- silently and for free: RTK's engine runs the script only for a target it found (clif_parsemagic). The sweep is
-- the 5-way primitive the dog fire and the Inferno ladder share (ctx:targetAreaZap), with its 10-tile reach. The
-- sweep rolls no deflect, so the verb rolls RTK's (ctx:deflected(), SplCanFail rows only: Ki strike and Ice
-- bombardment) once, at the target, creature or player, after the spend: deflected, the cast keeps its cost and
-- strikes nothing. Row: mana, base, coeff, willcoeff, and duration for Ki strike's 7 s wait (the Geomancer pair has
-- none).
function verbs.splash_strike(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  if ctx.victimIsNpc or ctx.castAtNothing then return false end   -- silent, free: nothing to strike
  local mana = row.mana or 0
  if not ctx:enoughMana(mana) then return false end                -- "You do not have enough mana."
  if not ctx:canStrike() then return false end                     -- a player it may not strike: free, with its line
  ctx:debitMana(mana)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  if ctx:deflected() then ctx:say("Your magic has been deflected."); return true end
  ctx:targetAreaZap(subpath_amount(ctx, row))                      -- 0 struck is still a cast
  return true
end

-- Phoenix flames (Shaman; RTK Subpaths/Shaman/phoenix_flames.lua): whatever stands on the caster's four sides takes
-- subpath_amount each, a player only on a PvP map, through the 4-way primitive the mage zap ladder uses
-- (ctx:areaZap). Mana first, then the sweep, so a cast into an empty room still costs, as the script orders it.
-- Row: mana 880, base 1030, coeff 3, willcoeff 3, duration 1000 (its wait, under its own key).
function verbs.ring_strike(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if not ctx:enoughMana(mana) then return false end                -- "You do not have enough mana."
  ctx:debitMana(mana)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:areaZap(subpath_amount(ctx, row))
  return true
end

-- Earth strike and Nature's smite (Druid; RTK Subpaths/Druid/earth_strike.lua and natures_smite.lua, one body but
-- the name): the target takes subpath_amount, a player only on a PvP map. Beyond SUBPATH_REACH, or at nothing or an
-- NPC, the cast does nothing, silently and for free, as the script's distanceSquare return does. Row: mana 600,
-- base 50, coeff 2, willcoeff 1.5.
function verbs.ranged_strike(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  if ctx.victimIsNpc or ctx.castAtNothing then return false end   -- silent, free: nothing to strike
  if ctx.victimDistance > SUBPATH_REACH then return false end      -- silent, free: out of reach
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  if not ctx:canStrike() then return false end                     -- a player it may not strike: free, with its line
  ctx:debitMana(mana)
  ctx:damage(subpath_amount(ctx, row))
  return true
end

-- Lightning storm (Druid; RTK Subpaths/Druid/lightning_storm.lua): every creature within SUBPATH_REACH of the
-- caster, and every other player there on a PvP map, takes a flat `amount` on its own `chance`% roll (the script's
-- "only 50% of targets"). Mana and the wait first, then the sweep, so a cast that strikes nothing still costs.
-- Row: mana 1200, duration 87000, amount 3600, chance 50.
function verbs.storm_strike(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  ctx:debitMana(mana)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:rangeZap(row.amount or 0, SUBPATH_REACH, row.chance or 100)
  return true
end

-- =========================================================================================================
-- SHAMAN (PC subpath; RTK rtklua/Accepted/Spells/Subpaths/Shaman/, and Subpaths/TESTING/ for Shaman's torment):
-- Shaman's solace, Reincarnate and Shaman's torment. The project owner, 2026-10-26: each spell as its RTK script (P5), and
-- torment built from RTK's unfinished TESTING script and sold like the others (Q7). Phoenix flames, the fourth, is
-- ring_strike above. Each is bound by its SpellParams.csv row, which carries its numbers, and each verb is the shape
-- of its script, in that script's order. The graphic and sound over a target are the spell's spell_effects.csv row, a
-- Utility row (torment has none: its one graphic is drawn for its caster alone). RTK is weight 0 for balance; these
-- numbers are its scripts' by those decisions.
--
-- Where the port parts from the scripts, on purpose, as the damage spells above part:
--   * Reincarnate's wait is checked first, with this file's own line, and armed under its own key (subpath_waiting).
--   * The cast pose is the engine's, on a cast that lands. The scripts send their own: torment's before its mana
--     check, so RTK poses on that refusal too.
--   * A player healed or revived reads the engine's one line, "<caster> casts <spell> on you."; solace's script says
--     "cast". On yourself solace says nothing more than "You cast Shaman's solace.".
--   * A solace aimed at nothing heals its caster, as every "Which target?" heal here does (the 4.95 client casts with
--     the slot alone, and you never face yourself). RTK's engine runs no script without a target.
--   * RTK waives Reincarnate's wait for a GM; no verb here waives anything for staff.
--   * Torment's run is the script's roll of N seconds as RTK's creature timer counts it, N x 1.5 s, so 7.5-30 s
--     (TORMENT_SECOND_MS, at verbs.torment). RTK's own run ends on its timer's step 20 (rtk/src/map/mob.c:653-655),
--     so it is that long for a cast just after that step and up to 1.45 s shorter for the rest. RTK beats on step 30
--     (mob.c:650-652), 0.05-1.5 s after the cast first, and N - 1 times in two casts of three, N in the third (a cast
--     in the half second from step 20 to step 30). The beats here come 1.5 s apart from the cast, and a fresh run's
--     count is RTK's (the project owner's choice, 2026-10-30): N - 1, strictly before the run's end, and in one fresh
--     run in three an Nth at N x 1.5 s, the run then lasting 1 s past it (TORMENT_EARLY_STEPS, at verbs.torment); 4-20
--     across rolls. A recast at a running run keeps its beat and rolls nothing, so from the recast on it strikes N
--     times, every time, where RTK gives N in one recast of three and N - 1 otherwise. A creature counts toward
--     another run's siphon count until its own run ends; each run here keeps its own beat, so another run's blow is
--     divided by one more at about one beat more than the creature itself took, where RTK's beats all fall on one
--     step. A creature's threat from a beat is the blow it took, as from every blow here; the script adds its figure
--     before armour. A ghost casts nothing here (the engine's rule); the script's canCast(0, ...) lets a ghost
--     torment.
-- =========================================================================================================

-- Shaman's solace (RTK Subpaths/Shaman/shamans_solace.lua): its target, a player or a creature, takes `amount` vita,
-- within SUBPATH_REACH tiles. Beyond that, or at an NPC, the cast does nothing, silently and for free, as the script's
-- distanceSquare return does. A ghost answers "You need a different type of cure.", for free. Row: mana 600,
-- amount 2200.
function verbs.ranged_heal(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local reach = ctx.healReach
  if reach < 0 or reach > SUBPATH_REACH then return false end      -- silent, free: out of reach, or an NPC
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  if ctx.healIsGhost then ctx:say("You need a different type of cure."); return false end
  ctx:debitMana(mana)
  ctx:healTarget(row.amount or 0)
  return true
end

-- Reincarnate (RTK Subpaths/Shaman/reincarnate.lua): every dead player on the caster's four sides comes back where
-- they lie with `amount` of their max vita (the script's math.floor(maxHealth * 0.10)) and the mana they had; the
-- living are left alone. The mana and the wait go first, so a cast with nobody dead beside you still costs both, as
-- the script orders it. Row: mana 10000, amount 0.1, duration 7500000 (its 7,500 s wait).
function verbs.revive_around(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  ctx:debitMana(mana)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:reviveAround(row.amount or 0)
  return true
end

-- Shaman's torment (RTK Subpaths/TESTING/shamans_torment.lua, an unfinished testing script, ported as written). The
-- cast takes mana + coeff x max mana once max mana x amount is there (it can take more than that, down to 0), counts
-- a creature into the caster's siphon count, and then: at a player, "This target's soul is too pure for this magic.";
-- at a creature, a run of rollRange(duration, durationMax) whole seconds, each as long as RTK's creature timer makes it
-- (TORMENT_SECOND_MS), whose beat (torment_tick) strikes it every TORMENT_TICK_MS; one fresh run in three lands one
-- beat more, at its rolled end (TORMENT_EARLY_STEPS).
-- At nothing, or at an NPC, it casts nothing, silently and for free: RTK's engine runs no script without a target.
-- The siphon count is RTK's player.registry "totalsiphon", kept here for the login only and never shown: the script's
-- debug line "total siphon: N", sent on every cast, is dropped on the project owner's decision (2026-10-26). The beat
-- recounts it and divides its blow by it. Row: mana 30, coeff 0.01, amount 0.025, duration 5000, durationMax 20000.
local TORMENT_TICK_MS = 1500            -- the script's while_cast_1500
local TORMENT_ANIM    = 84              -- its target:selfAnimation(player.ID, 84, 1), for the caster alone
local TORMENT_SIPHON  = "totalsiphon"   -- its player.registry key
-- One second of the script's duration as RTK's creature timer counts it, the project owner's choice (2026-10-26,
-- "Match RTK"): mob_timer_spawns runs every 50 ms (rtk/src/map/map.c:1863) through a 30-step cycle
-- (rtk/src/map/mob.c:633-689), and mob_duratimer, on the cycle's step 20, takes 1,000 off a creature's duration
-- (mob.c:463-514). So 1,000 lasts 1.5 s, and the script's 5-20 s roll runs 7.5-30 s.
local TORMENT_SECOND_MS = 1500
-- RTK's beat count, the project owner's choice (2026-10-30, "Match RTK's count"). A cast falls somewhere in the
-- timer's 30-step cycle. In the 10 steps from step 20 to step 30 (mob.c:650-655) it meets a beat before its first
-- countdown, so a roll of N beats N times; anywhere else, N - 1. Here the beat comes 1.5 s apart from the cast and
-- strictly before the run's end, so a run of N x 1.5 s beats N - 1 times. One fresh run in three is made long enough
-- for the beat at N x 1.5 s to land: TORMENT_TAIL_MS past it, the 1 s from RTK's step 30 to its next step 20, which is
-- how long every RTK run lasts after its last beat. That beat then lands inside the run, so it counts its own
-- creature, as every beat does (the world heartbeat runs a beat up to one of its beats late). A recast that sets a
-- running run's length again keeps that run's beat (ctx:startTick), so it rolls nothing here: the kept beat is less
-- than 1.5 s off, so the run strikes N times from the recast on, every time. RTK sets a recast's duration against its
-- one timer, so it gives N in one recast of three and N - 1 otherwise; this port does not match RTK's odds on a
-- recast.
local TORMENT_CYCLE_STEPS = 30
local TORMENT_EARLY_STEPS = 10
local TORMENT_TAIL_MS     = 1000

function verbs.torment(ctx, row)
  if ctx.victimIsNpc or ctx.castAtNothing then return false end    -- silent, free: nothing to torment
  local maxmp = ctx.maxMp
  local magic = (row.mana or 0) + maxmp * (row.coeff or 0)
  if ctx.mp < maxmp * (row.amount or 0) then ctx:say("You do not have enough mana."); return false end
  ctx:setMana(math.max(0, math.floor(ctx.mp - magic)))             -- RTK's assignment truncates; never below 0 here
  local creature = ctx.hasTarget
  if creature then
    local siphon = ctx:tempReg(TORMENT_SIPHON)
    if not ctx:tickRunning() then siphon = siphon + 1 end
    if siphon < 0 then siphon = 0 end
    ctx:setTempReg(TORMENT_SIPHON, siphon)
  end
  if creature then
    local secs = ctx:rollRange((row.duration or 0) / 1000, (row.durationMax or 0) / 1000)
    local ms = secs * TORMENT_SECOND_MS
    if not ctx:tickRunning() and ctx:rollRange(1, TORMENT_CYCLE_STEPS) <= TORMENT_EARLY_STEPS then
      ms = ms + TORMENT_TAIL_MS                                    -- the beat at secs x 1.5 s lands
    end
    ctx:startTick("torment_tick", TORMENT_TICK_MS, ms)
    ctx:selfAnimation(TORMENT_ANIM)
  else
    ctx:say("This target's soul is too pure for this magic.")
  end
  ctx:narrated()                                                   -- the script sends no "You cast" line
  return true
end

-- The torment's beat (the script's while_cast_1500), on each creature it holds. If the caster has left the creature's
-- map the run ends, and this beat still lands, as the script orders it. The siphon count becomes how many creatures on
-- that map this caster's torment holds; the blow is max mana x 0.1 x 2 / (1 + e^(-0.95 x (n - 1))) / n, rounded up,
-- plus 1000, with n that count kept between 1 and 20, then netted against the creature's armour and never under 1000.
function verbs.torment_tick(ctx, row)
  if not ctx.victimHere then ctx:endTick() end
  ctx:selfAnimation(TORMENT_ANIM)
  local total = ctx:tickCount()
  ctx:setTempReg(TORMENT_SIPHON, total)
  local amount = total
  if amount > 20 then amount = 20 end
  if amount < 1 then amount = 1 end
  local damage = ctx.maxMp * 0.1
  local factor = 2 / (1 + 2.71828 ^ (-1 * (0.95 * (amount - 1))))
  damage = math.ceil(damage * factor / amount) + 1000
  ctx:strikeVictim(damage, 1000)
  return true
end

-- =========================================================================================================
-- BARBARIAN (PC subpath; RTK rtklua/Accepted/Spells/Subpaths/Barbarian/). The project owner, 2026-10-26 and
-- 2026-10-30: each spell as its RTK script (P5); Push and Break jaw land on any player on any map with no PK check,
-- and Sonhi rage climbs RTK's tiers with its armour sign (Q4, "Yes, as RTK"). The verbs here are Barbarian cry, Rend,
-- Mount, Wilderness guise, Push, Break jaw, Insult and Dishonor. The others ride families that already exist: Sonhi
-- rage climbs chungryong_rage's rtk_rage ladder (its lines are RAGE_LINES.sonhi_rage), Dash is Do's dash verb (the
-- script is Do's body under another table name), Envigorate is a Heal row and Tiger's might a Buff row in
-- spell_effects.csv, Barbarian rage a rage row and Wilderness weapon and Nomadic blade enchant rows in SpellMods.csv.
-- Survival challenge has no script of its own (the file is Dishonor's body) and stays as it was. Each verb is bound by
-- its SpellParams.csv row, which carries its numbers, and is the shape of its script, in that script's order. The
-- graphic and sound over a target are the spell's spell_effects.csv row. RTK is weight 0 for balance; these numbers
-- are its scripts' by those decisions.
--
-- Where the port parts from the scripts, on purpose, as the subpath verbs above part:
--   * Each wait is checked first, with this file's own line, and armed under the spell's own key (subpath_waiting).
--     RTK waives the waits for a GM; no verb here waives anything for staff.
--   * The cast pose is the engine's, on a cast that lands, and so is the central "You cast X." line, unless a verb
--     says its script's own lines and marks the cast narrated.
--   * A ghost casts nothing and a mounted caster nothing (the engine's gates), where some scripts let a ghost cast.
--   * A player struck reads the engine's one line, "<caster> hits you with <spell>.".
-- =========================================================================================================

local CRY_SHOUT  = "TOWNIE~~!"   -- barbarian_cry.lua: player:talk(2, "TOWNIE~~!")
local REND_SHOUT = "Rraah~!"     -- rend.lua: player:talk(2, "Rraah~!")

-- Barbarian cry (RTK Subpaths/Barbarian/barbarian_cry.lua). The caster pays `mana` and keeps `coeff` of their vita
-- (math.ceil), shouts, and the creature on the faced tile and the player there, when the caster may attack them (a
-- PvP map), each take `amount` x the caster's vita as it stood before (math.ceil): RTK's two getTargetFacing calls and
-- global_zap, netted against the target's armour with no deflect roll (a self-cast spell). The cost is paid whatever
-- stands there. Short of mana, "You do not have enough mana.", for free. The script's three lines, its copy slip
-- included, replace the central one. Row: mana 3100, amount 3, coeff 0.33, duration 1200000 (its wait).
function verbs.cry_strike(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("You do not have enough mana."); return false end
  local damage = math.ceil(ctx.hp * (row.amount or 0))
  ctx:setHp(math.ceil(ctx.hp * (row.coeff or 1)))
  ctx:debitMana(mana)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:shout(CRY_SHOUT)
  ctx:strikeFaced(damage, "each")
  ctx:say("You cast Townie.")
  ctx:say("You can not touch the spirit world.")
  ctx:say("You cast " .. ctx.spellName .. ".")
  ctx:narrated()
  return true
end

-- Rend (RTK Subpaths/Barbarian/rend.lua). Nothing is checked but the wait: the script names 3100 mana and never asks
-- for it. The blow is `amount` x the caster's vita plus `amount` x their mana (each math.ceil), and the caster is left
-- with `coeff` of their max vita (truncated; never under 1 here) and no mana, whatever stands there. The first thing
-- on the faced tile takes it: a player there (when the caster may attack them, else nobody), else the creature (an NPC,
-- nobody), as RTK's getTargetFacing(BL_ALL) lists a cell's players before its creatures. Netted against armour, no
-- deflect roll. The script's two lines replace the central one. Row: amount 2, coeff 0.05, duration 87000.
function verbs.rend_strike(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local times = row.amount or 0
  local damage = math.ceil(ctx.hp * times) + math.ceil(ctx.mp * times)
  ctx:setHp(math.floor(ctx.maxHp * (row.coeff or 1)))
  ctx:setMana(0)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:shout(REND_SHOUT)
  ctx:strikeFaced(damage, "first")
  ctx:say("You cast " .. ctx.spellName .. ".")
  ctx:say("You can not touch the spirit world.")
  ctx:narrated()
  return true
end

-- Mount (RTK Subpaths/Barbarian/mount.lua): the creature `category` names (a mobs.csv identifier) appears on the faced
-- tile when nothing is there (no map object, a passable tile, no warp, nobody and nothing on the floor, inside RTK's
-- bounds), else on the caster's own tile; nobody owns it, and the ride key ('r') rides it as it rides any horse. The
-- mana is checked and never taken, as the script: short of it, "You do not have enough mana.", for free. Row: mana
-- 600, category horse, duration 187000 (its wait).
function verbs.spawn_mount(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  if ctx.mp < (row.mana or 0) then ctx:say("You do not have enough mana."); return false end
  ctx:spawnFaced(row.category or "")
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  return true
end

-- Wilderness guise (RTK Subpaths/Barbarian/wilderness_guise.lua): RTK's menu of five guises. The cast holds a 1 s lock
-- (the script's setDuration(key, 1000)), within which another cast says "Spell already cast."; the mana is checked and
-- never taken ("Your will is too weak." short of it, free). The menu's answer runs guise_pick, which takes on the
-- chosen guise's look for its time, the spell's Morphs.csv row (Wolf 23, Rabbit 21, Deer 89, Sheep 173, Thirsty ogre
-- 185; 300 s), ending any other form, as the script's removeDuras(morphs). A closed box changes nothing. Row: mana 30.
local GUISE_LOCK_MS = 1000
local GUISE_PROMPT  = "Which guise would you like to use?"
local GUISES        = "Wolf|Rabbit|Deer|Sheep|Thirsty ogre"

function verbs.guise_menu(ctx, row)
  if ctx:hasDuration(ctx.spellKey) then ctx:say("Spell already cast."); return false end
  if ctx.mp < (row.mana or 0) then ctx:say("Your will is too weak."); return false end
  ctx:setDuration(ctx.spellKey, GUISE_LOCK_MS)
  ctx:menu(GUISE_PROMPT, GUISES, "guise_pick")
  return true
end

function verbs.guise_pick(ctx, row)
  ctx:morphTo(ctx.answer)
  return true
end

-- Push (RTK Subpaths/Barbarian/push.lua): the player on the faced tile, on any map and with no PK check (the project
-- owner, 2026-10-30, Q4), goes one tile on in the caster's facing, or two when the first is taken, when that tile is
-- free (no map object, passable, no warp, nobody and nothing on the floor, inside RTK's bounds). Nobody faced: nothing
-- happens and nothing is spent. Short of `mana`, "Your will is too weak.", for free. With a target the mana is spent
-- even when neither tile is free ("You can't push it."). The pushed player reads "<caster> casts Push spell on you.".
-- Row: mana 600 (no wait: the script arms none).
function verbs.push(ctx, row)
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  if not ctx:facedPlayer() then return false end
  ctx:debitMana(mana)
  if ctx:pushTarget() then
    ctx:tellTargetLine(ctx.name .. " casts Push spell on you.")
    return true
  end
  ctx:say("You can't push it.")
  ctx:narrated()
  return true
end

-- Break jaw (RTK Subpaths/Barbarian/break_jaw.lua): the wait is armed and the cast lands whatever stands there (the
-- script names 600 mana and never asks for it). The player on the faced tile, on any map and with no PK check (Q4),
-- whose jaw is not already broken, speaks garbled for `durationMax` ms (speech.lua: each letter a 1-in-5 chance of
-- '*'; a GM speaks plainly) and reads "<caster> lands a swift blow to your jaw."; at its end "Your jaw feels better."
-- (its SpellText.csv fade line). Row: duration 150000 (its wait), durationMax 60000.
function verbs.break_jaw(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  if ctx:facedPlayer() and ctx:speechStatus("garbled", row.durationMax or 0) then
    ctx:tellTargetLine(ctx.name .. " lands a swift blow to your jaw.")
  end
  return true
end

-- Insult and Dishonor (RTK Subpaths/Barbarian/insult.lua and dishonor.lua, one body but the number): for `mana`, a
-- curse of `stat` `amount` for `duration` ms on whatever stands on the caster's four sides, north, east, south, west,
-- as RTK's getTargetsAround walks them: each creature, and each player the caster may attack (a PvP map), that carries
-- no curse or protection already (the category's BLOCKS), with the spell's graphic and, over a creature, the scripts'
-- while_cast graphic 34 every 1.5 s: RTK runs a creature's while_cast from its creature timer (rtk/src/map/mob.c,
-- mob_duratimer), once a 1.5 s beat (the project owner, 2026-11-16, "As RTK: 1.5 s"), and over a player once
-- a second (the engine's, by the curse's key: Session.CurseGraphicKeys). A player
-- holds it for `duration` ms of clock time (425 s); a creature for `duration` as RTK's creature timer counts it,
-- 1,000 off every 1.5 s (637.5 s; ctx:curseAround converts it with World.CreatureTimerMs; the project owner,
-- 2026-11-12, "As RTK: 637.5 s"). A player reads "<caster> attacks you with <spell> spell." and at the end the spell's
-- SpellText.csv fade line. A dead player met on the walk ends it there, as the scripts' `return` does. The mana is
-- spent with nobody around. No wait: the scripts name 150 s and never arm it.
-- Row: mana 200, category curses, stat armor, amount 30 (Insult) or 50 (Dishonor), duration 425000.
local CURSE_AROUND_BEAT_ANIM = 34     -- while_cast: block:sendAnimation(34, 0)
local CURSE_AROUND_BEAT_MS   = 1500   -- RTK runs a creature's while_cast once a creature-timer beat

function verbs.curse_around(ctx, row)
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  ctx:debitMana(mana)
  local category = row.category or "curses"
  local blocked = table.concat(BLOCKS[category] or { category }, "|")
  ctx:curseAround(category, row.stat or "", math.floor(tonumber(row.amount) or 0), row.duration or 0, blocked,
                  ctx.name .. " attacks you with " .. ctx.spellName .. " spell.",
                  CURSE_AROUND_BEAT_ANIM, CURSE_AROUND_BEAT_MS)
  return true
end

-- =========================================================================================================
-- DO (PC subpath; RTK rtklua/Accepted/Spells/Subpaths/Do/): Dash, Blend, Hear footstep and Assess opponent. The project owner,
-- 2026-10-26: each spell as its RTK script (P5), Spirit blade x10 as RTK's (Q8), Blend as its script rather than as the
-- rogue's Invisible (Q15). The other five Do spells ride families that already exist: Ki strike is splash_strike above;
-- Spirit blade, Balance weapon and Master weapon are enchants (x10, x15, x20 in game-data/SpellMods.csv, the
-- stance_enchant verb); Crossing swords climbs chungryong_rage's rtk_rage ladder. Each verb here is bound by its
-- SpellParams.csv row, which carries its numbers, and is the shape of its script, in that script's order. RTK is weight
-- 0 for balance; these numbers are its scripts' by those decisions.
--
-- Where the port parts from the scripts, on purpose, as the subpath verbs above part:
--   * Each wait is checked first, with this file's own line, and armed under the spell's own key (subpath_waiting).
--   * The cast pose is the engine's, on a cast that lands, and so is the central "You cast X." line; Dash's script
--     sends none. Assess opponent's readout replaces it, as an inspect's result does.
--   * RTK waives Dash's wait for a GM; no verb here waives anything for staff.
-- =========================================================================================================

-- Dash (RTK Subpaths/Do/dash.lua; Barbarian's dash.lua is the same body, so a Barbarian row binds here too): up to
-- `amount` tiles in the faced direction, stopping before the first blocked one (ctx:leap, the walk the rogue's Race
-- takes; RTK's checkSpecificTile), with a `duration` ms wait. Short of `mana`, "Your will is too weak.", for free. With
-- it, nothing is spent: the script checks the mana and never takes it. A dash with nowhere to go still arms its wait,
-- as the script arms it before its warp. Row: mana 250, amount 3, duration 150000.
function verbs.dash(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  if ctx.mp < (row.mana or 0) then ctx:say("Your will is too weak."); return false end
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:leap(row.amount or 3)
  return true
end

-- Blend (RTK Subpaths/Do/blend.lua; Spy's incognito.lua and Diviner's vanish.lua are its shape with other numbers and
-- no lines, so their rows can bind here): the caster turns invisible (RTK state 2) for `durationMax` ms with the next
-- landed swing x`amount` (the script's invis = 9), for `mana`, with a `duration` ms wait, on the stealth state the
-- rogue's Invisible uses (the faded look; a landed hit or a pickup ends it; Hear footstep and Second Sight see it).
-- "You cast Blend." is the engine's central line, which the script sends too. A cast while already invisible casts
-- again, as the script does (it has no check): the mana, the wait and the line again, but the run is not lengthened,
-- since RTK's setDuration sets a running duration again only to a shorter time (ctx:hide). Refused: inside the wait
-- (this file's line); in a creature's form, "You can't do that while transformed." (the script's canCast(1, 1, 1));
-- short of mana, "Your will is too weak.", for free. When it ends it says its SpellText.csv fade line, "You are no
-- longer invisible.", as the script's uncast does: at its time, a landed hit, a pickup or a won Dispell; not at death,
-- where RTK's uncast finds the player already dead (Session.RevertStealth). Row: mana 4000, amount 9, duration 30000,
-- durationMax 120000.
function verbs.hide(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  if ctx.morphed then ctx:say("You can't do that while transformed."); return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  ctx:debitMana(mana)
  ctx:hide(row.durationMax or 0, row.amount or 1)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:fxSelf()
  return true
end

-- Hear footstep (RTK Subpaths/Do/hear_footstep.lua; Spy's and Diviner's are the same body): for `durationMax` ms the
-- caster is told, every HEAR_FOOTSTEP_BEAT_MS, each other player standing invisible within `amount` tiles on both axes,
-- one line a name ("<name> is hidden in the area."). The run is the periodic tick on the caster themselves
-- (ctx:startSelfTick), whose beat is hear_footstep_tick. The cast takes `mana` (0), draws its spell_effects.csv graphic
-- over the caster and arms the `duration` ms wait. Row: mana 0, amount 4, duration 60000, durationMax 32000.
local HEAR_FOOTSTEP_BEAT_MS = 5000   -- the script's while_cast speaks when os.time() % 5 == 0: every 5 s

function verbs.hear_footstep(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  ctx:debitMana(mana)
  ctx:fxSelf()
  ctx:startSelfTick("hear_footstep_tick", HEAR_FOOTSTEP_BEAT_MS, row.durationMax or 0)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  return true
end

-- Hear footstep's beat (the script's while_cast), on the caster: RTK's distanceSquare(player, pc, 4) and state == 2,
-- the caster left out. Nobody hidden, nothing said.
function verbs.hear_footstep_tick(ctx, row)
  for name in string.gmatch(ctx:hiddenNear(row.amount or 0), "[^\n]+") do
    ctx:say(name .. " is hidden in the area.")
  end
  return true
end

-- Thousands commas, as RTK's Tools.formatNumber writes them ("12,345,678"). The scripts call Tools.formatValue, which
-- RTK defines nowhere (its Tools.lua has formatNumber), so RTK's own readout stops with a Lua error after a player's
-- first line; these are the two lines the script plainly means, written with the formatter RTK has.
local function commas(n)
  local s = tostring(math.floor(n))
  local count
  repeat s, count = string.gsub(s, "^(-?%d+)(%d%d%d)", "%1,%2") until count == 0
  return s
end

-- Assess opponent (RTK Subpaths/Do/assess_opponent.lua; Chongun's evaluate_opponent.lua and Spy's assess_opponent.lua
-- are the same body): a readout of the target. A creature: "[<name>] VIT: <max vita>". A player: "[<title> <name>]",
-- "VIT: <vita>" and "MANA: <mana>", with commas. At nothing, or an NPC, it casts nothing, silently and for free: RTK's
-- engine runs the script only for a target it found. The engine's deflect comes first, as RTK's clif_parsemagic rolls
-- it before the script for a spell whose row can fail (this one's can): deflected, nothing is read, armed or spent. Short
-- of `mana`, "Your will is too weak.", for free; with it, nothing is spent, as the script checks the mana and never
-- takes it. Row: mana 550, duration 25000.
function verbs.assess(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  if ctx.victimIsNpc or ctx.castAtNothing then return false end    -- silent, free: nothing to judge
  if ctx:victimDeflects() then ctx:say("Your magic has been deflected."); return false end
  if ctx.mp < (row.mana or 0) then ctx:say("Your will is too weak."); return false end
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  if ctx.victimKind == "creature" then
    ctx:say("[" .. ctx.victimName .. "] VIT: " .. math.floor(ctx.victimMaxHp))
  else
    ctx:say("[" .. ctx.victimTitle .. " " .. ctx.victimName .. "]")
    ctx:say("VIT: " .. commas(ctx.victimHp))
    ctx:say("MANA: " .. commas(ctx.victimMp))
  end
  ctx:narrated()                                                   -- the readout replaces "You cast Assess opponent."
  return true
end

-- Amnesia (RTK Spells/rogue/amnesia.lua): the target mob FORGETS you. Your threat on it is wiped and it will
-- not choose you again for row.duration, though it keeps fighting anyone else -- so this is a peel, not a
-- mez: the creature stays dangerous, just not to you. Hitting it again reminds it instantly (the engine
-- clears the amnesia on any damage you deal). Bosses shake it off in row.durationMax instead, which is RTK's
-- own `if target.isBoss == 1 then duration = 5000`.
function verbs.amnesia(ctx, row)
  local mana = row.mana or 30
  if not ctx:enoughMana(mana) then ctx:say("Your will is too weak."); return false end
  -- row.chance is the take-hold rate. A miss returns true (mana spent), the creature just shrugs it off; the
  -- effect is never a status, so there is no re-cast lock and no "already cast" — cast it again.
  if not ctx:amnesiaTarget(row.duration or 900000, row.durationMax or 5000, row.chance or 75) then return false end
  ctx:debitMana(mana)
  return true
end

-- Confuse (RTK Spells/mage/confuse.lua): NOT a debuff and NOT Amnesia's per-caster peel. It is a chance-based
-- aggro RESET — on success the target mob's whole threat table is wiped and it forgets everyone; if a creature
-- is standing right beside it, the confused mob turns on THAT creature (blind two mobs side by side and spam
-- Confuse and they fight each other). No status is applied, so it never says "already cast" and can be cast as
-- fast as you like. A miss still spends the mana (so re-casting until it lands isn't free) and just says the
-- creature resisted. row.mana, row.chance.
function verbs.confuse(ctx, row)
  local mana = row.mana or 30
  if not ctx:enoughMana(mana) then ctx:say("Your will is too weak."); return false end
  if not ctx:confuseTarget(row.chance or 65) then return false end
  ctx:debitMana(mana)
  return true
end

-- =========================================================================================================
-- DIVINER (PC subpath; RTK rtklua/Accepted/Spells/Subpaths/Diviner/): Read karma and Divine time. The project owner's
-- word, 2026-10-26 and again 2026-10-30: each spell as its RTK script (P5); Divine time kept, though a 2001 page calls
-- it gone from the game (decision sheet item 17, the era rule's fail-open). Diviner's other two working spells bind to
-- the Do verbs by their SpellParams.csv rows: Hear footstep to hear_footstep (its script is Do's under another key),
-- Vanish to hide (its script is Blend's shape: invisible for 1,000 s, the next landed swing x9, no mana, no wait, and
-- no line when it ends, so it has no SpellText.csv fade line). Each verb is the shape of its script, in that script's
-- order; RTK is weight 0 for balance, and these numbers are its scripts'.
--
-- Read karma is three steps, because RTK's script waits twice for its player (an async script: inputSeq, then
-- dialogSeq) and a verb here is one call: each wait names the verb that runs once the reply comes (ctx:ask, then
-- ctx:dialogThenTarget; the note above Session.LuaAsk). Monk's and Geomancer's read_karma.lua are this script under
-- their own keys, so their rows can bind here too: the wait is armed under ctx.spellKey.
--
-- Where the port parts from the scripts, on purpose, as the subpath verbs above part:
--   * A wait is checked first, with this file's own line (subpath_waiting): RTK's engine refuses a cast inside its
--     aethers before the script runs.
--   * The cast pose is the engine's, on a cast that lands, as for every spell; neither script sends one. Their boxes
--     and lines replace the central "You cast X." line, as Assess opponent's readout does.
--   * A ghost or a mounted caster casts nothing here, the engine's rule for every spell; Read karma's
--     canCast(0, 1, 0) lets a ghost cast it.
--   * The input box carries the script's question alone. Its two lines either side of the entry field ("The one
--     known as", "shall be examined.") are not sent: no input box here sends them (Session.SendInputBox), and the
--     4.95 client's drawing of them is unread.
--   * A typed name is looked up as every typed name here is (ctx:pcTargetNamed: any map, any case, trimmed); RTK's
--     Player(name) matches any case and does not trim.
-- =========================================================================================================

-- Read karma's ladder (RTK read_karma.lua:45-115), best first: the band a karma of at least `from` falls in, the
-- portrait both boxes carry (a creature look in its palette, or the Angel's tear's item icon), what the caster reads
-- after the target's name, and what the target reads. Below the cat the two open bands: the rat above -3, the snake at
-- -3 and below. The script's own words, its doubled "and and" (the bear) included.
local KARMA_LADDER = {
  { from = 30, look = 49,  color = 5,  them = " is one with the Gods, and their soul is worthy to dwell among them.",
    you = "You are one with the Gods, and your soul is worthy to dwell among them." },
  { from = 24, item = "angels_tear",
    them = "'s journey has been long; they have achieved inner peace and tranquility; they speak with the Gods.",
    you = "Your journey has been long; you have achieved inner peace and tranquility; you speak with the Gods." },
  { from = 19, look = 167, color = 24, them = " has reached the threshold of immortality; they put aside mortal possessions and passions.",
    you = "You have reached the threshold of immortality; you put aside mortal possessions and passions." },
  { from = 14, look = 108, color = 2,  them = " is at the pinnacle of mortal grace; their soul is noble, beautiful and fearsome to behold.",
    you = "You are at the pinnacle of mortal grace; your soul is noble, beautiful and fearsome to behold." },
  { from = 11, look = 29,  color = 9,  them = " has entered the nobility of souls -- fierce, wise and just.",
    you = "You have entered the nobility of souls -- fierce, wise and just." },
  { from = 8,  look = 24,  color = 9,  them = " holds quiet power and and great wisdom, confidence and fortitude.",
    you = "You hold quiet power and and great wisdom, confidence and fortitude." },
  { from = 6,  look = 27,  color = 9,  them = " is stalwart and honest, worthy of trust, strong of heart.",
    you = "You are stalwart and honest, worthy of trust, strong of heart." },
  { from = 4,  look = 126, color = 5,  them = " is clever and good-hearted; the Gods smile upon them.",
    you = "You are clever and good-hearted; the Gods smile upon you." },
  { from = 3,  look = 18,  color = 12, them = " is faithful to the teachings of the Gods.",
    you = "You are faithful to the teachings of the Gods." },
  { from = 2,  look = 21,  color = 3,  them = "'s soul moves ever quicker toward its goal.",
    you = "Your soul moves ever quicker toward its goal." },
  { from = 1,  look = 25,  color = 9,  them = "'s education progresses; they store knowledge for the ordeals to come.",
    you = "Your education progresses; you store knowledge for the ordeals to come." },
  { from = 0,  look = 182, color = 30, them = " has begun the journey to perfection.",
    you = "You have begun the journey to perfection." },
}
local KARMA_RAT = { look = 91, color = 10,
  them = " is out of favor with the Gods; they must purify their soul and cleanse their spirit.",
  you = "You are out of favor with the Gods; you must purify your soul and cleanse your spirit." }
local KARMA_SNAKE = { look = 184, color = 25,
  them = " is among the cursed of the earth; they crawl alone in shame.",
  you = "You are among the cursed of the earth; you crawl alone in shame." }

local function karma_band(karma)
  if karma <= -3 then return KARMA_SNAKE end
  for _, band in ipairs(KARMA_LADDER) do
    if karma >= band.from then return band end
  end
  return KARMA_RAT
end

-- Read karma (RTK Subpaths/Diviner/read_karma.lua): asks a name and shows that player's karma. The cast: its wait;
-- short of `mana`, "You do not have enough mana.", for free; then the input box, "Who's karma shall you read?", and
-- nothing spent yet. The answer runs read_karma_named.
function verbs.read_karma(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  if ctx.mp < (row.mana or 0) then ctx:say("You do not have enough mana."); return false end
  ctx:ask("Who's karma shall you read?", "read_karma_named")
  ctx:narrated()
  return true
end

-- Read karma's answer (the script after its inputSeq). Anything but letters, spaces and an apostrophe: "You can only
-- enter letters and spaces." (RTK inputLetterCheck's box; its script would then say the next line too, once that box
-- was answered, and a box with no button gets no answer from this client). Nobody online by that name: "Player is not
-- online or unavailable.". Neither costs anything. Otherwise, yourself included (the script's own check is commented
-- out): the `mana` is taken (what there is, down to 0, as every debit here), the `duration` ms wait is armed, and the
-- caster reads "<name>" and the band's words in a box with the band's portrait; once they answer it, the player read
-- gets their own box, "You ..." (ctx:dialogThenTarget). The script checks the mana before its question and takes it
-- after, with no second check.
function verbs.read_karma_named(ctx, row)
  if string.find(ctx.answer, "[^%a%s']") then ctx:dialog("You can only enter letters and spaces."); return false end
  if not ctx:pcTargetNamed(ctx.answer) then ctx:dialog("Player is not online or unavailable."); return false end
  ctx:debitMana(row.mana or 0)
  local band = karma_band(ctx.targetKarma)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:dialogThenTarget(ctx.targetName .. band.them, band.you, band.look or 0, band.color or 0, band.item or "")
  return true
end

-- RTK's ordinal ending for a number, as general_npc_funcs.time writes it: 1st, 2nd, 3rd, and "th" for every number
-- from 4 up (so the 21st day of the season reads "21th", as the script writes it).
local function rtk_ordinal(n)
  if n == 1 then return "st" elseif n == 2 then return "nd" elseif n == 3 then return "rd" elseif n >= 4 then return "th" end
  return ""
end

local DIVINE_DAY_NAMES = { "Mon", "Tue", "Wed", "Thurs", "Fri", "Sat", "Sun" }

-- Divine time (RTK Subpaths/Diviner/divine_time.lua, which calls the inn keeper's general_npc_funcs.time): tells the
-- game's time in two lines, "Yuri <year>, <month><ending> Moon, <day><ending>" and "<weekday> <hour> <a.m./p.m.>". The
-- year, the day of the season (1-91) and the hour are the world clock's (RTK curYear, curDay, curTime); the "Moon" is
-- the real calendar's month, as the script reads os.date("%m"); the weekday is the day of the season mod 7 into Mon to
-- Sun; hours 0-12 are a.m. as they stand, 13-23 p.m. less 12 (so noon is "12 a.m." and midnight "0 a.m.", as the
-- script writes them). Short of `mana`, "Your will is too weak.", for free. Row: mana 5.
function verbs.divine_time(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  ctx:debitMana(mana)
  local month, day, hour = ctx.realMonth, ctx.gameDay, ctx.gameHour
  local half = "a.m."
  if hour > 12 then half = "p.m."; hour = hour - 12 end
  ctx:say("Yuri " .. ctx.gameYear .. ", " .. month .. rtk_ordinal(month) .. " Moon, " .. day .. rtk_ordinal(day))
  ctx:say(DIVINE_DAY_NAMES[(day % 7) + 1] .. " " .. hour .. " " .. half)
  ctx:narrated()                                                   -- the two lines replace "You cast Divine time."
  return true
end

-- =========================================================================================================
-- MUSE (PC subpath; RTK rtklua/Accepted/Spells/Subpaths/Muse/): Sacred verse, Tranquil symphony and Costume, and Song of
-- the Goddess from RTK's TESTING copy (Subpaths/TESTING/muse_song_of_the_goddess.lua; Muse's own folder has none). The
-- project owner's P5 (each spell as its RTK script) and P3 (on sale at its script's level and items), and for the Song
-- the project owner's 2026-10-30 answer, "Port RTK's testing copy", sold at its row's level with no items. WarMusic (no
-- script) stays as it is, and RTK's Lullaby has no row. Each verb is bound by its SpellParams.csv row, which carries
-- its numbers, and is the shape of its script, in that script's order. The graphic and sound are the spell's
-- spell_effects.csv row, a Utility row, so there is no cast delay. RTK is weight 0 for balance; these numbers are its
-- scripts' by those decisions.
--
-- Where the port parts from the scripts, on purpose, as the subpath verbs above part:
--   * The cast pose is the engine's, on a cast that lands, and so is the central "You cast X." line. Sacred verse's
--     and Tranquil symphony's scripts send both themselves; Costume's sends neither, and the Song's only the pose.
--   * A player the Song reaches reads the engine's one line, "<caster> casts Song of the Goddess on you."; the script
--     says "cast", and sends it to a caster who sings to themselves too. A Song aimed at nothing sings to its caster,
--     the rule every "Which target?" heal here has; RTK's engine runs the script with a nil target, which stops after
--     its mana check (the ghost check reads the missing target).
--   * The Song's run is held by its caster: it ends when either player logs out (RTK saves the duration on the player
--     and resumes it after their relog; a logged-out caster's beat lands nothing in RTK either), and the healed
--     player's buff box does not list it.
--   * "Already in a sanctuary" is the Sanctuary line's one slot being held, so a player under Tranquil symphony is in
--     one. RTK's `sanctuaries` table lists `sacred_symphony`, a name no spell has, and not `tranquil_symphony`, so RTK
--     lets either song land again on a Tranquil symphony holder, and its two halves then sum to a deduction of 0,
--     which RTK's damage code reads as no reduction at all while both run. One slot here cannot hold two.
--   * A player you may attack is one on a PvP map, this server's canPK (RTK also counts a PK flag and a kill list).
-- =========================================================================================================

-- Sacred verse and Tranquil symphony (RTK Subpaths/Muse/sacred_verse.lua and tranquil_symphony.lua, one body but the
-- name and the times): every player on the caster's map, the caster included, who is not already in a sanctuary takes
-- `amount` of every blow (the scripts' deduction - .5) for `durationMax` ms, or `pcDurMs` ms where the caster may attack
-- them; each but the caster reads "You have found Sanctuary." and "<caster> casts <spell> on you.", with the spell's
-- graphic over every one it reaches and its sound at the caster (ctx:mapSanctuary). Short of `mana`, "Your will is too
-- weak.", for free. No wait. Rows: mana 60, amount 0.5, durationMax 120000 / 300000, pcDurMs 60000 / 185000.
function verbs.map_sanctuary(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  ctx:debitMana(mana)
  local dur = row.durationMax or 0
  if ctx:mapPvp(ctx.map) then dur = row.pcDurMs or dur end         -- the scripts' player:canPK(pcs[i])
  ctx:mapSanctuary(row.amount or 1, dur)                            -- 0 reached is still a cast
  return true
end

-- Costume (RTK Subpaths/Muse/costume.lua; Spy's mimic.lua and Ranger's forest_cover.lua are its body with other
-- numbers, so their rows can bind here): for `mana` the caster takes the look of what stands on the faced tile for
-- `durationMax` ms (ctx:disguise): a creature's form and colour, or a player's gear, face and colours under the caster's
-- own name (a player in a creature's form gives that form). Then the spell's graphic over the caster and the `duration`
-- ms wait. At an NPC there is no look, but the rest, as the script's two branches both miss one. When it ends, at its
-- time, death, @dispel or a won Dispell, the spell's graphic plays over the caster again (its uncast). Short of `mana`,
-- "Your will is too weak.", for free. Facing nothing living, the script takes the mana and then stops with a Lua error
-- (it indexes the nil target), so the mana is gone and nothing else happens: no graphic, no wait, no line, no pose.
-- Row: mana 1600, duration 225000 (the wait), durationMax 150000 (the run).
function verbs.disguise(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  ctx:debitMana(mana)
  if ctx:disguise(row.durationMax or 0) == "none" then return false end   -- RTK's script errors here, the mana spent
  ctx:fxSelf()
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  return true
end

-- Song of the Goddess (RTK Subpaths/TESTING/muse_song_of_the_goddess.lua, ported as written): its "Which target?" heal
-- target, a player or a creature, gets a `durationMax` ms run (24 s) whose beat (heal_run_tick) heals it, one beat for
-- each 1,000 ms of the run, as RTK's duration timers take 1,000 off a beat: every second on a player (24 heals), every
-- 1.5 s on a creature (RTK's creature timer, so 24 heals over 36 s). The mana and the heal go by the caster's rank, the
-- script's two if-chains, which name ranks 1 and 2 only: `mana` and `amount` (1,000 and 5,000) at any other rank. At
-- an NPC it casts nothing, silently and for free (RTK's engine runs no script for one). Short of the mana, "Your will
-- is too weak.", for free; at a ghost, "You need a different type of cure.", for free. The cast plays the spell's sound
-- over the target (its playSound(4)); each beat its graphic and sound (sendAnimation(66), playSound(4)). The heal
-- reads the caster's rank on each beat, as the script's while_cast does. A recast on the same target takes the run's
-- length again from now. Row: mana 1000, amount 5000, durationMax 24000.
local SONG_BY_MARK = {
  [1] = { mana = 3000, heal = 10000 },   -- the script's player.mark == 1
  [2] = { mana = 6000, heal = 20000 },   -- the script's player.mark == 2
}

function verbs.heal_run(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  if ctx.healReach < 0 then return false end                        -- an NPC: silent, free
  local byMark = SONG_BY_MARK[ctx.mark] or {}
  local mana = byMark.mana or row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  if ctx.healIsGhost then ctx:say("You need a different type of cure."); return false end
  if not ctx:startHealRun("heal_run_tick", row.durationMax or 0) then return false end
  ctx:debitMana(mana)
  return true
end

-- The Song's beat (the script's while_cast), on the player or creature it holds.
function verbs.heal_run_tick(ctx, row)
  local byMark = SONG_BY_MARK[ctx.mark] or {}
  ctx:healRunVictim(byMark.heal or row.amount or 0)
  return true
end

-- =========================================================================================================
-- DRUID (PC subpath; RTK rtklua/Accepted/Spells/Subpaths/Druid/). The project owner, 2026-10-26 (P5) and again on
-- 2026-10-30: each spell as its RTK script, its smaller calls as RTK's. So Sea breeze heals creatures too, Energy bloom
-- keeps its rank mark, and Steed's stag is ridden as RTK's onMount rides one (Session.TryRideHorse). The verbs here are
-- Control flames and Nature's bloom (a cast that opens a window, and a drop hook while it runs), Druid's rodent, Steed
-- and Sea breeze. Lightning storm, Earth strike and Nature's smite are storm_strike and ranged_strike above (#390), and
-- Energy bloom binds ranged_strike too: its script is Earth strike's body under its own name. Efflorescence has no RTK
-- script and stays as it was. Each verb is bound by its SpellParams.csv row, which carries its numbers, and is the shape
-- of its script, in that script's order. The graphic and sound are the spell's spell_effects.csv row. RTK is weight 0
-- for balance; these numbers are its scripts' by those decisions.
--
-- THE DROP HOOK (RTK clif_parsedropitem, which runs the on_drop_while_aether of every spell whose aether still runs
-- before the item leaves the bag). While a spell's own wait runs, an item its caster drops is first handed to the verb
-- named after the spell row's verb with "_drop" on the end, with ctx.dropped the item's key. Returning true takes the
-- drop over (RTK's fakeDrop = 1): nothing lands but what the verb puts down. Returning false lets the item drop as it
-- always does. See Session.RunDropHooks.
--
-- Where the port parts from the scripts, on purpose, as the subpath verbs above part:
--   * Each wait is checked first, with this file's own line, and armed under the spell's own key (subpath_waiting).
--     RTK waives Steed's wait for a GM; no verb here waives anything for staff.
--   * The cast pose is the engine's, on a cast that lands, and so is the central "You cast X." line, said where the
--     scripts say nothing (Control flames, Druid's rodent, Steed, Nature's bloom).
--   (A wait is saved with the character as time left, as every wait here is, so a relog does not end it or the drop
--   window with it: RTK keeps an aether across a relog too. Not a parting.)
-- =========================================================================================================

-- Control flames and Nature's bloom open their window the same way (RTK Subpaths/Druid/control_flames.lua and
-- natures_bloom.lua, one cast): for `mana`, the spell's `duration` ms wait, inside which its caster's drops go to its
-- hook. Short of mana, "Your will is too weak.", for free. Nothing else happens at the cast.
local function open_window(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  ctx:debitMana(mana)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  return true
end

-- Control flames (RTK Subpaths/Druid/control_flames.lua). Inside its window an acorn dropped is spent, one of it, and
-- nothing lands. On a `chance`% roll (the script's math.random(1, 4) == 1), with `flat` mana there, every creature on
-- the caster's four sides takes `amount`, netted against its armour, with the spell's graphic over it, and when any
-- stood there the spell's sound plays, the `flat` mana goes and the script's own line is said (ctx:strikeAround). Short
-- of `flat` on that roll, "Your will is too weak." and nothing struck. Any other item drops as always. With no acorn
-- left to spend, or the caster going away (an exchange or a kick in the Lua gate's gap, Session.LuaTakeDropped),
-- nothing happens and nothing lands. Row: mana 1000, duration 62000 (the window), amount 1200, chance 25, flat 800
-- (the drop's own mana).
local FLAME_ITEM = "acorn"                      -- control_flames.lua: item.yname == "acorn"
local FLAME_LINE = "You cast Wall of flames."   -- its line when the flames rise

function verbs.flame_window(ctx, row)
  return open_window(ctx, row)
end

function verbs.flame_window_drop(ctx, row)
  if ctx.dropped ~= FLAME_ITEM then return false end
  if not ctx:takeDropped() then return true end              -- nothing to spend: nothing happens
  if not ctx:roll(row.chance or 0) then return true end
  local mana = row.flat or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return true end
  if ctx:strikeAround(row.amount or 0) > 0 then
    ctx:debitMana(mana)
    ctx:say(FLAME_LINE)
  end
  return true
end

-- Druid's rodent (RTK Subpaths/Druid/druids_rodent.lua). In any creature's form already, the cast ends that form and
-- does nothing else, silently and for free (the script's checkIfCast(morphs) and removeDuras(morphs)). Short of `mana`,
-- "Your will is too weak.". Answered "rabbit" or "rat", the caster takes that look from the spell's Morphs.csv row
-- (Rabbit 21, Rat 91) for its 155 s, with the spell's graphic and sound; any other answer does nothing, silently. Nothing
-- is spent: the script checks its 30 and never takes it. Row: mana 30.
function verbs.rodent_morph(ctx, row)
  if ctx.morphed then ctx:endMorph(); return false end
  if ctx.mp < (row.mana or 0) then ctx:say("Your will is too weak."); return false end
  return ctx:morphTo(ctx.answer)
end

-- Steed (RTK Subpaths/Druid/steed.lua): Mount's spawn with the creature `category` names (Arawn's stag), on the faced
-- tile when RTK's test finds it free, else on the caster's own tile; nobody owns it, and the ride key rides it as RTK's
-- onMount rides a stag. Short of `mana`, "Your will is too weak.", for free; with it nothing is spent, as the script
-- checks its 2000 and never takes it. The wait is armed before the spawn, as the script arms it. Row: mana 2000,
-- category arawns_stag, duration 110000.
function verbs.spawn_steed(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  if ctx.mp < (row.mana or 0) then ctx:say("Your will is too weak."); return false end
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:spawnFaced(row.category or "")
  return true
end

-- Sea breeze (RTK Subpaths/Druid/sea_breeze.lua): for `mana`, with a `duration` ms wait, "You cast Sea breeze.", then
-- every player and every creature within SUBPATH_REACH tiles of the caster on both axes, the caster among them and an
-- NPC not, gets the spell's graphic and `amount` vita (a ghost the graphic and no vita), a player reading "<caster> cast
-- Sea breeze on you." first (the script's line, the caster too), and the spell's sound plays at the caster
-- (ctx:healRange). No PK test: a heal lands on anyone. Short of mana, "Your will is too weak.", for free. Row: mana
-- 1500, amount 600, duration 75000.
function verbs.breeze_heal(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  ctx:debitMana(mana)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:say("You cast " .. ctx.spellName .. ".")
  ctx:healRange(row.amount or 0, SUBPATH_REACH, ctx.name .. " cast " .. ctx.spellName .. " on you.")
  ctx:narrated()                                                   -- the script's line comes first, then the sweep's
  return true
end

-- Nature's bloom (RTK Subpaths/Druid/natures_bloom.lua). Inside its window a flower dropped, one of the script's
-- sixteen, is spent, one of it, and nothing lands but what the spell scatters: one of that flower on the caster's tile,
-- then over every tile within `amount` of them on both axes one more on a `chance`% roll, where the tile carries no map
-- object, is passable and is no warp (ctx:scatter, with the script's clamp at the map's edge). No line, no graphic. Any
-- other item drops as always. With no flower left to spend, or the caster going away (Session.LuaTakeDropped), nothing
-- is scattered and nothing lands. Row: mana 200, duration 625000 (the window), amount 4, chance 50.
local BLOOM_FLOWERS = {
  daffodil = true, dawn_tulip = true, dusk_blossom = true, fallen_star = true, golden_sunset = true,
  greater_tulip = true, heavens_bell = true, lemon_flower = true, mango_floret = true, midnights_reign = true,
  old_poppy = true, orange_blossom = true, pink_mugunghwa = true, rose = true, sunflower = true, winedrop = true,
}

function verbs.bloom_window(ctx, row)
  return open_window(ctx, row)
end

function verbs.bloom_window_drop(ctx, row)
  local flower = ctx.dropped
  if not BLOOM_FLOWERS[flower] then return false end
  if not ctx:takeDropped() then return true end              -- nothing to spend: nothing scattered
  ctx:scatter(flower, row.amount or 0, row.chance or 0)
  return true
end

-- =========================================================================================================
-- CHONGUN (PC subpath; RTK rtklua/Accepted/Spells/Subpaths/Chongun/). The project owner, 2026-10-26 (P5, each spell as
-- its RTK script; P1 and P3, on sale once it works, at its script's price), 2026-10-30 (Q4, Spirit of war at RTK's tiers
-- and armour sign) and 2026-11-09 (the Chongun slice's questions: Art of war builds the readout its script reaches for,
-- Q-A; Inspire valor gives the +3 Might its script means, Q-B). Title of nobility's wait is saved as RTK under P5. The
-- verbs here are Art of war, Inspire valor, Invincibility, Protectors fury, the three weapons, Enhanced drink, Chongun
-- uniform, Employ troop and Title of nobility. Evaluate opponent is Do's assess verb (its script is Assess opponent's body
-- with its own numbers), and Spirit of war climbs chungryong_rage's rtk_rage ladder (its lines are RAGE_LINES.spirit_of_war,
-- at the end of this region). Recognize honorable act has no script and stays as it was. Employ troop and Title of
-- nobility are built and not sold: their price names boiled_meat, an item in no table here or in RTK. Each verb is bound
-- by its SpellParams.csv row, which carries its numbers, and is the shape of its script, in that script's order. The
-- graphic and sound are the spell's spell_effects.csv row, a Utility row. RTK is weight 0 for balance; these numbers are
-- its scripts' by those decisions.
--
-- Where the port parts from the scripts, on purpose:
--   * Each wait is checked first, with this file's own line (subpath_waiting). RTK waives Spirit of war's for a GM; no
--     verb here waives anything for staff. A ghost and a mounted caster cast nothing (the engine's gates), where Art of
--     war's and the weapons' canCast(0, ...) let a ghost cast and Enhanced drink and Title of nobility check nothing.
--   * The cast pose is the engine's, on a cast that lands, and so is "You cast Chongun uniform.", which its script does
--     not say: the central line every subpath verb keeps where its script says nothing.
--   * Art of war is the readout its script reaches for (Q-A): RTK runs a self-cast's script with no target
--     (rtk/src/map/clif.c:8942), so the script stops on `target.blType`, and its sendHealth takes two numbers, not its
--     line (rtk/src/map/sl.c:10271-10272). Here the creature on the faced tile is read, the line is a minitext (the
--     channel Evaluate opponent's readout uses; sendHealth's is the over-head bar, which carries no text), and the 80 is
--     taken when the line shows (the decision's words; the script checks its 80 and never takes it).
--   * Inspire valor's recast reads `might.might + 3`, and RTK's Lua has no `might` table, so RTK's buff adds nothing; the
--     +3 Might it means is given (Q-B), in the mights slot, which still ends every other might buff on the player first.
--   * Employ troop's spawn does not raise the caster's threat on what is attacking them (cotw_SpawnSetThreat's
--     setThreat line): that is the highest threat plus the damage the attacker last dealt, which no creature here keeps.
--   * Title of nobility looks a typed name up as every typed name here is (any map, any case, trimmed; RTK's Player(name)
--     does not trim), and its two boxes carry the script's questions alone, as Diviner's do.
-- =========================================================================================================

-- Art of war (RTK Subpaths/Chongun/art_of_war.lua, the readout it reaches for; Q-A). Short of `mana`, "You do not have
-- enough mana.", for free. The creature on the faced tile (never an NPC) reads "<name> Max Health: <max vita>", and then
-- the mana is taken. Facing a player, nothing or an NPC, nothing happens and nothing is spent, as the script's `if
-- target.blType == BL_MOB` falls through. Row: mana 80.
function verbs.max_vita_readout(ctx, row)
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("You do not have enough mana."); return false end
  if ctx.victimKind ~= "creature" then return false end            -- silent, free: no creature faced
  ctx:say(ctx.victimName .. " Max Health: " .. math.floor(ctx.victimMaxHp))
  ctx:debitMana(mana)
  ctx:narrated()                                                   -- the readout replaces "You cast Art of war."
  return true
end

-- Inspire valor (RTK Subpaths/Chongun/inspire_valor.lua). Inside its wait, the wait line; short of `mana`, "Your will is
-- too weak.", for free. Then the mana, the `duration` ms wait, "You cast Inspire valor.", and every OTHER player within
-- VALOR_RANGE tiles on both axes (getObjectsInArea(BL_PC) and distanceSquare(player, target, 10)), a ghost included and
-- with no PK test, has every buff in its `category` slot ended (removeDuras(mights)) and takes `stat` +`amount` for
-- `durationMax` ms in that slot, with the spell's graphic and "<caster> cast Inspire valor on you."; the spell's sound
-- plays at the caster (ctx:buffAround). Nobody near still costs. Row: mana 1000, stat might, amount 3, category mights,
-- duration 25000, durationMax 112000.
local VALOR_RANGE = 10

function verbs.valor_around(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  ctx:debitMana(mana)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:say("You cast " .. ctx.spellName .. ".")
  ctx:buffAround(row.stat or "", row.amount or 0, row.durationMax or 0, row.category or "", VALOR_RANGE,
                 ctx.name .. " cast " .. ctx.spellName .. " on you.")
  ctx:narrated()                                                   -- its line comes before the sweep's
  return true
end

-- Invincibility (RTK Subpaths/Chongun/invincibility.lua). Inside its wait, the wait line; short of `mana`, "Your will is
-- too weak."; under a hard-body ward already (RTK checkIfCast(hardBodies): Harden Body and its reskins, the Scroll of
-- Immortality, this), "You already cast that spell."; each for free. Then the mana goes and RTK's roll, which is not
-- Harden Body's: it fails when math.random(1, 100) < (140 + armour) / 2, the armour clamped to -80..70 (ctx.armor), so it
-- lands 71 times in 100 at -80, 31 at 0 and never at +70. Failed: the pose and "Something went wrong.", the mana gone,
-- no wait. Landed: the spell's graphic and sound, the script's two lines, `durationMax` ms in which a swing does not
-- land (a player's or a creature's; a spell and a venom tick do, as RTK's hitCritChance.lua reads the ward and nothing
-- else does: Server/DamageIntake.cs's gate) and the `duration` ms wait. When the ward ends, "Your skin turns back to
-- flesh." (its uncast; the duration's end line). Row: mana 1500, duration 3000, durationMax 3000.
local INVINCIBILITY_END = "Your skin turns back to flesh."

function verbs.invincible(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  if ctx.immune then ctx:say("You already cast that spell."); return false end
  ctx:debitMana(mana)
  if ctx:rollRange(1, 100) < (140 + ctx.armor) / 2 then
    ctx:castPose()
    ctx:say("Something went wrong.")
    return false
  end
  ctx:fxSelf()
  ctx:say("Harden body spell")
  ctx:say("You cast " .. ctx.spellName .. ".")
  ctx:setDuration(ctx.spellKey, row.durationMax or 0, INVINCIBILITY_END)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:narrated()
  return true
end

-- Protectors fury (RTK Subpaths/Chongun/protectors_fury.lua). Short of `mana`, "You do not have enough mana."; a fury
-- already running (RTK checkIfCast(lesserFuries) or rage > 1), "This spell is already active."; each for free. Then the
-- mana, rage x`amount` for `duration` ms, and the spell's graphic and sound; "You cast Protectors fury." is the engine's
-- line, the script's own. No wait: the script arms none. Row: mana 1000, amount 3, duration 250000.
function verbs.lesser_fury(ctx, row)
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("You do not have enough mana."); return false end
  if ctx.rageActive then ctx:say("This spell is already active."); return false end
  ctx:debitMana(mana)
  ctx:rage(row.amount or 1, row.duration or 0)
  ctx:fxSelf()
  return true
end

-- Harden weapon (mark 1), Charge weapon (mark 2), Sharpen weapon (RTK Subpaths/Chongun/harden_weapon.lua,
-- charge_weapon.lua, sharpen_weapon.lua, one body but the multiplier and the price). Short of `mana`, "You do not have
-- enough mana."; an enchant already running (RTK checkIfCast(enchants) or enchant > 1), "This spell is already active.";
-- each for free. Unarmed, nothing happens and nothing is spent: the script reads the missing weapon's name and stops.
-- Then "<weapon> shines with holy light." (the weapon's Items.csv name), the mana, and the weapon enchant x`amount`,
-- which lasts until the weapon leaves the hand, as every enchant here ("The glimmer subsides into a throb and then
-- vanishes.", the scripts' uncast). Rows: mana 60, amount 6, 8 and 4.
function verbs.weapon_enchant(ctx, row)
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("You do not have enough mana."); return false end
  if ctx.enchantActive then ctx:say("This spell is already active."); return false end
  local weapon = ctx.weaponName
  if weapon == "" then return false end                            -- silent, free: nothing wielded
  ctx:say(weapon .. " shines with holy light.")
  ctx:debitMana(mana)
  ctx:armEnchant(row.amount or 1)
  ctx:narrated()                                                   -- the script's line replaces "You cast X."
  return true
end

-- Enhanced drink (RTK Subpaths/Chongun/enhanced_drink.lua; Monk's bless_drink.lua is the same file, so a Monk row can
-- bind here and take its own wait under its own key). Inside its wait, the wait line. Then the `duration` ms wait first,
-- as the script sets it, and the typed answer, lowered: exactly "water jug" with a Water jug in the bag, "Red fog spreads
-- around Water jug."; "water jug" without one, "Oh! if only you had that."; anything else, "You can't imbibe that.".
-- Nothing else changes, and no mana is asked or spent (the script names 25 and never reads it). Row: duration 112000.
local DRINK_ANSWER = "water jug"
local DRINK_ITEM   = "water_jug"

function verbs.drink_line(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  if string.lower(ctx.answer) == DRINK_ANSWER then
    if ctx:hasItem(DRINK_ITEM) then ctx:say("Red fog spreads around Water jug.")
    else ctx:say("Oh! if only you had that.") end
  else
    ctx:say("You can't imbibe that.")
  end
  ctx:narrated()                                                   -- the script's line replaces "You cast X."
  return true
end

-- Chongun uniform (RTK Subpaths/Chongun/chongun_uniform.lua). Cast while wearing it, the uniform ends, silently and for
-- free (its setDuration(..., 0)). Short of `mana`, "Your will is too weak."; invisible (RTK checkIfCast(invis) or state
-- 2), "You cannot cast Chongun Uniform while invisible."; each for free. Then the mana and the spell's Morphs.csv look (37)
-- for that row's 162 s, in the caster's war-paint colour (RTK disguiseColor = armorColor), with the spell's graphic
-- (ctx:wearForm). When it ends, nothing is played (its uncast plays nothing). Row: mana 25.
function verbs.uniform(ctx, row)
  if ctx.morphSpell == ctx.spellKey then ctx:endMorph(); return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  if ctx.stealthed then ctx:say("You cannot cast Chongun Uniform while invisible."); return false end
  ctx:debitMana(mana)
  ctx:wearForm()
  return true
end

-- Employ troop (RTK Subpaths/Chongun/employ_troop.lua). Inside its wait, the wait line; short of `mana`, "Your will is too
-- weak.", for free. Then the spell's sound, "You cast Employ troop.", the mana and the `duration` ms wait, all before the
-- menu, as the script orders them, and RTK's menu "Summon what?": Scout, Spearman, Swordsman, and Master at rank 2 or
-- more. The pick runs troop_pick: that troop (mobs.csv employ_troop_*, RTK's ids 699-702) owned by the caster for
-- `durationMax` ms, on the faced tile unless it is blocked or a creature or player stands there, else on the caster's
-- own (ctx:summonTroop, RTK's cotw_SpawnSetThreat), then "You summon a <troop>" (no full stop, as the script). A closed
-- menu summons nothing; the mana and the wait are gone. Row: mana 1000, duration 600000, durationMax 600000.
local TROOP_PROMPT = "Summon what?"
local TROOPS = {
  Scout = "employ_troop_scout", Spearman = "employ_troop_spearman",
  Swordsman = "employ_troop_swordsman", Master = "employ_troop_master",
}

function verbs.troop_menu(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  ctx:fxSelf()                                                     -- its playSound(22)
  ctx:say("You cast " .. ctx.spellName .. ".")
  ctx:debitMana(mana)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  local options = "Scout|Spearman|Swordsman"
  if ctx.mark >= 2 then options = options .. "|Master" end
  ctx:menu(TROOP_PROMPT, options, "troop_pick")
  ctx:narrated()                                                   -- its line comes before the menu
  return true
end

function verbs.troop_pick(ctx, row)
  local key = TROOPS[ctx.answer]
  if not key then return false end
  local name = ctx:summonTroop(key, row.durationMax or 0)
  if name ~= "" then ctx:say("You summon a " .. name) end
  return true
end

-- Title of nobility (RTK Subpaths/Chongun/title_of_nobility.lua): three steps, as Read karma's, because the script waits
-- twice for its player. The cast: while its saved wait runs (Q-C: RTK's player.registry key, here the saved registry,
-- ctx:reg), the blue "You must wait DD days HH hours MM minutes SS seconds before giving another title." (RTK's
-- playerTimerValues) and nothing more; else the box "Whom would you like to bestow a title?". The name (title_named):
-- anything but letters, spaces and an apostrophe, the box "You can only enter letters and spaces." and nothing more (RTK
-- inputLetterCheck); nobody online by that name, "That player is either not online or unable to be found."; else the box
-- "What would you choose the title to be?", the typed name carried on. The title (title_given): the same letters box;
-- more than TITLE_MAX characters, the box "Your entered title must be no greater than 16 characters."; else the named
-- player (yourself included) takes it as their title, inside their own monitor, and reads in blue "Chongun <caster> has
-- bestowed upon you a new title."; the wait is set four hours on and the caster reads "It is done.". A player who has
-- gone by then takes nothing and nothing is set, as the script stops on Player(name) being nil. No mana is asked (the
-- script names 25 and never reads it) and there is no aether. Row: none of its numbers (they are RTK constants).
local TITLE_WAIT_KEY = "title_of_nobility_timer"   -- its player.registry key
local TITLE_WAIT_S   = 60 * 60 * 4                 -- os.time() + (60 * 60 * 4)
local TITLE_MAX      = 16

-- RTK's playerTimerValues (rtklua/Developers/scripts.lua): whole days, hours, minutes and seconds, two digits each.
local function title_wait_text(left)
  local days    = math.floor(left / 86400)
  local hours   = math.floor((left % 86400) / 3600)
  local minutes = math.floor((left % 3600) / 60)
  local seconds = math.floor(left % 60)
  return string.format("%02d days %02d hours %02d minutes %02d seconds", days, hours, minutes, seconds)
end

function verbs.title_ask(ctx, row)
  local ends = ctx:reg(TITLE_WAIT_KEY)
  local now  = ctx.osTime
  if now < ends then
    ctx:blue("You must wait " .. title_wait_text(ends - now) .. " before giving another title.")
    return false
  end
  ctx:ask("Whom would you like to bestow a title?", "title_named")
  ctx:narrated()
  return true
end

function verbs.title_named(ctx, row)
  if string.find(ctx.answer, "[^%a%s']") then ctx:dialog("You can only enter letters and spaces."); return false end
  if not ctx:pcTargetNamed(ctx.answer) then ctx:say("That player is either not online or unable to be found."); return false end
  ctx:ask("What would you choose the title to be?", "title_given", ctx.answer)
  return true
end

function verbs.title_given(ctx, row)
  local title = ctx.answer
  if string.find(title, "[^%a%s']") then ctx:dialog("You can only enter letters and spaces."); return false end
  if string.len(title) > TITLE_MAX then
    ctx:dialog("Your entered title must be no greater than " .. TITLE_MAX .. " characters.")
    return false
  end
  if not ctx:bestowTitle(ctx.carried, title, "Chongun " .. ctx.name .. " has bestowed upon you a new title.") then
    return false
  end
  ctx:setReg(TITLE_WAIT_KEY, ctx.osTime + TITLE_WAIT_S)
  ctx:say("It is done.")
  return true
end

-- Spirit of war (RTK Subpaths/Chongun/spirit_of_war.lua): Crossing swords' body with graphic 106 and its own lines, each
-- "You cast Spirit of war." after "[Rage N] ". It climbs the rtk_rage ladder (its SpellParams.csv row's category).
RAGE_LINES.spirit_of_war = {
  "You cast Spirit of war.", "You cast Spirit of war.", "You cast Spirit of war.",
  "You cast Spirit of war.", "You cast Spirit of war.", "You cast Spirit of war.",
}

-- =========================================================================================================
-- MONK (PC subpath; RTK rtklua/Accepted/Spells/Subpaths/Monk/). The project owner, 2026-10-26 (P5, each spell as its RTK
-- script; P1 and P3, on sale once it works, at its script's price). The verbs here are Forgive, Second life, Bless food,
-- Awe, Son-Kal, Faiths call and Mass resurrect; Read karma is Diviner's read_karma verb (Monk's read_karma.lua is that
-- script under its own key, read_karma_monk). Bless drink has no script of its own: its file, bless_drink.lua, is
-- Chongun's enhanced_drink.lua byte for byte and defines the table enhanced_drink, and RTK's engine looks a spell's script
-- up by its identifier, bless_drink, finds no such table and runs nothing (rtk/src/map/sl.c, sl_doscript_stackargs), so
-- Bless drink stays as it was and is not sold. Each verb is bound by its SpellParams.csv row, which carries its numbers,
-- and is the shape of its script, in that script's order. The graphic and sound are the spell's spell_effects.csv row, a
-- Utility row. RTK is weight 0 for balance; these numbers are its scripts', as RTK under P5. Forgive's boxes are the
-- project owner's answer (2026-11-09, "No portrait"): RTK's cannot run as written (at verbs.forgive).
--
-- Where the port parts from the scripts, on purpose, as the subpath verbs above part:
--   * Each wait is checked first, with this file's own line (subpath_waiting). RTK waives Awe's, Second life's and
--     Son-Kal's for a GM; no verb here waives anything for staff.
--   * A ghost and a mounted caster cast nothing (the engine's gates), where Forgive's and Second life's canCast(0, ...)
--     let a ghost cast and Bless food's script has no canCast at all, so a ghost or a mounted caster casts it in RTK.
--     The cast pose is the engine's, on a cast that lands (Son-Kal's script swings, sendAction(1, 30); Forgive's sends
--     none).
--   * A player the caster may attack is one on a PvP map, this server's canPK (RTK also counts a PK flag and a kill
--     list): Second life and Mass resurrect revive nobody on a PvP map, and Son-Kal and Faiths call strike a player only
--     there. A creature struck takes no threat bump beyond the blow it took, and a player struck reads the engine's one
--     line, as for every spell here.
--   * A "Which target?" spell with no aimed id takes the faced tile (the 4.95 client casts with the slot alone): Forgive
--     and Second life a player there first (a ghost too; Second life takes a ghost before a living player there,
--     whichever came first, since it revives), else a living creature; facing nothing, nothing, free. RTK has
--     no faced tile: its client sends the clicked target's id, and an id of 0 runs Second life's script with no target,
--     which spends and then stops on its first look at it. An aimed id is taken as RTK takes it (ctx:aimedTarget).
--   * Second life's 600 vita is kept within the revived player's max vita; RTK sets it over the max until its next stat
--     recalculation clamps it (rtk/src/map/pc.c, pc_calcstat).
--   * Forgive's pick finds its player again by name (any map) when it is made, and takes the caster's price only once
--     the player's karma is restored: one who has logged out, or is logging out, by then is restored nothing and the
--     caster pays nothing. RTK's script holds the player's object across its menu and takes the price first.
--   * Faiths call at a player the caster may not attack is refused before its pose, with this server's line, "You can't
--     attack that target." (the #351/#356 rule); the script says "You cannot attack that target." after its pose. It
--     costs nothing either way. Its deflect is the engine's, rolled at the blow after the reach, mana and PvP checks:
--     "Your magic has been deflected." and then "You cast Faiths call."; RTK's engine rolls it before the script runs and
--     says "The magic has been deflected." alone (rtk/src/map/clif.c, clif_parsemagic).
-- =========================================================================================================

-- Forgive (RTK Subpaths/Monk/forgive.lua), two steps: the cast, then the menu's pick (forgive_pick). The cast, with no
-- mana and no wait (the script's magicCost is 0 and it arms none), at its target (ctx:aimedTarget): at a creature (no
-- karma to read; RTK's script reads target.karma as nil and stops at its first comparison), the caster's karma check
-- alone; at a player, the caster needs Dragon karma (karmaCheck("dragon"), 14 or more), else the box "Your soul is too
-- impure restore karma. Improve your karma first."; a player above the snake (karma more than -3), the box "<player>'s
-- karma is not Snake level."; yourself, the box "You cannot restore your own karma." (unreachable: a Dragon is no snake).
-- Then RTK's menu, its question naming the caster as the script writes it (player.name), with no portrait. No "You cast"
-- line: the boxes are the script's words.
-- The boxes are plain, with no portrait, the project owner's answer (2026-11-09, "No portrait"), as Read karma's are. RTK's
-- cannot run as written: each is dialogSeq({t, text}, 0) with `t` a global nothing sets, so the box keeps graphic 0 and
-- colour 0 and dialogSeq sets dialogType 1 (rtklua/Accepted/player.lua), whose branch of the engine's box draws the NPC
-- it looks up by the caster's own id, with no check that there is one (rtk/src/map/clif.c, clif_scriptmes).
local FORGIVE_TIER  = "dragon"                          -- player:karmaCheck("dragon")
local FORGIVE_SNAKE = -3                                -- if karma <= -3
local FORGIVE_YES   = "Yes, I want to restore them."
local FORGIVE_NO    = "No, nevermind."
local FORGIVE_KEY   = "been_forgiven"                   -- the target's registry key, and its legend's name
local FORGIVE_ICON, FORGIVE_COLOR = 12, 128             -- addLegend(..., "been_forgiven", 12, 128)

function verbs.forgive(ctx, row)
  local aimed = ctx:aimedTarget()
  if aimed == "none" then return false end                                -- no target: silent, free
  if not ctx:karmaCheck(FORGIVE_TIER) then
    ctx:dialog("Your soul is too impure restore karma. Improve your karma first.")
    return false
  end
  if aimed ~= "player" then return false end                              -- a creature: the script stops here
  if ctx.targetKarma > FORGIVE_SNAKE then
    ctx:dialog(ctx.targetName .. "'s karma is not Snake level.")
    return false
  end
  if ctx.targetIsSelf then ctx:dialog("You cannot restore your own karma."); return false end
  ctx:menu("Are you sure you want to restore " .. ctx.name ..
           "'s karma? It will cost between 1 and 2 points of karma to do so.",
           FORGIVE_YES .. "|" .. FORGIVE_NO, "forgive_pick", ctx.targetName)
  ctx:narrated()
  return true
end

-- Forgive's pick (the script after its menuSeq). "No, nevermind.": the box "Very well.". "Yes, I want to restore them.":
-- the player, inside their own monitor, takes the spell's graphic (49), karma 0 (the Cat), "Your karma has been
-- restored.", one more on their saved registry count been_forgiven, and the legend "Has been forgiven" the first time,
-- "Has been forgiven N times" after (icon 12, colour 128); then the caster loses math.random() + 1 karma, 1 to 2
-- (removeKarma: the karma graphic and "Your karma has decreased.") and reads the box "<player>'s karma has been restored
-- to Cat.". The script takes the price first; here it is taken once the restore has landed, so a player gone, or going,
-- by the pick costs the caster nothing. A closed menu does nothing.
function verbs.forgive_pick(ctx, row)
  if ctx.answer == FORGIVE_NO then ctx:dialog("Very well."); return true end
  if ctx.answer ~= FORGIVE_YES then return false end
  if not ctx:pcTargetNamed(ctx.carried) then return false end             -- gone since the cast: nothing
  if not ctx:restoreTargetKarma(0, "Your karma has been restored.", FORGIVE_KEY, FORGIVE_KEY, "Has been forgiven",
                                "Has been forgiven %d times", FORGIVE_ICON, FORGIVE_COLOR) then
    return false                                                          -- logging out: nothing, and no price
  end
  ctx:removeKarma(ctx:rollFraction() + 1)
  ctx:dialog(ctx.targetName .. "'s karma has been restored to Cat.")
  return true
end

-- Second life (RTK Subpaths/Monk/second_life.lua). Inside its wait, the wait line; with no target (ctx:aimedTarget: an
-- NPC, a player out of RTK's reach or elsewhere, nothing faced), nothing; short of `mana`, "Your will is too weak.", for
-- free. Then the `duration` ms wait and the mana go, whatever it is aimed at, as the script spends before it looks: at a
-- creature or at a player the caster may attack (a PvP map), "You can't do that.";
-- else "You cast Second life.", and a dead player comes back where they lie with `amount` vita (the script's health +
-- 600 from a ghost's 0) and the mana they had, with the spell's graphic (18) and "<caster> cast Second life on you.",
-- inside their own monitor; a living one is left as they are. Row: mana 6000, amount 600, duration 1250000.
function verbs.second_life(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local aimed = ctx:aimedTarget(true)                                     -- unaimed: a ghost on the tile first
  if aimed == "none" then return false end                                -- no target: silent, free
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:debitMana(mana)
  if aimed ~= "player" or ctx:mapPvp(ctx.map) then                        -- player:canPK(target)
    ctx:say("You can't do that.")
    ctx:narrated()
    return true
  end
  ctx:say("You cast " .. ctx.spellName .. ".")
  ctx:raiseTarget(row.amount or 0, ctx.name .. " cast " .. ctx.spellName .. " on you.")
  ctx:narrated()
  return true
end

-- Bless food (RTK Subpaths/Monk/bless_food.lua, Enhanced drink's body with its own answer, item, line and wait). Inside its
-- wait, the wait line. Then the `duration` ms wait first, as the script sets it, and the typed answer, lowered: exactly
-- "mountain ginseng" with a Mountain ginseng in the bag, "Red fog spreads around Mountain ginseng."; "mountain ginseng"
-- without one, "Oh! if only you had that."; anything else, "You can't imbibe that.". Nothing else changes, and no mana is
-- asked or spent (the script names 600 and never reads it). Row: duration 150000.
local FOOD_ANSWER = "mountain ginseng"
local FOOD_ITEM   = "mountain_ginseng"

function verbs.food_line(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  if string.lower(ctx.answer) == FOOD_ANSWER then
    if ctx:hasItem(FOOD_ITEM) then ctx:say("Red fog spreads around Mountain ginseng.")
    else ctx:say("Oh! if only you had that.") end
  else
    ctx:say("You can't imbibe that.")
  end
  ctx:narrated()                                                   -- the script's line replaces "You cast X."
  return true
end

-- Awe (RTK Subpaths/Monk/awe.lua). Inside its wait, the wait line; short of `mana`, "Your will is too weak.", for free.
-- Then the `duration` ms wait, the mana, "You cast Awe.", the spell's sound (70) at the caster, and every living creature
-- (never an NPC) on the caster's map within HOLD_RANGE tiles on both axes (getObjectsInSameMap(BL_MOB) and
-- distanceSquare(player, mob, 10)) that is not already paralyzed (its `category` slot, paras, free) is held for
-- `durationMax` ms with the spell's graphic (11) over it. Nobody near still costs. The hold is the script's 10,000 as
-- RTK's creature timer counts it, 1,000 every 1.5 s (rtk/src/map/mob.c, mob_timer_spawns runs mob_duratimer on one step
-- of its 30): 15 s here; RTK's ends on its tenth count, 13.55-15 s after the cast by where the cast falls in that
-- 1.5 s cycle. Row: mana 2000, category paras, duration 125000, durationMax 15000.
local HOLD_RANGE = 10

function verbs.hold_around(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:debitMana(mana)
  ctx:say("You cast " .. ctx.spellName .. ".")
  ctx:holdAround(row.category or "", row.durationMax or 0, HOLD_RANGE)
  ctx:narrated()                                                   -- its line comes before the sweep's
  return true
end

-- Son-Kal (RTK Subpaths/Monk/son-kal.lua, Barbarian cry's shape with its own blow). Inside its wait, the wait line; short
-- of `mana`, "Your will is too weak.", for free. Then the blow is `base` + `amount` of the caster's vita (math.ceil), the
-- caster keeps `coeff` of it (math.ceil), the mana and the `duration` ms wait go, the caster shouts "Son-Kal~!", and the
-- creature on the faced tile and the player there, when the caster may attack them (a PvP map), each take the blow,
-- netted against their armour with no deflect roll (a self-cast spell), with the spell's graphic (7) and sound (14) over
-- them (ctx:strikeFaced "each", RTK's two getTargetFacing calls). The cost is paid whatever stands there. The script's two
-- lines replace the central one. Row: mana 1000, base 1250, amount 0.1, coeff 0.9, duration 10000.
local SONKAL_SHOUT = "Son-Kal~!"   -- son-kal.lua: player:talk(2, "Son-Kal~!")

function verbs.vita_strike(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  local damage = (row.base or 0) + math.ceil(ctx.hp * (row.amount or 0))
  ctx:setHp(math.ceil(ctx.hp * (row.coeff or 1)))
  ctx:debitMana(mana)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:shout(SONKAL_SHOUT)
  ctx:strikeFaced(damage, "each")
  ctx:say("You cast " .. ctx.spellName .. ".")
  ctx:say("You can not touch the spirit world.")
  ctx:narrated()
  return true
end

-- Faiths call (RTK Subpaths/Monk/faiths_call.lua, Earth strike's shape with its own blow). The target takes `base` +
-- floor(level x `coeff`) + floor((Will + 3) x `willcoeff`), the script's 700 + floor(level / 2) + floor((Will + 3) / 4),
-- netted against its armour, with the spell's graphic (4) and sound (56), a player only on a PvP map. Beyond
-- SUBPATH_REACH, or at nothing or an NPC, it does nothing, silently and for free, as the script's distanceSquare return
-- does; short of `mana`, "Your will is too weak.", for free. The mana is checked and never taken (the script has no
-- spend), and there is no wait. Its row can fail (SplCanFail 1), so the engine's deflect is rolled at the blow, which
-- costs nothing here either. Row: mana 150, base 700, coeff 0.5, willcoeff 0.25.
local FAITH_WILL_ADD = 3            -- (player.will + 3) / 4

function verbs.faith_strike(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  if ctx.victimIsNpc or ctx.castAtNothing then return false end   -- silent, free: nothing to strike
  if ctx.victimDistance > SUBPATH_REACH then return false end      -- silent, free: out of reach
  if ctx.mp < (row.mana or 0) then ctx:say("Your will is too weak."); return false end
  if not ctx:canStrike() then return false end                     -- a player it may not strike: free, with its line
  ctx:damage((row.base or 0) + math.floor(ctx.level * (row.coeff or 0))
             + math.floor((ctx.will + FAITH_WILL_ADD) * (row.willcoeff or 0)))
  return true
end

-- Mass resurrect (RTK Subpaths/Monk/mass_resurrect.lua). Inside its wait, the wait line; short of `mana`, "Your will is
-- too weak.", for free. Then the `duration` ms wait, the mana and "You cast Mass resurrect.", and, unless the map is a PvP
-- map (where the caster may attack everyone, so the script's canPK test passes over all), every dead player on the
-- caster's map comes back where they lie with full vita and full mana, the spell's graphic (11) and sound (112) over them
-- and "<caster> cast Mass resurrect on you.", each inside their own monitor (ctx:reviveMap). Nobody dead still costs.
-- Row: mana 15000, duration 900000.
function verbs.revive_map(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:debitMana(mana)
  ctx:say("You cast " .. ctx.spellName .. ".")
  if not ctx:mapPvp(ctx.map) then
    ctx:reviveMap(ctx.name .. " cast " .. ctx.spellName .. " on you.")
  end
  ctx:narrated()                                                   -- its line comes before the sweep's
  return true
end

-- =========================================================================================================
-- SPY (PC subpath; RTK rtklua/Accepted/Spells/Subpaths/Spy/ and NPCs/trap/rogue_traps/Spy/). The project owner,
-- 2026-10-26 (P5, each spell as its RTK script; P1 and P3, on sale once it works, at its script's price) and
-- 2026-10-30 (Q3, spells only, the KSG chain later; Q4, Dagger to throat on any player on any map, no PK check), and
-- 2026-11-09 for Spy kit's traps ("Tick its full time": Toxic spray's poison takes its vita every beat for its whole
-- time, credited to the trap's owner, whatever the victim casts; "Line and slot only": Smoke screen on a player is its
-- line and its blinds slot, the view unchanged). The verbs here are Spy kit and Dagger to throat, and Skill up's ladder
-- (RAGE_LADDERS.skill_up, below; it climbs chungryong_rage). The others are rows on verbs that exist: Incognito on
-- Blend's hide (its script is Diviner's Vanish under its own key), Hear footstep and Assess opponent on Do's (the same
-- scripts), Mimic on Muse's disguise (Costume's script and numbers), Assassinate on #390's, and Apply stealth, whose
-- script's cast is empty (RTK casts nothing), on not_castable. Each is bound by its SpellParams.csv row, which carries
-- its numbers, and is the shape of its script, in that script's order. RTK is weight 0 for balance; these numbers are
-- its scripts', as RTK under P5.
--
-- Where the port parts from the scripts, on purpose, as the subpath verbs above part:
--   * Each wait is checked first, with this file's own line (subpath_waiting, or the ladder's gate). RTK waives Skill
--     up's and Dagger to throat's for a GM; no verb here waives anything for staff.
--   * A ghost and a mounted caster cast nothing (the engine's gates), where Skill up's canCast(0, ...) lets a ghost.
--     The cast pose is the engine's, on a cast that lands.
--   * Skill up strips no lesser fury on a refused cast: RTK's removeDuras(lesserFuries) runs before its mana check. A
--     fresh climb replaces whatever fury holds the rage slot, as Crossing swords' does.
--   * Spy kit's menu is not dropped by a later cast (RTK's cast handler frees a waiting script, sl_async_freeco).
--   * A player springs a trap by walking onto it (RTK also when a refused step, a refresh or a warp puts them on its
--     tile, clif_sendxy); with two traps on one tile the older springs (RTK: the first NPC its cell lists). Tripwire's
--     beat graphic plays over a creature every 1.5 s and over a player every second, as Insult's does. The
--     rest of the traps' rules are World.cs's (the Spy kit block, at TriggerTrapLocked and CheckPlayerTrapTrigger).
-- =========================================================================================================

-- Skill up (RTK Subpaths/Spy/skill_up.lua; Merchant's and Ranger's skill_up.lua are this file under their own keys).
-- Its own ladder on chungryong_rage: rage 6, 7, 9, 10, 12, 14 for 3,000, 4,711, 17,960, 53,646, 135,327, 269,420 mana
-- (tier 6 is the script's, its comment "TESTING ONLY" notwithstanding), no AC (the script has no recast), each line
-- after "[Skill up N] ", graphic 250 and sound 705 (its spell_effects.csv row, with its 150 s wait as the aether). The
-- first cast arms the row's 938 s run. Short of mana, "You do not have enough mana.", free; at tier 6, "You have
-- reached your max potential.", free. When the run lapses the caster keeps all their vita (its uncast only sets rage
-- 1; Session.RageLadderVitaKept).
RAGE_LADDERS.skill_up = {
  gated = true, label = "Skill up", weak = "You do not have enough mana.",
  top = "say", topLine = "You have reached your max potential.",
  tiers = {
    { mult = 6,  mana =   3000, ac = 0 },
    { mult = 7,  mana =   4711, ac = 0 },
    { mult = 9,  mana =  17960, ac = 0 },
    { mult = 10, mana =  53646, ac = 0 },
    { mult = 12, mana = 135327, ac = 0 },
    { mult = 14, mana = 269420, ac = 0 },
  },
}
RAGE_LINES.skill_up_spy = {
  "Your senses sharpen.",
  "You hone your skills.",
  "Agility becomes your strongest suit..",
  "Acquiring cat-like reflex.",
  "Incredible skill!",
  "Sagat would be jealous.",
}

-- Spy kit (RTK Subpaths/Spy/spy_kit.lua), two steps: the cast, then the menu's pick. The cast: inside its wait, the
-- wait line; short of `mana`, "Your will is too weak." (the script checks 1 and never takes it); then "You cast Spy
-- Kit." (its own capital K), the `duration` ms wait, and RTK's menu "Which trap would you like to use?" over Toxic
-- spray, Tripwire and Smoke screen, all before the pick, so a closed menu still costs the wait. The pick (spy_kit_pick)
-- sets that trap on the tile the caster stands on then, owned by the caster, gone in `durationMax` ms if nothing has
-- sprung it (ctx:setTrap), and says the script's line. Row: mana 1, duration 10000, durationMax 20000.
local SPY_KIT_LINE   = "You cast Spy Kit."
local SPY_KIT_PROMPT = "Which trap would you like to use?"
local SPY_KIT_TRAPS  = {
  ["Toxic spray"]  = { kind = "toxic_spray",  line = "You make a toxic spray." },
  ["Tripwire"]     = { kind = "tripwire",     line = "The tripwire has been set." },
  ["Smoke screen"] = { kind = "smoke_screen", line = "The smoke screen is set." },
}

function verbs.spy_kit(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  if ctx.mp < (row.mana or 0) then ctx:say("Your will is too weak."); return false end
  ctx:say(SPY_KIT_LINE)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:menu(SPY_KIT_PROMPT, "Toxic spray|Tripwire|Smoke screen", "spy_kit_pick")
  ctx:narrated()                                                   -- its line comes before the menu
  return true
end

function verbs.spy_kit_pick(ctx, row)
  local trap = SPY_KIT_TRAPS[ctx.answer]
  if not trap then return false end
  ctx:setTrap(trap.kind, row.durationMax or 0)
  ctx:say(trap.line)
  return true
end

-- Dagger to throat (RTK Subpaths/Spy/dagger_to_throat.lua). Inside its wait, the wait line; short of `mana`, "Your will
-- is too weak.", free. Then the mana, the `duration` ms wait and "You cast Dagger to throat.", whatever stands there;
-- and the living player on the faced tile, on any map with no PK check (Q4), reads "You feel the cold steel from a
-- blade pressed to your neck. ((<caster>))" and cannot Say or Shout for `durationMax` ms ("Your anxiety renders you
-- speechless." when they try, speech.lua:14-17; the mute speech status), and at its end reads "Your anxiety subsides."
-- (its SpellText.csv fade line, the script's uncast). A player already muted reads the line again and keeps the mute's
-- time, as RTK's setDuration leaves a running duration. Row: mana 5000, duration 1000000, durationMax 20000.
local THROAT_LINE = "You feel the cold steel from a blade pressed to your neck. ((%s))"

function verbs.dagger_to_throat(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  ctx:debitMana(mana)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  if ctx:facedPlayer() then
    ctx:tellTargetLine(string.format(THROAT_LINE, ctx.name))
    ctx:speechStatus("mute", row.durationMax or 0)
  end
  return true
end

-- =========================================================================================================
-- RANGER (PC subpath; RTK rtklua/Accepted/Spells/Subpaths/Ranger/ and NPCs/trap/rogue_traps/Ranger/). The project
-- owner, 2026-10-26 (P5, each spell as its RTK script; P1 and P3, on sale once it works, at its script's price), and
-- 2026-11-12 for Scouting trip's boxes ("Plain boxes": RTK's cannot run as written, at verbs.scouting_trip). The verbs
-- here are Pit trap, Carve arrow, Call companion and Scouting trip, and Skill up's lines (RAGE_LINES.skill_up_ranger, on
-- the Spy region's skill_up ladder). The others are rows on verbs that exist: Forest cover on Muse's disguise (Costume's
-- script with Ranger's numbers), Tree bark on Chongun's invincible (Invincibility's script with Ranger's numbers, as its
-- own comment says; its ward is in the hard-body set, Session.HardBodyWarded, so it stops swings only). Each is bound by
-- its SpellParams.csv row, which carries its numbers, and is the shape of its script, in that script's order. RTK is
-- weight 0 for balance; these numbers are its scripts', as RTK under P5. Call companion is built and not sold: its price
-- names boiled_meat, an item in no table here or in RTK.
--
-- Where the port parts from the scripts, on purpose, as the subpath verbs above part:
--   * Each wait is checked first, with this file's own line (subpath_waiting, or the ladder's gate). RTK waives Skill
--     up's, Carve arrow's (its mana check too), Call companion's (its mana too) and Scouting trip's (its mana too) for a
--     GM; no verb here waives anything for staff.
--   * A ghost and a mounted caster cast nothing (the engine's gates), where Skill up's canCast(0, ...) lets a ghost and
--     Scouting trip's script has no canCast at all. The cast pose is the engine's, on a cast that lands.
--   * A later cast does not drop Carve arrow's, Call companion's or Scouting trip's open menu or box (RTK's cast
--     handler frees a waiting script, sl_async_freeco), as for every menu here.
--   * Scouting trip's input box carries the script's question alone: RTK's two lines either side of the entry field
--     ("The noble", "has been scouting with me" or "needs their mark removed.") are not sent, as no input box here
--     sends them (Read karma's departure). A typed name is trimmed and found in any case, as every typed name here is.
--   * Scouting trip's legend is written with the caster's name in it: RTK writes "$player" with the caster's id beside
--     it and puts their name in at each showing (rtk/src/map/clif.c, the legends' tchaid), which this server's legends,
--     text alone, do not carry. The name is the one the caster has when they mark.
--   * Carve arrow's materials are taken with RTK's lines and order; an arrow that does not fit in the bag lies as a
--     pile of its own at the caster's feet, where RTK adds it to a matching pile already on that tile (rtk/src/map/pc.c,
--     pc_addtocurrent2): this server's floor never merges piles.
--   * A Pit trap's owner who logs out and back in inside its 20 s is gone to it here (the entity id is per login);
--     RTK finds them again by character id. The rest of the trap's rules are World.cs's (the Pit trap block).
-- =========================================================================================================

-- Skill up (RTK Subpaths/Ranger/skill_up.lua, Spy's skill_up.lua under the key skill_up_ranger, diffed: nothing else
-- differs): Spy's ladder (RAGE_LADDERS.skill_up, tier 6 the script's own though its comment says "TESTING ONLY") and
-- these lines, each after "[Skill up N] ". Its row's category names the ladder.
RAGE_LINES.skill_up_ranger = {
  "Your senses sharpen.",
  "You hone your skills.",
  "Agility becomes your strongest suit..",
  "Acquiring cat-like reflex.",
  "Incredible skill!",
  "Sagat would be jealous.",
}

-- Pit trap (RTK Subpaths/Ranger/pit_trap.lua, the table set_pit_trap; its trap NPC is NPCs/trap/rogue_traps/Ranger/
-- pit_trap.lua). Short of `mana`, "Your will is too weak.", for free. Then a pit trap on the caster's tile, owned by the
-- caster, gone in `durationMax` ms if nothing has sprung it (ctx:setTrap; RTK addNPC(..., 2, 1000, 20000, player.ID)),
-- the mana, and the engine's "You cast Pit trap.", the script's only line. No wait: the script's aethers is never used.
-- Its playSound(0) is silence here, as the rogue traps' is. What the trap does when sprung is World.cs's Pit trap
-- block. Row: mana 1000, durationMax 20000.
local PIT_TRAP_KIND = "pit_trap"

function verbs.pit_trap(ctx, row)
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  ctx:setTrap(PIT_TRAP_KIND, row.durationMax or 0)
  ctx:debitMana(mana)
  return true
end

-- Carve arrow (RTK Subpaths/Ranger/carve_arrow.lua), two steps: the cast, then the menu's pick, which asks again. The
-- cast: inside its wait, the wait line; short of `mana`, "Your will is too weak." (the script checks 8,000 and never
-- takes it); then "You cast Carve arrow.", the `duration` ms wait, and RTK's menu "What do you wish to make, Ranger?"
-- over the five arrows and, from marks 1 to 4, Sleep, Explosive, Dark and Deamon (the list is fixed at the cast and
-- carried to each pick). The pick: short of 3 Ginko wood, the box "You need some ginko wood to make this arrow."; short
-- of the arrow's reagent, the box "You need a <reagent> to make this arrow." (its Items.csv name); either ends it. Else
-- the 3 Ginko wood and the reagent go (ctx:takeItem, RTK's removeItem), one of the arrow comes (ctx:giveItem, RTK's
-- addItem: onto the floor of the caster's tile when the bag is full) and the menu comes again, until it is closed. A
-- closed menu makes nothing; the wait is armed by then. Row: mana 8000, duration 10000000.
local CARVE_PROMPT = "What do you wish to make, Ranger?"
local CARVE_WOOD, CARVE_WOOD_N = "ginko_wood", 3
local CARVE_ARROWS = {
  ["Basic wooden"] = { reagent = "chestnut",      arrow = "ranger_arrows" },
  ["Split head"]   = { reagent = "chestnut",      arrow = "split_head_arrows" },
  ["Cursed head"]  = { reagent = "chestnut",      arrow = "cursed_head_arrows" },
  ["Flame head"]   = { reagent = "pebble",        arrow = "flame_head_arrows" },
  ["Steel tip"]    = { reagent = "metal",         arrow = "steel_tip_arrows" },
  ["Sleep"]        = { reagent = "limestone",     arrow = "sleep_arrows" },
  ["Explosive"]    = { reagent = "limestone",     arrow = "explosive_arrows" },
  ["Dark"]         = { reagent = "tainted_staff", arrow = "dark_arrows" },
  ["Deamon"]       = { reagent = "tainted_staff", arrow = "deamon_arrows" },
}
local CARVE_BY_MARK = { "Sleep", "Explosive", "Dark", "Deamon" }   -- if player.mark >= 1 .. 4

function verbs.carve_arrow(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  if ctx.mp < (row.mana or 0) then ctx:say("Your will is too weak."); return false end
  ctx:say("You cast " .. ctx.spellName .. ".")
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  local options = "Basic wooden|Split head|Cursed head|Flame head|Steel tip"
  for rank, name in ipairs(CARVE_BY_MARK) do
    if ctx.mark >= rank then options = options .. "|" .. name end
  end
  ctx:menu(CARVE_PROMPT, options, "carve_arrow_pick", options)
  ctx:narrated()                                                   -- its line comes before the menu
  return true
end

function verbs.carve_arrow_pick(ctx, row)
  local carve = CARVE_ARROWS[ctx.answer]
  if not carve then return false end
  if ctx:itemCount(CARVE_WOOD) < CARVE_WOOD_N then
    ctx:dialog("You need some ginko wood to make this arrow.")
    return false
  end
  if ctx:itemCount(carve.reagent) < 1 then
    ctx:dialog("You need a " .. ctx:itemName(carve.reagent) .. " to make this arrow.")
    return false
  end
  ctx:takeItem(CARVE_WOOD, CARVE_WOOD_N)
  ctx:takeItem(carve.reagent, 1)
  ctx:giveItem(carve.arrow, 1)
  ctx:menu(CARVE_PROMPT, ctx.carried, "carve_arrow_pick", ctx.carried)   -- the script's while loop
  return true
end

-- Call companion (RTK Subpaths/Ranger/call_companion.lua, Employ troop's body with its own menu). Inside its wait, the
-- wait line; short of `mana`, "Your will is too weak.", for free. Then the spell's sound (22), "You cast Call
-- companion.", the mana and the `duration` ms wait, all before the menu, as the script orders them, and RTK's menu
-- "Which creature do you wish to call?" over its seven creatures, no portrait. The pick runs companion_pick: that
-- creature (mobs.csv call_companion_*, RTK's ids 708-714) owned by the caster for `durationMax` ms, on the faced tile
-- unless it is blocked or a creature or player stands there, else on the caster's own (ctx:summonTroop, RTK's
-- cotw_SpawnSetThreat, with Employ troop's kept departure: no threat bump on the caster's attacker), then "You summon a
-- <creature>" (no full stop, as the script). A closed menu summons nothing; the mana and the wait are gone. Row: mana
-- 2000, duration 420000, durationMax 600000.
local COMPANION_PROMPT  = "Which creature do you wish to call?"
local COMPANION_OPTIONS = "Red wolf|Green squirrel|Black lobster|Rabbit|Fox|Bear|Tiger"
local COMPANIONS = {
  ["Red wolf"] = "call_companion_red_wolf", ["Green squirrel"] = "call_companion_green_squirrel",
  ["Black lobster"] = "call_companion_black_lobster", ["Rabbit"] = "call_companion_rabbit",
  ["Fox"] = "call_companion_fox", ["Bear"] = "call_companion_bear", ["Tiger"] = "call_companion_tiger",
}

function verbs.companion_menu(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  ctx:fxSelf()                                                     -- its playSound(22)
  ctx:say("You cast " .. ctx.spellName .. ".")
  ctx:debitMana(mana)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:menu(COMPANION_PROMPT, COMPANION_OPTIONS, "companion_pick")
  ctx:narrated()                                                   -- its line comes before the menu
  return true
end

function verbs.companion_pick(ctx, row)
  local key = COMPANIONS[ctx.answer]
  if not key then return false end
  local name = ctx:summonTroop(key, row.durationMax or 0)
  if name ~= "" then ctx:say("You summon a " .. name) end
  return true
end

-- Scouting trip (RTK Subpaths/Ranger/scouting_trip.lua), four steps, because the script waits three times (its menu,
-- then a typed name, then its box). The cast: inside its wait, the wait line; short of `mana`, "Your will is too
-- weak.", for free; then the mana and the `duration` ms wait, both before the menu, as the script orders them, and
-- RTK's menu "What do you wish to do?" over "Mark a person" and "Remove a mark". No "You cast" line: the script sends
-- none. The pick asks the name in an input box ("Who will be granted the mark?" or "Who will have their mark
-- removed?"). The name, each refusal a plain box that ends it, in the script's order: anything but letters, spaces and
-- an apostrophe, "You can only enter letters and spaces." (RTK inputLetterCheck, after which the script stops on
-- Player(nil)); nobody online by it, "That player is currently not online."; the caster, "You cannot provide your own
-- recognition."; on another map or more than SCOUT_RANGE tiles off on either axis, "That person is not near you."
-- (distanceSquare). Then, inside the named player's own monitor, the mark: their saved registry count
-- scouted_with_rangers one more, their old legend gone and a new one at the end, "Scouted with Rangers N times, marked
-- by <caster> (<date>)" in icon 12 and colour 1 (ctx:markTarget); or the unmark: the count 0 and the legend gone
-- (ctx:unmarkTarget). Then the caster's box with the next arrow, "<player> has been recognized for scouting." or
-- "<player> has had their mark removed.", and once the caster answers it, one box with no button to the player, "You
-- have been recognized for scouting with the Rangers." or "You have had your mark removed for Scouting with Rangers by
-- <caster>.", which drops any conversation they had waiting (RTK's target:freeAsync()); the caster's script ends there
-- (ctx:dialogThenTarget). Row: mana 2000, duration 25000000.
-- The boxes are plain, with no portrait, and the player's box waits for nothing: the project owner's answer
-- (2026-11-12, "Plain boxes"). RTK's cannot run as written: each is dialogSeq({t, text}, ...) with `t` a global nothing
-- sets, so dialogSeq sets dialogType 1 (rtklua/Accepted/player.lua), whose branch of the engine's box draws the NPC it
-- looks up by the caster's own id with no check that there is one (rtk/src/map/clif.c, clif_scriptmes); and the
-- player's box is sent from the caster's coroutine, which then waits for a reply that the player's answer never brings.
local SCOUT_KEY    = "scouted_with_rangers"      -- the player's registry key, and its legend's name
local SCOUT_MARK   = "Mark a person"
local SCOUT_UNMARK = "Remove a mark"
local SCOUT_RANGE  = 10                          -- distanceSquare(player, target, 10)
local SCOUT_ICON, SCOUT_COLOR = 12, 1            -- addLegend(..., "scouted_with_rangers", 12, 1, player.ID)

function verbs.scouting_trip(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  ctx:debitMana(mana)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:menu("What do you wish to do?", SCOUT_MARK .. "|" .. SCOUT_UNMARK, "scouting_trip_pick")
  ctx:narrated()                                                   -- the script sends no line
  return true
end

function verbs.scouting_trip_pick(ctx, row)
  if ctx.answer == SCOUT_MARK then ctx:ask("Who will be granted the mark?", "scouting_trip_mark"); return true end
  if ctx.answer == SCOUT_UNMARK then ctx:ask("Who will have their mark removed?", "scouting_trip_unmark"); return true end
  return false
end

-- The typed name's refusals, in the script's order, each a plain box; true once the name is a player near the caster.
local function scout_found(ctx)
  if string.find(ctx.answer, "[^%a%s']") then ctx:dialog("You can only enter letters and spaces."); return false end
  if not ctx:pcTargetNamed(ctx.answer) then ctx:dialog("That player is currently not online."); return false end
  if ctx.targetIsSelf then ctx:dialog("You cannot provide your own recognition."); return false end
  if not ctx:targetWithin(SCOUT_RANGE) then ctx:dialog("That person is not near you."); return false end
  return true
end

function verbs.scouting_trip_mark(ctx, row)
  if not scout_found(ctx) then return false end
  local text = "Scouted with Rangers %d times, marked by " .. ctx.name .. " (" .. ctx.gameDate .. ")"
  if not ctx:markTarget(SCOUT_KEY, SCOUT_KEY, text, SCOUT_ICON, SCOUT_COLOR) then return false end
  ctx:dialogThenTarget(ctx.targetName .. " has been recognized for scouting.",
                       "You have been recognized for scouting with the Rangers.")
  return true
end

function verbs.scouting_trip_unmark(ctx, row)
  if not scout_found(ctx) then return false end
  if not ctx:unmarkTarget(SCOUT_KEY, SCOUT_KEY) then return false end
  ctx:dialogThenTarget(ctx.targetName .. " has had their mark removed.",
                       "You have had your mark removed for Scouting with Rangers by " .. ctx.name .. ".")
  return true
end

-- =========================================================================================================
-- MERCHANT (PC subpath; RTK rtklua/Accepted/Spells/Subpaths/Merchant/). The project owner, 2026-10-26 (P5, each spell
-- as its RTK script; P1 and P3, on sale once it works, at its script's price), and 2026-11-12 for Engrave and Gambling
-- ("Offers as written": RTK's scripts word the sum with Tools.formatValue, which RTK defines nowhere, so in RTK both
-- flows stop at their first offer; here the sum is written with RTK's commas, as Assess opponent's figures are. "As the
-- script means": Engrave's item list cannot run in RTK, at verbs.engrave_offer. "Find again by name": a party who has
-- logged off since, at each hand-off). The verbs here are Marketer guise, Pilfer, BekyunArrow, Engrave's and Gambling's
-- steps, and Skill up's lines (RAGE_LINES.skill_up_merchant, on the Spy region's skill_up ladder). Golden fist is a row
-- on Chongun's lesser_fury (Protectors fury's script with Merchant's numbers). Each is bound by its SpellParams.csv row,
-- which carries its numbers, and is the shape of its script, in that script's order. RTK is weight 0 for balance; these
-- numbers are its scripts', as RTK under P5. BekyunArrow is built and not sold: its price names merchant_token, an item
-- in no table here or in RTK.
--
-- Engrave and Gambling pass from player to player. RTK runs each hand-off as an `async` function in the coroutine of
-- the player it names first, after dropping that player's waiting script (target:freeAsync()); here each is a step
-- verb run on that player's own session when they answer (ctx:menuTarget, askTarget, boxTarget), so in a step's ctx
-- the player who answered is the caster, and what the step needs (names, the fee, the wager, the bag slot) is carried
-- from step to step in ctx.carried, '|' between the fields (a name holds letters only, a proposed engraving letters,
-- spaces and apostrophes, so no field holds a '|'; the engraving goes last).
--
-- Where the port parts from the scripts, on purpose, as the subpath verbs above part:
--   * Each wait is checked first, with this file's own line (subpath_waiting, or the ladder's gate). RTK waives Skill
--     up's, Gambling's and BekyunArrow's for a GM; no verb here waives anything for staff, and a GM picks up no
--     locked pile with Pilfer (RTK's canLoot lets one).
--   * A ghost and a mounted caster cast nothing (the engine's gates), where Skill up's canCast(0, ...) lets a ghost and
--     Engrave's script has no canCast at all. The cast pose is the engine's, on a cast that lands.
--   * The input boxes carry the script's question alone: RTK's words either side of the entry field ("I will be asking
--     for" ... "gold", "The player known as" ... "will be gambling.", "Type in a new engrave below.") are not sent, as no
--     input box here sends them (Read karma's departure). A typed name is trimmed and found in any case.
--   * A party who has logged off is found again by name when their step comes (the project owner's answer): gone, the
--     flow ends there, with the scripts' own lines where they check (Engrave's "That character is no longer online.",
--     Gambling's "One of the parties logged."), and no gold or item moves. RTK's objects keep a raw pointer to the
--     departed session (rtk/src/map/sl.c, typel_pushinst), which Gambling's own nil test can never catch.
--   * Engrave's offer and Gambling's two list No before Yes (the project owner, 2026-12-23), where RTK lists Yes first
--     (engrave.lua:31-35, gambling.lua:67-71 and :130-134): the 4.95 client's menu reply names no box, so a first pick
--     already on its way to a box the offer replaces is taken as the answer, and it should decline (as Reveal fate).
--   * RTK's popUp is the 0x0A message box of type 8, which this server has never shown on the 4.95 client; here it is
--     the box with no button every spell box here uses, with no portrait (ctx:popUp, popUpNamed).
--   * Engrave's item list tells two rows of one name apart as the bank's list does, "<name> (2)": the window answers
--     with a row's name, and the item picked is the one engraved (RTK's loop, had it run, took the first slot holding
--     the same kind of item).
--   * BekyunArrow's heal leaves vita and mana within their max (ctx:setHp, setMana); RTK's sets them with no cap, so at
--     full vita its caster stands 2.5% over until the next stat recalculation. Its player.attacker = player.ID has no
--     counterpart here.
-- =========================================================================================================

-- Skill up (RTK Subpaths/Merchant/skill_up.lua, Spy's skill_up.lua under the key skill_up_merchant, diffed: nothing else
-- differs): Spy's ladder (RAGE_LADDERS.skill_up, tier 6 the script's own though its comment says "TESTING ONLY") and
-- these lines, each after "[Skill up N] ". Its row's category names the ladder.
RAGE_LINES.skill_up_merchant = {
  "Your senses sharpen.",
  "You hone your skills.",
  "Agility becomes your strongest suit..",
  "Acquiring cat-like reflex.",
  "Incredible skill!",
  "Sagat would be jealous.",
}

-- Marketer guise (RTK Subpaths/Merchant/marketer_guise.lua). In any creature's form already, the cast ends that form
-- and nothing else, silently and for free (the script's checkIfCast(morphs) and removeDuras(morphs), before anything
-- else). Short of `mana`, "Your will is too weak."; with it nothing is spent, as the script checks its 125 and never
-- takes it. Then the spell's Morphs.csv look (52) for that row's 60 s in the caster's war-paint colour (RTK
-- disguiseColor = armorColor), with the spell's graphic (3) and sound (708) (ctx:wearForm); no line, as the script
-- sends none. At its end, or when a cast ends it, sound `amount` (410, the script's uncast) plays (Session.RevertMorph).
-- Row: mana 125, amount 410.
function verbs.guise(ctx, row)
  if ctx.morphed then ctx:endMorph(); return false end
  if ctx.mp < (row.mana or 0) then ctx:say("Your will is too weak."); return false end
  if not ctx:wearForm() then return false end
  ctx:narrated()
  return true
end

-- Pilfer (RTK Subpaths/Merchant/pilfer.lua). Short of `mana`, "Your will is too weak.", for free. Then the mana, the
-- spell's sound (4), the shout "I'll take that" (RTK talk(2)), and the tiles 1 to PILFER_REACH ahead: a tile any player
-- stands on is passed over, silently; from any other every item lying there comes to the caster, coins into the purse
-- and an item into the bag (its durability, engraved name and owner kept; what does not fit lies at the caster's feet
-- with the bag's line, RTK's addItem), each that RTK's canLoot refuses (another player stacked on the caster's tile, or
-- a death pile still locked to someone else) saying canLoot's line and then "But that would be stealing." (ctx:pilfer).
-- No "You cast" line: the script sends none. Row: mana 60.
local PILFER_REACH   = 2                         -- local spaces = 2
local PILFER_SHOUT   = "I'll take that"
local PILFER_REFUSAL = "But that would be stealing."

function verbs.pilfer(ctx, row)
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  ctx:debitMana(mana)
  ctx:fxSelf()                                                     -- its playSound(4)
  ctx:shout(PILFER_SHOUT)
  ctx:pilfer(PILFER_REACH, PILFER_REFUSAL)
  ctx:narrated()
  return true
end

-- BekyunArrow (RTK Subpaths/Merchant/bekyunarrow.lua). Inside its wait, the wait line. Then, in the script's order:
-- "You cast BekyunArrow.", the `duration` ms wait, and a heal of 2.5% of the vita and the mana the caster has (each
-- floored), all before its checks; then without Bekyun's spear (a plain one: RTK's hasItem passes over an engraved
-- stack) a box with the spear's icon, "You need his spear to craft arrows from."; without room for 5 Bekyun's set
-- (RTK's hasSpace), "Your inventory is full."; else the spear goes (removeItem's reason 9, "You gave Bekyun's spear.")
-- and five sets come (ctx:giveItem). No mana. Built and not sold (its price names merchant_token, in no item table).
-- Row: duration 10000000.
local BEKYUN_SPEAR, BEKYUN_SET, BEKYUN_SETS = "bekyuns_spear", "bekyuns_set", 5
local BEKYUN_HEAL  = 0.025
local BEKYUN_GAVE  = 9                           -- player:removeItem(item.yname, 1, 9)

function verbs.bekyun_arrow(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  ctx:say("You cast " .. ctx.spellName .. ".")
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:setHp(ctx.hp + math.floor(ctx.hp * BEKYUN_HEAL))
  ctx:setMana(ctx.mp + math.floor(ctx.mp * BEKYUN_HEAL))
  ctx:narrated()                                                   -- its line came first
  if ctx:itemCount(BEKYUN_SPEAR) < 1 then
    ctx:dialog("You need his spear to craft arrows from.", 0, 0, BEKYUN_SPEAR)
    return true
  end
  if not ctx:hasRoom(BEKYUN_SET, BEKYUN_SETS) then ctx:say("Your inventory is full."); return true end
  ctx:takeItem(BEKYUN_SPEAR, 1, BEKYUN_GAVE)
  ctx:giveItem(BEKYUN_SET, BEKYUN_SETS)
  return true
end

-- Engrave (RTK Subpaths/Merchant/engrave.lua), seven steps across two players, because the script waits seven times.
-- The cast, at its target as RTK's engine takes a "Which target?" spell (ctx:aimedTarget; nothing at all with none):
-- inside the engraver's saved engrave_timer (RTK os.time() against the registry), the box "You have engraved too
-- recently."; else the fee box "How much gold will you be asking for offering your services?". No mana, no line. The
-- engraver's first boxes, and the customer's offer and list, carry the item icon 71 (RTK convertGraphic(71, "item"),
-- coins_1000's icon); the boxes after the pick carry the picked item's icon at colour 0 (the script's {graphic = icon,
-- iconC} has no color key).
local ENGRAVE_TIMER = "engrave_timer"            -- the engraver's saved registry key (os.time() + 86400)
local ENGRAVE_WAIT  = 86400                      -- seconds
local ENGRAVE_ICON  = "coins_1000"               -- convertGraphic(71, "item"): Item.epf frame 71
local ENGRAVE_TYPES = { 3, 17 }                  -- inventoryItems[i].type >= 3 and <= 17
local ENGRAVE_MAX   = 18                         -- string.len(proposedName) > 18
local ENGRAVE_DONE  = "The item has been engraved."

-- The customer's offer (Q-A, "Offers as written": the fee with RTK's commas, as `commas` above writes them).
local function engrave_offer_text(engraver, cost)
  return engraver .. " is offering you their engraving services for " .. commas(cost) ..
         " gold. Are you willing to pay this amount?"
end

function verbs.engrave(ctx, row)
  local aimed = ctx:aimedTarget()
  if aimed == "none" then return false end                         -- RTK runs no script: silent, free
  if ctx.osTime < ctx:reg(ENGRAVE_TIMER) then
    ctx:dialog("You have engraved too recently.", 0, 0, ENGRAVE_ICON)
    return false
  end
  -- A creature carries no name: the fee step then stops where RTK's target:freeAsync() raises on one.
  ctx:ask("How much gold will you be asking for offering your services?", "engrave_fee",
          aimed == "player" and ctx.targetName or "", ENGRAVE_ICON)
  ctx:narrated()
  return true
end

-- The fee (RTK inputNumberCheck): anything but digits, the box "You can only enter numbers, no letters."; below 1, the
-- box "You must enter a positive number."; an empty answer ends it silently (RTK's nil < 1 raises). Each ends it, as the
-- script stops there. Aimed at a creature, nothing more. Then the customer, found again by name (gone: nothing more),
-- has their waiting conversation dropped and is asked in their own box, "<engraver> is offering you their engraving
-- services for <fee> gold. Are you willing to pay this amount?", No then Yes. Asked of the engraver themselves, the box
-- shows and its answer does nothing: RTK's own script drops it (its freeAsync on the caster, then its end).
function verbs.engrave_fee(ctx, row)
  local typed = ctx.answer
  if string.find(typed, "%D") then ctx:dialog("You can only enter numbers, no letters.", 0, 0, ENGRAVE_ICON); return false end
  local cost = tonumber(typed)
  if cost == nil then return false end
  if cost < 1 then ctx:dialog("You must enter a positive number.", 0, 0, ENGRAVE_ICON); return false end
  if ctx.carried == "" or not ctx:pcTargetNamed(ctx.carried) then return false end
  local nextStep = ctx.targetIsSelf and "" or "engrave_offer"
  ctx:menuTarget(engrave_offer_text(ctx.name, cost), "No|Yes", nextStep, ctx.name .. "|" .. string.format("%.0f", cost),
                 ENGRAVE_ICON)
  return true
end

-- The customer's answer, on the customer's session. "No": the engraver reads "<customer> has not accepted your offer.";
-- "Yes" short of the fee: "<customer> is unable to afford your services." (RTK popUp, to the engraver found again by
-- name; gone, told nothing). Else RTK's item list, as the script means it (the project owner's answer, "As the script
-- means"): RTK cannot show it, as its buy() is handed four of the seven tables it reads (rtk/src/map/sl.c, pcl_buy),
-- which crashes its map server when the customer carries an item it would list, and its answer is an item's name, which
-- the script compares with a number id, so no item is ever found. Here: the customer's items of types 3 to 17 in RTK's
-- item-list window, "What item would you like to engrave?", each under its engraved name and with its count; the item
-- picked is the one engraved.
function verbs.engrave_offer(ctx, row)
  local engraver, cost = string.match(ctx.carried, "^([^|]*)|([^|]*)$")
  cost = tonumber(cost)
  if engraver == nil or cost == nil then return false end
  if ctx.answer == "Yes" then
    if ctx.gold < cost then
      ctx:popUpNamed(engraver, ctx.name .. " is unable to afford your services.")
      return false
    end
  elseif ctx.answer == "No" then
    ctx:popUpNamed(engraver, ctx.name .. " has not accepted your offer.")
    return false
  else
    return false
  end
  ctx:pickItem("What item would you like to engrave?", ENGRAVE_TYPES[1], ENGRAVE_TYPES[2], "engrave_pick", ctx.carried,
               ENGRAVE_ICON)
  return true
end

-- The pick, on the customer's session: the name box over the picked item's icon, "Please type in some text that you
-- would like the item to be known as." for an item with no engraving, "Current Engrave: <engraving>" for one that has
-- one, each with "(You do not need to enter the asterisks (*))" below. A slot emptied since the pick: nothing more.
function verbs.engrave_pick(ctx, row)
  local slot = tonumber(ctx.answer)
  if slot == nil then return false end
  local item = ctx:slotItem(slot)
  if item == "" then return false end
  local current = ctx:slotEngraving(slot)
  local prompt
  if current == "" then
    prompt = "Please type in some text that you would like the item to be known as.\n\n(You do not need to enter the asterisks (*))"
  else
    prompt = "Current Engrave: " .. current .. "\n\n(You do not need to enter the asterisks (*))"
  end
  ctx:ask(prompt, "engrave_name", ctx.carried .. "|" .. string.format("%d", slot) .. "|" .. item, item, true)
  return true
end

-- The proposed name, on the customer's session: anything but letters, spaces and an apostrophe, the box "You can only
-- enter letters and spaces."; more than 18, the box "The proposed name is too long. Maximum of 18 characters." with the
-- next arrow, after which nothing; each over the picked item's icon. Else the engraver, found again by name (gone:
-- nothing more), has their waiting conversation dropped and is asked "<customer> has accepted your offer.\n\nProposed
-- name: ** <name> **\n\nDoes this name meet the Acceptable naming policy set forth in the Terms of Service?", Yes or No.
function verbs.engrave_name(ctx, row)
  local engraver, cost, slot, item = string.match(ctx.carried, "^([^|]*)|([^|]*)|([^|]*)|([^|]*)$")
  if engraver == nil then return false end
  local text = ctx.answer
  if string.find(text, "[^%a%s']") then ctx:dialog("You can only enter letters and spaces.", 0, 0, item, true); return false end
  if string.len(text) > ENGRAVE_MAX then
    ctx:dialogNext("The proposed name is too long. Maximum of 18 characters.", "", "", item, true)
    return false
  end
  if not ctx:pcTargetNamed(engraver) then return false end
  ctx:menuTarget(ctx.name .. " has accepted your offer.\n\nProposed name: ** " .. text ..
                 " **\n\nDoes this name meet the Acceptable naming policy set forth in the Terms of Service?",
                 "Yes|No", "engrave_policy", ctx.name .. "|" .. cost .. "|" .. slot .. "|" .. item .. "|" .. text, item, true)
  return true
end

-- The engraver's answer on the naming policy. "No": the customer reads "Your proposed engrave name does not meet the
-- standards set forth in the Terms of Service." (popUp; gone, told nothing). "Yes": "Are you sure you want to engrave the
-- item?", Yes or No, over the picked item's icon.
function verbs.engrave_policy(ctx, row)
  local customer, item = string.match(ctx.carried, "^([^|]*)|[^|]*|[^|]*|([^|]*)|")
  if customer == nil then return false end
  if ctx.answer == "No" then
    ctx:popUpNamed(customer, "Your proposed engrave name does not meet the standards set forth in the Terms of Service.")
    return false
  end
  if ctx.answer ~= "Yes" then return false end
  ctx:menu("Are you sure you want to engrave the item?", "Yes|No", "engrave_confirm", ctx.carried, item, true)
  return true
end

-- The engraver's confirm. "No": nothing. "Yes": the settle, inside both players' monitors (ctx:engraveItem): the
-- customer gone, the box "That character is no longer online."; short of the fee, the box "That character no longer
-- has enough gold to cover your cost."; each over the picked item's icon. Else the fee moves ("<fee> gold removed." to
-- the customer, "<fee> gold added." to the engraver), the engraver's engrave_timer is set to 24 h from now, the item in
-- the customer's picked bag slot is named "** <name> **" (whatever lies there now: RTK's item object is bound to the
-- slot), the customer's bag is drawn again, and both read "The item has been engraved.".
function verbs.engrave_confirm(ctx, row)
  if ctx.answer ~= "Yes" then return false end
  local customer, cost, slot, item, text = string.match(ctx.carried, "^([^|]*)|([^|]*)|([^|]*)|([^|]*)|(.*)$")
  if customer == nil then return false end
  local outcome = ctx:engraveItem(customer, tonumber(slot), "** " .. text .. " **", tonumber(cost), ENGRAVE_TIMER,
                                  ENGRAVE_WAIT, ENGRAVE_DONE)
  if outcome == "gone" then
    ctx:dialog("That character is no longer online.", 0, 0, item, true)
  elseif outcome == "short" then
    ctx:dialog("That character no longer has enough gold to cover your cost.", 0, 0, item, true)
  end
  return outcome == "done"
end

-- Gambling (RTK Subpaths/Merchant/gambling.lua), seven steps across three players. The cast: inside its wait, the wait
-- line; short of `mana`, "Your will is too weak." (the script checks 120 and never takes it); then the `duration` ms
-- wait and the name box "Who shall be gambling?". No line. Every box carries the coins' icon (RTK Item("coins_1")).
local GAMBLE_ICON  = "coins_1"
local GAMBLE_RANGE = 6                           -- distanceSquare(player, target, 6)
local GAMBLE_WAGERS = "1,000 Gold|10,000 Gold|100,000 Gold"
local GAMBLE_AMOUNTS = { ["1,000 Gold"] = 1000, ["10,000 Gold"] = 10000, ["100,000 Gold"] = 100000 }

-- The offer each gambler reads (Q-A, "Offers as written": the wager with RTK's commas).
local function gamble_offer_text(amount)
  return "A merchant is willing to assist you in your gamble of " .. commas(amount) ..
         " Gold. You and your opponent will each put in that amount and the winner will receive double back. Do you accept?"
end

function verbs.gambling(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  if ctx.mp < (row.mana or 0) then ctx:say("Your will is too weak."); return false end
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:ask("Who shall be gambling?", "gambling_first", "", GAMBLE_ICON)
  ctx:narrated()
  return true
end

-- A typed gambler's refusals, each a box that ends it, in the script's order: anything but letters, spaces and an
-- apostrophe, "You can only enter letters and spaces." (RTK inputLetterCheck); nobody online by it, "That player is not
-- online."; on another map or more than GAMBLE_RANGE tiles off on either axis, "That player is not close enough to
-- you.". True once the name is a player near the merchant.
local function gambler_found(ctx)
  if string.find(ctx.answer, "[^%a%s']") then ctx:dialog("You can only enter letters and spaces.", 0, 0, GAMBLE_ICON); return false end
  if not ctx:pcTargetNamed(ctx.answer) then ctx:dialog("That player is not online.", 0, 0, GAMBLE_ICON); return false end
  if not ctx:targetWithin(GAMBLE_RANGE) then ctx:dialog("That player is not close enough to you.", 0, 0, GAMBLE_ICON); return false end
  return true
end

-- The first gambler named: the merchant's menu "They will wager the amount of" over 1,000, 10,000 and 100,000 Gold.
function verbs.gambling_first(ctx, row)
  if not gambler_found(ctx) then return false end
  ctx:menu("They will wager the amount of", GAMBLE_WAGERS, "gambling_wager", ctx.targetName, GAMBLE_ICON)
  return true
end

-- The wager: the first gambler, found again by name (gone: nothing more), has their waiting conversation dropped and
-- reads the offer in their own box, No then Yes. The merchant named as the gambler: the box shows and its answer does
-- nothing (RTK's own script drops it).
function verbs.gambling_wager(ctx, row)
  local amount = GAMBLE_AMOUNTS[ctx.answer]
  if amount == nil or not ctx:pcTargetNamed(ctx.carried) then return false end
  local nextStep = ctx.targetIsSelf and "" or "gambling_accept"
  ctx:menuTarget(gamble_offer_text(amount), "No|Yes", nextStep, ctx.name .. "|" .. string.format("%d", amount), GAMBLE_ICON)
  return true
end

-- The first gambler's answer, on their session. "No": nothing. "Yes" short of the wager: "You do not have enough
-- gold." (their box). Else the merchant, found again by name (gone: nothing more), has their waiting conversation
-- dropped and is asked "Who will be trying their luck against this person?".
function verbs.gambling_accept(ctx, row)
  if ctx.answer ~= "Yes" then return false end
  local merchant, amount = string.match(ctx.carried, "^([^|]*)|([^|]*)$")
  amount = tonumber(amount)
  if merchant == nil or amount == nil then return false end
  if ctx.gold < amount then ctx:dialog("You do not have enough gold.", 0, 0, GAMBLE_ICON); return false end
  if not ctx:pcTargetNamed(merchant) then return false end
  ctx:askTarget("Who will be trying their luck against this person?", "gambling_second",
                ctx.name .. "|" .. string.format("%d", amount), GAMBLE_ICON)
  return true
end

-- The second gambler named, on the merchant's session: the typed gambler's refusals, and the first gambler again, "The
-- person cannot gamble against themselves."; then the second gambler has their waiting conversation dropped and reads
-- the offer in their own box, No then Yes (the merchant named: the box, and nothing on its answer, as above).
function verbs.gambling_second(ctx, row)
  local first, amount = string.match(ctx.carried, "^([^|]*)|([^|]*)$")
  amount = tonumber(amount)
  if first == nil or amount == nil then return false end
  if not gambler_found(ctx) then return false end
  if string.lower(ctx.targetName) == string.lower(first) then
    ctx:dialog("The person cannot gamble against themselves.", 0, 0, GAMBLE_ICON)
    return false
  end
  local nextStep = ctx.targetIsSelf and "" or "gambling_accept2"
  ctx:menuTarget(gamble_offer_text(amount), "No|Yes", nextStep,
                 first .. "|" .. ctx.name .. "|" .. string.format("%d", amount), GAMBLE_ICON)
  return true
end

-- The second gambler's answer, on their session. "No": nothing. "Yes" short of the wager: "You do not have enough
-- gold.". Else the merchant, found again by name (gone: nothing more), has their waiting conversation dropped and reads
-- "Both parties agreed to this gamble. Proceed to finish." with the next arrow.
function verbs.gambling_accept2(ctx, row)
  if ctx.answer ~= "Yes" then return false end
  local first, merchant, amount = string.match(ctx.carried, "^([^|]*)|([^|]*)|([^|]*)$")
  amount = tonumber(amount)
  if first == nil or amount == nil then return false end
  if ctx.gold < amount then ctx:dialog("You do not have enough gold.", 0, 0, GAMBLE_ICON); return false end
  if not ctx:pcTargetNamed(merchant) then return false end
  ctx:boxTarget("Both parties agreed to this gamble. Proceed to finish.", "gambling_run",
                ctx.name .. "|" .. first .. "|" .. string.format("%d", amount), GAMBLE_ICON)
  return true
end

-- The merchant's next arrow: two rolls of 1 to 100, then the settle inside both gamblers' monitors (ctx:settleWager;
-- the second gambler is the script's target1, checked first): either gone, the box "One of the parties logged."; either
-- short of the wager, "<name> tried to cheat, they no longer have the money they were offering to gamble."; else the
-- higher roll wins: graphic 2 over the winner, "You win." and "<wager> gold added." to them, "You lose." and "<wager> gold
-- removed." to the other; equal rolls, both read "There was a tie, so no gold removed." and the merchant the box "There
-- was a tie. No gold removed from either party.". The merchant gains nothing.
function verbs.gambling_run(ctx, row)
  local second, first, amount = string.match(ctx.carried, "^([^|]*)|([^|]*)|([^|]*)$")
  amount = tonumber(amount)
  if second == nil or amount == nil then return false end
  local roll1, roll2 = ctx:rollRange(1, 100), ctx:rollRange(1, 100)
  local outcome = ctx:settleWager(second, first, amount, roll1, roll2, "You win.", "You lose.",
                                  "There was a tie, so no gold removed.")
  local cheat = " tried to cheat, they no longer have the money they were offering to gamble."
  if outcome == "gone" then ctx:dialog("One of the parties logged.", 0, 0, GAMBLE_ICON)
  elseif outcome == "short1" then ctx:dialog(second .. cheat, 0, 0, GAMBLE_ICON)
  elseif outcome == "short2" then ctx:dialog(first .. cheat, 0, 0, GAMBLE_ICON)
  elseif outcome == "tie" then ctx:dialog("There was a tie. No gold removed from either party.", 0, 0, GAMBLE_ICON)
  end
  return true
end

-- =========================================================================================================
-- GEOMANCER (PC subpath; RTK rtklua/Accepted/Spells/Subpaths/Geomancer/). The project owner, 2026-10-26 (P5, each spell
-- as its RTK script; P1 and P3, on sale once it works, at its script's price), and 2026-11-12 for two of them: Exhume's
-- five creatures RTK has no row for ("Pick five creatures": stand-ins, mobs.csv dummy_horse, dummy_bull, dummy_pig,
-- dummy_skeleton and dummy_dragon); and the recognitions' Remove ("From the target": it takes the mark off the named
-- player, and Honor of the Three Sects counts the named player's tally). Reveal fate works as the project owner chose on
-- 2026-11-30 ("Fate rolls the sign", replacing 2026-11-16's "Keep it off"): the named player is asked and must accept,
-- the server rolls the good or bad sign, and every outcome lands on that player, at the script's sizes (experience at 99
-- as RTK, 2026-12-01; see verbs.reveal_fate). The verbs here are Reveal fate, Exhume, GreenPotion,
-- Elemental mastery, the five recognitions, Good earth and Soften skin (Earths Spite is Soften skin's body under its own
-- key); Read karma is Diviner's read_karma verb (Geomancer's read_karma.lua is that script under its own key); Hailstorm
-- and Ice bombardment are #390's splash_strike rows. Stone Casing has no script and stays as it is. Each verb is bound by
-- its SpellParams.csv row, which carries its numbers, and is the shape of its script, in that script's order. RTK is
-- weight 0 for balance; these numbers are its scripts', as RTK under P5.
--
-- Where the port parts from the scripts, on purpose, as the subpath verbs above part:
--   * Each wait is checked first, with this file's own line (subpath_waiting). RTK waives Good earth's and the
--     recognitions' for a GM; no verb here waives those for staff. Reveal fate arms no wait for a GM, as its script sets
--     its aether to 0 for one (:27-29; kept with the 2026-11-30 fix). Exhume's run on the caster ends with the session.
--     (A wait is saved with the character as time left, as every wait here is, so a relog does not end it: RTK keeps an
--     aether across a relog too.)
--   * A ghost and a mounted caster cast nothing (the engine's gates), where GreenPotion's, Reveal fate's and the
--     recognitions' scripts have no canCast at all. The cast pose is the engine's, on a cast that lands.
--   * A later cast does not drop a menu, an input box or a box these spells leave open (RTK's cast handler frees a waiting
--     script), as for every menu here.
--   * An input box carries the script's question alone (the recognitions' "The one known as" and "has caught my eye" are
--     not sent, as no input box here sends them: Read karma's departure), with the portrait the script set. A typed name
--     is trimmed and found in any case, as every typed name here is.
--   * A legend that names its marker ("$player") is written with the caster's name in it, as Scouting trip's is: RTK
--     writes "$player" with the caster's id and puts their name in at each showing, which this server's legends do not
--     carry.
--   * A menu's pick finds the named player again by name (any map) when it is made, as Forgive's does: one who has logged
--     out, or is logging out, by then is given nothing and nothing more happens. RTK's script holds the player's object
--     across its menus.
--   * Exhume's creatures and Good earth's traps follow the trap and spawn rules the earlier slices keep (World.cs's Good
--     earth block, Session.LuaSpawnHere).
-- =========================================================================================================

-- The recognitions' portrait: convertGraphic(803, "item"), icon 803, the Staff of chi's (Items.csv staff_of_chi), on
-- their input box, menus and boxes, as the scripts set npcGraphic to it before any of them.
local RECOG_ITEM = "staff_of_chi"
-- Reveal fate's portrait: NPC("Woodland Angel"), NPCs.csv row 8, look 49 in colour 0 (convertGraphic(npc.look,
-- "monster")), on its input box and its boxes.
local ANGEL_LOOK, ANGEL_COLOR = 49, 0

-- The recognitions' cast (honor_of_the_three_sects.lua and the four like it, :2-32), the same five times: inside its
-- wait, the wait line; short of `mana`, "Your will is too weak.", for free; then the mana and the `duration` ms wait (5 s),
-- both before the question, and the input box "Whom is it that has caught your eye?". The answer runs `step`.
local function recog_cast(ctx, row, step)
  if subpath_waiting(ctx, row) then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); return false end
  ctx:debitMana(mana)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:ask("Whom is it that has caught your eye?", step, "", RECOG_ITEM)
  ctx:narrated()                                                   -- the scripts send no line
  return true
end

-- The typed name's refusals, in the scripts' order, each a box with the portrait that ends it: anything but letters,
-- spaces and an apostrophe, "You can only enter letters and spaces." (inputLetterCheck, after which Player(nil) stops the
-- script); nobody online by it, "That player is currently not online."; the caster, "You cannot provide your own
-- recognition." (not for Elementalist's mark, whose check is commented out, :40). True once the name is a player.
local function recog_found(ctx, selfOk)
  if string.find(ctx.answer, "[^%a%s']") then ctx:dialog("You can only enter letters and spaces.", 0, 0, RECOG_ITEM); return false end
  if not ctx:pcTargetNamed(ctx.answer) then ctx:dialog("That player is currently not online.", 0, 0, RECOG_ITEM); return false end
  if ctx.targetIsSelf and not selfOk then ctx:dialog("You cannot provide your own recognition.", 0, 0, RECOG_ITEM); return false end
  return true
end

-- A recognition's box to the caster, with the portrait and no button.
local function recog_box(ctx, text) ctx:dialog(text, 0, 0, RECOG_ITEM) end

-- A menu with the recognitions' portrait, its pick running `step` with `carry`.
local function recog_menu(ctx, prompt, options, step, carry) ctx:menu(prompt, options, step, carry, RECOG_ITEM) end

-- The named player again, at a pick (`carried` is their name, or "name|more"); false, and nothing more, once gone.
local function recog_again(ctx)
  local name = string.match(ctx.carried, "^([^|]*)")
  return ctx:pcTargetNamed(name)
end

-- What follows the name in `carried` ("name|more").
local function recog_rest(ctx) return string.match(ctx.carried, "|(.*)$") or "" end

-- "Remove recognition" (the four scripts' last branch, and Elementalist's mark's): the named player's marks among
-- `marks` ({ name = legend name, label = what the menu shows }, in the script's order) in a menu "Which recognition would
-- you like to remove?" (target:hasLegend, the project owner's "From the target"); its pick runs `step`.
local function recog_offer_remove(ctx, marks, step)
  local names = {}
  for _, m in ipairs(marks) do names[#names + 1] = m.name end
  local held = {}
  for name in string.gmatch(ctx:targetLegends(table.concat(names, "|")), "[^|]+") do held[name] = true end
  local labels = {}
  for _, m in ipairs(marks) do if held[m.name] then labels[#labels + 1] = m.label end end
  recog_menu(ctx, "Which recognition would you like to remove?", table.concat(labels, "|"), step, ctx.targetName)
end

-- The remove's pick: the mark the label names comes off the named player (removeLegendbyName on the target, the project
-- owner's answer; the scripts take it off the caster), and the caster reads `line`.
local function recog_remove(ctx, marks, line)
  if not recog_again(ctx) then return false end
  for _, m in ipairs(marks) do
    if m.label == ctx.answer then
      if not ctx:legendTarget(m.name, "", "", 0, 0) then return false end
      recog_box(ctx, line)
      return true
    end
  end
  return false
end

-- Honor of the Three Sects (RTK Subpaths/Geomancer/honor_of_the_three_sects.lua). The cast and the name as above; then
-- the menu "What do you wish to bestow on them?". Each recognition, inside the named player's own monitor: their saved
-- registry key one more, their legend of that name gone and written again at the end, "<recognition> N times, recognized
-- by <caster>" in the script's icon and colour (ctx:markTarget), then the caster's box. The Elemental Arts legend counts
-- the named player's tally (the project owner's answer; the script reads the caster's, :71-72). "Remove recognition"
-- offers the named player's three marks and takes the picked one off them (the project owner's answer; the script takes
-- it off the caster, :146); their tallies stay. Row: mana 100, duration 5000.
local HONOR = {
  ["Elemental Arts recognition"] = { key = "practiced_the_elemental_arts", text = "Practiced the Elemental Arts",
                                     icon = 76, color = 5 },
  ["Flow of Qi recognition"]     = { key = "balanced_the_flow_of_qi", text = "Balanced the flow of Qi", icon = 122, color = 61 },
  ["Sage Study recognition"]     = { key = "studied_with_the_sages", text = "Studied with the Sages", icon = 145, color = 61 },
}
local HONOR_MARKS = {
  { name = "practiced_the_elemental_arts", label = "Practiced the elemental arts" },
  { name = "balanced_the_flow_of_qi",      label = "Balanced the flow of Qi" },
  { name = "studied_with_the_sages",       label = "Studied with the Sages" },
}
local RECOG_REMOVE = "Remove recognition"

function verbs.honor_sects(ctx, row) return recog_cast(ctx, row, "honor_sects_named") end

function verbs.honor_sects_named(ctx, row)
  if not recog_found(ctx, false) then return false end
  recog_menu(ctx, "What do you wish to bestow on them?",
             "Elemental Arts recognition|Flow of Qi recognition|Sage Study recognition|" .. RECOG_REMOVE,
             "honor_sects_pick", ctx.targetName)
  return true
end

function verbs.honor_sects_pick(ctx, row)
  if not recog_again(ctx) then return false end
  if ctx.answer == RECOG_REMOVE then recog_offer_remove(ctx, HONOR_MARKS, "honor_sects_remove"); return true end
  local h = HONOR[ctx.answer]
  if not h then return false end
  if not ctx:markTarget(h.key, h.key, h.text .. " %d times, recognized by " .. ctx.name, h.icon, h.color) then return false end
  recog_box(ctx, ctx.targetName .. " has been recognized for \"" .. h.text .. "\"")
  return true
end

function verbs.honor_sects_remove(ctx, row)
  return recog_remove(ctx, HONOR_MARKS, ctx.carried .. " has had their recognition removed for " .. ctx.answer)
end

-- Balance recognition (RTK Subpaths/Geomancer/balance_recognition.lua). The cast and the name as above; then the menu
-- "What do you wish to bestow on them?". Keeper or Disruptor, inside the named player's own monitor: both marks gone,
-- then "Keeper of Balance, Marked by <caster>" (icon 11, colour 1) or "Disruptor of Balance, Marked by <caster>" (11, 4)
-- (ctx:legendTarget), and the caster's box. "Remove recognition" offers the named player's marks and takes the picked
-- one off them (the project owner's answer). Row: mana 100, duration 5000.
local BALANCE = {
  ["Keeper recognition"]    = { key = "keeper_of_balance", text = "Keeper of Balance", color = 1 },
  ["Disruptor recognition"] = { key = "disruptor_of_balance", text = "Disruptor of Balance", color = 4 },
}
local BALANCE_MARKS = {
  { name = "keeper_of_balance",    label = "Keeper of Balance" },
  { name = "disruptor_of_balance", label = "Disruptor of Balance" },
}

function verbs.balance_recognition(ctx, row) return recog_cast(ctx, row, "balance_named") end

function verbs.balance_named(ctx, row)
  if not recog_found(ctx, false) then return false end
  recog_menu(ctx, "What do you wish to bestow on them?", "Keeper recognition|Disruptor recognition|" .. RECOG_REMOVE,
             "balance_pick", ctx.targetName)
  return true
end

function verbs.balance_pick(ctx, row)
  if not recog_again(ctx) then return false end
  if ctx.answer == RECOG_REMOVE then recog_offer_remove(ctx, BALANCE_MARKS, "balance_remove"); return true end
  local b = BALANCE[ctx.answer]
  if not b then return false end
  if not ctx:legendTarget("disruptor_of_balance|keeper_of_balance", b.key, b.text .. ", Marked by " .. ctx.name, 11, b.color) then
    return false
  end
  recog_box(ctx, ctx.targetName .. " has been recognized as a \"" .. b.text .. "\"")
  return true
end

function verbs.balance_remove(ctx, row)
  return recog_remove(ctx, BALANCE_MARKS, ctx.carried .. " has had their recognition removed for " .. ctx.answer)
end

-- Inner sect recognition (RTK Subpaths/Geomancer/inner_sect_recognition.lua). The cast and the name as above; then the
-- menu "What would you like to do?". "Recognize for specialized training": the menus "Which specialized training?" (Wu
-- Wei, Wu Xing, Tiaoli) and "Which level have they attained?" (Initiate, Apprentice, Follower, Sage, Master); then, inside
-- the named player's own monitor, that training's five level marks gone and "<training> <level>, Chosen by <caster>
-- (<date>)" in the training's icon and colour (ctx:legendTarget); then the caster's box with the next arrow, "<player> has
-- been recognized as a <training> <level>", and once they answer it one box to the player, "You have been recognized as a
-- <training> <level>", which drops any conversation they had waiting, the caster's script ending there
-- (ctx:dialogThenTarget). RTK sends that box from the caster's coroutine after target:freeAsync() (:102-109), the shape
-- Scouting trip's player box has, built as the project owner's answer for that box built it ("Plain boxes": one box that
-- drops their waiting conversation; the script ends there); the portrait is the script's own, the Staff of chi's.
-- "Remove recognition" offers each training the named player holds a level of and takes all five of its marks off them
-- (the project owner's answer; the script lists and removes the caster's own, :119, :136). Row: mana 100, duration 5000.
local SECT_TRAININGS = { "Wu Wei", "Wu Xing", "Tiaoli" }
local SECT_LEVELS = { "Initiate", "Apprentice", "Follower", "Sage", "Master" }
local SECT_ICONS = { 145, 76, 122 }
local SECT_COLORS = { 145, 5, 20 }
local SECT_RECOGNIZE = "Recognize for specialized training"

-- A training's mark for a level: "wu_wei_initiate" (string.lower of the training with "_" for " ", "_", the level).
local function sect_mark(training, level)
  return string.lower((string.gsub(training, " ", "_"))) .. "_" .. string.lower(level)
end

local function sect_marks(training)
  local names = {}
  for _, level in ipairs(SECT_LEVELS) do names[#names + 1] = sect_mark(training, level) end
  return table.concat(names, "|")
end

function verbs.inner_sect(ctx, row) return recog_cast(ctx, row, "inner_sect_named") end

function verbs.inner_sect_named(ctx, row)
  if not recog_found(ctx, false) then return false end
  recog_menu(ctx, "What would you like to do?", SECT_RECOGNIZE .. "|" .. RECOG_REMOVE, "inner_sect_pick", ctx.targetName)
  return true
end

function verbs.inner_sect_pick(ctx, row)
  if not recog_again(ctx) then return false end
  if ctx.answer == SECT_RECOGNIZE then
    recog_menu(ctx, "Which specialized training?", table.concat(SECT_TRAININGS, "|"), "inner_sect_training", ctx.targetName)
    return true
  end
  if ctx.answer ~= RECOG_REMOVE then return false end
  -- each training once for every level of it the named player holds, in the script's order (:113-123)
  local all = {}
  for _, training in ipairs(SECT_TRAININGS) do
    for _, level in ipairs(SECT_LEVELS) do all[#all + 1] = sect_mark(training, level) end
  end
  local labels = {}
  for name in string.gmatch(ctx:targetLegends(table.concat(all, "|")), "[^|]+") do
    for _, training in ipairs(SECT_TRAININGS) do
      if string.find(sect_marks(training), name, 1, true) then labels[#labels + 1] = training; break end
    end
  end
  recog_menu(ctx, "Which recognition would you like to remove?", table.concat(labels, "|"), "inner_sect_remove",
             ctx.targetName)
  return true
end

function verbs.inner_sect_training(ctx, row)
  for _, training in ipairs(SECT_TRAININGS) do
    if training == ctx.answer then
      recog_menu(ctx, "Which level have they attained?", table.concat(SECT_LEVELS, "|"), "inner_sect_level",
                 ctx.carried .. "|" .. training)
      return true
    end
  end
  return false
end

function verbs.inner_sect_level(ctx, row)
  if not recog_again(ctx) then return false end
  local training, level = recog_rest(ctx), ctx.answer
  local icon, color
  for i, t in ipairs(SECT_TRAININGS) do if t == training then icon, color = SECT_ICONS[i], SECT_COLORS[i] end end
  local known = false
  for _, l in ipairs(SECT_LEVELS) do if l == level then known = true end end
  if not icon or not known then return false end
  if not ctx:legendTarget(sect_marks(training), sect_mark(training, level),
                          training .. " " .. level .. ", Chosen by " .. ctx.name .. " (" .. ctx.gameDate .. ")", icon, color) then
    return false
  end
  ctx:dialogThenTarget(ctx.targetName .. " has been recognized as a " .. training .. " " .. level,
                       "You have been recognized as a " .. training .. " " .. level, 0, 0, RECOG_ITEM)
  return true
end

function verbs.inner_sect_remove(ctx, row)
  if not recog_again(ctx) then return false end
  for _, training in ipairs(SECT_TRAININGS) do
    if training == ctx.answer then
      if not ctx:legendTarget(sect_marks(training), "", "", 0, 0) then return false end
      recog_box(ctx, ctx.carried .. " has had their recognition removed for " .. training)
      return true
    end
  end
  return false
end

-- Neutrality recognition (RTK Subpaths/Geomancer/neutrality_recognition.lua). The cast and the name as above; then the
-- menu "What do you wish to bestow on them?". "Neutrality recognition", inside the named player's own monitor: the mark
-- gone and "Learned to walk the neutral path, Marked by <caster>" (icon 145, colour 1), then the caster's box. "Remove
-- recognition" offers the named player's mark and takes it off them (the project owner's answer). Row: mana 100,
-- duration 5000.
local NEUTRAL_KEY = "learned_to_walk_the_neutral_path"
local NEUTRAL_MARKS = { { name = NEUTRAL_KEY, label = "Learned to walk the neutral path" } }

function verbs.neutrality(ctx, row) return recog_cast(ctx, row, "neutrality_named") end

function verbs.neutrality_named(ctx, row)
  if not recog_found(ctx, false) then return false end
  recog_menu(ctx, "What do you wish to bestow on them?", "Neutrality recognition|" .. RECOG_REMOVE, "neutrality_pick",
             ctx.targetName)
  return true
end

function verbs.neutrality_pick(ctx, row)
  if not recog_again(ctx) then return false end
  if ctx.answer == RECOG_REMOVE then recog_offer_remove(ctx, NEUTRAL_MARKS, "neutrality_remove"); return true end
  if ctx.answer ~= "Neutrality recognition" then return false end
  if not ctx:legendTarget(NEUTRAL_KEY, NEUTRAL_KEY, "Learned to walk the neutral path, Marked by " .. ctx.name, 145, 1) then
    return false
  end
  recog_box(ctx, ctx.targetName .. " has been recognized for walking the neutral path")
  return true
end

function verbs.neutrality_remove(ctx, row)
  return recog_remove(ctx, NEUTRAL_MARKS, ctx.carried .. " has had their recognition removed for " .. ctx.answer)
end

-- Elementalist's mark (RTK Subpaths/Geomancer/elementalists_mark.lua). The cast and the name as above, the caster's own
-- name taken too (the script's check is commented out, :40); then the menu "What do you wish to bestow on them?".
-- "Recognize as elemental mage": the menu "Which element?" (Earth, Fire, Metal, Water, Wood); then, inside the named
-- player's own monitor, the five element marks gone and "Recognized as <element> Mage, by <caster> (<date>)" (icon 145,
-- colour 1), and the caster's box. "Remove recognition" offers the named player's element marks and takes the picked one
-- off them, as the script does. Row: mana 100, duration 5000.
local ELEMENTS = { "Earth", "Fire", "Metal", "Water", "Wood" }
local function element_mark(element) return "recognized_as_" .. string.lower(element) .. "_mage" end
local ELEMENT_MARKS = {}
for _, e in ipairs(ELEMENTS) do ELEMENT_MARKS[#ELEMENT_MARKS + 1] = { name = element_mark(e), label = e } end

function verbs.elementalist_mark(ctx, row) return recog_cast(ctx, row, "elementalist_named") end

function verbs.elementalist_named(ctx, row)
  if not recog_found(ctx, true) then return false end
  recog_menu(ctx, "What do you wish to bestow on them?", "Recognize as elemental mage|" .. RECOG_REMOVE, "elementalist_pick",
             ctx.targetName)
  return true
end

function verbs.elementalist_pick(ctx, row)
  if not recog_again(ctx) then return false end
  if ctx.answer == RECOG_REMOVE then recog_offer_remove(ctx, ELEMENT_MARKS, "elementalist_remove"); return true end
  if ctx.answer ~= "Recognize as elemental mage" then return false end
  recog_menu(ctx, "Which element?", table.concat(ELEMENTS, "|"), "elementalist_element", ctx.targetName)
  return true
end

function verbs.elementalist_element(ctx, row)
  if not recog_again(ctx) then return false end
  local names = {}
  for _, m in ipairs(ELEMENT_MARKS) do names[#names + 1] = m.name end
  for _, element in ipairs(ELEMENTS) do
    if element == ctx.answer then
      if not ctx:legendTarget(table.concat(names, "|"), element_mark(element),
                              "Recognized as " .. element .. " Mage, by " .. ctx.name .. " (" .. ctx.gameDate .. ")", 145, 1) then
        return false
      end
      recog_box(ctx, ctx.targetName .. " has been recognized as a " .. element .. " Mage")
      return true
    end
  end
  return false
end

function verbs.elementalist_remove(ctx, row)
  return recog_remove(ctx, ELEMENT_MARKS, ctx.carried .. " has had their " .. ctx.answer .. " mage recognition removed.")
end

-- Reveal fate (RTK Subpaths/Geomancer/reveal_fate.lua), as the project owner chose on 2026-11-30 ("Fate rolls the sign"),
-- three steps, because it waits twice (the Geomancer's name, then the named player's answer). Fixes of the script, each
-- the project owner's: no "Complete but disabled." box (:15); the named player is asked and must accept; the server rolls
-- the sign, 50/50, where the script asks the Geomancer ("Greetings Geomancer. How is the Chi aligned here?", :51-55, not
-- sent); every outcome lands on the named player, where most of the script's are written on the caster (`player.`,
-- :128-268); and the named player's Ba Gua legend counts their own tally, where the script reads the caster's (:282-288).
-- Experience stays the script's (the project owner's "As RTK", 2026-12-01): below 99 a quarter of the level's span, at 99
-- 25% of everything held given or 50% taken (:177-215), on the named player.
--
-- The cast: inside its wait, the wait line; short of `mana`, "Your will is too weak.", for free; then the input box "Whom
-- would you like to reveal their fate?" with the Woodland Angel's portrait.
function verbs.reveal_fate(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  if ctx.mp < (row.mana or 0) then ctx:say("Your will is too weak."); return false end
  ctx:ask("Whom would you like to reveal their fate?", "reveal_fate_named", "", "", false, ANGEL_LOOK, ANGEL_COLOR)
  ctx:narrated()                                                   -- the script sends no line
  return true
end

-- The name, each refusal a box with the Angel's portrait that ends it, for free: anything but letters, spaces and an
-- apostrophe, "You can only enter letters and spaces." (inputLetterCheck); nobody online by it, "That player is currently
-- not online." (any map, as RTK's Player(name)); the caster, "You cannot reveal your own fate.". Then, in the script's
-- order, the mana (what there is, as the script takes it with no second check) and the `duration` ms wait (none for a
-- GM: the script's aethers = 0, :27-29), before the question: so a "No", an unanswered question or a player who leaves
-- costs the cast, and a Geomancer cannot ask player after player. The question goes to the named player as Engrave's
-- offer does (ctx:menuTarget: their waiting conversation dropped, the menu on their own entity id, no portrait),
-- "<Geomancer> offers to reveal your fate. Do you accept?", No then Yes (No first: the 4.95 client's menu reply names no
-- box, so a first pick already on its way to a box this question replaces is taken as the answer, and it should decline,
-- not accept; #431's review, hunt 1); their answer runs reveal_fate_answer on THEIR
-- session with the Geomancer's name carried. The Geomancer is told nothing more (RTK tells the caster nothing).
local FATE_YES, FATE_NO = "Yes", "No"

function verbs.reveal_fate_named(ctx, row)
  if string.find(ctx.answer, "[^%a%s']") then
    ctx:dialog("You can only enter letters and spaces.", ANGEL_LOOK, ANGEL_COLOR); return false
  end
  if not ctx:pcTargetNamed(ctx.answer) then ctx:dialog("That player is currently not online.", ANGEL_LOOK, ANGEL_COLOR); return false end
  if ctx.targetIsSelf then ctx:dialog("You cannot reveal your own fate.", ANGEL_LOOK, ANGEL_COLOR); return false end
  ctx:debitMana(row.mana or 0)
  if (row.duration or 0) > 0 and not ctx.isGm then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:menuTarget(ctx.name .. " offers to reveal your fate. Do you accept?", FATE_NO .. "|" .. FATE_YES,
                 "reveal_fate_answer", ctx.name)
  return true
end

-- The outcomes, in the script's order (:57-84), and what each does to the named player, sizes as RTK.
local FATE_POSITIVE = {
  "You stand out from those around you.", "You feel creative.", "Your coinpurse feels heavier.", "The gods smile upon you.",
  "You're better in your specialized skill.", "You gain knowledge towards the next level.", "You are able to endure more.",
  "You're a good friend, and it shows.",
}
local FATE_NEGATIVE = {
  "You feel that people do not notice you.", "You lose your train of thought and fail to be creative.",
  "Your coinpurse feels lighter.", "The gods frown upon you.", "You're worse in your specialized skill.",
  "You lose knowledge towards the next level.", "You become weak and a bit faint.", "You feel you have let a friend down.",
}
local FATE_MARRIED_GOOD = "Married for love"
local FATE_MARRIED_BAD = { "Married for items", "Married for power", "Married for money" }
-- The crafts, in the script's order, its second "smelting" too (:144-158): registry keys no craft here sets yet
-- (crafting is planned work; nothing stands in for it).
local FATE_CRAFTS = "weaving|gemcutting|smelting|woodworking|jewelry making|metalworking|tailoring|scribing|potion making|" ..
                    "smelting|mining|woodcutting|fishing"
local FATE_FRIENDS = "needs_to_work_on_relationships|proven_to_be_good_friend"
local FATE_MARRIAGES = "married_for_items|married_for_power|married_for_money|married_for_love"
local FATE_CREATIVE_MS = 28800000                                 -- setDuration("creative", 28800000): 8 hours
local FATE_DISPEL_ANIM, FATE_DISPEL_SOUND = 10, 34                -- Spells/NPCs/dispell.lua: sendAnimation(10), playSound(34)
-- The dispel's flushDuration() ends every duration of dispel level 0 or less, this spell's own "creative" among them; the
-- shared flush does the same (#443), so the outcome names nothing.
local FATE_EXP = 0.25                                             -- below 99: a quarter of the level's span, both ways
local FATE_EXP_TOP_GAIN, FATE_EXP_TOP_LOSS = 0.25, 0.5            -- at 99: of everything held (:187, :206)
local function fate_marriage(text, key) return function(ctx) return ctx:legendTarget(FATE_MARRIAGES, key, text, 6, 1) end end
-- Each outcome, on the player target (the one who answered); false once they are gone, or where the script returns (the
-- base vita's floor).
local FATE_OUTCOME = {
  ["You stand out from those around you."] = function(ctx) return ctx:targetArmorColor(5) end,
  ["You feel that people do not notice you."] = function(ctx) return ctx:targetArmorColor(0) end,
  ["You feel creative."] = function(ctx) return ctx:targetDuration("creative", FATE_CREATIVE_MS) end,
  ["You lose your train of thought and fail to be creative."] =
    function(ctx) return ctx:dispelTarget(FATE_DISPEL_ANIM, FATE_DISPEL_SOUND) end,
  ["Your coinpurse feels heavier."] = function(ctx) return ctx:targetGold(10000, "10,000 gold added.") end,
  ["Your coinpurse feels lighter."] = function(ctx) return ctx:targetGold(-10000, "10,000 gold removed.") end,
  ["The gods smile upon you."] = function(ctx) return ctx:addTargetKarma(0.25) end,
  ["The gods frown upon you."] = function(ctx) return ctx:addTargetKarma(-0.25) end,
  ["You're better in your specialized skill."] =
    function(ctx) return ctx:targetCraft(FATE_CRAFTS, 0, 5, "You have gained some progress in ") end,
  ["You're worse in your specialized skill."] =
    function(ctx) return ctx:targetCraft(FATE_CRAFTS, 10, -5, "You have lost some progress in ") end,
  ["You gain knowledge towards the next level."] =
    function(ctx) return ctx:targetExp(FATE_EXP, FATE_EXP_TOP_GAIN, "You have gained some experience!") end,
  ["You lose knowledge towards the next level."] =
    function(ctx) return ctx:targetExp(-FATE_EXP, -FATE_EXP_TOP_LOSS, "You have lost some experience!") end,
  ["You are able to endure more."] = function(ctx) return ctx:targetBaseVita(25) end,
  ["You become weak and a bit faint."] = function(ctx) return ctx:targetBaseVita(-25) end,
  ["You're a good friend, and it shows."] =
    function(ctx) return ctx:legendTarget(FATE_FRIENDS, "proven_to_be_good_friend", "Proven to be a good friend", 6, 1) end,
  ["You feel you have let a friend down."] =
    function(ctx) return ctx:legendTarget(FATE_FRIENDS, "needs_to_work_on_relationships", "Needs to work on relationships", 1, 1) end,
  ["Married for love"] = fate_marriage("Married for love", "married_for_love"),
  ["Married for items"] = fate_marriage("Married for items", "married_for_items"),
  ["Married for power"] = fate_marriage("Married for power", "married_for_power"),
  ["Married for money"] = fate_marriage("Married for money", "married_for_money"),
}

-- The named player's answer, on their own session (ctx is them; ctx.carried is the Geomancer's name). "No": the
-- Geomancer, found again by name, reads "<player> declines to have their fate revealed."; nothing else happens. A reply
-- that is no pick, or a closed box (the 4.95 client sends nothing), runs nothing at all. "Yes": the Geomancer must still
-- be online (found again by name; gone, nothing lands); then the sign, 50/50 (ctx:rollRange(1, 2): 1 "disrupted", the
-- bad sign, 2 "flows well", the good, as the script's menu numbers them), then RTK's roll, 1 to 8, or 1 to 9 for a married
-- player, the ninth a marriage's (math.random(1, max)), and the outcome lands on the player who answered. Then the
-- Geomancer's "Performed N Ba Gua experiences" (icon 145, colour 128) on the Geomancer, the player's "Experienced the Ba
-- Gua N times, assisted by <Geomancer> (<date>)" counting their own tally, and one box to them with the outcome's words
-- and the Angel's portrait. "You become weak and a bit faint." at a player with less than 25 base vita ends there, as the
-- script returns (:221-223): no tally and no box.
function verbs.reveal_fate_answer(ctx, row)
  local geomancer = ctx.carried
  if ctx.answer == FATE_NO then
    if geomancer ~= "" and ctx:pcTargetNamed(geomancer) and not ctx.targetIsSelf then
      ctx:tellTargetLine(ctx.name .. " declines to have their fate revealed.")
    end
    return false
  end
  if ctx.answer ~= FATE_YES then return false end
  if geomancer == "" or not ctx:pcTargetNamed(geomancer) or ctx.targetIsSelf then return false end   -- gone: nothing
  ctx:targetSelf()
  local good = ctx:rollRange(1, 2) == 2
  local max = ctx.targetMarried and 9 or 8
  local pick = ctx:rollRange(1, max)
  local outcome
  if pick < 9 then outcome = (good and FATE_POSITIVE or FATE_NEGATIVE)[pick]
  elseif good then outcome = FATE_MARRIED_GOOD
  else outcome = FATE_MARRIED_BAD[ctx:rollRange(1, #FATE_MARRIED_BAD)] end
  if not FATE_OUTCOME[outcome](ctx) then return true end          -- gone, or the base vita's return: nothing more
  if ctx:pcTargetNamed(geomancer) and not ctx.targetIsSelf then
    ctx:markTarget("performed_ba_gua_experiences", "performed_ba_gua_experiences", "Performed %d Ba Gua experiences", 145, 128)
  end
  ctx:targetSelf()
  ctx:markTarget("experienced_the_ba_gua", "experienced_the_ba_gua",
                 "Experienced the Ba Gua %d times, assisted by " .. geomancer .. " (" .. ctx.gameDate .. ")", 145, 128)
  ctx:dialog(outcome, ANGEL_LOOK, ANGEL_COLOR)
  return true
end

-- Exhume (RTK Subpaths/Geomancer/exhume.lua). Inside its wait, the wait line; short of `mana`, "Your will is too
-- weak.", for free; then the `duration` ms wait (1,250 s) and a run of `durationMax` ms (100 s) whose beat each second
-- (RTK's player duration timer runs while_cast every second, the last as the run reaches 0, so the run is given one
-- millisecond past its last beat) takes `mana` (200), or, short of it, says "Your will is too weak." and ends the run
-- (setDuration("exhume", 0)). No line at the cast: the script sends none. While the run lasts an item dropped that is one
-- of the script's sixteen (on_drop_while_cast) is spent, one of it, nothing lands, graphic 14 plays over the caster and
-- that item's creature appears on the caster's own tile, unowned (exhume_cast_drop); any other item drops as always. Five
-- of the sixteen creatures exist in neither RTK's table nor this server's, so they are the project owner's stand-ins
-- ("Pick five creatures"): mobs.csv dummy_bull, dummy_pig, dummy_horse, dummy_skeleton and dummy_dragon, no-reward copies
-- of Large bull, Stubborn pig, Horse, Lesser skeleton and Dragon hatchling. Row: mana 200, duration 1250000, durationMax
-- 100000.
local EXHUME = {
  fox_fur = "dummy_fox", red_fox_fur = "dummy_blood_fox", light_fox_fur = "dummy_sun_fox", bears_liver = "dummy_bear",
  rat_meat = "dummy_rat", antler = "dummy_deer", beef = "dummy_bull", rare_pork = "dummy_pig", rabbit_meat = "dummy_rabbit",
  wool = "dummy_sheep", horse_meat = "dummy_horse", bone = "dummy_skeleton", dragons_tooth = "dummy_dragon",
  tigers_heart = "dummy_tiger", snake_meat = "dummy_snake", acorn = "dummy_squirrel",
}
local EXHUME_ANIM = 14                                            -- player:sendAnimation(14, 1)
local SELF_BEAT_MS = 1000                                         -- RTK's player duration timer, pc.c bl_duratimer

function verbs.exhume(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  if ctx.mp < (row.mana or 0) then ctx:say("Your will is too weak."); return false end
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:startSelfTick("exhume_beat", SELF_BEAT_MS, (row.durationMax or 0) + 1)
  ctx:narrated()                                                   -- the script sends no line
  return true
end

function verbs.exhume_beat(ctx, row)
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); ctx:endSelfTick(); return true end
  ctx:debitMana(mana)
  return true
end

function verbs.exhume_cast_drop(ctx, row)
  local creature = EXHUME[ctx.dropped]
  if not creature then return false end
  if not ctx:takeDropped() then return true end                   -- nothing to spend, or the caster going: nothing
  ctx:fx(EXHUME_ANIM, -1)
  ctx:spawnHere(creature)
  return true
end

-- GreenPotion (RTK Subpaths/Geomancer/green_potion.lua, the table create_green_potion). Inside its wait, the wait line.
-- No Limestone, the box "Where did you put that limestone?" with Limestone's icon; no Fine snake meat, "Where did you put
-- that Fine Snake Meat?" with its icon; either ends it, for free. Else one of each goes (ctx:takeItem, RTK's removeItem),
-- a Lime potion comes (ctx:giveItem, RTK's addItem: onto the caster's tile when the bag is full), the `duration` ms wait
-- (3,120 s) is armed, on a cast that made one only, and "You create a lime potion.". No mana: the script names 500 and
-- neither checks nor takes it. Row: duration 3120000.
function verbs.green_potion(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  if ctx:itemCount("limestone") < 1 then ctx:dialog("Where did you put that limestone?", 0, 0, "limestone"); return false end
  if ctx:itemCount("fine_snake_meat") < 1 then
    ctx:dialog("Where did you put that Fine Snake Meat?", 0, 0, "fine_snake_meat"); return false
  end
  ctx:takeItem("limestone", 1)
  ctx:takeItem("fine_snake_meat", 1)
  ctx:giveItem("lime_potion", 1)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:say("You create a lime potion.")
  ctx:narrated()
  return true
end

-- Elemental mastery (RTK Subpaths/Geomancer/elemental_mastery.lua), the cast and its menu's pick. The cast: in its own
-- form already, "Spell already cast." (hasDuration("elemental_mastery")); short of `mana`, "Your will is too weak."; both
-- free. Then the menu "Which element do you choose to manifest?" with no portrait. The pick: that manifest's look from the
-- spell's Morphs.csv row (Water 325, Fire 519, Earth 186, Metal 248, Wood 192) in the caster's war paint
-- (disguiseColor = player.armorColor) for the row's 120 s, as a form here, so any other form ends first (Wilderness
-- guise's and Chongun uniform's kept departure); it ends with nothing played, as its uncast. The mana is checked and
-- never taken, no wait is armed and no line is said, as the script. A closed menu does nothing. Row: mana 2000.
function verbs.manifest(ctx, row)
  if ctx.morphSpell == ctx.spellKey then ctx:say("Spell already cast."); return false end
  if ctx.mp < (row.mana or 0) then ctx:say("Your will is too weak."); return false end
  ctx:menu("Which element do you choose to manifest?",
           "Water manifest|Fire manifest|Earth manifest|Metal manifest|Wood manifest", "manifest_pick")
  ctx:narrated()
  return true
end

function verbs.manifest_pick(ctx, row)
  return ctx:morphTo(ctx.answer, true)
end

-- Good earth (RTK Subpaths/Geomancer/good_earth.lua). Inside its wait, the wait line; short of `mana`, "Your will is too
-- weak.", for free. Then an unowned trap (World.GoodEarthTrap, RTK's GoodEarthAsvTrapNpc) on each tile of the 3x3 around
-- the caster that is inside RTK's bounds, open and passable, with no NPC or trap on it, gone in GOOD_EARTH_TRAP_MS
-- (ctx:setTrapsAround; RTK addNPC(..., 2, 1000, 20000)); the `duration` ms wait (125 s); and a run of `durationMax` ms
-- (125 s) whose beat every 1.5 s (while_cast_1500) takes `mana` (100) while 90 s or more of the run remain, or, short of
-- it, says "Your will is too weak." and ends the run. No mana at the cast and no line: the script takes none and sends
-- none. What a trap does when stepped on is World.cs's Good earth block and Session.SpringGoodEarth. Row: mana 100,
-- duration 125000, durationMax 125000.
local GOOD_EARTH_TRAP = "good_earth"
local GOOD_EARTH_TRAP_MS = 20000                                  -- addNPC(..., 2, 1000, 20000)
local GOOD_EARTH_BEAT_MS = 1500                                   -- while_cast_1500
local GOOD_EARTH_CHARGED_MS = 90000                               -- if duration >= 90000

function verbs.good_earth(ctx, row)
  if subpath_waiting(ctx, row) then return false end
  if ctx.mp < (row.mana or 0) then ctx:say("Your will is too weak."); return false end
  ctx:setTrapsAround(GOOD_EARTH_TRAP, GOOD_EARTH_TRAP_MS)
  if (row.duration or 0) > 0 then ctx:setCooldown(ctx.spellKey, row.duration) end
  ctx:startSelfTick("good_earth_beat", GOOD_EARTH_BEAT_MS, row.durationMax or 0)
  ctx:narrated()                                                   -- the script sends no line
  return true
end

function verbs.good_earth_beat(ctx, row)
  if ctx:selfTickLeft() < GOOD_EARTH_CHARGED_MS then return true end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Your will is too weak."); ctx:endSelfTick(); return true end
  ctx:debitMana(mana)
  return true
end

-- Soften skin (RTK Subpaths/Geomancer/soften_skin.lua) and Earths Spite (earths_spite.lua, its body with armour +45), at
-- the target RTK's engine aims it at (ctx:aimedTarget, #421's: an aimed id within 21 tiles on the caster's map, else the
-- faced tile; nothing there, nothing and free). In the script's order, each refusal free: short of `mana`, "Not enough
-- mana."; a dead player, "That is no longer useful."; a player the caster may not attack (off a PvP map, this server's
-- canPK), "You cannot attack that target." (an NPC is no target, as RTK's engine runs no script at one); a curse already
-- on the target (checkIfCast(curses) or cursed), "Another spell of this type is in effect."; a protection, "The target is
-- already protected.". Then the curse lands (ctx:curseAimed): armour +`amount` (RTK's sign: the target takes more
-- damage) in the curses slot, for `duration` ms on a player (425 s), who reads "<caster> casts <spell> on you.", and for
-- `durationMax` ms on a creature (637.5 s: the script's 425 s as RTK's creature timer counts it, 1,000 off every 1.5 s, the
-- project owner's Insult ruling), whose graphic 34 is drawn again every 1.5 s while it holds (its while_cast); the spell's
-- sound plays at the caster and its graphic over the target; then the mana goes and the caster reads "You cast <spell>."
-- in the script's words ("Earths spite"). No wait. RTK's removal of the target's snare_trap duration is not
-- done here (Insult's kept departure): a Snare trap's armour stays under this one's (World.SnareTrapSlot). Row: mana 500,
-- amount 35 (45), category curses, stat armor, duration 425000, durationMax 637500.
local SOFTEN_WORDS = { soften_skin = "Soften skin", earths_spite = "Earths spite" }
local SOFTEN_BEAT_ANIM, CREATURE_BEAT_MS = 34, 1500

function verbs.soften(ctx, row)
  local aimed = ctx:aimedTarget()
  if aimed == "none" then return false end
  local mana = row.mana or 0
  if ctx.mp < mana then ctx:say("Not enough mana."); return false end
  if aimed == "player" and ctx.targetIsDead then ctx:say("That is no longer useful."); return false end
  if aimed == "player" and not ctx:mapPvp(ctx.map) then ctx:say("You cannot attack that target."); return false end
  if ctx:aimedHasStatus("curses") then ctx:say("Another spell of this type is in effect."); return false end
  if ctx:aimedHasStatus("protections") then ctx:say("The target is already protected."); return false end
  local word = SOFTEN_WORDS[ctx.spellKey] or ctx.spellName
  if not ctx:curseAimed(row.category or "curses", row.stat or "armor", row.amount or 0, row.duration or 0,
                        row.durationMax or 0, "curses|protections", ctx.name .. " casts " .. word .. " on you.",
                        SOFTEN_BEAT_ANIM, CREATURE_BEAT_MS) then
    return false
  end
  ctx:debitMana(mana)
  ctx:say("You cast " .. word .. ".")
  ctx:narrated()
  return true
end
