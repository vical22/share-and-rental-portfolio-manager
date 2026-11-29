// COU addition (see cou/README.md): one fund held on two platforms in the same year.
using PortfolioManager.Core.Imports;

namespace PortfolioManager.Core.Tax;

/// <summary>
/// A fund held on two platforms in one year (moved from Vanguard to Betashares) gets an annual statement from each, but the
/// portfolio keeps one statement per fund per year. Statements read from a platform's file say which platform in their comment,
/// so an import adds a statement from another platform to the one already entered, and replaces one from the same platform.
/// </summary>
public static class FundStatementSources
{
    /// <summary>The platform names the readers put at the start of their comments.</summary>
    public static readonly IReadOnlyList<string> Known = ["Vanguard Personal Investor", "Betashares Direct"];

    public static IReadOnlyList<string> Of(string? comment) =>
        Known.Where(k => comment?.Contains(k, StringComparison.OrdinalIgnoreCase) == true).ToList();

    private enum Action { Replace, Add, Refuse }

    private static (Action Action, FundTaxStatement? Existing) Decide(IEnumerable<FundTaxStatement> existing, FundTaxStatement row)
    {
        var old = existing.FirstOrDefault(e => e.Year == row.Year
            && e.ExchangeCode.Equals(row.ExchangeCode, StringComparison.OrdinalIgnoreCase) && e.StockCode.Equals(row.StockCode, StringComparison.OrdinalIgnoreCase));
        var incoming = Of(row.Comment);
        var have = Of(old?.Comment);
        if (old is null || incoming.Count != 1 || have.Count == 0)
            return (Action.Replace, old); // nothing there, a typed-in or plain CSV statement, or one entered by hand
        if (!have.Contains(incoming[0]))
            return (Action.Add, old);
        return have.Count == 1 ? (Action.Replace, old) : (Action.Refuse, old);
    }

    /// <summary>Says on each preview line what saving it will do with a statement already entered for the fund and year.</summary>
    public static ImportPreview<FundTaxStatement> Annotate(ImportPreview<FundTaxStatement> preview, IReadOnlyList<FundTaxStatement> existing) =>
        preview with
        {
            Lines = preview.Lines.Select(l =>
            {
                if (l.Value is not { } row)
                    return l;
                var (action, old) = Decide(existing, row);
                return action switch
                {
                    Action.Add => l with { Warnings = [.. l.Warnings, $"Will be added to the {string.Join(" + ", Of(old!.Comment))} statement already entered (cash {old.CashDistribution:N2}), for the fund held on both."] },
                    Action.Refuse => l with
                    {
                        Value = null,
                        Errors = [.. l.Errors, $"The statement already entered adds {string.Join(" + ", Of(old!.Comment))} together, so this file can't replace its {Of(row.Comment)[0]} part. Delete that statement, then import both files again."],
                    },
                    _ when old is not null => l with { Warnings = [.. l.Warnings, "Replaces the statement already entered."] },
                    _ => l,
                };
            }).ToList(),
        };

    /// <summary>The rows to save: each one added to the statement already entered where it comes from another platform.</summary>
    public static IReadOnlyList<FundTaxStatement> Merge(IReadOnlyList<FundTaxStatement> existing, IEnumerable<FundTaxStatement> rows) =>
        rows.Select(row => Decide(existing, row) is (Action.Add, { } old) ? Add(old, row) : row).ToList();

    private static FundTaxStatement Add(FundTaxStatement a, FundTaxStatement b)
    {
        var net = a.CostBaseDecrease - a.CostBaseIncrease + b.CostBaseDecrease - b.CostBaseIncrease;
        var comment = $"{a.Comment} + {b.Comment}";
        return b with
        {
            CashDistribution = a.CashDistribution + b.CashDistribution,
            Franked = a.Franked + b.Franked,
            FrankingCredits = a.FrankingCredits + b.FrankingCredits,
            Unfranked = a.Unfranked + b.Unfranked,
            Interest = a.Interest + b.Interest,
            OtherIncome = a.OtherIncome + b.OtherIncome,
            Ncmi = a.Ncmi + b.Ncmi,
            DiscountedGain = a.DiscountedGain + b.DiscountedGain,
            OtherGain = a.OtherGain + b.OtherGain,
            ForeignIncome = a.ForeignIncome + b.ForeignIncome,
            ForeignTaxCredits = a.ForeignTaxCredits + b.ForeignTaxCredits,
            TfnWithheld = a.TfnWithheld + b.TfnWithheld,
            CostBaseIncrease = Math.Max(0, -net),
            CostBaseDecrease = Math.Max(0, net),
            Comment = comment.Length > 500 ? comment[..500] : comment,
        };
    }
}
