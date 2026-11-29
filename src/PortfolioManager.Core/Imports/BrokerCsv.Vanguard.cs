// COU addition (see cou/README.md): Vanguard Personal Investor trade export.
using System.Globalization;

namespace PortfolioManager.Core.Imports;

public static partial class BrokerCsv
{
    public const string Vanguard = "vanguard";

    // A property, not a field: Formats (in BrokerCsv.cs) reads it, and field order across partial files isn't fixed
    internal static BrokerFormat VanguardFormat => new(Vanguard, "Vanguard Personal Investor",
        "Transactions > Investment transactions, download as CSV (columns Account number, Investment, Product ID, Trade Date, Type, Unit Price, Quantity, Value). " +
        "The file has no brokerage column, so brokerage comes in as 0; add it on the trade if you were charged.");

    /// <summary>True when the header row is Vanguard's: it has Product ID, Trade Date and Unit Price.</summary>
    internal static bool LooksLikeVanguard(IReadOnlyList<string> cleaned) =>
        cleaned.Contains("product id") && cleaned.Contains("trade date") && cleaned.Contains("unit price");

    private static readonly string[] VanguardDateFormats = ["d-MMM-yy", "dd-MMM-yy", "d-MMM-yyyy", "dd-MMM-yyyy", "d/MM/yyyy", "dd/MM/yyyy", "yyyy-MM-dd"];

    /// <summary>
    /// Vanguard Personal Investor: Account number, Investment, Product ID, Product Type, Trade Date, Type, Unit Price,
    /// Quantity, Value. Investment is the name, Product ID the code, Type "Buy Trade" or "Sell Trade", Value is units times
    /// price (no brokerage). Dates are like 24-Sep-25. Lines that aren't buys or sells (distributions, cash) are left out.
    /// </summary>
    public static ImportPreview<ShareTradeRow> ParseVanguard(string text, DateTime today, string defaultCurrency, string defaultMarket)
    {
        var all = CsvImport.Lines(text).ToList();
        List<string>? header = null;
        var start = 0;
        for (var i = 0; i < Math.Min(all.Count, 30) && header is null; i++)
        {
            var cols = CsvImport.Split(all[i].Text).Select(Clean).ToList();
            if (LooksLikeVanguard(cols))
            {
                header = cols;
                start = i + 1;
            }
        }
        if (header is null)
            return ImportPreview<ShareTradeRow>.Failed(
                "This doesn't look like a Vanguard trades file (no Product ID, Trade Date and Unit Price columns).");

        int Index(params string[] names) => names.Select(n => header.IndexOf(n)).FirstOrDefault(i => i >= 0, -1);
        int date = Index("trade date"), type = Index("type", "transaction type"), code = Index("product id"),
            name = Index("investment", "investment name"), qty = Index("quantity", "units"), price = Index("unit price"),
            value = Index("value", "gross value"), fee = Index("brokerage", "fees", "fee"),
            currency = Index("currency"), market = Index("exchange", "market");

        var lines = new List<ParsedLine<ShareTradeRow>>();
        foreach (var (number, line) in all.Skip(start))
        {
            if (lines.Count >= CsvImport.MaxLines)
                return ImportPreview<ShareTradeRow>.Failed($"The file has more than {CsvImport.MaxLines:N0} lines; split it into smaller files.");
            var f = CsvImport.Split(line);
            string At(int i) => i >= 0 && i < f.Count ? f[i].Trim() : "";

            var codeText = At(code);
            if (codeText.Length == 0)
                continue;
            var side = TradeType(At(type));
            if (side is null)
                continue; // distributions, deposits, withdrawals

            var dateText = At(date);
            if (DateTime.TryParseExact(dateText, VanguardDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                dateText = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            var hasQty = TryAmount(At(qty), out var q);
            decimal fees = 0;
            if (fee >= 0 && At(fee).Length > 0)
                fees = TryAmount(At(fee), out var fv) ? Math.Abs(fv) : -1;
            var raw = new RawTrade(
                Date: dateText, Type: side, Code: codeText, Market: At(market), Name: At(name),
                Quantity: hasQty ? Math.Abs(q) : null, QuantityText: At(qty),
                Price: TryAmount(At(price), out var p) ? Math.Abs(p) : null,
                Fees: fees,
                Gross: TryAmount(At(value), out var g) ? Math.Abs(g) : null,
                Net: null,
                Currency: At(currency), Rate: "", Reference: "");
            lines.Add(Build(number, line, raw, today, defaultCurrency, defaultMarket, "Vanguard"));
        }
        return lines.Count == 0 ? ImportPreview<ShareTradeRow>.Failed("The file has no buys or sells in it.") : new(lines);
    }
}
