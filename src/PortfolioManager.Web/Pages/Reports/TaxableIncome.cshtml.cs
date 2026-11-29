using PortfolioManager.Core.Portfolios;
using PortfolioManager.Core.Tax;
using PortfolioManager.Core.TaxWork;
using PortfolioManager.Web.Services;

namespace PortfolioManager.Web.Pages.Reports;

public class TaxableIncomeModel(CurrentPortfolio current, TaxableIncomeService income, CgtDiscountService cgt, RentalService rentals,
    FundTaxStatementService statements) : PeriodReportModel // COU: statements
{
    public PortfolioSummary? Portfolio { get; private set; }
    public TaxableIncomeReport Report { get; private set; } = TaxableIncomeService.Map(null, []);
    public CgtReturnReport? CapitalGains { get; private set; }

    /// <summary>COU: funds whose line is their annual tax statement (TaxableIncomeStatements.cs).</summary>
    public IReadOnlySet<string> FromStatement { get; private set; } = new HashSet<string>();

    /// <summary>Item 21 rental schedules, for a financial year only (the schedule is yearly).</summary>
    public RentalSchedule Rentals { get; private set; } = RentalSchedule.None;

    public async Task OnGetAsync()
    {
        ResolvePeriod();
        Portfolio = await current.GetSelectedAsync();
        if (Portfolio is null)
            return;

        Report = await income.GetAsync(Portfolio.PortfolioId, Period.From, Period.To);
        if (Period.FinancialYear is { } fy) // COU: a fund with a statement for the year shows the statement
            (Report, FromStatement) = TaxableIncomeStatements.Apply(Report, await statements.GetAsync(Portfolio.PortfolioId), fy);
        CapitalGains = await cgt.GetReturnAsync(Portfolio.PortfolioId, Portfolio.EntityType, Period);
        if (Period.FinancialYear is { } year)
            Rentals = await rentals.GetYearAsync(Portfolio.PortfolioId, year);
    }
}
