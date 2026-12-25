-- New, EMPTY Catalog database only. Never run against the legacy business database.
SET XACT_ABORT ON;
IF EXISTS(SELECT 1 FROM sys.tables) THROW 51000,'Catalog initialization requires an empty database.',1;
GO
CREATE SCHEMA Catalog;
GO
CREATE TABLE Catalog.Ingredients(
 IngredientId int NOT NULL PRIMARY KEY, IngredientCode varchar(30) NOT NULL UNIQUE,
 IngredientName nvarchar(150) NOT NULL, UnitOfMeasure nvarchar(20) NOT NULL, IsActive bit NOT NULL DEFAULT 1
);
-- Ingredients is an Inventory-owned reference projection. IDs are imported, never generated here.
CREATE TABLE Catalog.Products(
 ProductId int IDENTITY PRIMARY KEY,ProductCode varchar(30) NOT NULL UNIQUE,ProductName nvarchar(150) NOT NULL,
 Category varchar(20) NOT NULL,Description nvarchar(500) NULL,MainImageUrl varchar(500) NULL,SubImageUrls nvarchar(max) NULL,
 IsKitchenItem bit NOT NULL DEFAULT 1,IsActive bit NOT NULL DEFAULT 1,
 CONSTRAINT CK_Products_Category CHECK(Category IN('PIZZA','SIDE','DRINK'))
);
CREATE TABLE Catalog.ProductVariants(
 VariantId int IDENTITY PRIMARY KEY,ProductId int NOT NULL REFERENCES Catalog.Products(ProductId),
 SkuCode varchar(40) NOT NULL UNIQUE,SizeName nvarchar(30) NULL,CrustName nvarchar(50) NULL,RimName nvarchar(50) NULL,
 UnitPrice decimal(18,2) NOT NULL CHECK(UnitPrice>=0),IsActive bit NOT NULL DEFAULT 1
);
CREATE TABLE Catalog.ProductRecipes(
 RecipeId int IDENTITY PRIMARY KEY,
 VariantId int NOT NULL REFERENCES Catalog.ProductVariants(VariantId),IngredientId int NOT NULL REFERENCES Catalog.Ingredients(IngredientId),
 QuantityRequired decimal(18,3) NOT NULL CHECK(QuantityRequired>0),UNIQUE(VariantId,IngredientId)
);
CREATE TABLE Catalog.Toppings(
 ToppingId int IDENTITY PRIMARY KEY,ToppingCode varchar(30) NOT NULL UNIQUE,ToppingName nvarchar(150) NOT NULL,
 IngredientId int NOT NULL REFERENCES Catalog.Ingredients(IngredientId),QuantityGram decimal(18,3) NOT NULL DEFAULT 0,
 ExtraPrice decimal(18,2) NOT NULL DEFAULT 0,IsActive bit NOT NULL DEFAULT 1
);
GO
