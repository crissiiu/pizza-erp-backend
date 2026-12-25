# Store service — trạng thái triển khai

Target: net8.0.

Branch domain kiểm tenant, timezone và trạng thái mở/đóng có test. Chưa có DB/API/hours/projection.

Không route production traffic vào API scaffold. Các API scaffold readiness trả 503 cho đến khi nghiệp vụ, persistence và auth được hoàn tất.
