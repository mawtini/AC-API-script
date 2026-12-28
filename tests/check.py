import datetime, json, os, urllib.error, urllib.parse, urllib.request
from concurrent.futures import ThreadPoolExecutor

URL, KEY = os.environ["URL"], os.environ["KEY"]


def call(path, key=KEY, method="GET", **params):
    url = URL + path + ("?" + urllib.parse.urlencode(params) if params else "")
    req = urllib.request.Request(url, method=method, headers={"X-Api-Key": key} if key else {})
    try:
        with urllib.request.urlopen(req, timeout=30) as r:
            return r.status, json.load(r)
    except urllib.error.HTTPError as e:
        return e.code, json.load(e)


def rows(name, *cols, **params):
    status, body = call("/query/" + name, **params)
    assert status == 200, (status, body)
    return [tuple(r[c] for c in cols) for r in body["rows"]]


def eq(got, want):
    assert got == want, f"\n got {got}\nwant {want}"
    print("ok", str(want)[:100])


eq(call("/queries", key=None)[0], 401)
eq(call("/queries", key="x" * len(KEY))[0], 401)
eq(call("/query/customers", method="POST")[0], 405)
eq(call("/query/customers", method="DELETE")[0], 405)
eq(call("/query/nope")[0], 404)
eq(call("/query/../bridge.ini")[0], 404)
eq(call("/query/customers", bogus="1")[0], 400)
eq(call("/query/overdue_invoices", asof="31/03/2026")[0], 400)
eq(call("/query/customers", search="x" * 101)[0], 400)
eq(len(call("/queries")[1]["queries"]), 6)
eq(call("/schema")[0], 403)
eq(call("/sql", method="POST")[0], 403)

eq(rows("customers", "AccNo", "CompanyName", "CreditLimit"), [("300-A001", "Alpha 贸易 Sdn Bhd", 5000), ("300-B001", "Beta & Sons", 9000)])
eq(rows("customers", "AccNo", search="贸易"), [("300-A001",)])
eq(rows("customers", "AccNo", search="& Sons"), [("300-B001",)])
eq(rows("customers", "AccNo", search="'; DROP TABLE dbo.CS; --"), [])
eq(rows("customers", "AccNo", search="%"), [])

eq(rows("overdue_invoices", "DocNo", "DueDate", "DaysOverdue", "LocalOutstanding", asof="2026-03-31"),
   [("IV-2", "2026-01-10", 80, 900), ("IV-1", "2026-01-31", 59, 100), ("DN-1", "2026-03-21", 10, 50)])
eq(rows("overdue_invoices", "DocNo", asof="2026-03-31", customer="300-A001"), [("IV-1",), ("DN-1",)])
eq(rows("overdue_by_customer", "AccNo", "Documents", "OldestDaysOverdue", "LocalOverdue", "Days1To30", "Days31To60", "DaysOver60", asof="2026-03-31"),
   [("300-B001", 1, 80, 900, 0, 0, 900), ("300-A001", 2, 59, 150, 50, 100, 0)])

eq(rows("monthly_sales", "Month", "Invoices", "CashSales", "DebitNotes", "CreditNotes", "NetSales", "Tax", "NetSalesIncludingTax", "InvoicesIncludingTax",
        **{"from": "2026-01-20", "to": "2026-01-31"}),
   [("2026-01", 1500, 200, 50, 120, 1630, 69, 1699, 1560)])
eq(rows("monthly_sales", "Month", "NetSales", **{"from": "2026-01-01", "to": "2026-02-28"}), [("2026-01", 1630), ("2026-02", 300)])

eq(rows("stock_balance", "ItemCode", "Location", "Quantity"), [("BOLT", "HQ", 20), ("BOLT", "KL", 5), ("NUT", "HQ", 100)])
eq(rows("stock_balance", "Quantity", item="BOLT", asof="2026-01-01"), [(24,)])
eq(rows("low_stock", "ItemCode", "Quantity", "ReorderLevel"), [("BOLT", 25, 30), ("GEAR", 0, 5)])

status, body = call("/query/overdue_invoices")  # MaxRows is 3 in this test
eq((body["rowCount"], body["truncated"], body["parameters"]["asof"]), (3, True, datetime.date.today().isoformat()))
with ThreadPoolExecutor(20) as pool:
    eq({s for s, _ in pool.map(lambda _: call("/query/stock_balance"), range(60))}, {200})
