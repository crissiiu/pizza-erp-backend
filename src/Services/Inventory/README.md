# Inventory — Task 09

Runtime .NET 8; API, SQL persistence và worker độc lập. Xem [hướng dẫn nghiệm thu](../../../docs/microservices/TASK_09_NGHIEM_THU.md).

- SQL: nhận hàng, reserve toàn bộ, commit/release/expire; stock + ledger bất biến + Outbox atomic.
- Recipe projection từ Catalog, giữ snapshot theo RecipeVersion; version gate dùng DeliverySequence/AggregateVersion của Catalog dispatcher.
- Ingredient số được ánh xạ cố định: `10000000-0000-0000-0000-{catalogId:x12}`, luôn scope theo TenantId. Base unit g/ml/ea; kg/l quy đổi chính xác; không tự quy đổi khác chiều.
- StoreScope projection ánh xạ StoreId GUID sang StoreNumber trong signed Identity claims. Store vẫn sở hữu chi nhánh; Ordering Task 10 chịu trách nhiệm admission/freshness.
- Kafka commands: ReserveInventory.v1, CommitInventory.v1, ReleaseInventory.v1. Producer phải được ACL đúng owner; không public command endpoint qua gateway.
- Worker quét Held quá hạn theo batch bằng transaction/row locks, chạy nhiều instance và restart không mất deadline. Không dùng timer trong RAM làm nguồn sự thật.

## Cấu hình

`ConnectionStrings:Inventory` và `Inventory:ExpectedDatabase` bắt buộc; tên DB phải bắt đầu `PizzaERP_Inventory`. Mẫu trong API/Worker `appsettings.example.json` không tự được nạp. Dùng user-secrets hoặc biến môi trường. `--initialize-inventory` chạy riêng với tài khoản migrator; startup không tự migrate. Có stock cũ mà chưa có ledger thì migrator từ chối: cần migration số dư đầu kỳ đã đối soát.

API dùng OIDC `Authentication:Authority`, audience `pizza-inventory`, scope `inventory`, các permission `inventory.read`/`inventory.write`, `all_stores`/`store` và signed `tenant_host`. Identity đã đăng ký scope/audience; BFF phải yêu cầu thêm inventory scope và đăng nhập lại để dùng API mới. Không sửa frontend trong Task 09.

`Inventory:InternalHttpEnabled=false` mặc định. Nếu bật ở mạng nội bộ, thao tác reserve/commit/release cần permission riêng, không nằm trong quyền owner/reader mặc định. Ordering giao tiếp Kafka là luồng chính; Task 10 sẽ quản lý Saga/deadline/compensation.

Worker: `Inventory:MessagingEnabled=true`, `Inventory:ConsumerGroup`, `Kafka:BootstrapServers`; cấu hình ACL/TLS qua `Kafka:Producer` và `Kafka:Consumer` theo Confluent config. Có ba group `.recipes.v1`, `.stores.v1`, `.commands.v1`; topic lần lượt `pizza.catalog.events.v1`, `pizza.store.events.v1`, `pizza.inventory.commands.v1`. Outbox phát `pizza.inventory.events.v1`. Tạo topic bằng bootstrap Task 07 trước khi bật. `Inventory:Expiry:PollMilliseconds` mặc định 1000, `BatchSize` mặc định 100. Có counter expiry/failures; messaging dùng telemetry chung Task 07.

API readiness phản ánh schema/SQL cần cho business transaction, không chờ broker khi có durable Outbox. Theo dõi outbox oldest age/lag/parking để phát hiện broker/consumer không tiến triển. Không suy ra worker khỏe chỉ từ readiness API.

## Bootstrap/rollback

Export recipe offline qua `tools/Export-InventoryRecipeSnapshot.ps1`: yêu cầu source writer dừng, source Catalog riêng, tenant và kiểm tra đủ variant/RecipeVersion, watermark. Nếu Outbox không còn đủ snapshot hiện tại thì exporter từ chối; chuẩn bị publication snapshot của Catalog bằng quy trình đã review trước khi export. Import: API CLI `--import-recipes` cùng `Inventory:RecipeImportFile` và `Inventory:SourceWriterStopped=true`; file có thể retry sau crash. Không đọc chéo DB trong runtime.

Áp dụng `Database/002_RuntimeRole.sql` bằng migrator rồi thêm database user riêng vào `InventoryRuntime`; không dùng db_owner/sa cho runtime. Role chỉ insert/select ledger và bị deny update/delete. Dùng user/login và Kafka principal riêng từng service trước cutover; cấu hình mẫu Windows Authentication chỉ phục vụ local.

Rollback phải dừng nhận lệnh mới, đối soát Held/Committed/Outbox và giữ expiry hoạt động tới khi xử lý xong Held. Không drop ledger hay chuyển writer legacy khi còn reservation. Không migration/backfill/cutover DB đang dùng trong Task 09 này.
