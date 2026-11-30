using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace PortfolioManager.Core.Crypto.Feeds;

/// <summary>COU: a coin's US dollar price at the hour, from Binance's public hourly candles (COIN/USDT, or via BTC).</summary>
public sealed class BinanceUsdPrices(HttpClient http) : ICoinUsdPrices
{
    public static readonly Uri BaseAddress = new("https://api.binance.com/");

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
        using var response = await http.GetAsync(new Uri(BaseAddress, $"api/v3/klines?symbol={symbol}&interval=1h&startTime={hour}&limit=1"), ct);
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
