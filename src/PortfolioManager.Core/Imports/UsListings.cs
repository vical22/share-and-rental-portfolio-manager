// COU addition (see cou/README.md): which US exchange a ticker trades on, for broker files that only say "US"
// (SelfWealth's USD cash report, Moomoo). The import page asks this before its preview, so the trade comes in on
// the right exchange instead of the NASDAQ guess.
using Dapper;
using PortfolioManager.Core.Data;

namespace PortfolioManager.Core.Imports;

/// <param name="Source">Where the exchange came from, for the note on the preview line.</param>
public sealed record UsListing(string Code, string Exchange, string Name, string Source);

public sealed class UsListingLookup(IDbConnectionFactory db)
{
    /// <summary>Exchanges a deliberate choice counts for; NASDAQ isn't one, since it may be an earlier import's guess left as it was.</summary>
    private static readonly string[] ChosenUsExchanges = ["NYSE", "NYSEARCA", "AMEX", "BATS"];

    /// <summary>
    /// The exchange for each code: the current US listings (tblCouUsListing, loaded weekly from Nasdaq Trader's symbol
    /// directory by cou/us-listings), else the exchange other than NASDAQ that the code has on trades already on file
    /// (a ticker since delisted that someone has put right before), else nothing.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, UsListing>> FindAsync(IEnumerable<string> codes)
    {
        var list = codes.Select(c => c.Trim().ToUpperInvariant()).Where(c => c.Length is > 0 and <= 20).Distinct().ToList();
        var found = new Dictionary<string, UsListing>(StringComparer.OrdinalIgnoreCase);
        if (list.Count == 0)
            return found;

        await using var con = db.Create();
        var listed = await con.QueryAsync<(string Code, string Exchange, string Name, DateTime Loaded)>("""
            SELECT strStockCode, strStockExchangeCode, strName, dtmLoaded FROM dbo.tblCouUsListing WHERE strStockCode IN @codes
            """, new { codes = AnsiText.Of(list) });
        foreach (var l in listed)
            found[l.Code] = new UsListing(l.Code, l.Exchange, l.Name ?? "", $"the US listings (Nasdaq Trader, {l.Loaded:d MMM yyyy})");

        var missing = list.Where(c => !found.ContainsKey(c)).ToList();
        if (missing.Count == 0)
            return found;
        var traded = await con.QueryAsync<(string Code, string Exchange, string Name, int Trades)>("""
            SELECT strStockCode, strStockExchangeCode, MAX(strName), COUNT(*) FROM dbo.tblShareTrades
            WHERE strStockCode IN @codes AND strStockExchangeCode IN @exchanges
            GROUP BY strStockCode, strStockExchangeCode
            """, new { codes = AnsiText.Of(missing), exchanges = AnsiText.Of(ChosenUsExchanges) });
        foreach (var g in traded.GroupBy(t => t.Code, StringComparer.OrdinalIgnoreCase))
        {
            var best = g.OrderByDescending(t => t.Trades).First();
            found[best.Code] = new UsListing(best.Code, best.Exchange, best.Name ?? "", "trades already on file (it's no longer listed)");
        }
        return found;
    }

    /// <summary>The codes on lines whose US exchange was guessed.</summary>
    public static IEnumerable<string> GuessedCodes(ImportPreview<ShareTradeRow> preview) =>
        preview.Lines.Where(IsGuessed).Select(l => l.Value!.StockCode).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>Guessed lines take the exchange found for their code (and its name, when the file had none); the others are left as they are.</summary>
    public static ImportPreview<ShareTradeRow> Apply(ImportPreview<ShareTradeRow> preview, IReadOnlyDictionary<string, UsListing> found)
    {
        var lines = preview.Lines.Select(l =>
        {
            if (!IsGuessed(l) || !found.TryGetValue(l.Value!.StockCode, out var u))
                return l;
            var row = l.Value;
            var name = row.Name.Length > 0 ? row.Name : u.Name.Length > 500 ? u.Name[..500] : u.Name;
            var warnings = l.Warnings.Where(w => !w.Contains(BrokerCsv.UsExchangeGuess)).Append($"Exchange {u.Exchange} from {u.Source}.").ToList();
            return l with { Value = row with { StockExchangeCode = u.Exchange, Name = name }, Warnings = warnings };
        }).ToList();
        return preview with { Lines = lines };
    }

    private static bool IsGuessed(ParsedLine<ShareTradeRow> l) =>
        l.Value is { } row && row.StockExchangeCode == "NASDAQ" && l.Warnings.Any(w => w.Contains(BrokerCsv.UsExchangeGuess));
}
