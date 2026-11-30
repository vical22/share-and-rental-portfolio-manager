// COU addition (see cou/README.md): Import > Share trades looks up the US exchange of trades whose file only says "US"
// (Core/Imports/UsListings.cs). Called with one line from Pages/Import/Trades.cshtml.cs, so nothing needs registering.
using System.Data.Common;
using PortfolioManager.Core.Imports;

namespace PortfolioManager.Web.Services;

public static class CouUsExchanges
{
    public static async Task<ImportPreview<ShareTradeRow>> FillAsync(IServiceProvider services, ImportPreview<ShareTradeRow> preview)
    {
        var codes = UsListingLookup.GuessedCodes(preview).ToList();
        if (codes.Count == 0)
            return preview;
        try
        {
            var lookup = ActivatorUtilities.CreateInstance<UsListingLookup>(services);
            return UsListingLookup.Apply(preview, await lookup.FindAsync(codes));
        }
        catch (DbException e)
        {
            // The preview still works on the NASDAQ guess, each line saying so
            services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(CouUsExchanges)).LogWarning(e, "US listings lookup failed");
            return preview;
        }
    }
}
