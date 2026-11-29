// COU addition (see cou/README.md)
using Dapper;
using PortfolioManager.Core.Data;

namespace PortfolioManager.Core.Prices;

/// <summary>
/// The original store fetches announcements only for stocks held today, so a stock sold in full never gets the dividends
/// it paid while it was held. This adds every stock with a trade on or after <paramref name="from"/>: together with the
/// stocks held today, that is every stock held at some time since <paramref name="from"/>.
/// </summary>
public sealed class HeldSinceAnnouncementStore(IAnnouncementStore inner, IDbConnectionFactory db, DateOnly from) : IAnnouncementStore
{
    public async Task<IReadOnlyList<PriceSymbol>> GetHeldStocksAsync(CancellationToken ct = default)
    {
        var held = await inner.GetHeldStocksAsync(ct);
        await using var con = db.Create();
        var traded = await con.QueryAsync<(string Exchange, string Code)>(new CommandDefinition(
            "SELECT DISTINCT strStockExchangeCode, strStockCode FROM tblShareTrades " +
            "WHERE strStockExchangeCode <> 'FOREX' AND dtmDateOfTransaction >= @from",
            new { from = from.ToDateTime(TimeOnly.MinValue) }, cancellationToken: ct));
        return held.Concat(traded.Select(s => new PriceSymbol(s.Exchange.Trim().ToUpperInvariant(), s.Code.Trim().ToUpperInvariant())))
            .Where(s => !AssetTypes.IsManual(s.ExchangeCode) && s.ExchangeCode != "CRYPTO")
            .Distinct()
            .OrderBy(s => s.ExchangeCode).ThenBy(s => s.StockCode)
            .ToList();
    }

    public Task SaveDividendAsync(PriceSymbol symbol, AnnouncedDividend dividend, string source, CancellationToken ct = default) =>
        inner.SaveDividendAsync(symbol, dividend, source, ct);

    public Task SaveSplitAsync(PriceSymbol symbol, AnnouncedSplit split, string source, CancellationToken ct = default) =>
        inner.SaveSplitAsync(symbol, split, source, ct);
}
