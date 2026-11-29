using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using PortfolioManager.Core.Accounting;
using PortfolioManager.Core.Crypto;
using PortfolioManager.Core.Crypto.Feeds;
using PortfolioManager.Core.Imports;
using PortfolioManager.Core.Portfolios;
using PortfolioManager.Core.Prices;
using PortfolioManager.Core.Regions;
using PortfolioManager.Web.Services;

namespace PortfolioManager.Web.Pages.Import;

/// <summary>
/// COU: Import > Crypto exchange feeds. Saves each exchange's read-only key (encrypted), fetches its transactions
/// through the exchange's API, and shows them in the same preview as Import crypto before anything is saved.
/// Transactions already imported from that exchange are left out of the next fetch.
/// </summary>
public class ExchangeFeedsModel(
    CurrentPortfolio current,
    IEnumerable<IExchangeFeed> feeds,
    WalletChains chains,
    ExchangeFeedStore store,
    CryptoTransferStore transfers,
    CryptoService crypto,
    ImportService imports,
    FxRateService fx,
    BinanceUsdPrices usdPrices,
    ILogger<ExchangeFeedsModel> logger) : PageModel
{
    /// <summary>The exchanges, then the portfolio's wallets.</summary>
    public IReadOnlyList<IExchangeFeed> Feeds { get; private set; } = feeds.ToList();
    public IEnumerable<IExchangeFeed> Exchanges => Feeds.Where(f => f is not WalletFeed);
    public IEnumerable<IExchangeFeed> Wallets => Feeds.Where(f => f is WalletFeed);

    [BindProperty] public string? WalletId { get; set; }
    [BindProperty] public string? WalletLabel { get; set; }
    [BindProperty] public string? WalletNetwork { get; set; }
    [BindProperty] public string? WalletAddresses { get; set; }

    [BindProperty] public string Exchange { get; set; } = "";
    [BindProperty] public string? Key { get; set; }
    [BindProperty] public string? Secret { get; set; }
    [BindProperty] public string? ExtraCoins { get; set; }
    [BindProperty] public DateTime? From { get; set; }
    [BindProperty] public bool WithCash { get; set; }
    [BindProperty] public string? Data { get; set; }
    [BindProperty] public int PreviewPortfolioId { get; set; }
    [BindProperty] public DateTime? FetchedToUtc { get; set; }

    public PortfolioSummary? Portfolio { get; private set; }
    public IReadOnlyDictionary<string, ExchangeFeedConnection> Connections { get; private set; } = new Dictionary<string, ExchangeFeedConnection>();
    public string? LoadError { get; private set; }
    public CryptoPreview? Preview { get; private set; }
    public IExchangeFeed? PreviewFeed { get; private set; }
    public IReadOnlyList<FeedLeftOut> LeftOut { get; private set; } = [];
    public IReadOnlyList<string> FeedNotes { get; private set; } = [];
    public int AlreadyImported { get; private set; }
    public int PendingTransfers { get; private set; }
    /// <summary>Transfer lines in the preview, which go to Crypto transfers to follow up.</summary>
    public int PreviewTransfers { get; private set; }

    public async Task OnGetAsync() => await LoadAsync();

    /// <summary>The From date to suggest: a couple of days before the last fetch (what's already in is left out), or blank.</summary>
    public DateTime? SuggestedFrom(string exchange) =>
        Connections.TryGetValue(exchange, out var c) && c.FetchedToUtc is { } to ? FeedCsv.Local(to).Date.AddDays(-2) : null;

    public async Task<IActionResult> OnPostSaveKeyAsync()
    {
        if (!await LoadAsync() || Feed() is not { } feed)
            return Page();
        var needsSecret = feed.Id != "swyftx";
        if (string.IsNullOrWhiteSpace(Key) || (needsSecret && string.IsNullOrWhiteSpace(Secret)))
        {
            ModelState.AddModelError(string.Empty, needsSecret ? $"Enter both the {feed.Name} key and its secret." : $"Enter the {feed.Name} API key.");
            return Page();
        }
        await store.SaveKeyAsync(Portfolio!.PortfolioId, feed.Id, Key, Secret ?? "", null);
        logger.LogInformation("{Exchange} key saved for portfolio {PortfolioId}", feed.Id, Portfolio.PortfolioId);
        TempData["Message"] = $"{feed.Name} key saved for {Portfolio.Name}. Fetch to check it works.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostSaveWalletAsync()
    {
        if (!await LoadAsync())
            return Page();
        var network = WalletFeed.Network(WalletNetwork);
        var addresses = WalletFeed.Addresses(WalletAddresses ?? "");
        if (network is null)
            ModelState.AddModelError(string.Empty, "Choose the wallet's network.");
        else if (string.IsNullOrWhiteSpace(WalletLabel))
            ModelState.AddModelError(string.Empty, "Give the wallet a name, e.g. Ledger cold wallet.");
        else if (WalletFeed.CheckAddresses(network.Id, addresses) is { } problem)
            ModelState.AddModelError(string.Empty, problem);
        if (!ModelState.IsValid)
            return Page();
        await store.SaveWalletAsync(Portfolio!.PortfolioId, WalletId, WalletLabel!, network!.Id, addresses, null);
        TempData["Message"] = $"Wallet \"{WalletLabel!.Trim()}\" saved with {addresses.Count} {network.Name} address{(addresses.Count == 1 ? "" : "es")}. Fetch it to bring in its transfers.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRemoveAsync()
    {
        if (!await LoadAsync() || Feed() is not { } feed)
            return Page();
        await store.RemoveAsync(Portfolio!.PortfolioId, feed.Id);
        TempData["Message"] = feed is WalletFeed ? $"Wallet {feed.Name} removed. What was already imported stays." : $"{feed.Name} key removed. What was already imported stays, and won't be imported twice if you add a key again.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostForgetAsync()
    {
        if (!await LoadAsync() || Feed() is not { } feed)
            return Page();
        await store.ForgetImportedAsync(Portfolio!.PortfolioId, feed.Id);
        TempData["Message"] = $"{feed.Name}: what was imported is forgotten, so the next fetch shows everything again. Delete those transactions first, or they'll be flagged as already in the portfolio.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostSaveCoinsAsync()
    {
        if (!await LoadAsync() || Feed() is not { } feed)
            return Page();
        await store.SaveExtraCoinsAsync(Portfolio!.PortfolioId, feed.Id, ExtraCoins);
        TempData["Message"] = $"{feed.Name} coins saved.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostFetchAsync(CancellationToken ct)
    {
        if (!await LoadAsync() || Feed() is not { } feed)
            return Page();
        if (From is not { } from)
        {
            ModelState.AddModelError(string.Empty, "Choose the date to fetch from.");
            return Page();
        }
        var portfolioId = Portfolio!.PortfolioId;
        var currency = RegionSettings.Current.Currency;
        try
        {
            var credentials = await store.GetCredentialsAsync(portfolioId, feed.Id);
            if (credentials is null)
            {
                ModelState.AddModelError(string.Empty, $"Save a {feed.Name} key first.");
                return Page();
            }
            var fetchedTo = DateTime.UtcNow;
            // From is a day in Sydney; start at its midnight there
            var fromUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(from.Date, DateTimeKind.Unspecified), SydneyZone());
            var result = await feed.FetchAsync(credentials, fromUtc, ct);

            var imported = await store.GetImportedAsync(portfolioId, feed.Id);
            var savedTransfers = await transfers.GetReferencesAsync(portfolioId, feed.Id);
            var fresh = result.Rows.Where(r => r.IsTransfer ? !savedTransfers.Contains(r.Reference) : !imported.Contains(r.Reference)).ToList();
            AlreadyImported = result.Rows.Count - fresh.Count;
            result = await FeedCsv.ValueAsync(result with { Rows = fresh }, currency, ConvertAsync(currency), usdPrices, ct);
            result = FeedCsv.GroupRewards(result, currency);

            var csv = FeedCsv.Write(result.Rows, currency, feed.Name);
            LeftOut = result.LeftOut;
            FeedNotes = result.Notes;
            if (result.Rows.Count == 0)
            {
                await store.SetResultAsync(portfolioId, feed.Id, $"Nothing new since {from:d MMM yyyy}.", fetchedTo);
                TempData["Message"] = $"{feed.Name}: nothing new since {from:d MMM yyyy}" + (AlreadyImported > 0 ? $" ({AlreadyImported} already imported)." : ".");
                await LoadAsync();
                return Page();
            }
            await BuildPreviewAsync(feed, csv);
            Data = CsvUpload.Encode(csv);
            PreviewPortfolioId = portfolioId;
            FetchedToUtc = fetchedTo;
            await store.SetResultAsync(portfolioId, feed.Id, $"Fetched {result.Rows.Count} new from {from:d MMM yyyy}; not imported yet.");
        }
        catch (ExchangeFeedException ex)
        {
            await store.SetResultAsync(portfolioId, feed.Id, ex.Message);
            ModelState.AddModelError(string.Empty, ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "{Exchange} fetch failed for portfolio {PortfolioId}", feed.Id, portfolioId);
            ModelState.AddModelError(string.Empty, $"{feed.Name} couldn't be reached or took too long ({ex.Message}). Try again, or fetch a shorter period.");
        }
        return Page();
    }

    public async Task<IActionResult> OnPostImportAsync()
    {
        if (!await LoadAsync() || Feed() is not { } feed)
            return Page();
        var portfolioId = Portfolio!.PortfolioId;
        if (PreviewPortfolioId != portfolioId)
        {
            ModelState.AddModelError(string.Empty, "The portfolio changed after the preview. Fetch again to import into this portfolio.");
            return Page();
        }
        if (CsvUpload.Decode(Data) is not { } csv)
        {
            ModelState.AddModelError(string.Empty, "The preview couldn't be read back. Fetch again.");
            return Page();
        }
        await BuildPreviewAsync(feed, csv);
        var rows = Preview!.ValidRows.ToList();
        var transferLines = FeedCsv.ReadTransfers(csv);
        if (Preview.FileError is not null || (rows.Count == 0 && transferLines.Count == 0))
        {
            ModelState.AddModelError(string.Empty, "There's nothing that can be imported.");
            return Page();
        }
        var refs = CsvImport.Lines(csv).ToDictionary(l => l.Number, l => CsvImport.Split(l.Text) is { Count: > 0 } f ? f[^1] : "");
        // Fees paid in coins are sales with nothing received, so they never go through the bank account
        bool IsFee(CryptoImportRow r) => FeedCsv.ReferencesOf(refs.GetValueOrDefault(r.Line, "")) is { Count: > 0 } rs && rs.All(x => x.EndsWith(":fee", StringComparison.Ordinal));
        try
        {
            foreach (var (part, cash) in new[] { (rows.Where(r => !IsFee(r)).ToList(), WithCash), (rows.Where(IsFee).ToList(), false) })
            {
                if (part.Count == 0)
                    continue;
                var result = await crypto.ImportAsync(portfolioId, part, cash);
                if (!result.Ok)
                {
                    ModelState.AddModelError(string.Empty, $"Nothing was imported. {result.Error}");
                    return Page();
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Exchange} import failed for portfolio {PortfolioId}", feed.Id, portfolioId);
            ModelState.AddModelError(string.Empty, LockedPeriodService.IsLockError(ex) ? LockedPeriodFilter.Message(ex) : "The import failed and nothing was saved. Fetch again and try again.");
            return Page();
        }

        // Remember what went in, so the next fetch leaves it out. Lines with errors aren't remembered and come back next time.
        await store.AddImportedAsync(portfolioId, feed.Id, rows.SelectMany(r => FeedCsv.ReferencesOf(refs.GetValueOrDefault(r.Line, ""))));
        var newTransfers = await transfers.AddAsync(portfolioId, feed.Id, transferLines);
        var errors = Preview.ErrorCount;
        await store.SetResultAsync(portfolioId, feed.Id,
            $"Imported {rows.Count}" + (errors > 0 ? $"; {errors} with errors left to add by hand or fetch again." : "."),
            errors == 0 ? FetchedToUtc : null);

        TempData["Message"] = $"Imported {rows.Count} transaction{(rows.Count == 1 ? "" : "s")} from {feed.Name} into {Portfolio.Name}."
            + (errors > 0 ? $" {errors} line{(errors == 1 ? "" : "s")} with errors weren't imported; they'll be fetched again next time." : "")
            + (newTransfers > 0 ? $" {newTransfers} transfer{(newTransfers == 1 ? "" : "s")} added to Crypto transfers to follow up." : "");
        return newTransfers > 0 ? RedirectToPage("/Import/CryptoTransfers") : RedirectToPage("/Holdings");
    }

    private IExchangeFeed? Feed()
    {
        var feed = Feeds.FirstOrDefault(f => f.Id == Exchange);
        if (feed is null)
            ModelState.AddModelError(string.Empty, "Choose an exchange.");
        return feed;
    }

    private async Task<bool> LoadAsync()
    {
        Portfolio = await current.GetSelectedAsync();
        if (Portfolio is null)
            return false;
        try
        {
            Connections = (await store.GetAllAsync(Portfolio.PortfolioId)).ToDictionary(c => c.Exchange);
            Feeds = feeds.Concat(Connections.Values.Where(c => c.IsWallet)
                .Select(c => (IExchangeFeed)new WalletFeed(c.Exchange, c.Label ?? "Wallet", chains))).ToList();
            PendingTransfers = await transfers.CountPendingAsync(Portfolio.PortfolioId);
        }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 208)
        {
            LoadError = "The exchange feed tables aren't in the database yet. Run Database/Migrations/2026-11-29-cou-exchange-feeds.sql.";
            return false;
        }
        return true;
    }

    private async Task BuildPreviewAsync(IExchangeFeed feed, string csv)
    {
        PreviewFeed = feed;
        var currency = RegionSettings.Current.Currency;
        var preview = CryptoExchangeCsv.Parse("headers", csv, DateTime.Today, currency, $"{feed.Name} (API)");
        if (preview.FileError is null)
        {
            preview = await FillExchangeRatesAsync(preview, currency);
            preview = CryptoExchangeCsv.FlagDuplicates(preview, await imports.GetExistingTradeKeysAsync(Portfolio!.PortfolioId));
        }
        Preview = preview;
        PreviewTransfers = FeedCsv.ReadTransfers(csv).Count;
    }

    private ToPortfolioCurrency ConvertAsync(string currency) => async (from, amount, date) =>
        from == currency ? amount : await fx.GetAsync(from, currency, date) is { Rate: > 0 } rate ? amount / rate.Rate : null; // unrounded: rewards can be fractions of a cent

    /// <summary>As on Import crypto: trades priced in another currency take the FX close on file for their date.</summary>
    private async Task<CryptoPreview> FillExchangeRatesAsync(CryptoPreview preview, string currency)
    {
        var lines = new List<CryptoLine>();
        foreach (var l in preview.Lines)
        {
            if (l.Row?.Trade is { } t && !t.Currency.Equals(currency, StringComparison.OrdinalIgnoreCase)
                && await fx.GetAsync(t.Currency, currency, t.Date) is { } rate)
            {
                var warnings = l.Warnings.Where(w => !w.Contains("exchange rate")).Append(
                    $"Exchange rate {rate.Rate:0.######} {t.Currency} per {currency} from the FX close on {rate.Date:d MMM yyyy}.").ToList();
                lines.Add(l with { Row = l.Row with { Trade = t with { ExchangeRate = rate.Rate } }, Warnings = warnings });
            }
            else
                lines.Add(l);
        }
        return preview with { Lines = lines };
    }

    private static TimeZoneInfo SydneyZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.Utc; }
    }
}
