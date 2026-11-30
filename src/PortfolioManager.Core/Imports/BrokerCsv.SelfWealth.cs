// COU addition (see cou/README.md): SelfWealth cash reports (CashReport_<name>_<from>_<to>.csv), one file per cash account:
// the AUD account (ASX trades) and the USD account (US trades).
using System.Text.RegularExpressions;

namespace PortfolioManager.Core.Imports;

public static partial class BrokerCsv
{
    public const string SelfWealthAud = "selfwealth-aud";
    public const string SelfWealthUsd = "selfwealth-usd";

    /// <summary>In the warning on a US trade whose exchange the file doesn't give (SelfWealth USD, Moomoo); UsListingLookup looks those up.</summary>
    public const string UsExchangeGuess = "so this is on NASDAQ";

    // Properties, not fields: Formats (in BrokerCsv.cs) reads them, and field order across partial files isn't fixed
    internal static BrokerFormat SelfWealthAudFormat => new(SelfWealthAud, "SelfWealth cash report, AUD (ASX)",
        "Reports > Cash report for the AUD account, all dates, download as CSV (CashReport_<name>_<from>_<to>.csv: TransactionDate, Comment, Credit, Debit, Balance). " +
        "Lines like \"Order 14: Buy 88 CKF @ $10.61\" are the trades; an order filled in several parts on one day comes in as one trade at the average price, " +
        "with the order's brokerage. Deposits, transfers to USD and fees are left out.");

    internal static BrokerFormat SelfWealthUsdFormat => new(SelfWealthUsd, "SelfWealth cash report, USD (US shares)",
        "Reports > Cash report for the USD account, all dates, download as CSV (same layout as the AUD one). " +
        "Each order comes in as one trade in USD, with brokerage plus exchange fees; the exchange rate is the FX close for the trade date. " +
        "Dividends, withholding tax and transfers are left out. The file doesn't say which US exchange, so trades come in on NASDAQ with a note to check it.");

    /// <summary>True when the header row is a SelfWealth cash report's: TransactionDate, Comment, Credit, Debit, Balance.</summary>
    internal static bool LooksLikeSelfWealthCash(IReadOnlyList<string> cleaned) =>
        cleaned.Count >= 5 && cleaned[0] == "transactiondate" && cleaned[1] == "comment" && cleaned.Contains("credit") && cleaned.Contains("debit");

    /// <summary>
    /// Which account a cash report is for. A transfer line says it: the sending account writes "Estimate"
    /// ("Transfer 5,000.00 AUD to USD. Estimate 1 AUD = ..." is the AUD account), the receiving one doesn't
    /// ("Transfer 5,000.00 AUD TO USD. 1 AUD = ..." is the USD account). With no transfers, dividends or
    /// exchange fees mean USD (SelfWealth's AUD report has neither); anything else is AUD.
    /// </summary>
    public static string SelfWealthCashAccount(string text)
    {
        foreach (var (_, line) in CsvImport.Lines(text))
        {
            var m = SelfWealthTransfer().Match(line);
            if (m.Success)
                return (m.Groups["est"].Success ? m.Groups["from"].Value : m.Groups["to"].Value).ToUpperInvariant() == "USD" ? SelfWealthUsd : SelfWealthAud;
        }
        return text.Contains("CASHDIV", StringComparison.OrdinalIgnoreCase) || text.Contains("Exchange Fees", StringComparison.OrdinalIgnoreCase)
            ? SelfWealthUsd
            : SelfWealthAud;
    }

    /// <summary>
    /// A SelfWealth cash report: each fill is "Order 14: Buy 21 CKF @ $10.61" with its amount in Debit (buy) or Credit (sale), and the
    /// order's costs are separate lines, "Order 14: Brokerage BUY CKF" and (US) "Order 75: Exchange Fees SELL GOOG". Fills of one order
    /// on one day are added together: the price is the total over the units, so it's exact. The order's costs go on its first trade.
    /// </summary>
    public static ImportPreview<ShareTradeRow> ParseSelfWealthCash(string text, DateTime today, bool usd, string defaultCurrency = "AUD")
    {
        var all = CsvImport.Lines(text).ToList();
        int date = -1, comment = -1, credit = -1, debit = -1, start = -1;
        for (var i = 0; i < Math.Min(all.Count, 30) && start < 0; i++)
        {
            var cols = CsvImport.Split(all[i].Text).Select(Clean).ToList();
            if (!LooksLikeSelfWealthCash(cols))
                continue;
            (date, comment, credit, debit, start) = (0, 1, cols.IndexOf("credit"), cols.IndexOf("debit"), i + 1);
        }
        if (start < 0)
            return ImportPreview<ShareTradeRow>.Failed(
                "This doesn't look like a SelfWealth cash report (no TransactionDate, Comment, Credit, Debit, Balance header). Download the cash report as CSV.");
        var otherAccount = SelfWealthCashAccount(text) == (usd ? SelfWealthAud : SelfWealthUsd);

        var orders = new List<SelfWealthOrder>();
        var costs = new Dictionary<string, (decimal Amount, bool Ok)>();
        foreach (var (number, line) in all.Skip(start))
        {
            var f = CsvImport.Split(line);
            string At(int i) => i >= 0 && i < f.Count ? f[i].Trim() : "";
            var text1 = At(comment);

            var cost = SelfWealthCost().Match(text1);
            if (cost.Success)
            {
                var key = cost.Groups["order"].Value;
                var ok = TryAmount(At(debit), out var d);
                var (sum, allOk) = costs.GetValueOrDefault(key, (0m, true));
                costs[key] = (sum + (ok ? Math.Abs(d) : 0), allOk && ok);
                continue;
            }
            var fill = SelfWealthFill().Match(text1);
            if (!fill.Success)
                continue; // deposits, transfers, dividends, subscriptions

            var side = TradeType(fill.Groups["side"].Value)!;
            var code = fill.Groups["code"].Value.ToUpperInvariant();
            var day = ReadDate(At(date));
            var orderNo = fill.Groups["order"].Value;
            var group = orders.FirstOrDefault(o => o.Order == orderNo && o.Side == side && o.Code == code && o.Day == day);
            if (group is null)
                orders.Add(group = new SelfWealthOrder(orderNo, side, code, day, At(date), number));
            group.Lines.Add(line);
            group.QuantityOk &= TryAmount(fill.Groups["qty"].Value, out var q);
            group.Quantity += q;
            // The cash amount is exact; the price in the comment is the fallback
            if (TryAmount(At(side == "Buy" ? debit : credit), out var amount) && amount != 0)
                group.Gross += Math.Abs(amount);
            else if (TryAmount(fill.Groups["price"].Value, out var p))
                group.Gross += Math.Round(p * q, 2, MidpointRounding.AwayFromZero);
            else
                group.GrossOk = false;
        }

        var source = usd ? "SelfWealth (USD cash report)" : "SelfWealth (AUD cash report)";
        var lines = new List<ParsedLine<ShareTradeRow>>();
        var costed = new HashSet<string>();
        foreach (var o in orders)
        {
            if (lines.Count >= CsvImport.MaxLines)
                return ImportPreview<ShareTradeRow>.Failed($"The file has more than {CsvImport.MaxLines:N0} lines; split it into smaller files.");
            decimal fees = 0;
            if (costed.Add(o.Order) && costs.TryGetValue(o.Order, out var c))
                fees = c.Ok ? c.Amount : -1;
            var raw = new RawTrade(
                Date: o.DateText, Type: o.Side, Code: o.Code, Market: usd ? "NASDAQ" : "ASX", Name: "",
                Quantity: o.QuantityOk ? o.Quantity : null, QuantityText: o.Quantity.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Price: null, Fees: fees, Gross: o.GrossOk && o.Gross > 0 ? o.Gross : null, Net: null,
                Currency: usd ? "USD" : "AUD", Rate: "", Reference: $"Order {o.Order}");
            var shown = o.Lines.Count == 1
                ? o.Lines[0]
                : $"Order {o.Order}: {o.Side} {o.Quantity:0.######} {o.Code}, {o.Lines.Count} fills added together";
            var built = Build(o.FirstLine, shown, raw, today, defaultCurrency, usd ? "NASDAQ" : "ASX", source);
            var warnings = built.Warnings.ToList();
            if (usd && built.Value is not null)
                warnings.Add("SelfWealth's file doesn't say which US exchange, so this is on NASDAQ. If it trades on NYSE (or NYSE Arca), change the exchange on the trade after importing.");
            if (otherAccount)
                warnings.Add(usd
                    ? "This file looks like the AUD account's cash report, but the USD format was picked."
                    : "This file looks like the USD account's cash report, but the AUD format was picked.");
            lines.Add(built with { Warnings = warnings });
        }
        return lines.Count == 0 ? ImportPreview<ShareTradeRow>.Failed("The file has no buys or sells in it.") : new(lines);
    }

    private sealed class SelfWealthOrder(string order, string side, string code, DateTime? day, string dateText, int firstLine)
    {
        public string Order { get; } = order;
        public string Side { get; } = side;
        public string Code { get; } = code;
        public DateTime? Day { get; } = day;
        public string DateText { get; } = dateText;
        public int FirstLine { get; } = firstLine;
        public List<string> Lines { get; } = [];
        public decimal Quantity { get; set; }
        public bool QuantityOk { get; set; } = true;
        public decimal Gross { get; set; }
        public bool GrossOk { get; set; } = true;
    }

    [GeneratedRegex(@"^Order\s+(?<order>\d+):\s+(?<side>Buy|Sell)\s+(?<qty>[\d,]+(?:\.\d+)?)\s+(?<code>[A-Z0-9.]{1,12})\s+@\s+\$?(?<price>[\d,]*\.?\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex SelfWealthFill();

    [GeneratedRegex(@"^Order\s+(?<order>\d+):\s+(?:Brokerage|Exchange\s+Fees?)\s+(?:BUY|SELL)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SelfWealthCost();

    [GeneratedRegex(@"Transfer\s+[\d,.]+\s+(?<from>[A-Z]{3})\s+to\s+(?<to>[A-Z]{3})\.\s+(?<est>Estimate\s+)?1\s+[A-Z]{3}\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex SelfWealthTransfer();
}
