# Reporting service — trạng thái triển khai

Target: net8.0.

Revenue projection domain tách captured/refund/currency có test. Chưa có event consumer, projection DB, báo cáo API hoặc rebuild.

Không route production traffic vào API scaffold. Các API scaffold readiness trả 503 cho đến khi nghiệp vụ, persistence và auth được hoàn tất.
