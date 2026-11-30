// COU addition (see cou/README.md): Moomoo AU financial year summary (.xlsx), Transaction Overview sheet.
namespace PortfolioManager.Core.Imports;

public static partial class BrokerCsv
{
    public const string Moomoo = "moomoo";

    // A property, not a field: Formats (in BrokerCsv.cs) reads it, and field order across partial files isn't fixed
    internal static BrokerFormat MoomooFormat => new(Moomoo, "Moomoo AU",
        "Account > Statements > Financial year summary (the .xlsx, e.g. 2025-2026_au_financial_year_summary_….xlsx), uploaded as it is. " +
        "Its Transaction Overview sheet is read: stocks and ETFs bought or sold, with the fee including GST as brokerage. " +
        "Options are left out, and so are the estimated dividends and cash lines (use the funds' tax statements for those). " +
        "The file doesn't say which US exchange a US stock trades on, so US trades come in on NASDAQ with a note to check it.");

    /// <summary>True when the header row is Moomoo's: Transaction Date, Direction, Security Code and Avg Price.</summary>
    internal static bool LooksLikeMoomoo(IReadOnlyList<string> cleaned) =>
        cleaned.Contains("transaction date") && cleaned.Contains("direction") && cleaned.Contains("security code") && cleaned.Contains("avg price");

    /// <summary>
    /// The sheet of an uploaded workbook to read as the trades file: the first whose header the formats recognise
    /// (Moomoo's Transaction Overview, or any broker's export saved as .xlsx), else the first sheet with anything in it.
    /// </summary>
    public static string WorkbookTrades(IReadOnlyList<XlsxSheet> sheets)
    {
        if (StakeSheets(sheets) is { } stake) // Stake: the AUS and Wall St sheets together
            return stake;
        foreach (var s in sheets)
            if (Detect(s.Csv) is not Standard)
                return s.Csv;
        return sheets.FirstOrDefault(s => s.Csv.Trim().Length > 0)?.Csv ?? "";
    }

    /// <summary>
    /// Moomoo AU: Market (ASX, US, HK), Transaction Date (11/07/2025), Settlement Date, Security Type, Direction (Buy/Sell),
    /// Security Code, Security Name, Quantity, Currency, Avg Price, Transaction Amount (negative for a buy),
    /// Transaction Fee(Inc.GST), GST (already in the fee), Net Amount, Comment.
    /// The price is the transaction amount over the quantity, since Avg Price can be rounded.
    /// </summary>
    public static ImportPreview<ShareTradeRow> ParseMoomoo(string text, DateTime today, string defaultCurrency, string defaultMarket)
    {
        var all = CsvImport.Lines(text).ToList();
        List<string>? header = null;
        var start = 0;
        for (var i = 0; i < Math.Min(all.Count, 30) && header is null; i++)
        {
            var cols = CsvImport.Split(all[i].Text).Select(Clean).ToList();
            if (LooksLikeMoomoo(cols))
            {
                header = cols;
                start = i + 1;
            }
        }
        if (header is null)
            return ImportPreview<ShareTradeRow>.Failed(
                "This doesn't look like a Moomoo financial year summary (no Transaction Overview sheet with Transaction Date, Direction, Security Code and Avg Price). " +
                "Upload the .xlsx as Moomoo gives it.");

        int market = header.IndexOf("market"), date = header.IndexOf("transaction date"), securityType = header.IndexOf("security type"),
            direction = header.IndexOf("direction"), code = header.IndexOf("security code"), name = header.IndexOf("security name"),
            qty = header.IndexOf("quantity"), currency = header.IndexOf("currency"), price = header.IndexOf("avg price"),
            amount = header.IndexOf("transaction amount"), fee = header.IndexOf("transaction fee inc gst"),
            net = header.IndexOf("net amount"), comment = header.IndexOf("comment");
        if (fee < 0)
            fee = header.FindIndex(h => h.StartsWith("transaction fee"));

        var lines = new List<ParsedLine<ShareTradeRow>>();
        foreach (var (number, line) in all.Skip(start))
        {
            if (lines.Count >= CsvImport.MaxLines)
                return ImportPreview<ShareTradeRow>.Failed($"The file has more than {CsvImport.MaxLines:N0} lines; split it into smaller files.");
            var f = CsvImport.Split(line);
            string At(int i) => i >= 0 && i < f.Count ? f[i].Trim() : "";

            if (At(code).Length == 0)
                continue; // blank rows, notes under the table
            var kind = At(securityType).ToLowerInvariant();
            if (kind.Contains("option") || kind.Contains("warrant") || kind.Contains("future"))
                continue;
            var side = TradeType(At(direction));
            if (side is null)
                continue;

            var (marketCode, usMarket) = At(market).ToUpperInvariant() switch
            {
                "" => ("", false),
                "AU" or "ASX" => ("ASX", false),
                "US" => ("NASDAQ", true),
                "HK" => ("HKEX", false),
                "SG" => ("SGX", false),
                var m => (m, false),
            };
            var hasQty = TryAmount(At(qty), out var q);
            decimal fees = 0;
            if (At(fee).Length > 0)
                fees = TryAmount(At(fee), out var fv) ? Math.Abs(fv) : -1;
            // Gross over quantity first (exact); Avg Price only when there's no amount
            decimal? gross = TryAmount(At(amount), out var g) && g != 0 ? Math.Abs(g) : null;
            decimal? avgPrice = gross is null && TryAmount(At(price), out var p) ? Math.Abs(p) : null;
            var raw = new RawTrade(
                Date: At(date), Type: side, Code: At(code), Market: marketCode, Name: At(name),
                Quantity: hasQty ? Math.Abs(q) : null, QuantityText: At(qty),
                Price: avgPrice,
                Fees: fees,
                Gross: gross,
                Net: TryAmount(At(net), out var n) ? Math.Abs(n) : null,
                Currency: At(currency), Rate: "", Reference: At(comment));
            var built = Build(number, line, raw, today, defaultCurrency, defaultMarket, "Moomoo");
            if (usMarket && built.Value is not null)
                built = built with
                {
                    Warnings = built.Warnings.Append(
                        "Moomoo's file says US, not which exchange, so this is on NASDAQ. If it trades on NYSE (or NYSE Arca), change the exchange on the trade after importing.").ToList(),
                };
            lines.Add(built);
        }
        return lines.Count == 0 ? ImportPreview<ShareTradeRow>.Failed("The file has no buys or sells in it.") : new(lines);
    }
}
