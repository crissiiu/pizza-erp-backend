-- Deferred administrative capability. NOT part of the normal migration sequence.
-- Requires 20261221_CategoryTreeRules.sql. No HTTP endpoint is exposed.
-- Deploy only with the future deleted-category view, ETag retrieval and authorization.
CREATE OR ALTER PROCEDURE Catalog.HardDeleteCategory @Id int, @Version binary(8)
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    BEGIN TRY
        BEGIN TRAN;
        DECLARE @LockResult int;
        EXEC @LockResult=sys.sp_getapplock @Resource='Catalog.Tree',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
        IF @LockResult<0 THROW 50109,'Category tree is busy.',1;
        IF NOT EXISTS(SELECT 1 FROM Catalog.Categories WITH(UPDLOCK,HOLDLOCK) WHERE CategoryId=@Id)
            THROW 50104,'Category not found.',1;
        IF NOT EXISTS(SELECT 1 FROM Catalog.Categories WHERE CategoryId=@Id AND IsDeleted=1)
            THROW 50109,'Soft-delete the category before permanent deletion.',1;
        IF @Version IS NULL OR NOT EXISTS(SELECT 1 FROM Catalog.Categories WHERE CategoryId=@Id AND RowVersion=@Version)
            THROW 50112,'Stale category version.',1;
        IF EXISTS(SELECT 1 FROM Catalog.Products WHERE CategoryId=@Id)
            THROW 50203,'Category has products.',1;
        IF EXISTS(SELECT 1 FROM Catalog.Categories WHERE ParentCategoryId=@Id)
            THROW 50204,'Category has children, including deleted children.',1;
        -- Other current/future foreign keys remain enforced by SQL Server.
        DELETE Catalog.Categories WHERE CategoryId=@Id;
        COMMIT;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT>0 ROLLBACK;
        THROW;
    END CATCH;
END;
GO
