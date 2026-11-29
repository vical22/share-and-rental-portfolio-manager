// COU addition (see cou/README.md)
using PortfolioManager.Core.Imports;

namespace PortfolioManager.Tests;

public class FundStatementPdfTests
{
    // The Vanguard Personal Investor Annual Tax Report as PdfPig lines (made-up figures, same layout)
    private static List<FundStatementPdf.Line> Report(string capitalGainsTotal = "$220.00") =>
        """
        Vanguard Personal Investor Annual Tax Report
        1 July 2024 to 30 June 2025
        Franked amount (inclusive of franking credits) $130.00 13C
        Gross trust distribution income $236.00
        Gross foreign income $330.00
        CGT concession $100.00 18
        TFN withholding tax from gross interest $0.00 10M
        Total current year capital gains {GAINS} 18H
        Australian trust distribution income and tax information
        Australian income
        Franked amount
        (including franking tax
        Code Investment product credits) Unfranked amounts Franking tax credits Interest income Other deductions
        Vanguard MSCI Index
        VGS $0.00 $0.00 $0.00 $1.00 $0.00
        International Shares ETF
        Vanguard Australian Shares
        VAS $130.00 $40.00 $30.00 $5.00 $0.00
        Index ETF
        Total Australian trust distributions $130.00 $40.00 $30.00 $6.00 $0.00
        NCMI – Primary Primary Production Other income - Other Income excl. Other Income -
        Code Investment product Production Excl. NCMI Other income CBMI NCMI NCMI
        VGS $0.00 $0.00 $0.00 $0.00 $0.00 $0.00
        VAS $0.00 $0.00 $50.00 $1.00 $2.00 $7.00
        Total Australian trust distributions $0.00 $0.00 $50.00 $1.00 $2.00 $7.00
        Early-Stage Venture Capital
        Code Investment product Limited Partnership Tax Offset Early-Stage Venture Investor Tax Offset Other Refundable tax offsets
        VGS $0.00 $0.00 $0.00
        VAS $0.00 $0.00 $0.00
        Total Australian trust distributions $0.00 $0.00 $0.00
        Trust distributions from foreign source
        Assessable foreign source Foreign income tax
        Code Investment product income (Including tax offsets) Attributable income CFC Non-taxable income offsets
        VGS Vanguard MSCI Index International Shares ETF $300.00 $0.00 $0.00 $40.00
        VAS Vanguard Australian Shares Index ETF $30.00 $0.00 $0.00 $2.00
        Total Australian trust distributions $330.00 $0.00 $0.00 $42.00
        Non-assessable income
        Code Investment product Return of capital Tax free Tax deferred Tax exempt non-exempt income
        VGS Vanguard MSCI Index International Shares ETF $0.00 $0.00 $0.00 $0.00 $0.00
        VAS Vanguard Australian Shares Index ETF $0.00 $0.00 $0.00 $0.00 $0.00
        Total Australian trust distributions $0.00 $0.00 $0.00 $0.00 $0.00
        Capital gains
        Discounted capital gains Discounted capital gains Discounted capital gains Discounted capital gains Discounted capital gains
        Code Investment product TAP TAP - CBMI TAP excluding NCMI TAP - NCMI non-TAP
        VGS $0.00 $0.00 $0.00 $0.00 $90.00
        VAS $0.00 $0.00 $0.00 $0.00 $10.00
        Total Australian trust distributions $0.00 $0.00 $0.00 $0.00 $100.00
        CGT CGT concession CGT concession CGT concession - Index capital gains Index capital gains
        Code Investment product concession - CBMI excluding NCMI NCMI TAP non-TAP
        VGS $90.00 $0.00 $0.00 $0.00 $0.00 $0.00
        VAS $10.00 $0.00 $0.00 $0.00 $0.00 $0.00
        Page 9 of 12
        Account number: 12345678
        CGT CGT concession CGT concession CGT concession - Index capital gains Index capital gains
        Code Investment product concession - CBMI excluding NCMI NCMI TAP non-TAP
        Total Australian trust distributions $100.00 $0.00 $0.00 $0.00 $0.00 $0.00
        Other capital gains TAP - Other capital gains TAP Other capital gains TAP - Other capital gains non-
        Code Investment product Other capital gains TAP CBMI excluding NCMI NCMI TAP
        VGS $0.00 $0.00 $0.00 $0.00 $20.00
        VAS $0.00 $0.00 $0.00 $0.00 $0.00
        Total Australian trust distributions $0.00 $0.00 $0.00 $0.00 $20.00
        - Indexation Foreign offset - Discounted Discounted Foreign capital Foreign offset Concessional
        Code Investment product method CGT - Indexed method method gains - Other credits - Other method
        VGS $0.00 $0.00 $0.00 $0.00 $0.00 $0.00 $0.00
        VAS $0.00 $0.00 $0.00 $0.00 $0.00 $0.00 $0.00
        Total Australian trust distributions $0.00 $0.00 $0.00 $0.00 $0.00 $0.00 $0.00
        TFN withholding credits and non-resident withholding tax information
        Code Investment product TFN withholding credits Non-resident withholding tax
        VAS Vanguard Australian Shares Index ETF $0.00 $0.00
        VGS Vanguard MSCI Index International Shares ETF $0.00 $0.00
        Page 11 of 12
        Code Investment product TFN withholding credits Non-resident withholding tax
        Total $0.00 $0.00
        AMIT cost base net amount information
        Code Investment product Excess (reduce cost base) Shortfall (increase cost base)
        VGS.XASX.AU Vanguard MSCI Index International Shares ETF $0.00 $60.00
        VAS.XASX.AU Vanguard Australian Shares Index ETF $4.00 $0.00
        Total $4.00 $60.00
        """.Replace("{GAINS}", capitalGainsTotal)
        .Split('\n').Select(l => new FundStatementPdf.Line(1, l.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries))).ToList();

    [Fact]
    public void Vanguard_tax_report_becomes_one_statement_per_fund()
    {
        var (csv, error) = FundStatementPdf.ToCsv(Report());
        Assert.Null(error);
        var p = FundStatementCsv.Parse(csv!);
        Assert.Null(p.FileError);
        Assert.All(p.Lines, l => Assert.Empty(l.Errors));
        Assert.All(p.Lines, l => Assert.Empty(l.Warnings)); // the cash ties to the parts
        var s = p.ValidRows.ToDictionary(x => x.StockCode);
        Assert.Equal(["VAS", "VGS"], s.Keys.Order());

        var vas = s["VAS"];
        Assert.Equal(("ASX", 2025), (vas.ExchangeCode, vas.Year));
        Assert.Equal((100m, 30m, 40m, 5m), (vas.Franked, vas.FrankingCredits, vas.Unfranked, vas.Interest)); // franked excludes the credits
        Assert.Equal((53m, 7m), (vas.OtherIncome, vas.Ncmi)); // other income, CBMI and excl. NCMI add up; NCMI apart
        Assert.Equal((30m, 2m, 10m, 0m), (vas.ForeignIncome, vas.ForeignTaxCredits, vas.DiscountedGain, vas.OtherGain));
        Assert.Equal((0m, 4m), (vas.CostBaseIncrease, vas.CostBaseDecrease));
        // 100 + 40 + 5 + 53 + 7 + (30 - 2) + 2 x 10 + 4 excess
        Assert.Equal(257m, vas.CashDistribution);

        var vgs = s["VGS"];
        Assert.Equal((1m, 300m, 40m, 90m, 20m, 60m), (vgs.Interest, vgs.ForeignIncome, vgs.ForeignTaxCredits, vgs.DiscountedGain, vgs.OtherGain, vgs.CostBaseIncrease));
        // 1 + (300 - 40) + 2 x 90 + 20 - 60 shortfall
        Assert.Equal(401m, vgs.CashDistribution);
        Assert.Contains("Annual Tax Report 2024-25", vgs.Comment);
    }

    [Fact]
    public void Figures_that_dont_tie_to_the_report_totals_are_refused()
    {
        var (csv, error) = FundStatementPdf.ToCsv(Report(capitalGainsTotal: "$999.00"));
        Assert.Null(csv);
        Assert.Contains("Total current year capital gains", error);
    }

    [Fact]
    public void Other_pdfs_say_what_can_be_read()
    {
        var (csv, error) = FundStatementPdf.ToCsv([new FundStatementPdf.Line(1, ["Some", "other", "statement"])]);
        Assert.Null(csv);
        Assert.Contains("Vanguard Personal Investor Annual Tax Report", error);
    }
}
