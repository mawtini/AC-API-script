-- description: Unpaid customer invoices and debit notes due before asof, oldest first. Balances are as they stand now; unapplied payments and credit notes are not deducted. Outstanding is in the document currency; LocalOutstanding uses the document's exchange rate.
-- param: asof date = today
-- param: customer text =
SELECT d.DocType, d.DocNo, d.DocDate, d.DueDate, DATEDIFF(day, d.DueDate, @asof) AS DaysOverdue,
       d.DebtorCode, b.CompanyName, d.SalesAgent, d.CurrencyCode, d.Outstanding,
       CAST(d.Outstanding * d.CurrencyRate AS decimal(19, 2)) AS LocalOutstanding
FROM (
    SELECT 'Invoice' AS DocType, DocNo, DocDate, DueDate, DebtorCode, SalesAgent, CurrencyCode, CurrencyRate, Outstanding
    FROM dbo.ARInvoice WHERE DocStatus = 'A' AND Outstanding > 0 AND DueDate < @asof
    UNION ALL
    SELECT 'Debit note', DocNo, DocDate, DueDate, DebtorCode, SalesAgent, CurrencyCode, CurrencyRate, Outstanding
    FROM dbo.ARDN WHERE DocStatus = 'A' AND Outstanding > 0 AND DueDate < @asof
) d
INNER JOIN dbo.Debtor b ON b.AccNo = d.DebtorCode
WHERE @customer = N'' OR d.DebtorCode = @customer
ORDER BY d.DueDate, d.DocNo;
