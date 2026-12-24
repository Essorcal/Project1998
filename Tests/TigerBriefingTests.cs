using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// The Tiger Essence briefing that a level-up brings (<c>Session.PushTigerEssence</c>, issue 448): it waits until no
/// other box can be on the player's screen, and it counts as seen only once its last page has been answered. RTK has
/// no such push (its tutor alone tells it, <c>main_tutorial_npc.lua:122-165</c>), so no rule here comes from RTK.
///
/// <para>Before this, the push was saved as seen as it started and sent page one at once, inside the action that paid
/// the experience. A box that action sent next (Reveal fate's outcome, a quest's thanks) took its place, and neither
/// the next level nor the tutor gave it again.</para>
///
/// <para>The briefing is sent from the thread pool, so every fact waits for it with a long bound (<see cref="Bound"/>)
/// and no fact needs it to be quick. "It does not come" is a look over <see cref="Quiet"/>: a slow machine can only
/// make that weaker, never make it fail.</para>
/// </summary>
[Collection("world")]
public sealed class TigerBriefingTests
{
    private const int TutorNpcId = 20;
    private const ushort OtherMap = 2;
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(900);   // three looks and more (TigerPollMs)

    private static readonly string[] Pages = TigerMailQuest.Briefing.SelectMany(b => b.Pages).ToArray();

    private static readonly FieldInfo Due = Field("_tigerDue");
    private static readonly MethodInfo Die = Method("Die"), TearDown = Method("TearDownWorldState"),
                                       AwaitShopReply = Method("AwaitShopReply");
    private static int _serial;

    private readonly SessionFixture _fx;
    public TigerBriefingTests(SessionFixture fx) => _fx = fx;

    // ---- it waits its turn ------------------------------------------------------------------------------------------

    /// <summary>
    /// <b>A plain kill brings the briefing at once</b>, with nothing asked of the player, and reading it to the last
    /// page is what marks it: not one page before. The tutor then goes on with his own chain and never says it again.
    /// <para>Red with the mark saved as page one goes out, the old order.</para>
    /// </summary>
    [Fact]
    public void APlainKillBringsItAtOnceAndReadingItToTheEndMarksIt()
    {
        var (s, o, c) = Warrior("Killer");
        try
        {
            OnOwnThread(() => s.AwardKillExp(1, c.Map, c.X, c.Y));
            Assert.Equal(6, c.Level);
            WaitForPageOne(s, o);
            ReadOn(s, o, from: 1, to: Pages.Length);                    // every page is up, the last not answered
            Assert.Equal(TigerMailQuest.Offered, Mark(s));
            OnOwnThread(() => s.Receive(Next()));
            Assert.Equal(TigerMailQuest.Released, Mark(s));
            Assert.False(s.DialogBusy);

            Assert.StartsWith("Greetings and welcome to my home.", Tutor(s, o).Text);
        }
        finally { Leave(s); }
    }

    /// <summary>
    /// <b>A level-up on the world's own thread works too</b>: a trap's kill, credited by owner id with no handler
    /// running and no monitor held (<c>World.ApplyTrapDamage</c>, which a pet's kill mirrors).
    /// </summary>
    [Fact]
    public void ATrapKillBringsItToo()
    {
        var (s, o, c) = Warrior("Trapper");
        try
        {
            var mob = new Mob(_fx.World.AllocateMobId(), 1, 6, 10, "Tiger briefing target", 5) { Exp = 1 };
            _fx.World.AddMob(c.Map, mob);
            var trap = typeof(World).GetMethod("ApplyTrapDamage", BindingFlags.NonPublic | BindingFlags.Instance)!;
            OnOwnThread(() => trap.Invoke(_fx.World, new object[] { c.Map, mob, 50, s.PlayerId }));
            Assert.Equal(6, c.Level);
            WaitForPageOne(s, o);
        }
        finally { Leave(s); }
    }

    /// <summary>
    /// <b>An award refused for sharing a tile owes nothing, and the paid one after it does</b> (#442). The Warrior is
    /// already level 6 and still owed the briefing, so only the refusal keeps it back: nothing is due, no box comes and
    /// nothing is saved. The other player steps off, and the same kill pays, levels and brings it.
    /// <para>Red with the push asked for before the refusal, and with the refusal taken out.</para>
    /// </summary>
    [Fact]
    public void ARefusedAwardOwesNothingAndAPaidOneDoes()
    {
        var (s, o, c) = Warrior("Stacked", ch =>
        {
            ch.Level = 6;
            ch.Exp = Content.ExpToNext(TigerMailQuest.WarriorPathId, 6) - 1;
        });
        var (other, _, _) = _fx.PlayerWith(Name("Bystander"), _ => { }, c.Map, c.X, c.Y);
        try
        {
            uint before = c.Exp;
            OnOwnThread(() => s.WithState(() =>
            {
                s.AwardKillExp(1, c.Map, c.X, c.Y);
                Assert.False((bool)Due.GetValue(s)!, "a refused award owes the briefing");
            }));
            Assert.Equal((before, (byte)6), (c.Exp, c.Level));
            StaysQuiet(s, o);
            Assert.Equal(0, Mark(s));

            OnOwnThread(() => other.WithState(() => _fx.World.SetPlayerPosition(other, c.X + 1, c.Y)));
            OnOwnThread(() => s.AwardKillExp(1, c.Map, c.X, c.Y));
            Assert.Equal(7, c.Level);
            WaitForPageOne(s, o);
        }
        finally { Leave(s); Leave(other); }
    }

    /// <summary>
    /// <b>Reveal fate shows its outcome first and the briefing after.</b> The outcome's box has no button, so nothing
    /// ever says it was closed. The briefing waits for a step, and a step that may have left the client before the box
    /// reached it does not count (<c>Session.BoxGraceMs</c>).
    /// <para>Red with the wait taken out (<c>NoOtherBoxUp</c> answering yes), and with the grace taken out.</para>
    /// </summary>
    [Fact]
    public void RevealFateShowsItsOutcomeFirst()
    {
        const string outcome = "You gain knowledge towards the next level.";
        var (target, o, c) = Warrior("Fated");
        var (caster, _, _) = _fx.PlayerWith(Name("Geomancer"), ch =>
        {
            ch.ClassName = "Geomancer"; ch.Level = 99;
            ch.MaxHp = ch.Hp = 10_000; ch.MaxMp = ch.Mp = 10_000;
            ch.Spells.Add(Content.SpellByKey("reveal_fate")!.Id);
        }, c.Map, 6, 10);
        try
        {
            target.BoxGraceMs = int.MaxValue;
            var rolls = new Queue<int>(new[] { 2, 6 });                 // the good sign, then the experience
            target.RollRangeForTest = (lo, _) => rolls.Count > 0 ? rolls.Dequeue() : lo;
            OnOwnThread(() => { caster.Receive(SpellCastSupport.CastFrame(0)); caster.Receive(Input(target.CharName)); });
            o.Clear();
            OnOwnThread(() => target.Receive(Pick(2)));                 // "Yes"
            Assert.Equal(6, c.Level);
            Assert.Equal(outcome, Boxes(o)[^1].Text);
            StaysQuiet(target, o, outcome);                             // the box may still be up

            OnOwnThread(() => target.Receive(Turn()));
            StaysQuiet(target, o, outcome);                             // a turn that may have crossed the box
            target.BoxGraceMs = 0;                                      // the same turn, long enough after the box
            WaitForPageOne(target, o);
            Assert.Equal(new[] { outcome, Pages[0] }, Boxes(o).Select(b => b.Text));
        }
        finally { Leave(target, caster); }
    }

    /// <summary>
    /// <b>The minor quest and the lesser alliance pay first and speak after</b>, and the briefing comes after what they
    /// say, once the player has answered it. Both are the real turn-in, said to the real NPC.
    /// <para>Red with the push sent from inside the award, the old order.</para>
    /// </summary>
    [Theory]
    [InlineData("minor quest", "Thank you for your efforts!")]
    [InlineData("lesser alliance", "You have proven yourself worthy!")]
    public void AQuestThatPaysAndThenSpeaksIsHeardFirst(string quest, string thanks)
    {
        var (say, word, setUp) = quest == "minor quest" ? MinorQuestTurnIn() : AllianceTurnIn();
        var (s, o, c) = Warrior("Quester", setUp);
        try
        {
            int before = c.Level;
            OnOwnThread(() => s.WithState(() => _ = say(s, word)));
            Assert.True(c.Level > before && c.Level >= TigerMailQuest.MinLevel, $"level {before} -> {c.Level}");
            Assert.StartsWith(thanks, Assert.Single(Boxes(o)).Text);
            StaysQuiet(s, o, Boxes(o)[0].Text);
            Assert.True(s.DialogBusy, "the quest's page was let go");

            OnOwnThread(() => s.Receive(Next()));
            WaitForPageOne(s, o);
            Assert.Equal(2, Boxes(o).Count);
        }
        finally { Leave(s); }
    }

    /// <summary>
    /// <b>A script that lets the monitor go half way is still one script.</b> The reply's handler pays, then waits for
    /// another player's monitor, which drops its own (<c>EnterState</c>'s descending case; the Lua gate does the same),
    /// then speaks. The briefing must not slip into the gap.
    /// <para>Red with <c>_conversationStep</c> taken out of <c>HandleNpcDialog</c>.</para>
    /// </summary>
    [Fact]
    public void ItDoesNotSlipIntoAScriptThatIsWaiting()
    {
        const string after = "Said after the award.";
        var (low, _, _) = _fx.PlayerWith(Name("Lower"), _ => { }, OtherMap, 5, 5);   // built first: the lower StateRank
        var (s, o, _) = Warrior("Waiter");
        Assert.True(low.StateRank < s.StateRank);
        using var held = new ManualResetEventSlim();
        using var paid = new ManualResetEventSlim();
        try
        {
            var holder = new Thread(() => low.WithState(() =>
            {
                held.Set();
                paid.Wait(Bound);
                Thread.Sleep(Quiet);                                    // the handler now sits in the gap
            })) { IsBackground = true };
            holder.Start();
            Assert.True(held.Wait(Bound));

            async Task Script()
            {
                await new NpcContext(s, TutorMob(), TutorDef).Say("A page.");
                LevelUp(s);
                paid.Set();
                low.WithState(() => { });                               // drops this player's monitor and waits
                await new NpcContext(s, TutorMob(), TutorDef).Say(after);
            }
            OnOwnThread(() => { s.WithState(() => _ = Script()); s.Receive(Next()); });
            Assert.True(holder.Join(Bound));
            Assert.Equal(new[] { "A page.", after }, Boxes(o).Select(b => b.Text));
            OnOwnThread(() => s.Receive(Next()));
            WaitForPageOne(s, o);
        }
        finally { Leave(s); Leave(low); }
    }

    /// <summary>
    /// <b>A spoken script is one script too.</b> The player says "finish" to the Woodland Angel, whose Lua pays
    /// (<c>npc_dialog.lua</c>, <c>npcs_say.WoodlandAngelNpc</c>) and then speaks. Another thread takes the Lua gate as
    /// the payment is told to the player, so the script has to wait there with the monitor let go. Her words still come
    /// first and the briefing after them.
    /// <para>Red with <c>_conversationStep</c> taken out of <c>DispatchSpeech</c>.</para>
    /// </summary>
    [Fact]
    public void ItDoesNotSlipIntoASpokenScriptThatIsWaiting()
    {
        var angel = Content.Npcs.Single(n => n.Key == "WoodlandAngelNpc");
        var (first, _, c) = Warrior("Finisher", ch => QuestState.Over(ch, QuestState.Registry).Set("newbie_area_quest", 9));
        Leave(first);
        QuestState.Over(c, TigerMailQuest.QuestKey).Set(TigerMailQuest.MetClaw, 0);   // Leave ended the briefing
        (c.Map, c.X, c.Y) = (angel.Map, angel.X, (ushort)(angel.Y + 1));

        using var paid = new ManualResetEventSlim();
        using var gateHeld = new ManualResetEventSlim();
        var o = new RecordingOutbound($"recorder:{c.Name}:spoken");
        var s = new Session(new PausingOutbound(o, () => SpellCastSupport.MiniTexts(o).Contains("50 experience!"), () =>
        {
            paid.Set();
            Assert.True(gateHeld.Wait(Bound), "nothing took the Lua gate");
        }), 2005, _fx.Store, _fx.World, c);
        _fx.World.EnterMap(s, c.Map);
        o.Clear();
        try
        {
            var holder = new Thread(() =>
            {
                if (!paid.Wait(Bound)) return;
                using (Session.EnterScriptGate()) { gateHeld.Set(); Thread.Sleep(Quiet); }
            }) { IsBackground = true };
            holder.Start();
            OnOwnThread(() => s.Receive(Say("finish")));
            Assert.True(holder.Join(Bound));
            Assert.Equal(6, c.Level);
            Assert.StartsWith("Good luck, I now leave you", Assert.Single(Boxes(o)).Text);

            OnOwnThread(() => s.Receive(Next()));
            WaitForPageOne(s, o);
        }
        finally { Leave(s); }
    }

    /// <summary>
    /// <b>A merchant window's reply is one script too.</b> An item list is open (Engrave's) and a level-up from
    /// elsewhere has left the briefing waiting behind it. The pick lets the list go, and the script then has to wait at
    /// a busy Lua gate, the monitor let go, before it asks its question. The question comes first, alone, and the
    /// briefing after it is answered.
    /// <para>Red with <c>_conversationStep</c> taken out of <c>HandleShopReply</c>.</para>
    /// </summary>
    [Fact]
    public void ItDoesNotSlipIntoAMerchantReplyThatIsWaiting()
    {
        const string question = "Name the item.";
        var (s, o, _) = Warrior("Engraver");
        using var gateHeld = new ManualResetEventSlim();
        try
        {
            async Task Script()
            {
                await (Task)AwaitShopReply.Invoke(s, null)!;
                using (Session.EnterScriptGate()) { }                   // waits, and drops this player's monitor
                await new NpcContext(s, TutorMob(), TutorDef).Say(question);
            }
            OnOwnThread(() => { s.WithState(() => _ = Script()); s.WithState(() => LevelUp(s)); });
            StaysQuiet(s, o);                                           // the open list holds it back
            Assert.True((bool)Due.GetValue(s)!, "it is not waiting");

            var holder = new Thread(() =>
            {
                using (Session.EnterScriptGate()) { gateHeld.Set(); Thread.Sleep(Quiet); }
            }) { IsBackground = true };
            holder.Start();
            Assert.True(gateHeld.Wait(Bound));
            OnOwnThread(() => s.Receive(ShopPick("x")));
            Assert.True(holder.Join(Bound));
            Assert.Equal(question, Assert.Single(Boxes(o)).Text);

            OnOwnThread(() => s.Receive(Next()));
            WaitForPageOne(s, o);
        }
        finally { Leave(s); }
    }

    /// <summary>
    /// <b>A conversation left waiting is never dropped for the briefing</b>, whether its box is still up or was closed
    /// (the client says nothing of a close). A turn does not bring the briefing while it waits. A map change lets the
    /// conversation go, and the next turn then brings it.
    /// </summary>
    [Fact]
    public void AnOpenConversationIsWaitedForNotDropped()
    {
        var (s, o, _) = Warrior("Talker");
        try
        {
            s.BoxGraceMs = 0;
            var ctx = new NpcContext(s, TutorMob(), TutorDef);
            OnOwnThread(() =>
            {
                s.WithState(() => _ = ctx.Menu("Left open?", new[] { "Yes", "No" }));
                s.WithState(() => LevelUp(s));
                s.Receive(Turn());
            });
            StaysQuiet(s, o, "Left open?");
            Assert.True(s.DialogBusy, "the open menu was let go");

            OnOwnThread(() => { s.WithState(() => ctx.Warp(OtherMap, 18, 6)); s.Receive(Turn()); });
            WaitForPageOne(s, o);
        }
        finally { Leave(s); }
    }

    // ---- seen only when read -----------------------------------------------------------------------------------------

    /// <summary>
    /// <b>Cut short, it is not seen, it does not nag, and the tutor gives it all again.</b> The player reads page one and
    /// then page two is closed (the client sends nothing), or they are killed, moved, logged out, or another box takes
    /// its place. The mark is <see cref="TigerMailQuest.Offered"/>; the next level brings nothing; and the tutor plays
    /// every page, on this visit and the next, as he does for anyone who has not met Claw.
    /// <para>Red with the mark saved as page one goes out (the tutor says nothing of it), and with Offered not saved
    /// (the next level brings it again).</para>
    /// </summary>
    [Theory]
    [InlineData("closed")]
    [InlineData("killed")]
    [InlineData("moved")]
    [InlineData("logged out")]
    [InlineData("replaced")]
    public void CutShortItIsNotSeenAndTheTutorGivesItAgain(string how)
    {
        var (s, o, c) = Warrior("Closer");
        try
        {
            OnOwnThread(() => s.WithState(() => LevelUp(s)));
            WaitForPageOne(s, o);
            ReadOn(s, o, from: 1, to: 2);
            OnOwnThread(() =>
            {
                switch (how)
                {
                    case "closed": break;                               // a close sends nothing at all
                    case "killed": s.WithState(() => Die.Invoke(s, null)); break;
                    case "moved":
                        s.WithState(() => new NpcContext(s, TutorMob(), TutorDef).Warp(OtherMap, 18, 6));
                        s.Receive(Next());                              // the page still on screen answers nothing
                        break;
                    case "logged out": s.WithState(() => TearDown.Invoke(s, null)); break;
                    case "replaced":
                        s.WithState(() => _ = new NpcContext(s, TutorMob(), TutorDef).Say("Another box."));
                        s.Receive(Next());
                        break;
                }
            });
            if (how == "logged out") (s, o, c) = LogIn(c.Name);
            Assert.Equal(TigerMailQuest.Offered, Mark(s));

            o.Clear();
            OnOwnThread(() => s.WithState(() => { LevelUp(s); Assert.False((bool)Due.GetValue(s)!, "it is due again"); }));
            Assert.True(c.Level > 6, $"level {c.Level}: no level-up to test");
            StaysQuiet(s, o);

            for (int visit = 1; visit <= 2; visit++)
            {
                Assert.Equal(Pages[0], Tutor(s, o).Text);
                ReadOn(s, o, from: 1, to: Pages.Length);
                OnOwnThread(() => s.Receive(Next()));
                Assert.Equal(TigerMailQuest.Offered, Mark(s));
            }
        }
        finally { Leave(s); }
    }

    /// <summary>
    /// <b>A briefing that never got its turn is owed again.</b> It waits behind an open menu, the player logs out, and
    /// nothing of it was saved: the next level-up after the login brings it.
    /// </summary>
    [Fact]
    public void ABriefingThatNeverGotItsTurnComesAtTheNextLevel()
    {
        var (s, o, c) = Warrior("Leaver");
        try
        {
            OnOwnThread(() =>
            {
                s.WithState(() => _ = new NpcContext(s, TutorMob(), TutorDef).Menu("Left open?", new[] { "Yes", "No" }));
                s.WithState(() => LevelUp(s));
                Assert.True((bool)Due.GetValue(s)!, "it is not waiting");
                s.WithState(() => TearDown.Invoke(s, null));
            });
            (s, o, c) = LogIn(c.Name);
            Assert.Equal(0, Mark(s));
            StaysQuiet(s, o);                                           // not at the login itself
            OnOwnThread(() => s.WithState(() => LevelUp(s)));
            WaitForPageOne(s, o);
        }
        finally { Leave(s); }
    }

    /// <summary>
    /// <b>The wait ends with the session.</b> The briefing waits behind an open menu when the player logs out, or when a
    /// newer login takes the character over. The wait gives up although the menu is never answered; it does not go on
    /// looking for the life of the server. Nothing is sent and nothing is saved.
    /// <para>Red for "logged out" with <c>_leaving</c> taken out of <c>PushTigerEssenceAsync</c>'s stop, and for
    /// "taken over" with <c>IsReplaced</c> taken out.</para>
    /// </summary>
    [Theory]
    [InlineData("logged out")]
    [InlineData("taken over")]
    public void TheWaitEndsWithTheSession(string how)
    {
        var (s, o, c) = Warrior("Goer");
        try
        {
            OnOwnThread(() =>
            {
                s.WithState(() => _ = new NpcContext(s, TutorMob(), TutorDef).Menu("Left open?", new[] { "Yes", "No" }));
                s.WithState(() => LevelUp(s));
                Assert.True((bool)Due.GetValue(s)!, "it is not waiting");
                if (how == "logged out") s.WithState(() => TearDown.Invoke(s, null));
                else s.KickForReplacement();
            });
            WaitUntil(() => s.WithState(() => !(bool)Due.GetValue(s)!), "the wait outlived the session");
            Assert.True(s.DialogBusy, "the menu was let go, so this shows nothing");
            Assert.DoesNotContain(Boxes(o), b => b.Text == Pages[0]);
            var saved = _fx.Store.Load(c.Name);
            Assert.Equal(CharacterLoadStatus.Ok, saved.Status);
            Assert.Equal(0, QuestState.Over(saved.Character!, TigerMailQuest.QuestKey).Get(TigerMailQuest.MetClaw));
        }
        finally { Leave(s); }
    }

    /// <summary>
    /// <b>Whoever has met Claw is never briefed</b>: not on a level-up, and not by a briefing that was still waiting
    /// when they met him. A character an older build marked for a push they never saw carries the same 1 and is left
    /// as they are.
    /// </summary>
    [Fact]
    public void MeetingClawEndsItEvenWhileItWaits()
    {
        var (s, o, _) = Warrior("Visitor");
        try
        {
            var claw = Content.NpcById(TigerMailQuest.ClawNpcId)!;
            OnOwnThread(() =>
            {
                s.WithState(() => _ = new NpcContext(s, TutorMob(), TutorDef).Menu("Left open?", new[] { "Yes", "No" }));
                s.WithState(() => LevelUp(s));
                s.WithState(() => _ = TigerMailAbility.Instance.OnSay(new NpcContext(s, TutorMob(), claw), "chongun"));
            });
            Assert.Equal(TigerMailQuest.Released, Mark(s));
            WaitUntil(() => s.WithState(() => !(bool)Due.GetValue(s)!), "the waiting briefing never gave up");
            OnOwnThread(() => s.WithState(() => { LevelUp(s); Assert.False((bool)Due.GetValue(s)!, "it is due again"); }));
            Assert.DoesNotContain(Boxes(o), b => b.Text == Pages[0]);
        }
        finally { Leave(s); }
    }

    // ---- harness ----------------------------------------------------------------------------------------------------

    private sealed record Box(uint Id, string Text);

    /// <summary>A recorder that stops the sending thread once, right after the frame that makes
    /// <paramref name="when"/> true.</summary>
    private sealed class PausingOutbound(RecordingOutbound inner, Func<bool> when, Action pause) : IOutbound
    {
        private bool _done;
        public string Remote => inner.Remote;
        public int Capacity => inner.Capacity;
        public int QueueDepth => inner.QueueDepth;
        public void Close() => inner.Close();
        public bool Send(byte[] frame)
        {
            bool sent = inner.Send(frame);
            if (!_done && when()) { _done = true; pause(); }
            return sent;
        }
    }

    /// <summary>Every 0x30 sent, in order: a text box, a menu and an input box carry their prompt at the same place.</summary>
    private static List<Box> Boxes(RecordingOutbound o) => o.BodiesOf(ServerOp.NpcDialog).Select(b =>
        new Box((uint)((b[2] << 24) | (b[3] << 16) | (b[4] << 8) | b[5]),
                Encoding.ASCII.GetString(b, 23, (b[21] << 8) | b[22]))).ToList();

    private static void WaitUntil(Func<bool> done, string why)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(clock.Elapsed < Bound, why);
            Thread.Sleep(10);
        }
    }

    /// <summary>Page one is up, on the player's own entity id, and it is the last box sent.</summary>
    private static void WaitForPageOne(Session s, RecordingOutbound o)
    {
        WaitUntil(() => Boxes(o).Any(b => b.Text == Pages[0]), "the briefing never came");
        s.WithState(() =>                                               // after the section that sent it
        {
            Assert.Equal(new Box(s.PlayerId, Pages[0]), Boxes(o)[^1]);
            Assert.True(s.DialogBusy, "page one waits for no reply");
        });
    }

    /// <summary>Answer page <paramref name="from"/> and each one after it until page <paramref name="to"/> is up.</summary>
    private static void ReadOn(Session s, RecordingOutbound o, int from, int to) => OnOwnThread(() =>
    {
        for (int page = from; page < to; page++)
        {
            Assert.Equal(Pages[page - 1], Boxes(o)[^1].Text);
            s.Receive(Next());
        }
        Assert.Equal(Pages[to - 1], Boxes(o)[^1].Text);
    });

    /// <summary>No box is sent for a while: <paramref name="last"/> is still the last one, or there is none.</summary>
    private static void StaysQuiet(Session s, RecordingOutbound o, string? last = null)
    {
        Thread.Sleep(Quiet);
        s.WithState(() => Assert.Equal(last, Boxes(o).LastOrDefault()?.Text));
    }

    private static int Mark(Session s) =>
        s.WithState(() => s.Quest(TigerMailQuest.QuestKey).Get(TigerMailQuest.MetClaw));

    /// <summary>One level's worth of experience, as a quest pays it. Inside the player's monitor.</summary>
    private static void LevelUp(Session s) => s.AwardExp(Content.ExpToNext(TigerMailQuest.WarriorPathId, s.CharLevel));

    /// <summary>The first box the tutor opens on this player for a click.</summary>
    private Box Tutor(Session s, RecordingOutbound o)
    {
        o.Clear();
        OnOwnThread(() => s.WithState(() => _ = TutorialQuest.Def.Talk(new NpcContext(s, TutorMob(), TutorDef))));
        var box = Assert.Single(Boxes(o));
        Assert.Equal(TutorMob().Id, box.Id);
        return box;
    }

    private static NpcDef TutorDef => Content.NpcById(TutorNpcId)!;

    private Mob TutorMob() => _fx.World.NpcsNear(TutorDef.Map, TutorDef.X, TutorDef.Y, 0).First(m => m.NpcDefId == TutorNpcId);

    /// <summary>A level-5 Warrior one point of experience short of level 6, on a map of their own: a player an earlier
    /// fact left behind on the same tile would refuse them a kill's experience (#442).</summary>
    private (Session S, RecordingOutbound O, Character C) Warrior(string stem, Action<Character>? configure = null) =>
        _fx.PlayerWith(Name(stem), ch =>
        {
            ch.ClassName = "Warrior";
            ch.Level = 5;
            ch.Exp = Content.ExpToNext(TigerMailQuest.WarriorPathId, 5) - 1;
            ch.MaxHp = ch.Hp = 1_000;
            ch.MapXs = ch.MapYs = 100;
            configure?.Invoke(ch);
        }, SessionFixture.FreshMap());

    private static (Func<Session, string, Task> Say, string Word, Action<Character> SetUp) MinorQuestTurnIn()
    {
        var quest = Content.MinorQuests.First(q => q.Tier == "Minor");
        return ((s, word) => new MinorQuestAbility().OnSay(new NpcContext(s, new Mob(1, 1, 5, 9, "Trainer", 1), TutorDef), word),
                "complete", ch =>
        {
            var state = QuestState.Over(ch, "minor_quest");
            state.SetText("text.target", quest.Key);
            state.Set("tier", 1);
            ch.Kills[quest.Mobs[0]] = 1;                                // one more than the snapshot at the start, 0
        });
    }

    private static (Func<Session, string, Task> Say, string Word, Action<Character> SetUp) AllianceTurnIn()
    {
        var mine = Content.MythicAlliances[0];
        var foe = MythicAlliance.ByName(mine.Enemy)!;
        var def = Content.NpcById(mine.NpcId)!;
        return ((s, word) => MythicAllianceAbility.Instance.OnSay(new NpcContext(s, new Mob(1, 1, 5, 9, def.Name, 1), def), word),
                foe.Animal, ch =>
        {
            ch.Karma = 5;
            QuestState.Over(ch, mine.QuestKey).SetStage(1);
            var (key, item) = foe.BossPairs().First();
            ch.KillTrack.Add(new KillTrackEntry(key, MythicAlliance.Required));
            ch.KillTrack.Add(new KillTrackEntry(item, MythicAlliance.Required));
            ch.Inventory.Add(new InvItem(0, Content.ItemByKey(foe.ItemDrop)!.Id, foe.ItemTribute));
            ch.Inventory.Add(new InvItem(1, Content.ItemByKey(foe.KeyDrop)!.Id, foe.KeyTribute));
        });
    }

    /// <summary>The next login: the row the teardown saved, in a fresh session.</summary>
    private (Session S, RecordingOutbound O, Character C) LogIn(string name)
    {
        var load = _fx.Store.Load(name);
        Assert.Equal(CharacterLoadStatus.Ok, load.Status);
        var o = new RecordingOutbound($"recorder:{name}:back");
        var s = new Session(o, 2005, _fx.Store, _fx.World, load.Character!);
        _fx.World.EnterMap(s, s.CharMap);
        o.Clear();
        return (s, o, load.Character!);
    }

    private void Leave(params Session[] sessions)
    {
        foreach (var s in sessions)
        {
            s.WithState(() => TigerDone(s));
            _fx.World.LeaveMap(s, s.CharMap);
        }
    }

    /// <summary>End a briefing still waiting, so that no look outlives its fact.</summary>
    private static void TigerDone(Session s) => s.Quest(TigerMailQuest.QuestKey).Set(TigerMailQuest.MetClaw, TigerMailQuest.Released);

    private static string Name(string stem)                             // letters only: Reveal fate's box takes no digit
    {
        var sb = new StringBuilder(stem);
        for (int n = Interlocked.Increment(ref _serial); n > 0; n /= 26) sb.Append((char)('a' + n % 26));
        return sb.ToString();
    }

    private static FieldInfo Field(string name) => typeof(Session).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static MethodInfo Method(string name) => typeof(Session).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!;

    /// <summary>Run a packet's worth of work on a thread of its own, as the read loop does.</summary>
    private static void OnOwnThread(Action body)
    {
        Exception? fault = null;
        var t = new Thread(() => fault = Record.Exception(body)) { IsBackground = true };
        t.Start();
        Assert.True(t.Join(Bound), "the fact's thread never finished");
        if (fault is not null) ExceptionDispatchInfo.Capture(fault).Throw();
    }

    // ---- frames: the client's own bytes -------------------------------------------------------------------------------

    private static byte[] Turn() => SessionFixture.Frame(ClientOp.Turn, new byte[] { 0x01 });

    /// <summary>Plain speech (0x0E): type 0, the length, the text.</summary>
    private static byte[] Say(string text) =>
        SessionFixture.Frame(ClientOp.Chat, new byte[] { 0, (byte)text.Length }.Concat(Encoding.ASCII.GetBytes(text)).ToArray());

    /// <summary>A text box's next arrow (0x3A kind 1, step 2).</summary>
    private static byte[] Next() => Reply(0x01, 0);

    /// <summary>A menu pick (0x3A kind 2), 1-based.</summary>
    private static byte[] Pick(byte index) => Reply(0x02, index);

    /// <summary>A pick by name in a merchant grid (0x39): the buy window's tag, and the name at body[7].</summary>
    private static byte[] ShopPick(string name) => SessionFixture.Frame(ClientOp.ShopReply,
        new byte[] { 2, 0, 0, 0, 0, 0, 0, (byte)name.Length }.Concat(Encoding.ASCII.GetBytes(name)).ToArray());

    private static byte[] Input(string text) => Reply(0x04, (byte)text.Length, Encoding.ASCII.GetBytes(text));

    private static byte[] Reply(byte kind, byte at10, byte[]? tail = null)
    {
        var body = new byte[11 + (tail?.Length ?? 0)];
        body[0] = kind;
        body[8] = 0x02;
        body[10] = at10;
        tail?.CopyTo(body, 11);
        return SessionFixture.Frame(ClientOp.NpcDialog, body);
    }
}
