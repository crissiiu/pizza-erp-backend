USE PizzaERP_DB;
GO

-- Trigger 1: Trừ tồn kho lý thuyết & ghi thẻ kho tự động khi phát sinh OrderDetails
CREATE OR ALTER TRIGGER Sales.trg_OrderDetails_Insert_DeductStock
ON Sales.OrderDetails
AFTER INSERT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    ;WITH OrderStoreInfo AS (
        SELECT
            i.OrderDetailId,
            o.StoreId,
            o.OrderCode,
            o.CreatedByEmployeeId,
            i.VariantId,
            i.Quantity AS ItemQty
        FROM inserted i
        INNER JOIN Sales.Orders o ON i.OrderId = o.OrderId
    ),
    -- 1. Nguyên liệu từ công thức BOM chuẩn của biến thể món
    BomUsage AS (
        SELECT
            osi.OrderDetailId,
            osi.StoreId,
            osi.OrderCode,
            osi.CreatedByEmployeeId,
            pr.IngredientId,
            CAST(pr.QuantityRequired * osi.ItemQty AS DECIMAL(18,3)) AS NetQtyUsed
        FROM OrderStoreInfo osi
        INNER JOIN Catalog.ProductRecipes pr ON osi.VariantId = pr.VariantId AND pr.IsDeleted = 0
    ),
    -- 2. Điều chỉnh từ Topping: ADD (+QuantityGram * ItemQty), REMOVE (-QuantityGram * ItemQty)
    ToppingAdj AS (
        SELECT
            osi.OrderDetailId,
            osi.StoreId,
            osi.OrderCode,
            osi.CreatedByEmployeeId,
            t.IngredientId,
            CAST(
                CASE odt.ActionType
                    WHEN 'ADD'    THEN  t.QuantityGram * osi.ItemQty
                    WHEN 'REMOVE' THEN -t.QuantityGram * osi.ItemQty
                    ELSE 0
                END AS DECIMAL(18,3)
            ) AS NetQtyUsed
        FROM OrderStoreInfo osi
        INNER JOIN Sales.OrderDetailToppings odt ON osi.OrderDetailId = odt.OrderDetailId
        INNER JOIN Catalog.Toppings t ON odt.ToppingId = t.ToppingId
    ),
    -- Gộp tổng biến động theo từng nguyên liệu trong đơn
    CombinedUsage AS (
        SELECT StoreId, OrderCode, CreatedByEmployeeId, IngredientId, SUM(NetQtyUsed) AS TotalUsed
        FROM (
            SELECT StoreId, OrderCode, CreatedByEmployeeId, IngredientId, NetQtyUsed FROM BomUsage
            UNION ALL
            SELECT StoreId, OrderCode, CreatedByEmployeeId, IngredientId, NetQtyUsed FROM ToppingAdj
        ) AllUsage
        GROUP BY StoreId, OrderCode, CreatedByEmployeeId, IngredientId
        HAVING SUM(NetQtyUsed) <> 0
    )
    -- Khóa dòng tồn kho để cập nhật an toàn khi nhiều quầy cùng bán
    UPDATE inv WITH (UPDLOCK, ROWLOCK)
    SET
        inv.TheoreticalQty = inv.TheoreticalQty - cu.TotalUsed,
        inv.LastUpdatedAt  = SYSDATETIME()
    FROM Inventory.InventoryStock inv
    INNER JOIN CombinedUsage cu
        ON inv.StoreId = cu.StoreId
       AND inv.IngredientId = cu.IngredientId;

    -- Ghi lịch sử vào Thẻ kho (InventoryTransactions)
    ;WITH OrderStoreInfo AS (
        SELECT DISTINCT o.StoreId, o.OrderCode, o.CreatedByEmployeeId
        FROM inserted i
        INNER JOIN Sales.Orders o ON i.OrderId = o.OrderId
    ),
    BomUsage AS (
        SELECT o.StoreId, o.OrderCode, o.CreatedByEmployeeId, pr.IngredientId,
               CAST(pr.QuantityRequired * i.Quantity AS DECIMAL(18,3)) AS NetQtyUsed
        FROM inserted i
        INNER JOIN Sales.Orders o ON i.OrderId = o.OrderId
        INNER JOIN Catalog.ProductRecipes pr ON i.VariantId = pr.VariantId AND pr.IsDeleted = 0
    ),
    ToppingAdj AS (
        SELECT o.StoreId, o.OrderCode, o.CreatedByEmployeeId, t.IngredientId,
               CAST(CASE odt.ActionType WHEN 'ADD' THEN t.QuantityGram * i.Quantity WHEN 'REMOVE' THEN -t.QuantityGram * i.Quantity ELSE 0 END AS DECIMAL(18,3)) AS NetQtyUsed
        FROM inserted i
        INNER JOIN Sales.Orders o ON i.OrderId = o.OrderId
        INNER JOIN Sales.OrderDetailToppings odt ON i.OrderDetailId = odt.OrderDetailId
        INNER JOIN Catalog.Toppings t ON odt.ToppingId = t.ToppingId
    ),
    FinalDelta AS (
        SELECT StoreId, OrderCode, CreatedByEmployeeId, IngredientId, SUM(NetQtyUsed) AS TotalUsed
        FROM (
            SELECT * FROM BomUsage
            UNION ALL
            SELECT * FROM ToppingAdj
        ) x
        GROUP BY StoreId, OrderCode, CreatedByEmployeeId, IngredientId
        HAVING SUM(NetQtyUsed) <> 0
    )
    INSERT INTO Inventory.InventoryTransactions (
        StoreId, IngredientId, TransactionType, ReferenceCode,
        QuantityChange, BalanceAfter, CreatedByEmployeeId
    )
    SELECT
        fd.StoreId,
        fd.IngredientId,
        'SALE_DEDUCT',
        fd.OrderCode,
        -fd.TotalUsed,
        inv.TheoreticalQty,
        fd.CreatedByEmployeeId
    FROM FinalDelta fd
    INNER JOIN Inventory.InventoryStock inv
        ON fd.StoreId = inv.StoreId AND fd.IngredientId = inv.IngredientId;
END;
GO

-- Trigger 2: Tăng số lần mua của khách hàng khi đơn chuyển sang COMPLETED
CREATE OR ALTER TRIGGER Sales.trg_Orders_Completed_UpdateCustomer
ON Sales.Orders
AFTER UPDATE
AS
BEGIN
    SET NOCOUNT ON;

    IF NOT UPDATE(OrderStatus) RETURN;

    UPDATE c
    SET c.OrderCount = c.OrderCount + cnt.CompletedCount
    FROM Auth.Customers c
    INNER JOIN (
        SELECT i.CustomerId, COUNT(*) AS CompletedCount
        FROM inserted i
        INNER JOIN deleted d ON i.OrderId = d.OrderId
        WHERE i.OrderStatus = 'COMPLETED'
          AND d.OrderStatus <> 'COMPLETED'
          AND i.CustomerId > 0
        GROUP BY i.CustomerId
    ) cnt ON c.CustomerId = cnt.CustomerId;
END;
GO
