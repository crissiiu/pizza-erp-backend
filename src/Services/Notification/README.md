# Notification service — trạng thái triển khai

Target: net8.0.

Delivery domain có retry limit và test. Chưa có provider, DB, queue consumer hay API quản trị.

Không route production traffic vào API scaffold. Các API scaffold readiness trả 503 cho đến khi nghiệp vụ, persistence và auth được hoàn tất.
