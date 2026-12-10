using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PortfolioManager.Core.Crypto.Feeds;

/// <summary>
/// COU: BTC Markets' API v3 (https://docs.btcmarkets.net/v3/). Each call is signed: HMAC-SHA512 of
/// method + path (no query string) + timestamp in milliseconds (+ body, none for GET), keyed with the base64-decoded
/// private key, sent base64-encoded in BM-AUTH-SIGNATURE with BM-AUTH-APIKEY and BM-AUTH-TIMESTAMP.
/// Trades come from GET /v3/trades and everything else (coin deposits and withdrawals, rewards, airdrops,
/// conversions) from GET /v3/transfers, both newest first, 200 at a time, paged with the BM-BEFORE / BM-AFTER
/// cursors. The docs say "before" gives older records; the direction is checked on the first page turn rather
/// than trusted, because other exchanges with this scheme page the other way.
/// </summary>
public sealed class BtcMarketsFeed(HttpClient http) : IExchangeFeed
{
    public static readonly Uri BaseAddress = new("https://api.btcmarkets.net/");
    public const int PageSize = 200;

    public string Id => "btcmarkets";
    public string Name => "BTC Markets";
    public string KeyLabel => "API key";
    public string SecretLabel => "Private key";
    public string KeyHelp => "BTC Markets > Account > API Keys > Create API key. Give it read access only (no trading, no withdrawals). Copy the API key and the private key straight away; BTC Markets shows the private key once.";
    public string Limits => "BTC Markets' API gives trades (with the trading fee, GST included), coin deposits and withdrawals (listed on Crypto transfers to follow up), rewards and airdrops (valued at the coin's market price on the day), and conversions between coins. Its \"Buy Transfer\" and \"Sell Transfer\" records are listed as left out: check them on BTC Markets and add them by hand.";

    public async Task<FeedResult> FetchAsync(ExchangeCredentials credentials, DateTime fromUtc, CancellationToken ct)
    {
        var key = credentials.Key.Trim();
        var secret = credentials.Secret.Trim();
        if (key.Length == 0 || secret.Length == 0)
            throw new ExchangeFeedException("Save the BTC Markets API key and private key first.");
        byte[] secretBytes;
        try { secretBytes = Convert.FromBase64String(secret); }
        catch (FormatException) { throw new ExchangeFeedException("That isn't a BTC Markets private key (it should be base64 text, often ending in '='). Copy it again and save it."); }

        var trades = await ListAsync(key, secretBytes, "/v3/trades", "timestamp", fromUtc, ct);
        var transfers = await ListAsync(key, secretBytes, "/v3/transfers", "creationTime", fromUtc, ct);
        var rows = new List<FeedRow>();
        var leftOut = new List<FeedLeftOut>();
        ReadTrades(trades.Where(t => t.Time("timestamp") is not { } x || x >= fromUtc), rows, leftOut);
        ReadTransfers(transfers.Where(t => t.Time("creationTime") is not { } x || x >= fromUtc), rows, leftOut);
        return new FeedResult(rows.OrderBy(r => r.TimeUtc).ToList(), leftOut, [Limits]);
    }

    // ---- reading ----

    private sealed record Fill(JsonElement T, DateTime Time, string Base, string Quote, bool Buy, decimal Amount, decimal Value, decimal Fee);

    /// <summary>
    /// Trades, one row per order per Sydney day (an order filled in many parts is one buy or sell at its average price).
    /// marketId is BASE-QUOTE (BTC-AUD); side Bid is a buy and Ask a sell; fee is in the quote asset, GST included.
    /// A market priced in a coin (ETH-BTC, BTC-USDT) is a swap, with its fee a sale of the quote coin.
    /// </summary>
    public static void ReadTrades(IEnumerable<JsonElement> trades, List<FeedRow> rows, List<FeedLeftOut> leftOut)
    {
        var good = new List<Fill>();
        foreach (var t in trades)
        {
            var id = t.Str("id");
            var market = t.Str("marketId").ToUpperInvariant();
            var parts = market.Split('-', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var side = t.Str("side");
            var time = t.Time("timestamp");
            var price = t.Dec("price");
            var amount = t.Dec("amount");
            var what = $"BTC Markets trade {id}: {side} {amount} on {market} at {price}";
            var buy = side.Equals("Bid", StringComparison.OrdinalIgnoreCase);
            if (!buy && !side.Equals("Ask", StringComparison.OrdinalIgnoreCase))
            {
                leftOut.Add(new(time, what, $"Side \"{side}\" isn't Bid (buy) or Ask (sell). Check it on BTC Markets and add it by hand."));
                continue;
            }
            if (time is not { } when || parts.Length != 2 || amount is not > 0 || price is not > 0)
            {
                leftOut.Add(new(time, what, $"The trade is missing its date, market, amount or price: {Json.Snippet(t.GetRawText())}"));
                continue;
            }
            var value = t.Dec("valueInQuoteAsset") is { } v && v > 0 ? v : price.Value * amount.Value;
            good.Add(new Fill(t, when, parts[0], parts[1], buy, amount.Value, value, t.Dec("fee") ?? 0));
        }

        foreach (var order in good.GroupBy(g => (Order: g.T.Str("orderId") is { Length: > 0 } o ? o : "trade " + g.T.Str("id"),
                     g.Buy, g.Base, g.Quote, Day: FeedCsv.Local(g.Time).Date)))
        {
            var fills = order.OrderBy(f => f.Time).ToList();
            var (orderId, buy, coin, quote, _) = order.Key;
            var time = fills[^1].Time;
            var amount = fills.Sum(f => f.Amount);
            var value = fills.Sum(f => f.Value);
            var fee = fills.Sum(f => f.Fee);
            var refs = fills.Select(f => "trade-" + f.T.Str("id")).ToList();
            var members = refs.Count > 1 ? refs : null;
            var reference = refs[0];
            var note = fills.Count > 1 ? $"order {orderId}, {fills.Count} fills added together" : $"order {orderId}, trade {fills[0].T.Str("id")}";
            if (FeedCsv.Fiat.Contains(quote))
            {
                rows.Add(new FeedRow(time, buy ? FeedKind.Buy : FeedKind.Sell, coin, amount, reference, quote,
                    Math.Round(value / amount, 10), Math.Round(fee, 2), Value: quote == "AUD" ? Math.Round(value, 2) : null,
                    ValueCurrency: quote == "AUD" ? "AUD" : null, Note: note, Members: members));
                continue;
            }
            rows.Add(buy
                ? new FeedRow(time, FeedKind.Swap, quote, value, reference, ToCoin: coin, ToQuantity: amount, Note: note, Members: members)
                : new FeedRow(time, FeedKind.Swap, coin, amount, reference, ToCoin: quote, ToQuantity: value, Note: note, Members: members));
            if (fee > 0)
                rows.Add(FeedRow.FeeSale(time, quote, fee, reference + ":fee", $"trading fee in {quote}, order {orderId}"));
        }
    }

    private sealed record Conversion(DateTime Time, bool Out, string Coin, decimal Amount, string Reference);

    /// <summary>
    /// Deposits, withdrawals and the rest. Only Complete records count; cash (AUD) in and out of the bank is skipped.
    /// A conversion is two records, Convert Out (what was given) and Convert In (what came back), paired by time.
    /// </summary>
    public static void ReadTransfers(IEnumerable<JsonElement> transfers, List<FeedRow> rows, List<FeedLeftOut> leftOut)
    {
        var converts = new List<Conversion>();
        foreach (var x in transfers)
        {
            var id = x.Str("id");
            var type = x.Str("type");
            var coin = x.Str("assetName").ToUpperInvariant();
            var amount = x.Dec("amount");
            var status = x.Str("status");
            var time = x.Time("creationTime");
            var description = x.Str("description");
            var what = $"BTC Markets {type} {id}: {amount} {coin}";
            if (status.Length > 0 && !status.Equals("Complete", StringComparison.OrdinalIgnoreCase))
            {
                if (!status.Contains("cancel", StringComparison.OrdinalIgnoreCase) && !status.Contains("fail", StringComparison.OrdinalIgnoreCase))
                    leftOut.Add(new(time, what, $"Its status is \"{status}\", not Complete. Fetch again once BTC Markets has finished it."));
                continue;
            }
            if (time is not { } t || amount is not { } a || a == 0 || coin.Length == 0)
            {
                leftOut.Add(new(time, what, $"The record is missing its date, asset or amount: {Json.Snippet(x.GetRawText())}"));
                continue;
            }
            var qty = Math.Abs(a);
            var reference = "transfer-" + (id.Length > 0 ? id : $"{type}-{coin}-{Json.Unix(t)}-{qty}");
            var kind = type.Replace(" ", "").ToLowerInvariant();
            var fiat = FeedCsv.Fiat.Contains(coin);
            switch (kind)
            {
                case "deposit" or "withdraw" or "withdrawal" or "internaltransferin" or "internaltransferout":
                {
                    if (fiat)
                        break; // cash in or out of the bank, or between sub-accounts
                    var @out = kind is "withdraw" or "withdrawal" or "internaltransferout";
                    var detail = x.Prop("paymentDetail");
                    var address = detail is { } d1 && d1.Str("address") is { Length: > 0 } ad ? ad : null;
                    var txId = detail is { } d2 && d2.Str("txId") is { Length: > 0 } tx ? tx : null;
                    var note = kind.StartsWith("internal", StringComparison.Ordinal) ? $"{type} (a BTC Markets sub-account)" : null;
                    rows.AddRange(FeedRow.Transfer(t, @out, coin, qty, @out ? x.Dec("fee") ?? 0 : 0, reference, address, txId, note));
                    break;
                }
                case "reward" or "airdrop":
                {
                    if (fiat)
                    {
                        leftOut.Add(new(t, what, $"A cash {type.ToLowerInvariant()} ({description}). Record it as other income by hand if it's assessable."));
                        break;
                    }
                    var rewardType = kind == "airdrop" ? "Airdrop"
                        : description.Contains("stak", StringComparison.OrdinalIgnoreCase) ? "Staking reward" : "Reward";
                    rows.Add(new FeedRow(t, FeedKind.Reward, coin, qty, reference, RewardType: rewardType,
                        Note: description.Length > 0 ? description : null));
                    break;
                }
                case "convertout" or "convertin":
                    converts.Add(new Conversion(t, kind == "convertout", coin, qty, reference));
                    break;
                default:
                    leftOut.Add(new(t, what, $"A \"{type}\" record ({description}) isn't a trade, transfer, reward or conversion this import knows. Check it on BTC Markets and add it by hand."));
                    break;
            }
        }
        PairConversions(converts, rows, leftOut);
    }

    /// <summary>Each Convert Out with the nearest Convert In of another asset within a minute.</summary>
    private static void PairConversions(List<Conversion> converts, List<FeedRow> rows, List<FeedLeftOut> leftOut)
    {
        var ins = converts.Where(c => !c.Out).ToList();
        foreach (var give in converts.Where(c => c.Out).OrderBy(c => c.Time))
        {
            var match = ins.Where(i => i.Coin != give.Coin && Math.Abs((i.Time - give.Time).TotalSeconds) <= 60)
                .OrderBy(i => Math.Abs((i.Time - give.Time).TotalSeconds)).FirstOrDefault();
            if (match is null)
            {
                leftOut.Add(new(give.Time, $"BTC Markets Convert Out: {give.Amount} {give.Coin}", "No Convert In was found within a minute of it, so what it was converted into isn't known. Add it by hand."));
                continue;
            }
            ins.Remove(match);
            List<string> refs = [give.Reference, match.Reference];
            var note = $"converted {give.Amount:0.########} {give.Coin} to {match.Amount:0.########} {match.Coin}";
            var time = give.Time > match.Time ? give.Time : match.Time;
            if (FeedCsv.Fiat.Contains(give.Coin))
                rows.Add(new FeedRow(time, FeedKind.Buy, match.Coin, match.Amount, give.Reference, give.Coin, Math.Round(give.Amount / match.Amount, 10),
                    Value: give.Coin == "AUD" ? give.Amount : null, ValueCurrency: give.Coin == "AUD" ? "AUD" : null, Note: note, Members: refs));
            else if (FeedCsv.Fiat.Contains(match.Coin))
                rows.Add(new FeedRow(time, FeedKind.Sell, give.Coin, give.Amount, give.Reference, match.Coin, Math.Round(match.Amount / give.Amount, 10),
                    Value: match.Coin == "AUD" ? match.Amount : null, ValueCurrency: match.Coin == "AUD" ? "AUD" : null, Note: note, Members: refs));
            else
                rows.Add(new FeedRow(time, FeedKind.Swap, give.Coin, give.Amount, give.Reference, ToCoin: match.Coin, ToQuantity: match.Amount, Note: note, Members: refs));
        }
        foreach (var left in ins)
            leftOut.Add(new(left.Time, $"BTC Markets Convert In: {left.Amount} {left.Coin}", "No Convert Out was found within a minute of it, so what was given for it isn't known. Add it by hand."));
    }

    // ---- calling the API ----

    /// <summary>BTC Markets' signature: base64 HMAC-SHA512 of method + path (no query string) + timestamp + body.</summary>
    public static string Signature(byte[] secret, string method, string path, long timestamp, string body = "")
    {
        using var hmac = new HMACSHA512(secret);
        return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(method + path + timestamp.ToString(CultureInfo.InvariantCulture) + body)));
    }

    /// <summary>
    /// Every record of a list, newest first, back to <paramref name="fromUtc"/>. The first page turn tries the
    /// documented cursor (before = BM-BEFORE) and, if that doesn't give older records, the other one (after = BM-AFTER);
    /// whichever works is used from then on.
    /// </summary>
    public async Task<List<JsonElement>> ListAsync(string key, byte[] secret, string path, string timeField, DateTime fromUtc, CancellationToken ct)
    {
        var all = new List<JsonElement>();
        var seen = new HashSet<string>();
        var (items, cursors) = await GetAsync(key, secret, path, $"limit={PageSize}", ct);
        string? direction = null;
        for (var page = 0; page < 5000; page++)
        {
            var fresh = items.Where(i => seen.Add(i.Str("id"))).ToList();
            all.AddRange(fresh);
            if (items.Count < PageSize || fresh.Count == 0)
                break;
            var oldest = fresh.Select(i => i.Time(timeField) ?? DateTime.MaxValue).Min();
            if (oldest < fromUtc)
                break;
            List<JsonElement>? next = null;
            string[] tries = direction is null ? ["before", "after"] : [direction];
            foreach (var param in tries)
            {
                if (!cursors.TryGetValue(param, out var cursor))
                    continue;
                var (candidate, candidateCursors) = await GetAsync(key, secret, path, $"{param}={Uri.EscapeDataString(cursor)}&limit={PageSize}", ct);
                var older = candidate.Count > 0
                    && candidate.Any(c => !seen.Contains(c.Str("id")))
                    && candidate.All(c => (c.Time(timeField) ?? DateTime.MinValue) <= oldest);
                if (older || (direction is not null && candidate.Count == 0))
                {
                    (next, cursors, direction) = (candidate, candidateCursors, param);
                    break;
                }
            }
            if (next is null)
                break;
            items = next;
        }
        return all;
    }

    private async Task<(List<JsonElement> Items, Dictionary<string, string> Cursors)> GetAsync(string key, byte[] secret, string path, string query, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseAddress, path.TrimStart('/') + "?" + query));
            request.Headers.Add("BM-AUTH-APIKEY", key);
            request.Headers.Add("BM-AUTH-TIMESTAMP", timestamp.ToString(CultureInfo.InvariantCulture));
            request.Headers.Add("BM-AUTH-SIGNATURE", Signature(secret, "GET", path, timestamp));
            using var response = await http.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 3)
            {
                await Task.Delay(TimeSpan.FromSeconds(10 * (attempt + 1)), ct);
                continue;
            }
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ExchangeFeedException($"BTC Markets didn't accept the key ({(int)response.StatusCode}: {Error(text)}). Check the API key and private key, and that the key may read your account and fund transfers.", response.StatusCode);
            if (!response.IsSuccessStatusCode)
                throw new ExchangeFeedException($"BTC Markets answered {(int)response.StatusCode} for {path}: {Error(text)}", response.StatusCode);
            JsonElement doc;
            try { doc = JsonDocument.Parse(text).RootElement.Clone(); }
            catch (JsonException) { throw new ExchangeFeedException($"BTC Markets answered {(int)response.StatusCode} with something that isn't JSON: {Json.Snippet(text)}", response.StatusCode); }
            var cursors = new Dictionary<string, string>();
            foreach (var (header, param) in new[] { ("BM-BEFORE", "before"), ("BM-AFTER", "after") })
                if (response.Headers.TryGetValues(header, out var values) && values.FirstOrDefault() is { Length: > 0 } v)
                    cursors[param] = v;
            return (doc.Items().ToList(), cursors);
        }
    }

    private static string Error(string text)
    {
        try
        {
            var e = JsonDocument.Parse(text).RootElement;
            var message = $"{e.Str("code")} {e.Str("message")}".Trim();
            return message.Length > 0 ? message : Json.Snippet(text);
        }
        catch (JsonException) { return Json.Snippet(text); }
    }
}
