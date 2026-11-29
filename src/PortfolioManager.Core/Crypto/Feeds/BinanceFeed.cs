using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PortfolioManager.Core.Crypto.Feeds;

/// <summary>
/// COU: Binance's API (https://api.binance.com), signed with HMAC-SHA256 of the query string and the key in X-MBX-APIKEY.
/// The key is checked first (apiRestrictions) and refused unless it can only read. Spot trades can only be asked for one
/// pair at a time, so the pairs are those between the coins the account holds or has converted, rewarded or bought
/// with cash, the coins listed on the page, and the usual quote coins (USDT, BTC, ...). Then: Convert history, buys
/// with a card or bank (fiat payments), Simple Earn rewards and distributions (staking, airdrops). Binance gives no
/// AUD values, so swaps and rewards are priced in US dollars from Binance's own hourly prices and converted with
/// the RBA rate on file.
/// </summary>
public sealed class BinanceFeed(HttpClient http) : IExchangeFeed
{
    public static readonly Uri BaseAddress = new("https://api.binance.com/");
    private static readonly DateTime SimpleEarnStart = new(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly string[] QuoteCoins = ["USDT", "USDC", "FDUSD", "BUSD", "BTC", "ETH", "BNB", "AUD", "EUR", "TUSD"];

    public string Id => "binance";
    public string Name => "Binance";
    public string KeyLabel => "API key";
    public string SecretLabel => "Secret key";
    public bool UsesExtraCoins => true;
    public string KeyHelp => "Binance > Account > API Management > Create API (system generated). Leave only \"Enable Reading\" ticked, and restrict it to your home internet IP address. This page refuses a key that can trade or withdraw.";
    public string Limits => "Binance only gives trades one pair at a time, so coins you have sold in full won't be found unless they're in the account's convert, buy or reward history: list them in \"Coins no longer held\". Withdrawals and deposits go to Crypto transfers to follow up. Fees paid in BNB are sales of the BNB at its value. Futures, margin and P2P aren't read. Swaps and rewards are valued from Binance's US dollar prices at the hour, at the RBA rate.";

    public async Task<FeedResult> FetchAsync(ExchangeCredentials credentials, DateTime fromUtc, CancellationToken ct)
    {
        var c = credentials with { Key = credentials.Key.Trim(), Secret = credentials.Secret.Trim() };
        await CheckReadOnlyAsync(c, ct);
        var rows = new Dictionary<string, FeedRow>();
        var leftOut = new List<FeedLeftOut>();
        var notes = new List<string> { Limits };
        var now = DateTime.UtcNow;

        // Convert history, 30 days at a time
        for (var s = fromUtc; s < now; s = s.AddDays(30))
        {
            var doc = await SignedAsync(c, "sapi/v1/convert/tradeFlow", $"startTime={Json.Unix(s)}&endTime={Json.Unix(Min(s.AddDays(30), now))}&limit=1000", ct);
            foreach (var x in doc.Items("list"))
                if (x.Str("orderStatus").Equals("SUCCESS", StringComparison.OrdinalIgnoreCase))
                    AddConvert(x, rows);
        }

        // Coins withdrawn and deposited, 90 days at a time
        for (var s = fromUtc; s < now; s = s.AddDays(90))
        {
            var window = $"startTime={Json.Unix(s)}&endTime={Json.Unix(Min(s.AddDays(90), now))}";
            foreach (var x in (await SignedAsync(c, "sapi/v1/capital/withdraw/history", $"{window}&limit=1000", ct)).Items())
                AddWithdrawal(x, rows, leftOut);
            foreach (var x in (await SignedAsync(c, "sapi/v1/capital/deposit/hisrec", $"{window}&limit=1000", ct)).Items())
                AddDeposit(x, rows);
        }

        // Buys and sells with a card or bank transfer, 90 days at a time
        foreach (var type in new[] { 0, 1 })
            for (var s = fromUtc; s < now; s = s.AddDays(90))
            {
                var doc = await SignedAsync(c, "sapi/v1/fiat/payments", $"transactionType={type}&beginTime={Json.Unix(s)}&endTime={Json.Unix(Min(s.AddDays(90), now))}&rows=500", ct);
                foreach (var x in doc.Items("data"))
                    AddFiatPayment(x, buy: type == 0, rows, leftOut);
            }

        // Simple Earn rewards (flexible and locked) and distributions (staking, airdrops, launchpool), 30 days at a time
        for (var s = fromUtc; s < now; s = s.AddDays(30))
        {
            var window = $"startTime={Json.Unix(s)}&endTime={Json.Unix(Min(s.AddDays(30), now))}";
            // Simple Earn started in 2023 and its calls are heavily rate-limited, so earlier windows are skipped
            if (s.AddDays(30) >= SimpleEarnStart)
            {
                foreach (var type in new[] { "BONUS", "REALTIME", "REWARDS" })
                    foreach (var x in (await SignedAsync(c, "sapi/v1/simple-earn/flexible/history/rewardsRecord", $"type={type}&{window}&size=100", ct)).Items("rows"))
                        AddReward(x, "Interest", "rewards", "time", $"flex-{type}", rows);
                foreach (var x in (await SignedAsync(c, "sapi/v1/simple-earn/locked/history/rewardsRecord", $"{window}&size=100", ct)).Items("rows"))
                    AddReward(x, "Staking reward", "amount", "time", "locked", rows);
            }
            foreach (var x in (await SignedAsync(c, "sapi/v1/asset/assetDividend", $"{window}&limit=500", ct)).Items("rows"))
            {
                if (IsTokenSwap(x.Str("enInfo")))
                {
                    // New coins handed out for old ones (a migration or rebrand): not income, and the old coins' cost carries over
                    leftOut.Add(new(x.Time("divTime"), $"{x.Str("enInfo")}: {x.Str("amount")} {x.Str("asset")}",
                        "A token swap or migration isn't income. If it's the same coin moved to another blockchain (as SOLO was in Feb 2025), there's nothing to record: the coins keep their original cost and date. If a different coin replaced an old one, record it on Transactions > Record a crypto swap."));
                    continue;
                }
                AddReward(x, RewardName(x.Str("enInfo")), "amount", "divTime", "div", rows, x.Str("tranId", "id"), x.Str("enInfo"));
            }
        }

        // Spot trades, pair by pair
        var coins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in (await SignedAsync(c, "api/v3/account", "omitZeroBalances=true", ct)).Items("balances"))
            coins.Add(b.Str("asset").ToUpperInvariant());
        foreach (var r in rows.Values)
        {
            coins.Add(r.Coin);
            if (r.ToCoin is { } to) coins.Add(to);
        }
        foreach (var extra in (credentials.ExtraCoins ?? "").Split([',', ' ', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            coins.Add(extra.ToUpperInvariant());
        var symbols = await SymbolsAsync(coins, ct);
        foreach (var (symbol, baseCoin, quote) in symbols)
        {
            long fromId = 0;
            while (true)
            {
                var doc = await SignedAsync(c, "api/v3/myTrades", $"symbol={symbol}&fromId={fromId}&limit=1000", ct);
                var trades = doc.Items().ToList();
                foreach (var tr in trades)
                    if (tr.Time("time") is { } t && t >= fromUtc)
                        AddTrade(tr, symbol, baseCoin, quote, rows);
                if (trades.Count < 1000)
                    break;
                fromId = (long)(trades[^1].Dec("id") ?? 0) + 1;
            }
        }
        notes.Add($"Spot trades were read for {symbols.Count} pair{(symbols.Count == 1 ? "" : "s")} between {string.Join(", ", coins.OrderBy(x => x))}.");
        return new FeedResult(rows.Values.OrderBy(r => r.TimeUtc).ToList(), leftOut, notes);
    }

    public static void AddTrade(JsonElement tr, string symbol, string baseCoin, string quote, Dictionary<string, FeedRow> rows)
    {
        var t = tr.Time("time")!.Value;
        var qty = tr.Dec("qty") ?? 0;
        var quoteQty = tr.Dec("quoteQty") ?? Math.Round(qty * (tr.Dec("price") ?? 0), 8);
        var buy = tr.Str("isBuyer") == "true";
        var commission = tr.Dec("commission") ?? 0;
        var commissionAsset = tr.Str("commissionAsset").ToUpperInvariant();
        var reference = $"{symbol}-{tr.Str("id")}";
        if (qty <= 0 || quoteQty <= 0)
            return;
        var price = tr.Dec("price") ?? quoteQty / qty;
        // A fee in a third coin (usually BNB) is a sale of those coins at their value; one in either side of the trade
        // changes what was received (or given), as Binance takes it from the trade itself
        if (commission > 0 && commissionAsset != baseCoin && commissionAsset != quote && commissionAsset.Length > 0)
            rows[reference + ":fee"] = FeedRow.FeeSale(t, commissionAsset, commission, reference + ":fee", $"trading fee on {symbol} trade {tr.Str("id")}");
        if (FeedCsv.Fiat.Contains(quote))
        {
            var units = qty;
            var brokerage = 0m;
            if (commissionAsset == quote)
                brokerage = commission;
            else if (commissionAsset == baseCoin)
            {
                // Bought 1 BTC, fee 0.001 BTC: 0.999 BTC received for the full price. Sold 1 BTC, fee in BTC: 1.001 BTC gone.
                units = buy ? qty - commission : qty + commission;
                brokerage = commission * price;
            }
            rows[reference] = new FeedRow(t, buy ? FeedKind.Buy : FeedKind.Sell, baseCoin, units, reference, quote, price, Math.Round(brokerage, 2));
            return;
        }
        var (give, giveQty, get, getQty) = buy ? (quote, quoteQty, baseCoin, qty) : (baseCoin, qty, quote, quoteQty);
        if (commissionAsset == get)
            getQty -= commission;
        else if (commissionAsset == give)
            giveQty += commission;
        rows[reference] = new FeedRow(t, FeedKind.Swap, give, giveQty, reference, ToCoin: get, ToQuantity: getQty);
    }

    /// <summary>A completed withdrawal (status 6); amount is what was sent, transactionFee what the network took on top.</summary>
    public static void AddWithdrawal(JsonElement x, Dictionary<string, FeedRow> rows, List<FeedLeftOut> leftOut)
    {
        var coin = x.Str("coin").ToUpperInvariant();
        var time = x.Time("completeTime", "applyTime");
        var status = (int)(x.Dec("status") ?? -1);
        var what = $"Withdrawal of {x.Str("amount")} {coin} to {x.Str("address")}";
        if (status is 1 or 3 or 5)
            return; // cancelled, rejected, failed
        if (status != 6)
        {
            leftOut.Add(new(time, what, $"Binance hadn't finished this withdrawal (status {status}). Fetch again once it's completed."));
            return;
        }
        if (time is not { } t || x.Dec("amount") is not > 0 || coin.Length == 0)
            return;
        var reference = $"withdraw-{x.Str("id")}";
        var note = x.Str("transferType") == "1" ? "to another Binance account" : x.Str("network") is { Length: > 0 } nw ? $"on {nw}" : null;
        foreach (var r in FeedRow.Transfer(t, true, coin, x.Dec("amount")!.Value, x.Dec("transactionFee") ?? 0, reference,
            x.Str("address") is { Length: > 0 } a ? a : null, x.Str("txId") is { Length: > 0 } tx ? tx : null, note))
            rows[r.Reference] = r;
    }

    /// <summary>A credited deposit (status 1, or 6: credited but not yet withdrawable).</summary>
    public static void AddDeposit(JsonElement x, Dictionary<string, FeedRow> rows)
    {
        var coin = x.Str("coin").ToUpperInvariant();
        var status = (int)(x.Dec("status") ?? -1);
        if (status is not (1 or 6) || x.Time("insertTime", "completeTime") is not { } t || x.Dec("amount") is not > 0 || coin.Length == 0)
            return;
        var reference = $"deposit-{(x.Str("id") is { Length: > 0 } id ? id : x.Str("txId"))}";
        var note = x.Str("transferType") == "1" ? "from another Binance account" : x.Str("network") is { Length: > 0 } nw ? $"on {nw}" : null;
        foreach (var r in FeedRow.Transfer(t, false, coin, x.Dec("amount")!.Value, 0, reference,
            x.Str("address") is { Length: > 0 } a ? a : null, x.Str("txId") is { Length: > 0 } tx ? tx : null, note))
            rows[r.Reference] = r;
    }

    public static void AddConvert(JsonElement x, Dictionary<string, FeedRow> rows)
    {
        var t = x.Time("createTime") ?? DateTime.UtcNow;
        var (from, to) = (x.Str("fromAsset").ToUpperInvariant(), x.Str("toAsset").ToUpperInvariant());
        var (fromQty, toQty) = (x.Dec("fromAmount") ?? 0, x.Dec("toAmount") ?? 0);
        var reference = $"convert-{x.Str("orderId", "quoteId")}";
        if (fromQty <= 0 || toQty <= 0)
            return;
        rows[reference] = FeedCsv.Fiat.Contains(from)
            ? new FeedRow(t, FeedKind.Buy, to, toQty, reference, from, Math.Round(fromQty / toQty, 10))
            : FeedCsv.Fiat.Contains(to)
                ? new FeedRow(t, FeedKind.Sell, from, fromQty, reference, to, Math.Round(toQty / fromQty, 10))
                : new FeedRow(t, FeedKind.Swap, from, fromQty, reference, ToCoin: to, ToQuantity: toQty);
    }

    public static void AddFiatPayment(JsonElement x, bool buy, Dictionary<string, FeedRow> rows, List<FeedLeftOut> leftOut)
    {
        var t = x.Time("createTime", "updateTime") ?? DateTime.UtcNow;
        if (!x.Str("status").Equals("Completed", StringComparison.OrdinalIgnoreCase))
            return;
        var fiat = x.Str("fiatCurrency").ToUpperInvariant();
        var coin = x.Str("cryptoCurrency").ToUpperInvariant();
        var cash = x.Dec("sourceAmount") ?? 0;   // for a buy, the cash paid (with the fee)
        var coins = x.Dec("obtainAmount") ?? 0;
        var fee = x.Dec("totalFee") ?? 0;
        var reference = $"fiat-{x.Str("orderNo")}";
        if (!FeedCsv.Fiat.Contains(fiat) || coins <= 0 || cash <= 0)
        {
            leftOut.Add(new(t, $"Fiat payment {x.Str("orderNo")}: {cash} {fiat} for {coins} {coin}", "It couldn't be read as a buy or sell for cash."));
            return;
        }
        rows[reference] = buy
            ? new FeedRow(t, FeedKind.Buy, coin, coins, reference, fiat, Math.Round((cash - fee) / coins, 10), Math.Round(fee, 2))
            : new FeedRow(t, FeedKind.Sell, coin, coins, reference, fiat, Math.Round((cash + fee) / coins, 10), Math.Round(fee, 2));
    }

    private static void AddReward(JsonElement x, string kind, string amountField, string timeField, string prefix, Dictionary<string, FeedRow> rows,
        string? id = null, string? note = null)
    {
        var coin = x.Str("asset").ToUpperInvariant();
        var qty = x.Dec(amountField) ?? 0;
        if (x.Time(timeField) is not { } t || qty <= 0 || coin.Length == 0)
            return;
        var reference = id is { Length: > 0 } ? $"{prefix}-{id}" : $"{prefix}-{coin}-{Json.Unix(t)}-{qty.ToString(CultureInfo.InvariantCulture)}";
        rows[reference] = new FeedRow(t, FeedKind.Reward, coin, qty, reference, RewardType: kind, Note: note is { Length: > 0 } ? note : null);
    }

    /// <summary>Binance's distributions for a token swap, migration, rebrand or redenomination.</summary>
    public static bool IsTokenSwap(string info)
    {
        var s = info.ToLowerInvariant();
        return s.Contains("token swap") || s.Contains("swap distribution") || s.Contains("migration") || s.Contains("rebrand")
            || s.Contains("redenomination") || s.Contains("conversion distribution");
    }

    private static string RewardName(string info)
    {
        var s = info.ToLowerInvariant();
        return s.Contains("airdrop") || s.Contains("launchpool") || s.Contains("distribution") ? "Airdrop"
            : s.Contains("staking") || s.Contains("eth 2.0") || s.Contains("pos") ? "Staking reward"
            : s.Contains("savings") || s.Contains("interest") || s.Contains("earn") ? "Interest"
            : "Reward";
    }

    private async Task<List<(string Symbol, string Base, string Quote)>> SymbolsAsync(HashSet<string> coins, CancellationToken ct)
    {
        using var response = await http.GetAsync(new Uri(BaseAddress, "api/v3/exchangeInfo"), ct);
        var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct)).RootElement;
        var quotes = new HashSet<string>(QuoteCoins, StringComparer.OrdinalIgnoreCase);
        var list = new List<(string, string, string)>();
        foreach (var s in doc.Items("symbols"))
        {
            var (b, q) = (s.Str("baseAsset").ToUpperInvariant(), s.Str("quoteAsset").ToUpperInvariant());
            if ((coins.Contains(b) && (coins.Contains(q) || quotes.Contains(q))) || (coins.Contains(q) && quotes.Contains(b)))
                list.Add((s.Str("symbol"), b, q));
        }
        return list;
    }

    private async Task CheckReadOnlyAsync(ExchangeCredentials c, CancellationToken ct)
    {
        if (c.Key.Length == 0 || c.Secret.Length == 0)
            throw new ExchangeFeedException("Save the Binance API key and secret key first.");
        var r = await SignedAsync(c, "sapi/v1/account/apiRestrictions", "", ct);
        var risky = new[] { "enableWithdrawals", "enableSpotAndMarginTrading", "enableInternalTransfer", "enableFutures", "enableMargin", "permitsUniversalTransfer", "enableVanillaOptions" }
            .Where(f => r.Str(f) == "true").ToList();
        if (risky.Count > 0)
            throw new ExchangeFeedException($"This Binance key can do more than read ({string.Join(", ", risky)}). For safety only a read-only key is used: untick everything except Enable Reading on Binance, or make a new key, and fetch again.");
    }

    private async Task<JsonElement> SignedAsync(ExchangeCredentials c, string path, string query, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var q = (query.Length > 0 ? query + "&" : "") + $"recvWindow=10000&timestamp={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(c.Secret));
            var signature = Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes(q)));
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseAddress, $"{path}?{q}&signature={signature}"));
            request.Headers.Add("X-MBX-APIKEY", c.Key);
            using var response = await http.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if ((int)response.StatusCode == 418)
                throw new ExchangeFeedException("Binance has blocked this server's address for a while for asking too often. Wait an hour and fetch again, from a later date if you can.", response.StatusCode);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                // Binance's limits are per minute; wait for the next one (or as long as it asks)
                if (attempt >= MaxRateLimitWaits)
                    throw new ExchangeFeedException($"Binance kept refusing for asking too often ({path}). Wait a few minutes and fetch again; what's already fetched isn't lost, as nothing was saved.", response.StatusCode);
                await Task.Delay(Max(response.Headers.RetryAfter?.Delta ?? TimeSpan.Zero, UntilNextMinute()), ct);
                continue;
            }
            await PaceAsync(response, ct);
            JsonElement doc;
            try { doc = JsonDocument.Parse(text).RootElement.Clone(); }
            catch (JsonException) { throw new ExchangeFeedException($"Binance answered {(int)response.StatusCode} with something that isn't JSON: {Json.Snippet(text)}", response.StatusCode); }
            if (response.IsSuccessStatusCode)
                return doc;
            var code = doc.Str("code");
            var msg = doc.Str("msg");
            throw new ExchangeFeedException(code switch
            {
                "-2014" or "-2015" or "-1022" => $"Binance didn't accept the key ({msg}). Check the key and secret, that Enable Reading is ticked, and that the key's IP restriction includes this server's internet address.",
                "-1021" => "Binance says this server's clock is out. Check the server's time (timedatectl) and fetch again.",
                _ => $"Binance answered {(int)response.StatusCode} for {path}: {code} {msg}",
            }, response.StatusCode);
        }
    }

    private const int MaxRateLimitWaits = 8;

    // Binance's per-minute limits, and how close to them to stop and wait for the next minute
    private static readonly (string Header, int Limit)[] WeightHeaders =
    [
        ("X-SAPI-USED-UID-WEIGHT-1M", 180_000), // per account: Convert history costs 3,000 a call
        ("X-SAPI-USED-IP-WEIGHT-1M", 12_000),
        ("X-MBX-USED-WEIGHT-1M", 6_000),
    ];

    /// <summary>Waits for the next minute when a call has used most of a limit, so the next call isn't refused.</summary>
    internal static async Task PaceAsync(HttpResponseMessage response, CancellationToken ct)
    {
        foreach (var (header, limit) in WeightHeaders)
            if (response.Headers.TryGetValues(header, out var values) && int.TryParse(values.FirstOrDefault(), out var used) && used >= limit * 0.85)
            {
                await Task.Delay(UntilNextMinute(), ct);
                return;
            }
    }

    private static TimeSpan UntilNextMinute()
    {
        var now = DateTime.UtcNow;
        return TimeSpan.FromSeconds(61 - now.Second);
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
}

/// <summary>COU: a coin's US dollar price at the hour, from Binance's public hourly candles (COIN/USDT, or via BTC).</summary>
public sealed class BinanceUsdPrices(HttpClient http) : ICoinUsdPrices
{
    private readonly ConcurrentDictionary<(string, long), decimal?> _cache = new();

    public async Task<decimal?> UsdPriceAsync(string coin, DateTime timeUtc, CancellationToken ct)
    {
        coin = coin.ToUpperInvariant();
        if (FeedCsv.UsdStablecoins.Contains(coin) || coin == "USD")
            return 1m;
        var hour = Json.Unix(new DateTime(timeUtc.Year, timeUtc.Month, timeUtc.Day, timeUtc.Hour, 0, 0, DateTimeKind.Utc));
        if (_cache.TryGetValue((coin, hour), out var cached))
            return cached;
        decimal? price = await OpenAsync($"{coin}USDT", hour, ct) ?? await OpenAsync($"{coin}BUSD", hour, ct);
        if (price is null && coin != "BTC" && await OpenAsync($"{coin}BTC", hour, ct) is { } inBtc && await UsdPriceAsync("BTC", timeUtc, ct) is { } btc)
            price = inBtc * btc;
        _cache[(coin, hour)] = price;
        return price;
    }

    private async Task<decimal?> OpenAsync(string symbol, long hour, CancellationToken ct)
    {
        using var response = await http.GetAsync(new Uri(BinanceFeed.BaseAddress, $"api/v3/klines?symbol={symbol}&interval=1h&startTime={hour}&limit=1"), ct);
        if (!response.IsSuccessStatusCode)
            return null;
        var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct)).RootElement;
        if (doc.ValueKind != JsonValueKind.Array || doc.GetArrayLength() == 0)
            return null;
        var candle = doc[0];
        // The first candle at or after the hour; one more than a day later means the pair didn't trade then
        if (candle[0].GetInt64() - hour > TimeSpan.FromDays(1).TotalMilliseconds)
            return null;
        return decimal.TryParse(candle[1].GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var open) ? open : null;
    }
}
