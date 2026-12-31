# AutoCount for an AI agent

Three small programs that let an AI agent read AutoCount data and make its reports:

    Gemini -> tunnel -> AutoCountGateway -> AutoCountBridge  -> database (read-only)      figures
              (https)   (checks who asks) -> AutoCountReports -> AutoCount API + templates  PDF reports

| Program | Needs | Start with |
|---|---|---|
| AutoCountBridge | a read-only database login | [Set up](#set-up) |
| AutoCountReports | AutoCount and its API Module | [Reports](#reports-in-autocounts-own-templates) |
| AutoCountGateway | the two above, a tunnel, a Google OAuth client | [Connect Gemini](#connect-gemini) |

## The bridge

It can't change AutoCount: it refuses to start if its database login has permission to write.
By default it runs only the fixed queries in `queries\`. You can also [let the agent ask anything](#let-the-agent-ask-anything).

| Address | Answers |
|---|---|
| `/queries` | What is available, with parameters |
| `/query/customers?search=abc` | Active customers |
| `/query/overdue_by_customer` | Who owes us, by days overdue |
| `/query/overdue_invoices?customer=300-A001` | Unpaid documents past their due date |
| `/query/monthly_sales?from=2026-01-01&to=2026-12-31` | Net sales per month, before and including tax |
| `/query/stock_balance?item=ABC` | Quantity by item and location |
| `/query/low_stock` | Items at or below reorder level |

## Set up

Do this on the AutoCount server, or a workstation that can reach its database.

1. **Test copy.** In AutoCount, back up the account book and restore it under another name.
2. **Database login.** In SQL Server Management Studio, open `sql\create-readonly-login.sql`,
   choose the test copy in the database drop-down, set the password and run it. Don't save the password in the file.
   SQL Server must allow SQL logins ("SQL Server and Windows Authentication mode").
3. **Build.** Double-click `build.cmd`. It uses the compiler included in Windows; nothing to install.
4. **Settings.** Copy `bridge.ini.example` to `bridge.ini` and fill it in. To make an `ApiKey`, run in PowerShell:

   ```powershell
   $b = New-Object byte[] 32; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [BitConverter]::ToString($b) -replace '-'
   ```

5. **Check.** In a command prompt in this folder:

   ```bat
   AutoCountBridge.exe --check
   ```

   Every line should say `OK`. A `FAIL` line names the table or column that differs in your version.
6. **Run and try it.** Start `AutoCountBridge.exe`, then in PowerShell:

   ```powershell
   Invoke-RestMethod http://localhost:8765/query/overdue_by_customer -Headers @{ 'X-Api-Key' = 'YOUR_KEY' }
   ```

7. **Compare with AutoCount.** Check the figures against AutoCount's own Debtor Aging, sales and
   stock reports before anyone relies on them.

Only then point `Database` at the live account book, after running step 2 on it too.

## Keep it safe

- `bridge.ini` holds the password and key. Limit who can open this folder, and never commit or share that file.
- Leave `ListenOn` as `localhost` if the agent runs on the same machine. The traffic isn't encrypted,
  so use a VPN or secure tunnel for an agent elsewhere. Never open the port to the internet.
- Requests are logged in `logs\`, including search text and the agent's SQL, but not results or keys.

## Add a question

Add a `.sql` file to `queries\` and restart. The file name becomes the address. Copy an existing file
for the `-- description:` and `-- param:` lines. If it uses a new table, add a `GRANT SELECT` line
to `sql\create-readonly-login.sql` and run it again.

## Let the agent ask anything

With this on, the agent can write its own SELECT queries, so it isn't limited to the files in `queries\`.

1. Run `sql\allow-any-question.sql` on the account book, the same way as `create-readonly-login.sql`.
2. Set `AllowAnySelect = yes` in `bridge.ini` and restart the bridge.

| Address | Purpose |
|---|---|
| `GET /schema` | Guide for the agent, and the tables it can read |
| `GET /schema?table=vInvoice` | Columns of one table or view |
| `POST /sql` with `{"sql": "SELECT ..."}` | Runs one SELECT statement |

Give the agent `agent-guide.txt` as part of its instructions. It explains voids, tax and currency, which are
the usual causes of wrong totals.

- It still can't change data, or read tables holding passwords, API keys, licence keys or system settings.
- It can read everything else, including personal data and bank details, and what it reads goes to the AI provider.
  Anyone who can use the agent can ask for any of it.
- The agent can write a query that runs but gives a wrong answer. Turn questions that matter or come up often
  into files in `queries\`, checked against AutoCount.
- Every query is recorded in `logs\`.

## Reports in AutoCount's own templates

`AutoCountReports.exe` makes PDFs with AutoCount's API and report templates, built-in and your own.
It needs the **API Module**, and must run on a machine with AutoCount installed.

1. Double-click `build-reports.cmd`. It finds AutoCount and builds against your installed version.
2. Copy `reports.ini.example` to `reports.ini` and fill it in, using the test copy.
3. Try every template once. This can take a long time; you can stop it with Ctrl+C and run it again to continue:

   ```bat
   AutoCountReports.exe test-all --from 2015-06-01 --to 2016-05-31
   ```

   `test-results.csv` then says for each template:

   | Result | Meaning |
   |---|---|
   | OK | A PDF was made. Its figures still need comparing with AutoCount. |
   | NO DATA | Nothing in the account book for it, so it is untested |
   | FAILED | See the message; details are in `reports-error.log` |
   | ONLY IN AUTOCOUNT | Prints what a person enters on a screen, such as bank reconciliation, so it can't be automated |

4. Make a single report:

   ```bat
   AutoCountReports.exe list debtor aging
   AutoCountReports.exe make "Debtor Aging Report - 6 Months" --to 2016-05-31 --customer 300-A001
   ```

   Also `--from`, `--number` (one document), `--supplier`, `--item`, `--account`, and `--option Name=Value`.
   A wrong option name lists the ones the report has. A report that can't be limited in the way you ask
   gives an error rather than leaving the limit out.

To answer the agent, start `AutoCountReports.exe` without anything after it and leave it running.
Restart it after adding templates in AutoCount.

**Hiding reports:** list template names or report types in `hidden-reports.txt`. That stops the PDF only.
The agent can still read the same figures with SQL while `AllowAnySelect = yes`.

- Its AutoCount login is not read-only. The program only asks AutoCount for reports, but use an AutoCount user
  that may only view and export reports, and protect `reports.ini`.
- AutoCount's access rights for each report screen are **not** checked. Everyone the gateway lets in can make every
  report that isn't hidden.
- PDFs in `reports\` hold company data. Those older than 7 days are deleted when a new one is made for the agent.
- `report-types.txt` says which AutoCount class supplies each report type. Written for AutoCount 2.2.34.

## Connect Gemini

For Gemini Enterprise, which calls the gateway as a custom MCP server. Use the test copy until everything is checked.

1. **Tunnel.** Give the gateway a public https address without opening a port on the router, for example with Cloudflare
   Tunnel. Send it to `http://localhost:8770` and set the **HTTP Host Header** to `localhost:8770`.
   Never publish ports 8765 or 8766.
2. **Google sign-in.** In Google Cloud, create an OAuth client of type *Web application* with the redirect address
   `https://vertexaisearch.cloud.google.com/oauth-redirect`. If everyone is in your company's Google Workspace, make its
   consent screen *Internal*.
3. **Settings.** Copy `gateway.ini.example` to `gateway.ini` and fill it in. The client *secret* does not go here.
4. **Run.** Start `AutoCountBridge.exe`, `AutoCountReports.exe` and `AutoCountGateway.exe`, then in a command prompt:

   ```bat
   AutoCountGateway.exe --check
   ```

5. **Gemini Enterprise.** Add a custom MCP server data store with:

   | Setting | Value |
   |---|---|
   | MCP server address | `https://YOUR-ADDRESS/mcp` |
   | Authorization URL | `https://accounts.google.com/o/oauth2/v2/auth?access_type=offline&prompt=consent` |
   | Token URL | `https://oauth2.googleapis.com/token` |
   | Client ID and secret | from step 2 |
   | Scopes | `openid email` |

   Then use **Reload custom actions** and turn on the eight tools. Google's screens change; follow its current guide if they differ.

What protects it: only Google accounts in `AllowedUsers`, using a token issued for your own OAuth client, get past the gateway.
It has no tool that changes anything, holds no AutoCount or database password, and records every request with the person's email in `logs\`.

What to accept or change:

- Whatever the agent reads goes to Google.
- A PDF link works for 15 minutes for anyone who has it.
- Everyone in `AllowedUsers` can see the same data. There are no per-person limits.

## Run as a Windows service

This is for the bridge. The gateway can be set up the same way with its own name and port 8770.
Keep `AutoCountReports.exe` in a window for now: AutoCount's API has not been tried as a service.

Once it works, in a command prompt opened as administrator (adjust the path):

```bat
netsh http add urlacl url=http://localhost:8765/ user="NT AUTHORITY\LOCAL SERVICE"
icacls C:\AutoCountBridge /grant "NT AUTHORITY\LOCAL SERVICE:(OI)(CI)M"
sc create AutoCountBridge binPath= "C:\AutoCountBridge\AutoCountBridge.exe --service" obj= "NT AUTHORITY\LocalService" start= delayed-auto
sc start AutoCountBridge
```

## Where the table names come from

They were taken from AutoCount's published 2.2.34 libraries on NuGet, not from a live account book,
so `--check` is the proof for your version.

## Tests

`tests/run.sh` (Linux, needs docker, mono and python3) runs the bridge against a throwaway SQL Server with made-up data.
`tests/gateway.sh` runs the gateway and the report service with AutoCount, Google and the bridge replaced by fakes.
Neither can test AutoCount's templates; `AutoCountReports.exe test-all` does that on your server.
