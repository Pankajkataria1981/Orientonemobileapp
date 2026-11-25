# Orient Smart Field Force

Attendance · Live GPS tracking · Visits · Fuel management · AI/OCR verification — offline-first Android app,
ASP.NET Core API, admin portal and SQL Server 2014, hosted fully in-house (AI via Ollama on 172.16.26.105).

| Project | What it is |
|---|---|
| `src/Orient.Mobile` | .NET MAUI Android app (offline-first, encrypted, foreground tracking, in-app camera + OCR) |
| `src/Orient.API` | REST API for the app (JWT, idempotent ingestion, evidence upload) |
| `src/Orient.Admin` | Administrator web portal (dashboard, live map, routes, timeline, reports, settings, releases) |
| `src/Orient.Workers` | Windows service: server OCR/verification, fraud scoring, alerts, retention, e-mail |
| `src/Orient.Database` | SQL Server 2014 migration scripts + runner (`migrate`, `lint`, `bootstrap-admin`) |
| `src/Orient.Domain`, `Orient.Contracts`, `Orient.Application`, `Orient.Infrastructure` | Shared model, API contract, business rules, data access |
| `tests/*` | Unit, integration (real SQL 2014 LocalDB) and deployed E2E smoke tests |

## Quick start (developer machine)
```
sqllocaldb create OrientSql2014 12.0 -s          # SQL Server 2014 LocalDB (if installed)
dotnet run --project src/Orient.Database -- migrate --connection "Server=(localdb)\OrientSql2014;Integrated Security=true;TrustServerCertificate=true" --create-db OrientFieldForce_Dev --compat 120
dotnet run --project src/Orient.Database -- bootstrap-admin --connection "<same>;Database=OrientFieldForce_Dev" --code ADM001 --name "Administrator"
dotnet user-secrets --project src/Orient.API set Jwt:SigningKey <base64 32 bytes>
dotnet build OrientSmartFieldForce.sln
dotnet test --project tests/Orient.Tests.Unit
dotnet test --project tests/Orient.Tests.Integration
```

## Documentation
| Document | Contents |
|---|---|
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | Architecture, technology decisions (MAUI vs Flutter, maps), sync protocol, GPS volume |
| [docs/ENTERPRISE_MODULES_DESIGN.md](docs/ENTERPRISE_MODULES_DESIGN.md) | Access control, leave, salary slips, broadcasts, central audit and security monitoring (design + decisions) |
| [docs/DATABASE.md](docs/DATABASE.md) | Schema, ER diagram, procedures, indexing, archival, backups |
| [docs/API.md](docs/API.md) | Every endpoint, auth, errors, idempotency, configuration |
| [docs/WORKERS.md](docs/WORKERS.md) | Background jobs |
| [docs/MOBILE.md](docs/MOBILE.md) | App architecture, permissions, offline sync, tracking limitations, device test procedure |
| [docs/ADMIN_PORTAL.md](docs/ADMIN_PORTAL.md) | Portal guide + **Administrator SOP** |
| [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md) | IIS / SQL / Windows service / APK signing, install & update |
| [docs/USER_MANUAL_EMPLOYEE.md](docs/USER_MANUAL_EMPLOYEE.md) | Employee manual (EN/HI) |
| [docs/PRIVACY_POLICY.md](docs/PRIVACY_POLICY.md) | Employee privacy notice (draft for HR/legal) |
| [docs/SECURITY_REVIEW.md](docs/SECURITY_REVIEW.md) | Independent security review |
| [DEVELOPMENT_PROGRESS.md](DEVELOPMENT_PROGRESS.md) | Progress, test results, known limitations, deployment readiness |
