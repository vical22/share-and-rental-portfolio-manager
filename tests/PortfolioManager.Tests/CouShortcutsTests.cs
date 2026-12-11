using PortfolioManager.Core.Portfolios;
using PortfolioManager.Web.Services;

namespace PortfolioManager.Tests;

/// <summary>The COU shortcut strip: every link is a page that is also in the main menu, and the layout draws it.</summary>
public class CouShortcutsTests
{
    private static string Repo([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    [Fact]
    public void Every_shortcut_is_a_page_in_the_main_menu()
    {
        var usage = new MenuUsage(false, false, false, "Individual", null, null, 5, true);
        var menuPages = MainMenu.All(new MenuContext(usage, false, "GST"))
            .SelectMany(s => s.Groups).SelectMany(g => g.Items).Select(i => i.Page).ToHashSet();
        Assert.NotEmpty(CouShortcuts.All);
        foreach (var s in CouShortcuts.All)
        {
            Assert.True(menuPages.Contains(s.Page), $"{s.Label} links to {s.Page}, which is not in the main menu");
            var file = Path.Combine(Repo(), "src", "PortfolioManager.Web", "Pages", s.Page.TrimStart('/') + ".cshtml");
            var index = Path.Combine(Repo(), "src", "PortfolioManager.Web", "Pages", s.Page.TrimStart('/'), "Index.cshtml");
            Assert.True(File.Exists(file) || File.Exists(index), $"{s.Label} links to {s.Page}, which has no page");
        }
    }

    [Fact]
    public void Shortcut_labels_are_not_repeated()
    {
        Assert.Equal(CouShortcuts.All.Count, CouShortcuts.All.Select(s => s.Label).Distinct().Count());
        Assert.Equal(CouShortcuts.All.Count, CouShortcuts.All.Select(s => s.Page).Distinct().Count());
    }

    [Fact]
    public void The_layout_draws_the_strip_and_the_build_adds_its_styles()
    {
        // An update to the original could drop the one COU line in the layout; this says so before it ships
        var layout = File.ReadAllText(Path.Combine(Repo(), "src", "PortfolioManager.Web", "Pages", "Shared", "_Layout.cshtml"));
        Assert.Contains("<partial name=\"_CouShortcuts\" />", layout);
        Assert.Contains("shortcuts.css", File.ReadAllText(Path.Combine(Repo(), "cou", "Dockerfile")));
    }
}
