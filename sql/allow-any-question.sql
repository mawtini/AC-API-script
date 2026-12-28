-- Lets ai_reader read the whole account book, for AllowAnySelect = yes in bridge.ini.
-- Run after create-readonly-login.sql, with the account book chosen in the database
-- drop-down (TEST COPY first). Run again after an AutoCount upgrade.
--
-- Still blocked: tables that hold passwords, API keys and licence keys, and system settings.
IF OBJECT_ID('dbo.Debtor') IS NULL OR OBJECT_ID('dbo.ARInvoice') IS NULL
    THROW 50000, 'This is not an AutoCount account book. Choose it in the database drop-down first.', 1;
IF USER_ID('ai_reader') IS NULL
    THROW 50000, 'Run create-readonly-login.sql on this account book first.', 1;

DECLARE @sql nvarchar(max) = N'';
SELECT @sql = @sql + N'DENY SELECT ON dbo.' + QUOTENAME(o.name) + N' TO ai_reader;' + NCHAR(10)
FROM sys.objects o
WHERE o.type IN ('U', 'V') AND o.schema_id = SCHEMA_ID('dbo') AND (
    o.name IN ('Users', 'PosUser', 'Session', 'Profile', 'SyncProfile', 'SimpleSyncSetting', 'PlugIn', 'PlugInFiles',
               'SystemExtension', 'SystemExtensionFiles', 'Registry', 'Settings', 'NameValue', 'UserScript')
    OR EXISTS (SELECT 1 FROM sys.columns c WHERE c.object_id = o.object_id AND (
        c.name LIKE '%passw%' OR c.name LIKE '%secret%' OR c.name LIKE '%apikey%'
        OR c.name LIKE '%privatekey%' OR c.name LIKE '%licensekey%')));
EXEC (@sql);
GRANT SELECT ON SCHEMA::dbo TO ai_reader;
PRINT 'Blocked:' + NCHAR(10) + @sql;

-- To undo: REVOKE SELECT ON SCHEMA::dbo FROM ai_reader;
