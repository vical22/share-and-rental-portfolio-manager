namespace PortfolioManager.Web.Services;

/// <summary>One link in the COU shortcut strip under the top menu.</summary>
public sealed record CouShortcut(string Group, string Label, string Page);

/// <summary>
/// The pages COU uses every day, shown as one row of links under the top menu (Pages/Shared/_CouShortcuts.cshtml),
/// so they are one click from anywhere. To change the strip, change this list. Every page here must also be in
/// <see cref="MainMenu"/> (a test checks), so a page the original renames or removes is caught before it ships.
/// </summary>
public static class CouShortcuts
{
    public static readonly IReadOnlyList<CouShortcut> All =
    [
        new("Shares", "Import trades", "/Import/Trades"),
        new("Shares", "Holdings", "/Holdings"),
        new("Shares", "Share trades", "/Trades/Index"),
        new("Shares", "Fund tax statements", "/Payouts/FundStatements"),
        new("Crypto", "Exchange feeds", "/Import/ExchangeFeeds"),
        new("Crypto", "Transfers to follow up", "/Import/CryptoTransfers"),
        new("Reports", "Realised capital gains", "/Reports/CapitalGains"),
    ];
}
