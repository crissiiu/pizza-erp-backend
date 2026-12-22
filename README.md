# PizzaERP Backend

Standalone .NET 8 solution for the API and the Identity, Catalog, Sales and Inventory modules. This source root does not include or reference the React frontend.

## Run

```powershell
dotnet build PizzaERP.slnx
dotnet run --project src/Modules/Presentation/PizzaERP.Web.ApiService
```

The development profile listens on `http://localhost:5383`; `/health` is a health endpoint.

## Configure database and browser access

Set the SQL connection string locally without committing it:

```powershell
dotnet user-secrets init --project src/Modules/Presentation/PizzaERP.Web.ApiService
dotnet user-secrets set "ConnectionStrings:PizzaERP" "<your-local-connection-string>" --project src/Modules/Presentation/PizzaERP.Web.ApiService
```

The backend creates a SQL connection only when a module requests it. It does not connect to SQL Server at startup.

Configure CORS origins independently through `Cors__AllowedOrigins__0`, for example `http://localhost:5173` for local frontend development. Production origins belong in the backend deployment configuration.

The existing database materials are included in this repo under `Database/` and `docs/db/`. The schema is the contract for backend persistence. This project does not run schema scripts, migrations or seed data.

## API documentation

- [Hướng dẫn từng loại API và thứ tự gọi trong Postman](docs/api/HUONG_DAN_SU_DUNG_API.md)
- [SaaS authentication, tenant and service API for frontend](docs/SAAS_API_FRONTEND.md)
- [SaaS setup, SQL migration and sample services](docs/SAAS_SETUP.md)

Catalog now requires a resolved tenant host and authenticated membership. Configure the separate control database and apply the tenant isolation migration before using the protected API. Ordinary startup never runs business migrations.
- [Category tree API: setup, requests, deletion rules and troubleshooting (Vietnamese)](docs/category-usage.md)
