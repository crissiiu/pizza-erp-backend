# Ordering service — trạng thái triển khai

Target: net8.0.

Order snapshot và Saga domain đã có test. Chưa có durable Saga DB/timer, API checkout, Kafka handler hoặc frontend checkout.

Không route production traffic vào API scaffold. Các API scaffold readiness trả 503 cho đến khi nghiệp vụ, persistence và auth được hoàn tất.
