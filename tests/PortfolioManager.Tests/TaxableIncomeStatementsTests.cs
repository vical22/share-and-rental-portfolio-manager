// COU addition (see cou/README.md)
using PortfolioManager.Core.Tax;

namespace PortfolioManager.Tests;

public class TaxableIncomeStatementsTests
{
    private static FundTaxStatement Statement(string code, int year) => new(0, "ASX", code, year, new DateOnly(year, 6, 30),
        CashDistribution: 257m, Franked: 100m, FrankingCredits: 30m, Unfranked: 40m, Interest: 5m, OtherIncome: 53m, Ncmi: 7m,
        DiscountedGain: 10m, OtherGain: 0m, ForeignIncome: 30m, ForeignTaxCredits: 2m, TfnWithheld: 0m, CostBaseIncrease: 0m,
        CostBaseDecrease: 4m, Comment: null);

    private static readonly TaxableIncomeReport Payouts = new(
        new TaxableIncomeSummary(Unfranked: 20m, Franked: 70m, FrankingCredits: 30m, Interest: 0m, TrustIncome: 0m, ForeignTaxPaid: 0m,
            TaxWithheld: 0m, GrossIncome: 400m),
        [
            new("ASX", "CBA", 2, 90m, 20m, 70m, 30m, 0m, 0m, 0m, 120m),
            new("ASX", "VAS", 1, 250m, 0m, 0m, 0m, 0m, 0m, 0m, 280m),
        ]);

    [Fact]
    public void A_fund_with_a_statement_shows_the_statement_instead_of_its_payouts()
    {
        var (report, fromStatement) = TaxableIncomeStatements.Apply(Payouts, [Statement("VAS", 2025), Statement("VGS", 2025)], 2025);

        Assert.Equal(["ASX:VAS", "ASX:VGS"], fromStatement.Order());
        Assert.Equal(["CBA", "VAS", "VGS"], report.Lines.Select(l => l.StockCode));
        var vas = report.Lines.Single(l => l.StockCode == "VAS");
        Assert.Equal((1, 257m, 40m, 100m, 30m, 5m), (vas.PaymentCount, vas.CashReceived, vas.Unfranked, vas.Franked, vas.FrankingCredits, vas.Interest));
        Assert.Equal((90m, 2m), (vas.TrustIncome, vas.ForeignTaxPaid)); // 53 other + 7 NCMI + 30 foreign
        Assert.Equal(265m, vas.GrossIncome); // 100 + 30 + 40 + 5 + 53 + 7 + 30
        Assert.Equal(0, report.Lines.Single(l => l.StockCode == "VGS").PaymentCount);

        var s = report.Summary;
        Assert.Equal((100m, 270m, 90m), (s.Unfranked, s.Franked, s.FrankingCredits)); // CBA's payouts kept, VAS's replaced
        Assert.Equal((10m, 180m, 4m), (s.Interest, s.TrustIncome, s.ForeignTaxPaid));
        Assert.Equal(400m - 280m + 2 * 265m, s.GrossIncome);
    }

    [Fact]
    public void Statements_for_other_years_change_nothing()
    {
        var (report, fromStatement) = TaxableIncomeStatements.Apply(Payouts, [Statement("VAS", 2024)], 2025);
        Assert.Same(Payouts, report);
        Assert.Empty(fromStatement);
    }
}
