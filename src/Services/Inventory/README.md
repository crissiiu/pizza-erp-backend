# Inventory service — trạng thái triển khai

Target: net8.0.

Domain và SQL reservation repository có atomic reservation/outbox và test tranh chấp. Chưa có recipe projection, API, consumer và expiry scheduler chạy thật.

Không route production traffic vào API scaffold. Các API scaffold readiness trả 503 cho đến khi nghiệp vụ, persistence và auth được hoàn tất.
