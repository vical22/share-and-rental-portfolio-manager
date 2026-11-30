// COU addition (see cou/README.md): Westpac International (Saxo platform) Transactions export (Transactions.xlsx / .csv):
// one line per cash event, with trades written as "Buy 25 @ 28.00 USD" in the Event column.
using System.Globalization;
using System.Text.RegularExpressions;

namespace PortfolioManager.Core.Imports;

public static partial class BrokerCsv
{
    public const string WestpacIntl = "westpacintl";

    // A property, not a field: Formats (in BrokerCsv.cs) reads it, and field order across partial files isn't fixed
    internal static BrokerFormat WestpacIntlFormat => new(WestpacIntl, "Westpac International",
        "In Westpac International (Saxo), Reports > Transactions, export to Excel or CSV (Transactions.xlsx). It has Trade Date, Instrument, Instrument Symbol (e.g. QTUM:xnas), Event (\"Buy 25 @ 28.00 USD\"), Booked Amount and Conversion Rate. " +
        "Fees are what was booked less units x price, so the AUD cost matches the cash that left the account. Foreign trades use the file's own conversion rate. The date is the trade date, not the value date. " +
        "Dividends, distributions, deposits and withdrawals are left out; other corporate actions are shown as errors to enter by hand.");

    /// <summary>True when the header row is the Saxo-style transactions export Westpac International gives.</summary>
    internal static bool LooksLikeWestpacIntl(IReadOnlyList<string> cleaned) =>
        cleaned.Contains("instrument symbol") && cleaned.Contains("booked amount") && cleaned.Contains("conversion rate") && cleaned.Contains("event");

    private static readonly Regex WestpacIntlEvent = new(@"^\s*(Buy|Sell)\s+(-?[\d,]+(?:\.\d+)?)\s*@\s*([\d,]+(?:\.\d+)?)\s*([A-Za-z]{3})?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Booked Amount is in the account currency (AUD) and Conversion Rate is AUD per unit of the instrument currency.
    /// The trade convention's rate is foreign per AUD, so it is 1 / Conversion Rate; fees come out in the trade currency.
    /// </summary>
    public static ImportPreview<ShareTradeRow> ParseWestpacIntl(string text, DateTime today, string defaultCurrency = "AUD")
    {
        var all = CsvImport.Lines(text).ToList();
        List<string>? header = null;
        var start = -1;
        for (var i = 0; i < Math.Min(all.Count, 30) && header is null; i++)
        {
            var cols = CsvImport.Split(all[i].Text).Select(Clean).ToList();
            if (LooksLikeWestpacIntl(cols))
                (header, start) = (cols, i + 1);
        }
        if (header is null)
            return ImportPreview<ShareTradeRow>.Failed("This doesn't look like Westpac International's Transactions export (it should have Trade Date, Type, Instrument Symbol, Event, Booked Amount and Conversion Rate columns).");
        int Col(string name) => header.IndexOf(name);
        int date = Col("trade date"), kind = Col("type"), instrument = Col("instrument"), symbol = Col("instrument symbol"),
            exchange = Col("exchange description"), instrumentCurrency = Col("instrument currency"), evt = Col("event"),
            booked = Col("booked amount"), order = Col("order id"), rateCol = Col("conversion rate");
        static string At(IReadOnlyList<string> f, int i) => i >= 0 && i < f.Count ? f[i].Trim() : "";

        var lines = new List<ParsedLine<ShareTradeRow>>();
        foreach (var (number, line) in all.Skip(start))
        {
            var f = CsvImport.Split(line);
            if (f.All(x => x.Trim().Length == 0))
                continue;
            if (lines.Count >= CsvImport.MaxLines)
                return ImportPreview<ShareTradeRow>.Failed($"The file has more than {CsvImport.MaxLines:N0} lines; split it into smaller files.");

            var lineKind = At(f, kind).ToLowerInvariant();
            var ev = At(f, evt);
            if (lineKind != "trade")
            {
                var e = ev.ToLowerInvariant();
                var cashOnly = lineKind.Contains("cash") || e.Contains("dividend") || e.Contains("distribution") || e.Contains("withholding")
                    || e.Contains("tax") || e.Contains("interest") || e.Contains("fee") || e.Contains("deposit") || e.Contains("withdrawal");
                if (!cashOnly)
                    lines.Add(new(number, line, null, [$"\"{At(f, kind)}: {ev}\" isn't a buy or sell, so it's left out. Enter it by hand if it changes the holding."], []));
                continue;
            }

            var m = WestpacIntlEvent.Match(ev);
            if (!m.Success)
            {
                lines.Add(new(number, line, null, [$"Couldn't read the trade \"{ev}\" (expected e.g. \"Buy 25 @ 28.00 USD\"), so it's left out."], []));
                continue;
            }
            var type = m.Groups[1].Value.Equals("buy", StringComparison.OrdinalIgnoreCase) ? "Buy" : "Sell";
            var qtyText = m.Groups[2].Value;
            decimal.TryParse(qtyText.Replace(",", ""), NumberStyles.Number | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var quantity);
            quantity = Math.Abs(quantity);
            decimal.TryParse(m.Groups[3].Value.Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out var price);

            var currency = (m.Groups[4].Success ? m.Groups[4].Value : At(f, instrumentCurrency)).ToUpperInvariant();
            if (currency.Length != 3) currency = defaultCurrency;

            // "QTUM:xnas" -> QTUM on NASDAQ (MIC codes); else the Exchange Description; else the currency's usual market
            var sym = At(f, symbol);
            var colon = sym.LastIndexOf(':');
            var ticker = (colon > 0 ? sym[..colon] : sym).Trim().ToUpperInvariant();
            var warnings = new List<string>();
            string market;
            if (colon > 0 && Import.NavexaExchanges.Map(sym[(colon + 1)..]) is { Recognised: true } mic)
                market = mic.Code;
            else if (Import.NavexaExchanges.Map(At(f, exchange)) is { Recognised: true } desc)
                market = desc.Code;
            else if (currency == "USD")
            {
                market = "NASDAQ";
                warnings.Add($"Westpac International's file doesn't give a known US exchange, {UsExchangeGuess}. If it trades on NYSE (or NYSE Arca), change the exchange on the trade after importing.");
            }
            else
                market = MarketForCurrency(currency) ?? NormaliseMarket(At(f, exchange));

            // Booked Amount (AUD) / Conversion Rate (AUD per foreign unit) = the settled amount in the trade currency
            var rate = "";
            decimal? fees = -1;
            var conv = 1m;
            var foreign = currency != defaultCurrency;
            var rateOk = !foreign || (TryAmount(At(f, rateCol), out conv) && conv > 0);
            if (foreign && rateOk)
                rate = (1m / conv).ToString("0.##########", CultureInfo.InvariantCulture);
            else if (!rateOk)
                rate = At(f, rateCol).Length > 0 ? "x" : ""; // unreadable -> error; missing -> RBA close
            if (rateOk && TryAmount(At(f, booked), out var bookedAud))
            {
                var settled = Math.Abs(bookedAud) / conv;
                var gross = quantity * price;
                var fee = type == "Buy" ? settled - gross : gross - settled;
                if (fee < -0.01m)
                    warnings.Add($"The booked amount is {(type == "Buy" ? "less" : "more")} than units x price by {-fee:0.00} {currency}, so brokerage is set to 0. Check the trade.");
                fees = Math.Max(0, Math.Round(fee, 2));
            }
            else if (!rateOk && At(f, rateCol).Length == 0)
                fees = null; // no rate: fees can't be worked out from the AUD amount; the page uses the RBA close

            var t = new RawTrade(
                Date: At(f, date), Type: type, Code: ticker, Market: market, Name: At(f, instrument),
                Quantity: quantity > 0 ? quantity : null, QuantityText: qtyText,
                Price: price > 0 ? price : null, Fees: fees, Gross: null, Net: null,
                Currency: currency, Rate: rate, Reference: At(f, order));
            var built = Build(number, line, t, today, defaultCurrency, market, "Westpac International");
            lines.Add(built with { Warnings = built.Warnings.Concat(warnings).ToList() });
        }
        return lines.Count == 0 ? ImportPreview<ShareTradeRow>.Failed("The file has no buys or sells in it.") : new(lines);
    }
}
