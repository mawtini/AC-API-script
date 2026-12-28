# AutoCount read-only bridge

A small program that lets an AI agent read AutoCount data:

    AI agent  ->  bridge (JSON over HTTP)  ->  AutoCount's SQL Server database

It can't change AutoCount. It runs only the fixed queries in `queries\`, and it refuses
to start if its database login has permission to write.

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
- Requests are logged in `logs\`, including search text but not results or keys.

## Add a question

Add a `.sql` file to `queries\` and restart. The file name becomes the address. Copy an existing file
for the `-- description:` and `-- param:` lines. If it uses a new table, add a `GRANT SELECT` line
to `sql\create-readonly-login.sql` and run it again.

## Run as a Windows service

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
