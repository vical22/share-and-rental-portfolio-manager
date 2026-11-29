// COU addition (see cou/README.md)
using PortfolioManager.Core.Imports;
using PortfolioManager.Core.Tax;

namespace PortfolioManager.Tests;

public class FundStatementPlatformTests
{
    // Betashares Direct Tax Components Report layout, made-up figures
    private const string Betashares = """
        "This report is not a tax statement and it is not tax advice."
        "Holding","Ex Date","Payment Date","Total Income","Net Amount","TFN WHT","Franked Amount","Other income*","Foreign Source Income","Discounted Capital Gains","Other Capital Gains","CGT Concession","Foreign Income Tax","Franking Credits","NZ Franking Credits","Other Net FSI","Gross Amount","AMIT Decrease","AMIT Increase","Tax Deferred","Tax Free","Return of Capital"
        "VAS","2026-01-02","2026-01-19","700","698","0","500","150","20","0","0","0","2","200","0","20","900","30","0","0","0","0"
        "VAS","2026-04-01","2026-04-20","300","299","0","200","90","10","0","0","0","1","80","0","10","380","0","0","0","0","0"
        "HACK","2026-07-01","2026-07-16","60","58","0","0","0","10","100","5","100","2","0","0.04","10","60","0","155","0","0","0"
        "IZZ","2025-06-30","2025-07-10","10","10","0","0","0","10","0","0","0","0","0","0","10","10","0","0","0","0","0"
        """;

    [Fact]
    public void Betashares_components_add_up_to_one_statement_per_fund_per_year()
    {
        var (csv, error) = FundStatementPlatformCsv.Convert(Betashares);
        Assert.Null(error);
        var p = FundStatementCsv.Parse(csv!);
        Assert.Null(p.FileError);
        Assert.All(p.Lines, l => Assert.Empty(l.Errors));
        Assert.All(p.Lines, l => Assert.Empty(l.Warnings)); // each fund's cash ties to its parts
        var s = p.ValidRows.ToDictionary(x => (x.StockCode, x.Year));

        var vas = s[("VAS", 2026)];
        Assert.Equal((997m, 700m, 280m, 240m), (vas.CashDistribution, vas.Franked, vas.FrankingCredits, vas.OtherIncome));
        Assert.Equal((30m, 3m, 30m, 0m), (vas.ForeignIncome, vas.ForeignTaxCredits, vas.CostBaseDecrease, vas.CostBaseIncrease));
        Assert.Contains("Betashares Direct Tax Components Report 2025-26 (2 distributions)", vas.Comment);

        // Ex-date 1 July: the June distribution, so the year just ended
        var hack = s[("HACK", 2026)];
        Assert.Equal((58m, 100m, 5m, 155m), (hack.CashDistribution, hack.DiscountedGain, hack.OtherGain, hack.CostBaseIncrease));
        Assert.Contains("NZ franking credits 0.04 not included", hack.Comment);

        Assert.True(s.ContainsKey(("IZZ", 2025))); // ex-date 30 June 2025: 2024-25
    }

    [Fact]
    public void Other_csv_files_are_passed_on_unchanged()
    {
        var text = FundStatementCsv.Template + "\nASX,VAS,2026,100,,,,,,,,,,,,,,\n";
        Assert.Equal((text, (string?)null), FundStatementPlatformCsv.Convert(text));
    }

    private static FundTaxStatement S(string comment, decimal cash, decimal increase = 0, decimal decrease = 0) =>
        new(0, "ASX", "VAS", 2026, new DateOnly(2026, 6, 30), cash, Franked: cash, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, increase, decrease, comment);

    private static ImportPreview<FundTaxStatement> Preview(FundTaxStatement row) => new([new ParsedLine<FundTaxStatement>(2, "", row, [], [])]);

    [Fact]
    public void A_statement_from_the_other_platform_is_added_to_the_one_entered()
    {
        var vanguard = S("Vanguard Personal Investor Annual Tax Report 2025-26", 900, decrease: 10) with { Id = 7 };
        var betashares = S("Betashares Direct Tax Components Report 2025-26 (2 distributions)", 1000, increase: 25);

        var line = Assert.Single(FundStatementSources.Annotate(Preview(betashares), [vanguard]).Lines);
        Assert.NotNull(line.Value);
        Assert.Contains(line.Warnings, w => w.Contains("Will be added to the Vanguard Personal Investor statement"));

        var saved = Assert.Single(FundStatementSources.Merge([vanguard], [betashares]));
        Assert.Equal((1900m, 1900m, 15m, 0m), (saved.CashDistribution, saved.Franked, saved.CostBaseIncrease, saved.CostBaseDecrease));
        Assert.Equal(["Vanguard Personal Investor", "Betashares Direct"], FundStatementSources.Of(saved.Comment));
    }

    [Fact]
    public void The_same_platform_replaces_and_a_combined_statement_is_not_replaced_in_part()
    {
        var vanguard = S("Vanguard Personal Investor Annual Tax Report 2025-26", 900);
        var again = S("Vanguard Personal Investor Annual Tax Report 2025-26", 950);
        Assert.Equal(950m, Assert.Single(FundStatementSources.Merge([vanguard], [again])).CashDistribution);

        var both = S("Vanguard Personal Investor Annual Tax Report 2025-26 + Betashares Direct Tax Components Report 2025-26", 1900);
        var line = Assert.Single(FundStatementSources.Annotate(Preview(again), [both]).Lines);
        Assert.Null(line.Value);
        Assert.Contains(line.Errors, e => e.Contains("Delete that statement"));
    }
}
