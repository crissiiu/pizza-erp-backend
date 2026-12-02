USE PizzaERP_DB;
GO

/* =========================================================================
   1. CỬA HÀNG & PHÂN QUYỀN (AUTH)
   ========================================================================= */

-- Cửa hàng hoạt động (ngưỡng chênh lệch kiểm kê 2.50%)
INSERT INTO Auth.Stores (StoreCode, StoreName, Address, Phone, AcceptableVariancePercent, IsActive)
VALUES
('HCM01', N'Domino''s Pizza - Nguyễn Thị Minh Khai', N'123 Nguyễn Thị Minh Khai, Q.1, TP.HCM', '19006099', 2.50, 1),
('HCM02', N'Domino''s Pizza - Phan Xích Long', N'456 Phan Xích Long, Q. Phú Nhuận, TP.HCM', '19006098', 2.00, 1);

-- Chức vụ
INSERT INTO Auth.Roles (RoleCode, RoleName, Description) VALUES
('STORE_MGR', N'Quản lý trưởng (Cửa hàng trưởng)', N'Toàn quyền hệ thống, duyệt kiểm kê, sửa đơn đã gửi bếp, quản lý nhân sự & doanh thu'),
('ASST_MGR',  N'Trợ lý quản lý', N'Kiểm kho, nhập kho, hủy bánh, sửa đơn đã gửi bếp và toàn bộ quyền của nhân viên'),
('BO_STAFF',  N'Nhân viên BO (Back of House)', N'Làm bánh tại bếp (KDS) và nhận đơn giao hàng (Delivery tối đa 3 đơn)'),
('PO_STAFF',  N'Nhân viên PO (Front of House)', N'Nhận order tại quầy, làm bánh tại bếp (KDS) và dọn dẹp quầy');

-- Quyền chi tiết
INSERT INTO Auth.Permissions (PermissionCode, PermissionName) VALUES
('POS_ORDER',       N'Tạo đơn hàng tại quầy & in bill'),
('ORDER_EDIT_SENT', N'Sửa/hủy món sau khi đơn đã gửi vào bếp'),
('KITCHEN_COOK',    N'Thao tác màn hình bếp (Nhấn Enter nướng bánh)'),
('DELIVERY_TAKE',   N'Nhận đơn đi giao & Out đơn hoàn thành'),
('INV_RECEIPT',     N'Nhập hàng hóa vào kho'),
('INV_COUNT',       N'Kiểm đếm tồn kho thực tế cuối ngày'),
('INV_WASTE',       N'Ghi nhận hủy bánh / nguyên liệu hỏng'),
('INV_APPROVE',     N'Xác nhận & chốt sổ kiểm kê cuối ngày'),
('HR_MANAGE',       N'Quản lý nhân viên, cấp tài khoản & đổi PIN/ID'),
('REPORT_REVENUE',  N'Xem báo cáo doanh thu & thất thoát');

-- Gán quyền theo chức vụ (lấy động RoleId & PermissionId theo Code để an toàn)
INSERT INTO Auth.RolePermissions (RoleId, PermissionId)
SELECT r.RoleId, p.PermissionId
FROM Auth.Roles r
CROSS JOIN Auth.Permissions p
WHERE r.RoleCode = 'STORE_MGR';

INSERT INTO Auth.RolePermissions (RoleId, PermissionId)
SELECT r.RoleId, p.PermissionId
FROM Auth.Roles r
CROSS JOIN Auth.Permissions p
WHERE r.RoleCode = 'ASST_MGR'
  AND p.PermissionCode NOT IN ('HR_MANAGE', 'INV_APPROVE');

INSERT INTO Auth.RolePermissions (RoleId, PermissionId)
SELECT r.RoleId, p.PermissionId
FROM Auth.Roles r
CROSS JOIN Auth.Permissions p
WHERE r.RoleCode = 'BO_STAFF'
  AND p.PermissionCode IN ('KITCHEN_COOK', 'DELIVERY_TAKE');

INSERT INTO Auth.RolePermissions (RoleId, PermissionId)
SELECT r.RoleId, p.PermissionId
FROM Auth.Roles r
CROSS JOIN Auth.Permissions p
WHERE r.RoleCode = 'PO_STAFF'
  AND p.PermissionCode IN ('POS_ORDER', 'KITCHEN_COOK');

/* =========================================================================
   2. NHÂN VIÊN (ID 5 SỐ, PIN TỐI ĐA 4 SỐ) & KHÁCH HÀNG
   ========================================================================= */

DECLARE @Store1 INT = (SELECT StoreId FROM Auth.Stores WHERE StoreCode = 'HCM01');
DECLARE @RoleMgr INT  = (SELECT RoleId FROM Auth.Roles WHERE RoleCode = 'STORE_MGR');
DECLARE @RoleAsst INT = (SELECT RoleId FROM Auth.Roles WHERE RoleCode = 'ASST_MGR');
DECLARE @RoleBo INT   = (SELECT RoleId FROM Auth.Roles WHERE RoleCode = 'BO_STAFF');
DECLARE @RolePo INT   = (SELECT RoleId FROM Auth.Roles WHERE RoleCode = 'PO_STAFF');

INSERT INTO Auth.Employees (StoreId, EmployeeCode, PinHash, FirstName, LastName, CCCD, AvatarUrl, Hometown, DateOfBirth, PhoneNumber, RoleId, IsActive)
VALUES
(@Store1, '10001', '1234', N'Minh',  N'Nguyễn Văn', '079090000001', N'/images/avatars/10001.jpg', N'TP.HCM',     '1992-05-10', '0901111111', @RoleMgr,  1),
(@Store1, '20001', '1111', N'Lan',   N'Trần Thị',   '079095000002', N'/images/avatars/20001.jpg', N'Đồng Nai',   '1996-08-20', '0902222222', @RoleAsst, 1),
(@Store1, '30001', '2222', N'Hùng',  N'Lê Hoàng',   '079099000003', N'/images/avatars/30001.jpg', N'Long An',    '2000-01-15', '0903333333', @RoleBo,   1),
(@Store1, '30002', '3333', N'Tuấn',  N'Phạm Anh',   '079099000004', N'/images/avatars/30002.jpg', N'Bình Dương', '2001-03-12', '0904444444', @RoleBo,   1),
(@Store1, '40001', '4444', N'Trang', N'Võ Thùy',    '079202000005', N'/images/avatars/40001.jpg', N'Tiền Giang', '2002-11-25', '0905555555', @RolePo,   1),
(@Store1, '40002', '5555', N'Khoa',  N'Đỗ Đăng',    '079203000006', NULL,                         N'Bến Tre',    '2001-07-04', '0906666666', @RolePo,   1);

-- Khách vãng lai ('0000000000'), khách mới (1 đơn) và khách thân thiết (> 3 đơn -> IsLoyalCustomer = 1)
INSERT INTO Auth.Customers (PhoneNumber, PasswordHash, FirstName, LastName, Email, OrderCount)
VALUES
('0000000000', NULL,          N'Khách', N'Vãng Lai', NULL,                      0),
('0911223344', 'pass123',     N'An',    N'Trần Minh', 'an.tran@example.com',     1),
('0988888888', 'loyal123',    N'Hoàng', N'Đặng Minh', 'hoang.dang@example.com',  4),
('0977777777', 'vip123',      N'Mai',   N'Lý Ngọc',   'mai.ly@example.com',      7);

/* =========================================================================
   3. NGUYÊN LIỆU, SẢN PHẨM, BIẾN THỂ, BOM & TOPPING (CATALOG)
   ========================================================================= */

INSERT INTO Catalog.Ingredients (IngredientCode, IngredientName, UnitOfMeasure, Category, StandardCost, IsActive)
VALUES
('ING_DOUGH_07',  N'Bột tươi Dough 7 inch',      N'Cục',  'Dough',   12000, 1),
('ING_DOUGH_09',  N'Bột tươi Dough 9 inch',      N'Cục',  'Dough',   18000, 1),
('ING_DOUGH_12',  N'Bột tươi Dough 12 inch',     N'Cục',  'Dough',   25000, 1),
('ING_CHEESE',    N'Phô mai Mozzarella bào sợi', N'Gram', 'Cheese',  220,   1),
('ING_PINEAPPLE', N'Thơm (Dứa) cắt lát',         N'Gram', 'Veg',     45,    1),
('ING_SHRIMP',    N'Tôm sú bóc vỏ',              N'Gram', 'Meat',    320,   1),
('ING_SAUSAGE',   N'Xúc xích Pepperoni',         N'Gram', 'Meat',    280,   1),
('ING_CHICKEN',   N'Cánh gà tẩm vị BBQ',         N'Gram', 'Meat',    140,   1),
('ING_COKE_330',  N'Nước ngọt Coca-Cola 330ml',  N'Lon',  'Drink',   7000,  1),
('ING_SPRITE_330',N'Nước ngọt Sprite 330ml',     N'Lon',  'Drink',   7000,  1);

-- Tồn kho lý thuyết ban đầu tại cửa hàng 1
INSERT INTO Inventory.InventoryStock (StoreId, IngredientId, TheoreticalQty)
SELECT @Store1, IngredientId,
       CASE IngredientCode
           WHEN 'ING_DOUGH_07'   THEN 50.000
           WHEN 'ING_DOUGH_09'   THEN 100.000
           WHEN 'ING_DOUGH_12'   THEN 60.000
           WHEN 'ING_CHEESE'     THEN 15000.000
           WHEN 'ING_PINEAPPLE'  THEN 5000.000
           WHEN 'ING_SHRIMP'     THEN 4000.000
           WHEN 'ING_SAUSAGE'    THEN 5000.000
           WHEN 'ING_CHICKEN'    THEN 8000.000
           WHEN 'ING_COKE_330'   THEN 120.000
           WHEN 'ING_SPRITE_330' THEN 90.000
       END
FROM Catalog.Ingredients;

-- Sản phẩm: Pizza & Món ăn kèm hiện bếp (IsKitchenItem = 1); Nước uống không hiện bếp (IsKitchenItem = 0)
INSERT INTO Catalog.Products (ProductCode, ProductName, Category, Description, MainImageUrl, SubImageUrls, IsKitchenItem, IsActive)
VALUES
('PZ_HAWAII',   N'Pizza Hawaiian Nhiệt Đới',    N'PIZZA', N'Thơm ngọt dịu kết hợp xúc xích và phô mai Mozzarella', N'/images/menu/pz-hawaii-main.jpg', N'["/images/menu/pz-hawaii-1.jpg","/images/menu/pz-hawaii-2.jpg"]', 1, 1),
('PZ_SEAFOOD',  N'Pizza Hải Sản Xốt Pesto',     N'PIZZA', N'Tôm tươi và phô mai Mozzarella đậm đà',                N'/images/menu/pz-seafood-main.jpg', NULL, 1, 1),
('SIDE_WINGS',  N'Cánh Gà Nướng BBQ (4 miếng)', N'SIDE',  N'Cánh gà nướng phủ xốt BBQ',                          N'/images/menu/side-wings-main.jpg', NULL, 1, 1),
('DRK_COKE',    N'Coca-Cola Lon 330ml',         N'DRINK', N'Nước giải khát có gas lon 330ml',                     N'/images/menu/drk-coke-main.jpg', NULL, 0, 1),
('DRK_SPRITE',  N'Sprite Lon 330ml',            N'DRINK', N'Nước giải khát vị chanh lon 330ml',                   N'/images/menu/drk-sprite-main.jpg', NULL, 0, 1);

-- Biến thể sản phẩm
INSERT INTO Catalog.ProductVariants (ProductId, SkuCode, SizeName, CrustName, RimName, UnitPrice, IsActive)
SELECT p.ProductId, v.SkuCode, v.SizeName, v.CrustName, v.RimName, v.UnitPrice, 1
FROM Catalog.Products p
CROSS APPLY (
    SELECT 'PZ_HAWAII',  'PZ_HAWAII_7_STD_NONE',   N'7 inch',  N'Đế vừa truyền thống', N'Không viền',   99000  UNION ALL
    SELECT 'PZ_HAWAII',  'PZ_HAWAII_9_STD_NONE',   N'9 inch',  N'Đế vừa truyền thống', N'Không viền',   179000 UNION ALL
    SELECT 'PZ_HAWAII',  'PZ_HAWAII_9_STD_CHEESE', N'9 inch',  N'Đế vừa truyền thống', N'Viền phô mai', 219000 UNION ALL
    SELECT 'PZ_SEAFOOD', 'PZ_SEAFOOD_9_THIN_NONE', N'9 inch',  N'Đế mỏng giòn',        N'Không viền',   209000 UNION ALL
    SELECT 'PZ_SEAFOOD', 'PZ_SEAFOOD_12_STD_NONE', N'12 inch', N'Đế vừa truyền thống', N'Không viền',   299000 UNION ALL
    SELECT 'SIDE_WINGS', 'SIDE_WINGS_4PCS',        N'4 miếng', NULL,                  NULL,           89000  UNION ALL
    SELECT 'DRK_COKE',   'DRK_COKE_330ML',         N'330ml',   NULL,                  NULL,           20000  UNION ALL
    SELECT 'DRK_SPRITE', 'DRK_SPRITE_330ML',       N'330ml',   NULL,                  NULL,           20000
) v(ProdCode, SkuCode, SizeName, CrustName, RimName, UnitPrice)
WHERE p.ProductCode = v.ProdCode;

-- Định mức nguyên vật liệu (BOM)
INSERT INTO Catalog.ProductRecipes (VariantId, IngredientId, QuantityRequired)
SELECT pv.VariantId, ing.IngredientId, bom.Qty
FROM Catalog.ProductVariants pv
INNER JOIN Catalog.Products p ON pv.ProductId = p.ProductId
CROSS APPLY (
    SELECT 'PZ_HAWAII_7_STD_NONE',   'ING_DOUGH_07',   1.000   UNION ALL
    SELECT 'PZ_HAWAII_7_STD_NONE',   'ING_CHEESE',     80.000  UNION ALL
    SELECT 'PZ_HAWAII_7_STD_NONE',   'ING_PINEAPPLE',  40.000  UNION ALL
    SELECT 'PZ_HAWAII_7_STD_NONE',   'ING_SAUSAGE',    40.000  UNION ALL

    SELECT 'PZ_HAWAII_9_STD_NONE',   'ING_DOUGH_09',   1.000   UNION ALL
    SELECT 'PZ_HAWAII_9_STD_NONE',   'ING_CHEESE',     120.000 UNION ALL
    SELECT 'PZ_HAWAII_9_STD_NONE',   'ING_PINEAPPLE',  60.000  UNION ALL
    SELECT 'PZ_HAWAII_9_STD_NONE',   'ING_SAUSAGE',    60.000  UNION ALL

    SELECT 'PZ_HAWAII_9_STD_CHEESE', 'ING_DOUGH_09',   1.000   UNION ALL
    SELECT 'PZ_HAWAII_9_STD_CHEESE', 'ING_CHEESE',     170.000 UNION ALL
    SELECT 'PZ_HAWAII_9_STD_CHEESE', 'ING_PINEAPPLE',  60.000  UNION ALL
    SELECT 'PZ_HAWAII_9_STD_CHEESE', 'ING_SAUSAGE',    60.000  UNION ALL

    SELECT 'PZ_SEAFOOD_9_THIN_NONE', 'ING_DOUGH_09',   1.000   UNION ALL
    SELECT 'PZ_SEAFOOD_9_THIN_NONE', 'ING_CHEESE',     120.000 UNION ALL
    SELECT 'PZ_SEAFOOD_9_THIN_NONE', 'ING_SHRIMP',     90.000  UNION ALL

    SELECT 'PZ_SEAFOOD_12_STD_NONE','ING_DOUGH_12',   1.000   UNION ALL
    SELECT 'PZ_SEAFOOD_12_STD_NONE','ING_CHEESE',     180.000 UNION ALL
    SELECT 'PZ_SEAFOOD_12_STD_NONE','ING_SHRIMP',     140.000 UNION ALL

    SELECT 'SIDE_WINGS_4PCS',        'ING_CHICKEN',    250.000 UNION ALL
    SELECT 'DRK_COKE_330ML',         'ING_COKE_330',   1.000   UNION ALL
    SELECT 'DRK_SPRITE_330ML',       'ING_SPRITE_330', 1.000
) bom(SkuCode, IngCode, Qty)
INNER JOIN Catalog.Ingredients ing ON ing.IngredientCode = bom.IngCode
WHERE pv.SkuCode = bom.SkuCode;

-- Tùy chọn thêm / bớt Topping
INSERT INTO Catalog.Toppings (ToppingCode, ToppingName, IngredientId, QuantityGram, ExtraPrice, IsActive)
SELECT t.Code, t.Name, ing.IngredientId, t.Gram, t.Price, 1
FROM Catalog.Ingredients ing
CROSS APPLY (
    SELECT 'TOP_EXTRA_CHEESE',    N'Phô mai Mozzarella', 'ING_CHEESE',    50.000, 25000 UNION ALL
    SELECT 'TOP_EXTRA_PINEAPPLE', N'Thơm (Dứa)',         'ING_PINEAPPLE', 40.000, 15000 UNION ALL
    SELECT 'TOP_EXTRA_SHRIMP',    N'Tôm sú',             'ING_SHRIMP',    50.000, 35000 UNION ALL
    SELECT 'TOP_EXTRA_SAUSAGE',   N'Xúc xích Pepperoni', 'ING_SAUSAGE',   40.000, 25000
) t(Code, Name, IngCode, Gram, Price)
WHERE ing.IngredientCode = t.IngCode;

/* =========================================================================
   4. KHUYẾN MÃI & ĐƠN HÀNG MẪU ĐỂ TEST BẾP / GIAO HÀNG (SALES)
   ========================================================================= */

INSERT INTO Sales.Promotions (PromoCode, PromoName, DiscountType, DiscountValue, MinOrderAmount, RequireLoyalCustomer, StartDate, EndDate, IsActive)
VALUES
('LOYAL15',   N'Giảm 15% cho Khách thân thiết (> 3 đơn)', 'PERCENT',      15.00, 150000, 1, DATEADD(DAY, -30, SYSDATETIME()), DATEADD(DAY, 30, SYSDATETIME()), 1),
('WELCOME30K',N'Giảm 30.000đ cho đơn từ 200.000đ',       'FIXED_AMOUNT', 30000, 200000, 0, DATEADD(DAY, -30, SYSDATETIME()), DATEADD(DAY, 30, SYSDATETIME()), 1);

DECLARE @PoEmp INT      = (SELECT EmployeeId FROM Auth.Employees WHERE EmployeeCode = '40001');
DECLARE @GuestCust INT  = (SELECT CustomerId FROM Auth.Customers WHERE PhoneNumber = '0000000000');
DECLARE @LoyalCust INT  = (SELECT CustomerId FROM Auth.Customers WHERE PhoneNumber = '0988888888');
DECLARE @VarHawaii9 INT = (SELECT VariantId FROM Catalog.ProductVariants WHERE SkuCode = 'PZ_HAWAII_9_STD_NONE');
DECLARE @VarSeafood9 INT= (SELECT VariantId FROM Catalog.ProductVariants WHERE SkuCode = 'PZ_SEAFOOD_9_THIN_NONE');
DECLARE @VarWings INT   = (SELECT VariantId FROM Catalog.ProductVariants WHERE SkuCode = 'SIDE_WINGS_4PCS');
DECLARE @VarCoke INT    = (SELECT VariantId FROM Catalog.ProductVariants WHERE SkuCode = 'DRK_COKE_330ML');
DECLARE @TopCheese INT  = (SELECT ToppingId FROM Catalog.Toppings WHERE ToppingCode = 'TOP_EXTRA_CHEESE');
DECLARE @TopPine INT    = (SELECT ToppingId FROM Catalog.Toppings WHERE ToppingCode = 'TOP_EXTRA_PINEAPPLE');

-- Đơn 1: Ăn tại chỗ (DINE_IN), có món chờ làm + nước uống (nước uống NOT_APPLICABLE, không hiện bếp)
INSERT INTO Sales.Orders (OrderCode, StoreId, CustomerId, OrderType, DeliveryAddress, ScheduledTime, OrderNote, SubTotal, DiscountAmount, TotalAmount, OrderStatus, CreatedByEmployeeId)
VALUES ('ORD-TEST-0001', @Store1, @GuestCust, 'DINE_IN', NULL, NULL, N'Bàn số 04', 199000, 0, 199000, 'SENT_TO_KITCHEN', @PoEmp);

DECLARE @Ord1 INT = SCOPE_IDENTITY();
INSERT INTO Sales.OrderDetails (OrderId, VariantId, Quantity, UnitPrice, ToppingTotalPrice, ItemNote, KitchenStatus)
VALUES
(@Ord1, @VarHawaii9, 1, 179000, 0, N'Cắt 6 miếng', 'WAITING'),
(@Ord1, @VarCoke,    1, 20000,  0, NULL,           'NOT_APPLICABLE');

-- Đơn 2: Giao hàng (DELIVERY), đã sẵn sàng để BO nhận giao (READY)
INSERT INTO Sales.Orders (OrderCode, StoreId, CustomerId, OrderType, DeliveryAddress, ScheduledTime, OrderNote, SubTotal, DiscountAmount, TotalAmount, OrderStatus, CreatedByEmployeeId)
VALUES ('ORD-TEST-0002', @Store1, @LoyalCust, 'DELIVERY', N'78 Nguyễn Huệ, Q.1, TP.HCM', NULL, N'Gọi trước khi tới', 234000, 35100, 198900, 'READY', @PoEmp);

DECLARE @Ord2 INT = SCOPE_IDENTITY();
DECLARE @Ord2Det INT;
INSERT INTO Sales.OrderDetails (OrderId, VariantId, Quantity, UnitPrice, ToppingTotalPrice, ItemNote, KitchenStatus, OvenStartTime, CompletedTime)
VALUES (@Ord2, @VarHawaii9, 1, 179000, 25000, N'Thêm phô mai', 'DONE', DATEADD(MINUTE, -10, SYSDATETIME()), DATEADD(MINUTE, -7, SYSDATETIME()));
SET @Ord2Det = SCOPE_IDENTITY();

INSERT INTO Sales.OrderDetailToppings (OrderDetailId, ToppingId, ActionType, AppliedPrice)
VALUES (@Ord2Det, @TopCheese, 'ADD', 25000);

-- Đơn 3: Hẹn giờ lấy (CARRY_OUT) sau 2 tiếng (chưa tới mốc -30 phút nên chưa hiện trên bếp KDS)
INSERT INTO Sales.Orders (OrderCode, StoreId, CustomerId, OrderType, DeliveryAddress, ScheduledTime, OrderNote, SubTotal, DiscountAmount, TotalAmount, OrderStatus, CreatedByEmployeeId)
VALUES ('ORD-TEST-0003', @Store1, @LoyalCust, 'CARRY_OUT', NULL, DATEADD(HOUR, 2, SYSDATETIME()), N'Khách hẹn lấy buổi tối', 89000, 0, 89000, 'SENT_TO_KITCHEN', @PoEmp);

INSERT INTO Sales.OrderDetails (OrderId, VariantId, Quantity, UnitPrice, ToppingTotalPrice, ItemNote, KitchenStatus)
VALUES (@Ord2 + 1, @VarWings, 1, 89000, 0, NULL, 'WAITING');

-- Đơn 4: Hẹn giờ sắp tới (còn 20 phút nữa tới giờ hẹn -> nằm trong cửa sổ -30 phút nên sẽ hiện trên bếp KDS)
INSERT INTO Sales.Orders (OrderCode, StoreId, CustomerId, OrderType, DeliveryAddress, ScheduledTime, OrderNote, SubTotal, DiscountAmount, TotalAmount, OrderStatus, CreatedByEmployeeId)
VALUES ('ORD-TEST-0004', @Store1, @GuestCust, 'CARRY_OUT', NULL, DATEADD(MINUTE, 20, SYSDATETIME()), N'Đơn hẹn giờ sắp tới', 209000, 0, 209000, 'SENT_TO_KITCHEN', @PoEmp);

DECLARE @Ord4 INT = SCOPE_IDENTITY();
DECLARE @Ord4Det INT;
INSERT INTO Sales.OrderDetails (OrderId, VariantId, Quantity, UnitPrice, ToppingTotalPrice, ItemNote, KitchenStatus)
VALUES (@Ord4, @VarSeafood9, 1, 209000, 0, N'Bỏ thơm nếu có', 'WAITING');
SET @Ord4Det = SCOPE_IDENTITY();

INSERT INTO Sales.OrderDetailToppings (OrderDetailId, ToppingId, ActionType, AppliedPrice)
VALUES (@Ord4Det, @TopPine, 'REMOVE', 0);

/* =========================================================================
   5. NHẬP KHO & HỦY BÁNH MẪU (INVENTORY)
   ========================================================================= */

DECLARE @AsstEmp INT = (SELECT EmployeeId FROM Auth.Employees WHERE EmployeeCode = '20001');
DECLARE @IngDough9 INT = (SELECT IngredientId FROM Catalog.Ingredients WHERE IngredientCode = 'ING_DOUGH_09');
DECLARE @IngCheese INT = (SELECT IngredientId FROM Catalog.Ingredients WHERE IngredientCode = 'ING_CHEESE');

INSERT INTO Inventory.StockReceipts (ReceiptCode, StoreId, SupplierName, Note, CreatedByEmployeeId)
VALUES ('RCP-TEST-0001', @Store1, N'Kho Trung Tâm Domino''s', N'Nhập bổ sung bột 9 inch & phô mai đầu ca', @AsstEmp);

DECLARE @RecId INT = SCOPE_IDENTITY();
INSERT INTO Inventory.StockReceiptDetails (ReceiptId, IngredientId, QuantityReceived, UnitCost)
VALUES
(@RecId, @IngDough9, 20.000,   18000),
(@RecId, @IngCheese, 3000.000, 220);

INSERT INTO Inventory.WasteLogs (WasteCode, StoreId, VariantId, IngredientId, Quantity, Reason, ReportedByEmployeeId)
VALUES ('WST-TEST-0001', @Store1, @VarHawaii9, NULL, 1.000, N'Bánh bị cháy viền khi nướng', @AsstEmp);
GO