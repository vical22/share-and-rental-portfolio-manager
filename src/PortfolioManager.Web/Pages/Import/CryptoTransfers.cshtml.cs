using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using PortfolioManager.Core.Accounting;
using PortfolioManager.Core.Crypto;
using PortfolioManager.Core.Crypto.Feeds;
using PortfolioManager.Core.Portfolios;
using PortfolioManager.Core.Prices;
using PortfolioManager.Core.Regions;
using PortfolioManager.Core.Trades;
using PortfolioManager.Web.Services;

namespace PortfolioManager.Web.Pages.Import;

/// <summary>
/// COU: Crypto transfers to follow up. Coins the exchange feeds saw leaving or arriving wait here until it's known
/// where they went: the client's own wallet or another exchange (nothing to record), a sale or gift (recorded here as
/// a sale), or bought somewhere else (recorded by hand). Likely pairs between exchanges are suggested to confirm.
/// </summary>
public class CryptoTransfersModel(
    CurrentPortfolio current,
    CryptoTransferStore transfers,
    ExchangeFeedStore feedStore,
    CryptoService crypto,
    FxRateService fx,
    BinanceUsdPrices usdPrices,
    ILogger<CryptoTransfersModel> logger) : PageModel
{
    [BindProperty] public string Key { get; set; } = "";
    [BindProperty] public string? MatchKey { get; set; }
    [BindProperty] public string Status { get; set; } = "";
    [BindProperty] public string? Note { get; set; }
    [BindProperty] public decimal? Proceeds { get; set; }

    public PortfolioSummary? Portfolio { get; private set; }
    public string? LoadError { get; private set; }
    public IReadOnlyList<CryptoTransfer> Pending { get; private set; } = [];
    public IReadOnlyList<CryptoTransfer> Resolved { get; private set; } = [];
    public IReadOnlyDictionary<string, CryptoTransfer> Matches { get; private set; } = new Dictionary<string, CryptoTransfer>();

    public async Task OnGetAsync() => await LoadAsync();

    public async Task<IActionResult> OnPostConfirmMatchAsync()
    {
        if (!await LoadAsync() || Find(Key) is not { } o || Find(MatchKey) is not { } i)
            return Page();
        var note = string.IsNullOrWhiteSpace(Note) ? $"Matched: {o.Exchange} to {i.Exchange}" : Note;
        await transfers.ResolveAsync(Portfolio!.PortfolioId, o.Exchange, o.Reference, TransferStatus.OwnAccount, note, i.Exchange, i.Reference);
        await transfers.ResolveAsync(Portfolio.PortfolioId, i.Exchange, i.Reference, TransferStatus.OwnAccount, note, o.Exchange, o.Reference);
        TempData["Message"] = $"{o.Quantity:0.########} {o.Coin} from {Name(o.Exchange)} to {Name(i.Exchange)} confirmed as the client's own transfer.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostResolveAsync()
    {
        if (!await LoadAsync() || Find(Key) is not { } t)
            return Page();
        var portfolioId = Portfolio!.PortfolioId;
        switch (Status)
        {
            case TransferStatus.OwnAccount or TransferStatus.Recorded or TransferStatus.Ignored:
                if (Status == TransferStatus.Recorded && t.Out)
                    goto default;
                await transfers.ResolveAsync(portfolioId, t.Exchange, t.Reference, Status, Note);
                TempData["Message"] = $"{t.Quantity:0.########} {t.Coin} ({t.LocalTime:d MMM yyyy}): {TransferStatus.Label(Status, t.Out).ToLowerInvariant()}.";
                return RedirectToPage();

            case TransferStatus.Disposed when t.Out:
                var currency = RegionSettings.Current.Currency;
                var proceeds = Proceeds is > 0 ? Proceeds : await MarketValueAsync(t, currency);
                if (proceeds is not > 0)
                {
                    ModelState.AddModelError(string.Empty, $"There's no market price on file for {t.Coin} on {t.LocalTime:d MMM yyyy}. Enter what it was sold for.");
                    return Page();
                }
                var day = DateOnly.FromDateTime(t.LocalTime);
                var comment = $"Sold or given away off {Name(t.Exchange)} (transfer {t.Reference})" + (string.IsNullOrWhiteSpace(Note) ? "" : $": {Note.Trim()}");
                var trade = new NewTrade(day, TradeType.Sell, CryptoCodes.Market, CryptoCodes.SiteCode(t.Coin, currency), null,
                    t.Quantity, Math.Round(proceeds.Value / t.Quantity, 10), 0, currency, 1, comment.Length > 500 ? comment[..500] : comment, null);
                try
                {
                    var result = await crypto.ImportAsync(portfolioId,
                        [new CryptoImportRow(0, t.LocalTime, $"Sell {t.Quantity:0.########} {t.Coin}", Trade: trade)], withCash: false);
                    if (!result.Ok)
                    {
                        ModelState.AddModelError(string.Empty, $"The sale wasn't recorded. {result.Error}");
                        return Page();
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Recording the sale of transfer {Reference} failed for portfolio {PortfolioId}", t.Reference, portfolioId);
                    ModelState.AddModelError(string.Empty, LockedPeriodService.IsLockError(ex) ? LockedPeriodFilter.Message(ex) : "The sale couldn't be recorded. Nothing was saved.");
                    return Page();
                }
                await transfers.ResolveAsync(portfolioId, t.Exchange, t.Reference, TransferStatus.Disposed,
                    $"Sale recorded for {proceeds:N2} {currency}" + (string.IsNullOrWhiteSpace(Note) ? "" : $": {Note.Trim()}"));
                TempData["Message"] = $"Sale of {t.Quantity:0.########} {t.Coin} on {t.LocalTime:d MMM yyyy} recorded for {proceeds:N2} {currency}.";
                return RedirectToPage();

            default:
                ModelState.AddModelError(string.Empty, "Choose what happened to the coins.");
                return Page();
        }
    }

    public async Task<IActionResult> OnPostReopenAsync()
    {
        if (!await LoadAsync() || Find(Key) is not { } t)
            return Page();
        await transfers.ResolveAsync(Portfolio!.PortfolioId, t.Exchange, t.Reference, TransferStatus.Pending, t.Note);
        if (t.MatchedExchange is { } me && t.MatchedReference is { } mr)
            await transfers.ResolveAsync(Portfolio.PortfolioId, me, mr, TransferStatus.Pending, null);
        TempData["Message"] = t.Status == TransferStatus.Disposed
            ? "Reopened. The sale that was recorded is still there: delete it on Transactions if it was wrong."
            : "Reopened.";
        return RedirectToPage();
    }

    private IReadOnlyDictionary<string, string> _labels = new Dictionary<string, string>();

    /// <summary>An exchange's name, or a wallet's.</summary>
    public string Name(string exchange) => exchange switch
    {
        "binance" => "Binance",
        "coinbase" => "Coinbase",
        "coinspot" => "CoinSpot",
        "swyftx" => "Swyftx",
        _ => _labels.TryGetValue(exchange, out var label) ? label : exchange,
    };

    public static string Short(string? s) => s is null ? "" : s.Length > 18 ? $"{s[..8]}…{s[^6..]}" : s;

    private CryptoTransfer? Find(string? key)
    {
        var t = key is null ? null : Pending.Concat(Resolved).FirstOrDefault(x => x.Key == key);
        if (t is null)
            ModelState.AddModelError(string.Empty, "That transfer wasn't found. Reload the page.");
        return t;
    }

    private async Task<decimal?> MarketValueAsync(CryptoTransfer t, string currency)
    {
        var utc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(t.LocalTime, DateTimeKind.Unspecified), Sydney());
        if (await usdPrices.UsdPriceAsync(t.Coin, utc, HttpContext.RequestAborted) is not { } usd)
            return null;
        return await fx.GetAsync("USD", currency, DateOnly.FromDateTime(t.LocalTime)) is { Rate: > 0 } rate
            ? Math.Round(usd * t.Quantity / rate.Rate, 2) : null;
    }

    private async Task<bool> LoadAsync()
    {
        Portfolio = await current.GetSelectedAsync();
        if (Portfolio is null)
            return false;
        try
        {
            var all = await transfers.GetAllAsync(Portfolio.PortfolioId);
            _labels = (await feedStore.GetAllAsync(Portfolio.PortfolioId)).Where(c => c.Label is not null).ToDictionary(c => c.Exchange, c => c.Label!);
            Pending = all.Where(t => t.Status == TransferStatus.Pending).ToList();
            Resolved = all.Where(t => t.Status != TransferStatus.Pending).OrderByDescending(t => t.ResolvedUtc).Take(200).ToList();
            var matches = CryptoTransferStore.SuggestMatches(all);
            Matches = matches.SelectMany(m => new[] { (m.Out.Key, m.In), (m.In.Key, m.Out) }).ToDictionary(p => p.Item1, p => p.Item2);
        }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 208)
        {
            LoadError = "The crypto transfers table isn't in the database yet. Run Database/Migrations/2026-11-30-cou-crypto-transfers.sql.";
            return false;
        }
        return true;
    }

    private static TimeZoneInfo Sydney()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.Utc; }
    }
}
