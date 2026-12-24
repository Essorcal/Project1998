using System.Text;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// <b>A question one player puts on another player's screen lists the declining option first</b> (#435; the project owner,
/// 2026-12-23): Engrave's offer to the customer, Gambling's offer to each gambler, Propose's question to the beloved and the
/// mentorship offer to the protégé, as Reveal fate's question already did (<see cref="GeomancerSpellTests"/>).
///
/// <para><b>Why the order matters.</b> The 4.95 client's <c>0x3A</c> menu reply names no box the server checks
/// (<c>Session.HandleNpcDialog</c>), so a pick on its way to one box, handled after another player's question has taken its
/// place, answers the question. Every fact here sets that up: the asked player has a menu of their own open when the question
/// arrives, and then their reply comes in. A first pick must cost them nothing.</para>
///
/// <para><b>A departure from RTK</b>, whose scripts list the accepting option first
/// (<c>RTK-Server/rtklua/Accepted/Spells/</c>: <c>Subpaths/Merchant/engrave.lua:31-35</c>,
/// <c>Subpaths/Merchant/gambling.lua:67-71</c> and <c>:130-134</c>, <c>common/propose.lua:81-85</c>,
/// <c>common/mentor.lua:171-175</c>). The words are RTK's, unchanged.</para>
///
/// <para>Each question is reached by its real cast and typed answers, and each reply is a real <c>0x3A</c> through
/// <c>Session.Receive</c> on a thread of its own, as a read loop delivers it. Content-free maps 63740-63744, which no other
/// class uses.</para>
/// </summary>
[Collection("world")]
public sealed class PeerQuestionOrderTests
{
    private const ushort EngraveMap = 63740, FirstGamblerMap = 63741, SecondGamblerMap = 63742, ProposeMap = 63743,
                         MentorMap = 63744;
    private const ushort X = 30, Y = 30;

    private readonly SessionFixture _fx;
    private static int _serial;

    public PeerQuestionOrderTests(SessionFixture fx) => _fx = fx;

    /// <summary>What the asked player's client sends back.</summary>
    public enum Sent
    {
        /// <summary>A menu pick of the first row.</summary>
        FirstPick,
        /// <summary>A menu pick of the second row.</summary>
        SecondPick,
        /// <summary>A menu reply with row 0, which the 4.95 client never sends.</summary>
        PickOfZero,
        /// <summary>A menu pick past the last row.</summary>
        PickOfThree,
        /// <summary>A text box's next arrow: a reply of another kind.</summary>
        Next,
    }

    /// <summary>Engrave: the customer reads "No" then "Yes". The first pick tells the engraver "&lt;customer&gt; has not
    /// accepted your offer." and opens nothing; the second opens the customer's item list. A pick of 0 or 3 and a "next" do
    /// neither, as before the reorder. The fee, the item's name and the engraver's timer are untouched each time (gold moves
    /// only at the engraver's later confirm). Red with "Yes|No" in <c>verbs.engrave_fee</c>: the order, and the first and
    /// second picks.</summary>
    [Theory]
    [InlineData(Sent.FirstPick)]
    [InlineData(Sent.SecondPick)]
    [InlineData(Sent.PickOfZero)]
    [InlineData(Sent.PickOfThree)]
    [InlineData(Sent.Next)]
    public void EngravesOfferDeclinesOnTheFirstPick(Sent sent)
    {
        var sword = Content.ItemByKey("steel_sword")!;
        var (customer, uOut, uc) = Player(EngraveMap, X + 1, coins: 50_000, configure: ch =>
            ch.Inventory.Add(new InvItem(0, sword.Id, 1, sword.Durability)));
        var (engraver, eOut, ec) = Player(EngraveMap, X, spell: "engrave");
        try
        {
            string shown = Answered(customer, uOut, sent,
                     ask: () => OnOwnThread(() =>
                     {
                         engraver.Receive(SpellCastSupport.CastFrame(0, customer.PlayerId));
                         engraver.Receive(InputFrame("1000"));
                         eOut.Clear();
                     }));

            int lists = uOut.BodiesOf(ServerOp.Shop).Count;
            string told = string.Join(" | ", Texts(eOut));
            Assert.Equal((sent == Sent.SecondPick ? 1 : 0,
                          sent == Sent.FirstPick ? $"{customer.CharName} has not accepted your offer." : ""),
                         (lists, told));
            Assert.Equal((50_000u, 0u, "", 0), (uc.Coins, ec.Coins, uc.Inventory.Single().CustomName,
                                                QuestState.Over(ec, QuestState.Registry).Get("engrave_timer")));
            Assert.Equal($"{engraver.CharName} is offering you their engraving services for 1,000 gold. Are you willing to pay this " +
                         "amount?|No|Yes", shown);
        }
        finally { Leave(EngraveMap, customer, engraver); }
    }

    /// <summary>Gambling, the first gambler's offer (<c>verbs.gambling_wager</c>) and the second's
    /// (<c>verbs.gambling_second</c>): "No" then "Yes". The second pick alone puts the next step on the merchant's screen
    /// (who the opponent is, or the box that settles the wager). After any other reply the merchant is asked nothing, and
    /// what the merchant would send next (the opponent's name, the next arrow) moves nobody's gold: nobody is in a wager.
    /// Red with "Yes|No" at that offer: the order, and the first and second picks.</summary>
    [Theory]
    [InlineData(false, Sent.FirstPick)]
    [InlineData(false, Sent.SecondPick)]
    [InlineData(false, Sent.PickOfZero)]
    [InlineData(false, Sent.PickOfThree)]
    [InlineData(false, Sent.Next)]
    [InlineData(true, Sent.FirstPick)]
    [InlineData(true, Sent.SecondPick)]
    [InlineData(true, Sent.PickOfZero)]
    [InlineData(true, Sent.PickOfThree)]
    [InlineData(true, Sent.Next)]
    public void GamblingsOffersDeclineOnTheFirstPick(bool second, Sent sent)
    {
        ushort map = second ? SecondGamblerMap : FirstGamblerMap;
        var (a, aOut, ac) = Player(map, X + 1, coins: 50_000);
        var (b, bOut, bc) = Player(map, X + 2, coins: 50_000);
        var (merchant, mOut, mc) = Player(map, X, spell: "gambling");
        try
        {
            void Wager() => OnOwnThread(() =>
            {
                merchant.Receive(SpellCastSupport.CastFrame(0));
                merchant.Receive(InputFrame(a.CharName));
                merchant.Receive(MenuFrame(1));              // "1,000 Gold", the merchant's own menu
                mOut.Clear();
            });
            if (second)
            {
                Wager();
                OnOwnThread(() => a.Receive(MenuFrame(2)));  // the first gambler accepts
            }
            string shown = Answered(second ? b : a, second ? bOut : aOut, sent,
                     ask: second ? () => OnOwnThread(() => { merchant.Receive(InputFrame(b.CharName)); mOut.Clear(); }) : Wager);

            string next = second ? "Both parties agreed to this gamble. Proceed to finish." : "Who will be trying their luck against this person?";
            Assert.Equal(sent == Sent.SecondPick ? next : "", string.Join(" | ", Texts(mOut)));
            Assert.Equal((50_000u, 50_000u), (ac.Coins, bc.Coins));
            Assert.Equal("A merchant is willing to assist you in your gamble of 1,000 Gold. You and your opponent will each put in that " +
                         "amount and the winner will receive double back. Do you accept?|No|Yes", shown);
            if (sent == Sent.SecondPick) return;
            bOut.Clear();
            OnOwnThread(() => merchant.Receive(second ? NextFrame() : InputFrame(b.CharName)));
            Assert.Equal((50_000u, 50_000u, 0u, 0), (ac.Coins, bc.Coins, mc.Coins, bOut.BodiesOf(ServerOp.NpcDialog).Count));
        }
        finally { Leave(map, a, b, merchant); }
    }

    /// <summary>Propose: "I must decline." then "Yes! I am madly in love.". Only the second pick engages: both legends, the
    /// ring taken, Propose given up. Every other reply is a decline, as before the reorder: both read the script's lines,
    /// the ring and the spell are kept and nobody is engaged. Red with the options reversed in
    /// <c>Session.PromptProposal</c>, and red with <c>choice == 1</c> kept there.</summary>
    [Theory]
    [InlineData(Sent.FirstPick)]
    [InlineData(Sent.SecondPick)]
    [InlineData(Sent.PickOfZero)]
    [InlineData(Sent.PickOfThree)]
    [InlineData(Sent.Next)]
    public void AProposalDeclinesOnTheFirstPick(Sent sent)
    {
        var propose = Content.SpellByKey("propose")!;
        var (beloved, bOut, _) = Player(ProposeMap, X + 1);
        var (proposer, pOut, _) = Player(ProposeMap, X, spell: "propose");
        try
        {
            beloved.WithState(() => Assert.True(beloved.GiveRewardItem("engagement_ring", 1), "no room for the ring"));
            string shown = Answered(beloved, bOut, sent,
                     ask: () => OnOwnThread(() =>
                     {
                         proposer.Receive(SpellCastSupport.CastFrame(0));
                         proposer.Receive(InputFrame(beloved.CharName));
                         pOut.Clear();
                     }));

            bool yes = sent == Sent.SecondPick;
            Assert.Equal((yes, yes, yes ? 0 : 1, !yes),
                         (beloved.WithState(() => beloved.HasLegend("engaged")), proposer.WithState(() => proposer.HasLegend("engaged")),
                          beloved.WithState(() => beloved.CountItem("engagement_ring")),
                          proposer.WithState(() => proposer.KnowsSpellId(propose.Id))));
            Assert.Equal(new[] { yes ? $"{beloved.CharName} accepts!" : $"{beloved.CharName} regretably must decline." },
                         SpellCastSupport.MiniTexts(pOut));
            Assert.Contains(yes ? $"You are now engaged to {proposer.CharName}!" : "What but love can last forever?",
                            SpellCastSupport.MiniTexts(bOut));
            Assert.Equal($"{proposer.CharName} proposes marriage. Do you accept?|I must decline.|Yes! I am madly in love.", shown);
        }
        finally { Leave(ProposeMap, beloved, proposer); }
    }

    /// <summary>The mentorship offer: "No, I must decline." then "Yes! I need guidance.". Only the second pick binds: the
    /// mentor slot and the "being mentored" legend. Every other reply is a decline, as before the reorder: the mentor reads
    /// "&lt;protégé&gt; regretably must decline." and nobody is bound. Red with the options reversed in
    /// <c>Session.PromptMentorship</c>, and red with <c>accept != 1</c> kept there.</summary>
    [Theory]
    [InlineData(Sent.FirstPick)]
    [InlineData(Sent.SecondPick)]
    [InlineData(Sent.PickOfZero)]
    [InlineData(Sent.PickOfThree)]
    [InlineData(Sent.Next)]
    public void AMentorshipOfferDeclinesOnTheFirstPick(Sent sent)
    {
        var (protege, tOut, _) = Player(MentorMap, X + 1, configure: ch => ch.Level = 5);
        var (mentor, mOut, _) = Player(MentorMap, X, spell: "mentor");
        try
        {
            string shown = Answered(protege, tOut, sent,
                     ask: () => OnOwnThread(() =>
                     {
                         mentor.Receive(SpellCastSupport.CastFrame(0));
                         mentor.Receive(InputFrame(protege.CharName));
                         for (int i = 0; i < 4; i++) mentor.Receive(NextFrame());   // the four pages about mentoring
                         mentor.Receive(MenuFrame(1));                              // "Are you sure ...?", the mentor's own menu
                         mOut.Clear();
                     }));

            bool yes = sent == Sent.SecondPick;
            Assert.Equal((yes ? mentor.CharName : "", yes),
                         protege.WithState(() => (protege.Quest(Mentorship.Key).GetText(Mentorship.MentorSlot),
                                                  protege.HasLegend(Mentorship.BeingMentoredLegend))));
            Assert.Equal(new[] { yes ? $"{protege.CharName} accepts your offer of mentorship! Please guide them until level " +
                                       $"{Mentorship.CulminateLevel}, where you will need to cast this again to end the mentorship."
                                     : $"{protege.CharName} regretably must decline." },
                         SpellCastSupport.MiniTexts(mOut));
            Assert.Equal($"{mentor.CharName} would like to offer you mentorship. Do you accept?|No, I must decline.|Yes! I need guidance.", shown);
        }
        finally { Leave(MentorMap, protege, mentor); }
    }

    // ===== helpers ==============================================================================================

    /// <summary><paramref name="asked"/> has a menu of their own open; <paramref name="ask"/> puts another player's question
    /// in its place; then the reply comes in. It answers the question, and the menu it was sent for is never answered.
    /// Returns the question as it was shown, "prompt|option|option". A caller checks that after the outcome, so a red run
    /// shows what the reply did.</summary>
    private static string Answered(Session asked, RecordingOutbound outbound, Sent sent, Action ask)
    {
        var npc = new Mob(0xFFFFFF35, 0, 0, 0, "A merchant", 1);   // frames the menu only: never placed or looked up
        Task<int>? own = null;
        OnOwnThread(() => asked.WithState(() => { own = asked.DlgMenu(npc, "Will you buy a lotus?", new[] { "Yes", "No" }); }));
        outbound.Clear();
        ask();
        string shown = Assert.Single(Menus(outbound));
        Assert.True(asked.DialogBusy, "the question is not waiting for an answer");
        outbound.Clear();
        OnOwnThread(() => asked.Receive(sent switch
        {
            Sent.FirstPick => MenuFrame(1),
            Sent.SecondPick => MenuFrame(2),
            Sent.PickOfZero => MenuFrame(0),
            Sent.PickOfThree => MenuFrame(3),
            _ => NextFrame(),
        }));
        Assert.False(own!.IsCompleted, "the reply answered the menu the question replaced");
        return shown;
    }

    /// <summary>Every menu (0x30 kind 2) the player was shown, as "prompt|option|option...".</summary>
    private static List<string> Menus(RecordingOutbound o) =>
        o.BodiesOf(ServerOp.NpcDialog).Where(b => b.Length >= 23 && b[0] == 2 && b[1] == 2).Select(b =>
        {
            int len = (b[21] << 8) | b[22], at = 23 + len;
            var parts = new List<string> { Encoding.ASCII.GetString(b, 23, len) };
            for (int n = b[at++]; n > 0; n--)
            {
                parts.Add(Encoding.ASCII.GetString(b, at + 1, b[at]));
                at += 1 + b[at];
            }
            return string.Join("|", parts);
        }).ToList();

    /// <summary>The text of every 0x30 box or input box the player was sent (a menu is not one).</summary>
    private static List<string> Texts(RecordingOutbound o) =>
        o.BodiesOf(ServerOp.NpcDialog).Where(b => b.Length >= 23 && !(b[0] == 2 && b[1] == 2))
         .Select(b => Encoding.ASCII.GetString(b, 23, Math.Min((b[21] << 8) | b[22], b.Length - 23))).ToList();

    /// <summary>A menu reply (0x3A kind 2, the option's 1-based index at [10]).</summary>
    private static byte[] MenuFrame(byte index)
    {
        var body = new byte[11];
        body[0] = 0x02;
        body[8] = 0x02;
        body[10] = index;
        return SessionFixture.Frame(ClientOp.NpcDialog, body);
    }

    /// <summary>An input box's answer (0x3A kind 4, a submit: step 2 at [8], the length at [10], the text from [11]).</summary>
    private static byte[] InputFrame(string text)
    {
        byte[] t = Encoding.ASCII.GetBytes(text);
        var body = new byte[11 + t.Length];
        body[0] = 0x04;
        body[8] = 0x02;
        body[10] = (byte)t.Length;
        t.CopyTo(body, 11);
        return SessionFixture.Frame(ClientOp.NpcDialog, body);
    }

    /// <summary>The client's "next" on a text box (0x3A kind 1, step 2).</summary>
    private static byte[] NextFrame()
    {
        var body = new byte[11];
        body[0] = 0x01;
        body[8] = 0x02;
        return SessionFixture.Frame(ClientOp.NpcDialog, body);
    }

    /// <summary>A level-99 player on row <see cref="Y"/> of a wide content-free map, with <paramref name="spell"/> in slot 0 of
    /// the book when one is named, under a letters-only name (the typed names take letters).</summary>
    private (Session Session, RecordingOutbound Outbound, Character C) Player(ushort map, int x, string? spell = null,
                                                                             uint coins = 0, Action<Character>? configure = null) =>
        _fx.PlayerWith(Letters(spell is null ? "Asked" : "Asker"), ch =>
        {
            ch.Level = 99;
            ch.MaxHp = 1_000; ch.Hp = 1_000;
            ch.MaxMp = 1_000; ch.Mp = 1_000;
            ch.Coins = coins;
            ch.Dir = 1;
            ch.MapXs = 100; ch.MapYs = 100;
            if (spell is not null) ch.Spells.Add(Content.SpellByKey(spell)!.Id);
            configure?.Invoke(ch);
        }, map, (ushort)x, Y);

    private static string Letters(string stem)
    {
        int n = Interlocked.Increment(ref _serial);
        var sb = new StringBuilder(stem);
        do { sb.Append((char)('a' + n % 26)); n /= 26; } while (n > 0);
        return sb.ToString();
    }

    /// <summary>Run <paramref name="body"/> on a thread of its own with no synchronisation context, as a read loop runs a
    /// packet: an await inside it then resumes inline on the thread that answers it.</summary>
    private static void OnOwnThread(Action body)
    {
        Exception? fault = null;
        var t = new Thread(() => fault = Record.Exception(body)) { IsBackground = true };
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(60)), "the packet thread never finished");
        Assert.Null(fault);
    }

    private void Leave(ushort map, params Session[] sessions)
    {
        foreach (var s in sessions) _fx.World.LeaveMap(s, map);
    }
}
