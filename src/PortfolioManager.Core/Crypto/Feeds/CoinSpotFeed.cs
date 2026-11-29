using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PortfolioManager.Core.Crypto.Feeds;

/// <summary>
/// COU: CoinSpot's read-only API (https://www.coinspot.com.au/v2/api). Every call is a POST of JSON with a nonce that
/// always goes up, signed with HMAC-SHA512 of the exact body using the secret (hex, in the "sign" header).
/// My Order History returns at most 500 buy and 500 sell orders per call and has no paging, so the period is asked
/// for a month at a time, and a month that comes back full is split until it doesn't.
/// </summary>
public sealed class CoinSpotFeed(HttpClient http) : IExchangeFeed
{
    public static readonly Uri BaseAddress = new("https://www.coinspot.com.au/api/v2/ro/");
    private const int MaxPerCall = 500;
    private static long _lastNonce;

    public string Id => "coinspot";
    public string Name => "CoinSpot";
    public string KeyLabel => "Read-only API key";
    public string SecretLabel => "Secret";
    public string KeyHelp => "CoinSpot > Settings > API Keys > New API Key, choose Read Only. Copy the key and secret straight away; CoinSpot shows the secret once.";
    public string Limits => "CoinSpot's API gives buy and sell orders (instant and market, with AUD values and fees) and referral payments. Coins sent and received are listed on Crypto transfers to follow up. It has no staking rewards: add those on Income > Add a crypto reward, or import CoinSpot's staking CSV on Import crypto.";

    public async Task<FeedResult> FetchAsync(ExchangeCredentials credentials, DateTime fromUtc, CancellationToken ct)
    {
        var rows = new Dictionary<string, FeedRow>();
        var leftOut = new List<FeedLeftOut>();
        var end = DateTime.UtcNow.Date.AddDays(1);
        for (var start = fromUtc.Date; start < end; start = start.AddMonths(1))
            await OrdersAsync(credentials, start, Min(start.AddMonths(1), end), rows, leftOut, ct);

        // Coins sent off CoinSpot or received onto it, a year at a time
        for (var start = fromUtc.Date; start < end; start = start.AddYears(1))
        {
            var doc = await PostAsync(credentials, "my/sendreceive", new Dictionary<string, object>
            {
                ["startdate"] = start.ToString("yyyy-MM-dd"),
                ["enddate"] = Min(start.AddYears(1), end).ToString("yyyy-MM-dd"),
            }, ct);
            foreach (var x in doc.Items("sendtransactions"))
                AddTransfer(x, @out: true, fromUtc, rows);
            foreach (var x in doc.Items("receivetransactions"))
                AddTransfer(x, @out: false, fromUtc, rows);
        }

        // Referral payments are income in coins
        var referrals = await PostAsync(credentials, "my/referralpayments", new Dictionary<string, object>(), ct);
        foreach (var p in referrals.Items("payments"))
        {
            var time = p.Time("timestamp");
            var coin = p.Str("coin").ToUpperInvariant();
            if (time is not { } t || t < fromUtc || p.Dec("amount") is not > 0 || coin.Length == 0)
                continue;
            var reference = $"referral-{coin}-{Json.Unix(t)}";
            rows[reference] = new FeedRow(t, FeedKind.Reward, coin, p.Dec("amount")!.Value, reference,
                Value: p.Dec("audamount"), ValueCurrency: p.Dec("audamount") is null ? null : "AUD", RewardType: "Referral reward");
        }
        return new FeedResult(rows.Values.OrderBy(r => r.TimeUtc).ToList(), leftOut, [Limits]);
    }

    private async Task OrdersAsync(ExchangeCredentials c, DateTime start, DateTime end, Dictionary<string, FeedRow> rows, List<FeedLeftOut> leftOut, CancellationToken ct)
    {
        var body = new Dictionary<string, object>
        {
            ["startdate"] = start.ToString("yyyy-MM-dd"),
            ["enddate"] = end.ToString("yyyy-MM-dd"),
            ["limit"] = MaxPerCall,
        };
        var doc = await PostAsync(c, "my/orders/completed", body, ct);
        var buys = doc.Items("buyorders").ToList();
        var sells = doc.Items("sellorders").ToList();
        if ((buys.Count >= MaxPerCall || sells.Count >= MaxPerCall) && (end - start).TotalDays > 1)
        {
            var mid = start.AddDays(Math.Max(1, (int)((end - start).TotalDays / 2)));
            await OrdersAsync(c, start, mid, rows, leftOut, ct);
            await OrdersAsync(c, mid, end, rows, leftOut, ct);
            return;
        }
        if (buys.Count >= MaxPerCall || sells.Count >= MaxPerCall)
            leftOut.Add(new(start, $"Orders on {start:d MMM yyyy}", $"CoinSpot returned its limit of {MaxPerCall} orders for one day, so some may be missing. Import that day's CSV instead."));
        foreach (var o in buys)
            Add(o, buy: true, rows, leftOut);
        foreach (var o in sells)
            Add(o, buy: false, rows, leftOut);
    }

    public static void Add(JsonElement o, bool buy, Dictionary<string, FeedRow> rows, List<FeedLeftOut> leftOut)
    {
        var time = o.Time("solddate", "created", "date");
        var market = o.Str("market");
        var parts = market.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var coin = (parts.Length == 2 ? parts[0] : o.Str("coin")).ToUpperInvariant();
        var quote = (parts.Length == 2 ? parts[1] : "AUD").ToUpperInvariant();
        var amount = o.Dec("amount");
        var rate = o.Dec("rate");
        var total = o.Dec("total");
        var audTotal = o.Dec("audtotal");
        var fee = (o.Dec("audfeeExGst") ?? 0) + (o.Dec("audGst") ?? 0);
        var what = $"{(buy ? "Buy" : "Sell")} {amount} {coin} on {market}";
        if (time is not { } t || amount is not > 0 || coin.Length == 0 || coin.Contains("|||"))
        {
            leftOut.Add(new(time, what, coin.Contains("|||") ? "NFTs aren't imported." : "The order is missing its date, coin or amount."));
            return;
        }
        var id = o.Str("id");
        var reference = id.Length > 0 ? id : $"{(buy ? "b" : "s")}-{market}-{Json.Unix(t)}-{amount}";
        if (quote == "AUD" || FeedCsv.Fiat.Contains(quote))
        {
            // rate is the price per coin in the market's currency; the AUD fee (with GST) is separate
            var price = rate is > 0 ? rate : total is > 0 ? total / amount : audTotal / amount;
            rows[reference] = new FeedRow(t, buy ? FeedKind.Buy : FeedKind.Sell, coin, amount.Value, reference, quote, price,
                quote == "AUD" ? Math.Round(fee, 2) : 0, Value: audTotal, ValueCurrency: "AUD");
            return;
        }
        // A coin-for-coin market such as ETH/BTC or BTC/USDT: a buy gives the second coin for the first
        var other = total is > 0 ? total.Value : rate is > 0 ? Math.Round(rate.Value * amount.Value, 8) : 0;
        if (other <= 0)
        {
            leftOut.Add(new(t, what, "The order has no total in the second coin."));
            return;
        }
        rows[reference] = buy
            ? new FeedRow(t, FeedKind.Swap, quote, other, reference, ToCoin: coin, ToQuantity: amount, Value: audTotal, ValueCurrency: audTotal is null ? null : "AUD")
            : new FeedRow(t, FeedKind.Swap, coin, amount.Value, reference, ToCoin: quote, ToQuantity: other, Value: audTotal, ValueCurrency: audTotal is null ? null : "AUD");
    }

    /// <summary>A send (with its fee in the coin, priced from CoinSpot's AUD value of the send) or a receive.</summary>
    public static void AddTransfer(JsonElement x, bool @out, DateTime fromUtc, Dictionary<string, FeedRow> rows)
    {
        var coin = x.Str("coin").ToUpperInvariant();
        if (x.Time("timestamp", "created", "date") is not { } t || t < fromUtc || x.Dec("amount") is not > 0 || coin.Length == 0 || coin.Contains("|||"))
            return;
        var amount = x.Dec("amount")!.Value;
        var fee = @out ? x.Dec("sendfee") ?? 0 : 0;
        var aud = x.Dec("aud");
        var reference = $"{(@out ? "send" : "receive")}-{coin}-{Json.Unix(t)}-{amount}";
        foreach (var r in FeedRow.Transfer(t, @out, coin, amount, fee, reference, x.Str(@out ? "address" : "from", "address") is { Length: > 0 } a ? a : null,
            note: @out ? $"sent {amount:0.########} {coin}" : $"received {amount:0.########} {coin}",
            feePrice: aud is > 0 ? aud / amount : null))
            rows[r.Reference] = r;
    }

    private async Task<JsonElement> PostAsync(ExchangeCredentials c, string path, Dictionary<string, object> body, CancellationToken ct)
    {
        body["nonce"] = NextNonce();
        var json = JsonSerializer.Serialize(body);
        using var hmac = new HMACSHA512(Encoding.UTF8.GetBytes(c.Secret.Trim()));
        var sign = Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes(json)));
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseAddress, path))
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("key", c.Key.Trim());
        request.Headers.Add("sign", sign);
        using var response = await http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        JsonElement doc;
        try { doc = JsonDocument.Parse(text).RootElement.Clone(); }
        catch (JsonException) { throw new ExchangeFeedException($"CoinSpot answered {(int)response.StatusCode} with something that isn't JSON: {Json.Snippet(text)}", response.StatusCode); }
        if (!response.IsSuccessStatusCode || doc.Str("status") == "error")
        {
            var message = doc.Str("message");
            throw new ExchangeFeedException(response.StatusCode == HttpStatusCode.Unauthorized || message.Contains("key", StringComparison.OrdinalIgnoreCase)
                ? $"CoinSpot didn't accept the key ({message}). Check it's a Read Only key and save the key and secret again."
                : $"CoinSpot said: {(message.Length > 0 ? message : Json.Snippet(text))}", response.StatusCode);
        }
        return doc;
    }

    private static long NextNonce()
    {
        while (true)
        {
            var last = Interlocked.Read(ref _lastNonce);
            var next = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), last + 1);
            if (Interlocked.CompareExchange(ref _lastNonce, next, last) == last)
                return next;
        }
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
}
