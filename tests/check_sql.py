import json, os, urllib.error, urllib.request

URL, KEY = os.environ["URL"], os.environ["KEY"]


def send(path, data=None, key=KEY, method=None):
    req = urllib.request.Request(URL + path, data=data, method=method, headers={"X-Api-Key": key})
    try:
        with urllib.request.urlopen(req, timeout=30) as r:
            return r.status, json.load(r)
    except urllib.error.HTTPError as e:
        return e.code, json.load(e)


def sql(text):
    return send("/sql", json.dumps({"sql": text}).encode())


def eq(got, want):
    assert got == want, f"\n got {got}\nwant {want}"
    print("ok", str(want)[:100])


def refused(text, why):
    status, body = sql(text)
    assert status == 400 and why in body["error"], (text, status, body)
    print("ok refused", text[:70].replace("\n", " "))


eq(send("/sql", b'{"sql":"SELECT 1"}', key="x" * len(KEY))[0], 401)
eq(send("/sql", method="GET")[0], 405)
eq(send("/sql", b"not json")[0], 400)
eq(send("/sql", b'{"sql": 5}')[0], 400)
eq(send("/sql", b"x" * 100000)[0], 400)

names = [r["Name"] for r in send("/schema")[1]["rows"]]
assert "IV" in names and "Debtor" in names, names
assert not {"Users", "NewThing"} & set(names), names
assert "HOW TO ANSWER" in send("/schema")[1]["guide"]
eq([r["Name"] for r in send("/schema?table=IV")[1]["rows"]], ["DocDate", "LocalAnalysisNetTotal", "LocalTax", "LocalNetTotal", "DocStatus"])
eq(send("/schema?table=Users")[0], 400)

eq(sql("SELECT SUM(LocalNetTotal) AS T FROM IV WHERE DocStatus = 'A';")[1]["rows"], [{"T": 1878}])
eq(sql("WITH x AS (SELECT AccNo FROM Debtor) SELECT COUNT(*) AS N FROM x -- EXEC note")[1]["rows"], [{"N": 3}])
eq(sql("SELECT 'DROP; it''s EXEC' AS [Update], N'贸易' AS b")[1]["rows"], [{"Update": "DROP; it's EXEC", "b": "贸易"}])
eq(sql("SELECT 1, 2, 3 AS a, 4 AS a")[1]["rows"], [{"Column1": 1, "Column2": 2, "a": 3, "a_4": 4}])
eq(sql("SELECT Photo FROM Pictures")[1]["rows"], [{"Photo": "(binary, 3 bytes)"}])
status, body = sql("SELECT ItemCode FROM Item")
eq((body["rowCount"], body["truncated"]), (3, True))

for bad in ["DELETE FROM CS", "", "   ", "-- only a comment", "(SELECT 1)", "[xp_dirtree] 'c:\\'", "xp_dirtree 'c:\\'"]:
    refused(bad, "start with SELECT" if bad.strip(" ") and not bad.startswith("--") else "empty")
for bad in ["SELECT 1 EXEC xp_dirtree 'c:\\'", "SELECT 1\nexec('DROP TABLE CS')", "SELECT * INTO #t FROM CS", "SELECT 1 WAITFOR DELAY '0:0:9'",
            "SELECT 1 UPDATE CS SET Cancelled='T'", "SELECT * FROM OPENROWSET('SQLNCLI','x','SELECT 1')", "WITH x AS (SELECT * FROM CS) DELETE FROM x",
            "SELECT ''''EXEC sp_who", "SELECT [a]]]EXEC sp_who", "SELECT 1EXEC sp_who", "SELECT 1 -- x\rEXEC sp_who"]:
    refused(bad, "not allowed")
refused("SELECT 1; SELECT 2", "one SELECT")
refused("SELECT 1 /* /* */ EXEC sp_who */", "Block comments")
refused("SELECT 'abc", "not closed")
refused("SELECT Nope FROM IV", "Invalid column name")
refused("SELECT * FROM Users", "denied")
refused("SELECT SomeApiKey FROM NewThing", "denied")
eq(sql("SELECT COUNT(*) AS N FROM CS")[1]["rows"], [{"N": 2}])
