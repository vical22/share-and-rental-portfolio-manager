"""Tests for us_listings.py: python3 -m unittest -q cou/us-listings/test_us_listings.py"""
import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(__file__))
import us_listings as u  # noqa: E402

NASDAQ = "Symbol|Security Name|Market Category|Test Issue|Financial Status|Round Lot Size|ETF|NextShares\n" + \
    "MSFT|Microsoft Corporation - Common Stock|Q|N|N|40|N|N\n" + \
    "TSLL|Direxion Daily TSLA Bull 2X ETF|G|N|N|100|Y|N\n" + \
    "ZXZZT|NASDAQ TEST STOCK|G|Y|N|100|N|N\n" + \
    "File Creation Time: 1127202621:33|||||||\n"
OTHER = "ACT Symbol|Security Name|Exchange|CQS Symbol|ETF|Round Lot Size|Test Issue|NASDAQ Symbol\n" + \
    "TSM|Taiwan Semiconductor Manufacturing Company Ltd.|N|TSM|N|40|N|TSM\n" + \
    "SPY|State Street SPDR S&P 500 ETF Trust|P|SPY|Y|40|N|SPY\n" + \
    "O'X|Someone's Fund|Z|OX|N|100|N|OX\n" + \
    "IEXX|On IEX|V|IEXX|N|100|N|IEXX\n" + \
    "BRK.B|Berkshire Hathaway Inc. New Common Stock|N|BRK.B|N|40|N|BRK.B\n" + \
    "File Creation Time: 1127202621:33||||||\n"


class UsListingsTest(unittest.TestCase):
    def setUp(self):
        self.min = dict(u.MIN_ROWS)
        u.MIN_ROWS.update(nasdaqlisted=1, otherlisted=1)

    def tearDown(self):
        u.MIN_ROWS.clear()
        u.MIN_ROWS.update(self.min)

    def test_exchanges_and_names(self):
        rows = {r[0]: r for r in u.merge(u.parse("nasdaqlisted", NASDAQ), u.parse("otherlisted", OTHER))}
        self.assertEqual(rows["MSFT"], ("MSFT", "NASDAQ", "Microsoft Corporation", False))
        self.assertEqual(rows["TSLL"][1:], ("NASDAQ", "Direxion Daily TSLA Bull 2X ETF", True))
        self.assertEqual(rows["TSM"][1], "NYSE")
        self.assertEqual(rows["SPY"][1], "NYSEARCA")
        self.assertEqual(rows["BRK.B"][1], "NYSE")
        self.assertNotIn("ZXZZT", rows)   # test issue
        self.assertNotIn("IEXX", rows)    # IEX isn't an exchange the app has
        self.assertNotIn("O'X", rows)     # not a ticker

    def test_cut_short_file_stops_the_load(self):
        with self.assertRaises(ValueError):
            u.parse("otherlisted", OTHER.rsplit("File Creation", 1)[0])

    def test_too_few_rows_stops_the_load(self):
        u.MIN_ROWS["nasdaqlisted"] = 100
        with self.assertRaises(ValueError):
            u.parse("nasdaqlisted", NASDAQ)

    def test_sql_quotes_names_and_replaces_in_one_transaction(self):
        sql = u.to_sql([("ABC", "NYSE", "Someone's Fund", False)])
        self.assertIn("N'Someone''s Fund'", sql)
        self.assertLess(sql.index("BEGIN TRAN"), sql.index("DELETE FROM dbo.tblCouUsListing"))
        self.assertLess(sql.index("INSERT"), sql.index("COMMIT"))


if __name__ == "__main__":
    unittest.main()
