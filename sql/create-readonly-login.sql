-- Creates the read-only login used by the bridge. Run in SQL Server Management Studio
-- as an administrator, after choosing the account book (TEST COPY first) in the
-- database drop-down. Safe to run again, for example on another account book.
--
-- Set the password below before running. Do not save it back into this file.
DECLARE @Password nvarchar(128) = N'CHANGE_ME';

IF OBJECT_ID('dbo.Debtor') IS NULL OR OBJECT_ID('dbo.ARInvoice') IS NULL
    THROW 50000, 'This is not an AutoCount account book. Choose it in the database drop-down first.', 1;

IF SUSER_ID('ai_reader') IS NULL
BEGIN
    IF @Password = N'CHANGE_ME' THROW 50000, 'Set @Password first.', 1;
    DECLARE @sql nvarchar(max) = N'CREATE LOGIN ai_reader WITH PASSWORD = N''' + REPLACE(@Password, '''', '''''') + N''', CHECK_POLICY = ON';
    EXEC (@sql);
END;

IF USER_ID('ai_reader') IS NULL
    CREATE USER ai_reader FOR LOGIN ai_reader;
ELSE
    ALTER USER ai_reader WITH LOGIN = ai_reader; -- relinks the user after restoring a backup

-- Only the tables the queries use. Add a line here when a new query needs another table.
GRANT SELECT ON dbo.Debtor TO ai_reader;
GRANT SELECT ON dbo.ARInvoice TO ai_reader;
GRANT SELECT ON dbo.ARDN TO ai_reader;
GRANT SELECT ON dbo.IV TO ai_reader;
GRANT SELECT ON dbo.CS TO ai_reader;
GRANT SELECT ON dbo.DN TO ai_reader;
GRANT SELECT ON dbo.CN TO ai_reader;
GRANT SELECT ON dbo.Item TO ai_reader;
GRANT SELECT ON dbo.ItemUOM TO ai_reader;
GRANT SELECT ON dbo.StockDTL TO ai_reader;
