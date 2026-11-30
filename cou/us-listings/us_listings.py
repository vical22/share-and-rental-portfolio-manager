#!/usr/bin/env python3
"""
US listings -> portfolio manager tblCouUsListing (COU addition; not part of the original project).

Why: SelfWealth's USD cash report and Moomoo's summary say a trade was in the US but not on which exchange. The import
page looks each code up here (Core/Imports/UsListings.cs), so MSFT comes in on NASDAQ and TSM on NYSE without editing.

Source: Nasdaq Trader's free symbol directory, every security listed on a US exchange today:
  nasdaqlisted.txt  Nasdaq                         -> NASDAQ
  otherlisted.txt   Exchange N / P / A / Z         -> NYSE / NYSEARCA / AMEX / BATS  (V = IEX is left out)
Test issues are left out. Both files end with a "File Creation Time" line; a file without it (cut short) stops the load,
and so does a count far below normal, so a bad download never empties the table. The table is replaced in one transaction.

Usage (on cou-server, from /srv/portfolio/app):
  python3 cou/us-listings/us_listings.py            download, check, replace the table
  python3 cou/us-listings/us_listings.py --dry-run  download and check only
Needs: python3, docker compose with the app's db service and .env (SA_PASSWORD).
"""
import argparse
import os
import re
import subprocess
import sys
import urllib.request

BASE = "https://www.nasdaqtrader.com/dynamic/SymDir/"
USER_AGENT = "COU-portfolio-listing-loader/1.0"
OTHER_EXCHANGES = {"N": "NYSE", "P": "NYSEARCA", "A": "AMEX", "Z": "BATS"}
CODE = re.compile(r"^[A-Z0-9.]{1,20}$")
MIN_ROWS = {"nasdaqlisted": 2500, "otherlisted": 3000}
BATCH = 900  # rows per INSERT (SQL Server allows 1,000)
APP_DIR = os.environ.get("PORTFOLIO_APP_DIR", "/srv/portfolio/app")
# Nasdaq names end in the security type: "Microsoft Corporation - Common Stock"
NAME_SUFFIX = re.compile(r"\s+-\s+(Common Stock|Ordinary Shares|Class [A-Z] (Common Stock|Ordinary Shares|Capital Stock)|"
                         r"American Depositary Shares.*|Common Shares.*|Capital Stock)$", re.IGNORECASE)


def fetch(name):
    req = urllib.request.Request(BASE + name + ".txt", headers={"User-Agent": USER_AGENT})
    with urllib.request.urlopen(req, timeout=120) as r:
        return r.read().decode("utf-8", errors="replace")


def parse(name, text):
    """(code, exchange, name, etf) rows from one directory file. Raises ValueError when the file isn't whole."""
    lines = [l for l in text.splitlines() if l.strip()]
    if len(lines) < 2 or not lines[-1].startswith("File Creation Time"):
        raise ValueError(f"{name}: no File Creation Time line at the end (download cut short?)")
    header = lines[0].split("|")
    rows = []
    for line in lines[1:-1]:
        f = dict(zip(header, line.split("|")))
        if f.get("Test Issue") == "Y":
            continue
        if name == "nasdaqlisted":
            code, exchange = f.get("Symbol", ""), "NASDAQ"
        else:
            code, exchange = f.get("ACT Symbol", ""), OTHER_EXCHANGES.get(f.get("Exchange", ""))
        code = code.strip().upper()
        if not exchange or not CODE.match(code):
            continue
        title = NAME_SUFFIX.sub("", f.get("Security Name", "").strip())[:300]
        rows.append((code, exchange, title, f.get("ETF") == "Y"))
    if len(rows) < MIN_ROWS[name]:
        raise ValueError(f"{name}: only {len(rows)} listings (expected at least {MIN_ROWS[name]})")
    return rows


def merge(*parts):
    """One row per code; the first file wins if a code is in both."""
    seen = {}
    for part in parts:
        for r in part:
            seen.setdefault(r[0], r)
    return sorted(seen.values())


def q(s):
    return "N'" + s.replace("'", "''") + "'"


def to_sql(rows):
    out = ["SET NOCOUNT ON;", "SET XACT_ABORT ON;", "BEGIN TRAN;", "DELETE FROM dbo.tblCouUsListing;"]
    for i in range(0, len(rows), BATCH):
        values = ",\n".join(f"('{c}', '{e}', {q(n)}, {1 if etf else 0})" for c, e, n, etf in rows[i:i + BATCH])
        out.append("INSERT INTO dbo.tblCouUsListing (strStockCode, strStockExchangeCode, strName, bEtf) VALUES\n" + values + ";")
    out += ["COMMIT;", "GO"]
    return "\n".join(out) + "\n"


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
    ap.add_argument("--dry-run", action="store_true", help="download and check only")
    a = ap.parse_args(argv)
    try:
        rows = merge(parse("nasdaqlisted", fetch("nasdaqlisted")), parse("otherlisted", fetch("otherlisted")))
    except ValueError as e:
        raise SystemExit(str(e))
    counts = {}
    for _, e, _, _ in rows:
        counts[e] = counts.get(e, 0) + 1
    print(f"{len(rows)} listings: " + ", ".join(f"{k} {v}" for k, v in sorted(counts.items())))
    if a.dry_run:
        return 0
    sqlcmd(APP_DIR, script=to_sql(rows))
    out = sqlcmd(APP_DIR, query="SELECT COUNT(*) FROM dbo.tblCouUsListing")
    print("saved. listings on file:", out.split()[0])
    return 0


if __name__ == "__main__":
    sys.exit(main())
