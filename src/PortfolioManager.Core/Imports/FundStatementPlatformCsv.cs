// COU addition (see cou/README.md): platform tax component exports read into the Fund statements import.
using System.Globalization;
using System.Text;

namespace PortfolioManager.Core.Imports;

/// <summary>
/// Platform CSV exports with one row per distribution, added up into one line per fund per financial year in the Fund statements
/// CSV (<see cref="FundStatementCsv.Template"/>). Knows the Betashares Direct Tax Components Report. Any other file is passed on
/// unchanged for <see cref="FundStatementCsv.Parse"/> to read.
/// </summary>
public static class FundStatementPlatformCsv
{
    public const string BetasharesSource = "Betashares Direct Tax Components Report";

    public static (string? Csv, string? Error) Convert(string text)
    {
        var lines = new List<(int Number, string Text)>();
        foreach (var (number, line) in CsvImport.Lines(text))
        {
            lines.Add((number, line));
            if (lines.Count > CsvImport.MaxLines)
                return (text, null); // too long for any statement file; Parse says so
        }
        for (var i = 0; i < Math.Min(lines.Count, 10); i++)
        {
            var header = CsvImport.Split(lines[i].Text).Select(h => h.Trim()).ToList();
            if (header.Contains("Holding") && header.Contains("Ex Date") && header.Contains("Net Amount") && header.Contains("AMIT Increase"))
                return Betashares(header, lines.Skip(i + 1).ToList());
        }
        return (text, null);
    }

    /// <summary>
    /// Betashares Direct Tax Components Report: one row per distribution. Net Amount is the cash paid; Franked Amount excludes the
    /// franking credits; Other income* is everything at 13U (unfranked, interest, other, NCMI), so it goes to other income; foreign
    /// income is gross of Foreign Income Tax; Discounted Capital Gains is the fund's discounted half. A distribution belongs to the
    /// financial year its period ends in, so one with an ex-date of 1 July counts in the year just ended (as on the annual statement).
    /// </summary>
    private static (string? Csv, string? Error) Betashares(List<string> header, IReadOnlyList<(int Number, string Text)> rows)
    {
        var needed = new[] { "Holding", "Ex Date", "Net Amount", "Franked Amount", "Other income*", "Foreign Source Income", "Discounted Capital Gains",
            "Other Capital Gains", "Foreign Income Tax", "Franking Credits", "AMIT Decrease", "AMIT Increase" };
        if (needed.Where(c => !header.Contains(c)).ToList() is { Count: > 0 } missing)
            return (null, "This looks like a Betashares Tax Components Report but is missing " + string.Join(", ", missing) + ".");

        var totals = new Dictionary<(string Code, int Year), Fund>();
        foreach (var (number, line) in rows)
        {
            var f = CsvImport.Split(line);
            string Get(string c) => header.IndexOf(c) is var i and >= 0 && i < f.Count ? f[i].Trim() : "";
            var code = Get("Holding").ToUpperInvariant();
            if (code.Length == 0)
                continue;
            if (!DateOnly.TryParseExact(Get("Ex Date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var ex))
                return (null, $"Line {number}: '{Get("Ex Date")}' isn't an ex date (yyyy-MM-dd).");
            var period = ex.AddDays(-1); // the distribution period ends the day before the ex-date
            var year = period.Month >= 7 ? period.Year + 1 : period.Year;
            string? bad = null;
            decimal N(string c)
            {
                var s = Get(c);
                if (s.Length == 0 || s == "-") return 0;
                if (decimal.TryParse(s.Replace("$", "").Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out var v)) return v;
                bad ??= $"Line {number}: '{s}' in {c} isn't an amount.";
                return 0;
            }
            if (!totals.TryGetValue((code, year), out var t))
                totals[(code, year)] = t = new Fund();
            t.Count++;
            t.Cash += N("Net Amount");
            t.Franked += N("Franked Amount");
            t.FrankingCredits += N("Franking Credits");
            t.Other += N("Other income*");
            t.Foreign += N("Foreign Source Income");
            t.ForeignTax += N("Foreign Income Tax");
            t.Discounted += N("Discounted Capital Gains");
            t.OtherGain += N("Other Capital Gains");
            t.Tfn += N("TFN WHT");
            t.NzCredits += N("NZ Franking Credits");
            var dec = N("AMIT Decrease");
            var inc = N("AMIT Increase");
            // Not an AMIT distribution: tax-deferred amounts and returns of capital come off the cost base instead
            if (dec == 0 && inc == 0)
                dec = N("Tax Deferred") + N("Return of Capital");
            t.Decrease += dec;
            t.Increase += inc;
            if (bad is not null)
                return (null, bad);
        }
        if (totals.Count == 0)
            return (null, "The Betashares Tax Components Report has no distributions in it.");

        var csv = new StringBuilder(FundStatementCsv.Template).Append('\n');
        static string M(decimal d) => Math.Round(d, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);
        foreach (var ((code, year), t) in totals.OrderBy(x => x.Key.Year).ThenBy(x => x.Key.Code))
        {
            var net = t.Decrease - t.Increase;
            var comment = $"{BetasharesSource} {year - 1}-{year % 100:00} ({t.Count} distribution{(t.Count == 1 ? "" : "s")}); other income includes unfranked and interest"
                + (t.NzCredits != 0 ? $"; NZ franking credits {M(t.NzCredits)} not included" : "");
            csv.AppendJoin(',', "ASX", code, year, M(t.Cash), M(t.Franked), M(t.FrankingCredits), "0.00", "0.00", M(t.Other), "0.00",
                M(t.Discounted), M(t.OtherGain), M(t.Foreign), M(t.ForeignTax), M(t.Tfn), M(Math.Max(0, -net)), M(Math.Max(0, net)), comment).Append('\n');
        }
        return (csv.ToString(), null);
    }

    private sealed class Fund
    {
        public int Count;
        public decimal Cash, Franked, FrankingCredits, Other, Foreign, ForeignTax, Discounted, OtherGain, Tfn, NzCredits, Decrease, Increase;
    }
}
