
/*
Nhân viên tạo
	nhiều bánh
	nhiều món ăn kem
	nhiều topping, thêm/bớt topping 
	
	kiểm tra xác thực nhân viên
	tính tiền khuyến mãi được sử dụng nhiều đơn

*/

-- Danh sách món trong đơn hàng
if TYPE_ID(N'Sales.OrderByItemInputType') IS NOT NULL
 DROP TYPE Sales.OrderByItemInputType;
GO

CREATE TYPE Sales.OrderByItemInputType as TABLE (
	TempId INT NOT null, -- Mã tạm thời
	VariantId INT not NULL, --Mã Biến thể Xl L S
	Quantity INT NOT null CHECK (Quantity > 0),
	ItemNote NVarchar(255)
)
go

-- Danh sách topping khách yêu cầu thêm hoặc bỏ bớt
IF TYPE_ID(N'Sales.OrderItemToppingInputType') is not NULL
	DROP TYPE Sales.OrderItemToppingInputType
GO

CREATE TYPE Sales.OrderItemToppingInputType as TABLE (
	TempId INT NOT null, -- Mã tạm thời
	ToppingId INT not null,
	ActionType varchar(10) NOT null -- 'add' or 'remove'
)
GO

-- Danh sách id đơn hàng khi nhân viên nhận giao hàng
IF TYPE_ID(N'Sales.OrderIdListType') is not NULL	
	drop TYPE Sales.OrderIdListType
GO
CREATE type Sales.OrderIdListType AS TABLE (
	OrderId INT not NULL primary KEY -- dùng primary để chống lặp đơn hanfg
)
GO


-- Danh sách nguyên vật liệu kiểm tra cuối ngày
IF TYPE_ID(N'Inventory.StockCountInputType') is not NULL
	DROP TYPE Inventory.StockCountInputType
GO
create TYPE Inventory.StockCountInputType as table(
	IngredientId INT not null,
	ActualCountedQty DECIMAL(18,3) not null CHECK (ActualCountedQty >= 0)
)
go
--==================
-- func Reuse
--==================

--Check mã nhân viên, mật khẩu + Check trạng thái hoạt động
-- Return mã nhân viên || null 
CREATE OR alter FUNCTION Auth.fn_VerifyEmployeePin(
	@StoreId INT,
	@EmployeeCode char(5),
	@PinCode varchar(255)
)
RETURNS int
as 
BEGIN
	DECLARE @EmpId int;
	SELECT @EmpId = e.EmployeeId
	FROM Auth.Employees e 
	WHERE e.StoreId = @StoreId
		AND e.EmployeeCode = @EmployeeCode
		AND e.PinHash = @PinCode
		AND e.IsActive = 1
	RETURN @EmpId
END
GO

-- Tính tiền giảm giá: mã khuyến mãi  & trạng thái khách hàng thân thiết
CREATE OR alter FUNCTION Sales.fn_CalculateDiscount(
	@PromoCode varchar(30),
	@SubTotal Decimal(18,2),
	@IsLoyalCustomer BIT,
    @CurrentTime     DATETIME2
)
RETURNS	DECIMAL(18,2)
AS
BEGIN
	IF @PromoCode is NULL OR LTRIM(RTRIM(@PromoCode)) = ''
		RETURN 0

	DECLARE @DiscountType varchar(20)
	DECLARE @DiscountValue decimal(18, 2)
	DECLARE @MinOrderAmount decimal(18, 2)
	DECLARE @RequireLoyalCustomer bit
	DECLARE @DiscountAmount DECIMAL(18,2) = 0
	
	SELECT TOP 1 
		@DiscountType = p.DiscountType,
		@DiscountValue = p.DiscountValue,
		@MinOrderAmount  = p.MinOrderAmount,
		@RequireLoyalCustomer = p.RequireLoyalCustomer
	from Sales.Promotions p
	WHERE p.PromoCode = @PromoCode
		AND p.IsActive = 1
		AND @CurrentTime BETWEEN p.StartDate AND p.EndDate;

	-- Chưa tìm thấy mã hoặc chưa đạt khoảng giá trị mong muôn
	IF @DiscountType is NULL OR @SubTotal < @MinOrderAmount
		RETURN 0

	-- Giảm giá chỉ dành cho khách hàng thân thiết
	IF @RequireLoyalCustomer = 1 AND ISNULL(@IsLoyalCustomer, 0) = 0
		RETURN 0

	IF @DiscountType = 'PERCENT'
		SET @DiscountAmount = ROUND(@SubTotal*(@DiscountValue / 100.0),0) -- Vi du 100d => 100(30/100) = 30
	ELSE IF @DiscountType = 'FIXED_AMOUNT'
		SET @DiscountAmount= @DiscountValue

	IF @DiscountAmount > @SubTotal
		SET @DiscountAmount = @SubTotal

	RETURN @DiscountAmount	
END
GO