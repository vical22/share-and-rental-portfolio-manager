// COU addition (see cou/README.md): annual tax statements read from PDF into the Fund statements import.
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;

namespace PortfolioManager.Core.Imports;

/// <summary>
/// Reads an annual tax statement PDF and writes it out as the Fund statements CSV (<see cref="FundStatementCsv.Template"/>),
/// so it goes through the same preview, checks and save as a CSV. Knows the Vanguard Personal Investor Annual Tax Report.
/// </summary>
public static partial class FundStatementPdf
{
    public const long MaxBytes = 10 * 1024 * 1024;

    /// <summary>One line of a PDF page: its words left to right.</summary>
    public sealed record Line(int Page, IReadOnlyList<string> Words)
    {
        public string Text => string.Join(' ', Words);
    }

    public static bool IsPdf(string? fileName) => fileName?.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) == true;

    public static (string? Csv, string? Error) ToCsv(Stream pdf)
    {
        List<Line> lines;
        try
        {
            lines = ReadLines(pdf);
        }
        catch (Exception)
        {
            return (null, "The PDF couldn't be opened. Check it isn't password protected, or save it again and retry.");
        }
        return ToCsv(lines);
    }

    public static (string? Csv, string? Error) ToCsv(IReadOnlyList<Line> lines)
    {
        if (lines.Count == 0)
            return (null, "The PDF has no text in it (a scanned image can't be read). Enter the statement by hand.");
        if (lines.Any(l => l.Text.Contains("Vanguard Personal Investor Annual Tax Report", StringComparison.OrdinalIgnoreCase)))
            return VanguardTaxReport(lines);
        return (null, "This PDF isn't a statement this page can read yet (it reads the Vanguard Personal Investor Annual Tax Report). " +
            "Use the registry's CSV export or enter the statement by hand.");
    }

    /// <summary>Words grouped into lines by their baseline, top to bottom, left to right.</summary>
    private static List<Line> ReadLines(Stream pdf)
    {
        using var doc = PdfDocument.Open(pdf);
        var lines = new List<Line>();
        foreach (var page in doc.GetPages())
        {
            var current = new List<UglyToad.PdfPig.Content.Word>();
            double bottom = 0;
            void Flush()
            {
                if (current.Count > 0)
                    lines.Add(new Line(page.Number, current.OrderBy(x => x.BoundingBox.Left).Select(x => x.Text).ToList()));
                current = [];
            }
            foreach (var w in page.GetWords().OrderByDescending(w => w.BoundingBox.Bottom).ThenBy(w => w.BoundingBox.Left))
            {
                if (current.Count > 0 && Math.Abs(w.BoundingBox.Bottom - bottom) > 2.5)
                    Flush();
                if (current.Count == 0)
                    bottom = w.BoundingBox.Bottom;
                current.Add(w);
            }
            Flush();
        }
        return lines;
    }

    private enum Table { None, AusIncome, OtherIncome, Offsets, Foreign, NonAssessable, DiscGains, Concession, OtherGains, ForeignGains, Tfn, Amit }

    // How many amounts each per-fund table has, left to right
    private static readonly Dictionary<Table, int> Widths = new()
    {
        [Table.AusIncome] = 5, [Table.OtherIncome] = 6, [Table.Offsets] = 3, [Table.Foreign] = 4, [Table.NonAssessable] = 5,
        [Table.DiscGains] = 5, [Table.Concession] = 6, [Table.OtherGains] = 5, [Table.ForeignGains] = 7, [Table.Tfn] = 2, [Table.Amit] = 2,
    };

    /// <summary>Which per-fund table a block of heading text belongs to (headings wrap over several lines).</summary>
    private static Table Classify(string heading)
    {
        bool Has(string s) => heading.Contains(s, StringComparison.OrdinalIgnoreCase);
        if (Has("Excess (reduce")) return Table.Amit;
        if (Has("TFN withholding credits")) return Table.Tfn;
        if (Has("Indexation") && Has("Concessional")) return Table.ForeignGains;
        if (Has("Other capital gains TAP")) return Table.OtherGains;
        if (Has("Index capital gains")) return Table.Concession;
        if (Has("Discounted capital gains")) return Table.DiscGains;
        if (Has("Return of capital")) return Table.NonAssessable;
        if (Has("Assessable foreign source")) return Table.Foreign;
        if (Has("Early-Stage")) return Table.Offsets;
        if (Has("Primary") && Has("CBMI")) return Table.OtherIncome;
        if (Has("Franked amount") && Has("Unfranked")) return Table.AusIncome;
        return Table.None;
    }

    private sealed class Fund
    {
        public readonly Dictionary<Table, decimal[]> Tables = [];
        public decimal this[Table t, int i] => Tables.TryGetValue(t, out var a) ? a[i] : 0;
    }

    /// <summary>
    /// Vanguard Personal Investor Annual Tax Report: from "Australian trust distribution income and tax information" on, per-fund
    /// tables by code (VAS, or VAS.XASX.AU in the AMIT table), each under its own column headings. The figures are checked against
    /// the report's own totals before anything is offered. The report doesn't give each fund's cash distribution, so it's worked
    /// out from the components (what the AMIT cost base amount ties to).
    /// </summary>
    public static (string? Csv, string? Error) VanguardTaxReport(IReadOnlyList<Line> lines)
    {
        var year = lines.Select(l => YearEnd().Match(l.Text)).FirstOrDefault(m => m.Success) is { } ym
            ? int.Parse(ym.Groups[1].Value, CultureInfo.InvariantCulture)
            : (int?)null;
        if (year is null)
            return (null, "Couldn't find the statement's year (\"1 July 20xx to 30 June 20yy\").");

        var funds = new Dictionary<string, Fund>();
        var heading = new StringBuilder();
        var table = Table.None;
        var inRows = false;
        var started = false;
        foreach (var line in lines)
        {
            // The summary pages before the per-fund tables have lines like "CGT concession $455.00 18" that look like rows
            if (!started)
            {
                started = line.Text.Contains("trust distribution income and tax information", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            var w = line.Words;
            var amounts = w.Where(IsAmount).ToList();
            var isRow = w.Count > 0 && FundCode().IsMatch(w[0]) && amounts.Count > 0;
            if (!isRow)
            {
                if (w.Count > 0 && w[0] == "Total")
                {
                    heading.Clear();
                    inRows = false;
                    table = Table.None;
                }
                else if (inRows && Classify(line.Text) != Table.None)
                {
                    // The next table's heading straight after rows, with no total line between
                    heading.Clear().Append(line.Text);
                    inRows = false;
                }
                else if (!inRows)
                    heading.Append(' ').Append(line.Text);
                continue; // otherwise a fund name wrapping between rows
            }
            if (!inRows)
            {
                table = Classify(heading.ToString());
                inRows = true;
            }
            if (table == Table.None)
                continue; // a table with no fund amounts in it (direct dividends, disposals)
            if (amounts.Count != Widths[table])
                return (null, $"Page {line.Page}: {w[0]} has {amounts.Count} amounts where {Widths[table]} were expected. The layout may have changed; enter the statement by hand.");
            var code = w[0].Split('.')[0].ToUpperInvariant();
            if (!funds.TryGetValue(code, out var fund))
                funds[code] = fund = new Fund();
            if (!fund.Tables.TryAdd(table, amounts.Select(Amount).ToArray()))
                return (null, $"Page {line.Page}: {code} appears twice in the same table.");
        }
        if (!funds.Values.Any(f => f.Tables.ContainsKey(Table.AusIncome)))
            return (null, "Couldn't find the per-fund tables (Australian trust distribution income and tax information).");

        // Check against the report's own totals: gross trust and foreign income, and total current-year capital gains
        decimal Sum(Func<Fund, decimal> f) => funds.Values.Sum(f);
        var trustIncome = Sum(f => f[Table.AusIncome, 0] + f[Table.AusIncome, 1] + f[Table.AusIncome, 3] + Enumerable.Range(0, 6).Sum(i => f[Table.OtherIncome, i]));
        var foreignIncome = Sum(f => f[Table.Foreign, 0] + f[Table.Foreign, 1] + f[Table.Foreign, 2]);
        var gains = Sum(f => 2 * DiscountedGain(f) + OtherGain(f));
        var problems = new List<string>();
        void Check(string label, decimal ours)
        {
            if (Total(lines, label) is not { } theirs)
                problems.Add($"\"{label}\" wasn't found");
            else if (Math.Abs(theirs - ours) >= 0.05m)
                problems.Add($"{label} is {theirs:N2} on the report but the funds add up to {ours:N2}");
        }
        Check("Gross trust distribution income", trustIncome);
        Check("Gross foreign income", foreignIncome);
        Check("Total current year capital gains", gains);
        if (Sum(f => f[Table.Tfn, 1]) is > 0 and var nrwt)
            problems.Add($"{nrwt:N2} of non-resident withholding tax, which this page has no place for");
        if (problems.Count > 0)
            return (null, "The figures read don't tie to the report, so nothing is offered: " + string.Join("; ", problems) + ". Enter the statement by hand.");

        var hasAmit = funds.Values.Any(f => f.Tables.ContainsKey(Table.Amit));
        var csv = new StringBuilder(FundStatementCsv.Template).Append('\n');
        static string M(decimal d) => d.ToString("0.00", CultureInfo.InvariantCulture);
        foreach (var (code, f) in funds.OrderBy(x => x.Key))
        {
            var franked = f[Table.AusIncome, 0] - f[Table.AusIncome, 2]; // the report's franked amount includes the credits
            var credits = f[Table.AusIncome, 2];
            var unfranked = f[Table.AusIncome, 1];
            var interest = f[Table.AusIncome, 3];
            var other = f[Table.OtherIncome, 1] + f[Table.OtherIncome, 2] + f[Table.OtherIncome, 3] + f[Table.OtherIncome, 4];
            var ncmi = f[Table.OtherIncome, 0] + f[Table.OtherIncome, 5];
            var discounted = DiscountedGain(f);
            var otherGain = OtherGain(f);
            var foreign = f[Table.Foreign, 0] + f[Table.Foreign, 1];
            var foreignTax = f[Table.Foreign, 3] + f[Table.ForeignGains, 1] + f[Table.ForeignGains, 3] + f[Table.ForeignGains, 5];
            var tfn = f[Table.Tfn, 0];
            // AMIT: the net amount says it all. Otherwise tax-deferred amounts and returns of capital come off the cost base
            var decrease = hasAmit ? f[Table.Amit, 0] : f[Table.NonAssessable, 0] + f[Table.NonAssessable, 2];
            var increase = hasAmit ? f[Table.Amit, 1] : 0;
            var nonAssessable = f[Table.NonAssessable, 1] + f[Table.NonAssessable, 3] + f[Table.NonAssessable, 4];
            var cash = franked + unfranked + interest + other + ncmi + (foreign - foreignTax) + 2 * discounted + otherGain
                + decrease - increase - tfn + (hasAmit ? nonAssessable : 0);
            var comment = $"Vanguard Personal Investor Annual Tax Report {year - 1}-{year % 100:00}; cash distribution worked out from the components";
            csv.AppendJoin(',', "ASX", code, year, M(cash), M(franked), M(credits), M(unfranked), M(interest), M(other), M(ncmi),
                M(discounted), M(otherGain), M(foreign), M(foreignTax), M(tfn), M(increase), M(decrease), comment).Append('\n');
        }
        return (csv.ToString(), null);
    }

    // Discounted gains as the fund reports them (half the gross): TAP and its parts, non-TAP, and foreign gains by the discount method
    private static decimal DiscountedGain(Fund f) => Enumerable.Range(0, 5).Sum(i => f[Table.DiscGains, i]) + f[Table.ForeignGains, 2];

    // Gains with no discount: other (TAP and its parts, non-TAP), indexed, and foreign other or indexed
    private static decimal OtherGain(Fund f) =>
        Enumerable.Range(0, 5).Sum(i => f[Table.OtherGains, i]) + f[Table.Concession, 4] + f[Table.Concession, 5] + f[Table.ForeignGains, 0] + f[Table.ForeignGains, 4];

    /// <summary>The amount on the first line starting with a summary label, e.g. "Total current year capital gains $910.00 18H".</summary>
    private static decimal? Total(IEnumerable<Line> lines, string label)
    {
        foreach (var l in lines)
            if (l.Text.StartsWith(label + " ", StringComparison.OrdinalIgnoreCase) && l.Words.FirstOrDefault(IsAmount) is { } a)
                return Amount(a);
        return null;
    }

    private static bool IsAmount(string s) => MoneyWord().IsMatch(s);

    private static decimal Amount(string s)
    {
        var negative = s.StartsWith('-') || s.StartsWith('(');
        var v = decimal.Parse(s.Trim('-', '(', ')').Replace("$", "").Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture);
        return negative ? -v : v;
    }

    [GeneratedRegex(@"^[-(]?\$[\d,]+\.\d{2}\)?$")]
    private static partial Regex MoneyWord();

    [GeneratedRegex(@"^[A-Z0-9]{2,6}(\.[A-Z]{2,5}){0,2}$")]
    private static partial Regex FundCode();

    [GeneratedRegex(@"1 July \d{4} to 30 June (\d{4})", RegexOptions.IgnoreCase)]
    private static partial Regex YearEnd();
}
