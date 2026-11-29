using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace PortfolioManager.Core.Crypto.Feeds;

// COU: crypto exchange API feeds. Each exchange's read-only API is turned into the generic "CSV with a header row"
// layout that Import crypto already reads, so the preview, duplicate checks and import are the same as for a file.

public enum FeedKind { Buy, Sell, Swap, Reward, TransferOut, TransferIn }

/// <summary>
/// One transaction from an exchange. Quantity is in <see cref="Coin"/>. For a buy or sell, Price and Fee are in
/// <see cref="Quote"/> (a fiat currency). For a swap, Coin/Quantity is what was given and ToCoin/ToQuantity what came
/// back. Value is the transaction's worth in <see cref="ValueCurrency"/> (AUD from the exchange where it says so);
/// swaps and rewards need it. Reference is unique per exchange, so a transaction is only ever imported once.
/// </summary>
public sealed record FeedRow(
    DateTime TimeUtc,
    FeedKind Kind,
    string Coin,
    decimal Quantity,
    string Reference,
    string Quote = "",
    decimal? Price = null,
    decimal Fee = 0,
    string? ToCoin = null,
    decimal? ToQuantity = null,
    decimal? Value = null,
    string? ValueCurrency = null,
    string RewardType = "Staking reward",
    string? Note = null,
    IReadOnlyList<string>? Members = null,
    decimal CoinFee = 0,
    string? Address = null,
    string? TxId = null,
    bool IsFee = false)
{
    /// <summary>The exchange references this row stands for: its own, or each reward added into it.</summary>
    public IReadOnlyList<string> References => Members is { Count: > 0 } m ? m : [Reference];

    public bool IsTransfer => Kind is FeedKind.TransferOut or FeedKind.TransferIn;

    /// <summary>
    /// Coins moved off or onto the exchange: Quantity is what arrived at the other end, CoinFee what the network fee
    /// took (in the same coin). The transfer itself waits on Crypto transfers to follow up; a fee becomes a sale of
    /// the fee coins at their market value (no cash received), because paying a fee in coins disposes of them.
    /// </summary>
    public static IEnumerable<FeedRow> Transfer(DateTime timeUtc, bool @out, string coin, decimal quantity, decimal fee, string reference,
        string? address = null, string? txId = null, string? note = null, decimal? feePrice = null)
    {
        yield return new FeedRow(timeUtc, @out ? FeedKind.TransferOut : FeedKind.TransferIn, coin, quantity, reference,
            CoinFee: fee, Address: address, TxId: txId, Note: note);
        if (fee > 0)
            yield return FeeSale(timeUtc, coin, fee, reference + ":fee", $"network fee for sending {quantity:0.########} {coin}", feePrice);
    }

    /// <summary>Coins paid as a fee: a sale at market value with nothing received. The price is filled in when it's valued.</summary>
    public static FeedRow FeeSale(DateTime timeUtc, string coin, decimal quantity, string reference, string note, decimal? priceAud = null) =>
        new(timeUtc, FeedKind.Sell, coin, quantity, reference, priceAud is null ? "" : "AUD", priceAud, IsFee: true, Note: note);
}

/// <summary>A transfer read back from a previewed feed, to save on Crypto transfers to follow up.</summary>
public sealed record FeedTransferLine(DateTime LocalTime, bool Out, string Coin, decimal Quantity, decimal Fee, string Reference, string? Address, string? TxId);

/// <summary>A transaction the exchange reported that isn't a buy, sell, swap or reward (a deposit, a send), or couldn't be read.</summary>
public sealed record FeedLeftOut(DateTime? TimeUtc, string What, string Why);

public sealed record FeedResult(IReadOnlyList<FeedRow> Rows, IReadOnlyList<FeedLeftOut> LeftOut, IReadOnlyList<string> Notes);

/// <summary>What the user saves for an exchange. Coinbase's key is its CDP key name and its secret the EC private key.</summary>
public sealed record ExchangeCredentials(string Key, string Secret, string? ExtraCoins = null);

public sealed class ExchangeFeedException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
}

public interface IExchangeFeed
{
    string Id { get; }
    string Name { get; }
    /// <summary>Labels for the two boxes on the page.</summary>
    string KeyLabel { get; }
    string SecretLabel { get; }
    /// <summary>How to make a read-only key, shown on the page.</summary>
    string KeyHelp { get; }
    /// <summary>What the API doesn't give, shown on the page.</summary>
    string Limits { get; }
    bool SecretIsMultiline => false;
    bool UsesExtraCoins => false;

    /// <summary>Every transaction from <paramref name="fromUtc"/> on. Throws <see cref="ExchangeFeedException"/> with a message for the user.</summary>
    Task<FeedResult> FetchAsync(ExchangeCredentials credentials, DateTime fromUtc, CancellationToken ct);
}

/// <summary>Prices a coin in US dollars at a time, for exchanges that don't give an AUD value (Binance).</summary>
public interface ICoinUsdPrices
{
    Task<decimal?> UsdPriceAsync(string coin, DateTime timeUtc, CancellationToken ct);
}

/// <summary>Turns a value in another currency into the portfolio currency (US dollars with the RBA rate on file).</summary>
public delegate Task<decimal?> ToPortfolioCurrency(string currency, decimal amount, DateOnly date);

public static class FeedCsv
{
    public static readonly string[] Header =
        ["Date", "Type", "Pair", "Quantity", "Price", "Total {0}", "Fee {0}", "Received amount", "Received asset", "Notes", "Transfer fee", "Address", "Tx id", "Feed refs"];

    public static readonly HashSet<string> Fiat = ["AUD", "USD", "NZD", "GBP", "EUR", "CAD", "SGD", "HKD", "JPY"];

    public static readonly HashSet<string> UsdStablecoins = ["USDT", "USDC", "FDUSD", "BUSD", "TUSD", "USDP", "DAI", "PYUSD"];

    private static readonly TimeZoneInfo Sydney = FindSydney();

    private static TimeZoneInfo FindSydney()
    {
        foreach (var id in new[] { "Australia/Sydney", "AUS Eastern Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.Utc;
    }

    /// <summary>The day in Sydney, which is the day the tax year counts a transaction on.</summary>
    public static DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Sydney);

    /// <summary>
    /// The rows as a CSV that <see cref="CryptoExchangeCsv.Parse"/> reads with format "headers". Line n+2 of the
    /// file is rows[n] (line 1 is the header), and the last column (which the parser doesn't read) holds the
    /// exchange references, joined by '|'.
    /// </summary>
    public static string Write(IReadOnlyList<FeedRow> rows, string currency, string exchangeName)
    {
        var sb = new StringBuilder();
        sb.Append(string.Join(",", Header.Select(h => string.Format(CultureInfo.InvariantCulture, h, currency)))).Append('\n');
        foreach (var r in rows)
        {
            var date = Local(r.TimeUtc).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            var value = r.ValueCurrency == currency ? r.Value : null;
            string[] fields = r.Kind switch
            {
                FeedKind.Buy or FeedKind.Sell =>
                [
                    date, r.Kind == FeedKind.Buy ? "Buy" : "Sell", $"{r.Coin}/{r.Quote}", N(r.Quantity), N(r.Price),
                    r.Quote == currency ? N(value) : "", N(r.Fee), "", "", Note(r, exchangeName), "", "", "", Refs(r),
                ],
                FeedKind.TransferOut or FeedKind.TransferIn =>
                [
                    date, r.Kind == FeedKind.TransferOut ? "Transfer out" : "Transfer in", $"{r.Coin}/", N(r.Quantity), "", "", "", "", "",
                    Note(r, exchangeName), N(r.CoinFee), r.Address ?? "", r.TxId ?? "", Refs(r),
                ],
                FeedKind.Swap =>
                [
                    date, "Swap", $"{r.Coin}/{r.ToCoin}", N(r.Quantity), "", N(value), "", N(r.ToQuantity), r.ToCoin ?? "", Note(r, exchangeName), "", "", "", Refs(r),
                ],
                _ =>
                [
                    date, r.RewardType, $"{r.Coin}/{currency}", N(r.Quantity), "", N(value), "", "", "", Note(r, exchangeName), "", "", "", Refs(r),
                ],
            };
            sb.Append(string.Join(",", fields.Select(Quote))).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>The exchange references in a line's last column.</summary>
    public static IReadOnlyList<string> ReferencesOf(string refs) =>
        refs.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Refs(FeedRow r) => string.Join("|", r.References);

    /// <summary>The transfer lines of a feed's CSV (the parser leaves them out), to save as transfers to follow up.</summary>
    public static IReadOnlyList<FeedTransferLine> ReadTransfers(string csv)
    {
        var list = new List<FeedTransferLine>();
        foreach (var (number, text) in PortfolioManager.Core.Imports.CsvImport.Lines(csv))
        {
            var f = PortfolioManager.Core.Imports.CsvImport.Split(text);
            if (number == 1 || f.Count < 14 || !f[1].StartsWith("Transfer ", StringComparison.Ordinal))
                continue;
            if (!DateTime.TryParseExact(f[0], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
                || !decimal.TryParse(f[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var qty))
                continue;
            decimal.TryParse(f[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var fee);
            list.Add(new FeedTransferLine(time, f[1] == "Transfer out", f[2].TrimEnd('/'), qty, fee, f[13],
                f[11].Length > 0 ? f[11] : null, f[12].Length > 0 ? f[12] : null));
        }
        return list;
    }

    private static string Note(FeedRow r, string exchangeName) =>
        r.Note is { Length: > 0 } n ? $"{exchangeName} API, {n}" : $"{exchangeName} API, ref {r.Reference}";

    /// <summary>
    /// The site keeps values to the cent, but an exchange like Binance pays Simple Earn interest every day in
    /// fractions of a cent. So each coin's rewards of one kind are added up per day (Sydney time); a day worth less
    /// than half a cent is carried into the next until the total reaches it, dated the last day added. Nothing is
    /// carried past 30 June: what's left of a financial year under half a cent rounds to nothing and is left out.
    /// Rewards without a value aren't added up, so they still show as errors.
    /// </summary>
    public static FeedResult GroupRewards(FeedResult result, string currency)
    {
        const decimal HalfCent = 0.005m;
        bool Valued(FeedRow r) => r.Kind == FeedKind.Reward && r.Value is not null && r.ValueCurrency == currency;
        var rows = result.Rows.Where(r => !Valued(r)).ToList();
        var leftOut = result.LeftOut.ToList();
        foreach (var series in result.Rows.Where(Valued).GroupBy(r => (r.Coin, r.RewardType)))
        {
            var bucket = new List<FeedRow>();
            void Flush(bool force)
            {
                if (bucket.Count == 0)
                    return;
                var value = bucket.Sum(b => b.Value!.Value);
                if (value < HalfCent && !force)
                    return;
                if (value < HalfCent)
                    leftOut.Add(new(bucket[^1].TimeUtc,
                        $"{bucket.Count} {series.Key.RewardType.ToLowerInvariant()} payment{(bucket.Count == 1 ? "" : "s")} of {bucket.Sum(b => b.Quantity):0.##########} {series.Key.Coin} in all",
                        $"Worth {value:0.#####} {currency} in the financial year, which rounds to nothing, so it isn't recorded."));
                else
                    rows.Add(Combine(bucket, value));
                bucket.Clear();
            }
            foreach (var day in series.GroupBy(r => Local(r.TimeUtc).Date).OrderBy(d => d.Key))
            {
                if (bucket.Count > 0 && FinancialYear(Local(bucket[^1].TimeUtc)) != FinancialYear(day.Key))
                    Flush(force: true);
                bucket.AddRange(day.OrderBy(r => r.TimeUtc));
                Flush(force: false);
            }
            Flush(force: true);
        }
        // Fees paid in coins (Binance's BNB, network fees): one sale per coin per day
        var fees = rows.Where(r => r.IsFee && r.Price is > 0 && r.Quote == currency).ToList();
        rows = rows.Except(fees).ToList();
        foreach (var day in fees.GroupBy(r => (r.Coin, Local(r.TimeUtc).Date)))
        {
            var parts = day.OrderBy(r => r.TimeUtc).ToList();
            var value = parts.Sum(p => p.Price!.Value * p.Quantity);
            var qty = parts.Sum(p => p.Quantity);
            rows.Add(parts.Count == 1 ? parts[0] : parts[^1] with
            {
                Quantity = qty,
                Price = value / qty,
                Members = parts.SelectMany(p => p.References).ToList(),
                Note = $"{parts.Count} fees paid in {day.Key.Coin} on {day.Key.Date:d MMM yyyy} added together",
            });
        }
        return result with { Rows = rows.OrderBy(r => r.TimeUtc).ToList(), LeftOut = leftOut };
    }

    private static FeedRow Combine(List<FeedRow> parts, decimal value)
    {
        if (parts.Count == 1)
            return parts[0];
        var first = Local(parts[0].TimeUtc).Date;
        var last = Local(parts[^1].TimeUtc).Date;
        var when = first == last ? $"on {first:d MMM yyyy}" : $"{first:d MMM yyyy} to {last:d MMM yyyy}";
        return parts[^1] with
        {
            Quantity = parts.Sum(p => p.Quantity),
            Value = value,
            Members = parts.SelectMany(p => p.References).ToList(),
            Note = $"{parts.Count} payments {when} added together",
        };
    }

    private static int FinancialYear(DateTime local) => local.Month >= 7 ? local.Year + 1 : local.Year;

    private static string N(decimal? d) => d is { } v ? v.ToString("0.############", CultureInfo.InvariantCulture) : "";

    private static string Quote(string s) =>
        s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    /// <summary>
    /// Fills in each swap's and reward's value in the portfolio currency where the exchange gave it in another one, or
    /// not at all: a fiat value is converted at the rate on file; a US dollar stablecoin counts as US dollars; otherwise
    /// the coins are priced in US dollars (<paramref name="prices"/>) and converted. Rows that can't be valued keep no
    /// value, so the preview shows them as errors to add by hand.
    /// </summary>
    public static async Task<FeedResult> ValueAsync(FeedResult result, string currency, ToPortfolioCurrency convert,
        ICoinUsdPrices? prices, CancellationToken ct)
    {
        var rows = new List<FeedRow>();
        foreach (var r in result.Rows)
            rows.Add(await ValueRowAsync(r, currency, convert, prices, ct));
        return result with { Rows = rows };
    }

    private static async Task<FeedRow> ValueRowAsync(FeedRow r, string currency, ToPortfolioCurrency convert, ICoinUsdPrices? prices, CancellationToken ct)
    {
        if (r.IsTransfer)
            return r;
        if (r.Kind is FeedKind.Buy or FeedKind.Sell)
        {
            if (r.Price is not null)
                return r;
            // A fee paid in coins: priced at the coins' market value
            var day = DateOnly.FromDateTime(Local(r.TimeUtc));
            decimal? feeUsd = r.Coin == "USD" || UsdStablecoins.Contains(r.Coin) ? r.Quantity
                : prices is not null && await prices.UsdPriceAsync(r.Coin, r.TimeUtc, ct) is { } fp ? fp * r.Quantity : null;
            return r.Coin == currency ? r with { Quote = currency, Price = 1 }
                : feeUsd is { } fu && fu > 0 && await convert("USD", fu, day) is { } feeAud && feeAud > 0
                    ? r with { Quote = currency, Price = feeAud / r.Quantity }
                    : r with { Quote = currency };
        }
        if (r.Value is not null && r.ValueCurrency == currency)
            return r;
        var date = DateOnly.FromDateTime(Local(r.TimeUtc));
        decimal? usd = null;
        if (r.Value is { } v && r.ValueCurrency is { } vc)
        {
            if (vc == "USD" || UsdStablecoins.Contains(vc))
                usd = v;
            else if (Fiat.Contains(vc))
                return await convert(vc, v, date) is { } converted
                    ? r with { Value = converted, ValueCurrency = currency }
                    : r with { Value = null, ValueCurrency = null };
        }

        // A side in the portfolio currency is the value; then a US dollar side; then what came back, or what was given, at its price
        var sides = (r.Kind == FeedKind.Swap ? new[] { (Coin: r.ToCoin ?? "", Qty: r.ToQuantity ?? 0), (Coin: r.Coin, Qty: r.Quantity) } : [(Coin: r.Coin, Qty: r.Quantity)])
            .Where(s => s.Qty > 0).ToList();
        if (sides.FirstOrDefault(s => s.Coin == currency) is { Coin.Length: > 0 } cash)
            return r with { Value = cash.Qty, ValueCurrency = currency };
        if (usd is null && sides.FirstOrDefault(s => s.Coin == "USD" || UsdStablecoins.Contains(s.Coin)) is { Coin.Length: > 0 } dollars)
            usd = dollars.Qty;
        foreach (var (coin, qty) in sides)
        {
            if (usd is not null || prices is null)
                break;
            if (await prices.UsdPriceAsync(coin, r.TimeUtc, ct) is { } p)
                usd = p * qty;
        }
        if (usd is { } u && await convert("USD", u, date) is { } aud)
            return r with { Value = aud, ValueCurrency = currency };
        return r with { Value = null, ValueCurrency = null };
    }

}

/// <summary>Helpers for reading exchanges' JSON, which writes numbers as strings as often as not.</summary>
internal static class Json
{
    public static JsonElement? Prop(this JsonElement e, params string[] names)
    {
        if (e.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var name in names)
            foreach (var p in e.EnumerateObject())
                if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    return p.Value;
        return null;
    }

    public static string Str(this JsonElement e, params string[] names) =>
        e.Prop(names) is { } v ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.GetRawText() : "";

    public static decimal? Dec(this JsonElement e, params string[] names)
    {
        if (e.Prop(names) is not { } v)
            return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d))
            return d;
        if (v.ValueKind == JsonValueKind.String && decimal.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d))
            return d;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var dbl))
            return (decimal)dbl;
        return null;
    }

    /// <summary>A time written as ISO text, or as Unix seconds or milliseconds.</summary>
    public static DateTime? Time(this JsonElement e, params string[] names)
    {
        if (e.Prop(names) is not { } v)
            return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n))
            return FromUnix(n);
        var s = v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        if (long.TryParse(s, out n))
            return FromUnix(n);
        return DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)
            ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : null;
    }

    public static DateTime FromUnix(long n) =>
        (n > 100_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(n) : DateTimeOffset.FromUnixTimeSeconds(n)).UtcDateTime;

    public static IEnumerable<JsonElement> Items(this JsonElement e, params string[] names)
    {
        var list = e.ValueKind == JsonValueKind.Array ? e : e.Prop(names) ?? default;
        return list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];
    }

    /// <summary>The start of a response, for an error message. Responses never echo the key or secret.</summary>
    public static string Snippet(string body) => body.Length > 300 ? body[..300] + "…" : body;

    public static long Unix(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
}
