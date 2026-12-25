# Catalog service

.NET 8, JWT audience `pizza-catalog`, SQL database riêng và TenantId RLS. Giữ int IDs, CRUD/tree/offset/cursor, response envelope và ETag/If-Match. `POST /api/catalog/quotes` nhận variantId/quantity, tính giá DB phía server, TTL 120 giây; GET quote kiểm actor/tenant/expiry. RecipeVersion tách khỏi product ETag.

Writer mặc định tắt. CLI `--initialize-catalog` cần `Catalog:ExpectedDatabase`, `Catalog:BootstrapTenant` và DB mới hoàn toàn; không tự chạy khi startup. Mutation và ProductPublished/PriceChanged/RecipePublished cùng SQL transaction. Catalog outbox dispatcher là bước tiếp theo ở Task 07.

[Hướng dẫn chạy, restricted login, backfill và rollback](../../../docs/microservices/TASKS_01_06_IMPLEMENTATION.md).
