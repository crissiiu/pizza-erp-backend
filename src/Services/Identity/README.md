# Identity service

.NET 8, ASP.NET Identity + OpenIddict 7, SQL database riêng. Dữ liệu user/membership/tenant/OIDC không được service khác truy cập trực tiếp.

Runtime mặc định không migrate. CLI `--initialize-identity` chỉ dành DB mới, yêu cầu `Identity:ExpectedDatabase`; `--register-oidc-client` đăng ký callback/secret; `--bootstrap-admin` bootstrap một lần bằng secret cục bộ. Production yêu cầu certificate và persistent Data Protection keys.

Giữ các API auth/MFA/platform/tenant. Store vẫn do legacy sở hữu, kiểm scope qua HTTP API thay cho SQL join. [Cấu hình, backfill, BFF và rollback](../../../docs/microservices/TASKS_01_06_IMPLEMENTATION.md).
