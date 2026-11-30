// COU addition (see cou/README.md): St.George share trading's trade confirmations export (Confirmation.csv),
// ASX and US trades in one file, every amount settled in AUD.
using System.Globalization;

namespace PortfolioManager.Core.Imports;

public static partial class BrokerCsv
{
    public const string StGeorge = "stgeorge";

    // A property, not a field: Formats (in BrokerCsv.cs) reads it, and field order across partial files isn't fixed
    internal static BrokerFormat StGeorgeFormat => new(StGeorge, "St.George (trade confirmations)",
        "The trade confirmations export as CSV (Confirmation.csv: Account Number, Account Name, AsxCode, Confirmation Number, Order Type, " +
        "As at Date, Trade Date, ..., Consideration). ASX and US trades come in from the one file. Brokerage is brokerage plus GST and any other charges. " +
        "US trades (codes like AMC:US) come in in USD at the file's own exchange rate, on the US trade date (As at Date), with the brokerage turned into USD. " +
        "Reversed confirmations are left out. CMC Markets' own Confirmation - Historic.csv is the same export and reads here too.");

    /// <summary>True when the header row is St.George's confirmations export: AsxCode, Confirmation Number, ..., Consideration.</summary>
    internal static bool LooksLikeStGeorge(IReadOnlyList<string> cleaned) =>
        cleaned.Contains("asxcode") && cleaned.Contains("confirmation number") && cleaned.Contains("consideration") && cleaned.Contains("order type");

    /// <summary>
    /// St.George's confirmations: one line per confirmation. Price, Brokerage, GST, the other charges and Consideration are in AUD;
    /// Consideration is the net (a buy's cost with fees, a sale's proceeds less them). For a foreign trade, Avg Price is the price in
    /// its own currency ("2.9900 USD") and Exch Rate is AUD per unit of it, so the trade's rate (USD per AUD) is one over it.
    /// </summary>
    public static ImportPreview<ShareTradeRow> ParseStGeorge(string text, DateTime today, string defaultCurrency = "AUD")
    {
        var all = CsvImport.Lines(text).ToList();
        List<string>? header = null;
        var start = -1;
        for (var i = 0; i < Math.Min(all.Count, 30) && header is null; i++)
        {
            var cols = CsvImport.Split(all[i].Text).Select(Clean).ToList();
            if (LooksLikeStGeorge(cols))
                (header, start) = (cols, i + 1);
        }
        if (header is null)
            return ImportPreview<ShareTradeRow>.Failed(
                "This doesn't look like St.George's trade confirmations export (no AsxCode, Confirmation Number, Order Type, Consideration header).");
        int Col(string name) => header.IndexOf(name);
        int code = Col("asxcode"), conf = Col("confirmation number"), side = Col("order type"), asAt = Col("as at date"), tradeDate = Col("trade date"),
            avg = Col("avg price"), rateCol = Col("exch rate"), price = Col("price"), qty = Col("quantity"), net = Col("consideration"),
            reverse = Col("reverse confirmation number");
        int[] costCols = [Col("brokerage"), Col("gst"), Col("stampduty"), Col("application fee"), Col("othercharge"), Col("fee")];
        int discount = Col("discount");

        var rows = all.Skip(start).Select(l => (l.Number, l.Text, Fields: CsvImport.Split(l.Text))).Where(r => r.Fields.Any(f => f.Trim().Length > 0)).ToList();
        static string At(IReadOnlyList<string> f, int i) => i >= 0 && i < f.Count ? f[i].Trim() : "";
        static bool IsReference(string s) => s.Length > 0 && s != "0";
        // The cost columns less the discount, read `by` columns to the left of their headers; null if one can't be read
        decimal? Costs(IReadOnlyList<string> f, int by)
        {
            decimal sum = 0;
            foreach (var i in costCols)
            {
                var s = At(f, i - by);
                if (s.Length == 0) continue;
                if (TryAmount(s, out var v)) sum += v; else return null;
            }
            if (At(f, discount - by) is { Length: > 0 } d)
            {
                if (TryAmount(d, out var v)) sum -= v; else return null;
            }
            return sum;
        }
        static bool AddsUp(decimal units, decimal unitPrice, decimal costs, decimal total, string type)
        {
            var expected = Math.Round(units * unitPrice, 2, MidpointRounding.AwayFromZero) + (type == "Buy" ? costs : -costs);
            return Math.Abs(expected - total) <= Math.Max(1m, total * 0.001m);
        }

        // A reversal names the confirmation it cancels; both are left out
        var reversedBy = new Dictionary<string, string>();
        foreach (var r in rows)
            if (IsReference(At(r.Fields, reverse)))
                reversedBy[At(r.Fields, reverse)] = At(r.Fields, conf);

        var lines = new List<ParsedLine<ShareTradeRow>>();
        foreach (var (number, line, f) in rows)
        {
            if (lines.Count >= CsvImport.MaxLines)
                return ImportPreview<ShareTradeRow>.Failed($"The file has more than {CsvImport.MaxLines:N0} lines; split it into smaller files.");
            var confirmation = At(f, conf);
            var reverses = At(f, reverse);
            if (IsReference(reverses))
            {
                lines.Add(new(number, line, null, [rows.Any(r => At(r.Fields, conf) == reverses)
                    ? $"This reverses confirmation {reverses}, so both are left out."
                    : $"This reverses confirmation {reverses}, which isn't in this file, so it's left out. If that trade was imported before, delete it."], []));
                continue;
            }
            if (reversedBy.TryGetValue(confirmation, out var by))
            {
                lines.Add(new(number, line, null, [$"Confirmation {by} reverses this one, so both are left out."], []));
                continue;
            }

            // "AMC:US" is AMC in the US; a plain code is on the ASX
            var raw = At(f, code).ToUpperInvariant();
            var (ticker, market) = raw.Split(':') is [var c, var m] && c.Length > 0 && m.Length > 0 ? (c, m) : (raw, "ASX");
            var us = market == "US";
            if (us)
                market = "NASDAQ";
            else if (market != "ASX")
                market = NormaliseMarket(market);

            // CMC Markets' "historic" confirmations (older trades, the same export under CMC's own name) leave out the Exch Rate and
            // Price values, so everything after Avg Price sits two columns to the left: Exch Rate holds the units, Price the
            // brokerage, Quantity the GST. Those lines have no exchange rate, and a US line's Consideration is in USD.
            var lineType = TradeType(At(f, side));
            if (lineType is not null && TryAmount(At(f, net), out var lineNet)
                && !(TryAmount(At(f, qty), out var q0) && q0 > 0 && TryAmount(At(f, price), out var p0) && Costs(f, 0) is { } c0 && AddsUp(q0, p0, c0, lineNet, lineType))
                && TryAmount(At(f, avg), out var shiftedPrice) && TryAmount(At(f, rateCol), out var shiftedUnits) && shiftedUnits > 0
                && Costs(f, 2) is { } shiftedFees && AddsUp(shiftedUnits, shiftedPrice, shiftedFees, lineNet, lineType))
            {
                var shifted = new RawTrade(
                    Date: us && At(f, asAt).Length > 0 ? At(f, asAt) : At(f, tradeDate), Type: lineType, Code: ticker, Market: market, Name: "",
                    Quantity: shiftedUnits, QuantityText: At(f, rateCol), Price: shiftedPrice, Fees: shiftedFees, Gross: null, Net: null,
                    Currency: us ? "USD" : "AUD", Rate: "", Reference: confirmation.Length > 0 ? $"confirmation {confirmation}" : "");
                var builtShifted = Build(number, line, shifted, today, defaultCurrency, market, "St.George");
                var notes = builtShifted.Warnings.ToList();
                if (us && builtShifted.Value is not null)
                {
                    notes.Add($"This older confirmation has no exchange rate, so the price and brokerage ({shiftedFees:N2}) are taken as USD at the RBA rate. Check them against the contract note.");
                    notes.Add($"St.George's file only says US, {UsExchangeGuess}. If it trades on NYSE (or NYSE Arca), change the exchange on the trade after importing.");
                }
                lines.Add(builtShifted with { Warnings = notes });
                continue;
            }

            var avgText = At(f, avg);
            var currency = avgText.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, var cur] && cur.Length == 3 ? cur.ToUpperInvariant() : "AUD";
            var foreign = currency != "AUD";

            var feesOk = true;
            decimal feesAud = 0;
            foreach (var i in costCols)
            {
                var s = At(f, i);
                if (s.Length == 0) continue;
                if (TryAmount(s, out var v)) feesAud += v; else feesOk = false;
            }
            if (At(f, discount) is { Length: > 0 } disc)
            {
                if (TryAmount(disc, out var v)) feesAud -= v; else feesOk = false;
            }

            var quantityOk = TryAmount(At(f, qty), out var quantity);
            decimal? unitPrice = null;
            var rate = "";
            decimal? fees = feesOk ? feesAud : -1;
            var warnings = new List<string>();
            if (foreign)
            {
                if (TryAmount(At(f, rateCol), out var audPer) && audPer > 0)
                {
                    rate = Math.Round(1 / audPer, 10).ToString(CultureInfo.InvariantCulture);
                    if (feesOk)
                        fees = Math.Round(feesAud / audPer, 2, MidpointRounding.AwayFromZero);
                    if (TryAmount(avgText, out var p))
                        unitPrice = p;
                    else if (TryAmount(At(f, price), out var pAud))
                        unitPrice = pAud / audPer;
                }
                else
                    rate = "x"; // Build reports it as an exchange rate it can't read
            }
            else if (TryAmount(At(f, price), out var p))
                unitPrice = p;

            // Consideration is the net in AUD: check the line adds up
            var type = TradeType(At(f, side));
            if (feesOk && quantityOk && TryAmount(At(f, price), out var priceAud) && TryAmount(At(f, net), out var netAud) && type is not null)
            {
                var expected = Math.Round(quantity * priceAud, 2, MidpointRounding.AwayFromZero) + (type == "Buy" ? feesAud : -feesAud);
                if (Math.Abs(expected - netAud) > Math.Max(1m, netAud * 0.001m))
                    warnings.Add($"Units x price {(type == "Buy" ? "plus" : "less")} fees comes to {expected:N2} AUD, but the confirmation's total is {netAud:N2} AUD. Check this trade.");
            }

            var date = foreign && At(f, asAt).Length > 0 ? At(f, asAt) : At(f, tradeDate);
            var t = new RawTrade(
                Date: date, Type: type, Code: ticker, Market: market, Name: "",
                Quantity: quantityOk ? quantity : null, QuantityText: At(f, qty),
                Price: unitPrice, Fees: fees, Gross: null, Net: null,
                Currency: currency, Rate: rate, Reference: confirmation.Length > 0 ? $"confirmation {confirmation}" : "");
            var built = Build(number, line, t, today, defaultCurrency, market, "St.George");
            warnings.InsertRange(0, built.Warnings);
            if (us && built.Value is not null)
                warnings.Add($"St.George's file only says US, {UsExchangeGuess}. If it trades on NYSE (or NYSE Arca), change the exchange on the trade after importing.");
            lines.Add(built with { Warnings = warnings });
        }
        return lines.Count == 0 ? ImportPreview<ShareTradeRow>.Failed("The file has no buys or sells in it.") : new(lines);
    }
}
