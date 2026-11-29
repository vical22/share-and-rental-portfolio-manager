-- =============================================
-- COU: the client's own wallets on Crypto exchange feeds (read from public blockchain explorers)
-- Date:        30-Nov-2026
-- Safe to run more than once. A wallet is a row of tblCouExchangeFeed whose strExchange starts with 'wallet-'.
-- =============================================

IF COL_LENGTH('dbo.tblCouExchangeFeed', 'strLabel') IS NULL
    ALTER TABLE dbo.tblCouExchangeFeed ADD strLabel NVARCHAR(100) NULL;     -- a wallet's name, e.g. Ledger cold wallet
GO
IF COL_LENGTH('dbo.tblCouExchangeFeed', 'strNetwork') IS NULL
    ALTER TABLE dbo.tblCouExchangeFeed ADD strNetwork VARCHAR(30) NULL;     -- bitcoin, ethereum
GO
IF COL_LENGTH('dbo.tblCouExchangeFeed', 'strAddresses') IS NULL
    ALTER TABLE dbo.tblCouExchangeFeed ADD strAddresses NVARCHAR(MAX) NULL; -- public addresses, one per line
GO
