-- =============================================
-- COU: crypto exchange API feeds (Import, Crypto exchange feeds page)
-- Date:        29-Nov-2026
-- Safe to run more than once.
--   tblCouExchangeFeed      one row per portfolio and exchange: the encrypted key and secret, and the last fetch
--   tblCouExchangeFeedItem  every exchange transaction imported, so fetching again never adds one twice
-- =============================================

IF OBJECT_ID('dbo.tblCouExchangeFeed', 'U') IS NULL
CREATE TABLE dbo.tblCouExchangeFeed
(
    iUserId                  INT            NOT NULL, -- the portfolio
    strExchange              VARCHAR(30)    NOT NULL, -- binance, coinbase, coinspot, swyftx
    strCredentialsProtected  NVARCHAR(MAX)  NOT NULL, -- encrypted by the web app; never the plain key or secret
    strKeyHint               NVARCHAR(10)   NULL,     -- last four characters of the key, to show which key is saved
    strExtraCoins            NVARCHAR(500)  NULL,     -- Binance: coins no longer held whose trades should be read too
    dtmFetchedTo             DATETIME2(0)   NULL,     -- UTC: transactions up to here have been fetched and imported
    dtmLastChecked           DATETIME2(0)   NULL,     -- UTC
    strLastResult            NVARCHAR(1000) NULL,
    iSavedByLoginId          INT            NULL,
    dtmSaved                 DATETIME2(0)   NOT NULL CONSTRAINT DF_tblCouExchangeFeed_Saved DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT PK_tblCouExchangeFeed PRIMARY KEY (iUserId, strExchange)
);
GO

IF OBJECT_ID('dbo.tblCouExchangeFeedItem', 'U') IS NULL
CREATE TABLE dbo.tblCouExchangeFeedItem
(
    iUserId       INT            NOT NULL,
    strExchange   VARCHAR(30)    NOT NULL,
    strReference  NVARCHAR(200)  NOT NULL, -- the exchange's id for the trade, convert or reward
    dtmImported   DATETIME2(0)   NOT NULL CONSTRAINT DF_tblCouExchangeFeedItem_Imported DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT PK_tblCouExchangeFeedItem PRIMARY KEY (iUserId, strExchange, strReference)
);
GO
