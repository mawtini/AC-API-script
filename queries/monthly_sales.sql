-- description: Sales per month in local currency, for whole months containing from through the date to. NetSales = Invoices + CashSales + DebitNotes - CreditNotes; these five are all BEFORE tax. Tax and the IncludingTax columns are separate. Always say whether a figure is before or including tax. InvoicesIncludingTax is the Local Total on AutoCount's invoice listing.
-- param: from date = today-365
-- param: to date = today
SELECT CONVERT(char(7), DocDate, 121) AS Month,
       SUM(CASE WHEN DocType = 'IV' THEN Amount ELSE 0 END) AS Invoices,
       SUM(CASE WHEN DocType = 'CS' THEN Amount ELSE 0 END) AS CashSales,
       SUM(CASE WHEN DocType = 'DN' THEN Amount ELSE 0 END) AS DebitNotes,
       SUM(CASE WHEN DocType = 'CN' THEN Amount ELSE 0 END) AS CreditNotes,
       SUM(CASE WHEN DocType = 'CN' THEN -Amount ELSE Amount END) AS NetSales,
       SUM(CASE WHEN DocType = 'CN' THEN -Tax ELSE Tax END) AS Tax,
       SUM(CASE WHEN DocType = 'CN' THEN -WithTax ELSE WithTax END) AS NetSalesIncludingTax,
       SUM(CASE WHEN DocType = 'IV' THEN WithTax ELSE 0 END) AS InvoicesIncludingTax
FROM (
    SELECT 'IV' AS DocType, DocDate, LocalAnalysisNetTotal AS Amount, LocalTax AS Tax, LocalNetTotal AS WithTax FROM dbo.IV WHERE DocStatus = 'A'
    UNION ALL SELECT 'CS', DocDate, LocalAnalysisNetTotal, LocalTax, LocalNetTotal FROM dbo.CS WHERE Cancelled = 'F'
    UNION ALL SELECT 'DN', DocDate, LocalAnalysisNetTotal, LocalTax, LocalNetTotal FROM dbo.DN WHERE DocStatus = 'A'
    UNION ALL SELECT 'CN', DocDate, LocalAnalysisNetTotal, LocalTax, LocalNetTotal FROM dbo.CN WHERE DocStatus = 'A'
) s
WHERE DocDate >= DATEADD(day, 1 - DAY(@from), @from) AND DocDate < DATEADD(day, 1, @to)
GROUP BY CONVERT(char(7), DocDate, 121)
ORDER BY Month;
