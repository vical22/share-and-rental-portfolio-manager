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
        var timeout = TimeSpan.FromSeconds(60);
        services.AddHttpClient<CoinSpotFeed>(c => c.Timeout = timeout);
        services.AddHttpClient<SwyftxFeed>(c => c.Timeout = timeout);
        services.AddHttpClient<CoinbaseFeed>(c => c.Timeout = timeout);
        services.AddHttpClient<BinanceFeed>(c => c.Timeout = timeout);
        services.AddHttpClient<BinanceUsdPrices>(c => c.Timeout = timeout);
        services.AddTransient<IExchangeFeed>(sp => sp.GetRequiredService<CoinSpotFeed>());
        services.AddTransient<IExchangeFeed>(sp => sp.GetRequiredService<SwyftxFeed>());
        services.AddTransient<IExchangeFeed>(sp => sp.GetRequiredService<CoinbaseFeed>());
        services.AddTransient<IExchangeFeed>(sp => sp.GetRequiredService<BinanceFeed>());
        services.AddSingleton<IExchangeKeyProtector, ExchangeKeyProtector>();
        services.AddScoped<ExchangeFeedStore>();
        return services;
    }
}
