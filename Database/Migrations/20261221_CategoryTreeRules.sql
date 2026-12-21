-- Prerequisite: 20261219_CatalogManagement.sql. Run on a test database first.
-- No initializer, no data deletion, no hard-delete endpoint.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
IF OBJECT_ID('Catalog.NormalizeCategoryText','FN') IS NULL
EXEC(N'CREATE FUNCTION Catalog.NormalizeCategoryText(@Value nvarchar(4000))
RETURNS nvarchar(4000)
WITH SCHEMABINDING
AS
BEGIN
    -- Match .NET Char.IsWhiteSpace; preserve Vietnamese accents.
    DECLARE @Result nvarchar(4000)=N'''', @Index int=1, @Character nchar(1), @PendingSpace bit=0;
    WHILE @Index<=DATALENGTH(@Value)/2
    BEGIN
        SET @Character=SUBSTRING(@Value,@Index,1);
        IF UNICODE(@Character) IN (9,10,11,12,13,32,133,160,5760,8192,8193,8194,8195,8196,8197,8198,8199,8200,8201,8202,8232,8233,8239,8287,12288)
            SET @PendingSpace=CASE WHEN DATALENGTH(@Result)>0 THEN 1 ELSE 0 END;
        ELSE
        BEGIN
            SET @Result=@Result+CASE WHEN @PendingSpace=1 THEN N'' '' ELSE N'''' END+@Character;
            SET @PendingSpace=0;
        END;
        SET @Index+=1;
    END;
    RETURN @Result;
END;');
GO
SET XACT_ABORT ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
BEGIN TRY
    BEGIN TRAN;
    DECLARE @LockResult int;
    EXEC @LockResult=sys.sp_getapplock @Resource='Catalog.Tree',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
    IF @LockResult<0 THROW 50109,'Category tree is busy.',1;
    IF OBJECT_ID('Catalog.Categories','U') IS NULL THROW 50100,'Apply CatalogManagement migration first.',1;

    SELECT CategoryId,
        UPPER(Catalog.NormalizeCategoryText(CategoryCode)) COLLATE Vietnamese_100_CI_AS CodeKey,
        Catalog.NormalizeCategoryText(CategoryName) COLLATE Vietnamese_100_CI_AS NameKey
    INTO #CategoryPreflight FROM Catalog.Categories WITH(TABLOCKX,HOLDLOCK);

    IF EXISTS(SELECT 1 FROM #CategoryPreflight WHERE LEN(CodeKey)=0 OR LEN(CodeKey)>20 OR LEN(NameKey)=0
        OR CodeKey COLLATE Latin1_General_100_BIN2 LIKE '%[^ -~]%')
    BEGIN
        SELECT * FROM #CategoryPreflight WHERE LEN(CodeKey)=0 OR LEN(CodeKey)>20 OR LEN(NameKey)=0
            OR CodeKey COLLATE Latin1_General_100_BIN2 LIKE '%[^ -~]%';
        THROW 50100,'Invalid existing category text. Resolve reported IDs before retrying.',1;
    END;
    IF EXISTS(SELECT CodeKey FROM #CategoryPreflight GROUP BY CodeKey HAVING COUNT(*)>1)
       OR EXISTS(SELECT NameKey FROM #CategoryPreflight GROUP BY NameKey HAVING COUNT(*)>1)
    BEGIN
        SELECT * FROM #CategoryPreflight WHERE CodeKey IN (SELECT CodeKey FROM #CategoryPreflight GROUP BY CodeKey HAVING COUNT(*)>1)
            OR NameKey IN (SELECT NameKey FROM #CategoryPreflight GROUP BY NameKey HAVING COUNT(*)>1);
        THROW 50109,'Duplicate existing category text. Resolve reported IDs before retrying.',1;
    END;
    -- Computed keys protect every SQL writer and old rows, including soft-deleted ones.
    IF COL_LENGTH('Catalog.Categories','CategoryNameKey') IS NULL
        EXEC(N'ALTER TABLE Catalog.Categories ADD CategoryNameKey AS
            (CONVERT(nvarchar(150),Catalog.NormalizeCategoryText(CategoryName)) COLLATE Vietnamese_100_CI_AS) PERSISTED;');
    IF COL_LENGTH('Catalog.Categories','CategoryCodeKey') IS NULL
        EXEC(N'ALTER TABLE Catalog.Categories ADD CategoryCodeKey AS
            (CONVERT(nvarchar(30),UPPER(Catalog.NormalizeCategoryText(CategoryCode))) COLLATE Vietnamese_100_CI_AS) PERSISTED;');
    IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('Catalog.Categories') AND name='UX_Categories_NameKey')
        EXEC(N'CREATE UNIQUE INDEX UX_Categories_NameKey ON Catalog.Categories(CategoryNameKey);');
    IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('Catalog.Categories') AND name='UX_Categories_CodeKey')
        EXEC(N'CREATE UNIQUE INDEX UX_Categories_CodeKey ON Catalog.Categories(CategoryCodeKey);');
    IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('Catalog.Categories') AND name='CK_Categories_NormalizedText')
        EXEC(N'ALTER TABLE Catalog.Categories WITH CHECK ADD CONSTRAINT CK_Categories_NormalizedText CHECK
            (LEN(CategoryNameKey)>0 AND LEN(CategoryCodeKey)>0 AND DATALENGTH(CategoryCodeKey)<=40
             AND CategoryCodeKey COLLATE Latin1_General_100_BIN2 NOT LIKE N''%[^ -~]%'');');
    DROP TABLE #CategoryPreflight;
    COMMIT;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT>0 ROLLBACK;
    THROW;
END CATCH;
GO
CREATE OR ALTER PROCEDURE Catalog.SaveCategory
    @Id int=NULL,@Payload nvarchar(max)=NULL,@Version binary(8)=NULL,@Delete bit=0
AS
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
            IF @Id IS NULL THROW 50100,'Category ID is required.',1;
            IF EXISTS(SELECT 1 FROM Catalog.Products WHERE CategoryId=@Id) THROW 50203,'Category has products.',1;
            IF EXISTS(SELECT 1 FROM Catalog.Categories WHERE ParentCategoryId=@Id AND IsDeleted=0) THROW 50204,'Category has children.',1;
            UPDATE Catalog.Categories SET IsDeleted=1,IsActive=0,DeletedAt=@Now,UpdatedAt=@Now WHERE CategoryId=@Id;
        END
        ELSE
        BEGIN
            IF ISJSON(@Payload)<>1 OR @Payload IS NULL THROW 50100,'Invalid category payload.',1;
            DECLARE @Parent int=TRY_CONVERT(int,JSON_VALUE(@Payload,'$.ParentCategoryId')),
                @CodeText nvarchar(4000)=UPPER(Catalog.NormalizeCategoryText(JSON_VALUE(@Payload,'$.CategoryCode'))),
                @NameText nvarchar(4000)=Catalog.NormalizeCategoryText(JSON_VALUE(@Payload,'$.CategoryName')),
                @Active bit=CASE JSON_VALUE(@Payload,'$.IsActive') WHEN 'true' THEN 1 WHEN 'false' THEN 0 END,
                @Sort int=TRY_CONVERT(int,JSON_VALUE(@Payload,'$.SortOrder'));
            IF @CodeText IS NULL OR LEN(@CodeText)=0 OR DATALENGTH(@CodeText)>40
                OR @CodeText COLLATE Latin1_General_100_BIN2 LIKE N'%[^ -~]%'
                OR @NameText IS NULL OR LEN(@NameText)=0 OR DATALENGTH(@NameText)>300
                OR @Sort IS NULL OR @Sort<0 OR @Active IS NULL
                OR (JSON_VALUE(@Payload,'$.ParentCategoryId') IS NOT NULL AND (@Parent IS NULL OR @Parent<1))
                THROW 50100,'Invalid category fields.',1;
            DECLARE @Code varchar(20)=@CodeText,@Name nvarchar(150)=@NameText;
            IF EXISTS(SELECT 1 FROM Catalog.Categories WHERE CategoryCodeKey=@Code COLLATE Vietnamese_100_CI_AS AND (@Id IS NULL OR CategoryId<>@Id))
                THROW 50201,'Duplicate category code.',1;
            IF EXISTS(SELECT 1 FROM Catalog.Categories WHERE CategoryNameKey=@Name COLLATE Vietnamese_100_CI_AS AND (@Id IS NULL OR CategoryId<>@Id))
                THROW 50202,'Duplicate category name.',1;
            IF @Parent=@Id THROW 50206,'Category cannot parent itself.',1;
            IF @Parent IS NOT NULL AND NOT EXISTS(SELECT 1 FROM Catalog.Categories WHERE CategoryId=@Parent AND IsDeleted=0 AND IsActive=1)
                THROW 50205,'Invalid parent.',1;
            DECLARE @Ancestors TABLE(CategoryId int,Depth int);
            ;WITH ancestors AS (
                SELECT CategoryId,ParentCategoryId,1 Depth FROM Catalog.Categories WHERE CategoryId=@Parent
                UNION ALL SELECT category.CategoryId,category.ParentCategoryId,ancestors.Depth+1
                FROM Catalog.Categories category JOIN ancestors ON category.CategoryId=ancestors.ParentCategoryId)
            INSERT @Ancestors SELECT CategoryId,Depth FROM ancestors OPTION(MAXRECURSION 100);
            IF EXISTS(SELECT 1 FROM @Ancestors WHERE CategoryId=@Id) THROW 50206,'Category cycle.',1;
            DECLARE @Height int=1;
            ;WITH descendants AS (
                SELECT CategoryId,1 Depth FROM Catalog.Categories WHERE CategoryId=@Id AND IsDeleted=0
                UNION ALL SELECT category.CategoryId,descendants.Depth+1 FROM Catalog.Categories category
                JOIN descendants ON category.ParentCategoryId=descendants.CategoryId WHERE category.IsDeleted=0)
            SELECT @Height=COALESCE(MAX(Depth),1) FROM descendants OPTION(MAXRECURSION 100);
            IF COALESCE((SELECT MAX(Depth) FROM @Ancestors),0)+@Height>20 THROW 50207,'Category depth exceeds 20.',1;
            IF @Active=0 AND (EXISTS(SELECT 1 FROM Catalog.Categories WHERE ParentCategoryId=@Id AND IsDeleted=0 AND IsActive=1)
                OR EXISTS(SELECT 1 FROM Catalog.Products WHERE CategoryId=@Id AND IsDeleted=0 AND IsActive=1))
                THROW 50109,'Category has active children or products.',1;
            IF @Id IS NULL
            BEGIN
                INSERT Catalog.Categories(ParentCategoryId,CategoryCode,CategoryName,SortOrder,IsActive,CreatedAt,UpdatedAt)
                VALUES(@Parent,@Code,@Name,@Sort,@Active,@Now,@Now);
                SET @Id=SCOPE_IDENTITY();
            END
            ELSE UPDATE Catalog.Categories SET ParentCategoryId=@Parent,CategoryCode=@Code,CategoryName=@Name,
                SortOrder=@Sort,IsActive=@Active,UpdatedAt=@Now WHERE CategoryId=@Id;
            ;WITH roots AS (
                SELECT CategoryId,CategoryCode RootCode FROM Catalog.Categories WHERE ParentCategoryId IS NULL
                UNION ALL SELECT category.CategoryId,roots.RootCode FROM Catalog.Categories category JOIN roots ON category.ParentCategoryId=roots.CategoryId)
            UPDATE product SET Category=roots.RootCode,UpdatedAt=@Now
            FROM Catalog.Products product JOIN roots ON roots.CategoryId=product.CategoryId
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
