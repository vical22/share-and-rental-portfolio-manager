using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace PortfolioManager.Core.Crypto.Feeds;

// COU: crypto exchange API feeds. Each exchange's read-only API is turned into the generic "CSV with a header row"
// layout that Import crypto already reads, so the preview, duplicate checks and import are the same as for a file.

public enum FeedKind { Buy, Sell, Swap, Reward }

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
    string? Note = null);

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
        ["Date", "Type", "Pair", "Quantity", "Price", "Total {0}", "Fee {0}", "Received amount", "Received asset", "Notes"];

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
    /// file is rows[n] (line 1 is the header), and the Notes column ends with the reference.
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
                    r.Quote == currency ? N(value) : "", N(r.Fee), "", "", Note(r, exchangeName),
                ],
                FeedKind.Swap =>
                [
                    date, "Swap", $"{r.Coin}/{r.ToCoin}", N(r.Quantity), "", N(value), "", N(r.ToQuantity), r.ToCoin ?? "", Note(r, exchangeName),
                ],
                _ =>
                [
                    date, r.RewardType, $"{r.Coin}/{currency}", N(r.Quantity), "", N(value), "", "", "", Note(r, exchangeName),
                ],
            };
            sb.Append(string.Join(",", fields.Select(Quote))).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>The reference at the end of a line's note ("Binance API, ref BTCUSDT-123" is BTCUSDT-123).</summary>
    public static string ReferenceOf(string note)
    {
        var i = note.LastIndexOf("ref ", StringComparison.Ordinal);
        return i >= 0 ? note[(i + 4)..].Trim() : note.Trim();
    }

    private static string Note(FeedRow r, string exchangeName) =>
        (r.Note is { Length: > 0 } n ? $"{exchangeName} API, {n}, ref " : $"{exchangeName} API, ref ") + r.Reference;

    private static string N(decimal? d) => d is { } v ? v.ToString("0.##########", CultureInfo.InvariantCulture) : "";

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
        if (r.Kind is FeedKind.Buy or FeedKind.Sell || (r.Value is not null && r.ValueCurrency == currency))
            return r;
        var date = DateOnly.FromDateTime(Local(r.TimeUtc));
        decimal? usd = null;
        if (r.Value is { } v && r.ValueCurrency is { } vc)
        {
            if (vc == "USD" || UsdStablecoins.Contains(vc))
                usd = v;
            else if (Fiat.Contains(vc))
                return await convert(vc, v, date) is { } converted
                    ? r with { Value = Math.Round(converted, 2), ValueCurrency = currency }
                    : r with { Value = null, ValueCurrency = null };
        }

        // A side in the portfolio currency is the value; then a US dollar side; then what came back, or what was given, at its price
        var sides = (r.Kind == FeedKind.Swap ? new[] { (Coin: r.ToCoin ?? "", Qty: r.ToQuantity ?? 0), (Coin: r.Coin, Qty: r.Quantity) } : [(Coin: r.Coin, Qty: r.Quantity)])
            .Where(s => s.Qty > 0).ToList();
        if (sides.FirstOrDefault(s => s.Coin == currency) is { Coin.Length: > 0 } cash)
            return r with { Value = Math.Round(cash.Qty, 2), ValueCurrency = currency };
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
            return r with { Value = Math.Round(aud, 2), ValueCurrency = currency, Note = AddNote(r.Note, $"valued at US${u:0.00}") };
        return r with { Value = null, ValueCurrency = null };
    }

    private static string AddNote(string? note, string add) => note is { Length: > 0 } ? $"{note}; {add}" : add;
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
