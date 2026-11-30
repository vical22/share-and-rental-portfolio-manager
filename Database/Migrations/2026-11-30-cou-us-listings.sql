-- =============================================
-- COU: US listings (which exchange a US ticker trades on), for share trade imports whose file only says "US"
-- Date:        30-Nov-2026
-- Safe to run more than once.
--   tblCouUsListing  every listed US security from Nasdaq Trader's symbol directory, replaced weekly by
--                    cou/us-listings/us_listings.py. Reference data, not a portfolio's: nothing else depends on it.
-- =============================================

IF OBJECT_ID('dbo.tblCouUsListing', 'U') IS NULL
CREATE TABLE dbo.tblCouUsListing
(
    strStockCode          VARCHAR(20)    NOT NULL, -- e.g. MSFT, BRK.B
    strStockExchangeCode  VARCHAR(20)    NOT NULL, -- NASDAQ, NYSE, NYSEARCA, AMEX, BATS
    strName               NVARCHAR(300)  NULL,
    bEtf                  BIT            NOT NULL CONSTRAINT DF_tblCouUsListing_Etf DEFAULT (0),
    dtmLoaded             DATETIME2(0)   NOT NULL CONSTRAINT DF_tblCouUsListing_Loaded DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT PK_tblCouUsListing PRIMARY KEY (strStockCode)
);
GO
