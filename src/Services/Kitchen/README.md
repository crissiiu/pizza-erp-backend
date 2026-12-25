# Kitchen service — trạng thái triển khai

Target: net8.0.

Domain ticket có invariant không nấu trước xác nhận và test transition. API/persistence/Kafka handlers chưa triển khai.

Không route production traffic vào API scaffold. Các API scaffold readiness trả 503 cho đến khi nghiệp vụ, persistence và auth được hoàn tất.
