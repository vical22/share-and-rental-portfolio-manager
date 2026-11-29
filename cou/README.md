# COU Business Advisors changes

This fork of [tonydarcy/share-and-rental-portfolio-manager](https://github.com/tonydarcy/share-and-rental-portfolio-manager)
(AGPL-3.0) is run by COU Business Advisors for its own client work. Branch `main` mirrors the original; branch **`cou`**
is what runs, and is `main` plus only the files below.

**Rule that keeps updates painless:** COU changes go in *new* files (`cou/`, `docker-compose.cou.yml`). Editing the
original's files is a last resort; keep any such edit small and list it here, because those are the only places an
update can clash.

| File | What it does |
|---|---|
| `docker-compose.cou.yml` | COU settings layered on the original `docker-compose.yml`: site name and address, SQL Server **Express**, data on the encrypted volume. `.env` (not in git) holds the database password and sets `COMPOSE_FILE` so plain `docker compose` uses both files |
| `cou/rba-fx/` | Loads the RBA's free daily exchange rates (table F11.1) as FOREX prices, so a foreign trade with no rate gets its date's RBA rate. `python3 -m unittest cou/rba-fx/test_rba_fx.py` runs its tests |
| `cou/branding/` | COU logo mark (menu bar), favicon and phone icons, and `brand.css` (charcoal menu bar with COU-blue underline, COU-blue buttons). Icons are made from the website's `logo-mark.svg` |
| `cou/dropzone/` | Turns every page-level file field (trade, price, crypto and bank imports, fund statements, prefill, backups, etc.) into a drag-and-drop box; the original file input stays inside it, so forms post as before. File fields in table rows, or squeezed into a line with a max-width (inspection photos), are left alone |
| `cou/Dockerfile` | The original `Dockerfile`'s steps plus copying `cou/branding` into `wwwroot` and appending `cou/dropzone` to `js/menu.js` and `css/site.css` *before* publishing (.NET serves static files from a list made at publish time). Records the original Dockerfile's sha256 prefix; `update.sh` stops if the original changes |
| `cou/price-updater/` | The original `PriceUpdater` (written for Windows Task Scheduler) as a container: EODHD end-of-day prices, then announced dividends and splits for held stocks, shown on Corporate actions > Announced. `run.sh` runs it (`--from yyyy-MM-dd` to go further back, `--build` to rebuild after an update); the API key is in `/srv/portfolio/eodhd.env` (mode 600, not in git). Not scheduled yet |
| `src/PortfolioManager.Core/Imports/FundStatementPdf.cs`, `tests/PortfolioManager.Tests/FundStatementPdfTests.cs` | Payouts > Fund statements also takes the **PDF** of a Vanguard Personal Investor Annual Tax Report: each fund's components are read (PdfPig), checked against the report's totals (gross trust income, gross foreign income, total capital gains), and written out as the Fund statements CSV, so the usual preview and save apply. The report has no cash figure per fund, so it is worked out from the components (what the AMIT amount ties to) |
| `src/PortfolioManager.Core/Imports/FundStatementPlatformCsv.cs`, `src/PortfolioManager.Core/Tax/FundStatementSources.cs`, `tests/PortfolioManager.Tests/FundStatementPlatformTests.cs` | Payouts > Fund statements also reads the **Betashares Direct Tax Components Report** CSV (one row per distribution, added up per fund per financial year; a 1 July ex-date counts in the year just ended; "Other income*" is all of 13U, so it goes to other income). A fund held on two platforms in a year (Vanguard then Betashares) gets the second platform's statement **added** to the first; the same platform again replaces; a combined statement isn't replaced in part (delete it and import both files again). The platform is read from the statement comment |
| `src/PortfolioManager.Core/Tax/TaxableIncomeStatements.cs`, `tests/PortfolioManager.Tests/TaxableIncomeStatementsTests.cs` | Reports > Taxable income for a financial year: a fund with an annual tax statement for that year shows the statement's figures instead of its payouts (badge "statement"), the same rule as the tax workpapers. Trust income there is other income + NCMI + foreign income, so each line adds up to its gross income |
| `src/PortfolioManager.Core/Prices/HeldSinceAnnouncementStore.cs` | Announced dividends and splits are fetched for stocks held today **and** any stock traded since the fetch's start date, so a holding sold in full still gets the dividends it paid while held |
| `src/PortfolioManager.Core/Crypto/Feeds/*`, `src/PortfolioManager.Web/Services/CouExchangeFeeds.cs`, `src/PortfolioManager.Web/Pages/Import/ExchangeFeeds.cshtml(.cs)`, `Database/Migrations/2026-11-29-cou-exchange-feeds.sql`, `tests/PortfolioManager.Tests/ExchangeFeedsTests.cs` | **Add > Import > Crypto exchange feeds (API)**: fetches a portfolios transactions from **CoinSpot, Swyftx, Coinbase and Binance** with a read-only key, written out as Import cryptos generic CSV so the same preview, duplicate checks and import apply. Keys are encrypted with Data Protection in `tblCouExchangeFeed` (left out of portfolio backups, like the Navexa key); every imported exchange reference is kept in `tblCouExchangeFeedItem`, so an overlapping fetch never imports twice (\"Start over\" forgets them). Dates are Sydney days. Binance refuses a key that can trade or withdraw, reads spot trades pair by pair (coins held, converted, rewarded or listed on the page), converts, card/bank buys, Simple Earn rewards and distributions, and values swaps and rewards at Binances hourly USD price at the RBA rate. Rewards are valued unrounded and each coin's are added up per day; a day under half a cent is carried into the next (never past 30 June), so Simple Earn dust imports instead of failing. CoinSpot and Swyftx give no staking rewards. **Swyftxs field meanings (order_type, status 4 = filled, amount/total) were not verifiable from its docs; check the first fetch against the account.** |
| `src/PortfolioManager.Core/Crypto/Feeds/CryptoTransferStore.cs`, `src/PortfolioManager.Web/Pages/Import/CryptoTransfers.cshtml(.cs)`, `Database/Migrations/2026-11-30-cou-crypto-transfers.sql` | **Add > Crypto > Crypto transfers to follow up**: every coin withdrawal and deposit the exchange feeds read (CoinSpot send/receive, Swyftx `history/withdraw/` and `history/deposit/` as PySwyft uses them, Coinbase sends and receives, Binance capital withdraw/deposit history) is saved in `tblCouCryptoTransfer` as pending, and the coins stay in the holdings until it's marked: own wallet or exchange (nothing more), sold or given away (recorded there as a sale at the price entered or the market value), bought elsewhere (added by hand), or ignored. A send out of one exchange and an arrival on another (same coin, within 3 days, amount within 3%) is suggested as a pair to confirm. **Fees paid in coins** are sales of those coins at their market value with no cash (never through the bank account, even with "Also record buys and sells" ticked), one per coin per day: network fees on sends, and Binance trading fees in BNB. A Binance fee taken in either coin of the trade reduces the coins received (or adds to those given). |
| `src/PortfolioManager.Core/Crypto/Feeds/WalletFeed.cs`, `Database/Migrations/2026-11-30-cou-crypto-wallets.sql` | **Wallets** on Crypto exchange feeds: the client's own wallets (cold wallets), entered as a name, a network and public addresses (never a recovery phrase), stored as `tblCouExchangeFeed` rows whose id starts `wallet-` (with `strLabel`, `strNetwork`, `strAddresses`). Bitcoin is read from mempool.space (per address, change and the miner's fee worked out from the transaction's inputs and outputs); Ethereum from Blockscout (ETH, internal transactions, ERC-20 tokens; obvious spam tokens left out). Their coins in and out are transfers to follow up, so an exchange's send is suggested as a match with its arrival in the wallet; the wallet's own network fees are sales of the fee coins. xpub/zpub keys aren't read yet: list the addresses. |
| `cou/update.sh` | Updates to the original's latest version safely (below) |
| `src/PortfolioManager.Core/Imports/BrokerCsv.Vanguard.cs`, `tests/PortfolioManager.Tests/VanguardCsvTests.cs` | **Vanguard Personal Investor** trade export on Import > Share trades: Product ID is the code, Investment the name, Type "Buy Trade"/"Sell Trade", Unit Price, Quantity, Value; dates like 24-Sep-25; no brokerage in the file (comes in as 0). Picked automatically by "Work it out from the file" too |
| `src/PortfolioManager.Core/Imports/BrokerCsv.Betashares.cs`, `tests/PortfolioManager.Tests/BetasharesCsvTests.cs` | **Betashares Direct** transactions export: Symbol `VAS:AU` is code VAS on the ASX, Effective Date, Price, Quantity (fractional, rounded to 8 decimal places; negative for a sale), Gross. Buys, sells and distribution reinvestments (as buys) come in; securities transfers in/out, distributions, deposits and withdrawals are left out. Picked automatically too |

Original files edited by COU (each line marked `// COU`):

- `src/PortfolioManager.Core/Imports/BrokerCsv.cs`: 6 lines that plug in the Vanguard and Betashares formats: their entries in `Formats`, their checks in `Detect`, their cases in `Parse`. If an update clashes here, keep the original's version and add the six lines back.
- `src/PortfolioManager.PriceUpdater/Program.cs`: 1 line (marked `// COU`) wraps `AnnouncementStore` in `HeldSinceAnnouncementStore`.
- `src/PortfolioManager.Web/Pages/Payouts/FundStatements.cshtml.cs`: the upload line sends a `.pdf` to `FundStatementPdf` (marked `// COU`); `FundStatements.cshtml`: the file box accepts `.pdf` and one sentence says so.
- `src/PortfolioManager.Web/Pages/Payouts/FundStatements.cshtml.cs` also: the uploaded CSV goes through `FundStatementPlatformCsv.Convert`, the preview through `FundStatementSources.Annotate`, and the import through `FundStatementSources.Merge` (each marked `// COU`).
- `src/PortfolioManager.Web/Pages/Reports/TaxableIncome.cshtml.cs`: takes `FundTaxStatementService` and applies `TaxableIncomeStatements` after the payout report (marked `// COU`); `TaxableIncome.cshtml`: the "statement" badge and a note above the holdings table (marked `@* COU *@`).
- `src/PortfolioManager.Core/Crypto/CryptoExchangeCsv.cs`: `Parse` takes an optional `sourceName` (2 lines marked `// COU`), so feed imports say \"Imported from Binance (API)\".
- `src/PortfolioManager.Web/Program.cs`: 1 line `builder.Services.AddCouExchangeFeeds();` (marked `// COU`).
- `src/PortfolioManager.Web/Services/MainMenu.cs`: 2 menu lines, Crypto exchange feeds and Crypto transfers to follow up (marked `// COU`).
- `src/PortfolioManager.Core/Backup/BackupPlan.cs`: 3 lines (marked `// COU`): `tblCouExchangeFeedItem` and `tblCouCryptoTransfer` are backed up with the portfolio, `tblCouExchangeFeed` (keys) is left out.

## Updating to the original's latest version

On cou-server (`ssh i5`):

```
/srv/portfolio/app/cou/update.sh --check     # what's new
/srv/portfolio/app/cou/update.sh             # back up, merge, test, rebuild, check
```

It backs up the database, merges, runs the RBA loader's tests, checks that the parts of the app the loader relies on
haven't changed (how FX pairs are read, `uspUploadSharePrice`, the `db`/`web` service names), and only then rebuilds.
If a check fails it stops with the old version still running. Then push the merged branch to GitHub from the PC.

Undo a bad update: `git reset --hard ORIG_HEAD && docker compose up -d --build`. If the update's database migrations
already ran, also restore the backup it made (`/srv/secure/portfolio/backup/PortfolioManager_<date>.bak`):
`RESTORE DATABASE PortfolioManager FROM DISK = '/var/opt/backup/PortfolioManager_<date>.bak' WITH REPLACE` (sqlcmd in the
`db` container, with the website stopped).

## Licence

AGPL-3.0, like the original. Used only internally at present; if clients are ever given access over the network, they
must be offered this source (including the COU files).
