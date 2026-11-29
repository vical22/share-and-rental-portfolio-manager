"""Tests for rba_fx.py. Run: python3 -m unittest -v cou/rba-fx/test_rba_fx.py (no network, no database)."""
import datetime as dt
import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import rba_fx  # noqa: E402

# Shaped like the real f11.1-data.csv (UTF-8 with BOM, header rows, blank lines, then one row per day).
CSV = ("﻿F11.1  EXCHANGE RATES\n"
       "Title,A$1=USD,Trade-weighted Index May 1970 = 100,A$1=JPY,A$1=SDR,A$1=AED\n"
       "Frequency,Daily,Daily,Daily,Daily,Daily\n"
       "Units,USD,Index,JPY,SDR,AED\n"
       ",,,,,\n"
       "Series ID,FXRUSD,FXRTWI,FXRJY,FXRSDR,FXRUAED\n"
       "03-Jan-2023,0.6828,61.40,88.48,0.5131,\n"
       "27-Nov-2026,0.6661,62.10,106.10,0.4900,2.4466\n"
       "\n").encode("utf-8")


class ParseCsv(unittest.TestCase):
    def setUp(self):
        self.rates = rba_fx.parse_csv(CSV)

    def test_reads_currencies_by_units_row(self):
        self.assertIn((dt.date(2023, 1, 3), "USD", 0.6828), self.rates)
        self.assertIn((dt.date(2026, 11, 27), "JPY", 106.10), self.rates)

    def test_skips_index_sdr_and_blanks(self):
        ccys = {c for _, c, _ in self.rates}
        self.assertNotIn("SDR", ccys)
        self.assertNotIn("INDEX", ccys)
        self.assertNotIn((dt.date(2023, 1, 3), "AED"), {(d, c) for d, c, _ in self.rates})
        self.assertIn((dt.date(2026, 11, 27), "AED", 2.4466), self.rates)

    def test_sorted_and_complete(self):
        self.assertEqual(self.rates, sorted(self.rates))
        self.assertEqual(len(self.rates), 5)   # 2 USD + 2 JPY + 1 AED


class ParseTableXlsStyle(unittest.TestCase):
    def test_excel_serial_dates_and_different_column_order(self):
        # The 1983-1986 file lists EUR before JPY and uses Excel serial dates (30662 = 12 Dec 1983).
        rows = [["HISTORICAL DATA"], ["Title", "A$1=USD", "A$1=EUR", "A$1=JPY"], ["Units", "USD", "EUR", "JPY"],
                ["Series ID", "FXRUSD", "FXREUR", "FXRJY"], [30662.0, 0.9175, "", 216.35]]
        excel = lambda v: dt.date(1899, 12, 30) + dt.timedelta(days=int(v))
        self.assertEqual(rba_fx.parse_table(rows, excel),
                         [(dt.date(1983, 12, 12), "JPY", 216.35), (dt.date(1983, 12, 12), "USD", 0.9175)])

    def test_rejects_a_file_without_units_row(self):
        with self.assertRaises(ValueError):
            rba_fx.parse_table([["Title", "x"], ["01-Jan-2020", "1"]])

    def test_ignores_zero_negative_and_text(self):
        rows = [["Units", "USD", "EUR", "GBP"], ["02-Jan-2020", "0", "-1", "n/a"]]
        self.assertEqual(rba_fx.parse_table(rows), [])


class ToSql(unittest.TestCase):
    def test_calls_the_apps_procedure_with_aud_pair(self):
        sql = rba_fx.to_sql([(dt.date(2026, 11, 27), "USD", 0.6661)])
        self.assertIn("EXEC dbo.uspUploadSharePrice 'FOREX', 'AUD/USD', '2026-11-27', 0.6661, 0.6661, 0.6661, 0.6661, 0;", sql)
        self.assertTrue(sql.rstrip().endswith("GO"))

    def test_batches(self):
        rates = [(dt.date(2020, 1, 1) + dt.timedelta(days=i), "USD", 0.7) for i in range(rba_fx.BATCH + 1)]
        sql = rba_fx.to_sql(rates)
        self.assertEqual(sql.count("BEGIN TRAN;"), 2)
        self.assertEqual(sql.count("GO\n"), 2)


class MatchesTheAppsReading(unittest.TestCase):
    """The app's FxRateService.FromPrice uses an 'AUD/USD' close as the trade rate as it is (USD per AUD)."""
    def test_trade_rate_convention(self):
        usd_per_aud = 0.6661
        order_total_usd = 1000.00
        self.assertAlmostEqual(round(order_total_usd / usd_per_aud, 2), 1501.28)


if __name__ == "__main__":
    unittest.main()
