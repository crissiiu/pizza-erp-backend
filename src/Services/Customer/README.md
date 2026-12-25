# Customer service — trạng thái triển khai

Target: net8.0.

Loyalty domain có credit/reversal idempotency và test. Chưa có profile API, DB và event consumer.

Không route production traffic vào API scaffold. Các API scaffold readiness trả 503 cho đến khi nghiệp vụ, persistence và auth được hoàn tất.
