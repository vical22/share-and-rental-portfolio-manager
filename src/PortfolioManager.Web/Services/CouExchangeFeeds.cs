using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using PortfolioManager.Core.Crypto.Feeds;

namespace PortfolioManager.Web.Services;

/// <summary>
/// COU: encrypts crypto exchange keys with ASP.NET Data Protection, the same key ring as the Navexa keys and the
/// sign-in cookie. The database only ever holds the encrypted text.
/// </summary>
public sealed class ExchangeKeyProtector(IDataProtectionProvider provider) : IExchangeKeyProtector
{
    private readonly IDataProtector _protector = provider.CreateProtector("Cou.ExchangeFeeds.Credentials.v1");

    public string Protect(string plain) => _protector.Protect(plain);

    public string? Unprotect(string protectedText)
    {
        try
        {
            return _protector.Unprotect(protectedText);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}

public static class CouExchangeFeeds
{
    /// <summary>COU: registers the exchange feeds; one line in Program.cs calls it.</summary>
    public static IServiceCollection AddCouExchangeFeeds(this IServiceCollection services)
    {
        // Some exchanges (Swyftx) refuse requests that don't say what's sending them
        void Configure(HttpClient c)
        {
            c.Timeout = TimeSpan.FromSeconds(60);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("PortfolioManager-ExchangeFeeds/1.0");
            c.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        }
        services.AddHttpClient<CoinSpotFeed>(Configure);
        services.AddHttpClient<SwyftxFeed>(Configure);
        services.AddHttpClient<CoinbaseFeed>(Configure);
        services.AddHttpClient<BtcMarketsFeed>(Configure);
        // Binance's public hourly prices value coin swaps and rewards for every feed. Binance itself is no longer a feed:
        // its API stopped giving full transaction history, so Binance comes in by CSV instead.
        services.AddHttpClient<BinanceUsdPrices>(Configure);
        services.AddHttpClient<WalletChains>(Configure);
        services.AddTransient<IExchangeFeed>(sp => sp.GetRequiredService<CoinSpotFeed>());
        services.AddTransient<IExchangeFeed>(sp => sp.GetRequiredService<SwyftxFeed>());
        services.AddTransient<IExchangeFeed>(sp => sp.GetRequiredService<CoinbaseFeed>());
        services.AddTransient<IExchangeFeed>(sp => sp.GetRequiredService<BtcMarketsFeed>());
        services.AddSingleton<IExchangeKeyProtector, ExchangeKeyProtector>();
        services.AddScoped<ExchangeFeedStore>();
        services.AddScoped<CryptoTransferStore>();
        return services;
    }
}
