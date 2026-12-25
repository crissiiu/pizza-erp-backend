-- Explicit additive upgrade; stop dispatchers and reconcile historical pending rows before enabling sequence ordering.
IF SCHEMA_ID('Messaging') IS NULL EXEC('CREATE SCHEMA Messaging');
IF OBJECT_ID('Messaging.Outbox') IS NULL
BEGIN
  CREATE TABLE Messaging.Outbox(Id uniqueidentifier NOT NULL PRIMARY KEY,Topic nvarchar(249) NOT NULL,
    MessageKey nvarchar(200) NOT NULL,Envelope nvarchar(max) NOT NULL,CreatedAt datetime2 NOT NULL DEFAULT SYSUTCDATETIME(),
    SentAt datetime2 NULL,LeaseOwner uniqueidentifier NULL,LeaseUntil datetime2 NULL,Attempts int NOT NULL DEFAULT 0);
  CREATE INDEX IX_Outbox_Pending ON Messaging.Outbox(SentAt,LeaseUntil,CreatedAt);
END;
IF OBJECT_ID('Messaging.Quarantine') IS NULL CREATE TABLE Messaging.Quarantine(Consumer nvarchar(150) NOT NULL,Topic nvarchar(249) NOT NULL,PartitionId int NOT NULL,OffsetId bigint NOT NULL,Envelope nvarchar(max) NULL,CreatedAt datetime2 NOT NULL DEFAULT SYSUTCDATETIME(),PRIMARY KEY(Consumer,Topic,PartitionId,OffsetId));
GO
IF COL_LENGTH('Messaging.Outbox','DeliverySequence') IS NULL
  ALTER TABLE Messaging.Outbox ADD DeliverySequence bigint IDENTITY(1,1) NOT NULL;
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('Messaging.Outbox') AND name='IX_Outbox_KeySequence')
  CREATE INDEX IX_Outbox_KeySequence ON Messaging.Outbox(Topic,MessageKey,DeliverySequence) INCLUDE(SentAt);
IF COL_LENGTH('Messaging.Quarantine','MessageKey') IS NULL
  ALTER TABLE Messaging.Quarantine ADD MessageKey nvarchar(200) NULL, Reason nvarchar(500) NULL, Attempts int NOT NULL DEFAULT 0;
IF OBJECT_ID('Messaging.ReplayAudit') IS NULL
  CREATE TABLE Messaging.ReplayAudit(RequestId uniqueidentifier NOT NULL PRIMARY KEY,
    Consumer nvarchar(150) NOT NULL,Topic nvarchar(249) NOT NULL,PartitionId int NOT NULL,OffsetId bigint NOT NULL,
    Actor nvarchar(150) NOT NULL,Reason nvarchar(500) NOT NULL,MessageId uniqueidentifier NOT NULL,
    OutboxId uniqueidentifier NOT NULL,RequestedAt datetime2 NOT NULL DEFAULT SYSUTCDATETIME());
IF COL_LENGTH('Messaging.ReplayAudit','DatabasePrincipal') IS NULL
  ALTER TABLE Messaging.ReplayAudit ADD DatabasePrincipal nvarchar(128) NOT NULL DEFAULT ORIGINAL_LOGIN();
IF OBJECT_ID('Messaging.Inbox') IS NULL
  CREATE TABLE Messaging.Inbox(Consumer nvarchar(150) NOT NULL,TenantId uniqueidentifier NOT NULL,MessageId uniqueidentifier NOT NULL,
    ProcessedAt datetime2 NOT NULL DEFAULT SYSUTCDATETIME(),CONSTRAINT PK_MessagingInbox PRIMARY KEY(Consumer,TenantId,MessageId));
