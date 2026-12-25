-- Apply explicitly, with dispatchers stopped. Existing rows receive an arbitrary initial
-- sequence; drain/reconcile historical publications before enabling the new dispatcher.
SET XACT_ABORT ON;
IF COL_LENGTH('Catalog.Outbox','DeliverySequence') IS NULL
 ALTER TABLE Catalog.Outbox ADD DeliverySequence bigint IDENTITY(1,1) NOT NULL;
IF COL_LENGTH('Catalog.Outbox','LeaseOwner') IS NULL
 ALTER TABLE Catalog.Outbox ADD LeaseOwner uniqueidentifier NULL;
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('Catalog.Outbox') AND name='IX_CatalogOutbox_KeySequence')
 CREATE INDEX IX_CatalogOutbox_KeySequence ON Catalog.Outbox(TenantId,AggregateId,DeliverySequence) INCLUDE(SentAt);
GO
