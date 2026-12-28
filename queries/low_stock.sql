-- description: Active stock items at or below their reorder level today, across all locations, in the item's base unit. Items with no reorder level set in AutoCount are not listed. Per-location reorder levels are not used.
SELECT i.ItemCode, i.Description, i.ItemGroup, i.BaseUOM, ISNULL(b.Quantity, 0) AS Quantity, r.ReorderLevel
FROM dbo.Item i
INNER JOIN (
    SELECT ItemCode, MAX(ReOLevel * Rate) AS ReorderLevel FROM dbo.ItemUOM GROUP BY ItemCode
) r ON r.ItemCode = i.ItemCode AND r.ReorderLevel > 0
LEFT JOIN (
    SELECT s.ItemCode, SUM(s.Qty * u.Rate) AS Quantity
    FROM dbo.StockDTL s
    INNER JOIN dbo.ItemUOM u ON u.ItemCode = s.ItemCode AND u.UOM = s.UOM
    WHERE s.DocDate < DATEADD(day, 1, CAST(GETDATE() AS date))
    GROUP BY s.ItemCode
) b ON b.ItemCode = i.ItemCode
WHERE i.IsActive = 'T' AND i.StockControl = 'T' AND ISNULL(b.Quantity, 0) <= r.ReorderLevel
ORDER BY i.ItemCode;
