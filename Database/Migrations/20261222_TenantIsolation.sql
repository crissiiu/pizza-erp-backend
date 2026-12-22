-- Run with sqlcmd -b -v LegacyTenantId="<confirmed tenant GUID>" -d <business DB> -i <this file>.
-- BACKUP + RESTORE REHEARSAL FIRST. This script never selects a tenant automatically.
-- Prerequisites: existing business schema and Catalog migrations through 20261221.
-- Control-plane schema is initialized separately; do not run this against the control DB.
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
DECLARE @Legacy uniqueidentifier=TRY_CONVERT(uniqueidentifier,'$(LegacyTenantId)');
IF @Legacy IS NULL OR @Legacy='00000000-0000-0000-0000-000000000000'
    THROW 51000,'Supply the confirmed LegacyTenantId; no automatic mapping is allowed.',1;
IF OBJECT_ID('Catalog.Products','U') IS NULL OR COL_LENGTH('Catalog.Products','IsDeleted') IS NULL
    OR COL_LENGTH('Catalog.Categories','CategoryNameKey') IS NULL
    THROW 51000,'Business schema and Catalog migrations must be installed first.',1;
IF SCHEMA_ID('Saas') IS NOT NULL THROW 51000,'Do not apply business migration to control database.',1;
IF SCHEMA_ID('Security') IS NULL EXEC('CREATE SCHEMA Security');
IF OBJECT_ID('Security.SchemaVersions','U') IS NULL
    CREATE TABLE Security.SchemaVersions(Version varchar(100) NOT NULL PRIMARY KEY, AppliedAt datetime2 NOT NULL DEFAULT SYSUTCDATETIME(), LegacyTenantId uniqueidentifier NULL);
IF EXISTS(SELECT 1 FROM Security.SchemaVersions WHERE Version='20261222_TenantIsolation') RETURN;

BEGIN TRY
BEGIN TRANSACTION;
DECLARE @Tables TABLE(ObjectId int PRIMARY KEY, Qualified nvarchar(520));
INSERT @Tables
SELECT t.object_id, QUOTENAME(s.name)+'.'+QUOTENAME(t.name)
FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id
WHERE s.name IN ('Auth','Catalog','Sales','Inventory') AND NOT(s.name='Auth' AND t.name='Permissions');
IF NOT EXISTS(SELECT 1 FROM @Tables) THROW 51000,'No business tables were found.',1;
DECLARE @Object int,@Table nvarchar(520),@Sql nvarchar(max),@Name sysname;
DECLARE table_cursor CURSOR LOCAL FAST_FORWARD FOR SELECT ObjectId,Qualified FROM @Tables;
OPEN table_cursor;
FETCH NEXT FROM table_cursor INTO @Object,@Table;
WHILE @@FETCH_STATUS=0
BEGIN
    IF COL_LENGTH(@Table,'TenantId') IS NOT NULL THROW 51000,'Unexpected TenantId column without migration version. Inspect partial/manual changes.',1;
    SET @Sql=N'ALTER TABLE '+@Table+N' ADD TenantId uniqueidentifier NULL;'; EXEC sp_executesql @Sql;
    SET @Sql=N'UPDATE '+@Table+N' SET TenantId=@Legacy;'; EXEC sp_executesql @Sql,N'@Legacy uniqueidentifier',@Legacy;
    SET @Sql=N'ALTER TABLE '+@Table+N' ALTER COLUMN TenantId uniqueidentifier NOT NULL;
        ALTER TABLE '+@Table+N' ADD CONSTRAINT '+QUOTENAME('DF_Tenant_'+CONVERT(varchar(20),@Object))+N' DEFAULT(CONVERT(uniqueidentifier,SESSION_CONTEXT(N''TenantId''))) FOR TenantId;
        CREATE INDEX '+QUOTENAME('IX_Tenant_'+CONVERT(varchar(20),@Object))+N' ON '+@Table+N'(TenantId);'; EXEC sp_executesql @Sql;
    FETCH NEXT FROM table_cursor INTO @Object,@Table;
END;
CLOSE table_cursor; DEALLOCATE table_cursor;

-- Replace every business-to-business FK with a tenant-aware FK, including multi-column keys.
-- Global permission catalog remains global. All existing rows were explicitly mapped above.
DECLARE @ForeignKey int,@Parent int,@Child int,@ParentTable nvarchar(520),@ChildTable nvarchar(520),@ParentCols nvarchar(max),@ChildCols nvarchar(max);
DECLARE fk_cursor CURSOR LOCAL STATIC READ_ONLY FOR
SELECT fk.object_id,fk.name,fk.referenced_object_id,fk.parent_object_id,p.Qualified,c.Qualified
FROM sys.foreign_keys fk JOIN @Tables p ON p.ObjectId=fk.referenced_object_id JOIN @Tables c ON c.ObjectId=fk.parent_object_id;
OPEN fk_cursor; FETCH NEXT FROM fk_cursor INTO @ForeignKey,@Name,@Parent,@Child,@ParentTable,@ChildTable;
WHILE @@FETCH_STATUS=0
BEGIN
    SELECT @ParentCols=STRING_AGG(CONVERT(nvarchar(max),QUOTENAME(pc.name)),',') WITHIN GROUP(ORDER BY f.constraint_column_id),
           @ChildCols=STRING_AGG(CONVERT(nvarchar(max),QUOTENAME(cc.name)),',') WITHIN GROUP(ORDER BY f.constraint_column_id)
    FROM sys.foreign_key_columns f JOIN sys.columns pc ON pc.object_id=f.referenced_object_id AND pc.column_id=f.referenced_column_id
    JOIN sys.columns cc ON cc.object_id=f.parent_object_id AND cc.column_id=f.parent_column_id WHERE f.constraint_object_id=@ForeignKey;
    SET @Sql=N'CREATE UNIQUE INDEX '+QUOTENAME('UX_TenantParent_'+CONVERT(varchar(20),@ForeignKey))+N' ON '+@ParentTable+N'(TenantId,'+@ParentCols+N');
      ALTER TABLE '+@ChildTable+N' WITH CHECK ADD CONSTRAINT '+QUOTENAME('FK_Tenant_'+CONVERT(varchar(20),@ForeignKey))+N' FOREIGN KEY(TenantId,'+@ChildCols+N') REFERENCES '+@ParentTable+N'(TenantId,'+@ParentCols+N');
      ALTER TABLE '+@ChildTable+N' DROP CONSTRAINT '+QUOTENAME(@Name)+N';';
    EXEC sp_executesql @Sql;
    FETCH NEXT FROM fk_cursor INTO @ForeignKey,@Name,@Parent,@Child,@ParentTable,@ChildTable;
END;
CLOSE fk_cursor; DEALLOCATE fk_cursor;

-- Scope old business unique codes/names to tenants, retaining filters and included columns.
-- Keep identity/primary keys globally unique; do not rewrite the new FK support indexes.
DECLARE @Index int,@Constraint bit,@Cols nvarchar(max),@Includes nvarchar(max),@Filter nvarchar(max);
DECLARE unique_cursor CURSOR LOCAL STATIC READ_ONLY FOR
SELECT i.object_id,i.index_id,t.Qualified,i.name,i.is_unique_constraint,i.filter_definition
FROM sys.indexes i JOIN @Tables t ON t.ObjectId=i.object_id
WHERE i.is_unique=1 AND i.is_primary_key=0 AND i.name NOT LIKE 'UX_TenantParent_%';
OPEN unique_cursor; FETCH NEXT FROM unique_cursor INTO @Object,@Index,@Table,@Name,@Constraint,@Filter;
WHILE @@FETCH_STATUS=0
BEGIN
    SELECT @Cols=STRING_AGG(CONVERT(nvarchar(max),QUOTENAME(c.name)+CASE WHEN ic.is_descending_key=1 THEN ' DESC' ELSE ' ASC' END),',') WITHIN GROUP(ORDER BY ic.key_ordinal)
    FROM sys.index_columns ic JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
    WHERE ic.object_id=@Object AND ic.index_id=@Index AND ic.key_ordinal>0;
    SELECT @Includes=STRING_AGG(CONVERT(nvarchar(max),QUOTENAME(c.name)),',')
    FROM sys.index_columns ic JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
    WHERE ic.object_id=@Object AND ic.index_id=@Index AND ic.is_included_column=1;
    SET @Sql=CASE WHEN @Constraint=1 THEN N'ALTER TABLE '+@Table+N' DROP CONSTRAINT '+QUOTENAME(@Name) ELSE N'DROP INDEX '+QUOTENAME(@Name)+N' ON '+@Table END+N';
      CREATE UNIQUE INDEX '+QUOTENAME(@Name)+N' ON '+@Table+N'(TenantId,'+@Cols+N')'+CASE WHEN @Includes IS NULL THEN N'' ELSE N' INCLUDE('+@Includes+N')' END+
      CASE WHEN @Filter IS NULL THEN N'' ELSE N' WHERE '+@Filter END+N';';
    EXEC sp_executesql @Sql;
    FETCH NEXT FROM unique_cursor INTO @Object,@Index,@Table,@Name,@Constraint,@Filter;
END;
CLOSE unique_cursor; DEALLOCATE unique_cursor;

EXEC(N'CREATE FUNCTION Security.TenantAccess(@TenantId uniqueidentifier) RETURNS TABLE WITH SCHEMABINDING AS RETURN
    SELECT 1 AS Allowed WHERE @TenantId=TRY_CONVERT(uniqueidentifier,SESSION_CONTEXT(N''TenantId''));');
SET @Sql=N'CREATE SECURITY POLICY Security.TenantPolicy ';
SELECT @Sql=@Sql+N'ADD FILTER PREDICATE Security.TenantAccess(TenantId) ON '+Qualified+N',
ADD BLOCK PREDICATE Security.TenantAccess(TenantId) ON '+Qualified+N' AFTER INSERT,
ADD BLOCK PREDICATE Security.TenantAccess(TenantId) ON '+Qualified+N' AFTER UPDATE,' FROM @Tables;
SET @Sql=LEFT(@Sql,LEN(@Sql)-1)+N' WITH(STATE=ON,SCHEMABINDING=ON);';
EXEC sp_executesql @Sql;
INSERT Security.SchemaVersions(Version,LegacyTenantId) VALUES('20261222_TenantIsolation',@Legacy);
COMMIT;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT>0 ROLLBACK;
    THROW;
END CATCH;
GO
-- RLS is the authoritative boundary for legacy stored procedures and direct SQL.
-- Never grant the application ALTER SECURITY POLICY, CONTROL, db_owner or sysadmin.
-- All business connections MUST set TenantId after OpenAsync; missing context returns no rows/blocks inserts.
