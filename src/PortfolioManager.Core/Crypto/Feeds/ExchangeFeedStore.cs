using System.Text.Json;
using Dapper;
using PortfolioManager.Core.Data;

namespace PortfolioManager.Core.Crypto.Feeds;

/// <summary>COU: encrypts exchange keys before they are stored. The web app supplies one built on ASP.NET Data Protection.</summary>
public interface IExchangeKeyProtector
{
    string Protect(string plain);

    /// <summary>Null when it can't be read back (e.g. the server's encryption keys were lost).</summary>
    string? Unprotect(string protectedText);
}

public sealed record ExchangeFeedConnection(
    string Exchange,
    string? KeyHint,
    string? ExtraCoins,
    DateTime? FetchedToUtc,
    DateTime? LastCheckedUtc,
    string? LastResult,
    string? Label = null,
    string? Network = null,
    string? Addresses = null)
{
    public const string WalletPrefix = "wallet-";
    public bool IsWallet => Exchange.StartsWith(WalletPrefix, StringComparison.Ordinal);
}

/// <summary>
/// COU: each portfolio's exchange keys (tblCouExchangeFeed, encrypted; the database never holds a plain key) and the
/// references of every exchange transaction imported (tblCouExchangeFeedItem), so fetching again never adds one twice.
/// </summary>
public sealed class ExchangeFeedStore(IDbConnectionFactory db, IExchangeKeyProtector protector)
{
    public async Task<IReadOnlyList<ExchangeFeedConnection>> GetAllAsync(int portfolioId)
    {
        await using var con = db.Create();
        var rows = await con.QueryAsync(
            "SELECT strExchange, strKeyHint, strExtraCoins, dtmFetchedTo, dtmLastChecked, strLastResult, strLabel, strNetwork, strAddresses FROM tblCouExchangeFeed WHERE iUserId = @portfolioId ORDER BY strLabel",
            new { portfolioId });
        return rows.Select(r => new ExchangeFeedConnection((string)r.strExchange, (string?)r.strKeyHint, (string?)r.strExtraCoins,
            Utc((DateTime?)r.dtmFetchedTo), Utc((DateTime?)r.dtmLastChecked), (string?)r.strLastResult,
            (string?)r.strLabel, (string?)r.strNetwork, (string?)r.strAddresses)).ToList();
    }

    /// <summary>
    /// Adds a wallet (or replaces an existing one's label and addresses). The addresses are public, so they're also
    /// kept in plain text to show on the page. Returns the wallet's feed id.
    /// </summary>
    public async Task<string> SaveWalletAsync(int portfolioId, string? walletId, string label, string network, IReadOnlyList<string> addresses, int? loginId)
    {
        var id = walletId is { Length: > 0 } w && w.StartsWith(ExchangeFeedConnection.WalletPrefix, StringComparison.Ordinal)
            ? w : ExchangeFeedConnection.WalletPrefix + Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6));
        var joined = string.Join("\n", addresses);
        var json = JsonSerializer.Serialize(new Stored(network, joined));
        var name = label.Trim().Length > 100 ? label.Trim()[..100] : label.Trim();
        await using var con = db.Create();
        await con.ExecuteAsync("""
            IF EXISTS (SELECT 1 FROM tblCouExchangeFeed WHERE iUserId = @portfolioId AND strExchange = @id)
                UPDATE tblCouExchangeFeed SET strCredentialsProtected = @p, strLabel = @name, strNetwork = @network, strAddresses = @joined,
                    strKeyHint = NULL, iSavedByLoginId = @loginId, dtmSaved = SYSUTCDATETIME()
                WHERE iUserId = @portfolioId AND strExchange = @id;
            ELSE
                INSERT tblCouExchangeFeed (iUserId, strExchange, strCredentialsProtected, strLabel, strNetwork, strAddresses, iSavedByLoginId)
                VALUES (@portfolioId, @id, @p, @name, @network, @joined, @loginId);
            """, new { portfolioId, id, p = protector.Protect(json), name, network, joined, loginId });
        return id;
    }

    public async Task SaveKeyAsync(int portfolioId, string exchange, string key, string secret, int? loginId)
    {
        var json = JsonSerializer.Serialize(new Stored(key.Trim(), secret.Trim()));
        var hint = key.Trim() is { Length: > 4 } k ? "…" + k[^4..] : null;
        await using var con = db.Create();
        await con.ExecuteAsync("""
            IF EXISTS (SELECT 1 FROM tblCouExchangeFeed WHERE iUserId = @portfolioId AND strExchange = @exchange)
                UPDATE tblCouExchangeFeed SET strCredentialsProtected = @p, strKeyHint = @hint, iSavedByLoginId = @loginId, dtmSaved = SYSUTCDATETIME()
                WHERE iUserId = @portfolioId AND strExchange = @exchange;
            ELSE
                INSERT tblCouExchangeFeed (iUserId, strExchange, strCredentialsProtected, strKeyHint, iSavedByLoginId)
                VALUES (@portfolioId, @exchange, @p, @hint, @loginId);
            """, new { portfolioId, exchange, p = protector.Protect(json), hint, loginId });
    }

    public async Task SaveExtraCoinsAsync(int portfolioId, string exchange, string? coins)
    {
        await using var con = db.Create();
        await con.ExecuteAsync("UPDATE tblCouExchangeFeed SET strExtraCoins = @coins WHERE iUserId = @portfolioId AND strExchange = @exchange",
            new { portfolioId, exchange, coins = string.IsNullOrWhiteSpace(coins) ? null : coins.Trim().ToUpperInvariant() });
    }

    /// <summary>Deletes the key. What was imported stays remembered, so a new key won't add it again.</summary>
    public async Task RemoveAsync(int portfolioId, string exchange)
    {
        await using var con = db.Create();
        await con.ExecuteAsync("DELETE tblCouExchangeFeed WHERE iUserId = @portfolioId AND strExchange = @exchange", new { portfolioId, exchange });
    }

    /// <summary>Null when no key is saved; throws when it is saved but can't be decrypted.</summary>
    public async Task<ExchangeCredentials?> GetCredentialsAsync(int portfolioId, string exchange)
    {
        await using var con = db.Create();
        var row = await con.QuerySingleOrDefaultAsync(
            "SELECT strCredentialsProtected, strExtraCoins FROM tblCouExchangeFeed WHERE iUserId = @portfolioId AND strExchange = @exchange",
            new { portfolioId, exchange });
        if (row is null)
            return null;
        var json = protector.Unprotect((string)row.strCredentialsProtected)
            ?? throw new ExchangeFeedException("The saved key can't be decrypted (the server's encryption keys have changed). Remove it and save it again.");
        var s = JsonSerializer.Deserialize<Stored>(json)!;
        return new ExchangeCredentials(s.Key, s.Secret, (string?)row.strExtraCoins);
    }

    public async Task SetResultAsync(int portfolioId, string exchange, string result, DateTime? fetchedToUtc = null)
    {
        await using var con = db.Create();
        await con.ExecuteAsync("""
            UPDATE tblCouExchangeFeed SET strLastResult = LEFT(@result, 1000), dtmLastChecked = SYSUTCDATETIME(),
                dtmFetchedTo = CASE WHEN @fetchedToUtc IS NULL THEN dtmFetchedTo
                                    WHEN dtmFetchedTo IS NULL OR dtmFetchedTo < @fetchedToUtc THEN @fetchedToUtc ELSE dtmFetchedTo END
            WHERE iUserId = @portfolioId AND strExchange = @exchange
            """, new { portfolioId, exchange, result, fetchedToUtc });
    }

    public async Task<IReadOnlySet<string>> GetImportedAsync(int portfolioId, string exchange)
    {
        await using var con = db.Create();
        var refs = await con.QueryAsync<string>(
            "SELECT strReference FROM tblCouExchangeFeedItem WHERE iUserId = @portfolioId AND strExchange = @exchange", new { portfolioId, exchange });
        return refs.ToHashSet(StringComparer.Ordinal);
    }

    public async Task AddImportedAsync(int portfolioId, string exchange, IEnumerable<string> references)
    {
        await using var con = db.Create();
        await con.OpenAsync();
        await using var tx = await con.BeginTransactionAsync();
        foreach (var reference in references.Distinct())
            await con.ExecuteAsync("""
                IF NOT EXISTS (SELECT 1 FROM tblCouExchangeFeedItem WHERE iUserId = @portfolioId AND strExchange = @exchange AND strReference = @reference)
                    INSERT tblCouExchangeFeedItem (iUserId, strExchange, strReference) VALUES (@portfolioId, @exchange, @reference)
                """, new { portfolioId, exchange, reference = reference.Length > 200 ? reference[..200] : reference }, tx);
        await tx.CommitAsync();
    }

    /// <summary>Forgets what was imported from the exchange (after deleting those transactions), so the next fetch brings it all back.</summary>
    public async Task ForgetImportedAsync(int portfolioId, string exchange)
    {
        await using var con = db.Create();
        await con.ExecuteAsync("""
            DELETE tblCouExchangeFeedItem WHERE iUserId = @portfolioId AND strExchange = @exchange;
            UPDATE tblCouExchangeFeed SET dtmFetchedTo = NULL WHERE iUserId = @portfolioId AND strExchange = @exchange;
            """, new { portfolioId, exchange });
    }

    private static DateTime? Utc(DateTime? d) => d is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;

    private sealed record Stored(string Key, string Secret);
}
