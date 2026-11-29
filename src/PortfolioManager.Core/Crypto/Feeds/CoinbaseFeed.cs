using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PortfolioManager.Core.Crypto.Feeds;

/// <summary>
/// COU: the Coinbase app's v2 API (accounts and their transactions), signed with a Coinbase Developer Platform key:
/// each request carries a fresh ES256 JWT (kid and sub are the key name, uri is "GET api.coinbase.com/path").
/// Every wallet's transactions are read; each has the coins (amount) and its value in the account's own currency
/// (native_amount, AUD for an Australian account). Converts and coin-for-coin Advanced trades are swaps; staking,
/// inflation, interest and Earn payouts are rewards; sends and receives go to Crypto transfers to follow up, with any network fee as a sale of the fee coins.
/// </summary>
public sealed class CoinbaseFeed(HttpClient http) : IExchangeFeed
{
    public static readonly Uri BaseAddress = new("https://api.coinbase.com/");

    public string Id => "coinbase";
    public string Name => "Coinbase";
    public string KeyLabel => "API key name (organizations/…/apiKeys/…)";
    public string SecretLabel => "Private key (-----BEGIN EC PRIVATE KEY----- …)";
    public bool SecretIsMultiline => true;
    public string KeyHelp => "portal.cdp.coinbase.com > API keys > Create API key (Secret API key). Under Advanced settings choose the ECDSA signature algorithm (not Ed25519) and only the View permission. Paste the key name and the whole private key.";
    public string Limits => "Coinbase's API gives buys, sells, converts, Advanced trades and rewards with their values in your account's currency. Fees are included in the value, not shown separately.";

    private static readonly HashSet<string> RewardTypes =
        ["staking_reward", "inflation_reward", "interest", "earn_payout", "learning_reward", "coinbase_earn", "incentives_rewards_payout", "reward", "staking_rewards"];
    private static readonly HashSet<string> TransferTypes =
        ["fiat_deposit", "fiat_withdrawal", "exchange_deposit", "exchange_withdrawal", "pro_deposit", "pro_withdrawal",
         "transfer", "vault_withdrawal", "request", "wrap_asset", "unwrap_asset", "staking_transfer", "unstaking_transfer", "tx", "retail_simple_dust"];

    public async Task<FeedResult> FetchAsync(ExchangeCredentials credentials, DateTime fromUtc, CancellationToken ct)
    {
        var signer = Signer.Create(credentials);
        var transactions = new List<(string Account, JsonElement Tx)>();
        await foreach (var account in PagesAsync(signer, "/v2/accounts?limit=100", ct))
        {
            var id = account.Str("id");
            var currency = account.Prop("currency") is { ValueKind: JsonValueKind.Object } cur ? cur.Str("code") : account.Str("currency");
            await foreach (var tx in PagesAsync(signer, $"/v2/accounts/{id}/transactions?limit=100", ct))
            {
                // Newest first, so the rest are older still
                if (tx.Time("created_at") is { } t && t < fromUtc)
                    break;
                transactions.Add((currency.ToUpperInvariant(), tx));
            }
        }
        var (rows, leftOut) = Read(transactions);
        return new FeedResult(rows, leftOut, [Limits]);
    }

    /// <summary>Turns every wallet's transactions into rows; the two legs of a convert are found by their trade id.</summary>
    public static (List<FeedRow> Rows, List<FeedLeftOut> LeftOut) Read(IReadOnlyList<(string Account, JsonElement Tx)> transactions)
    {
        var rows = new List<FeedRow>();
        var leftOut = new List<FeedLeftOut>();
        var legs = new Dictionary<string, List<JsonElement>>();
        foreach (var (account, tx) in transactions)
        {
            var type = tx.Str("type").ToLowerInvariant();
            var status = tx.Str("status").ToLowerInvariant();
            var time = tx.Time("created_at");
            var amount = tx.Prop("amount") is { } a ? (Coin: a.Str("currency").ToUpperInvariant(), Qty: a.Dec("amount") ?? 0) : (Coin: "", Qty: 0m);
            var native = tx.Prop("native_amount") is { } n ? (Cur: n.Str("currency").ToUpperInvariant(), Value: Math.Abs(n.Dec("amount") ?? 0)) : (Cur: "", Value: 0m);
            var what = $"{type} {amount.Qty} {amount.Coin} ({tx.Str("id")})";
            if (status is not ("completed" or ""))
                continue;
            if (time is not { } t)
            {
                leftOut.Add(new(null, what, "It has no date."));
                continue;
            }
            var coin = amount.Coin;
            var qty = Math.Abs(amount.Qty);
            var reference = tx.Str("id");
            if (FeedCsv.Fiat.Contains(coin) && type is not ("trade" or "advanced_trade_fill"))
                continue; // the cash side of a buy or sell, or a deposit
            switch (type)
            {
                case "buy" or "sell":
                    if (qty > 0 && native.Value > 0)
                        rows.Add(new FeedRow(t, type == "buy" ? FeedKind.Buy : FeedKind.Sell, coin, qty, reference, native.Cur,
                            Math.Round(native.Value / qty, 10), Value: native.Value, ValueCurrency: native.Cur));
                    else
                        leftOut.Add(new(t, what, "It has no amount or value."));
                    break;
                case "trade":
                    var tradeId = tx.Prop("trade") is { } tr ? tr.Str("id") : "";
                    if (tradeId.Length == 0)
                        leftOut.Add(new(t, what, "A convert without its trade id; record it on Transactions > Record a crypto swap."));
                    else
                        (legs.TryGetValue(tradeId, out var l) ? l : legs[tradeId] = []).Add(tx);
                    break;
                case "advanced_trade_fill":
                    AdvancedFill(tx, account, t, rows, leftOut, what);
                    break;
                case var r when RewardTypes.Contains(r) || r.Contains("reward"):
                    if (qty > 0)
                        rows.Add(new FeedRow(t, FeedKind.Reward, coin, qty, reference, Value: native.Value > 0 ? native.Value : null,
                            ValueCurrency: native.Value > 0 ? native.Cur : null,
                            RewardType: r.Contains("interest") ? "Interest" : r.Contains("learn") || r.Contains("earn_payout") || r == "coinbase_earn" ? "Learning reward"
                                : r.Contains("staking") || r.Contains("inflation") ? "Staking reward" : "Reward"));
                    break;
                case "send" or "receive":
                    if (qty > 0)
                        rows.AddRange(Send(tx, coin, amount.Qty, native.Value, t));
                    break;
                case var x when TransferTypes.Contains(x):
                    break; // moving coins in or out isn't a disposal
                default:
                    leftOut.Add(new(t, what, $"Coinbase transaction type \"{type}\" isn't imported. Check it on Coinbase and add it by hand if it was a sale or income."));
                    break;
            }
        }

        foreach (var (tradeId, pair) in legs)
        {
            var from = pair.FirstOrDefault(p => (p.Prop("amount")?.Dec("amount") ?? 0) < 0);
            var to = pair.FirstOrDefault(p => (p.Prop("amount")?.Dec("amount") ?? 0) > 0);
            var t = (from.ValueKind != JsonValueKind.Undefined ? from : to).Time("created_at") ?? DateTime.UtcNow;
            if (from.ValueKind == JsonValueKind.Undefined || to.ValueKind == JsonValueKind.Undefined)
            {
                leftOut.Add(new(t, $"Convert {tradeId}", "Only one side of this convert was found. Record it on Transactions > Record a crypto swap."));
                continue;
            }
            var fromCoin = from.Prop("amount")!.Value.Str("currency").ToUpperInvariant();
            var toCoin = to.Prop("amount")!.Value.Str("currency").ToUpperInvariant();
            var fromQty = Math.Abs(from.Prop("amount")!.Value.Dec("amount") ?? 0);
            var toQty = Math.Abs(to.Prop("amount")!.Value.Dec("amount") ?? 0);
            var n = to.Prop("native_amount") ?? from.Prop("native_amount");
            var value = n is { } nv ? Math.Abs(nv.Dec("amount") ?? 0) : 0;
            var cur = n is { } nc ? nc.Str("currency").ToUpperInvariant() : "";
            if (FeedCsv.Fiat.Contains(fromCoin) || FeedCsv.Fiat.Contains(toCoin))
            {
                // Converting cash to a coin (or back) is a buy or sell
                var buy = FeedCsv.Fiat.Contains(fromCoin);
                var (coin, qty, fiat, cash) = buy ? (toCoin, toQty, fromCoin, fromQty) : (fromCoin, fromQty, toCoin, toQty);
                rows.Add(new FeedRow(t, buy ? FeedKind.Buy : FeedKind.Sell, coin, qty, tradeId, fiat, Math.Round(cash / qty, 10), Value: cash, ValueCurrency: fiat));
            }
            else
                rows.Add(new FeedRow(t, FeedKind.Swap, fromCoin, fromQty, tradeId, ToCoin: toCoin, ToQuantity: toQty,
                    Value: value > 0 ? value : null, ValueCurrency: value > 0 ? cur : null));
        }
        return (rows.OrderBy(r => r.TimeUtc).ToList(), leftOut);
    }

    /// <summary>
    /// Coins sent off Coinbase (amount negative: the coins sent plus the network fee) or received onto it.
    /// The fee is in network.transaction_fee and is a sale of those coins at their value.
    /// </summary>
    private static IEnumerable<FeedRow> Send(JsonElement tx, string coin, decimal signed, decimal nativeValue, DateTime t)
    {
        var @out = signed < 0;
        var network = tx.Prop("network");
        var fee = @out && network?.Prop("transaction_fee") is { } f && f.Str("currency").Equals(coin, StringComparison.OrdinalIgnoreCase) ? f.Dec("amount") ?? 0 : 0;
        var total = Math.Abs(signed);
        var sent = @out && network?.Prop("transaction_amount") is { } ta && ta.Dec("amount") is { } s && s > 0 ? s : total - fee;
        var other = @out ? tx.Prop("to") : tx.Prop("from");
        var address = other is { } o ? o.Str("address", "email", "resource") : "";
        var priceAud = nativeValue > 0 && total > 0 ? nativeValue / total : (decimal?)null;
        return FeedRow.Transfer(t, @out, coin, sent > 0 ? sent : total, fee, tx.Str("id"), address.Length > 0 ? address : null,
            network?.Str("hash") is { Length: > 0 } h ? h : null, note: tx.Prop("details")?.Str("title"), feePrice: priceAud);
    }

    /// <summary>
    /// An Advanced trade fill shows in both wallets of its product (BTC-AUD in the BTC and the AUD wallet). It's read
    /// from the first coin's wallet only: against cash it's a buy or sell at the fill price, against another coin a swap.
    /// </summary>
    private static void AdvancedFill(JsonElement tx, string account, DateTime t, List<FeedRow> rows, List<FeedLeftOut> leftOut, string what)
    {
        var fill = tx.Prop("advanced_trade_fill");
        var product = fill?.Str("product_id").ToUpperInvariant() ?? "";
        var parts = product.Split('-');
        if (parts.Length != 2)
        {
            leftOut.Add(new(t, what, "An Advanced trade fill without its product."));
            return;
        }
        var (baseCoin, quote) = (parts[0], parts[1]);
        if (account != baseCoin)
            return;
        var signed = tx.Prop("amount")?.Dec("amount") ?? 0;
        var qty = Math.Abs(signed);
        var price = fill!.Value.Dec("fill_price") ?? 0;
        var commission = fill.Value.Dec("commission") ?? 0;
        var buy = signed > 0 || fill.Value.Str("order_side").Equals("buy", StringComparison.OrdinalIgnoreCase);
        var native = tx.Prop("native_amount");
        var value = native is { } n ? Math.Abs(n.Dec("amount") ?? 0) : 0;
        var cur = native is { } c ? c.Str("currency").ToUpperInvariant() : "";
        var reference = tx.Str("id");
        if (qty <= 0 || price <= 0)
        {
            leftOut.Add(new(t, what, "An Advanced trade fill without its size or price."));
            return;
        }
        if (FeedCsv.Fiat.Contains(quote))
            rows.Add(new FeedRow(t, buy ? FeedKind.Buy : FeedKind.Sell, baseCoin, qty, reference, quote, price, Math.Round(commission, 2)));
        else
        {
            var other = Math.Round(qty * price, 8);
            rows.Add(buy
                ? new FeedRow(t, FeedKind.Swap, quote, other, reference, ToCoin: baseCoin, ToQuantity: qty, Value: value > 0 ? value : null, ValueCurrency: value > 0 ? cur : null)
                : new FeedRow(t, FeedKind.Swap, baseCoin, qty, reference, ToCoin: quote, ToQuantity: other, Value: value > 0 ? value : null, ValueCurrency: value > 0 ? cur : null));
        }
    }

    private async IAsyncEnumerable<JsonElement> PagesAsync(Signer signer, string path, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var next = path;
        for (var page = 0; next is { Length: > 0 } && page < 5000; page++)
        {
            var doc = await GetAsync(signer, next, ct);
            foreach (var item in doc.Items("data"))
                yield return item;
            next = doc.Prop("pagination")?.Str("next_uri");
        }
    }

    private async Task<JsonElement> GetAsync(Signer signer, string pathAndQuery, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var path = pathAndQuery.Split('?')[0];
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseAddress, pathAndQuery));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", signer.Jwt("GET", BaseAddress.Host + path));
            request.Headers.Add("CB-VERSION", "2024-01-01");
            using var response = await http.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 3)
            {
                await Task.Delay(TimeSpan.FromSeconds(5 * (attempt + 1)), ct);
                continue;
            }
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ExchangeFeedException($"Coinbase didn't accept the key ({(int)response.StatusCode}: {Json.Snippet(text)}). It needs to be a CDP Secret API key using ECDSA with the View permission.", response.StatusCode);
            if (!response.IsSuccessStatusCode)
                throw new ExchangeFeedException($"Coinbase answered {(int)response.StatusCode}: {Json.Snippet(text)}", response.StatusCode);
            try { return JsonDocument.Parse(text).RootElement.Clone(); }
            catch (JsonException) { throw new ExchangeFeedException($"Coinbase answered with something that isn't JSON: {Json.Snippet(text)}"); }
        }
    }

    /// <summary>Makes the short-lived ES256 JWT each Coinbase request needs.</summary>
    public sealed class Signer(string keyName, ECDsa key)
    {
        public static Signer Create(ExchangeCredentials c)
        {
            var name = c.Key.Trim();
            var pem = c.Secret.Trim().Trim('"').Replace("\\n", "\n");
            if (name.Length == 0 || pem.Length == 0)
                throw new ExchangeFeedException("Save the Coinbase key name and private key first.");
            if (!pem.Contains("BEGIN", StringComparison.Ordinal))
                throw new ExchangeFeedException("The Coinbase private key should start with -----BEGIN EC PRIVATE KEY-----. An Ed25519 key won't work: make the key again choosing ECDSA.");
            var ec = ECDsa.Create();
            try { ec.ImportFromPem(pem); }
            catch (Exception ex) when (ex is ArgumentException or CryptographicException)
            {
                throw new ExchangeFeedException("The Coinbase private key couldn't be read. Paste the whole key, including the BEGIN and END lines, and choose ECDSA when making it.");
            }
            return new Signer(name, ec);
        }

        public string Jwt(string method, string hostAndPath)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var header = new Dictionary<string, object> { ["alg"] = "ES256", ["typ"] = "JWT", ["kid"] = keyName, ["nonce"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) };
            var payload = new Dictionary<string, object> { ["sub"] = keyName, ["iss"] = "cdp", ["nbf"] = now, ["exp"] = now + 120, ["uri"] = $"{method} {hostAndPath}" };
            var signingInput = B64(JsonSerializer.SerializeToUtf8Bytes(header)) + "." + B64(JsonSerializer.SerializeToUtf8Bytes(payload));
            var signature = key.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            return signingInput + "." + B64(signature);
        }

        private static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
