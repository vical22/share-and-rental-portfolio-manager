-- =============================================
-- COU: crypto transfers to follow up (Crypto transfers to follow up page)
-- Date:        30-Nov-2026
-- Safe to run more than once.
--   tblCouCryptoTransfer  coins moved off or onto an exchange, read by the exchange feeds, until it's known where they
--                         went (the client's own wallet, a sale or gift) or came from
-- =============================================

IF OBJECT_ID('dbo.tblCouCryptoTransfer', 'U') IS NULL
CREATE TABLE dbo.tblCouCryptoTransfer
(
    iUserId              INT             NOT NULL, -- the portfolio
    strExchange          VARCHAR(30)     NOT NULL,
    strReference         NVARCHAR(200)   NOT NULL, -- the exchange's id for the withdrawal or deposit
    bOut                 BIT             NOT NULL, -- 1: off the exchange; 0: onto it
    strCoin              NVARCHAR(30)    NOT NULL,
    decQuantity          DECIMAL(28, 10) NOT NULL, -- what arrived at the other end
    decFee               DECIMAL(28, 10) NOT NULL CONSTRAINT DF_tblCouCryptoTransfer_Fee DEFAULT (0), -- network fee, in the coin
    dtmTime              DATETIME2(0)    NOT NULL, -- Sydney time
    strAddress           NVARCHAR(300)   NULL,
    strTxId              NVARCHAR(300)   NULL,
    strStatus            VARCHAR(20)     NOT NULL, -- Pending, OwnAccount, Disposed, Recorded, Ignored
    strNote              NVARCHAR(500)   NULL,
    strMatchedExchange   VARCHAR(30)     NULL,     -- the other end, when matched to a transfer on another exchange
    strMatchedReference  NVARCHAR(200)   NULL,
    dtmImported          DATETIME2(0)    NOT NULL CONSTRAINT DF_tblCouCryptoTransfer_Imported DEFAULT (SYSUTCDATETIME()),
    dtmResolved          DATETIME2(0)    NULL,     -- UTC
    CONSTRAINT PK_tblCouCryptoTransfer PRIMARY KEY (iUserId, strExchange, strReference)
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_tblCouCryptoTransfer_Status' AND object_id = OBJECT_ID('dbo.tblCouCryptoTransfer'))
    CREATE INDEX IX_tblCouCryptoTransfer_Status ON dbo.tblCouCryptoTransfer (iUserId, strStatus);
GO
