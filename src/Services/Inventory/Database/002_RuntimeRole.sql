-- Run explicitly in the expected Inventory DB using the migrator identity.
IF DB_NAME() NOT LIKE 'PizzaERP[_]Inventory%' THROW 51000,'Inventory database required',1;
IF DATABASE_PRINCIPAL_ID('InventoryRuntime') IS NULL CREATE ROLE InventoryRuntime;
GRANT SELECT,INSERT,UPDATE ON Inventory.Stock TO InventoryRuntime;
GRANT SELECT,INSERT ON Inventory.Receipts TO InventoryRuntime;
GRANT SELECT,INSERT,UPDATE ON Inventory.Reservations TO InventoryRuntime;
GRANT SELECT,INSERT ON Inventory.Ingredients TO InventoryRuntime;
GRANT SELECT,INSERT ON Inventory.Recipes TO InventoryRuntime;
GRANT SELECT,INSERT,UPDATE ON Inventory.RecipeHeads TO InventoryRuntime;
GRANT SELECT,INSERT ON Inventory.Ledger TO InventoryRuntime;
DENY UPDATE,DELETE ON Inventory.Ledger TO InventoryRuntime;
GRANT SELECT,INSERT ON Inventory.Commands TO InventoryRuntime;
GRANT SELECT,INSERT,UPDATE ON Inventory.StoreScopes TO InventoryRuntime;
GRANT SELECT ON Inventory.SchemaVersions TO InventoryRuntime;
GRANT SELECT,INSERT,UPDATE ON Messaging.Outbox TO InventoryRuntime;
GRANT SELECT,INSERT ON Messaging.Inbox TO InventoryRuntime;
GRANT SELECT,INSERT,UPDATE ON Messaging.Quarantine TO InventoryRuntime;
GRANT SELECT,INSERT ON Messaging.ReplayAudit TO InventoryRuntime;
