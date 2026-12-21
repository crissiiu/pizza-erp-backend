SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO
-- =============================================
-- Author:		Sieu Nguyen Thanh
-- Create date: 01/12/2026
-- Description:	
-- =============================================
CREATE OR ALTER PROCEDURE Catalog.GetProductsCursor
	@Category VARCHAR(20) = NULL,
    @CursorProductName NVARCHAR(255) = NULL,
    @CursorProductId INT = NULL,
    @Limit INT = 10,
    @CategoryId INT = NULL,
    @IncludeDescendants BIT = 0
AS
BEGIN
	SET NOCOUNT ON;
    DECLARE @Categories TABLE(CategoryId int PRIMARY KEY);
    ;WITH branch AS (
      SELECT CategoryId FROM Catalog.Categories WHERE CategoryId=@CategoryId AND IsDeleted=0
      UNION ALL SELECT category.CategoryId FROM Catalog.Categories category JOIN branch ON category.ParentCategoryId=branch.CategoryId
      WHERE @IncludeDescendants=1 AND category.IsDeleted=0
    ) INSERT @Categories SELECT CategoryId FROM branch OPTION(MAXRECURSION 20);
	-- 1. Validate tham so
    IF @Limit < 1 OR @Limit > 100
    BEGIN
        THROW 50003, 'Limit phải nằm trong khoảng từ 1 đến 100', 1;
    END;

    -- 2. Kiem tra Cursor
    IF
    (
        @CursorProductName IS NULL
        AND @CursorProductId IS NOT NULL
    )
    OR
    (
        @CursorProductName IS NOT NULL
        AND @CursorProductId IS NULL
    )
    BEGIN
        THROW 50004, 'Invalid cursor parameters.', 1;
    END;

    -- 3. Lay them 1 san pham de kiem tra HasMore
    DECLARE @LimitPlusOne INT = @Limit + 1;

    -- 4. Lay danh sach san pham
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
              AND pv.IsActive = 1 AND pv.IsDeleted = 0
        ) AS StartingPrice
    FROM Catalog.Products AS p
    WHERE p.IsActive = 1 AND p.IsDeleted = 0 AND (@CategoryId IS NULL OR p.CategoryId IN(SELECT CategoryId FROM @Categories))

      -- Loc theo Category
      AND
      (
          @Category IS NULL
          OR p.Category = @Category
      )

      -- Dieu kien Cursor
      AND
      (
          @CursorProductName IS NULL

          OR p.ProductName > @CursorProductName

          OR
          (
              p.ProductName = @CursorProductName
              AND p.ProductId > @CursorProductId
          )
      )

    ORDER BY
        p.ProductName,
        p.ProductId

    OFFSET 0 ROWS
    FETCH NEXT @LimitPlusOne ROWS ONLY;
END
GO
