USE [PizzaERP_DB];
GO

IF NOT EXISTS
(
    SELECT 1
    FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'Catalog.Products')
      AND name = N'IX_Products_Active_Name_Id'
)
BEGIN
    CREATE INDEX IX_Products_Active_Name_Id
        ON Catalog.Products(IsActive, ProductName, ProductId)
        INCLUDE (Category, ProductCode, Description, MainImageUrl, IsKitchenItem);
END;
GO

IF NOT EXISTS
(
    SELECT 1
    FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'Catalog.Products')
      AND name = N'IX_Products_Active_Category_Name_Id'
)
BEGIN
    CREATE INDEX IX_Products_Active_Category_Name_Id
        ON Catalog.Products(IsActive, Category, ProductName, ProductId)
        INCLUDE (ProductCode, Description, MainImageUrl, IsKitchenItem);
END;
GO

IF NOT EXISTS
(
    SELECT 1
    FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'Catalog.ProductVariants')
      AND name = N'IX_ProductVariants_Product_Active'
)
BEGIN
    CREATE INDEX IX_ProductVariants_Product_Active
        ON Catalog.ProductVariants(ProductId, IsActive)
        INCLUDE (UnitPrice);
END;
GO