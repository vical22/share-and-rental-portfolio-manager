using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PortfolioManager.Core.Crypto;
using PortfolioManager.Core.Crypto.Feeds;
using PortfolioManager.Core.Trades;
using Xunit;

namespace PortfolioManager.Tests;

// COU: crypto exchange API feeds
public class ExchangeFeedsTests
{
    private static readonly DateTime Today = new(2026, 11, 29);
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();
    private static DateTime Utc(int y, int m, int d, int h = 2) => new(y, m, d, h, 0, 0, DateTimeKind.Utc);

    private static CryptoPreview RoundTrip(params FeedRow[] rows) =>
        CryptoExchangeCsv.Parse("headers", FeedCsv.Write(rows, "AUD", "Test"), Today, "AUD", "Test (API)");

    [Fact]
    public void Buy_for_aud_becomes_a_trade_with_its_fee()
    {
        var p = RoundTrip(new FeedRow(Utc(2025, 3, 1), FeedKind.Buy, "BTC", 0.5m, "o1", "AUD", 90000m, 12.34m));
        var line = Assert.Single(p.Lines);
        Assert.True(line.IsValid, string.Join("; ", line.Errors));
        var t = line.Row!.Trade!;
        Assert.Equal(TradeType.Buy, t.Type);
        Assert.Equal("BTC-AUD", t.Code);
        Assert.Equal(0.5m, t.Quantity);
        Assert.Equal(90000m, t.Price);
        Assert.Equal(12.34m, t.Brokerage);
        Assert.Contains("Test API, ref o1", t.Comment);
        Assert.Equal("Test (API)", p.Source);
    }

    [Fact]
    public void Date_is_the_day_in_Sydney()
    {
        // 20:00 UTC on 30 June is 6 am on 1 July in Sydney: the next financial year
        var p = RoundTrip(new FeedRow(new DateTime(2025, 6, 30, 20, 0, 0, DateTimeKind.Utc), FeedKind.Sell, "ETH", 1m, "s1", "AUD", 4000m));
        Assert.Equal(new DateOnly(2025, 7, 1), p.Lines[0].Row!.Trade!.Date);
    }

    [Fact]
    public void Swap_and_reward_take_their_aud_value()
    {
        var p = RoundTrip(
            new FeedRow(Utc(2025, 4, 1), FeedKind.Swap, "USDT", 1000m, "x1", ToCoin: "BTC", ToQuantity: 0.01m, Value: 1580.25m, ValueCurrency: "AUD"),
            new FeedRow(Utc(2025, 4, 2), FeedKind.Reward, "ETH", 0.002m, "r1", Value: 9.87m, ValueCurrency: "AUD", RewardType: "Staking reward"));
        Assert.All(p.Lines, l => Assert.True(l.IsValid, string.Join("; ", l.Errors)));
        var swap = p.Lines[0].Row!.Swap!;
        Assert.Equal(1580.25m, swap.Value);
        Assert.Equal(1000m, swap.FromUnits);
        Assert.Equal(0.01m, swap.ToUnits);
        var reward = p.Lines[1].Row!.Reward!;
        Assert.Equal(9.87m, reward.Value);
        Assert.Equal(RewardKinds.Staking, reward.Kind);
    }

    [Fact]
    public void Swap_without_a_value_is_an_error_not_a_guess()
    {
        var p = RoundTrip(new FeedRow(Utc(2025, 4, 1), FeedKind.Swap, "ABC", 10m, "x2", ToCoin: "XYZ", ToQuantity: 5m));
        Assert.False(p.Lines[0].IsValid);
        Assert.Equal(1, p.ErrorCount);
    }

    [Fact]
    public void References_are_read_back_from_the_last_column()
    {
        var csv = FeedCsv.Write([new FeedRow(Utc(2025, 4, 1), FeedKind.Reward, "SOL", 1m, "c", Value: 5m, ValueCurrency: "AUD", Members: ["a", "b", "c"], Note: "3 payments added together")], "AUD", "Binance");
        var last = PortfolioManager.Core.Imports.CsvImport.Split(csv.Split('\n')[1])[^1];
        Assert.Equal(["a", "b", "c"], FeedCsv.ReferencesOf(last));
    }

    [Fact]
    public void Tiny_rewards_are_added_up_until_they_are_worth_a_cent()
    {
        // Like the Binance lines that failed: 0.0007 AUD a day of SOL interest, plus one AXS reward worth a dollar
        var days = Enumerable.Range(0, 20).Select(i =>
            new FeedRow(Utc(2022, 12, 1 + i), FeedKind.Reward, "SOL", 0.0000871m, $"sol{i}", Value: 0.0007m, ValueCurrency: "AUD", RewardType: "Interest")).ToList();
        days.Add(new FeedRow(Utc(2022, 12, 5), FeedKind.Reward, "AXS", 0.1m, "axs", Value: 1.02m, ValueCurrency: "AUD"));
        var grouped = FeedCsv.GroupRewards(new FeedResult(days, [], []), "AUD");

        var sol = grouped.Rows.Where(r => r.Coin == "SOL").ToList();
        Assert.Equal(2, sol.Count);                      // 8 days reach half a cent, twice; the last 4 days stay under it
        Assert.Equal(16, sol.Sum(r => r.References.Count));
        Assert.Single(grouped.LeftOut);                  // the rest of the financial year rounds to nothing
        Assert.Equal("axs", Assert.Single(grouped.Rows, r => r.Coin == "AXS").Reference);

        var preview = CryptoExchangeCsv.Parse("headers", FeedCsv.Write(grouped.Rows, "AUD", "Binance"), Today, "AUD", "Binance (API)");
        Assert.Equal(0, preview.ErrorCount);
        Assert.Equal(0.01m, preview.Lines.First(l => l.Row!.Reward!.Code == "SOL-AUD").Row!.Reward!.Value);
    }

    [Theory]
    [InlineData("Token swap distribution for SOLO", true)]
    [InlineData("MATIC to POL migration", true)]
    [InlineData("ETH 2.0 Staking", false)]
    [InlineData("Launchpool airdrop", false)]
    public void Binance_token_swaps_are_not_rewards(string info, bool swap) => Assert.Equal(swap, BinanceFeed.IsTokenSwap(info));

    [Fact]
    public void Carried_rewards_stop_at_30_June()
    {
        var rows = new List<FeedRow>
        {
            new(new DateTime(2023, 6, 29, 2, 0, 0, DateTimeKind.Utc), FeedKind.Reward, "XLM", 0.01m, "a", Value: 0.003m, ValueCurrency: "AUD", RewardType: "Interest"),
            new(new DateTime(2023, 7, 2, 2, 0, 0, DateTimeKind.Utc), FeedKind.Reward, "XLM", 0.01m, "b", Value: 0.003m, ValueCurrency: "AUD", RewardType: "Interest"),
            new(new DateTime(2023, 7, 3, 2, 0, 0, DateTimeKind.Utc), FeedKind.Reward, "XLM", 0.01m, "c", Value: 0.003m, ValueCurrency: "AUD", RewardType: "Interest"),
        };
        var grouped = FeedCsv.GroupRewards(new FeedResult(rows, [], []), "AUD");
        Assert.Equal(["b", "c"], Assert.Single(grouped.Rows).References);
        Assert.Single(grouped.LeftOut);
    }

    private sealed class FakePrices(decimal usd) : ICoinUsdPrices
    {
        public Task<decimal?> UsdPriceAsync(string coin, DateTime timeUtc, CancellationToken ct) => Task.FromResult<decimal?>(coin == "NOPE" ? null : usd);
    }

    [Fact]
    public async Task Values_stablecoins_as_usd_and_coins_at_their_price()
    {
        // 1 AUD = 0.65 USD
        ToPortfolioCurrency convert = (cur, amount, date) => Task.FromResult<decimal?>(cur == "USD" ? Math.Round(amount / 0.65m, 2) : null);
        var result = new FeedResult(
        [
            new FeedRow(Utc(2025, 4, 1), FeedKind.Swap, "BTC", 0.01m, "a", ToCoin: "USDT", ToQuantity: 650m),
            new FeedRow(Utc(2025, 4, 1), FeedKind.Reward, "SOL", 2m, "b"),
            new FeedRow(Utc(2025, 4, 1), FeedKind.Reward, "NOPE", 2m, "c"),
            new FeedRow(Utc(2025, 4, 1), FeedKind.Swap, "AUD", 100m, "d", ToCoin: "ETH", ToQuantity: 0.02m),
        ], [], []);
        var valued = await FeedCsv.ValueAsync(result, "AUD", convert, new FakePrices(130m), default);
        Assert.Equal(1000m, valued.Rows[0].Value);
        Assert.Equal(400m, valued.Rows[1].Value);
        Assert.Null(valued.Rows[2].Value);
        Assert.Equal(100m, valued.Rows[3].Value); // what was given was AUD
    }

    [Fact]
    public void CoinSpot_orders_aud_and_coin_markets()
    {
        var rows = new Dictionary<string, FeedRow>();
        var left = new List<FeedLeftOut>();
        CoinSpotFeed.Add(J("""{"id":"c1","coin":"BTC","market":"BTC/AUD","rate":100000,"amount":0.01,"total":1000,"solddate":"2025-05-01T01:00:00.000Z","audfeeExGst":9.09,"audGst":0.91,"audtotal":1010}"""), true, rows, left);
        CoinSpotFeed.Add(J("""{"id":"c2","coin":"ETH","market":"ETH/BTC","rate":0.03,"amount":2,"total":0.06,"solddate":"2025-05-02T01:00:00.000Z","audtotal":6000}"""), false, rows, left);
        Assert.Empty(left);
        var buy = rows["c1"];
        Assert.Equal((FeedKind.Buy, 100000m, 10m), (buy.Kind, buy.Price!.Value, buy.Fee));
        var swap = rows["c2"];
        Assert.Equal((FeedKind.Swap, "ETH", 2m, "BTC", 0.06m, 6000m), (swap.Kind, swap.Coin, swap.Quantity, swap.ToCoin!, swap.ToQuantity!.Value, swap.Value!.Value));
    }

    [Fact]
    public void Swyftx_filled_orders_only()
    {
        var assets = new Dictionary<int, string> { [1] = "AUD", [3] = "BTC" };
        var rows = new List<FeedRow>();
        var left = new List<FeedLeftOut>();
        SwyftxFeed.Read(J("""{"orderUuid":"ord_1","order_type":1,"primary_asset":1,"secondary_asset":3,"status":4,"updated_time":1746061200000,"amount":0.02,"total":2000,"audValue":2000,"feeAudValue":12}"""), assets, rows, left);
        SwyftxFeed.Read(J("""{"orderUuid":"ord_2","order_type":3,"primary_asset":1,"secondary_asset":3,"status":6,"updated_time":1746061200000,"amount":0,"total":0}"""), assets, rows, left);
        var r = Assert.Single(rows);
        Assert.Equal((FeedKind.Buy, "BTC", 0.02m, 100000m, 12m), (r.Kind, r.Coin, r.Quantity, r.Price!.Value, r.Fee));
        Assert.Empty(left);
    }

    [Fact]
    public void Coinbase_buy_convert_reward_and_send()
    {
        var txs = new List<(string, JsonElement)>
        {
            ("BTC", J("""{"id":"t1","type":"buy","status":"completed","created_at":"2025-01-02T03:04:05Z","amount":{"amount":"0.01","currency":"BTC"},"native_amount":{"amount":"1500.00","currency":"AUD"}}""")),
            ("BTC", J("""{"id":"t2","type":"trade","status":"completed","created_at":"2025-01-03T03:04:05Z","amount":{"amount":"-0.005","currency":"BTC"},"native_amount":{"amount":"-760.00","currency":"AUD"},"trade":{"id":"tr9"}}""")),
            ("ETH", J("""{"id":"t3","type":"trade","status":"completed","created_at":"2025-01-03T03:04:05Z","amount":{"amount":"0.2","currency":"ETH"},"native_amount":{"amount":"755.00","currency":"AUD"},"trade":{"id":"tr9"}}""")),
            ("ETH", J("""{"id":"t4","type":"staking_reward","status":"completed","created_at":"2025-01-04T03:04:05Z","amount":{"amount":"0.0001","currency":"ETH"},"native_amount":{"amount":"0.40","currency":"AUD"}}""")),
            ("ETH", J("""{"id":"t5","type":"send","status":"completed","created_at":"2025-01-05T03:04:05Z","amount":{"amount":"-0.1","currency":"ETH"},"native_amount":{"amount":"-380","currency":"AUD"}}""")),
        };
        var (rows, left) = CoinbaseFeed.Read(txs);
        Assert.Empty(left);
        Assert.Equal(3, rows.Count);
        Assert.Equal((FeedKind.Buy, 150000m), (rows[0].Kind, rows[0].Price!.Value));
        Assert.Equal((FeedKind.Swap, "BTC", 0.005m, "ETH", 0.2m, 755m), (rows[1].Kind, rows[1].Coin, rows[1].Quantity, rows[1].ToCoin!, rows[1].ToQuantity!.Value, rows[1].Value!.Value));
        Assert.Equal(FeedKind.Reward, rows[2].Kind);
    }

    [Fact]
    public void Coinbase_jwt_is_es256_signed_with_the_key()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = ec.ExportECPrivateKeyPem();
        var signer = CoinbaseFeed.Signer.Create(new ExchangeCredentials("organizations/o/apiKeys/k", pem.Replace("\n", "\\n")));
        var jwt = signer.Jwt("GET", "api.coinbase.com/v2/accounts").Split('.');
        static byte[] B(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/').PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
        var payload = JsonDocument.Parse(B(jwt[1])).RootElement;
        Assert.Equal("GET api.coinbase.com/v2/accounts", payload.GetProperty("uri").GetString());
        Assert.Equal("cdp", payload.GetProperty("iss").GetString());
        Assert.True(ec.VerifyData(Encoding.ASCII.GetBytes(jwt[0] + "." + jwt[1]), B(jwt[2]), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    [Fact]
    public void Binance_usdt_trade_is_a_swap_and_aud_convert_a_buy()
    {
        var rows = new Dictionary<string, FeedRow>();
        BinanceFeed.AddTrade(J("""{"symbol":"BTCUSDT","id":5,"price":"60000","qty":"0.01","quoteQty":"600","commission":"0.0001","commissionAsset":"BNB","time":1717200000000,"isBuyer":true}"""), "BTCUSDT", "BTC", "USDT", rows);
        BinanceFeed.AddConvert(J("""{"orderId":"9","orderStatus":"SUCCESS","fromAsset":"AUD","fromAmount":"300","toAsset":"ETH","toAmount":"0.06","createTime":1717200000000}"""), rows);
        var swap = rows["BTCUSDT-5"];
        Assert.Equal((FeedKind.Swap, "USDT", 600m, "BTC", 0.01m), (swap.Kind, swap.Coin, swap.Quantity, swap.ToCoin!, swap.ToQuantity!.Value));
        var buy = rows["convert-9"];
        Assert.Equal((FeedKind.Buy, "ETH", 5000m), (buy.Kind, buy.Coin, buy.Price!.Value));
    }
}
