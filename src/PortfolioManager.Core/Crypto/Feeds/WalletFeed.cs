using System.Globalization;
using System.Net;
using System.Numerics;
using System.Text.Json;

namespace PortfolioManager.Core.Crypto.Feeds;

/// <summary>A blockchain a wallet can be read from, by its public address alone.</summary>
public sealed record WalletNetwork(string Id, string Name, string Coin, string AddressHelp);

/// <summary>
/// COU: a client's own wallet (a cold wallet such as a Ledger or Trezor, or any self-custody wallet), read from public
/// blockchain explorers with nothing but its public addresses: no key, nothing that can move the coins. Coins
/// arriving and leaving become transfers to follow up, so a send from an exchange can be matched with its arrival
/// here; the network fee on a send from the wallet is a sale of the fee coins at their value.
/// </summary>
public sealed class WalletFeed(string id, string label, WalletChains chains) : IExchangeFeed
{
    public static readonly IReadOnlyList<WalletNetwork> Networks =
    [
        new("bitcoin", "Bitcoin", "BTC", "Bitcoin addresses (bc1…, 3…, 1…), one per line. A hardware wallet uses a new address for each receive and for change, so list every address it has used (Ledger Live and Trezor Suite show them)."),
        new("ethereum", "Ethereum (ETH and ERC-20 tokens)", "ETH", "The wallet's Ethereum address (0x…). The same address holds ETH and its tokens."),
    ];

    public string Id => id;
    public string Name => label;
    public string KeyLabel => "Network";
    public string SecretLabel => "Public addresses";
    public string KeyHelp => "Only the wallet's public addresses are needed; never its recovery phrase or private key.";
    public string Limits => "Read from public blockchain explorers (mempool.space for Bitcoin, Blockscout for Ethereum). Coins in and out are transfers to follow up; a network fee on a send is a sale of the fee coins.";

    public Task<FeedResult> FetchAsync(ExchangeCredentials credentials, DateTime fromUtc, CancellationToken ct) =>
        chains.FetchAsync(credentials.Key, Addresses(credentials.Secret), fromUtc, ct);

    public static IReadOnlyList<string> Addresses(string text) =>
        text.Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();

    public static WalletNetwork? Network(string? id) => Networks.FirstOrDefault(n => n.Id == id);

    /// <summary>Null when the addresses fit the network, otherwise what's wrong.</summary>
    public static string? CheckAddresses(string network, IReadOnlyList<string> addresses)
    {
        if (addresses.Count == 0)
            return "Enter at least one public address.";
        if (addresses.Count > 200)
            return "Up to 200 addresses per wallet.";
        foreach (var a in addresses)
        {
            if (a.StartsWith("xpub", StringComparison.Ordinal) || a.StartsWith("ypub", StringComparison.Ordinal) || a.StartsWith("zpub", StringComparison.Ordinal))
                return "An extended public key (xpub/ypub/zpub) can't be read yet. List the wallet's addresses instead.";
            var ok = network switch
            {
                "bitcoin" => a.Length is >= 26 and <= 90 && (a.StartsWith("bc1", StringComparison.OrdinalIgnoreCase) || a[0] is '1' or '3'),
                "ethereum" => a.Length == 42 && a.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && a[2..].All(Uri.IsHexDigit),
                _ => false,
            };
            if (!ok)
                return $"\"{a}\" doesn't look like a {Network(network)?.Name ?? network} address.";
        }
        return null;
    }
}

/// <summary>COU: reads wallets' transactions from public explorers (mempool.space, Blockscout).</summary>
public sealed class WalletChains(HttpClient http)
{
    public static readonly Uri MempoolBase = new("https://mempool.space/api/");
    public static readonly Uri BlockscoutBase = new("https://eth.blockscout.com/api");

    public Task<FeedResult> FetchAsync(string network, IReadOnlyList<string> addresses, DateTime fromUtc, CancellationToken ct) => network switch
    {
        "bitcoin" => BitcoinAsync(addresses, fromUtc, ct),
        "ethereum" => EthereumAsync(addresses, fromUtc, ct),
        _ => throw new ExchangeFeedException($"The network \"{network}\" isn't one this page can read."),
    };

    // ---------- Bitcoin (mempool.space: 25 confirmed transactions a page, newest first) ----------

    private async Task<FeedResult> BitcoinAsync(IReadOnlyList<string> addresses, DateTime fromUtc, CancellationToken ct)
    {
        var txs = new Dictionary<string, JsonElement>();
        foreach (var address in addresses)
        {
            string? last = null;
            for (var page = 0; page < 400; page++)
            {
                var path = last is null ? $"address/{address}/txs/chain" : $"address/{address}/txs/chain/{last}";
                var list = (await GetAsync(new Uri(MempoolBase, path), ct)).Items().ToList();
                foreach (var tx in list)
                    txs.TryAdd(tx.Str("txid"), tx);
                if (list.Count < 25 || list[^1].Prop("status")?.Time("block_time") is { } t && t < fromUtc)
                    break;
                last = list[^1].Str("txid");
            }
        }
        var rows = Bitcoin(txs.Values, addresses, fromUtc);
        return new FeedResult(rows, [], [$"Read {txs.Count} Bitcoin transaction{(txs.Count == 1 ? "" : "s")} for {addresses.Count} address{(addresses.Count == 1 ? "" : "es")} from mempool.space."]);
    }

    /// <summary>
    /// Each transaction's effect on the wallet: coins from other addresses to the wallet's are a transfer in; coins
    /// the wallet spent beyond what came back as change are a transfer out, and when every input was the wallet's,
    /// the miner's fee is the wallet's too. A send to itself (consolidating) is just the fee.
    /// </summary>
    public static List<FeedRow> Bitcoin(IEnumerable<JsonElement> txs, IReadOnlyList<string> addresses, DateTime fromUtc)
    {
        var own = addresses.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = new List<FeedRow>();
        foreach (var tx in txs)
        {
            if (tx.Prop("status") is not { } status || status.Str("confirmed") != "true" || status.Time("block_time") is not { } t || t < fromUtc)
                continue;
            var vin = tx.Items("vin").Select(v => v.Prop("prevout")).Where(p => p is not null).Select(p => p!.Value).ToList();
            var vout = tx.Items("vout").ToList();
            long sent = vin.Where(p => own.Contains(p.Str("scriptpubkey_address"))).Sum(p => (long)(p.Dec("value") ?? 0));
            long received = vout.Where(o => own.Contains(o.Str("scriptpubkey_address"))).Sum(o => (long)(o.Dec("value") ?? 0));
            var txid = tx.Str("txid");
            if (sent == 0 && received > 0)
            {
                var from = vin.Select(p => p.Str("scriptpubkey_address")).FirstOrDefault(a => a.Length > 0);
                rows.AddRange(FeedRow.Transfer(t, false, "BTC", Btc(received), 0, txid, from, txid));
                continue;
            }
            if (sent == 0)
                continue;
            var allOurs = vin.All(p => own.Contains(p.Str("scriptpubkey_address")));
            var fee = allOurs ? (long)(tx.Dec("fee") ?? 0) : 0;
            var outgoing = sent - received - fee;
            var to = vout.Select(o => o.Str("scriptpubkey_address")).FirstOrDefault(a => a.Length > 0 && !own.Contains(a));
            if (outgoing > 0)
                rows.AddRange(FeedRow.Transfer(t, true, "BTC", Btc(outgoing), Btc(fee), txid, to, txid));
            else if (fee > 0)
                rows.Add(FeedRow.FeeSale(t, "BTC", Btc(fee), txid + ":fee", "network fee for moving BTC between the wallet's own addresses"));
        }
        return rows.OrderBy(r => r.TimeUtc).ToList();
    }

    private static decimal Btc(long sats) => sats / 100_000_000m;

    // ---------- Ethereum (Blockscout's Etherscan-style API) ----------

    private async Task<FeedResult> EthereumAsync(IReadOnlyList<string> addresses, DateTime fromUtc, CancellationToken ct)
    {
        var rows = new List<FeedRow>();
        var notes = new List<string>();
        foreach (var address in addresses)
        {
            var normal = await PagesAsync("txlist", address, ct);
            var internalTxs = await PagesAsync("txlistinternal", address, ct);
            var tokens = await PagesAsync("tokentx", address, ct);
            rows.AddRange(Ethereum(address, normal, internalTxs, tokens, fromUtc, out var spam));
            if (spam > 0)
                notes.Add($"{spam} token transfer{(spam == 1 ? "" : "s")} to {address[..10]}… looked like spam (no symbol, or a web address as the name) and were left out.");
        }
        notes.Add($"Read from Blockscout for {addresses.Count} address{(addresses.Count == 1 ? "" : "es")}.");
        return new FeedResult(rows.OrderBy(r => r.TimeUtc).ToList(), [], notes);
    }

    /// <summary>
    /// ETH sent or received (plain and internal transactions) and ERC-20 tokens. A send's gas is the wallet's fee,
    /// paid in ETH, so it's a sale of that ETH at its value; a failed transaction still costs its gas.
    /// </summary>
    public static List<FeedRow> Ethereum(string address, IEnumerable<JsonElement> normal, IEnumerable<JsonElement> internalTxs,
        IEnumerable<JsonElement> tokens, DateTime fromUtc, out int spam)
    {
        var me = address.ToLowerInvariant();
        var rows = new List<FeedRow>();
        bool Mine(string a) => a.Equals(me, StringComparison.OrdinalIgnoreCase);
        foreach (var tx in normal)
        {
            if (tx.Time("timeStamp") is not { } t || t < fromUtc)
                continue;
            var hash = tx.Str("hash");
            var value = Units(tx.Str("value"), 18);
            var failed = tx.Str("isError") == "1";
            if (Mine(tx.Str("from")))
            {
                var gas = Units(Mul(tx.Str("gasUsed"), tx.Str("gasPrice")), 18);
                if (value > 0 && !failed && !Mine(tx.Str("to")))
                    rows.AddRange(FeedRow.Transfer(t, true, "ETH", value, gas, hash, tx.Str("to"), hash));
                else if (gas > 0)
                    rows.Add(FeedRow.FeeSale(t, "ETH", gas, hash + ":fee", failed ? "gas for a failed transaction" : "gas for a contract call or token transfer"));
            }
            else if (Mine(tx.Str("to")) && value > 0 && !failed)
                rows.AddRange(FeedRow.Transfer(t, false, "ETH", value, 0, hash, tx.Str("from"), hash));
        }
        foreach (var tx in internalTxs)
        {
            if (tx.Time("timeStamp") is not { } t || t < fromUtc || tx.Str("isError") == "1")
                continue;
            var value = Units(tx.Str("value"), 18);
            var hash = tx.Str("hash");
            if (value > 0 && Mine(tx.Str("to")) && !Mine(tx.Str("from")))
                rows.AddRange(FeedRow.Transfer(t, false, "ETH", value, 0, $"{hash}:internal:{tx.Str("traceId", "index")}", tx.Str("from"), hash));
        }
        spam = 0;
        foreach (var tx in tokens)
        {
            if (tx.Time("timeStamp") is not { } t || t < fromUtc)
                continue;
            var symbol = tx.Str("tokenSymbol").Trim().ToUpperInvariant();
            var name = tx.Str("tokenName");
            if (symbol.Length is 0 or > 12 || symbol.Contains('.') || symbol.Contains(' ') || name.Contains("http", StringComparison.OrdinalIgnoreCase)
                || name.Contains(".com", StringComparison.OrdinalIgnoreCase) || name.Contains(".io", StringComparison.OrdinalIgnoreCase))
            {
                spam++;
                continue;
            }
            var decimals = int.TryParse(tx.Str("tokenDecimal"), out var d) ? d : 18;
            var qty = Units(tx.Str("value"), decimals);
            var hash = tx.Str("hash");
            var reference = $"{hash}:{symbol}:{tx.Str("logIndex", "transactionIndex")}";
            if (qty <= 0)
                continue;
            if (Mine(tx.Str("from")) && !Mine(tx.Str("to")))
                rows.AddRange(FeedRow.Transfer(t, true, symbol, qty, 0, reference, tx.Str("to"), hash));
            else if (Mine(tx.Str("to")) && !Mine(tx.Str("from")))
                rows.AddRange(FeedRow.Transfer(t, false, symbol, qty, 0, reference, tx.Str("from"), hash));
        }
        return rows;
    }

    private async Task<List<JsonElement>> PagesAsync(string action, string address, CancellationToken ct)
    {
        var all = new List<JsonElement>();
        for (var page = 1; page <= 10; page++)
        {
            var doc = await GetAsync(new Uri($"{BlockscoutBase}?module=account&action={action}&address={address}&sort=asc&page={page}&offset=1000"), ct);
            var items = doc.Items("result").ToList();
            all.AddRange(items);
            if (items.Count < 1000)
                break;
        }
        return all;
    }

    private async Task<JsonElement> GetAsync(Uri uri, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var response = await http.GetAsync(uri, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 4)
            {
                await Task.Delay(TimeSpan.FromSeconds(10 * (attempt + 1)), ct);
                continue;
            }
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
                throw new ExchangeFeedException($"{uri.Host} didn't recognise an address ({Json.Snippet(text)}). Check the addresses and the network.", response.StatusCode);
            if (!response.IsSuccessStatusCode)
                throw new ExchangeFeedException($"{uri.Host} answered {(int)response.StatusCode}: {Json.Snippet(text)}", response.StatusCode);
            try { return JsonDocument.Parse(text).RootElement.Clone(); }
            catch (JsonException) { throw new ExchangeFeedException($"{uri.Host} answered with something that isn't JSON: {Json.Snippet(text)}"); }
        }
    }

    /// <summary>An integer amount in the coin's smallest unit (wei) as coins, kept to 18 decimal places.</summary>
    public static decimal Units(string raw, int decimals)
    {
        if (!BigInteger.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0)
            return 0;
        var scale = BigInteger.Pow(10, decimals);
        var whole = BigInteger.DivRem(n, scale, out var rest);
        if (whole > new BigInteger(decimal.MaxValue / 10))
            return 0;
        var keep = Math.Min(decimals, 18);
        var frac = decimals > keep ? rest / BigInteger.Pow(10, decimals - keep) : rest;
        return (decimal)whole + (decimal)frac / (decimal)BigInteger.Pow(10, keep);
    }

    private static string Mul(string a, string b) =>
        BigInteger.TryParse(a, out var x) && BigInteger.TryParse(b, out var y) ? (x * y).ToString(CultureInfo.InvariantCulture) : "0";
}
