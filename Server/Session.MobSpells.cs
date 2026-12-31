using Shared;

namespace Server;

/// <summary>
/// Creatures casting spells at players — the <c>CastFromMob</c> path.
///
/// <para>RTK's spell scripts are caster-agnostic: <c>peck.cast(block, target)</c> takes a "block" that is a
/// mob as readily as a player, which is how a raven blinds you with the same script a rogue would use. Ours
/// aren't — <see cref="SpellContext"/> is bound to a <see cref="Session"/>, and generalising it would mean
/// reopening the player cast path (mana, aethers, the action budget, the spellbook, deflect rolls) for a
/// caster that needs none of it. So this is a deliberately narrow second door: a creature's repertoire is
/// DATA (game-data/MobSpells.csv), and each effect lands through the same primitive a player spell would
/// use — <see cref="ReceiveMobSpell"/> for damage, <see cref="ReceivePoison"/> for venom,
/// <see cref="ReceiveCurse"/> for the categorised statuses. Nothing here duplicates an effect.</para>
///
/// <para><b>Blind is the one honest gap.</b> RTK's peck does <c>target.blind = true</c> on a PC, and this
/// server has no player-blind state at all (our <c>BlindUntil</c> is mob-only, and no client-side mechanism
/// for darkening a player's view has been identified). A blind-effect row therefore occupies the
/// <c>blinds</c> exclusivity slot and prints its line — so cures work on it and the profile shows it — but
/// does not actually impair the player. Marked here rather than silently approximated.</para>
/// </summary>
public sealed partial class Session
{
    /// <summary>Take spell damage from a CREATURE. The mob twin of <see cref="ReceiveSpellDamage"/>: same
    /// deduction reduction and the same "magic ignores physical AC" rule (the AC pass belongs to swings, not
    /// spells), attributed to the mob so the message names it.
    ///
    /// <para><b>Harden Body stops this, as of #28.</b> It did not before — this method predates
    /// <c>Session.DamageImmune</c> and never had the check retrofitted — and RTK settles it: every creature
    /// spell it has that takes HP off a player (ion, call lightning, thunder touch, freeze, stormstrike,
    /// burn, venom, and the mythic boss's own Rockslide and gust) lands through
    /// <c>Player.removeHealthExtend</c>, which returns outright while a ward is up. The full reading is on
    /// <see cref="DamageIntake.IgnoresHardenBody"/>, along with the one creature spell that still slips past
    /// because it borrows the room-damage intake instead of this one (#79).</para></summary>
    internal void ReceiveMobSpell(int rawDmg, Mob caster, string spellName)
    {
        using var _ = EnterState();   // #29: cross-thread entry into this session's state
        TakeDamage(new DamageIntake(DamageKind.MobSpell, rawDmg)
        {
            IgnoresHardenBody = false,   // RTK ion/call_lightning/thunder_touch/freeze/stormstrike/burn/venom -> removeHealthExtend
            CritByte = HitCritByte,
            MiniText = $"{caster.Name} attacks you with {spellName} spell.",   // RTK peck.lua's own wording
            LogLine  = dmg => $"   -> mob {caster.Id} '{caster.Name}' cast {spellName} on {_char.Name} for {dmg} -> {_char.Hp}/{_char.MaxHp}",
        });
    }

    /// <summary>Take spell damage from a named NPC that is not a <see cref="Mob"/> — a mythic in its chamber,
    /// which is a dialog actor with a name and no creature behind it. The twin of
    /// <see cref="ReceiveMobSpell"/> in every term, differing only in where the chat line comes from: there
    /// is no <c>Mob</c> to build one out of, so the caller hands the whole line over.
    ///
    /// <para>That line is the entire reason this method exists (#79). Before it, the one caller reached for
    /// <see cref="ReceiveEnvironmentDamage"/> — the only intake that took a caller-supplied line — and
    /// inherited the room-damage exemption from Harden Body along with it. A mythic's Stormstrike is not
    /// room damage: RTK's Spells/NPCs/stormstrike.lua:9 is <c>target:removeHealthExtend(...)</c>, and
    /// <c>Player.removeHealthExtend</c> (player.lua:164-169) returns outright while a ward is up. So it is
    /// warded here, exactly as every other creature spell is.</para></summary>
    internal void ReceiveNpcSpell(int rawDmg, string casterName, string text)
    {
        TakeDamage(new DamageIntake(DamageKind.MobSpell, rawDmg)
        {
            IgnoresHardenBody = false,   // RTK stormstrike.lua:9 -> removeHealthExtend -> player.lua:164-169
            CritByte = HitCritByte,
            MiniText = text,
            LogLine  = dmg => $"   -> npc '{casterName}' spell hit {_char.Name} for {dmg} -> {_char.Hp}/{_char.MaxHp}",
        });
    }

    /// <summary>Take damage from the ROOM rather than from a creature — Sute's Cave cold tiles
    /// (<see cref="Session.TakeFrigidBlast"/>) are the only source, and since #79 the only CALLER. Identical
    /// to <see cref="ReceiveMobSpell"/> — same doze-break, same sleep amplifier, same deduction reduction,
    /// same AC-is-for-swings rule — except that there is no caster to attribute it to, so the caller supplies
    /// the whole line instead of it being built from a name.
    ///
    /// <para>A named caster wanting that same caller-supplied line belongs in <see cref="ReceiveNpcSpell"/>,
    /// not here. Reaching for this one because it takes a string is how a mythic's Stormstrike came to walk
    /// through a Harden Body ward for a year: the convenience was the line, the cost was the exemption.</para>
    ///
    /// <para><b>This is the one intake Harden Body does NOT stop</b>, and it is a sourced position rather
    /// than the gap it used to be: RTK's stepped-on traps take health off with the plain
    /// <c>removeHealth</c>, which has no ward check, while the traps that reach out and pick a target use
    /// the ward-checked <c>removeHealthExtend</c>. A cold tile is stepped on. See
    /// <see cref="DamageIntake.IgnoresHardenBody"/> for the reading and for what is thin about it.</para></summary>
    internal void ReceiveEnvironmentDamage(int rawDmg, string text)
    {
        using var _ = EnterState();   // #29: cross-thread entry into this session's state
        TakeDamage(new DamageIntake(DamageKind.Environment, rawDmg)
        {
            IgnoresHardenBody = true,   // RTK NPCs/trap/rogue_traps/{dart,death,spear,pit}_trap.lua -> plain removeHealth
            CritByte = HitCritByte,
            MiniText = text,
            LogLine  = dmg => $"   -> environment hit {_char.Name} for {dmg} -> {_char.Hp}/{_char.MaxHp} ({text})",
        });
    }

    /// <summary>Roll this creature's <c>onhit</c> spells because one of its swings just LANDED on us.
    ///
    /// <para>The other trigger — World.Tick's cast timer — cannot express "a one-in-four chance to venom you"
    /// however the numbers are set, because it re-rolls every 333ms tick until it passes: <c>Chance</c> only
    /// moves WHEN the cast lands, and <c>EveryMs</c> is what actually paces it. Hanging the roll on the blow
    /// makes the column mean what it says. It is also the shape the caverns' venom was observed having —
    /// you get poisoned by being hit, not by standing next to something.</para>
    ///
    /// <para>Called from <see cref="ApplyMobHit"/> on the landed blow only (a miss and a killing blow both
    /// skip it), which is already outside the world lock, so this is free to broadcast exactly as the timer
    /// path is. One spell per blow, first match in file order — the same rule the timer roll uses.</para></summary>
    internal void TryMobOnHitSpell(Mob caster)
    {
        if (IsDead) return;
        if (!Content.MobSpells.TryGetValue(caster.Key, out var repertoire)) return;
        foreach (var sp in repertoire)
        {
            if (!sp.OnHit) continue;
            if (Random.Shared.Next(Math.Max(1, sp.Chance)) != 0) continue;
            ApplyMobSpell(caster, sp);   // announce + fx + effect, identical to a timed cast
            return;
        }
    }

    /// <summary>Land one creature spell on this player. Called from World.Tick's post-lock resolve pass, so
    /// it is free to broadcast and to kill.</summary>
    internal void ApplyMobSpell(Mob caster, Content.MobSpellDef spell)
    {
        using var _ = EnterState();   // #29: cross-thread entry into this session's state
        if (IsDead) return;

        // The creature announces itself first (RTK: mob:talk(0, mob.name .. ": ** summons power **")), so the
        // shout lands before the damage rather than after the corpse hits the floor.
        string say = spell.PickSay();   // one of the row's "|"-separated alternatives
        if (say.Length > 0) _world.BroadcastArea(_char.Map, caster.X, caster.Y, SayHalfW, SayHalfH,
            p => p.SpeakEntity(0, caster.Id, AsciiBytes($"{caster.Name}: {say}")));
        // Both halves ride OUR tile (the spell lands on us) and are range-gated the way RTK gates them:
        // the graphic over the AREA box, the sound over the tighter SAMEAREA one. See World.SoundHalfW.
        // Neither when we are leaving or replaced: we are no longer standing there. What the spell does is not decided here: a
        // blow still lands on one who is leaving (the project owner, 2026-12-30), and TakeDamage refuses it for one replaced.
        if (!LeavingOrReplaced)
        {
            if (spell.Anim > 0) _world.BroadcastWideArea(_char.Map, _char.X, _char.Y, p => p.EffectOver(_char.Id, spell.Anim));
            if (spell.Sound > 0) _world.BroadcastSameArea(_char.Map, _char.X, _char.Y, p => p.SoundAt(spell.Sound, _char.Id));
        }

        switch (spell.Effect)
        {
            case "damage":
                ReceiveMobSpell(spell.Amount, caster, spell.Name);
                break;

            case "poison":
                // Already venomed: the `venoms` category holds ONE at a time, same rule as the curse branch
                // below, so a second creature's cast must not re-arm it. Without this, a room of casters
                // re-applies on every cooldown — which re-prints the "Poison courses through you." line and,
                // worse, keeps pushing the expiry out so a long venom never actually runs down.
                if (Poisoned) return;
                // `by` is the PLAYER to mark as a PvP foe after a tick; a creature therefore marks nobody.
                // Its venom otherwise ticks exactly like a player's, floor and all (TickPoison never kills).
                ReceivePoison(spell.Amount, spell.DurationMs, 0, spell.Anim, $"mob_{spell.Name}", spell.Name,
                              spell.PerTick, spell.TickMinMs, spell.TickMaxMs);
                break;

            case "curse":
            case "blind":   // see the class doc: slot + message only, no player-blind state exists
                if (HasStatusCategory(spell.Category)) return;   // one per family, same rule as a player curse
                ReceiveCurse(spell.Stat, -Math.Abs(spell.Amount), spell.DurationMs,
                             $"mob_{spell.Name}", spell.Name, spell.Category);
                SendMiniText($"{caster.Name} attacks you with {spell.Name} spell.");
                break;

            default:
                Log.Info($"   ?? MobSpells.csv: '{caster.Key}' has unknown effect '{spell.Effect}'");
                break;
        }
    }
}
