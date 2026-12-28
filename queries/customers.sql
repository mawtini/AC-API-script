-- description: Active customers (debtors). Use search to match part of the code or company name.
-- param: search text =
SELECT AccNo, CompanyName, Phone1, EmailAddress, SalesAgent, CurrencyCode, DisplayTerm, CreditLimit
FROM dbo.Debtor
WHERE IsActive = 'T'
  AND (@search = N'' OR CHARINDEX(@search, AccNo) > 0 OR CHARINDEX(@search, CompanyName) > 0)
ORDER BY CompanyName;
