#!/usr/bin/env python3
"""
RBA exchange rates -> portfolio manager FOREX prices (COU addition; not part of the original project).

Why: a foreign-currency trade imported with no exchange rate (blank or 1) takes "the FX close on file for its date"
(Core/Prices/FxRates.cs). The original fills those closes from EODHD (paid). This loads the Reserve Bank of
Australia's free daily rates instead (table F11.1, 4pm AEST, "A$1 = x foreign"), the usual reference for converting
foreign amounts for Australian tax.

Stored as: tblSharePrice, exchange 'FOREX', code 'AUD/<CCY>' (e.g. AUD/USD 0.6661 = US$0.6661 per A$1), through the
app's own dbo.uspUploadSharePrice (adds or updates; safe to run again). The app reads 'AUD/USD' as it is for trades
(FxRateService.FromPrice) and as 1/close for valuations (PerformanceCalculator.Fx), so no conversion is needed, and it
can't clash with EODHD's 'USD/AUD' pairs.

Usage (on cou-server, from /srv/portfolio/app):
  python3 cou/rba-fx/rba_fx.py                 daily: the last 21 days from the current RBA file
  python3 cou/rba-fx/rba_fx.py --history       everything: daily files from 1983 plus the current file
  python3 cou/rba-fx/rba_fx.py --dry-run ...   download and parse, show counts, write nothing
Needs: python3, python3-xlrd (only for --history), docker compose with the app's db service and .env (SA_PASSWORD).
"""
import argparse
import csv
import datetime as dt
import io
import os
import re
import subprocess
import sys
import urllib.request

BASE = "https://www.rba.gov.au/statistics/tables/"
CURRENT_CSV = BASE + "csv/f11.1-data.csv"
# Daily history (xls). Monthly files (f11hist*.xls) are not used: a trade needs its own day's rate.
HISTORY = ["1983-1986", "1987-1990", "1991-1994", "1995-1998", "1999-2002", "2003-2006",
           "2007-2009", "2010-2013", "2014-2017", "2018-2022"]
USER_AGENT = "COU-portfolio-rate-loader/1.0"
CODE = re.compile(r"^[A-Z]{3}$")
NOT_CURRENCIES = {"SDR", "TWI"}          # IMF special drawing right; the trade-weighted index has units "Index"
EXCHANGE = "FOREX"
BATCH = 2000
APP_DIR = os.environ.get("PORTFOLIO_APP_DIR", "/srv/portfolio/app")


def fetch(url):
    req = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
    with urllib.request.urlopen(req, timeout=180) as r:
        return r.read()


def parse_date(cell, excel_date=None):
    """A data row's date: 'dd-Mon-yyyy' text (CSV) or an Excel serial number (xls). None for any other row."""
    if isinstance(cell, float):
        return excel_date(cell) if excel_date and cell > 0 else None
    text = str(cell).strip()
    try:
        return dt.datetime.strptime(text, "%d-%b-%Y").date()
    except ValueError:
        return None


def parse_table(rows, excel_date=None):
    """Rows of an RBA F11.1 table (header rows, then one row per day) -> sorted [(date, ccy, rate)].
    Columns are matched by the 'Units' row (currency codes), never by position: the order differs between files."""
    codes = None
    out = {}
    for row in rows:
        if not row:
            continue
        first = row[0]
        if codes is None:
            if str(first).strip() == "Units":
                codes = [str(c).strip().upper() for c in row]
            continue
        day = parse_date(first, excel_date)
        if day is None:
            continue
        for i, cell in enumerate(row[1:], start=1):
            if i >= len(codes):
                break
            ccy = codes[i]
            if not CODE.match(ccy) or ccy in NOT_CURRENCIES or ccy == "AUD":
                continue
            try:
                rate = float(str(cell).strip()) if not isinstance(cell, float) else cell
            except ValueError:
                continue
            if rate > 0:
                out[(day, ccy)] = rate          # a later file wins for the same day and currency
    if codes is None:
        raise ValueError("no 'Units' row found: not an RBA F11.1 table?")
    return sorted((d, c, r) for (d, c), r in out.items())


def parse_csv(data):
    return parse_table(list(csv.reader(io.StringIO(data.decode("utf-8-sig")))))


def parse_xls(data):
    import xlrd   # only needed for --history (apt install python3-xlrd)
    book = xlrd.open_workbook(file_contents=data)
    sheet = book.sheet_by_name("Data") if "Data" in book.sheet_names() else book.sheet_by_index(0)
    rows = [sheet.row_values(r) for r in range(sheet.nrows)]
    return parse_table(rows, lambda v: xlrd.xldate_as_datetime(v, book.datemode).date())


def to_sql(rates):
    """sqlcmd script calling the app's own upload procedure, in batches of BATCH rows."""
    lines = ["SET NOCOUNT ON;", "SET XACT_ABORT ON;"]
    for i in range(0, len(rates), BATCH):
        lines.append("BEGIN TRAN;")
        for day, ccy, rate in rates[i:i + BATCH]:
            r = repr(round(rate, 8))
            lines.append(f"EXEC dbo.uspUploadSharePrice '{EXCHANGE}', 'AUD/{ccy}', '{day.isoformat()}', {r}, {r}, {r}, {r}, 0;")
        lines += ["COMMIT;", "GO"]
    return "\n".join(lines) + "\n"


def sa_password(app_dir):
    with open(os.path.join(app_dir, ".env"), encoding="utf-8") as f:
        for line in f:
            if line.startswith("SA_PASSWORD="):
                return line.split("=", 1)[1].strip()
    raise SystemExit("SA_PASSWORD not found in .env")


def sqlcmd(app_dir, script=None, query=None):
    cmd = ["docker", "compose", "exec", "-T", "-e", "SQLCMDPASSWORD=" + sa_password(app_dir), "db",
           "/opt/mssql-tools18/bin/sqlcmd", "-S", "localhost", "-U", "sa", "-C", "-b", "-d", "PortfolioManager",
           "-h", "-1", "-W"]
    if query:
        cmd += ["-Q", "SET NOCOUNT ON; " + query]
    r = subprocess.run(cmd, cwd=app_dir, input=script, text=True, capture_output=True)
    if r.returncode != 0:
        raise SystemExit("sqlcmd failed: " + (r.stderr or r.stdout).strip()[-500:])
    return r.stdout


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--history", action="store_true", help="load every daily file from 1983 (about 300,000 rates)")
    ap.add_argument("--days", type=int, default=21, help="without --history: how many recent days to (re)load")
    ap.add_argument("--dry-run", action="store_true", help="download and parse only")
    a = ap.parse_args(argv)

    rates = []
    if a.history:
        for name in HISTORY:
            part = parse_xls(fetch(f"{BASE}xls-hist/{name}.xls"))
            print(f"{name}: {len(part)} rates")
            rates += part
    current = parse_csv(fetch(CURRENT_CSV))
    if not a.history:
        since = dt.date.today() - dt.timedelta(days=a.days)
        current = [x for x in current if x[0] >= since]
    print(f"current file: {len(current)} rates" + ("" if a.history else f" (since {since})"))
    merged = {(d, c): r for d, c, r in rates + current}
    rates = sorted((d, c, r) for (d, c), r in merged.items())
    if not rates:
        raise SystemExit("no rates parsed")
    ccys = sorted({c for _, c, _ in rates})
    print(f"total {len(rates)} rates, {rates[0][0]} to {rates[-1][0]}, {len(ccys)} currencies: {' '.join(ccys)}")
    if a.dry_run:
        return 0
    sqlcmd(APP_DIR, script=to_sql(rates))
    out = sqlcmd(APP_DIR, query="SELECT COUNT(*), MIN(dtmDetailsAsAtDate), MAX(dtmDetailsAsAtDate) FROM tblSharePrice "
                                "WHERE strStockExchangeCode = 'FOREX' AND strStockCode LIKE 'AUD/%'")
    print("saved. AUD/* rates on file (count, first, last):", " ".join(out.split()))
    return 0


if __name__ == "__main__":
    sys.exit(main())
