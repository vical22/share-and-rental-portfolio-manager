// COU addition (see cou/README.md): fund tax statements on Reports > Taxable income.
namespace PortfolioManager.Core.Tax;

/// <summary>
/// The Taxable income report adds up payouts. For a financial year, a fund with an annual tax statement for that year shows
/// the statement's figures instead of its payouts (the same rule as the tax workpapers, <see cref="FundTaxStatements.Split"/>),
/// so the attributed components are reported, not just the cash paid in the year.
/// </summary>
public static class TaxableIncomeStatements
{
    public static string Key(string exchange, string code) => $"{exchange.Trim().ToUpperInvariant()}:{code.Trim().ToUpperInvariant()}";

    /// <param name="year">The financial year the report covers (the year it ends).</param>
    /// <returns>The report, and the funds (<see cref="Key"/>) whose line came from a statement.</returns>
    public static (TaxableIncomeReport Report, IReadOnlySet<string> FromStatement) Apply(
        TaxableIncomeReport report, IEnumerable<FundTaxStatement> statements, int year)
    {
        var those = statements.Where(s => s.Year == year).ToList();
        if (those.Count == 0)
            return (report, new HashSet<string>());

        var replaced = those.Select(s => Key(s.ExchangeCode, s.StockCode)).ToHashSet();
        var payouts = report.Lines.ToDictionary(l => Key(l.ExchangeCode, l.StockCode));
        var lines = report.Lines.Where(l => !replaced.Contains(Key(l.ExchangeCode, l.StockCode))).ToList();
        foreach (var s in those)
        {
            // Trust income here is everything else assessable: other income, NCMI and foreign income (gross of its tax offset),
            // so the line adds up to its gross income. Capital gains are in the net capital gain, from the CGT report.
            lines.Add(new TaxableIncomeLine(s.ExchangeCode, s.StockCode,
                payouts.TryGetValue(Key(s.ExchangeCode, s.StockCode), out var p) ? p.PaymentCount : 0,
                s.CashDistribution, s.Unfranked, s.Franked, s.FrankingCredits, s.Interest, Trust(s), s.ForeignTaxCredits, s.AssessableIncome));
        }
        lines = lines.OrderBy(l => l.ExchangeCode).ThenBy(l => l.StockCode).ToList();

        // The summary is the old one less the replaced payout lines, plus the statements. TFN amounts withheld aren't kept by
        // holding in the payout figures, so the statements' are added to the payouts'.
        var dropped = report.Lines.Where(l => replaced.Contains(Key(l.ExchangeCode, l.StockCode))).ToList();
        var o = report.Summary;
        var summary = new TaxableIncomeSummary(
            o.Unfranked - dropped.Sum(l => l.Unfranked) + those.Sum(s => s.Unfranked),
            o.Franked - dropped.Sum(l => l.Franked) + those.Sum(s => s.Franked),
            o.FrankingCredits - dropped.Sum(l => l.FrankingCredits) + those.Sum(s => s.FrankingCredits),
            o.Interest - dropped.Sum(l => l.Interest) + those.Sum(s => s.Interest),
            o.TrustIncome - dropped.Sum(l => l.TrustIncome) + those.Sum(Trust),
            o.ForeignTaxPaid - dropped.Sum(l => l.ForeignTaxPaid) + those.Sum(s => s.ForeignTaxCredits),
            o.TaxWithheld + those.Sum(s => s.TfnWithheld),
            o.GrossIncome - dropped.Sum(l => l.GrossIncome) + those.Sum(s => s.AssessableIncome));
        return (new TaxableIncomeReport(summary, lines), replaced);
    }

    private static decimal Trust(FundTaxStatement s) => s.OtherIncome + s.Ncmi + s.ForeignIncome;
}
