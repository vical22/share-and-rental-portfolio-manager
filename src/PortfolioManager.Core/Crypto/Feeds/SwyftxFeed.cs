using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace PortfolioManager.Core.Crypto.Feeds;

/// <summary>
/// COU: Swyftx's API (https://api.swyftx.com.au). The API key is swapped for an access token at POST /auth/refresh/,
/// which is then sent as a Bearer token. Orders come from GET /orders/ a page at a time; coins are asset ids, named
/// from the public GET /markets/assets/ list. Swyftx's docs couldn't be read when this was written, so the field
/// meanings (order_type, status, amount/total) follow its order record as other clients use it and must be checked
/// against a real account: anything that doesn't fit is listed as left out, with the record, rather than guessed.
/// </summary>
public sealed class SwyftxFeed(HttpClient http) : IExchangeFeed
{
    public static readonly Uri BaseAddress = new("https://api.swyftx.com.au/");
    private const int PageSize = 100;

    // order_type: 1 market buy, 2 market sell, 3 limit buy, 4 limit sell, 5 stop-limit buy, 6 stop-limit sell, 7 dust sell
    private static readonly HashSet<int> BuyTypes = [1, 3, 5];
    private static readonly HashSet<int> SellTypes = [2, 4, 6, 7];
    // status 4 is filled
    private const int Filled = 4;

    public string Id => "swyftx";
    public string Name => "Swyftx";
    public string KeyLabel => "API key";
    public string SecretLabel => "(not used: leave empty)";
    public string KeyHelp => "Swyftx > Profile > API Keys > Create new key, scope Read only. Copy the API key (the access token it also shows isn't needed). Swyftx shows it once.";
    public string Limits => "Swyftx's API gives buy and sell orders with their AUD values and fees. Coins withdrawn and deposited are listed on Crypto transfers to follow up. Staking and Earn rewards aren't in it: add those on Income > Add a crypto reward, or import Swyftx's transaction report on Import crypto.";

    public async Task<FeedResult> FetchAsync(ExchangeCredentials credentials, DateTime fromUtc, CancellationToken ct)
    {
        var token = await TokenAsync(credentials.Key.Trim(), ct);
        var assets = await AssetsAsync(ct);
        var rows = new List<FeedRow>();
        var leftOut = new List<FeedLeftOut>();
        for (var page = 1; page < 1000; page++)
        {
            var doc = await GetAsync($"orders/?limit={PageSize}&page={page}", token, ct);
            var orders = doc.Items("orders", "data", "items").ToList();
            foreach (var o in orders)
            {
                var time = o.Time("updated_time", "updatedTime", "created_time", "createdTime");
                if (time is { } t && t < fromUtc)
                    continue;
                Read(o, assets, rows, leftOut);
            }
            if (orders.Count < PageSize || orders.All(o => o.Time("updated_time", "created_time") is { } t && t < fromUtc))
                break;
        }
        // Coins withdrawn or deposited (endpoints as the PySwyft client uses them). A failure here doesn't lose the orders.
        var notes = new List<string> { Limits };
        foreach (var (path, @out) in new[] { ("history/withdraw/", true), ("history/deposit/", false) })
        {
            try
            {
                for (var page = 1; page < 1000; page++)
                {
                    var doc = await GetAsync($"{path}?limit={PageSize}&page={page}", token, ct);
                    var items = doc.Items("items", "data", "history", "withdrawals", "deposits", "records").ToList();
                    foreach (var x in items)
                        ReadTransfer(x, @out, assets, fromUtc, rows, leftOut);
                    if (items.Count < PageSize)
                        break;
                }
            }
            catch (ExchangeFeedException ex)
            {
                notes.Add($"Swyftx's {(@out ? "withdrawal" : "deposit")} history couldn't be read ({ex.Message}). Check transfers on Swyftx by hand.");
            }
        }
        return new FeedResult(rows.OrderBy(r => r.TimeUtc).ToList(), leftOut, notes);
    }

    /// <summary>
    /// A crypto withdrawal or deposit. Swyftx's docs couldn't be read, so the fields are looked for under the names
    /// other clients use; one that can't be read is listed as left out with its record, rather than guessed.
    /// </summary>
    public static void ReadTransfer(JsonElement x, bool @out, IReadOnlyDictionary<int, string> assets, DateTime fromUtc, List<FeedRow> rows, List<FeedLeftOut> leftOut)
    {
        var time = x.Time("time", "updated", "updated_time", "created", "created_time", "date");
        var assetField = x.Prop("asset", "assetId", "asset_id", "currency", "assetCode", "code");
        var coin = assetField is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var id) && assets.TryGetValue(id, out var code) ? code
            : assetField is { } a ? (a.ValueKind == JsonValueKind.String ? a.GetString() ?? "" : "").ToUpperInvariant() : "";
        if (int.TryParse(coin, out var numeric) && assets.TryGetValue(numeric, out var c2))
            coin = c2;
        var qty = x.Dec("quantity", "amount");
        var status = x.Str("status", "statusName").ToLowerInvariant();
        var what = $"Swyftx {(@out ? "withdrawal" : "deposit")} {x.Str("id", "uuid")}: {qty} {coin}";
        if (time is { } t0 && t0 < fromUtc)
            return;
        if (FeedCsv.Fiat.Contains(coin))
            return; // cash in or out of the bank
        if (status.Contains("fail") || status.Contains("cancel") || status.Contains("reject") || status.Contains("expire"))
            return;
        if (time is not { } t || qty is not > 0 || coin.Length == 0)
        {
            leftOut.Add(new(time, what, $"This {(@out ? "withdrawal" : "deposit")} couldn't be read: {Json.Snippet(x.GetRawText())}. Add it to Crypto transfers to follow up by checking Swyftx."));
            return;
        }
        var reference = (@out ? "withdraw-" : "deposit-") + (x.Str("id", "uuid", "withdrawalId", "depositId") is { Length: > 0 } i ? i : $"{coin}-{Json.Unix(t)}-{qty}");
        var fee = @out ? x.Dec("fee", "feeAmount", "withdrawFee", "networkFee") ?? 0 : 0;
        var address = x.Prop("address", "addressDetails") is { ValueKind: JsonValueKind.Object } ad ? ad.Str("address") : x.Str("address", "address_id", "addressId");
        rows.AddRange(FeedRow.Transfer(t, @out, coin, qty.Value, fee, reference, address.Length > 0 ? address : null,
            x.Str("txid", "txId", "transactionId", "hash", "txHash") is { Length: > 0 } tx ? tx : null,
            note: status.Length > 0 && !status.Contains("complete") ? $"status {status}" : null));
    }

    public static void Read(JsonElement o, IReadOnlyDictionary<int, string> assets, List<FeedRow> rows, List<FeedLeftOut> leftOut)
    {
        var id = o.Str("orderUuid", "orderId", "uuid", "id");
        var type = (int)(o.Dec("order_type", "orderType") ?? 0);
        var status = (int)(o.Dec("status") ?? 0);
        var time = o.Time("updated_time", "updatedTime", "created_time", "createdTime");
        string Code(string field) => o.Dec(field) is { } n && assets.TryGetValue((int)n, out var c) ? c : o.Str(field).ToUpperInvariant();
        var primary = Code("primary_asset");     // what it was priced in (AUD)
        var secondary = Code("secondary_asset"); // the coin
        var amount = o.Dec("amount");            // coins filled
        var total = o.Dec("total");              // in the primary asset
        var aud = o.Dec("audValue", "userCountryValue");
        var feeAud = o.Dec("feeAudValue", "feeUserCountryValue") ?? 0;
        var what = $"Swyftx order {id}: type {type}, status {status}, {amount} {secondary} for {total} {primary}";
        if (status != Filled)
        {
            if (status is not (6 or 7 or 8) && status != 0) // cancelled, failed and expired orders are expected
                leftOut.Add(new(time, what, $"Status {status} isn't a filled order, so it was left out."));
            return;
        }
        var buy = BuyTypes.Contains(type);
        if (!buy && !SellTypes.Contains(type))
        {
            leftOut.Add(new(time, what, $"Order type {type} isn't a known buy or sell. Check it on Swyftx and add it by hand."));
            return;
        }
        if (time is not { } t || amount is not > 0 || total is not > 0 || secondary.Length == 0 || primary.Length == 0)
        {
            leftOut.Add(new(time, what, $"The order is missing its date, coin or amounts: {Json.Snippet(o.GetRawText())}"));
            return;
        }
        var reference = id.Length > 0 ? id : $"{type}-{secondary}-{Json.Unix(t)}-{amount}";
        if (FeedCsv.Fiat.Contains(primary))
        {
            rows.Add(new FeedRow(t, buy ? FeedKind.Buy : FeedKind.Sell, secondary, amount.Value, reference, primary,
                Math.Round(total.Value / amount.Value, 10), primary == "AUD" ? Math.Round(feeAud, 2) : 0, Value: aud, ValueCurrency: "AUD"));
            return;
        }
        rows.Add(buy
            ? new FeedRow(t, FeedKind.Swap, primary, total.Value, reference, ToCoin: secondary, ToQuantity: amount, Value: aud, ValueCurrency: aud is null ? null : "AUD")
            : new FeedRow(t, FeedKind.Swap, secondary, amount.Value, reference, ToCoin: primary, ToQuantity: total, Value: aud, ValueCurrency: aud is null ? null : "AUD"));
    }

    private async Task<string> TokenAsync(string apiKey, CancellationToken ct)
    {
        if (apiKey.Length == 0)
            throw new ExchangeFeedException("Save the Swyftx API key first.");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseAddress, "auth/refresh/"))
        {
            Content = new StringContent(JsonSerializer.Serialize(new { apiKey }), Encoding.UTF8, "application/json"),
        };
        using var response = await http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new ExchangeFeedException("Swyftx is limiting sign-ins. Wait a minute and fetch again.", response.StatusCode);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            || Error(text).Contains("key", StringComparison.OrdinalIgnoreCase))
            throw new ExchangeFeedException($"Swyftx didn't accept the API key ({(int)response.StatusCode}: {Error(text)}). Make a new Read only key and save it again.", response.StatusCode);
        if (!response.IsSuccessStatusCode)
            throw new ExchangeFeedException($"Swyftx refused the sign-in ({(int)response.StatusCode}: {Error(text)}).", response.StatusCode);
        var doc = Parse(text, response.StatusCode);
        var token = doc.Str("accessToken", "access_token", "token");
        if (token.Length == 0)
            throw new ExchangeFeedException($"Swyftx's sign-in answer had no access token: {Json.Snippet(text)}");
        var scope = doc.Str("scope");
        if (scope.Contains("withdraw", StringComparison.OrdinalIgnoreCase) || scope.Contains("orders.create", StringComparison.OrdinalIgnoreCase))
            throw new ExchangeFeedException("This Swyftx key can place orders or withdraw. For safety only a Read only key is used: make one and save it instead.");
        return token;
    }

    private async Task<Dictionary<int, string>> AssetsAsync(CancellationToken ct)
    {
        using var response = await http.GetAsync(new Uri(BaseAddress, "markets/assets/"), ct);
        var doc = Parse(await response.Content.ReadAsStringAsync(ct), response.StatusCode);
        var map = new Dictionary<int, string>();
        foreach (var a in doc.Items("assets"))
            if (a.Dec("id") is { } id && a.Str("code") is { Length: > 0 } code)
                map[(int)id] = code.ToUpperInvariant();
        return map;
    }

    private async Task<JsonElement> GetAsync(string path, string token, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseAddress, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 3)
            {
                await Task.Delay(TimeSpan.FromSeconds(20 * (attempt + 1)), ct);
                continue;
            }
            if (!response.IsSuccessStatusCode)
                throw new ExchangeFeedException($"Swyftx answered {(int)response.StatusCode} for its order list: {Error(text)}", response.StatusCode);
            return Parse(text, response.StatusCode);
        }
    }

    private static JsonElement Parse(string text, HttpStatusCode status)
    {
        try { return JsonDocument.Parse(text).RootElement.Clone(); }
        catch (JsonException) { throw new ExchangeFeedException($"Swyftx answered {(int)status} with something that isn't JSON: {Json.Snippet(text)}", status); }
    }

    private static string Error(string text)
    {
        try
        {
            var e = JsonDocument.Parse(text).RootElement;
            return e.Prop("error") is { } inner ? inner.Str("message") is { Length: > 0 } m ? m : inner.GetRawText() : Json.Snippet(text);
        }
        catch (JsonException) { return Json.Snippet(text); }
    }
}
