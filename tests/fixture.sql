-- Stand-in for an AutoCount account book: made-up data, only the columns the queries use.
CREATE TABLE dbo.Debtor (AccNo nvarchar(12), CompanyName nvarchar(100), Phone1 nvarchar(25), EmailAddress nvarchar(200), SalesAgent nvarchar(12), CurrencyCode nvarchar(5), DisplayTerm nvarchar(30), CreditLimit decimal(19,2), IsActive char(1));
CREATE TABLE dbo.ARInvoice (DocNo nvarchar(20), DocDate datetime, DueDate datetime, DebtorCode nvarchar(12), SalesAgent nvarchar(12), CurrencyCode nvarchar(5), CurrencyRate decimal(18,8), Outstanding decimal(19,2), DocStatus char(1));
SELECT * INTO dbo.ARDN FROM dbo.ARInvoice;
CREATE TABLE dbo.IV (DocDate datetime, LocalAnalysisNetTotal decimal(19,2), LocalTax decimal(19,2), LocalNetTotal decimal(19,2), DocStatus char(1));
SELECT * INTO dbo.DN FROM dbo.IV;
SELECT * INTO dbo.CN FROM dbo.IV;
CREATE TABLE dbo.CS (DocDate datetime, LocalAnalysisNetTotal decimal(19,2), LocalTax decimal(19,2), LocalNetTotal decimal(19,2), Cancelled char(1));
CREATE TABLE dbo.Item (ItemCode nvarchar(30), Description nvarchar(100), ItemGroup nvarchar(12), BaseUOM nvarchar(8), StockControl char(1), IsActive char(1));
CREATE TABLE dbo.ItemUOM (ItemCode nvarchar(30), UOM nvarchar(8), Rate decimal(18,8), ReOLevel decimal(18,8));
CREATE TABLE dbo.StockDTL (ItemCode nvarchar(30), UOM nvarchar(8), Location nvarchar(8), Qty decimal(18,8), DocDate datetime);
CREATE TABLE dbo.Users (UserID nvarchar(20), Passwd nvarchar(20));
CREATE TABLE dbo.NewThing (Id int, SomeApiKey nvarchar(20)); -- must be blocked by its column name
CREATE TABLE dbo.Pictures (Id int, Photo varbinary(max));
INSERT dbo.Pictures VALUES (1, 0x010203);

INSERT dbo.Debtor VALUES
 ('300-A001', N'Alpha 贸易 Sdn Bhd', '03-1', 'a@example.com', 'LIM', 'MYR', 'Net 30', 5000, 'T'),
 ('300-B001', N'Beta & Sons', NULL, NULL, NULL, 'USD', 'Net 60', 9000, 'T'),
 ('300-C001', N'Closed Co', NULL, NULL, NULL, 'MYR', 'C.O.D.', 0, 'F');
INSERT dbo.ARInvoice VALUES
 ('IV-1', '2026-01-01', '2026-01-31', '300-A001', 'LIM', 'MYR', 1, 100, 'A'),   -- 59 days at 31 Mar
 ('IV-2', '2026-01-01', '2026-01-10', '300-B001', NULL, 'USD', 4.5, 200, 'A'),  -- 80 days, 900 local
 ('IV-3', '2026-03-01', '2026-03-31', '300-A001', 'LIM', 'MYR', 1, 999, 'A'),   -- due on the day: not overdue
 ('IV-4', '2026-01-01', '2026-01-31', '300-A001', 'LIM', 'MYR', 1, 999, 'V'),   -- void
 ('IV-5', '2026-01-01', '2026-01-31', '300-A001', 'LIM', 'MYR', 1, 0, 'A');     -- paid
INSERT dbo.ARDN VALUES ('DN-1', '2026-03-01', '2026-03-21', '300-A001', 'LIM', 'MYR', 1, 50, 'A');
INSERT dbo.IV VALUES ('2026-01-05', 1000, 60, 1060, 'A'), ('2026-01-31T15:00:00', 500, 0, 500, 'A'), ('2026-01-06', 7777, 1, 7778, 'V'), ('2026-02-01', 300, 18, 318, 'A');
INSERT dbo.CS VALUES ('2026-01-07', 200, 12, 212, 'F'), ('2026-01-07', 7777, 1, 7778, 'T');
INSERT dbo.DN VALUES ('2026-01-08', 50, 3, 53, 'A');
INSERT dbo.CN VALUES ('2026-01-09', 120, 6, 126, 'A');
INSERT dbo.Item VALUES ('BOLT', 'Bolt', 'HW', 'PCS', 'T', 'T'), ('NUT', 'Nut', 'HW', 'PCS', 'T', 'T'), ('GEAR', 'Gear', 'HW', 'PCS', 'T', 'T'), ('SVC', 'Service', NULL, 'HR', 'F', 'T');
INSERT dbo.ItemUOM VALUES ('BOLT', 'PCS', 1, 30), ('BOLT', 'BOX', 12, 0), ('NUT', 'PCS', 1, 10), ('GEAR', 'PCS', 1, 5), ('SVC', 'HR', 1, 5);
INSERT dbo.StockDTL VALUES ('BOLT', 'BOX', 'HQ', 2, '2026-01-01'), ('BOLT', 'PCS', 'HQ', -4, '2026-01-02'), ('BOLT', 'PCS', 'KL', 5, '2026-01-02'),
 ('NUT', 'PCS', 'HQ', 100, '2026-01-01'), ('BOLT', 'PCS', 'HQ', 1000, '2099-01-01');
