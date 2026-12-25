# Promotion service — trạng thái triển khai

Target: net8.0.

Voucher domain có reservation/confirmation/release và test. Chưa có DB, TTL/per-customer limits đầy đủ hoặc tích hợp Saga.

Không route production traffic vào API scaffold. Các API scaffold readiness trả 503 cho đến khi nghiệp vụ, persistence và auth được hoàn tất.
