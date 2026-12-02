USE [PizzaERP_DB]
GO
/****** Object:  StoredProcedure [Catalog].[GetProductsOffset]    Script Date: 12/1/2026 3:18:45 PM ******/
SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO
-- =============================================
-- Author:		Sieu Nguyen Thanh
-- Create date: 01/12/2026
-- Description:	
-- =============================================
ALTER PROCEDURE [Catalog].[GetProductsOffset]
(
	@Category VARCHAR(20) = null,
	@Page INT = 1,
	@PageSize INT = 10
)
AS
BEGIN
	SET NOCOUNT ON;

	IF(@Page < 1)
	BEGIN
		THROW 50001, 'Page phải lớn hơn hoặc bằng 1', 1;
	END

	IF @PageSize < 1 OR @PageSize > 20
    BEGIN
        THROW 50002, 'PageSize trong khoảng 1 đến 20', 1;
    END;

	-- 2. Tinh OFFSET
    DECLARE @Offset INT = (@Page - 1) * @PageSize;

    -- 3. Tra ve tong so san pham
    SELECT
        COUNT_BIG(1) AS TotalCount
    FROM Catalog.Products AS p
    WHERE p.IsActive = 1
      AND (@Category IS NULL OR p.Category = @Category);

    -- 4. Tra ve danh sach san pham cua trang hien tai
    SELECT
        p.ProductId,
        p.ProductCode,
        p.ProductName,
        p.Category,
        p.Description,
        p.MainImageUrl,
        p.IsKitchenItem,
        p.IsActive,
        (
            SELECT MIN(pv.UnitPrice)
            FROM Catalog.ProductVariants AS pv
            WHERE pv.ProductId = p.ProductId
              AND pv.IsActive = 1
        ) AS StartingPrice
    FROM Catalog.Products AS p
    WHERE p.IsActive = 1
      AND (@Category IS NULL OR p.Category = @Category)
    ORDER BY
        p.ProductName,
        p.ProductId
    OFFSET @Offset ROWS
    FETCH NEXT @PageSize ROWS ONLY;
END
