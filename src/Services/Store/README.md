# Store service — trạng thái triển khai

Target: net8.0.

Task 08: Store DB/API riêng, JWT tenant/branch authorization, ETag concurrency, local-time/overnight hours,
capabilities, atomic Outbox và worker xác nhận snapshot. Ordering có durable Inbox/projection theo version,
freshness tối đa 60 giây và admission guard dùng trong transaction lưu đơn ở Task 10.

Không tự migrate khi host start. CLI `--initialize-store` yêu cầu tên DB khớp cấu hình;
`--import-store` chỉ nhận batch mapping đã duyệt, giữ số StoreNumber cũ và nhập ở trạng thái đóng.
Chưa migrate/cutover dữ liệu nghiệp vụ hoặc tích hợp checkout thật. Gateway/Identity directory cutover là opt-in.

Xem [hướng dẫn tự nghiệm thu](../../../docs/microservices/TASK_08_NGHIEM_THU.md),
lab `tools/PizzaERP.Store.Lab`, và contract `contracts/events/store-snapshot.v1.schema.json`.
