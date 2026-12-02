USE master;
GO

IF EXISTS (SELECT name FROM sys.databases WHERE name = N'PizzaERP_DB')
BEGIN
    ALTER DATABASE PizzaERP_DB SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
    DROP DATABASE PizzaERP_DB;
END
GO

CREATE DATABASE PizzaERP_DB;
GO

USE PizzaERP_DB;
GO

-- Tạo 4 Schema phân tách module rõ ràng
CREATE SCHEMA Auth;      -- Nhân sự, Khách hàng, Phân quyền
GO
CREATE SCHEMA Catalog;   -- Nguyên liệu, Sản phẩm, Biến thể, Topping, Định mức BOM
GO
CREATE SCHEMA Sales;     -- Đơn hàng, Bếp (KDS), Giao hàng (Delivery), Khuyến mãi
GO
CREATE SCHEMA Inventory; -- Tồn kho, Nhập kho, Hủy bánh, Kiểm kê cuối ngày
GO

/* =========================================================================
1. SCHEMA [Auth]: NHÂN VIÊN, PHÂN QUYỀN & KHÁCH HÀNG
   ========================================================================= */

-- Bảng Auth.Stores: Lưu danh sách cửa hàng/chi nhánh và ngưỡng chênh lệch kiểm kê cho phép
CREATE TABLE Auth.Stores (
    StoreId INT IDENTITY(1,1) PRIMARY KEY,
    StoreCode VARCHAR(20) NOT NULL UNIQUE,
    StoreName NVARCHAR(150) NOT NULL,
    Address NVARCHAR(255) NOT NULL,
    Phone VARCHAR(20) NULL,
    -- Ngưỡng % chênh lệch kiểm kho tối đa cho phép tự động cảnh báo (VD: 2.00%)
    AcceptableVariancePercent DECIMAL(5,2) NOT NULL DEFAULT 2.00, 
    IsActive BIT NOT NULL DEFAULT 1,
    CreatedAt DATETIME2 NOT NULL DEFAULT SYSDATETIME()
);

-- Bảng Auth.Roles: Định nghĩa các chức vụ vận hành (Quản lý trưởng, Trợ lý, BO, PO)
CREATE TABLE Auth.Roles (
    RoleId INT IDENTITY(1,1) PRIMARY KEY,
    RoleCode VARCHAR(30) NOT NULL UNIQUE, -- STORE_MGR, ASST_MGR, BO_STAFF, PO_STAFF
    RoleName NVARCHAR(100) NOT NULL,
    Description NVARCHAR(255) NULL
);

-- Bảng Auth.Permissions: Danh mục quyền thao tác chi tiết trên hệ thống POS, Bếp, Kho và Nhân sự
CREATE TABLE Auth.Permissions (
    PermissionId INT IDENTITY(1,1) PRIMARY KEY,
    PermissionCode VARCHAR(50) NOT NULL UNIQUE, -- POS_ORDER, KITCHEN_COOK, DELIVERY_TAKE, INV_COUNT, INV_APPROVE, ORDER_EDIT_SENT...
    PermissionName NVARCHAR(150) NOT NULL
);

-- Bảng Auth.RolePermissions: Bảng nối nhiều-nhiều gán quyền cho từng chức vụ
CREATE TABLE Auth.RolePermissions (
    RoleId INT NOT NULL FOREIGN KEY REFERENCES Auth.Roles(RoleId),
    PermissionId INT NOT NULL FOREIGN KEY REFERENCES Auth.Permissions(PermissionId),
    PRIMARY KEY (RoleId, PermissionId)
);

-- Bảng Auth.Employees: Thông tin nhân viên, ID 5 số, mã PIN tối đa 4 số và chức vụ trực thuộc cửa hàng
CREATE TABLE Auth.Employees (
    EmployeeId INT IDENTITY(1,1) PRIMARY KEY,
    StoreId INT NOT NULL FOREIGN KEY REFERENCES Auth.Stores(StoreId),
    EmployeeCode CHAR(5) NOT NULL UNIQUE,       -- ID đúng 5 ký tự số (VD: '10001')
    PinHash VARCHAR(255) NOT NULL,              -- Mã PIN tối đa 4 số (đã hash)
    FirstName NVARCHAR(50) NOT NULL,
    LastName NVARCHAR(50) NOT NULL,
    CCCD VARCHAR(20) NOT NULL UNIQUE,
    AvatarUrl VARCHAR(500) NULL,
    Hometown NVARCHAR(150) NULL,
    DateOfBirth DATE NULL,
    PhoneNumber VARCHAR(15) NOT NULL,
    RoleId INT NOT NULL FOREIGN KEY REFERENCES Auth.Roles(RoleId),
    IsActive BIT NOT NULL DEFAULT 1,
    CreatedAt DATETIME2 NOT NULL DEFAULT SYSDATETIME(),
    UpdatedAt DATETIME2 NULL,
    CONSTRAINT CK_Employees_CodeFormat CHECK (EmployeeCode LIKE '[0-9][0-9][0-9][0-9][0-9]')
);

-- Bảng Auth.Customers: Thông tin khách hàng (username là SĐT) và trạng thái khách thân thiết (> 3 lần mua)
CREATE TABLE Auth.Customers (
    CustomerId INT IDENTITY(1,1) PRIMARY KEY,
    PhoneNumber VARCHAR(15) NOT NULL UNIQUE,    -- Username là SĐT ('0000000000' là khách vãng lai)
    PasswordHash VARCHAR(255) NULL,             -- Có thể NULL nếu khách mua tại quầy chưa tạo pass web
    FirstName NVARCHAR(50) NOT NULL,
    LastName NVARCHAR(50) NOT NULL,
    Email VARCHAR(100) NULL,
    OrderCount INT NOT NULL DEFAULT 0,          -- Tự động tăng qua Trigger khi hoàn thành đơn
    IsLoyalCustomer AS (CASE WHEN OrderCount > 3 THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END) PERSISTED, -- Computed Column: > 3 lần là khách thân thiết
    CreatedAt DATETIME2 NOT NULL DEFAULT SYSDATETIME()
);

/* =========================================================================
2. SCHEMA [Catalog]: NGUYÊN LIỆU, SẢN PHẨM, TOPPING & ĐỊNH MỨC BOM
   ========================================================================= */

-- Bảng Catalog.Ingredients: Danh mục nguyên vật liệu kho (bột dough, phô mai, thơm, nước lon...)
CREATE TABLE Catalog.Ingredients (
    IngredientId INT IDENTITY(1,1) PRIMARY KEY,
    IngredientCode VARCHAR(30) NOT NULL UNIQUE, -- VD: ING_DOUGH_07, ING_CHEESE_MOZ
    IngredientName NVARCHAR(150) NOT NULL,
    UnitOfMeasure NVARCHAR(20) NOT NULL,        -- Cục, Gram, Lon, Chai, Ml
    Category NVARCHAR(50) NOT NULL,             -- Dough, Cheese, Meat, Veg, Drink, Packaging
    StandardCost DECIMAL(18,2) NOT NULL DEFAULT 0,
    IsActive BIT NOT NULL DEFAULT 1
);

-- Bảng Catalog.Products: Sản phẩm bán ra (Pizza, Món ăn kèm, Thức uống) và cờ hiển thị màn hình bếp
CREATE TABLE Catalog.Products (
    ProductId INT IDENTITY(1,1) PRIMARY KEY,
    ProductCode VARCHAR(30) NOT NULL UNIQUE,    -- VD: PZ_SEAFOOD, SIDE_CHICKEN, DRK_COKE
    ProductName NVARCHAR(150) NOT NULL,
    Category VARCHAR(20) NOT NULL,              -- 'PIZZA', 'SIDE', 'DRINK'
    Description NVARCHAR(500) NULL,
    MainImageUrl VARCHAR(500) NULL,
    SubImageUrls NVARCHAR(MAX) NULL,            -- Lưu mảng JSON ảnh phụ
    IsKitchenItem BIT NOT NULL DEFAULT 1,       -- 1: Hiện trên màn hình bếp (Pizza, Món phụ), 0: Không hiện (Nước)
    IsActive BIT NOT NULL DEFAULT 1,
    CONSTRAINT CK_Products_Category CHECK (Category IN ('PIZZA', 'SIDE', 'DRINK'))
);

-- Bảng Catalog.ProductVariants: Biến thể sản phẩm theo kích cỡ (7/9/12 inch), đế, viền, dung tích và giá bán
CREATE TABLE Catalog.ProductVariants (
    VariantId INT IDENTITY(1,1) PRIMARY KEY,
    ProductId INT NOT NULL FOREIGN KEY REFERENCES Catalog.Products(ProductId),
    SkuCode VARCHAR(40) NOT NULL UNIQUE,        -- VD: PZ_SEAFOOD_9_THICK_CHEESERIM
    SizeName NVARCHAR(30) NULL,                 -- '7 inch', '9 inch', '12 inch', '330ml', '1.5L'
    CrustName NVARCHAR(50) NULL,                -- 'Đế mỏng giòn', 'Đế vừa truyền thống', 'Đế dày xốp'
    RimName NVARCHAR(50) NULL,                  -- 'Không viền', 'Viền phô mai', 'Viền xúc xích'
    UnitPrice DECIMAL(18,2) NOT NULL,
    IsActive BIT NOT NULL DEFAULT 1
);

-- Bảng Catalog.ProductRecipes: Định mức nguyên vật liệu (BOM) chuẩn cho từng biến thể sản phẩm
CREATE TABLE Catalog.ProductRecipes (
    RecipeId INT IDENTITY(1,1) PRIMARY KEY,
    VariantId INT NOT NULL FOREIGN KEY REFERENCES Catalog.ProductVariants(VariantId),
    IngredientId INT NOT NULL FOREIGN KEY REFERENCES Catalog.Ingredients(IngredientId),
    QuantityRequired DECIMAL(18,3) NOT NULL,    -- VD: 1.000 (cục dough) hoặc 120.000 (gram phô mai)
    CONSTRAINT UQ_Variant_Ingredient UNIQUE (VariantId, IngredientId)
);

-- Bảng Catalog.Toppings: Tùy chọn thêm topping tính phí hoặc bớt thành phần mặc định của món
CREATE TABLE Catalog.Toppings (
    ToppingId INT IDENTITY(1,1) PRIMARY KEY,
    ToppingCode VARCHAR(30) NOT NULL UNIQUE,
    ToppingName NVARCHAR(100) NOT NULL,
    IngredientId INT NOT NULL FOREIGN KEY REFERENCES Catalog.Ingredients(IngredientId),
    QuantityGram DECIMAL(18,3) NOT NULL,        -- Lượng nguyên liệu cộng thêm/bớt đi khi chọn topping này
    ExtraPrice DECIMAL(18,2) NOT NULL,          -- Giá bán nếu khách chọn THÊM (Bớt đi thì giá = 0)
    IsActive BIT NOT NULL DEFAULT 1
);

/* =========================================================================
3. SCHEMA [Sales]: ĐƠN HÀNG, BẾP (KDS), GIAO HÀNG & KHUYẾN MÃI
   ========================================================================= */

-- Bảng Sales.Promotions: Chương trình khuyến mãi / mã giảm giá (hỗ trợ điều kiện khách thân thiết)
CREATE TABLE Sales.Promotions (
    PromotionId INT IDENTITY(1,1) PRIMARY KEY,
    PromoCode VARCHAR(30) NOT NULL UNIQUE,      -- VD: BOGO_TUE, LOYAL15
    PromoName NVARCHAR(150) NOT NULL,
    DiscountType VARCHAR(20) NOT NULL,          -- 'PERCENT', 'FIXED_AMOUNT'
    DiscountValue DECIMAL(18,2) NOT NULL,
    MinOrderAmount DECIMAL(18,2) NOT NULL DEFAULT 0,
    RequireLoyalCustomer BIT NOT NULL DEFAULT 0,-- 1: Chỉ áp dụng cho khách quay lại > 3 lần
    StartDate DATETIME2 NOT NULL,
    EndDate DATETIME2 NOT NULL,
    IsActive BIT NOT NULL DEFAULT 1
);

-- Bảng Sales.Orders: Đơn hàng tổng (loại đơn, giờ hẹn, giảm giá, trạng thái đơn, nhân viên tạo & người sửa)
CREATE TABLE Sales.Orders (
    OrderId INT IDENTITY(1,1) PRIMARY KEY,
    OrderCode VARCHAR(25) NOT NULL UNIQUE,      -- VD: ORD-20261115-0001
    StoreId INT NOT NULL FOREIGN KEY REFERENCES Auth.Stores(StoreId),
    CustomerId INT NOT NULL FOREIGN KEY REFERENCES Auth.Customers(CustomerId),
    OrderType VARCHAR(20) NOT NULL,             -- 'DINE_IN' (Ăn tại chỗ), 'CARRY_OUT' (Đến lấy), 'DELIVERY' (Giao hàng)
    DeliveryAddress NVARCHAR(300) NULL,
    ScheduledTime DATETIME2 NULL,               -- Giờ hẹn lấy/giao (NULL nếu lấy ngay)
    OrderNote NVARCHAR(500) NULL,
    PromotionId INT NULL FOREIGN KEY REFERENCES Sales.Promotions(PromotionId),
    SubTotal DECIMAL(18,2) NOT NULL DEFAULT 0,
    DiscountAmount DECIMAL(18,2) NOT NULL DEFAULT 0,
    TotalAmount DECIMAL(18,2) NOT NULL DEFAULT 0,
    -- Trạng thái đơn: SENT_TO_KITCHEN, READY, OUT_FOR_DELIVERY, COMPLETED, CANCELLED
    OrderStatus VARCHAR(30) NOT NULL DEFAULT 'SENT_TO_KITCHEN',
    CreatedByEmployeeId INT NOT NULL FOREIGN KEY REFERENCES Auth.Employees(EmployeeId),
    ModifiedByManagerId INT NULL FOREIGN KEY REFERENCES Auth.Employees(EmployeeId), -- Lưu vết Quản lý/Trợ lý sửa đơn
    CreatedAt DATETIME2 NOT NULL DEFAULT SYSDATETIME(),
    UpdatedAt DATETIME2 NULL,
    CONSTRAINT CK_Orders_Type CHECK (OrderType IN ('DINE_IN', 'CARRY_OUT', 'DELIVERY')),
    CONSTRAINT CK_Orders_Status CHECK (OrderStatus IN ('SENT_TO_KITCHEN', 'READY', 'OUT_FOR_DELIVERY', 'COMPLETED', 'CANCELLED'))
);

-- Bảng Sales.OrderDetails: Chi tiết từng món trong đơn và trạng thái nướng/hoàn tất tại bếp (KDS)
CREATE TABLE Sales.OrderDetails (
    OrderDetailId INT IDENTITY(1,1) PRIMARY KEY,
    OrderId INT NOT NULL FOREIGN KEY REFERENCES Sales.Orders(OrderId),
    VariantId INT NOT NULL FOREIGN KEY REFERENCES Catalog.ProductVariants(VariantId),
    Quantity INT NOT NULL CHECK (Quantity > 0),
    UnitPrice DECIMAL(18,2) NOT NULL,
    ToppingTotalPrice DECIMAL(18,2) NOT NULL DEFAULT 0,
    LineTotal AS ((UnitPrice + ToppingTotalPrice) * Quantity) PERSISTED,
    ItemNote NVARCHAR(255) NULL,
    -- Trạng thái bếp: WAITING (Chờ làm), BAKING (Đã nhấn Enter - đếm 3p ra lò), DONE (Đã chín), NOT_APPLICABLE (Nước uống)
    KitchenStatus VARCHAR(20) NOT NULL DEFAULT 'WAITING',
    OvenStartTime DATETIME2 NULL,               -- Mốc thời gian nhân viên bếp nhấn Enter
    CompletedTime DATETIME2 NULL,
    CONSTRAINT CK_OrderDetails_KitchenStatus CHECK (KitchenStatus IN ('WAITING', 'BAKING', 'DONE', 'NOT_APPLICABLE'))
);

-- Bảng Sales.OrderDetailToppings: Ghi nhận các topping thêm (ADD) hoặc thành phần bớt (REMOVE) cho từng món
CREATE TABLE Sales.OrderDetailToppings (
    OrderDetailToppingId INT IDENTITY(1,1) PRIMARY KEY,
    OrderDetailId INT NOT NULL FOREIGN KEY REFERENCES Sales.OrderDetails(OrderDetailId),
    ToppingId INT NOT NULL FOREIGN KEY REFERENCES Catalog.Toppings(ToppingId),
    ActionType VARCHAR(10) NOT NULL,            -- 'ADD' (Thêm topping) hoặc 'REMOVE' (Bỏ bớt thành phần)
    AppliedPrice DECIMAL(18,2) NOT NULL DEFAULT 0,
    CONSTRAINT CK_OrderDetailToppings_Action CHECK (ActionType IN ('ADD', 'REMOVE'))
);

-- Bảng Sales.Deliveries: Theo dõi nhân viên BO nhận đơn giao hàng, thời điểm xuất phát và hoàn tất giao đơn
CREATE TABLE Sales.Deliveries (
    DeliveryId INT IDENTITY(1,1) PRIMARY KEY,
    OrderId INT NOT NULL UNIQUE FOREIGN KEY REFERENCES Sales.Orders(OrderId),
    DriverEmployeeId INT NOT NULL FOREIGN KEY REFERENCES Auth.Employees(EmployeeId),
    PickedUpAt DATETIME2 NOT NULL DEFAULT SYSDATETIME(), -- Thời điểm BO nhập ID+PIN nhận đơn
    DeliveredAt DATETIME2 NULL,                          -- Thời điểm BO về nhấn Out đơn
    Status VARCHAR(20) NOT NULL DEFAULT 'IN_TRANSIT',    -- 'IN_TRANSIT', 'DELIVERED'
    CONSTRAINT CK_Deliveries_Status CHECK (Status IN ('IN_TRANSIT', 'DELIVERED'))
);

/* =========================================================================
4. SCHEMA [Inventory]: QUẢN LÝ KHO, NHẬP HÀNG, HỦY BÁNH & KIỂM KÊ
   ========================================================================= */

-- Bảng Inventory.InventoryStock: Tồn kho lý thuyết tức thời của từng nguyên liệu theo cửa hàng
CREATE TABLE Inventory.InventoryStock (
    StoreId INT NOT NULL FOREIGN KEY REFERENCES Auth.Stores(StoreId),
    IngredientId INT NOT NULL FOREIGN KEY REFERENCES Catalog.Ingredients(IngredientId),
    TheoreticalQty DECIMAL(18,3) NOT NULL DEFAULT 0, -- Hệ thống tự động cộng/trừ theo thời gian thực
    LastUpdatedAt DATETIME2 NOT NULL DEFAULT SYSDATETIME(),
    RowVersion ROWVERSION,                           -- Chống xung đột ghi đè khi nhiều đơn trừ kho cùng lúc
    PRIMARY KEY (StoreId, IngredientId)
);

-- Bảng Inventory.InventoryTransactions: Thẻ kho ghi toàn bộ biến động nhập, bán, hủy bánh và điều chỉnh kiểm kê
CREATE TABLE Inventory.InventoryTransactions (
    TransactionId BIGINT IDENTITY(1,1) PRIMARY KEY,
    StoreId INT NOT NULL FOREIGN KEY REFERENCES Auth.Stores(StoreId),
    IngredientId INT NOT NULL FOREIGN KEY REFERENCES Catalog.Ingredients(IngredientId),
    TransactionType VARCHAR(20) NOT NULL,            -- 'RECEIPT' (Nhập), 'SALE_DEDUCT' (Bán), 'WASTE' (Hủy bánh), 'STOCK_COUNT_ADJ' (Chốt kiểm kê)
    ReferenceCode VARCHAR(30) NOT NULL,              -- Mã phiếu nhập / Mã đơn hàng / Mã phiếu hủy
    QuantityChange DECIMAL(18,3) NOT NULL,           -- Dương (+) khi nhập, Âm (-) khi xuất/bán/hủy
    BalanceAfter DECIMAL(18,3) NOT NULL,
    CreatedByEmployeeId INT NULL FOREIGN KEY REFERENCES Auth.Employees(EmployeeId),
    CreatedAt DATETIME2 NOT NULL DEFAULT SYSDATETIME()
);

-- Bảng Inventory.StockReceipts: Phiếu nhập hàng hóa nguyên liệu vào kho cửa hàng
CREATE TABLE Inventory.StockReceipts (
    ReceiptId INT IDENTITY(1,1) PRIMARY KEY,
    ReceiptCode VARCHAR(25) NOT NULL UNIQUE,
    StoreId INT NOT NULL FOREIGN KEY REFERENCES Auth.Stores(StoreId),
    SupplierName NVARCHAR(150) NULL,
    Note NVARCHAR(300) NULL,
    CreatedByEmployeeId INT NOT NULL FOREIGN KEY REFERENCES Auth.Employees(EmployeeId),
    CreatedAt DATETIME2 NOT NULL DEFAULT SYSDATETIME()
);

-- Bảng Inventory.StockReceiptDetails: Chi tiết số lượng và đơn giá từng nguyên liệu trong phiếu nhập
CREATE TABLE Inventory.StockReceiptDetails (
    ReceiptDetailId INT IDENTITY(1,1) PRIMARY KEY,
    ReceiptId INT NOT NULL FOREIGN KEY REFERENCES Inventory.StockReceipts(ReceiptId),
    IngredientId INT NOT NULL FOREIGN KEY REFERENCES Catalog.Ingredients(IngredientId),
    QuantityReceived DECIMAL(18,3) NOT NULL CHECK (QuantityReceived > 0),
    UnitCost DECIMAL(18,2) NOT NULL DEFAULT 0
);

-- Bảng Inventory.WasteLogs: Ghi nhận bánh hủy hoặc nguyên liệu hư hỏng kèm lý do và người báo cáo
CREATE TABLE Inventory.WasteLogs (
    WasteId INT IDENTITY(1,1) PRIMARY KEY,
    WasteCode VARCHAR(25) NOT NULL UNIQUE,
    StoreId INT NOT NULL FOREIGN KEY REFERENCES Auth.Stores(StoreId),
    VariantId INT NULL FOREIGN KEY REFERENCES Catalog.ProductVariants(VariantId), -- Hủy theo thành phẩm bánh
    IngredientId INT NULL FOREIGN KEY REFERENCES Catalog.Ingredients(IngredientId), -- Hoặc hủy trực tiếp nguyên liệu
    Quantity DECIMAL(18,3) NOT NULL CHECK (Quantity > 0),
    Reason NVARCHAR(255) NOT NULL,                   -- VD: Nướng cháy, rớt sàn, khách hủy sau khi làm
    ReportedByEmployeeId INT NOT NULL FOREIGN KEY REFERENCES Auth.Employees(EmployeeId),
    CreatedAt DATETIME2 NOT NULL DEFAULT SYSDATETIME()
);

-- Bảng Inventory.DailyStockCounts: Phiên kiểm kê cuối ngày do Trợ lý lập và Cửa hàng trưởng duyệt chốt sổ
CREATE TABLE Inventory.DailyStockCounts (
    CountId INT IDENTITY(1,1) PRIMARY KEY,
    CountCode VARCHAR(25) NOT NULL UNIQUE,
    StoreId INT NOT NULL FOREIGN KEY REFERENCES Auth.Stores(StoreId),
    CountDate DATE NOT NULL,
    CountedByEmployeeId INT NOT NULL FOREIGN KEY REFERENCES Auth.Employees(EmployeeId), -- Trợ lý đếm
    ApprovedByManagerId INT NULL FOREIGN KEY REFERENCES Auth.Employees(EmployeeId),     -- Cửa hàng trưởng duyệt
    Status VARCHAR(20) NOT NULL DEFAULT 'PENDING_APPROVAL', -- 'PENDING_APPROVAL', 'APPROVED', 'REJECTED'
    ManagerNote NVARCHAR(300) NULL,
    CreatedAt DATETIME2 NOT NULL DEFAULT SYSDATETIME(),
    ApprovedAt DATETIME2 NULL,
    CONSTRAINT UQ_Store_CountDate UNIQUE (StoreId, CountDate),
    CONSTRAINT CK_DailyStockCounts_Status CHECK (Status IN ('PENDING_APPROVAL', 'APPROVED', 'REJECTED'))
);

-- Bảng Inventory.DailyStockCountDetails: So sánh tồn lý thuyết hệ thống và tồn thực tế kiểm đếm từng nguyên liệu
CREATE TABLE Inventory.DailyStockCountDetails (
    CountDetailId INT IDENTITY(1,1) PRIMARY KEY,
    CountId INT NOT NULL FOREIGN KEY REFERENCES Inventory.DailyStockCounts(CountId),
    IngredientId INT NOT NULL FOREIGN KEY REFERENCES Catalog.Ingredients(IngredientId),
    SystemCalculatedQty DECIMAL(18,3) NOT NULL, -- Số lượng lý thuyết hệ thống tính trong ngày
    ActualCountedQty DECIMAL(18,3) NOT NULL,    -- Số lượng thực tế trợ lý đếm được
    VarianceQty AS (ActualCountedQty - SystemCalculatedQty) PERSISTED,
    VariancePercent AS (
        CASE WHEN SystemCalculatedQty = 0 THEN 0 
             ELSE CAST(((ActualCountedQty - SystemCalculatedQty) / SystemCalculatedQty) * 100 AS DECIMAL(10,2)) 
        END
    ) PERSISTED
);

/* =========================================================================
5. ĐÁNH INDEX TỐI ƯU HIỆU NĂNG TRUY VẤN (PERFORMANCE TUNING)
   ========================================================================= */

CREATE INDEX IX_Orders_Store_Status_Date ON Sales.Orders(StoreId, OrderStatus, CreatedAt DESC) INCLUDE (OrderCode, OrderType, ScheduledTime, TotalAmount);
CREATE INDEX IX_OrderDetails_Kitchen ON Sales.OrderDetails(KitchenStatus, OvenStartTime) INCLUDE (OrderId, VariantId, Quantity, ItemNote);
CREATE INDEX IX_Deliveries_Driver_Status ON Sales.Deliveries(DriverEmployeeId, Status) INCLUDE (OrderId, PickedUpAt);
CREATE INDEX IX_InventoryTransactions_Store_Ing_Date ON Inventory.InventoryTransactions(StoreId, IngredientId, CreatedAt DESC);
CREATE INDEX IX_Products_Active_Name_Id
    ON Catalog.Products(IsActive, ProductName, ProductId)
    INCLUDE (Category, ProductCode, Description, MainImageUrl, IsKitchenItem);
CREATE INDEX IX_Products_Active_Category_Name_Id
    ON Catalog.Products(IsActive, Category, ProductName, ProductId)
    INCLUDE (ProductCode, Description, MainImageUrl, IsKitchenItem);
CREATE INDEX IX_ProductVariants_Product_Active
    ON Catalog.ProductVariants(ProductId, IsActive)
    INCLUDE (UnitPrice);
GO

/* =========================================================================
6. LƯU MÔ TẢ BẢNG VÀO METADATA SQL SERVER (MS_Description)
   ========================================================================= */

-- Schema Auth
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Danh sách cửa hàng/chi nhánh và ngưỡng phần trăm chênh lệch kiểm kho cho phép.', @level0type=N'SCHEMA', @level0name=N'Auth', @level1type=N'TABLE', @level1name=N'Stores';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Các chức vụ trong cửa hàng: Quản lý trưởng, Trợ lý quản lý, Nhân viên BO, Nhân viên PO.', @level0type=N'SCHEMA', @level0name=N'Auth', @level1type=N'TABLE', @level1name=N'Roles';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Danh mục các quyền nghiệp vụ chi tiết trên POS, màn hình bếp KDS, giao hàng và kho.', @level0type=N'SCHEMA', @level0name=N'Auth', @level1type=N'TABLE', @level1name=N'Permissions';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Bảng phân quyền nhiều-nhiều giữa chức vụ (Role) và quyền thao tác (Permission).', @level0type=N'SCHEMA', @level0name=N'Auth', @level1type=N'TABLE', @level1name=N'RolePermissions';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Hồ sơ nhân viên, ID đăng nhập 5 chữ số, mã PIN tối đa 4 chữ số và chức vụ trực thuộc cửa hàng.', @level0type=N'SCHEMA', @level0name=N'Auth', @level1type=N'TABLE', @level1name=N'Employees';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Thông tin khách hàng (username là SĐT), số lần đặt hàng và cờ khách thân thiết (> 3 lần).', @level0type=N'SCHEMA', @level0name=N'Auth', @level1type=N'TABLE', @level1name=N'Customers';

-- Schema Catalog
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Danh mục nguyên vật liệu kho (bột dough 7/9/12 inch, phô mai, thơm, nước lon...) và đơn vị tính.', @level0type=N'SCHEMA', @level0name=N'Catalog', @level1type=N'TABLE', @level1name=N'Ingredients';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Sản phẩm bán ra (Pizza, Món ăn kèm, Thức uống) và cờ IsKitchenItem để lọc hiển thị trên bếp.', @level0type=N'SCHEMA', @level0name=N'Catalog', @level1type=N'TABLE', @level1name=N'Products';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Biến thể sản phẩm theo kích cỡ, loại đế, viền bánh hoặc dung tích cùng đơn giá tương ứng.', @level0type=N'SCHEMA', @level0name=N'Catalog', @level1type=N'TABLE', @level1name=N'ProductVariants';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Định mức nguyên vật liệu (BOM) tiêu hao cho từng biến thể sản phẩm.', @level0type=N'SCHEMA', @level0name=N'Catalog', @level1type=N'TABLE', @level1name=N'ProductRecipes';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Tùy chọn thêm topping tính tiền hoặc bớt thành phần mặc định khi làm món.', @level0type=N'SCHEMA', @level0name=N'Catalog', @level1type=N'TABLE', @level1name=N'Toppings';

-- Schema Sales
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Các chương trình khuyến mãi và mã giảm giá (có hỗ trợ điều kiện khách hàng thân thiết).', @level0type=N'SCHEMA', @level0name=N'Sales', @level1type=N'TABLE', @level1name=N'Promotions';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Đơn hàng chính: hình thức phục vụ, giờ hẹn, giảm giá, trạng thái đơn, nhân viên tạo và người sửa.', @level0type=N'SCHEMA', @level0name=N'Sales', @level1type=N'TABLE', @level1name=N'Orders';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Chi tiết món trong đơn hàng và trạng thái làm bánh/nướng 3 phút trên màn hình bếp (KDS).', @level0type=N'SCHEMA', @level0name=N'Sales', @level1type=N'TABLE', @level1name=N'OrderDetails';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Chi tiết thao tác thêm (ADD) hoặc bớt (REMOVE) topping trên từng dòng món trong đơn.', @level0type=N'SCHEMA', @level0name=N'Sales', @level1type=N'TABLE', @level1name=N'OrderDetailToppings';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Quản lý điều phối giao hàng của nhân viên BO (nhận đơn tối đa 3 đơn, thời điểm xuất phát và hoàn tất).', @level0type=N'SCHEMA', @level0name=N'Sales', @level1type=N'TABLE', @level1name=N'Deliveries';

-- Schema Inventory
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Số lượng tồn kho lý thuyết tức thời của từng nguyên liệu tại cửa hàng (có RowVersion chống ghi đè).', @level0type=N'SCHEMA', @level0name=N'Inventory', @level1type=N'TABLE', @level1name=N'InventoryStock';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Thẻ kho lưu lịch sử biến động nhập, trừ theo đơn, hủy bánh và điều chỉnh chốt kiểm kê.', @level0type=N'SCHEMA', @level0name=N'Inventory', @level1type=N'TABLE', @level1name=N'InventoryTransactions';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Phiếu nhập hàng hóa nguyên liệu vào kho do Trợ lý quản lý lập.', @level0type=N'SCHEMA', @level0name=N'Inventory', @level1type=N'TABLE', @level1name=N'StockReceipts';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Chi tiết từng nguyên liệu, số lượng nhập và đơn giá thuộc phiếu nhập kho.', @level0type=N'SCHEMA', @level0name=N'Inventory', @level1type=N'TABLE', @level1name=N'StockReceiptDetails';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Nhật ký hủy bánh hoặc nguyên liệu hư hỏng phục vụ đối soát hao hụt tồn kho.', @level0type=N'SCHEMA', @level0name=N'Inventory', @level1type=N'TABLE', @level1name=N'WasteLogs';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Phiếu kiểm kê cuối ngày do Trợ lý kiểm đếm và Cửa hàng trưởng duyệt làm mốc ngày mới.', @level0type=N'SCHEMA', @level0name=N'Inventory', @level1type=N'TABLE', @level1name=N'DailyStockCounts';
EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Chi tiết đối chiếu số lượng tính toán hệ thống, số lượng đếm thực tế và độ lệch kiểm kê.', @level0type=N'SCHEMA', @level0name=N'Inventory', @level1type=N'TABLE', @level1name=N'DailyStockCountDetails';
GO