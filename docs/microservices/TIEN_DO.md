# Tiến độ triển khai Microservices

Cập nhật: 25/12/2026. **Chưa hoàn tất toàn bộ 18 task.** Task 01–06 đã bổ sung implementation Identity/OIDC/BFF, Catalog DB/quote/outbox và quy trình backfill/rollback; xem [bàn giao Task 01–06](TASKS_01_06_IMPLEMENTATION.md). Nghiệm thu local không thay thế cutover dữ liệu thật hoặc staging/production.

Người dùng đã chọn .NET 8, VNPay và chuẩn bị Compose/Kubernetes (chưa có cloud/cluster production). Gateway vẫn giữ route về legacy; không đưa API chưa hoàn thiện vào phục vụ người dùng.

| Task | Kết quả hiện tại | Phần còn phải hoàn tất |
|---|---|---|
| 01 Baseline/boundary | Baseline đã chạy, đọc metadata DB chỉ đọc; ADR storage/ID/OIDC/quote/COD/writer/ownership đã ghi | Cloud/SLO và mapping source của từng khách hàng production cần quyết định theo môi trường thật |
| 02 Runtime/scaffolding | net8.0, scaffold/no-overwrite, architecture guard, solution tổng + service; exporter .sln | SDK pin 10.0.303 để đọc slnx; không nâng runtime |
| 03 Local infrastructure | SQL/Kafka/Redis/OTel Compose; topic bootstrap; DB/login riêng; restart persistence và Kafka publish/consume đã kiểm thật | Production ACL/TLS/HA và dashboard/alert toàn hệ thống thuộc hardening; không tự thay SQL Windows-only đang dùng |
| 04 Gateway | Mode legacy/extracted; JWT catalog policy, giữ Host/ETag/status, timeout/rate/body guards, chặn internal/dev; test gateway → Catalog SQL | Manifest 2 replica đã có; chưa có cluster staging để kiểm failover/canary/cutover |
| 05 Identity/BFF | Identity DB/runtime riêng; OpenIddict code/PKCE/refresh/JWKS + MFA; Redis BFF/openid-client; kiểm account disabled/membership/outage, bảo toàn Store legacy qua JWT adapter | Callback/certificate/domain và backfill accounts production phải cấu hình, đối chiếu rồi mới switch; sessions cũ yêu cầu đăng nhập lại |
| 06 Catalog | Runtime/DB owner riêng, SP CRUD/tree/list/ETag, quote TTL/actor/tenant/version và giá server; atomic publication outbox; backfill count/digest + writer guard | Chưa chạy migration/backfill/cutover trên DB đang dùng. Dispatcher Catalog hoàn thiện Task 07 |
| 07 Messaging | Outbox sequence/lease/ack; Catalog dispatcher theo tenant; bounded retry/version gate/parking; replay atomic + audit; contracts CI; SQL/Kafka và ACL tests | Xem [nghiệm thu Task 07](TASK_07_NGHIEM_THU.md). Chưa có managed schema registry, production TLS/HA và rebalance tải dài hạn; handler cần version guard |
| 08 Store | Store DB/API/JWT/ETag, giờ/timezone/capability; import giữ StoreNumber; atomic Outbox + source verification; Ordering durable projection/version/freshness/admission lock; lab/Postman | Xem [nghiệm thu Task 08](TASK_08_NGHIEM_THU.md). Chưa import/cutover DB đang dùng, frontend scope mới hoặc checkout thật Task 10 |
| 09 Inventory | Domain + SQL receipts/reserve/commit/release/expire + outbox, concurrency tests | Chưa có recipe projection, API/consumer, ledger đầy đủ, expiry scheduler |
| 10 Ordering | Order snapshot và Saga domain, cả immediate VNPay/authorize-capture flow có tests | Chưa có DB/timer bền vững, checkout API, quote integration, Kafka handlers và voucher/COD đầy đủ |
| 11 Payment | VNPay PAY URL, signature/IPN/query adapter; SQL idempotent store + outbox; JWT protected API, worker dispatcher | Chưa có merchant sandbox/IPN registration, refund adapter, reconcile scheduler, nối Ordering, E2E sandbox |
| 12 Kitchen/E2E | Ticket domain, không nấu trước confirm, transition tests | Chưa có DB/API/consumer, slot capacity hoặc checkout frontend E2E |
| 13 Customer | Loyalty credit/reversal idempotency + tests | Chưa có profile API/DB/consumer |
| 14 Promotion | Voucher reserve/confirm/release invariant + tests | Chưa có DB/TTL/per-customer limits, API/consumer hoặc Saga integration |
| 15 Notification | Delivery retry/dead-letter domain + tests | Chưa có provider/DB/consumer/delivery admin/replay |
| 16 Reporting | Revenue captured/refunded/currency domain + tests | Chưa có projection consumer/DB/report API/rebuild/đối soát |
| 17 Hardening/CI | OpenTelemetry cho gateway/payment, Kafka trace/counters, CI workflow, test thật và build images | Chưa chạy workflow GitHub; chưa đủ contract/security/load/chaos/restore và SLO nghiệm thu |
| 18 Deployment | Kustomize gateway render thành công; payment manifest opt-in; secret references/probes/limits, runbook | Chưa có cluster; chưa apply/deploy. Chưa có full manifests, ingress/TLS/network isolation, DB/Kafka HA, backup/restore và data cutover |

## Bằng chứng kiểm tra

Ngày 25/12 — Task 08, local:

- Store suite cuối **13/13 đạt, 0 skip**: HTTP/JWT/tenant/store scope, ETag race, invalid input, SQL rollback+Outbox, import giữ StoreNumber, timezone/overnight, duplicate/old/conflicting projection, freshness, local close/admission lock, gateway opt-in giữ Host/ETag và Kafka durable consumer/parking thật.
- Snapshot chỉ gồm các file đã stage chạy Store **13/13 đạt** sau thay đổi cuối; không phụ thuộc test source bị ignore trên máy. Import giữ Address/Phone; input thiếu day/giờ hoặc isOpen bị từ chối.
- Identity → Store qua OIDC code/PKCE/JWKS thật và legacy writer guard: **2/2 đạt** sau thay đổi cuối.
- Regression toàn solution trước khi thêm test gateway Store: **90 đạt, 2 skip, 92 tổng**. Hai opt-in chưa bật: service SQL logins và frontend/BFF+Redis. Sau thay đổi gateway, Store suite 13/13 được chạy lại; không cộng gộp thành một lượt full-suite mới.
- Build toàn solution: 0 warnings/0 errors. Architecture và schema compatibility với nhánh Task 07 đạt.
- Docker Store/Ordering build đạt sau khi thêm Kafka building block vào context. Store chạy non-root UID 1654, read-only root, runtime 8.0.34: live 200, thiếu DB trả readiness 503; container smoke đã xóa.
- Lab process/HTTP thật: create 201, cross-tenant 404, stale ETag 412; Outbox → Kafka → Ordering SQL, replay open cũ không mở lại v3 đã đóng; API dừng vẫn đọc projection v4 còn mới; đợi hơn 60 giây thật trả store_projection_stale. Không sửa timestamp DB để giả lập. Process/topic/group/DB lab đã dọn.
- Xem [hướng dẫn tự nghiệm thu Task 08](TASK_08_NGHIEM_THU.md) và Postman collection đi kèm. Chưa migrate/backfill/cutover DB nghiệp vụ, chạy frontend scope mới, checkout thật Task 10 hoặc deploy production.

Ngày 25/12 — Task 07, local:

- Messaging **11/11 đạt, 0 skip** trên SQL/Kafka thật: duplicate, rollback, lease, ordering theo key, replay audit/idempotency, malformed/key rejection, schema init, crash publish, retry/version gate và offset commit.
- Extraction regression: **10 đạt, 2 skip, 12 tổng**. SQL-login và frontend/BFF opt-in chưa bật. Test mới Catalog dispatcher **1/1 đạt**; kiểm tenant/key/partition/sequence và tenant ngoài allowlist còn pending.
- Process crash thật: thoát mã 77/78, chờ lease 60 giây không sửa timestamp; Kafka 3 deliveries nhưng chỉ 1 effect/Inbox; lag 0. DB/topic/worker do test tạo đã được dọn.
- ACL fixture: publish/read được phép; cross-owner publish và unauthorized read bị từ chối. Broker fixture đã dọn; không suy ra TLS/HA production.
- Snapshot chỉ gồm staged files: Messaging **11/11**, Catalog atomic Outbox/dispatcher **2/2**, lab build đạt. Runtime .NET/ASP.NET Core **8.0.34** riêng tại `.local/dotnet8`; không đổi target/roll-forward. Snapshot đã dọn.
- Payment regression **12/12**, Inventory **6/6**. Build toàn solution 0 warnings/0 errors; architecture/scaffolding checks đạt. Compatibility gate từ chối 4 breaking fixtures; promtool xác nhận 2 alert rules hợp lệ.
- Chưa chạy workflow GitHub, triển khai alert production, migrate/backfill/cutover DB nghiệp vụ đang dùng. Xem [hướng dẫn tự nghiệm thu Task 07](TASK_07_NGHIEM_THU.md).

Ngày 24/12 bổ sung bộ Extraction integration tests: OIDC/MFA/refresh/logout, user/membership disabled, key cache khi Identity down, gateway → Catalog, CRUD/412/quote TTL/actor/tenant, SQL logins riêng, backfill và BFF dùng openid-client + Redis thật. Smoke SQL/Redis restart giữ dữ liệu, Kafka publish-consume và collector nhận traces/logs đã kiểm. Xem hướng dẫn bật hai test opt-in trong tài liệu bàn giao; không suy ra đã chạy production.

- Lượt toàn solution mới: **74/74 đạt, 0 skip**, bao gồm 11 Extraction tests bật đầy đủ SQL-login và frontend/Redis integration; Extraction source cuối chạy lại 11/11.
- Frontend: **17/17**, typecheck/lint/build đạt; Docker Identity/Catalog/gateway và scaffold/architecture checks đạt.

- `dotnet test PizzaERP.slnx`: 62/62 đạt, gồm 18 Application legacy (cả RabbitMQ broker test), 1 Domain legacy, 4 Gateway, 4 Messaging, 5 Ordering, 6 Inventory, 12 Payment và 12 test domain của 6 context còn lại.
- Sau đó thêm một test consumer Kafka thật: kiểm parking message sai cấu trúc và duplicate không tạo hai SQL effects; Messaging được chạy lại và 5/5 đạt. Không tự suy ra tất cả failure mode đã được phủ.
- Payment readiness thay đổi sau lượt suite toàn bộ: 12/12 Payment được chạy lại và đạt.
- `Test-PizzaScaffolding.ps1`, `Test-PizzaArchitecture.ps1`: đạt; fixture .local được dọn.
- Docker build gateway và payment: đạt, output/runtime .NET 8. Gateway container trả 200 khi chạy non-root với read-only filesystem + tmpfs /tmp; container smoke test đã dừng.
- Compose full config --quiet: đạt. kubectl kustomize base: render được; không phải xác nhận triển khai lên cluster.
- Chưa migrate DB nghiệp vụ. Test SQL chỉ tạo/drop DB tên ngẫu nhiên có prefix riêng. Không ghi secret merchant vào repository.

## Điểm chặn bên ngoài

VNPAY cần TmnCode/HashSecret sandbox trong user secrets và public HTTPS IPN được đăng ký để nghiệm thu thanh toán thật. Production deployment chưa thực hiện theo lựa chọn chưa có hạ tầng. Những phần code còn thiếu trong bảng không bị che bằng hai lý do này: chúng vẫn cần được triển khai và kiểm thử trước khi đánh dấu Done.

Xem [ADR VNPay](ADR_VNPAY_VA_HA_TANG.md), [Runbook](RUNBOOK.md), [hướng dẫn nền tảng](HUONG_DAN_CHAY.md). Bước kỹ thuật tiếp theo phải ưu tiên tách Identity/OIDC/BFF và Catalog/recipe/quote, rồi nối durable Ordering/Inventory/Kitchen/Payment thành một luồng checkout thật; không bật hàng loạt API scaffold trả readiness 503.
