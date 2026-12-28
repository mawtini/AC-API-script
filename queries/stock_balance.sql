-- description: Stock quantity per item and location at the end of asof, in the item's base unit. Use item for one exact item code. Items with no stock are left out.
-- param: item text =
-- param: asof date = today
SELECT i.ItemCode, i.Description, i.ItemGroup, s.Location, i.BaseUOM, SUM(s.Qty * u.Rate) AS Quantity
FROM dbo.StockDTL s
INNER JOIN dbo.Item i ON i.ItemCode = s.ItemCode
INNER JOIN dbo.ItemUOM u ON u.ItemCode = s.ItemCode AND u.UOM = s.UOM
WHERE i.StockControl = 'T' AND s.DocDate < DATEADD(day, 1, @asof)
  AND (@item = N'' OR i.ItemCode = @item)
GROUP BY i.ItemCode, i.Description, i.ItemGroup, s.Location, i.BaseUOM
HAVING SUM(s.Qty * u.Rate) <> 0
ORDER BY i.ItemCode, s.Location;
