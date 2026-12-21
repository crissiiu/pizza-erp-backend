SET XACT_ABORT ON;
BEGIN TRAN;
CREATE TABLE Catalog.Categories (
 CategoryId int IDENTITY PRIMARY KEY, ParentCategoryId int NULL REFERENCES Catalog.Categories(CategoryId),
 CategoryCode varchar(30) NOT NULL UNIQUE, CategoryName nvarchar(150) NOT NULL, SortOrder int NOT NULL DEFAULT 0,
 IsActive bit NOT NULL DEFAULT 1, IsDeleted bit NOT NULL DEFAULT 0,
 CreatedAt datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), UpdatedAt datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
 DeletedAt datetime2(7) NULL, RowVersion rowversion,
 CONSTRAINT CK_Category_Parent CHECK (ParentCategoryId <> CategoryId)
);
INSERT Catalog.Categories(CategoryCode,CategoryName) VALUES ('PIZZA',N'Pizza'),('SIDE',N'Món ăn kèm'),('DRINK',N'Thức uống');
ALTER TABLE Catalog.Products ADD CategoryId int NULL, IsDeleted bit NOT NULL DEFAULT 0,
 CreatedAt datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), UpdatedAt datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), DeletedAt datetime2(7) NULL, RowVersion rowversion;
UPDATE product SET CategoryId=category.CategoryId FROM Catalog.Products product JOIN Catalog.Categories category ON category.CategoryCode=product.Category;
ALTER TABLE Catalog.Products ALTER COLUMN CategoryId int NOT NULL;
ALTER TABLE Catalog.Products ADD CONSTRAINT FK_Products_Categories FOREIGN KEY(CategoryId) REFERENCES Catalog.Categories(CategoryId);
ALTER TABLE Catalog.Products DROP CONSTRAINT CK_Products_Category;
ALTER TABLE Catalog.ProductVariants ADD IsDeleted bit NOT NULL DEFAULT 0,
 CreatedAt datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), UpdatedAt datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), DeletedAt datetime2(7) NULL;
ALTER TABLE Catalog.ProductRecipes ADD IsDeleted bit NOT NULL DEFAULT 0,
 CreatedAt datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), UpdatedAt datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(), DeletedAt datetime2(7) NULL;
CREATE INDEX IX_Categories_Parent ON Catalog.Categories(ParentCategoryId,IsDeleted,SortOrder,CategoryId);
CREATE INDEX IX_Products_CategoryId ON Catalog.Products(CategoryId,IsDeleted,IsActive,ProductName,ProductId);
COMMIT;
GO
CREATE OR ALTER PROCEDURE Catalog.GetManagementDocument @Resource varchar(20), @Id int AS
BEGIN
 SET NOCOUNT ON;
 IF @Resource='categories'
  SELECT (SELECT category.CategoryId categoryId,category.ParentCategoryId parentCategoryId,category.CategoryCode categoryCode,
   category.CategoryName categoryName,category.SortOrder sortOrder,category.IsActive isActive,
   CONVERT(varchar(33),category.CreatedAt,126)+'Z' createdAt,CONVERT(varchar(33),category.UpdatedAt,126)+'Z' updatedAt
   FOR JSON PATH,WITHOUT_ARRAY_WRAPPER,INCLUDE_NULL_VALUES),category.RowVersion
  FROM Catalog.Categories category WHERE CategoryId=@Id AND IsDeleted=0;
 ELSE
  SELECT (SELECT product.ProductId productId,product.ProductCode productCode,product.ProductName productName,product.CategoryId categoryId,
   product.Description description,product.MainImageUrl mainImageUrl,product.IsKitchenItem isKitchenItem,product.IsActive isActive,
   CONVERT(varchar(33),product.CreatedAt,126)+'Z' createdAt,CONVERT(varchar(33),product.UpdatedAt,126)+'Z' updatedAt,
   JSON_QUERY((SELECT variant.VariantId variantId,variant.SkuCode skuCode,variant.SizeName sizeName,variant.CrustName crustName,
    variant.RimName rimName,variant.UnitPrice unitPrice,variant.IsActive isActive,
    JSON_QUERY((SELECT recipe.IngredientId ingredientId,ingredient.IngredientName ingredientName,ingredient.UnitOfMeasure unitOfMeasure,
      recipe.QuantityRequired quantityRequired FROM Catalog.ProductRecipes recipe JOIN Catalog.Ingredients ingredient ON ingredient.IngredientId=recipe.IngredientId
      WHERE recipe.VariantId=variant.VariantId AND recipe.IsDeleted=0 FOR JSON PATH)) ingredients
    FROM Catalog.ProductVariants variant WHERE variant.ProductId=product.ProductId AND variant.IsDeleted=0 FOR JSON PATH,INCLUDE_NULL_VALUES)) variants
   FOR JSON PATH,WITHOUT_ARRAY_WRAPPER,INCLUDE_NULL_VALUES),product.RowVersion
  FROM Catalog.Products product WHERE ProductId=@Id AND IsDeleted=0;
END;
GO
CREATE OR ALTER PROCEDURE Catalog.SaveCategory @Id int=NULL,@Payload nvarchar(max)=NULL,@Version binary(8)=NULL,@Delete bit=0 AS
BEGIN
 SET NOCOUNT ON; SET XACT_ABORT ON;
 BEGIN TRY
  BEGIN TRAN;
  DECLARE @LockResult int,@Now datetime2(7)=SYSUTCDATETIME();
  EXEC @LockResult=sys.sp_getapplock @Resource='Catalog.Tree',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
  IF @LockResult<0 THROW 50109,'Category tree is busy.',1;
  IF @Id IS NOT NULL
  BEGIN
   IF NOT EXISTS(SELECT 1 FROM Catalog.Categories WITH(UPDLOCK,HOLDLOCK) WHERE CategoryId=@Id) THROW 50104,'Category not found.',1;
   IF EXISTS(SELECT 1 FROM Catalog.Categories WHERE CategoryId=@Id AND IsDeleted=1)
   BEGIN
    IF @Delete=1 BEGIN COMMIT; SELECT @Id; RETURN; END;
    THROW 50104,'Category not found.',1;
   END;
   IF NOT EXISTS(SELECT 1 FROM Catalog.Categories WHERE CategoryId=@Id AND RowVersion=@Version) THROW 50112,'Stale category version.',1;
  END;
  IF @Delete=1
  BEGIN
   IF EXISTS(SELECT 1 FROM Catalog.Categories WHERE ParentCategoryId=@Id AND IsDeleted=0) OR
      EXISTS(SELECT 1 FROM Catalog.Products WHERE CategoryId=@Id AND IsDeleted=0) THROW 50109,'Category is not empty.',1;
   UPDATE Catalog.Categories SET IsDeleted=1,IsActive=0,DeletedAt=@Now,UpdatedAt=@Now WHERE CategoryId=@Id;
  END
  ELSE
  BEGIN
   DECLARE @Parent int=TRY_CONVERT(int,JSON_VALUE(@Payload,'$.ParentCategoryId')),
    @Code varchar(30)=JSON_VALUE(@Payload,'$.CategoryCode'),@Name nvarchar(150)=JSON_VALUE(@Payload,'$.CategoryName'),
    @Active bit=CASE JSON_VALUE(@Payload,'$.IsActive') WHEN 'true' THEN 1 ELSE 0 END,@Sort int=TRY_CONVERT(int,JSON_VALUE(@Payload,'$.SortOrder'));
   IF @Parent=@Id THROW 50109,'Category cannot parent itself.',1;
   IF @Parent IS NOT NULL AND NOT EXISTS(SELECT 1 FROM Catalog.Categories WHERE CategoryId=@Parent AND IsDeleted=0 AND IsActive=1) THROW 50109,'Invalid parent.',1;
   DECLARE @Ancestors TABLE(CategoryId int,Depth int);
   ;WITH ancestors AS (SELECT CategoryId,ParentCategoryId,1 Depth FROM Catalog.Categories WHERE CategoryId=@Parent
    UNION ALL SELECT category.CategoryId,category.ParentCategoryId,ancestors.Depth+1 FROM Catalog.Categories category JOIN ancestors ON category.CategoryId=ancestors.ParentCategoryId)
   INSERT @Ancestors SELECT CategoryId,Depth FROM ancestors OPTION(MAXRECURSION 100);
   IF EXISTS(SELECT 1 FROM @Ancestors WHERE CategoryId=@Id) THROW 50109,'Category cycle.',1;
   DECLARE @Height int=1;
   ;WITH descendants AS (SELECT CategoryId,1 Depth FROM Catalog.Categories WHERE CategoryId=@Id AND IsDeleted=0
    UNION ALL SELECT category.CategoryId,descendants.Depth+1 FROM Catalog.Categories category JOIN descendants ON category.ParentCategoryId=descendants.CategoryId WHERE category.IsDeleted=0)
   SELECT @Height=COALESCE(MAX(Depth),1) FROM descendants OPTION(MAXRECURSION 100);
   IF COALESCE((SELECT MAX(Depth) FROM @Ancestors),0)+@Height>20 THROW 50109,'Category depth exceeds 20.',1;
   IF @Active=0 AND (EXISTS(SELECT 1 FROM Catalog.Categories WHERE ParentCategoryId=@Id AND IsDeleted=0 AND IsActive=1) OR
    EXISTS(SELECT 1 FROM Catalog.Products WHERE CategoryId=@Id AND IsDeleted=0 AND IsActive=1)) THROW 50109,'Category has active children or products.',1;
   IF @Id IS NULL
   BEGIN
    INSERT Catalog.Categories(ParentCategoryId,CategoryCode,CategoryName,SortOrder,IsActive,CreatedAt,UpdatedAt) VALUES(@Parent,@Code,@Name,@Sort,@Active,@Now,@Now);
    SET @Id=SCOPE_IDENTITY();
   END
   ELSE UPDATE Catalog.Categories SET ParentCategoryId=@Parent,CategoryCode=@Code,CategoryName=@Name,SortOrder=@Sort,IsActive=@Active,UpdatedAt=@Now WHERE CategoryId=@Id;
   ;WITH roots AS (SELECT CategoryId,CategoryCode RootCode FROM Catalog.Categories WHERE ParentCategoryId IS NULL
     UNION ALL SELECT category.CategoryId,roots.RootCode FROM Catalog.Categories category JOIN roots ON category.ParentCategoryId=roots.CategoryId)
   UPDATE product SET Category=roots.RootCode,UpdatedAt=@Now FROM Catalog.Products product JOIN roots ON roots.CategoryId=product.CategoryId
   WHERE product.Category<>roots.RootCode OPTION(MAXRECURSION 100);
  END;
  COMMIT; SELECT @Id;
 END TRY
 BEGIN CATCH
  IF @@TRANCOUNT>0 ROLLBACK;
  THROW;
 END CATCH;
END;
GO
CREATE OR ALTER PROCEDURE Catalog.SaveProduct @Id int=NULL,@Payload nvarchar(max)=NULL,@Version binary(8)=NULL,@Delete bit=0 AS
BEGIN
 SET NOCOUNT ON; SET XACT_ABORT ON;
 BEGIN TRY
  BEGIN TRAN;
  DECLARE @Now datetime2(7)=SYSUTCDATETIME(),@LockResult int;
  EXEC @LockResult=sys.sp_getapplock @Resource='Catalog.Tree',@LockMode='Shared',@LockOwner='Transaction',@LockTimeout=10000;
  IF @LockResult<0 THROW 50109,'Category tree is busy.',1;
  IF @Id IS NOT NULL
  BEGIN
   IF NOT EXISTS(SELECT 1 FROM Catalog.Products WITH(UPDLOCK,HOLDLOCK) WHERE ProductId=@Id) THROW 50104,'Product not found.',1;
   IF EXISTS(SELECT 1 FROM Catalog.Products WHERE ProductId=@Id AND IsDeleted=1)
   BEGIN
    IF @Delete=1 BEGIN COMMIT; SELECT @Id; RETURN; END;
    THROW 50104,'Product not found.',1;
   END;
   IF NOT EXISTS(SELECT 1 FROM Catalog.Products WHERE ProductId=@Id AND RowVersion=@Version) THROW 50112,'Stale product version.',1;
  END;
  IF @Delete=1
  BEGIN
   UPDATE recipe SET IsDeleted=1,DeletedAt=@Now,UpdatedAt=@Now FROM Catalog.ProductRecipes recipe JOIN Catalog.ProductVariants variant ON variant.VariantId=recipe.VariantId WHERE variant.ProductId=@Id AND recipe.IsDeleted=0;
   UPDATE Catalog.ProductVariants SET IsDeleted=1,IsActive=0,DeletedAt=@Now,UpdatedAt=@Now WHERE ProductId=@Id AND IsDeleted=0;
   UPDATE Catalog.Products SET IsDeleted=1,IsActive=0,DeletedAt=@Now,UpdatedAt=@Now WHERE ProductId=@Id;
   COMMIT; SELECT @Id; RETURN;
  END;
  DECLARE @CategoryId int=TRY_CONVERT(int,JSON_VALUE(@Payload,'$.CategoryId')),@RootCode varchar(30);
  IF NOT EXISTS(SELECT 1 FROM Catalog.Categories WHERE CategoryId=@CategoryId AND IsActive=1 AND IsDeleted=0) THROW 50109,'Invalid category.',1;
  ;WITH ancestors AS (SELECT CategoryId,ParentCategoryId,CategoryCode FROM Catalog.Categories WHERE CategoryId=@CategoryId
   UNION ALL SELECT category.CategoryId,category.ParentCategoryId,category.CategoryCode FROM Catalog.Categories category JOIN ancestors ON category.CategoryId=ancestors.ParentCategoryId)
  SELECT @RootCode=CategoryCode FROM ancestors WHERE ParentCategoryId IS NULL;
  DECLARE @Variants TABLE(ClientKey int PRIMARY KEY,VariantId int NULL,SkuCode varchar(40),SizeName nvarchar(30),CrustName nvarchar(50),RimName nvarchar(50),UnitPrice decimal(18,2),IsActive bit,Ingredients nvarchar(max));
  INSERT @Variants SELECT CONVERT(int,source.[key]),variant.* FROM OPENJSON(@Payload,'$.Variants') source CROSS APPLY OPENJSON(source.value) WITH(
   VariantId int,SkuCode varchar(40),SizeName nvarchar(30),CrustName nvarchar(50),RimName nvarchar(50),UnitPrice decimal(18,2),IsActive bit,Ingredients nvarchar(max) AS JSON) variant;
  DECLARE @Recipes TABLE(ClientKey int,IngredientId int,QuantityRequired decimal(18,3),PRIMARY KEY(ClientKey,IngredientId));
  INSERT @Recipes SELECT variant.ClientKey,recipe.IngredientId,recipe.QuantityRequired FROM @Variants variant CROSS APPLY OPENJSON(variant.Ingredients) WITH(IngredientId int,QuantityRequired decimal(18,3)) recipe;
  IF NOT EXISTS(SELECT 1 FROM @Variants WHERE IsActive=1) OR EXISTS(SELECT 1 FROM @Variants input WHERE UnitPrice<0 OR (IsActive=1 AND NOT EXISTS(SELECT 1 FROM @Recipes WHERE ClientKey=input.ClientKey))) THROW 50100,'Invalid variants.',1;
  IF EXISTS(SELECT 1 FROM @Variants input LEFT JOIN Catalog.ProductVariants existing ON existing.VariantId=input.VariantId WHERE input.VariantId IS NOT NULL AND (existing.VariantId IS NULL OR existing.ProductId<>COALESCE(@Id,-1) OR existing.IsDeleted=1)) THROW 50100,'Invalid variant ownership.',1;
  IF EXISTS(SELECT 1 FROM @Recipes recipe LEFT JOIN Catalog.Ingredients ingredient WITH(HOLDLOCK) ON ingredient.IngredientId=recipe.IngredientId WHERE ingredient.IngredientId IS NULL OR ingredient.IsActive=0 OR recipe.QuantityRequired<=0) THROW 50100,'Invalid ingredient.',1;
  DECLARE @Code varchar(30)=JSON_VALUE(@Payload,'$.ProductCode'),@Name nvarchar(150)=JSON_VALUE(@Payload,'$.ProductName'),@Description nvarchar(500)=JSON_VALUE(@Payload,'$.Description'),@Image varchar(500)=JSON_VALUE(@Payload,'$.MainImageUrl'),@Kitchen bit=CASE JSON_VALUE(@Payload,'$.IsKitchenItem') WHEN 'true' THEN 1 ELSE 0 END,@Active bit=CASE JSON_VALUE(@Payload,'$.IsActive') WHEN 'true' THEN 1 ELSE 0 END;
  IF @Id IS NULL
  BEGIN
   INSERT Catalog.Products(ProductCode,ProductName,Category,CategoryId,Description,MainImageUrl,IsKitchenItem,IsActive,CreatedAt,UpdatedAt) VALUES(@Code,@Name,@RootCode,@CategoryId,@Description,@Image,@Kitchen,@Active,@Now,@Now);
   SET @Id=SCOPE_IDENTITY();
  END
  ELSE UPDATE Catalog.Products SET ProductCode=@Code,ProductName=@Name,Category=@RootCode,CategoryId=@CategoryId,Description=@Description,MainImageUrl=@Image,IsKitchenItem=@Kitchen,IsActive=@Active,UpdatedAt=@Now WHERE ProductId=@Id;
  UPDATE Catalog.ProductVariants SET IsDeleted=1,IsActive=0,DeletedAt=@Now,UpdatedAt=@Now WHERE ProductId=@Id AND IsDeleted=0 AND VariantId NOT IN(SELECT VariantId FROM @Variants WHERE VariantId IS NOT NULL);
  DECLARE @ClientKey int,@VariantId int;
  DECLARE variant_cursor CURSOR LOCAL FAST_FORWARD FOR SELECT ClientKey,VariantId FROM @Variants;
  OPEN variant_cursor; FETCH NEXT FROM variant_cursor INTO @ClientKey,@VariantId;
  WHILE @@FETCH_STATUS=0
  BEGIN
   IF @VariantId IS NULL
   BEGIN
    INSERT Catalog.ProductVariants(ProductId,SkuCode,SizeName,CrustName,RimName,UnitPrice,IsActive,CreatedAt,UpdatedAt)
    SELECT @Id,SkuCode,SizeName,CrustName,RimName,UnitPrice,IsActive,@Now,@Now FROM @Variants WHERE ClientKey=@ClientKey;
    SET @VariantId=SCOPE_IDENTITY();
    UPDATE @Variants SET VariantId=@VariantId WHERE ClientKey=@ClientKey;
   END
   ELSE UPDATE target SET SkuCode=source.SkuCode,SizeName=source.SizeName,CrustName=source.CrustName,RimName=source.RimName,UnitPrice=source.UnitPrice,IsActive=source.IsActive,UpdatedAt=@Now FROM Catalog.ProductVariants target JOIN @Variants source ON source.VariantId=target.VariantId WHERE source.ClientKey=@ClientKey;
   UPDATE target SET QuantityRequired=source.QuantityRequired,IsDeleted=0,DeletedAt=NULL,UpdatedAt=@Now FROM Catalog.ProductRecipes target JOIN @Recipes source ON source.IngredientId=target.IngredientId AND source.ClientKey=@ClientKey WHERE target.VariantId=@VariantId;
   INSERT Catalog.ProductRecipes(VariantId,IngredientId,QuantityRequired,CreatedAt,UpdatedAt)
   SELECT @VariantId,source.IngredientId,source.QuantityRequired,@Now,@Now FROM @Recipes source WHERE source.ClientKey=@ClientKey AND NOT EXISTS(SELECT 1 FROM Catalog.ProductRecipes WHERE VariantId=@VariantId AND IngredientId=source.IngredientId);
   FETCH NEXT FROM variant_cursor INTO @ClientKey,@VariantId;
  END;
  CLOSE variant_cursor; DEALLOCATE variant_cursor;
  UPDATE recipe SET IsDeleted=1,DeletedAt=@Now,UpdatedAt=@Now FROM Catalog.ProductRecipes recipe JOIN Catalog.ProductVariants variant ON variant.VariantId=recipe.VariantId
  WHERE variant.ProductId=@Id AND recipe.IsDeleted=0 AND NOT EXISTS(SELECT 1 FROM @Variants input JOIN @Recipes desired ON desired.ClientKey=input.ClientKey WHERE input.VariantId=recipe.VariantId AND desired.IngredientId=recipe.IngredientId);
  COMMIT; SELECT @Id;
 END TRY
 BEGIN CATCH
  IF @@TRANCOUNT>0 ROLLBACK;
  THROW;
 END CATCH;
END;
GO
