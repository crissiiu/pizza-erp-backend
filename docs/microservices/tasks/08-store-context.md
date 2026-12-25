# Task 08 — Tách Store và projection chi nhánh

Phụ thuộc: 05, 07.

## Chức năng xây dựng và ảnh hưởng

Cửa hàng, giờ hoạt động, trạng thái nhận đơn

## Các bước thực hiện

1. Tạo Store DB/API và model giờ mở cửa/timezone/capability.
2. Phân biệt TenantId và StoreId, kiểm quyền nhân viên theo chi nhánh.
3. Phát StoreUpdated/Opened/Closed; consumer upsert projection theo version.
4. Định nghĩa freshness policy khi Store ngừng và test đóng cửa đồng thời với checkout.

## Kỹ thuật áp dụng

DDD, local projections, tenant/store authorization

## Điều kiện hoàn thành

Các service đọc projection có version; không cần gọi Store ở mọi request; quy tắc cửa hàng đóng được kiểm thử.

## Bàn giao và phạm vi

Commit/PR gồm source hoặc cấu hình đúng phạm vi task, contract/schema thay đổi, bằng chứng kiểm thử và hướng dẫn chạy/rollback liên quan. Không chạy migration lên DB đang dùng trong lúc chỉ chuẩn bị code. Xem các quy tắc tenant, idempotency, failure handling và cutover trong [tài liệu kiến trúc](../KE_HOACH_MICROSERVICES_DDD_KAFKA.md).
