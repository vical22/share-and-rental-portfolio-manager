using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PortfolioManager.Core.Crypto;
using PortfolioManager.Core.Crypto.Feeds;
using PortfolioManager.Core.Trades;
using Xunit;

namespace PortfolioManager.Tests;

// COU: BTC Markets API v3 feed
public class BtcMarketsFeedTests
{
    private static readonly DateTime Today = new(2026, 12, 11);
    private static List<JsonElement> J(string json) => JsonDocument.Parse(json).RootElement.EnumerateArray().Select(e => e.Clone()).ToList();

    private static CryptoPreview RoundTrip(IReadOnlyList<FeedRow> rows) =>
        CryptoExchangeCsv.Parse("headers", FeedCsv.Write(rows, "AUD", "BTC Markets"), Today, "AUD", "BTC Markets (API)");

    [Fact]
    public void Signature_is_hmac_sha512_of_method_path_and_timestamp_with_the_decoded_key()
    {
        var secret = Encoding.UTF8.GetBytes("not a real key, only for the test");
        using var hmac = new HMACSHA512(secret);
        var expected = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes("GET/v3/trades1700000000000")));
        Assert.Equal(expected, BtcMarketsFeed.Signature(secret, "GET", "/v3/trades", 1700000000000));
    }

    [Fact]
    public void Fills_of_one_order_are_one_buy_at_the_average_price_with_the_fees_added()
    {
        var rows = new List<FeedRow>();
        var left = new List<FeedLeftOut>();
        BtcMarketsFeed.ReadTrades(J("""
            [{"id":"2","marketId":"BTC-AUD","timestamp":"2025-03-01T02:00:05.000000Z","price":"100000","amount":"0.01","side":"Bid","fee":"8.5","orderId":"77","liquidityType":"Taker","valueInQuoteAsset":"1000"},
             {"id":"1","marketId":"BTC-AUD","timestamp":"2025-03-01T02:00:01.000000Z","price":"90000","amount":"0.01","side":"Bid","fee":"7.65","orderId":"77","liquidityType":"Taker","valueInQuoteAsset":"900"}]
            """), rows, left);
        Assert.Empty(left);
        var buy = Assert.Single(rows);
        Assert.Equal(FeedKind.Buy, buy.Kind);
        Assert.Equal(0.02m, buy.Quantity);
        Assert.Equal(95000m, buy.Price);
        Assert.Equal(16.15m, buy.Fee);
        Assert.Equal(["trade-1", "trade-2"], buy.References);

        var line = Assert.Single(RoundTrip(rows).Lines);
        Assert.True(line.IsValid, string.Join("; ", line.Errors));
        Assert.Equal(TradeType.Buy, line.Row!.Trade!.Type);
        Assert.Equal("BTC-AUD", line.Row.Trade.Code);
        Assert.Equal(16.15m, line.Row.Trade.Brokerage);
    }

    [Fact]
    public void Ask_is_a_sale_and_an_unknown_side_is_left_out()
    {
        var rows = new List<FeedRow>();
        var left = new List<FeedLeftOut>();
        BtcMarketsFeed.ReadTrades(J("""
            [{"id":"5","marketId":"XRP-AUD","timestamp":"2025-04-01T01:00:00Z","price":"0.67","amount":"100","side":"Ask","fee":"0.57","orderId":"9"},
             {"id":"6","marketId":"XRP-AUD","timestamp":"2025-04-01T01:00:00Z","price":"0.67","amount":"1","side":"Sideways","fee":"0","orderId":"10"}]
            """), rows, left);
        var sale = Assert.Single(rows);
        Assert.Equal(FeedKind.Sell, sale.Kind);
        Assert.Equal(67m, sale.Value);
        Assert.Single(left);
    }

    [Fact]
    public void Coin_priced_market_is_a_swap_and_its_fee_a_sale_of_the_quote_coin()
    {
        var rows = new List<FeedRow>();
        BtcMarketsFeed.ReadTrades(J("""
            [{"id":"8","marketId":"ETH-BTC","timestamp":"2025-05-01T01:00:00Z","price":"0.025","amount":"2","side":"Bid","fee":"0.0001","orderId":"11"}]
            """), rows, []);
        Assert.Equal(2, rows.Count);
        var swap = rows.Single(r => r.Kind == FeedKind.Swap);
        Assert.Equal(("BTC", 0.05m, "ETH", 2m), (swap.Coin, swap.Quantity, swap.ToCoin!, swap.ToQuantity!.Value));
        var fee = rows.Single(r => r.IsFee);
        Assert.Equal(("BTC", 0.0001m), (fee.Coin, fee.Quantity));
    }

    [Fact]
    public void Transfers_rewards_and_conversions_are_read_and_the_rest_left_out()
    {
        var rows = new List<FeedRow>();
        var left = new List<FeedLeftOut>();
        BtcMarketsFeed.ReadTransfers(J("""
            [{"id":"1","assetName":"AUD","amount":"500","type":"Deposit","creationTime":"2025-01-01T00:00:00Z","status":"Complete","fee":"0"},
             {"id":"2","assetName":"BTC","amount":"0.3","type":"Withdraw","creationTime":"2025-01-02T00:00:00Z","status":"Complete","fee":"0.0001","paymentDetail":{"txId":"abc","address":"bc1qxyz"}},
             {"id":"3","assetName":"BTC","amount":"0.1","type":"Withdraw","creationTime":"2025-01-03T00:00:00Z","status":"Pending Authorization","fee":"0"},
             {"id":"4","assetName":"BTC","amount":"0.1","type":"Withdraw","creationTime":"2025-01-03T00:00:00Z","status":"Cancelled","fee":"0"},
             {"id":"5","assetName":"ETH","amount":"0.002","type":"Reward","creationTime":"2025-01-04T00:00:00Z","status":"Complete","description":"ETH staking reward"},
             {"id":"6","assetName":"BTC","amount":"0.01","type":"Buy Transfer","creationTime":"2025-01-05T00:00:00Z","status":"Complete","description":"?"},
             {"id":"7","assetName":"ETH","amount":"1","type":"Convert Out","creationTime":"2025-01-06T00:00:00Z","status":"Complete"},
             {"id":"8","assetName":"BTC","amount":"0.03","type":"Convert In","creationTime":"2025-01-06T00:00:01Z","status":"Complete"},
             {"id":"9","assetName":"AUD","amount":"1000","type":"Convert Out","creationTime":"2025-01-07T00:00:00Z","status":"Complete"},
             {"id":"10","assetName":"SOL","amount":"4","type":"Convert In","creationTime":"2025-01-07T00:00:00Z","status":"Complete"},
             {"id":"11","assetName":"XRP","amount":"50","type":"Deposit","creationTime":"2025-01-08T00:00:00Z","status":"Complete","fee":"0"}]
            """), rows, left);

        var send = rows.Single(r => r.Kind == FeedKind.TransferOut);
        Assert.Equal(("BTC", 0.3m, 0.0001m, "bc1qxyz", "abc"), (send.Coin, send.Quantity, send.CoinFee, send.Address!, send.TxId!));
        Assert.Contains(rows, r => r.IsFee && r.Coin == "BTC" && r.Quantity == 0.0001m);
        Assert.Contains(rows, r => r.Kind == FeedKind.TransferIn && r.Coin == "XRP" && r.Quantity == 50m);
        var reward = rows.Single(r => r.Kind == FeedKind.Reward);
        Assert.Equal(("ETH", "Staking reward"), (reward.Coin, reward.RewardType));
        var swap = rows.Single(r => r.Kind == FeedKind.Swap);
        Assert.Equal(("ETH", 1m, "BTC", 0.03m), (swap.Coin, swap.Quantity, swap.ToCoin!, swap.ToQuantity!.Value));
        Assert.Equal(["transfer-7", "transfer-8"], swap.References);
        var buy = rows.Single(r => r.Kind == FeedKind.Buy);
        Assert.Equal(("SOL", 4m, 250m, 1000m), (buy.Coin, buy.Quantity, buy.Price!.Value, buy.Value!.Value));
        Assert.DoesNotContain(rows, r => r.Coin == "AUD");

        Assert.Equal(2, left.Count); // the pending withdrawal and the Buy Transfer; the cancelled one is dropped quietly
        Assert.Contains(left, l => l.Why.Contains("Pending Authorization"));
        Assert.Contains(left, l => l.What.Contains("Buy Transfer"));
    }

    [Fact]
    public async Task Bad_private_key_is_a_message_not_a_crash()
    {
        var feed = new BtcMarketsFeed(new HttpClient(new FakeBtcMarkets(1, olderWith: "before")));
        var ex = await Assert.ThrowsAsync<ExchangeFeedException>(() => feed.FetchAsync(new ExchangeCredentials("k", "not base64!"), DateTime.MinValue, default));
        Assert.Contains("private key", ex.Message);
    }

    [Theory]
    [InlineData("before")] // as BTC Markets' docs describe it
    [InlineData("after")]  // the other way round, as Coinbase Pro's identical scheme works
    public async Task Every_page_is_read_whichever_way_the_cursors_run(string olderWith)
    {
        var server = new FakeBtcMarkets(450, olderWith);
        var feed = new BtcMarketsFeed(new HttpClient(server));
        var all = await feed.ListAsync("k", [1, 2, 3], "/v3/trades", "timestamp", DateTime.MinValue, default);
        Assert.Equal(450, all.Count);
        Assert.Equal(450, all.Select(a => a.GetProperty("id").GetString()).Distinct().Count());
        Assert.All(server.Requests, r => Assert.True(r.Headers.Contains("BM-AUTH-SIGNATURE") && r.Headers.Contains("BM-AUTH-TIMESTAMP")));
    }

    [Fact]
    public async Task Paging_stops_at_the_start_date()
    {
        var server = new FakeBtcMarkets(1000, "before");
        var feed = new BtcMarketsFeed(new HttpClient(server));
        // id n is n hours after the base time; from id 700 on is the newest 301
        var all = await feed.ListAsync("k", [1], "/v3/trades", "timestamp", FakeBtcMarkets.Base.AddHours(700), default);
        Assert.True(all.Count < 1000);
        Assert.Contains(all, a => a.GetProperty("id").GetString() == "700");
    }

    /// <summary>A trade list of ids 1..n (id n newest, one an hour), newest first, paged like BTC Markets.</summary>
    private sealed class FakeBtcMarkets(int count, string olderWith) : HttpMessageHandler
    {
        public static readonly DateTime Base = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var q = (request.RequestUri!.Query.TrimStart('?')).Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Split('=')).ToDictionary(p => p[0], p => p[1]);
            var limit = int.Parse(q["limit"], CultureInfo.InvariantCulture);
            var newerWith = olderWith == "before" ? "after" : "before";
            IEnumerable<int> ids = Enumerable.Range(1, count).Reverse();
            if (q.TryGetValue(olderWith, out var o))
                ids = ids.Where(i => i < int.Parse(o, CultureInfo.InvariantCulture));
            else if (q.TryGetValue(newerWith, out var n))
                ids = ids.Where(i => i > int.Parse(n, CultureInfo.InvariantCulture)).Reverse().Take(limit).Reverse();
            var page = ids.Take(limit).ToList();
            var json = "[" + string.Join(",", page.Select(i =>
                $$"""{"id":"{{i}}","marketId":"BTC-AUD","timestamp":"{{Base.AddHours(i):yyyy-MM-ddTHH:mm:ss}}.000000Z","price":"1","amount":"1","side":"Bid","fee":"0","orderId":"{{i}}"}""")) + "]";
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            if (page.Count > 0)
            {
                // The header named for the older direction holds the oldest id on the page; the other, the newest
                response.Headers.Add(olderWith == "before" ? "BM-BEFORE" : "BM-AFTER", page[^1].ToString(CultureInfo.InvariantCulture));
                response.Headers.Add(olderWith == "before" ? "BM-AFTER" : "BM-BEFORE", page[0].ToString(CultureInfo.InvariantCulture));
            }
            return Task.FromResult(response);
        }
    }
}
