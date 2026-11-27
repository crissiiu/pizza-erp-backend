PizzaERP/
└── Database/
    ├── 01-Schemas/
    │   └── 01_Create_Schemas.sql          <-- Chứa lệnh: CREATE DATABASE và CREATE SCHEMA Auth, Catalog, Sales, Inventory
    │
    ├── 02-Tables/
    │   ├── 02_Table_Auth.sql              <-- Chứa: Stores, Roles, Permissions, RolePermissions, Employees, Customers
    │   ├── 02_Table_Catalog.sql           <-- Chứa: Ingredients, Products, ProductVariants, ProductRecipes, Toppings
    │   ├── 02_Table_Sales.sql             <-- Chứa: Promotions, Orders, OrderDetails, OrderDetailToppings, Deliveries
    │   └── 02_Table_Inventory.sql         <-- Chứa: InventoryStock, InventoryTransactions, StockReceipts, WasteLogs, DailyStockCounts...
    │
    ├── 03-Indexes/
    │   └── 03_Performance_Indexes.sql     <-- Chứa các câu lệnh CREATE INDEX tối ưu truy vấn (IX_Orders_Store_Status_Date...)
    │
    ├── 04-StoredProcedures/
    │   └── sp_Sales_CreateOrder.sql       <-- File chứa SP xử lý tạo đơn, tính tiền, trừ kho (Sẽ viết ở bước tới)
    │
    ├── 05-Triggers/
    │   └── trg_OrderDetails_Stock.sql     <-- File chứa các Trigger tự động trừ kho hoặc cập nhật khách thân thiết
    │
    ├── 06-Views/
    │   └── vw_DailyRevenueSummary.sql     <-- File chứa View tổng hợp doanh thu phục vụ báo cáo
    │
    └── 07-Seeds/
        └── 07_Seed_MasterData.sql         <-- Chứa toàn bộ dữ liệu mẫu: Cửa hàng, quyền, nhân sự 5 số, nguyên liệu, thực đơn Pizza