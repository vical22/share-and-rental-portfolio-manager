// COU addition (see cou/README.md): Westpac Online Investing cash account transactions (Transactions.csv).
// One line per cash movement; trades are the Type "Contract" lines, written in Detail as "B 10 CSL @ 201.500000".
using System.Text.RegularExpressions;

namespace PortfolioManager.Core.Imports;

public static partial class BrokerCsv
{
    public const string Westpac = "westpac";

    // A property, not a field: Formats (in BrokerCsv.cs) reads it, and field order across partial files isn't fixed
    internal static BrokerFormat WestpacFormat => new(Westpac, "Westpac Online Investing",
        "In Westpac Online Investing, open the cash account's Transactions, pick the date range and download CSV (Transactions.csv: Date, Reference, Type, Detail, Debit, Credit, Balance). " +
        "Only the Contract lines are trades; the brokerage is the settled Debit/Credit less units x price. All trades are taken as ASX in AUD, on the Contract line's date. Receipts, payments and other cash lines are left out.");

    /// <summary>True when the header row is Westpac's cash account transactions.</summary>
    internal static bool LooksLikeWestpac(IReadOnlyList<string> cleaned) =>
        cleaned.Contains("detail") && cleaned.Contains("debit") && cleaned.Contains("credit") && cleaned.Contains("balance") && cleaned.Contains("reference");

    private static readonly Regex WestpacDetail = new(@"^\s*(B|S|BUY|SELL)\s+([\d,]+(?:\.\d+)?)\s+([A-Z0-9.]+)\s+@\s+\$?([\d,]+(?:\.\d+)?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Contract lines only. Amounts are AUD; Debit is a buy's total paid, Credit a sale's net proceeds.</summary>
    public static ImportPreview<ShareTradeRow> ParseWestpac(string text, DateTime today, string defaultCurrency = "AUD")
    {
        var all = CsvImport.Lines(text).ToList();
        List<string>? header = null;
        var start = -1;
        for (var i = 0; i < Math.Min(all.Count, 30) && header is null; i++)
        {
            var cols = CsvImport.Split(all[i].Text).Select(Clean).ToList();
            if (LooksLikeWestpac(cols))
                (header, start) = (cols, i + 1);
        }
        if (header is null)
            return ImportPreview<ShareTradeRow>.Failed("This doesn't look like Westpac Online Investing's Transactions.csv (it should have Date, Reference, Type, Detail, Debit, Credit and Balance columns).");
        int Col(string name) => header.IndexOf(name);
        int date = Col("date"), typeCol = Col("type"), detail = Col("detail"), debit = Col("debit"), credit = Col("credit"), reference = Col("reference");
        static string At(IReadOnlyList<string> f, int i) => i >= 0 && i < f.Count ? f[i].Trim() : "";

        var lines = new List<ParsedLine<ShareTradeRow>>();
        foreach (var (number, line) in all.Skip(start))
        {
            var f = CsvImport.Split(line);
            if (f.All(x => x.Trim().Length == 0))
                continue;
            if (lines.Count >= CsvImport.MaxLines)
                return ImportPreview<ShareTradeRow>.Failed($"The file has more than {CsvImport.MaxLines:N0} lines; split it into smaller files.");

            var kind = At(f, typeCol);
            var m = WestpacDetail.Match(At(f, detail));
            if (!kind.Equals("Contract", StringComparison.OrdinalIgnoreCase))
            {
                // Cash lines are not trades. Anything else that reads like a trade (a cancellation, say) is shown so it can be checked.
                if (m.Success)
                    lines.Add(new(number, line, null, [$"This is a \"{kind}\" line, not a Contract, so it's left out. Enter it by hand if it changes the holding."], []));
                continue;
            }
            if (!m.Success)
            {
                lines.Add(new(number, line, null, ["This Contract line's Detail isn't in the form \"B 10 CSL @ 201.50\", so it's left out."], []));
                continue;
            }

            var type = TradeType(m.Groups[1].Value);
            var qtyText = m.Groups[2].Value;
            var quantityOk = TryAmount(qtyText, out var quantity);
            var priceOk = TryAmount(m.Groups[4].Value, out var price);
            var sell = type == "Sell";
            decimal? net = TryAmount(At(f, sell ? credit : debit), out var n) && n != 0 ? Math.Abs(n) : null;
            decimal? fees = null;
            if (quantityOk && priceOk && net is { } total)
            {
                // The broker rounds the consideration to cents first, so the fee is the settled amount less that
                var gross = Math.Round(quantity * price, 2, MidpointRounding.AwayFromZero);
                var fee = sell ? gross - total : total - gross;
                fees = fee >= 0 ? fee : -1;
            }

            var t = new RawTrade(
                Date: At(f, date), Type: type, Code: m.Groups[3].Value.ToUpperInvariant(), Market: "ASX", Name: "",
                Quantity: quantityOk ? Math.Abs(quantity) : null, QuantityText: qtyText,
                Price: priceOk ? price : null, Fees: fees ?? 0, Gross: null, Net: null,
                Currency: "AUD", Rate: "", Reference: At(f, reference));
            var built = Build(number, line, t, today, defaultCurrency, "ASX", "Westpac Online Investing");
            if (built.Value is not null && net is null)
                built = built with { Warnings = [.. built.Warnings, "The line has no settled amount in the Debit/Credit column, so brokerage is taken as 0."] };
            lines.Add(built);
        }
        return lines.Count == 0 ? ImportPreview<ShareTradeRow>.Failed("The file has no Contract (buy or sell) lines in it.") : new(lines);
    }
}
