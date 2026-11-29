// COU addition (see cou/README.md): Betashares Direct transaction export.
namespace PortfolioManager.Core.Imports;

public static partial class BrokerCsv
{
    public const string Betashares = "betashares";

    // A property, not a field: Formats (in BrokerCsv.cs) reads it, and field order across partial files isn't fixed
    internal static BrokerFormat BetasharesFormat => new(Betashares, "Betashares Direct",
        "Transactions, download as CSV (columns Effective Date, Activity Type, Gross, Symbol, Brokerage, Price, Quantity, Details). " +
        "Buys, sells and distribution reinvestments are imported; securities transferred in or out, distributions, deposits and withdrawals are left out. " +
        "Fractional units are rounded to 8 decimal places (on the running holding, so a holding sold in full ends at 0).");

    /// <summary>True when the header row is Betashares': it has Effective Date, Activity Type and Symbol.</summary>
    internal static bool LooksLikeBetashares(IReadOnlyList<string> cleaned) =>
        cleaned.Contains("effective date") && cleaned.Contains("activity type") && cleaned.Contains("symbol");

    /// <summary>
    /// Betashares Direct: Effective Date (29/06/2026), Activity Type, Gross ($, negative for a buy), Symbol (VAS:AU),
    /// Brokerage (usually blank), Price, Quantity (fractional, negative for a sale), Details.
    /// A distribution reinvestment is a purchase of units (it adds to the cost base), so it comes in as a buy.
    /// Securities transfers are left out: they move parcels already bought through another broker.
    /// </summary>
    public static ImportPreview<ShareTradeRow> ParseBetashares(string text, DateTime today, string defaultCurrency, string defaultMarket)
    {
        var all = CsvImport.Lines(text).ToList();
        List<string>? header = null;
        var start = 0;
        for (var i = 0; i < Math.Min(all.Count, 30) && header is null; i++)
        {
            var cols = CsvImport.Split(all[i].Text).Select(Clean).ToList();
            if (LooksLikeBetashares(cols))
            {
                header = cols;
                start = i + 1;
            }
        }
        if (header is null)
            return ImportPreview<ShareTradeRow>.Failed(
                "This doesn't look like a Betashares transactions file (no Effective Date, Activity Type and Symbol columns).");

        int date = header.IndexOf("effective date"), type = header.IndexOf("activity type"), gross = header.IndexOf("gross"),
            symbol = header.IndexOf("symbol"), fee = header.IndexOf("brokerage"), price = header.IndexOf("price"),
            qty = header.IndexOf("quantity");

        static decimal Round8(decimal d) => Math.Round(d, Validation.FormRules.UnitDecimals, MidpointRounding.AwayFromZero);
        var held = new Dictionary<string, decimal>();
        var lines = new List<ParsedLine<ShareTradeRow>>();
        foreach (var (number, line) in all.Skip(start))
        {
            if (lines.Count >= CsvImport.MaxLines)
                return ImportPreview<ShareTradeRow>.Failed($"The file has more than {CsvImport.MaxLines:N0} lines; split it into smaller files.");
            var f = CsvImport.Split(line);
            string At(int i) => i >= 0 && i < f.Count ? f[i].Trim() : "";

            var activity = At(type);
            var reinvestment = activity.Equals("Distribution reinvestment", StringComparison.OrdinalIgnoreCase);
            var side = reinvestment ? "Buy"
                : activity.Equals("Buy", StringComparison.OrdinalIgnoreCase) ? "Buy"
                : activity.Equals("Sell", StringComparison.OrdinalIgnoreCase) ? "Sell"
                : null;
            if (side is null || At(symbol).Length == 0)
                continue; // distributions, deposits, withdrawals, securities transfers

            // "VAS:AU" is code then country, the other way round from "ASX:VAS"
            var (code, market) = At(symbol).Split(':') is [var c, var country] && c.Length > 0
                ? (c, country.ToUpperInvariant() == "AU" ? "ASX" : country)
                : (At(symbol), "");

            // Units are rounded to 8 decimal places on the running holding, not line by line, so a holding sold in full
            // ends at exactly 0 instead of a few hundred-millionths of a unit either way
            var hasQty = TryAmount(At(qty), out var q);
            if (hasQty)
            {
                var signed = side == "Sell" ? -Math.Abs(q) : Math.Abs(q);
                var before = held.GetValueOrDefault(code.ToUpperInvariant());
                held[code.ToUpperInvariant()] = before + signed;
                q = Math.Abs(Round8(before + signed) - Round8(before));
            }
            decimal fees = 0;
            if (At(fee).Length > 0)
                fees = TryAmount(At(fee), out var fv) ? Math.Abs(fv) : -1;
            var raw = new RawTrade(
                Date: At(date), Type: side, Code: code, Market: market, Name: "",
                Quantity: hasQty ? q : null,
                QuantityText: At(qty),
                Price: TryAmount(At(price), out var p) ? Math.Abs(p) : null,
                Fees: fees,
                Gross: TryAmount(At(gross), out var g) ? Math.Abs(g) : null,
                Net: null,
                Currency: "", Rate: "", Reference: reinvestment ? "distribution reinvestment" : "");
            lines.Add(Build(number, line, raw, today, defaultCurrency, defaultMarket, "Betashares"));
        }
        return lines.Count == 0 ? ImportPreview<ShareTradeRow>.Failed("The file has no buys or sells in it.") : new(lines);
    }
}
