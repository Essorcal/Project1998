using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A login that cannot read when its account was made says so in the log. The time is half of the key a death pile is
/// locked with (<c>Session.PileKey</c>), so a read that failed in silence left an owner refused their own pile with nothing
/// to say why.
///
/// <para>Collection <c>"log"</c>, which runs alone: the failure is made by taking the accounts table away for the length of
/// one call, and the database is the whole process's.</para>
/// </summary>
[Collection("log")]
public sealed class AccountReadWarningTests
{
    /// <summary>One warning that names the account and the fault, and nothing of the password. A read that works, or finds
    /// no such account, says nothing. Red with the bare <c>catch</c> put back: no line.</summary>
    [Fact]
    public void AFailedReadOfTheAccountsTimeIsLoggedOnce()
    {
        const string Name = "PileClock";
        string hash = Auth.Hash("sesame");
        Accounts.SetPassword(Name, hash);
        using var log = LogLineSink.Acquire();
        Assert.NotEqual(0, Accounts.CreatedUtc(Name));
        Assert.Equal(0, Accounts.CreatedUtc("PileNobody"));
        Assert.False(log.Has("pilenobody") || log.Has("pileclock"));

        Sql("ALTER TABLE accounts RENAME TO accounts_away;");
        try { Assert.Equal(0, Accounts.CreatedUtc(Name)); }
        finally { Sql("ALTER TABLE accounts_away RENAME TO accounts;"); }

        var said = Assert.Single(log.Lines, l => l.Line.Contains("pileclock", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warn, said.Level);
        Assert.Contains("no such table: accounts", said.Line);
        Assert.DoesNotContain(hash, said.Line);
        Assert.DoesNotContain("pass_hash", said.Line);
        Assert.NotEqual(0, Accounts.CreatedUtc(Name));
    }

    private static void Sql(string sql)
    {
        using var cn = Db.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
