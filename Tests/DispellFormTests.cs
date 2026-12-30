using System.Reflection;
using System.Text;
using Protocol.Tk495;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A won Dispell ends the form its target wears (the project owner, 2026-12-29: "As RTK: the form ends with the other
/// spells.").
///
/// <para>RTK's <c>flushDuration()</c> with no argument ends every duration whose spell has dispel level 0 or less and runs
/// its uncast (<c>rtk/src/map/sl.c:6441-6496</c>, the test at <c>:6457</c>, the uncast at <c>:6491-6496</c>); a form's uncast
/// gives the real look back (<c>rtklua/Accepted/Spells/mage/beast.lua:37-42</c>). Every form spell is level 0
/// (<c>Spells.csv</c>, SplDispel). Before, only a disguise spell's form (Costume, Mimic, Forest cover) ended: a Dispell took
/// Beast's line out of the buff box and left the player a tiger to everyone, silently.</para>
///
/// <para>The forms are put on by the real cast (the 0x0F frame, a menu's 0x3A pick) and ended by a real one: another
/// player's Dispell, the wearer's own, or Reveal fate's dispel outcome (<c>Session.LuaDispelTarget</c>, as its verb calls
/// it). What each client is sent about the wearer is read off the wire (<see cref="Trail"/>). Content-free maps no other
/// class uses.</para>
///
/// <para>Also here: a look that runs out on a player who is gone by then, and a look ended by death or <c>@dispel</c>.</para>
/// </summary>
[Collection("world")]
public sealed class DispellFormTests
{
    private const ushort EndMap = 63860, EveryMap = 63861, LevelMap = 63862, LostMap = 63863, MountMap = 63864,
                         StealthMap = 63865, ClearMap = 63866, KeepMap = 63867, GoneMap = 63868, LapseMap = 63869;
    private const ushort CX = 30, CY = 30;
    private const uint Mana = 600_000, Hp = 10_000;
    private const int TenMinutes = 600_000;

    /// <summary>What a time read right after it was set may have lost to a busy machine.</summary>
    private const long SlackMs = 60_000;

    /// <summary>The creature a Costume is taken from: a graphic and colour no form here uses.</summary>
    private const ushort CreatureLook = 77;
    private const byte CreatureColor = 3;

    /// <summary>What the casts themselves play, left out of <see cref="Trail"/>: the Dispell verb's graphic over its caster
    /// (6), Reveal fate's over the player (10), and the sound of both.</summary>
    private const int DispellGraphic = 6, FateGraphic = 10, DispellSound = 34;

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static FieldInfo Field(string name) => typeof(Session).GetField(name, Private)!;
    private static MethodInfo Method(string name) => typeof(Session).GetMethod(name, Private)!;
    private static readonly FieldInfo MorphLook = Field("_morphLook"), MorphColor = Field("_morphColor"),
        MorphUntil = Field("_morphUntil"), DisguiseRun = Field("_disguiseRun"), NextActionTick = Field("_nextActionTick"),
        ActionCount = Field("_actionCount"), Leaving = Field("_leaving"), Buffs = Field("_buffs"),
        MorphKey = Field("_morphKey");
    private static readonly MethodInfo Capture = Method("CaptureTimedEffects"), Restore = Method("RestoreTimedEffects"),
        BuffBox = Method("BuffBoxText"), DieMethod = Method("Die"), TearDown = Method("TearDownWorldState");

    private readonly SessionFixture _fx;
    private static int _serial;

    public DispellFormTests(SessionFixture fx) => _fx = fx;

    // ===== a won Dispell ends the form ==========================================================================

    /// <summary>Each kind of form, the look its cast puts on, and what its end plays (nothing, but for Marketer
    /// guise's 410 and a disguise's graphic 16).</summary>
    private static readonly (string Key, string Worn, string End)[] Forms =
    {
        ("beast_mage",        "creature 29 0",  ""),
        ("gangrel_rogue",     "creature 23 0",  ""),
        ("dagger_uniform",    "creature 102 0", ""),
        ("wilderness_guise",  "creature 23 0",  ""),
        ("marketer_guise",    "creature 52 7",  "sound 410"),
        ("chongun_uniform",   "creature 37 7",  ""),
        ("elemental_mastery", "creature 519 7", ""),
        ("costume",           "creature 77 3",  "graphic 16"),
    };

    public static TheoryData<string, string> FormsByRoute
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var (key, _, _) in Forms)
                foreach (var how in new[] { "another", "own", "fate", "time" }) data.Add(key, how);
            return data;
        }
    }

    /// <summary>The form goes and the real look is back, for the wearer and for a player beside them, with what that form
    /// plays when its time runs out and nothing more: the "time" rows run the world's heartbeat over a lapsed form and expect
    /// the same frames. The buff box has no line for it, and the row saved afterwards holds nothing of it, where the row saved
    /// before did. The wearer reads only the caster's line, and Costume's own wait runs on (RTK's flush leaves the aether,
    /// <c>sl.c:6487-6489</c>). Red on 800835e for every form but Costume, by all three casts; the "time" rows and Costume are
    /// green before and after.</summary>
    [Theory]
    [MemberData(nameof(FormsByRoute))]
    public void AWonDispellEndsTheFormAsItsTimeWould(string key, string how)
    {
        var (_, worn, end) = Forms.Single(f => f.Key == key);
        string name = Content.SpellByKey(key)!.Name;
        var mob = AddCreature(EndMap, CX + 1, CY);
        var (watcher, wOut, _) = Player(EndMap, CX - 2, CY);
        var (v, vOut, vc) = Player(EndMap, CX, CY, key, "dispell_poet");
        try
        {
            string real = Real(v);
            TakeForm(v, key);
            Assert.Equal((worn, worn), (LastLook(wOut, v), LastLook(vOut, v)));
            Assert.Contains(name + " ", Box(v));
            Assert.Equal($"{key} True", SavedForm(v, key));

            string line = End(v, how, EndMap, () => { wOut.Clear(); vOut.Clear(); });

            var played = end.Length > 0 ? new[] { end } : Array.Empty<string>();
            Assert.Equal(played.Append("gone").Append(real), Trail(wOut, v));
            Assert.Equal(played.Append(real), Trail(vOut, v));
            Assert.False(v.IsMorphed);
            Assert.DoesNotContain(name, Box(v));
            Assert.Null(SpellCastSupport.BuffEntry(v, key));
            Assert.Equal(line.Length > 0 ? new[] { line } : Array.Empty<string>(), SpellCastSupport.MiniTexts(vOut));
            Assert.Equal(" False", SavedForm(v, key, mark: how == "time"));   // the flush itself marks the character to be saved
            Relog(v);
            Assert.False(v.IsMorphed);
            if (key == "costume") Assert.True(SpellCastSupport.AetherLeft(v, key) > 225_000 - SlackMs, "Costume's wait went too");
        }
        finally { Leave(EndMap, v, watcher); _fx.World.DespawnMob(EndMap, mob); }
    }

    /// <summary>Every form of <c>game-data/Morphs.csv</c>, by each way a form ends: nobody hears a sound or sees a graphic, but
    /// for Marketer guise's 410. Those are the forms' own scripts: none of the other uncasts plays anything
    /// (<c>rtklua/Accepted/Spells/mage/beast.lua:37-42</c>, <c>mage/gangrel.lua</c>, <c>rogue/beast.lua</c>, <c>feral.lua</c>,
    /// <c>gangrel.lua</c>, <c>rodent.lua</c>, <c>dagger_uniform.lua</c>, <c>Subpaths/Druid/druids_rodent.lua</c>,
    /// <c>Chongun/chongun_uniform.lua</c>, <c>Geomancer/elemental_mastery.lua</c>, and the five in
    /// <c>Barbarian/wilderness_guise.lua</c>), and Marketer guise's plays 410 (<c>Merchant/marketer_guise.lua</c>). The project owner, 2026-12-29, "as RTK".
    /// Red with sound 411 back in <c>Session.RevertMorph</c>, for every form but those three.</summary>
    [Theory]
    [InlineData("time")]
    [InlineData("a cast that ends it")]
    [InlineData("a won Dispell")]
    [InlineData("@dispel")]
    [InlineData("death")]
    public void EveryFormEndsAsItsScriptDoes(string how)
    {
        var keys = File.ReadLines(Path.Combine(RepoPaths.Root(), "game-data", "Morphs.csv")).Skip(1)
            .Select(l => l.Split(',')[0]).Where(k => k.Length > 0).ToList();
        Assert.True(keys.Count >= 29, $"{keys.Count} forms");
        var (watcher, wOut, _) = Player(EndMap, CX - 2, CY);
        try
        {
            foreach (string key in keys)
            {
                var (v, vOut, vc) = Player(EndMap, CX, CY);
                try
                {
                    Wear(v, key);
                    if (how == "time") End(v, how, EndMap, () => { wOut.Clear(); vOut.Clear(); });
                    else
                    {
                        wOut.Clear(); vOut.Clear();
                        if (how == "a won Dispell") v.ReceiveFlush(endHolds: true);
                        else v.WithState(() =>
                        {
                            if (how == "@dispel") v.DispelSelf();
                            else if (how == "death") { vc.Hp = 0; DieMethod.Invoke(v, null); }
                            else Assert.True(v.LuaEndMorph());
                        });
                    }
                    Assert.False(v.IsMorphed);
                    var want = key == "marketer_guise" ? new[] { "sound 410" } : Array.Empty<string>();
                    foreach (var to in new[] { wOut, vOut })
                        Assert.Equal((key, string.Join(" ", want)), (key, string.Join(" ", Trail(to, v).Where(t =>
                            t.StartsWith("sound", StringComparison.Ordinal) || t.StartsWith("graphic", StringComparison.Ordinal)))));
                }
                finally { Leave(EndMap, v); }
            }
        }
        finally { Leave(EndMap, watcher); }
    }

    /// <summary>Costume at a player (a copied look, not a creature's form) still ends, by all three casts and at its time:
    /// the real look, then graphic 16. Green on 800835e; red with that run left out of the flush.</summary>
    [Theory]
    [InlineData("another")]
    [InlineData("own")]
    [InlineData("fate")]
    [InlineData("time")]
    public void ACopiedLookStillEnds(string how)
    {
        var (model, _, _) = Player(EndMap, CX + 1, CY);
        model.WithState(() => { var c = CharacterOf(model); c.Sex = 1; c.Face = 12; });
        var (watcher, wOut, _) = Player(EndMap, CX - 2, CY);
        var (v, vOut, _) = Player(EndMap, CX, CY, "costume", "dispell_poet");
        try
        {
            string real = Real(v);
            v.Receive(SpellCastSupport.CastFrame(0));
            Assert.Equal((Real(model), Real(model)), (LastLook(wOut, v), LastLook(vOut, v)));

            End(v, how, EndMap, () => { wOut.Clear(); vOut.Clear(); });

            Assert.Equal(new[] { real, "graphic 16" }, Trail(wOut, v));
            Assert.Equal(new[] { real, "graphic 16" }, Trail(vOut, v));
            Assert.DoesNotContain("Costume", Box(v));
            Assert.True(SpellCastSupport.AetherLeft(v, "costume") > 225_000 - SlackMs, "Costume's wait went too");
        }
        finally { Leave(EndMap, v, watcher, model); }
    }

    /// <summary>A player in Beast who then copies another player's look wears both, and is seen as the creature. By all three
    /// casts and at their time, the copied look goes first, under the creature, then the creature: nobody is sent the copied
    /// player's look. The "time" row is the order the heartbeat already had. Red for the three casts with the form ended
    /// first (the copied look is then sent between the two).</summary>
    [Theory]
    [InlineData("another")]
    [InlineData("own")]
    [InlineData("fate")]
    [InlineData("time")]
    public void ACopiedLookUnderAFormIsNotShownOnTheWayOut(string how)
    {
        var (model, _, _) = Player(EndMap, CX + 1, CY);
        model.WithState(() => { var c = CharacterOf(model); c.Sex = 1; c.Face = 12; });
        var (watcher, wOut, _) = Player(EndMap, CX - 2, CY);
        var (v, vOut, _) = Player(EndMap, CX, CY, "costume", "dispell_poet");
        try
        {
            string real = Real(v);
            Wear(v, "beast_mage", 29);
            v.WithState(() => v.LuaDisguise(Content.SpellByKey("costume")!, TenMinutes));
            Assert.Equal((true, true), (v.IsMorphed, HasRun(v)));
            Assert.Equal("creature 29 0", LastLook(wOut, v));

            End(v, how, EndMap, () => { wOut.Clear(); vOut.Clear(); });

            Assert.Equal((false, false), (v.IsMorphed, HasRun(v)));
            Assert.Equal(new[] { "gone", "creature 29 0", "graphic 16", "gone", real }, Trail(wOut, v));
            Assert.Equal(new[] { "creature 29 0", "graphic 16", real }, Trail(vOut, v));
        }
        finally { Leave(EndMap, v, watcher, model); }
    }

    // ===== a target who is gone =================================================================================

    /// <summary>The caster has picked their target, and the target is gone before the flush reaches them. Logged out (the
    /// real teardown, run to its end first, so nothing here waits on a clock): the watcher is sent the figure going and
    /// nothing after it. Replaced by a second login (the real kick) and still on the map until their own connection unwinds:
    /// nothing until that teardown takes the figure off, and nothing after. What they wore is saved as it stood at the
    /// logout, also by the write the next login's kick makes. Red without <c>ReceiveFlush</c>'s test: each way of being gone
    /// with its own half of it left out.</summary>
    [Theory]
    [InlineData("beast_mage", "logout")]
    [InlineData("beast_mage", "second login")]
    [InlineData("costume", "logout")]
    [InlineData("costume", "second login")]
    public void ATargetWhoIsGoneIsNotDrawnAgain(string key, string how)
    {
        bool copied = key == "costume";
        var (model, _, _) = Player(GoneMap, CX + 1, CY);
        model.WithState(() => { var c = CharacterOf(model); c.Sex = 1; c.Face = 12; });
        var (watcher, wOut, _) = Player(GoneMap, CX - 2, CY);
        var (caster, _, _) = Player(GoneMap, CX, CY + 3);
        var (v, _, _) = Player(GoneMap, CX, CY);
        try
        {
            if (copied) v.WithState(() => v.LuaDisguise(Content.SpellByKey(key)!, TenMinutes));
            else Wear(v, key, 29);
            Assert.Equal((!copied, copied), (v.IsMorphed, HasRun(v)));
            Assert.True(caster.WithState(() => caster.LuaResolveNamedPcTarget(Content.SpellByKey("reveal_fate")!, v.CharName)));
            wOut.Clear();

            if (how == "logout") v.WithState(() => TearDown.Invoke(v, null));
            else Assert.True(v.KickForReplacement());
            var before = how == "logout" ? new[] { "gone" } : Array.Empty<string>();
            Assert.Equal(before, Trail(wOut, v));

            caster.WithState(() => caster.LuaFlushTarget(endHolds: true));

            Assert.Equal(before, Trail(wOut, v));
            Assert.Equal((!copied, copied), (v.IsMorphed, HasRun(v)));
            if (how == "logout") Assert.True(v.KickForReplacement());   // the next login's
            else v.WithState(() => TearDown.Invoke(v, null));
            _fx.World.TickOnceForTest();
            Assert.Equal(new[] { "gone" }, Trail(wOut, v));
            var row = _fx.Store.Load(v.CharName);
            Assert.Equal(CharacterLoadStatus.Ok, row.Status);
            Assert.Equal(copied ? "" : key, row.Character!.Effects.MorphKey);
        }
        finally { Leave(GoneMap, v, caster, watcher, model); }
    }

    /// <summary>The same when the look runs out by itself. The world's heartbeat has found it lapsed, and the player is gone
    /// before the heartbeat ends it: logged out (the real teardown, run to its end inside that beat, so nothing here waits on a
    /// clock), part-way through a teardown that has let go of its monitor (<c>_leaving</c> set, still on the map), or replaced
    /// by a second login and still on the map. The watcher is sent the figure going, once, and nothing else: no redraw, no
    /// graphic, no sound, on that beat or the next. With the look ended first and the logout after it, the watcher is sent the
    /// look's end as always and then the figure going, once. The row holds no lapsed form and no copied look; a form still
    /// running over a lapsed copied look is in it. Red without <c>RevertLapsedLooks</c>' test, each way of being gone with its
    /// own half of it left out; the "lapse first" rows are green without it.</summary>
    [Theory]
    [InlineData("form", "logout")]
    [InlineData("form", "part-way")]
    [InlineData("form", "second login")]
    [InlineData("form", "lapse first")]
    [InlineData("copied", "logout")]
    [InlineData("copied", "part-way")]
    [InlineData("copied", "second login")]
    [InlineData("copied", "lapse first")]
    [InlineData("both", "logout")]
    [InlineData("both", "part-way")]
    [InlineData("both", "second login")]
    [InlineData("both", "lapse first")]
    [InlineData("copied, the form runs on", "logout")]
    [InlineData("copied, the form runs on", "part-way")]
    [InlineData("copied, the form runs on", "second login")]
    [InlineData("copied, the form runs on", "lapse first")]
    public void ALookThatRunsOutOnAPlayerWhoIsGoneIsNotDrawnAgain(string lapsed, string how)
    {
        bool form = lapsed != "copied", copied = lapsed != "form", runsOn = lapsed.EndsWith("runs on", StringComparison.Ordinal);
        var (model, _, _) = Player(LapseMap, CX + 1, CY);
        model.WithState(() => { var c = CharacterOf(model); c.Sex = 1; c.Face = 12; });
        var (watcher, wOut, _) = Player(LapseMap, CX - 2, CY);
        var (v, _, _) = Player(LapseMap, CX, CY);
        try
        {
            string real = Real(v);
            if (form) Wear(v, "beast_mage", 29);
            if (copied) v.WithState(() => v.LuaDisguise(Content.SpellByKey("costume")!, TenMinutes));
            Assert.Equal((form, copied), (v.IsMorphed, HasRun(v)));
            _fx.World.TickOnceForTest();   // the sweep's one re-assert of the look just put on goes out first
            LapseNow(v, form: form && !runsOn, copied: copied);
            wOut.Clear();

            if (how == "lapse first") _fx.World.TickOnceForTest();
            else
                TickWith(() =>
                {
                    Assert.True(v.IsMorphExpired || v.IsDisguiseExpired);   // so this beat has it on its list
                    if (how == "logout") v.WithState(() => TearDown.Invoke(v, null));
                    else if (how == "part-way") v.WithState(() => Leaving.SetValue(v, true));
                    else Assert.True(v.KickForReplacement());
                });

            string[] atTheLapse = (how, lapsed) switch
            {
                ("logout", _) => new[] { "gone" },
                ("part-way" or "second login", _) => Array.Empty<string>(),
                (_, "form") => new[] { "gone", real },
                (_, "copied") => new[] { real, "graphic 16" },
                (_, "both") => new[] { "gone", "creature 29 0", "graphic 16", "gone", real },
                _ => new[] { "gone", "creature 29 0", "graphic 16" },
            };
            Assert.Equal(atTheLapse, Trail(wOut, v));
            if (how != "lapse first")
            {
                _fx.World.TickOnceForTest();
                Assert.Equal(atTheLapse, Trail(wOut, v));
            }

            if (how != "logout") v.WithState(() => TearDown.Invoke(v, null));
            _fx.World.TickOnceForTest();
            Assert.Equal(how == "logout" ? atTheLapse : atTheLapse.Append("gone"), Trail(wOut, v));

            var row = _fx.Store.Load(v.CharName);
            Assert.Equal(CharacterLoadStatus.Ok, row.Status);
            var e = row.Character!.Effects;
            string kept = runsOn ? "beast_mage" : "";
            Assert.Equal((kept, runsOn, runsOn), (e.MorphKey, e.MorphLook != 0, e.Buffs.Any(b => b.Key == "beast_mage")));
            var (next, _, nc) = Player(LapseMap, CX, CY);   // the next login's restore of that row
            try
            {
                next.WithState(() => { nc.Effects = e; Restore.Invoke(next, null); });
                Assert.Equal((runsOn, false), (next.IsMorphed, HasRun(next)));
                Assert.Equal(kept, next.LuaMorphSpell);
            }
            finally { Leave(LapseMap, next); }
        }
        finally { Leave(LapseMap, v, watcher, model); }
    }

    /// <summary>Every form Morphs.csv lists, not only the ones cast above: each spell's level is 0, as RTK's, and a Dispell
    /// ends the form. A form added to the file later is held to the same rule. Red on 800835e.</summary>
    [Fact]
    public void EveryFormInTheTableEnds()
    {
        var keys = Content.MorphSpells.Keys.Concat(Content.MorphDispatchSpells.Keys).ToList();
        Assert.True(keys.Count >= 30, $"only {keys.Count} forms are listed");
        var stayed = new List<string>();
        foreach (var key in keys)
        {
            var (v, _, _) = Player(EveryMap, CX, CY);
            try
            {
                Wear(v, key);
                Dispell(v, EveryMap);
                if (Look(v) != 0) stayed.Add($"{key} (level {Content.SpellByKey(key)?.Dispel})");
            }
            finally { Leave(EveryMap, v); }
        }
        Assert.Empty(stayed);
    }

    /// <summary>The level decides, not a list of forms: a form (and a copied look) under a spell of level 1 stays through a
    /// won Dispell, in the buff box and in the row; <c>@dispel</c>, which reads no level, ends it. No form has such a level
    /// today, so one is worn under Baekho's cunning's key. Red with every form ended.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFormOfAHigherLevelStays(bool creature)
    {
        const string key = "baekhos_cunning";
        var mob = creature ? AddCreature(LevelMap, CX + 1, CY) : null;
        var (model, _, _) = Player(LevelMap, CX + (creature ? 5 : 1), CY);
        model.WithState(() => { var c = CharacterOf(model); c.Sex = 1; c.Face = 12; });
        var (watcher, wOut, _) = Player(LevelMap, CX - 2, CY);
        var (v, _, _) = Player(LevelMap, CX, CY);
        try
        {
            string worn = creature ? $"creature {CreatureLook} {CreatureColor}" : Real(model);
            string real = Real(v);
            v.WithState(() => v.LuaDisguise(Content.SpellByKey(key)!, TenMinutes));
            Assert.Equal(worn, LastLook(wOut, v));
            wOut.Clear();

            Dispell(v, LevelMap);

            Assert.Empty(Trail(wOut, v));
            Assert.Equal(creature, v.IsMorphed);
            Assert.Equal(!creature, HasRun(v));
            if (creature) Assert.Equal($"{key} True", SavedForm(v, key));

            v.WithState(v.DispelSelf);
            Assert.Equal((false, false), (v.IsMorphed, HasRun(v)));
            Assert.Equal(real, LastLook(wOut, v));
        }
        finally { Leave(LevelMap, v, watcher, model); if (mob is not null) _fx.World.DespawnMob(LevelMap, mob); }
    }

    // ===== what stays as it was =================================================================================

    /// <summary>A lost roll changes nothing: the form, its line, and nobody is sent anything about the wearer. Green before
    /// and after.</summary>
    [Fact]
    public void ALostDispellLeavesTheForm()
    {
        for (int i = 0; i < 60; i++)
        {
            var (watcher, wOut, _) = Player(LostMap, CX - 2, CY);
            var (v, vOut, _) = Player(LostMap, CX, CY, will: 255, ac: -60);
            var (poet, pOut, _) = Player(LostMap, CX, CY + 3, "dispell_poet", will: 0);
            try
            {
                Wear(v, "beast_mage", 29);
                wOut.Clear(); vOut.Clear();
                poet.Receive(SpellCastSupport.CastFrame(0, v.PlayerId));
                if (!SpellCastSupport.MiniTexts(pOut).Contains("Something went wrong.")) continue;   // won: a fresh try
                Assert.True(v.IsMorphed);
                Assert.Empty(Trail(wOut, v));
                Assert.Empty(Trail(vOut, v));
                Assert.Empty(SpellCastSupport.MiniTexts(vOut));
                Assert.Contains("Beast ", Box(v));
                return;
            }
            finally { Leave(LostMap, v, poet, watcher); }
        }
        Assert.Fail("no Dispell lost in sixty casts");
    }

    /// <summary>A rider keeps the mount. In a form, they are drawn riding again once it ends; in none, a won Dispell redraws
    /// nothing. The first is red on 800835e.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARiderStaysMounted(bool form)
    {
        var (watcher, wOut, _) = Player(MountMap, CX - 2, CY);
        var (v, _, vc) = Player(MountMap, CX, CY);
        try
        {
            v.WithState(() => vc.Mounted = true);
            if (form) Wear(v, "beast_mage", 29);
            wOut.Clear();

            Dispell(v, MountMap);

            Assert.True(vc.Mounted);
            string riding = Real(v);
            Assert.StartsWith("human 0,3,", riding);
            Assert.Equal(form ? new[] { "gone", riding } : Array.Empty<string>(), Trail(wOut, v));
        }
        finally { Leave(MountMap, v, watcher); }
    }

    /// <summary>Invisible in a form: a stranger is shown no look at the Dispell itself, and the real, unfaded look on the
    /// heartbeat after it, when the stealth it ended is drawn, as for a player in no form. Red on 800835e (the stranger is
    /// then shown the tiger).</summary>
    [Fact]
    public void AnInvisibleWearerIsSeenAsThemselvesOnceTheStealthIsDrawnEnded()
    {
        var (watcher, wOut, _) = Player(StealthMap, CX - 2, CY);
        var (v, _, _) = Player(StealthMap, CX, CY);
        try
        {
            Wear(v, "beast_mage", 29);
            v.WithState(() => v.LuaSetStealth(TenMinutes));
            Assert.True(v.IsInvisible);
            wOut.Clear();

            Dispell(v, StealthMap);

            Assert.False(v.IsInvisible);
            Assert.Equal("", LastLook(wOut, v));
            _fx.World.TickOnceForTest();
            Assert.Equal(Real(v), LastLook(wOut, v));
            Assert.StartsWith("human 0,0,", Real(v));
        }
        finally { Leave(StealthMap, v, watcher); }
    }

    /// <summary>Death and <c>@dispel</c> end an ordinary form as they did: the creature taken off, and the
    /// wearer drawn (as a ghost after a death). Green before and after.</summary>
    [Theory]
    [InlineData("death")]
    [InlineData("dispel")]
    public void TheFullClearStillEndsAForm(string how)
    {
        var (watcher, wOut, _) = Player(ClearMap, CX - 2, CY);
        var (v, _, vc) = Player(ClearMap, CX, CY);
        try
        {
            Wear(v, "beast_mage", 29);
            wOut.Clear();
            v.WithState(() =>
            {
                if (how == "dispel") { v.DispelSelf(); return; }
                vc.Hp = 0;
                DieMethod.Invoke(v, null);
            });
            Assert.False(v.IsMorphed);
            Assert.Equal("gone", Trail(wOut, v)[0]);
            Assert.StartsWith(how == "dispel" ? "human 0,0," : "human 0,1,", LastLook(wOut, v));
        }
        finally { Leave(ClearMap, v, watcher); }
    }

    /// <summary>What a watcher and the wearer are sent, frame for frame, when death or <c>@dispel</c> clears a creature's form
    /// (Beast), a copied look (Costume at a player), a Costume run with no look (at an NPC), two of them at once, or none. With
    /// a form over a copied look nobody is sent the copied player's look: it ends first, under the creature, then the form, and
    /// the copied look still plays its own end (graphic 16). RTK has no order of its own: its death runs the uncasts in
    /// timer-slot order (<c>rtk/src/map/pc.c:2639</c>). The rows with a form and a copied look are red with the form ended
    /// first; the others are green either way.</summary>
    [Theory]
    [InlineData("form then copied", "death")]
    [InlineData("form then copied", "dispel")]
    [InlineData("copied then form", "death")]
    [InlineData("copied then form", "dispel")]
    [InlineData("form over a run with no look", "death")]
    [InlineData("form over a run with no look", "dispel")]
    [InlineData("form", "death")]
    [InlineData("form", "dispel")]
    [InlineData("copied", "death")]
    [InlineData("copied", "dispel")]
    [InlineData("a run with no look", "death")]
    [InlineData("a run with no look", "dispel")]
    [InlineData("none", "death")]
    [InlineData("none", "dispel")]
    public void TheFullClearSendsNobodyTheCopiedLook(string worn, string how)
    {
        bool noLook = worn.EndsWith("no look", StringComparison.Ordinal);
        var (model, _, _) = Player(ClearMap, CX + (noLook ? 5 : 1), CY);
        model.WithState(() => { var c = CharacterOf(model); c.Sex = 1; c.Face = 12; });
        var npc = noLook ? AddCreature(ClearMap, CX + 1, CY, npc: true) : null;
        var (watcher, wOut, _) = Player(ClearMap, CX - 2, CY);
        var (v, vOut, vc) = Player(ClearMap, CX, CY);
        try
        {
            void Copy() => v.WithState(() => v.LuaDisguise(Content.SpellByKey("costume")!, TenMinutes));
            if (worn == "copied then form") Copy();
            if (worn.Contains("form", StringComparison.Ordinal)) Wear(v, "beast_mage", 29);
            if (noLook || worn is "form then copied" or "copied") Copy();
            Assert.Equal((worn.Contains("form", StringComparison.Ordinal), worn is not ("form" or "none")), (v.IsMorphed, HasRun(v)));
            wOut.Clear(); vOut.Clear();

            v.WithState(() =>
            {
                if (how == "dispel") { v.DispelSelf(); return; }
                vc.Hp = 0;
                DieMethod.Invoke(v, null);
            });

            Assert.Equal((false, false), (v.IsMorphed, HasRun(v)));
            string real = Real(v);   // a ghost's after a death
            Assert.StartsWith(how == "dispel" ? "human 0,0,3," : "human 0,1,3,", real);
            var (watched, own) = Cleared[worn];
            Assert.Equal(watched.Select(t => t == "real" ? real : t), Trail(wOut, v));
            Assert.Equal(own.Select(t => t == "real" ? real : t), Trail(vOut, v));
        }
        finally { Leave(ClearMap, v, watcher, model); if (npc is not null) _fx.World.DespawnMob(ClearMap, npc); }
    }

    /// <summary>What the watcher and the wearer are sent by the full clear, "real" for the wearer's own look.</summary>
    private static readonly Dictionary<string, (string[] Watched, string[] Own)> Cleared = new()
    {
        ["form then copied"] = (new[] { "gone", "creature 29 0", "graphic 16", "gone", "real", "gone", "real" },
                                new[] { "creature 29 0", "graphic 16", "real" }),
        ["copied then form"] = (new[] { "gone", "creature 29 0", "graphic 16", "gone", "real", "gone", "real" },
                                new[] { "creature 29 0", "graphic 16", "real" }),
        ["form over a run with no look"] = (new[] { "gone", "real", "graphic 16", "gone", "real" },
                                            new[] { "real", "graphic 16", "real" }),
        ["form"]               = (new[] { "gone", "real", "gone", "real" }, new[] { "real" }),
        ["copied"]             = (new[] { "real", "graphic 16", "real" }, new[] { "real", "graphic 16", "real" }),
        ["a run with no look"] = (new[] { "graphic 16", "gone", "real" }, new[] { "graphic 16", "real" }),
        ["none"]               = (new[] { "gone", "real" }, new[] { "real" }),
    };

    /// <summary>With no Dispell, a relog keeps a form for the time it had left, under its own key. Green before and
    /// after.</summary>
    [Fact]
    public void ARelogAloneKeepsTheForm()
    {
        var (v, _, _) = Player(KeepMap, CX, CY);
        try
        {
            Wear(v, "beast_mage", 29);
            Assert.Equal("beast_mage True", SavedForm(v, "beast_mage"));
            Relog(v);
            Assert.True(v.IsMorphed);
            Assert.Equal("beast_mage", v.LuaMorphSpell);
            Assert.InRange((long)MorphUntil.GetValue(v)! - Environment.TickCount64, TenMinutes - SlackMs, TenMinutes);
        }
        finally { Leave(KeepMap, v); }
    }

    // ===== helpers ==============================================================================================

    /// <summary>Put the form of <paramref name="key"/> on by its real cast: the answer or the menu's pick it asks for, else
    /// the bare frame.</summary>
    private static void TakeForm(Session v, string key)
    {
        int pick = 0;
        switch (key)
        {
            case "beast_mage":    v.Receive(AnswerFrame("tiger")); break;
            case "gangrel_rogue": v.Receive(AnswerFrame("wolf")); break;
            case "wilderness_guise":  pick = 1; break;    // Wolf
            case "elemental_mastery": pick = 2; break;    // Fire manifest
            default: v.Receive(SpellCastSupport.CastFrame(0)); break;
        }
        if (pick > 0)
        {
            Bare(() => v.Receive(SpellCastSupport.CastFrame(0)));
            Bare(() => v.Receive(MenuFrame((byte)pick)));
            SpinWait.SpinUntil(() => v.IsMorphed, TimeSpan.FromSeconds(30));
        }
        Assert.True(v.IsMorphed, $"{key} put no form on");
    }

    /// <summary>Wear a form for ten minutes by the two steps the morph verb takes, its look the table's or
    /// <paramref name="look"/>.</summary>
    private static void Wear(Session v, string key, ushort look = 0)
    {
        var sp = Content.SpellByKey(key)!;
        ushort worn = look != 0 ? look
                    : Content.MorphFor(sp) is { } one ? one.Look : Content.MorphDispatchFor(sp)!.Value.Answers.Values.First();
        v.WithState(() => { v.LuaSetPendingMorph(worn, 0, 0, TenMinutes); v.LuaApplyMorph(sp); });
        Assert.True(v.IsMorphed, $"{key} put no form on");
    }

    /// <summary>End what <paramref name="v"/> wears: another player's won Dispell, their own (slot 1), Reveal fate's dispel,
    /// or its time run out on the world's heartbeat. <paramref name="clear"/> empties the recorders right before. Returns the
    /// line <paramref name="v"/> then reads, "" for none.</summary>
    private string End(Session v, string how, ushort map, Action clear)
    {
        switch (how)
        {
            case "another":
                return $"{Dispell(v, map, clear)} casts Dispell on you.";
            case "own":
                for (int i = 0; i < 60; i++)
                {
                    v.WithState(() => { NextActionTick.SetValue(v, 0L); ActionCount.SetValue(v, 0); });
                    uint before = CharacterOf(v).Mp;
                    clear();
                    v.Receive(SpellCastSupport.CastFrame(1, v.PlayerId));
                    if (CharacterOf(v).Mp < before) return "You cast Dispell.";   // a lost roll is free
                }
                throw new InvalidOperationException("no own Dispell won in sixty casts");
            case "fate":
                var (geo, _, _) = Player(map, CX, CY + 3);
                try
                {
                    clear();
                    geo.WithState(() =>
                    {
                        Assert.True(geo.LuaResolveNamedPcTarget(Content.SpellByKey("reveal_fate")!, v.CharName));
                        Assert.True(geo.LuaDispelTarget(FateGraphic, DispellSound));
                    });
                }
                finally { Leave(map, geo); }
                return "";
            default:
                _fx.World.TickOnceForTest();   // the sweep's one re-assert of the form just put on goes out first
                LapseNow(v, form: true, copied: true);
                clear();
                _fx.World.TickOnceForTest();
                return "";
        }
    }

    /// <summary>Put the end of what <paramref name="v"/> wears in the past: the creature's form and its buff box line, the
    /// copied look (or run with no look), or both.</summary>
    private static void LapseNow(Session v, bool form, bool copied) => v.WithState(() =>
    {
        long past = Environment.TickCount64 - 1;
        if (form && (ushort)MorphLook.GetValue(v)! != 0)
        {
            MorphUntil.SetValue(v, past);
            foreach (var line in (System.Collections.IEnumerable)Buffs.GetValue(v)!)
                if (line.GetType().GetField("Key")!.GetValue(line) is string key && key == (string)MorphKey.GetValue(v)!)
                    line.GetType().GetField("Expires")!.SetValue(line, past);
        }
        if (copied && DisguiseRun.GetValue(v) is { } run) run.GetType().GetProperty("Until")!.SetValue(run, past);
    });

    /// <summary>One beat of the world with <paramref name="between"/> run inside it, after the beat has listed the lapsed looks
    /// and before it ends them (<c>World.PhaseProbeForTest</c>). Only on this thread: the seam is static, and another world's
    /// beat may pass it.</summary>
    private void TickWith(Action between)
    {
        int thread = Environment.CurrentManagedThreadId, ran = 0;
        World.PhaseProbeForTest = () =>
        {
            if (Environment.CurrentManagedThreadId != thread) return;
            ran++;
            between();
        };
        try { _fx.World.TickOnceForTest(); }
        finally { World.PhaseProbeForTest = null; }
        Assert.Equal(1, ran);
    }

    /// <summary>A poet's won Dispell on <paramref name="v"/> through the real 0x0F frame, and the poet's name. A lost roll,
    /// which is free and changes nothing, is cast again by a fresh poet.</summary>
    private string Dispell(Session v, ushort map, Action? clear = null)
    {
        for (int i = 0; i < 60; i++)
        {
            var (poet, o, _) = Player(map, CX, CY + 3, "dispell_poet", will: 255);
            try
            {
                clear?.Invoke();
                poet.Receive(SpellCastSupport.CastFrame(0, v.PlayerId));
                if (SpellCastSupport.MiniTexts(o).Contains("You cast Dispell.")) return poet.CharName;
            }
            finally { Leave(map, poet); }
        }
        throw new InvalidOperationException("no Dispell won in sixty casts");
    }

    /// <summary>What <paramref name="outbound"/>'s client was told of <paramref name="who"/>, in order: "gone" (a 0x0E),
    /// "creature look colour" (0x07), "human" and the seven appearance bytes (0x33, 0x1d), "graphic n" over them (0x29), and
    /// every "sound n" (0x19) but Dispell's own. A look sent again unchanged (the sweep's re-assert) counts once.</summary>
    private static List<string> Trail(RecordingOutbound outbound, Session who)
    {
        uint id = who.PlayerId;
        var trail = new List<string>();
        foreach (var frame in outbound.Frames)
        {
            if (!TkPacket.TryParse(frame, out var pkt, out _)) continue;
            var b = TkCrypt.Crypt(pkt.Body, pkt.Increment, TkCrypt.LoginKey);
            string said = "";
            switch (pkt.Opcode)
            {
                case ServerOp.Despawn:
                    for (int i = 0, at = 1; i < b[0]; i++, at += 4) if (U32(b, at) == id) said = "gone";
                    break;
                case ServerOp.CreatureList:
                    for (int i = 0, n = (b[0] << 8) | b[1], at = 2; i < n; i++, at += 12)
                        if (U32(b, at + 4) == id) said = $"creature {((b[at + 8] << 8) | b[at + 9]) & 0x7fff} {b[at + 10]}";
                    break;
                case ServerOp.PlayerLook when U32(b, 5) == id: said = "human " + string.Join(",", b.Skip(10).Take(7)); break;
                case ServerOp.LookUpdate when U32(b, 0) == id: said = "human " + string.Join(",", b.Skip(5).Take(7)); break;
                case ServerOp.Effect when U32(b, 0) == id && b[4] - ServerConfig.Current.EfxWireOffset is var fx and not (DispellGraphic or FateGraphic):
                    said = $"graphic {fx}";
                    break;
                case ServerOp.Audio when b.Length >= 4 && ((b[2] << 8) | b[3]) is var sound and not DispellSound:
                    said = $"sound {sound}";
                    break;
            }
            if (said.Length > 0 && (trail.Count == 0 || trail[^1] != said)) trail.Add(said);
        }
        return trail;
    }

    private static string LastLook(RecordingOutbound outbound, Session who) =>
        Trail(outbound, who).LastOrDefault(t => t.StartsWith("human", StringComparison.Ordinal)
                                             || t.StartsWith("creature", StringComparison.Ordinal)) ?? "";

    /// <summary>The player's own look as a peer's client is sent it, whatever creature's form they wear.</summary>
    private static string Real(Session s)
    {
        var p = s.Snapshot();
        return $"human {p.Sex},{(p.Dead ? 1 : p.Faded ? 5 : p.Mounted ? 3 : 0)},{p.Face},{p.Armor},{p.ArmorColor},{p.Weapon},{p.Shield}";
    }

    /// <summary>Save the character and read the row back from the store: the form's key in it, and whether the buff list
    /// holds <paramref name="key"/>. With <paramref name="mark"/> the character is marked changed first; without, only what
    /// the server itself marked is written.</summary>
    private string SavedForm(Session s, string key, bool mark = true)
    {
        s.WithState(() => { if (mark) s.MarkDirty(); s.FlushNow(); });
        var load = _fx.Store.Load(s.CharName);
        Assert.Equal(CharacterLoadStatus.Ok, load.Status);
        var e = load.Character!.Effects;
        Assert.Equal(e.MorphKey.Length > 0, e.MorphLook != 0);
        return $"{e.MorphKey} {e.Buffs.Any(b => b.Key == key)}";
    }

    /// <summary>What the save would write, loaded back over the live timers, as an arrival does.</summary>
    private static void Relog(Session s) => s.WithState(() => { Capture.Invoke(s, null); Restore.Invoke(s, null); });

    private static ushort Look(Session s)
    {
        ushort look = 0;
        s.WithState(() => look = (ushort)MorphLook.GetValue(s)!);
        return look;
    }

    private static bool HasRun(Session s)
    {
        bool run = false;
        s.WithState(() => run = DisguiseRun.GetValue(s) is not null);
        return run;
    }

    private static string Box(Session s)
    {
        string text = "";
        s.WithState(() => text = (string)BuffBox.Invoke(s, null)!);
        return text;
    }

    private static Character CharacterOf(Session s) => (Character)Field("_char").GetValue(s)!;

    private static uint U32(byte[] b, int at) => (uint)((b[at] << 24) | (b[at + 1] << 16) | (b[at + 2] << 8) | b[at + 3]);

    /// <summary>The 0x0F cast frame of slot 0 for a question spell: the slot byte, then the typed answer, NUL-terminated.</summary>
    private static byte[] AnswerFrame(string answer) =>
        SessionFixture.Frame(ClientOp.Cast, new byte[] { 1 }.Concat(Encoding.ASCII.GetBytes(answer)).Append((byte)0).ToArray());

    /// <summary>A menu's pick, 1-based.</summary>
    private static byte[] MenuFrame(byte index)
    {
        var body = new byte[11];
        body[0] = 0x02;
        body[10] = index;
        return SessionFixture.Frame(ClientOp.NpcDialog, body);
    }

    /// <summary>Run <paramref name="body"/> on a thread with no synchronisation context, as a read loop runs a packet, so a
    /// menu's await resumes on the thread that answers it.</summary>
    private static void Bare(Action body)
    {
        Exception? fault = null;
        var t = new Thread(() => fault = Record.Exception(body)) { IsBackground = true };
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(60)), "the packet thread never finished");
        Assert.Null(fault);
    }

    private Mob AddCreature(ushort map, int x, int y, bool npc = false)
    {
        var mob = new Mob(_fx.World.AllocateMobId(), CreatureLook, (ushort)x, (ushort)y,
                          $"Form model {Interlocked.Increment(ref _serial)}", 50_000) { Color = CreatureColor, IsNpc = npc };
        _fx.World.AddMob(map, mob);
        return mob;
    }

    /// <summary>A level-99 man facing east in war paint 7, holding <paramref name="key"/> in slot 0 and
    /// <paramref name="second"/> in slot 1.</summary>
    private (Session session, RecordingOutbound outbound, Character c) Player(ushort map, int x, int y, string? key = null,
                                                                             string? second = null, byte will = 3, sbyte ac = 70) =>
        _fx.PlayerWith($"DispellForm{Interlocked.Increment(ref _serial)}", ch =>
        {
            ch.Level = 99;
            ch.MaxHp = Hp; ch.Hp = Hp;
            ch.MaxMp = Mana; ch.Mp = Mana;
            ch.Will = will;
            ch.Ac = ac;
            ch.Sex = 0; ch.Face = 3; ch.Dir = 1;
            ch.ArmorColor = 7;
            ch.MapXs = 100; ch.MapYs = 100;
            if (key is not null) ch.Spells.Add(Content.SpellByKey(key)!.Id);
            if (second is not null) ch.Spells.Add(Content.SpellByKey(second)!.Id);
        }, map, (ushort)x, (ushort)y);

    private void Leave(ushort map, params Session[] sessions)
    {
        foreach (var s in sessions) _fx.World.LeaveMap(s, map);
    }
}
