-- description: Total overdue per customer in local currency, split by days overdue at asof, largest first. Balances are as they stand now; unapplied payments and credit notes are not deducted.
-- param: asof date = today
SELECT b.AccNo, b.CompanyName, COUNT(*) AS Documents, MAX(DATEDIFF(day, d.DueDate, @asof)) AS OldestDaysOverdue,
       SUM(d.Amount) AS LocalOverdue,
       SUM(CASE WHEN DATEDIFF(day, d.DueDate, @asof) <= 30 THEN d.Amount ELSE 0 END) AS Days1To30,
       SUM(CASE WHEN DATEDIFF(day, d.DueDate, @asof) BETWEEN 31 AND 60 THEN d.Amount ELSE 0 END) AS Days31To60,
       SUM(CASE WHEN DATEDIFF(day, d.DueDate, @asof) > 60 THEN d.Amount ELSE 0 END) AS DaysOver60
FROM (
    SELECT DebtorCode, DueDate, CAST(Outstanding * CurrencyRate AS decimal(19, 2)) AS Amount
    FROM dbo.ARInvoice WHERE DocStatus = 'A' AND Outstanding > 0 AND DueDate < @asof
    UNION ALL
    SELECT DebtorCode, DueDate, CAST(Outstanding * CurrencyRate AS decimal(19, 2))
    FROM dbo.ARDN WHERE DocStatus = 'A' AND Outstanding > 0 AND DueDate < @asof
) d
INNER JOIN dbo.Debtor b ON b.AccNo = d.DebtorCode
GROUP BY b.AccNo, b.CompanyName
ORDER BY LocalOverdue DESC;
