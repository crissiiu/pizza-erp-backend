SET XACT_ABORT ON;
ALTER TABLE Catalog.ProductVariants ADD RecipeVersion uniqueidentifier NOT NULL CONSTRAINT DF_Variant_RecipeVersion DEFAULT NEWID();
GO
CREATE TABLE Catalog.Quotes(
 Id uniqueidentifier NOT NULL PRIMARY KEY,TenantId uniqueidentifier NOT NULL,ActorId uniqueidentifier NOT NULL,
 ExpiresAt datetimeoffset NOT NULL,Document nvarchar(max) NOT NULL CHECK(ISJSON(Document)=1)
);
CREATE INDEX IX_Quotes_Expiry ON Catalog.Quotes(ExpiresAt);
CREATE TABLE Catalog.Outbox(
 Id uniqueidentifier NOT NULL PRIMARY KEY DEFAULT NEWID(),TenantId uniqueidentifier NOT NULL,
 EventType varchar(80) NOT NULL,SchemaVersion int NOT NULL DEFAULT 1,AggregateId int NOT NULL,AggregateVersion binary(8) NOT NULL,
 OccurredAtUtc datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(),Payload nvarchar(max) NOT NULL CHECK(ISJSON(Payload)=1),
 SentAt datetimeoffset NULL,LeaseUntil datetimeoffset NULL,Attempts int NOT NULL DEFAULT 0
);
CREATE INDEX IX_CatalogOutbox_Dispatch ON Catalog.Outbox(SentAt,LeaseUntil,OccurredAtUtc);
GO
ALTER SECURITY POLICY Security.TenantPolicy
 ADD FILTER PREDICATE Security.TenantAccess(TenantId) ON Catalog.Quotes,
 ADD BLOCK PREDICATE Security.TenantAccess(TenantId) ON Catalog.Quotes AFTER INSERT,
 ADD BLOCK PREDICATE Security.TenantAccess(TenantId) ON Catalog.Quotes AFTER UPDATE,
 ADD FILTER PREDICATE Security.TenantAccess(TenantId) ON Catalog.Outbox,
 ADD BLOCK PREDICATE Security.TenantAccess(TenantId) ON Catalog.Outbox AFTER INSERT,
 ADD BLOCK PREDICATE Security.TenantAccess(TenantId) ON Catalog.Outbox AFTER UPDATE;
GO
-- Triggers keep SP mutations and the outbox in the SAME SQL transaction.
CREATE TRIGGER Catalog.ProductsPublished ON Catalog.Products AFTER INSERT,UPDATE AS
BEGIN
 SET NOCOUNT ON;
 INSERT Catalog.Outbox(TenantId,EventType,AggregateId,AggregateVersion,Payload)
 SELECT i.TenantId,'ProductPublished.v1',i.ProductId,i.RowVersion,
 (SELECT i.ProductId productId,i.ProductCode productCode,i.ProductName productName,i.CategoryId categoryId,
   i.IsActive isActive,i.IsDeleted isDeleted,CONVERT(varchar(18),i.RowVersion,1) productVersion FOR JSON PATH,WITHOUT_ARRAY_WRAPPER)
 FROM inserted i;
END;
GO
CREATE TRIGGER Catalog.PricesChanged ON Catalog.ProductVariants AFTER INSERT,UPDATE AS
BEGIN
 SET NOCOUNT ON;
 INSERT Catalog.Outbox(TenantId,EventType,AggregateId,AggregateVersion,Payload)
 SELECT i.TenantId,'PriceChanged.v1',i.ProductId,p.RowVersion,
 (SELECT i.ProductId productId,i.VariantId variantId,i.UnitPrice unitPrice,'VND' currency,i.IsActive isActive,i.IsDeleted isDeleted
 FOR JSON PATH,WITHOUT_ARRAY_WRAPPER)
 FROM inserted i JOIN Catalog.Products p ON p.TenantId=i.TenantId AND p.ProductId=i.ProductId
 LEFT JOIN deleted d ON d.TenantId=i.TenantId AND d.VariantId=i.VariantId
 WHERE d.VariantId IS NULL OR d.UnitPrice<>i.UnitPrice OR d.IsActive<>i.IsActive OR d.IsDeleted<>i.IsDeleted;
END;
GO
-- SaveProduct is wrapped to publish complete final recipe snapshots, not partial row mutations.
EXEC sys.sp_rename N'Catalog.SaveProduct',N'SaveProductCore';
GO
CREATE PROCEDURE Catalog.SaveProduct @Id int=NULL,@Payload nvarchar(max)=NULL,@Version binary(8)=NULL,@Delete bit=0 AS
BEGIN
 SET NOCOUNT ON; SET XACT_ABORT ON;
 BEGIN TRY
  BEGIN TRAN;
  EXEC Catalog.SaveProductCore @Id=@Id,@Payload=@Payload,@Version=@Version,@Delete=@Delete,@SavedId=@Id OUTPUT;
  UPDATE Catalog.ProductVariants SET RecipeVersion=NEWID() WHERE ProductId=@Id;
  INSERT Catalog.Outbox(TenantId,EventType,AggregateId,AggregateVersion,Payload)
  SELECT p.TenantId,'RecipePublished.v1',p.ProductId,p.RowVersion,
   (SELECT p.ProductId productId,v.VariantId variantId,CONVERT(varchar(36),v.RecipeVersion) recipeVersion,
    v.IsDeleted isDeleted,JSON_QUERY((SELECT r.IngredientId ingredientId,r.QuantityRequired quantity,i.UnitOfMeasure unit
      FROM Catalog.ProductRecipes r JOIN Catalog.Ingredients i ON i.IngredientId=r.IngredientId AND i.TenantId=r.TenantId
      WHERE r.VariantId=v.VariantId AND r.IsDeleted=0 FOR JSON PATH)) ingredients
    FOR JSON PATH,WITHOUT_ARRAY_WRAPPER)
  FROM Catalog.Products p JOIN Catalog.ProductVariants v ON p.ProductId=v.ProductId AND p.TenantId=v.TenantId WHERE p.ProductId=@Id;
  COMMIT; SELECT @Id;
 END TRY
 BEGIN CATCH
  IF @@TRANCOUNT>0 ROLLBACK;
  THROW;
 END CATCH;
END;
GO
CREATE PROCEDURE Catalog.PublishImportedSnapshot AS
BEGIN
 SET NOCOUNT ON;
 INSERT Catalog.Outbox(TenantId,EventType,AggregateId,AggregateVersion,Payload)
 SELECT p.TenantId,'ProductPublished.v1',p.ProductId,p.RowVersion,
  (SELECT p.ProductId productId,p.ProductCode productCode,p.ProductName productName,p.CategoryId categoryId,
   p.IsActive isActive,p.IsDeleted isDeleted,CONVERT(varchar(18),p.RowVersion,1) productVersion FOR JSON PATH,WITHOUT_ARRAY_WRAPPER)
 FROM Catalog.Products p;
 INSERT Catalog.Outbox(TenantId,EventType,AggregateId,AggregateVersion,Payload)
 SELECT v.TenantId,'PriceChanged.v1',v.ProductId,p.RowVersion,
  (SELECT v.ProductId productId,v.VariantId variantId,v.UnitPrice unitPrice,'VND' currency,v.IsActive isActive,v.IsDeleted isDeleted FOR JSON PATH,WITHOUT_ARRAY_WRAPPER)
 FROM Catalog.ProductVariants v JOIN Catalog.Products p ON p.ProductId=v.ProductId AND p.TenantId=v.TenantId;
 INSERT Catalog.Outbox(TenantId,EventType,AggregateId,AggregateVersion,Payload)
 SELECT p.TenantId,'RecipePublished.v1',p.ProductId,p.RowVersion,
  (SELECT p.ProductId productId,v.VariantId variantId,CONVERT(varchar(36),v.RecipeVersion) recipeVersion,v.IsDeleted isDeleted,
   JSON_QUERY((SELECT r.IngredientId ingredientId,r.QuantityRequired quantity,i.UnitOfMeasure unit
    FROM Catalog.ProductRecipes r JOIN Catalog.Ingredients i ON i.IngredientId=r.IngredientId AND i.TenantId=r.TenantId
    WHERE r.VariantId=v.VariantId AND r.IsDeleted=0 FOR JSON PATH)) ingredients FOR JSON PATH,WITHOUT_ARRAY_WRAPPER)
 FROM Catalog.Products p JOIN Catalog.ProductVariants v ON p.ProductId=v.ProductId AND p.TenantId=v.TenantId;
END;
GO
