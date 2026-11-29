using Dapper;
using PortfolioManager.Core.Data;

namespace PortfolioManager.Core.Crypto.Feeds;

/// <summary>What became of a transfer on Crypto transfers to follow up.</summary>
public static class TransferStatus
{
    public const string Pending = "Pending";
    /// <summary>Moved between the client's own wallets or exchanges: nothing to record (any network fee already was).</summary>
    public const string OwnAccount = "OwnAccount";
    /// <summary>Out: sold or given to someone else, recorded as a sale.</summary>
    public const string Disposed = "Disposed";
    /// <summary>In: bought or received somewhere else, and that has been recorded by hand.</summary>
    public const string Recorded = "Recorded";
    public const string Ignored = "Ignored";

    public static string Label(string status, bool @out) => status switch
    {
        OwnAccount => @out ? "To the client's own wallet or exchange" : "From the client's own wallet or exchange",
        Disposed => "Sold or given away (sale recorded)",
        Recorded => "Bought or received elsewhere (recorded by hand)",
        Ignored => "Ignored",
        _ => "To follow up",
    };
}

public sealed record CryptoTransfer(
    string Exchange,
    string Reference,
    bool Out,
    string Coin,
    decimal Quantity,
    decimal Fee,
    DateTime LocalTime,
    string? Address,
    string? TxId,
    string Status,
    string? Note,
    string? MatchedExchange,
    string? MatchedReference,
    DateTime? ResolvedUtc)
{
    public string Key => $"{Exchange}|{Reference}";
}

/// <summary>A transfer out and a transfer in that look like the same coins moving between the client's own accounts.</summary>
public sealed record TransferMatch(CryptoTransfer Out, CryptoTransfer In);

/// <summary>
/// COU: transfers read by the exchange feeds (tblCouCryptoTransfer), each waiting until it's known where the coins
/// went or came from. A transfer is never imported twice (its exchange reference is the key).
/// </summary>
public sealed class CryptoTransferStore(IDbConnectionFactory db)
{
    public async Task<IReadOnlyList<CryptoTransfer>> GetAllAsync(int portfolioId)
    {
        await using var con = db.Create();
        var rows = await con.QueryAsync("""
            SELECT strExchange, strReference, bOut, strCoin, decQuantity, decFee, dtmTime, strAddress, strTxId, strStatus, strNote,
                   strMatchedExchange, strMatchedReference, dtmResolved
            FROM tblCouCryptoTransfer WHERE iUserId = @portfolioId ORDER BY dtmTime
            """, new { portfolioId });
        return rows.Select(r => new CryptoTransfer((string)r.strExchange, (string)r.strReference, (bool)r.bOut, (string)r.strCoin,
            (decimal)r.decQuantity, (decimal)r.decFee, (DateTime)r.dtmTime, (string?)r.strAddress, (string?)r.strTxId, (string)r.strStatus,
            (string?)r.strNote, (string?)r.strMatchedExchange, (string?)r.strMatchedReference,
            r.dtmResolved is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null)).ToList();
    }

    public async Task<int> CountPendingAsync(int portfolioId)
    {
        await using var con = db.Create();
        return await con.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM tblCouCryptoTransfer WHERE iUserId = @portfolioId AND strStatus = 'Pending'", new { portfolioId });
    }

    public async Task<IReadOnlySet<string>> GetReferencesAsync(int portfolioId, string exchange)
    {
        await using var con = db.Create();
        var refs = await con.QueryAsync<string>("SELECT strReference FROM tblCouCryptoTransfer WHERE iUserId = @portfolioId AND strExchange = @exchange",
            new { portfolioId, exchange });
        return refs.ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Saves new transfers as pending; ones already saved are left as they are. Returns how many were new.</summary>
    public async Task<int> AddAsync(int portfolioId, string exchange, IEnumerable<FeedTransferLine> transfers)
    {
        await using var con = db.Create();
        await con.OpenAsync();
        await using var tx = await con.BeginTransactionAsync();
        var added = 0;
        foreach (var t in transfers)
            added += await con.ExecuteAsync("""
                IF NOT EXISTS (SELECT 1 FROM tblCouCryptoTransfer WHERE iUserId = @portfolioId AND strExchange = @exchange AND strReference = @Reference)
                    INSERT tblCouCryptoTransfer (iUserId, strExchange, strReference, bOut, strCoin, decQuantity, decFee, dtmTime, strAddress, strTxId, strStatus)
                    VALUES (@portfolioId, @exchange, @Reference, @Out, @Coin, @Quantity, @Fee, @LocalTime, @Address, @TxId, 'Pending')
                """, new
            {
                portfolioId, exchange, Reference = Cut(t.Reference, 200), t.Out, t.Coin, t.Quantity, t.Fee, t.LocalTime,
                Address = t.Address is null ? null : Cut(t.Address, 300), TxId = t.TxId is null ? null : Cut(t.TxId, 300),
            }, tx);
        await tx.CommitAsync();
        return added;
    }

    public async Task ResolveAsync(int portfolioId, string exchange, string reference, string status, string? note,
        string? matchedExchange = null, string? matchedReference = null)
    {
        await using var con = db.Create();
        await con.ExecuteAsync("""
            UPDATE tblCouCryptoTransfer SET strStatus = @status, strNote = @note, strMatchedExchange = @matchedExchange,
                strMatchedReference = @matchedReference, dtmResolved = CASE WHEN @status = 'Pending' THEN NULL ELSE SYSUTCDATETIME() END
            WHERE iUserId = @portfolioId AND strExchange = @exchange AND strReference = @reference
            """, new { portfolioId, exchange, reference, status, note = note is null ? null : Cut(note.Trim(), 500), matchedExchange, matchedReference });
    }

    /// <summary>
    /// Pending transfers that look like one move between the client's own accounts: the same coin out of one
    /// exchange and into another between an hour before and three days after, the amount in within 3% under what
    /// went out (a fee taken on the way) or a hair over. Each transfer is in one pair at most, the closest in time.
    /// </summary>
    public static IReadOnlyList<TransferMatch> SuggestMatches(IEnumerable<CryptoTransfer> transfers)
    {
        var pending = transfers.Where(t => t.Status == TransferStatus.Pending).ToList();
        var ins = pending.Where(t => !t.Out).ToList();
        var used = new HashSet<string>();
        var matches = new List<TransferMatch>();
        foreach (var o in pending.Where(t => t.Out).OrderBy(t => t.LocalTime))
        {
            var best = ins
                .Where(i => !used.Contains(i.Key) && i.Coin == o.Coin && i.Exchange != o.Exchange
                    && i.LocalTime >= o.LocalTime.AddHours(-1) && i.LocalTime <= o.LocalTime.AddDays(3)
                    && i.Quantity >= o.Quantity * 0.97m && i.Quantity <= o.Quantity * 1.0001m + 0.00000001m)
                .OrderBy(i => Math.Abs((i.LocalTime - o.LocalTime).TotalMinutes))
                .FirstOrDefault();
            if (best is null)
                continue;
            used.Add(best.Key);
            matches.Add(new TransferMatch(o, best));
        }
        return matches;
    }

    private static string Cut(string s, int max) => s.Length > max ? s[..max] : s;
}
