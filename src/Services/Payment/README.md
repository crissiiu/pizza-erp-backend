# Payment service — trạng thái triển khai

Target: net8.0.

VNPay URL/IPN/query adapter, SQL store, API và outbox worker đã có test. Cần merchant credentials, OIDC và DB riêng. Chưa có refund/reconcile scheduler hoặc payment sandbox E2E.

Không route production traffic vào API scaffold. Các API scaffold readiness trả 503 cho đến khi nghiệp vụ, persistence và auth được hoàn tất.
