import json, os, urllib.error, urllib.request
from concurrent.futures import ThreadPoolExecutor

URL, REPORTS = os.environ["URL"], os.environ["REPORTS"]


def http(url, body=None, headers={}, method=None):
    data = body if isinstance(body, (bytes, type(None))) else json.dumps(body).encode()
    try:
        with urllib.request.urlopen(urllib.request.Request(url, data, headers, method=method), timeout=60) as r:
            return r.status, r.read(), r.headers
    except urllib.error.HTTPError as e:
        return e.code, e.read(), e.headers


def rpc(method, params=None, token="good", **headers):
    s, b, h = http(URL + "/mcp", {"jsonrpc": "2.0", "id": 7, "method": method, "params": params or {}}, {"Authorization": "Bearer " + token, **headers})
    return s, json.loads(b) if b else None


def tool(tool_name, /, **args):
    s, b = rpc("tools/call", {"name": tool_name, "arguments": args})
    assert s == 200, (s, b)
    return b["result"]["isError"], b["result"]["content"][0]["text"]


def eq(got, want):
    assert got == want, f"\n got {got}\nwant {want}"
    print("ok", str(want)[:100])


# Who gets in
s, b, h = http(URL + "/mcp", {}, {})
eq((s, "https://ac.example.com/.well-known/oauth-protected-resource" in h["WWW-Authenticate"]), (401, True))
eq([rpc("ping", token=t)[0] for t in ("nonsense", "other-app", "unverified", "expired", "stranger", "google-down", "x" * 5000)], [401, 401, 401, 401, 403, 503, 401])
eq(rpc("ping", Origin="https://evil.example")[0], 403)
eq(http(URL + "/mcp", headers={"Authorization": "Bearer good"})[0], 405)
eq([http(URL + p)[0] for p in ("/", "/reports", "/files/x", "/files/../gateway.ini", "/mcp/")], [404] * 5)
eq(json.loads(http(URL + "/.well-known/oauth-protected-resource/mcp")[1])["resource"], "https://ac.example.com/mcp")

# Protocol
eq(rpc("ping")[1], {"jsonrpc": "2.0", "id": 7, "result": {}})
r = rpc("initialize", {"protocolVersion": "2025-06-18"})[1]["result"]
eq((r["protocolVersion"], "Net sales" in r["instructions"]), ("2025-06-18", True))
eq(rpc("initialize", {"protocolVersion": "1999"})[1]["result"]["protocolVersion"], "2025-11-25")
eq(http(URL + "/mcp", {"jsonrpc": "2.0", "method": "notifications/initialized"}, {"Authorization": "Bearer good"})[0], 202)
eq([http(URL + "/mcp", x, {"Authorization": "Bearer good"})[0] for x in (b"not json", b"[]", b'{"id":1}', b'{"a":"' + b"x" * 200000 + b'"}')], [400] * 4)
eq([rpc("nope")[1]["error"]["code"], rpc("tools/call", {"name": "nope"})[1]["error"]["code"]], [-32601, -32602])
tools = rpc("tools/list")[1]["result"]["tools"]
eq((len(tools), all(t["annotations"]["readOnlyHint"] for t in tools)), (8, True))

# Figures
eq(tool("run_select", sql="SELECT 1"), (False, '{"got": "SELECT 1"}'))
eq(tool("run_select", sql="DROP TABLE x"), (True, "Only SELECT is allowed."))
eq(tool("run_select"), (True, "Give 'sql'."))
eq(json.loads(tool("run_checked_query", name="monthly_sales", parameters={"a&b": "x y/&"})[1])["path"], "/query/monthly_sales?a%26b=x%20y%2F%26")
eq(tool("run_checked_query", name="../schema"), (True, "Unknown query. Use a name from list_checked_queries."))

# Reports
found = json.loads(tool("find_reports", search="aging debtor")[1])
eq([(t["template"], t["needsNumber"]) for t in found["templates"]], [("Aging 6 Months", False)])
eq(sorted(t["template"] for t in json.loads(tool("find_reports", search="")[1])["templates"]), ["Aging 6 Months", "Broken", "Crash", "Empty", 'Invoice (Plain) "A"', "Slow"])
eq(["no available template" in tool("make_report", template=t)[1] for t in ("Secret Margin", "Budget", "Nope")], [True] * 3)
eq(tool("make_report", template="Aging 6 Months", latest=True), (True, "Unknown setting 'latest'."))
eq(tool("make_report", template="Aging 6 Months", to="31/01/2026"), (True, "'to' must be a date like 2026-01-31."))
eq(tool("make_report", template="Empty"), (True, "There is nothing to report."))
eq(tool("make_report", template="Broken"), (True, "AutoCount could not make this report. template script failed"))
eq(tool("make_report", template="Crash"), (True, "AutoCount could not make this report. AutoCount stopped unexpectedly."))
err, text = tool("make_report", template='Invoice (Plain) "A"', number="IV-1", to="2026-01-31")
made = json.loads(text)
eq((err, made["covers"]), (False, ["As at 2026-01-31"]))
s, pdf, h = http(made["pdf"].replace("https://ac.example.com", URL))
eq((s, pdf, h["Content-Type"]), (200, b'%PDF-fake Invoice (Plain) "A" IV-1 latest=False', "application/pdf"))
eq("still being made" in tool("make_report", template="Slow")[1], True)
for _ in range(5):
    text = tool("make_report", template="Slow")[1]
    if text.startswith("{"): break
eq("/files/" in json.loads(text)["pdf"], True)
with ThreadPoolExecutor(5) as pool:
    eq(list(pool.map(lambda i: "/files/" in tool("make_report", template="Aging 6 Months", number=str(i))[1], range(3))), [True] * 3)

# The report service itself
K = {"X-Api-Key": os.environ["REPORTS_KEY"]}
eq([http(REPORTS + "/reports")[0], http(REPORTS + "/reports", headers={"X-Api-Key": "x" * 48})[0]], [401, 401])
eq([http(REPORTS + "/file?id=" + i, headers=K)[0] for i in ("..%2Freports.ini", "..%5Creports", "", "a%2F20260101-000000-000")], [400] * 4)
with open(os.path.join(os.environ["FOLDER"], "hidden-reports.txt"), "a") as f: f.write("Debtor Aging\n")
eq("no available template" in tool("make_report", template="Aging 6 Months")[1], True)

# Too many requests
codes = [rpc("ping")[0] for _ in range(70)]
eq(429 in codes, True)
