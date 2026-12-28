-- description: Net sales per month in local currency, for whole months containing from through the date to. Net = invoices + cash sales + debit notes - credit notes.
-- param: from date = today-365
-- param: to date = today
SELECT CONVERT(char(7), DocDate, 121) AS Month,
       SUM(CASE WHEN DocType = 'IV' THEN Amount ELSE 0 END) AS Invoices,
       SUM(CASE WHEN DocType = 'CS' THEN Amount ELSE 0 END) AS CashSales,
       SUM(CASE WHEN DocType = 'DN' THEN Amount ELSE 0 END) AS DebitNotes,
       SUM(CASE WHEN DocType = 'CN' THEN Amount ELSE 0 END) AS CreditNotes,
       SUM(CASE WHEN DocType = 'CN' THEN -Amount ELSE Amount END) AS NetSales
FROM (
    SELECT 'IV' AS DocType, DocDate, LocalAnalysisNetTotal AS Amount FROM dbo.IV WHERE DocStatus = 'A'
    UNION ALL SELECT 'CS', DocDate, LocalAnalysisNetTotal FROM dbo.CS WHERE Cancelled = 'F'
    UNION ALL SELECT 'DN', DocDate, LocalAnalysisNetTotal FROM dbo.DN WHERE DocStatus = 'A'
    UNION ALL SELECT 'CN', DocDate, LocalAnalysisNetTotal FROM dbo.CN WHERE DocStatus = 'A'
) s
WHERE DocDate >= DATEADD(day, 1 - DAY(@from), @from) AND DocDate < DATEADD(day, 1, @to)
GROUP BY CONVERT(char(7), DocDate, 121)
ORDER BY Month;
