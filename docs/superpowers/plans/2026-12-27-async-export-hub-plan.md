# Async Export Hub — Implementation Plan

**Spec:** [2026-12-27-async-export-hub-design.md](../specs/2026-12-27-async-export-hub-design.md)  
**Date:** 2026-12-27  
**Target SDKs:** .NET 10.0, PostgreSQL 16, RabbitMQ 3, Angular (Phase 2 — gated on Google Stitch MCP)

---

## Phase 1 — Back-end, Worker, Tests & Docker Infrastructure

### Step 1: Scaffold solution & project structure
- Create `.gitignore`, `.env.example`, and `AsyncExportHub.slnx` (or `.sln`).
- Create 4 .NET 10 projects:
  - `src/ExportHub.Contracts` (class library)
  - `src/ExportHub.Api` (web API)
  - `src/ExportHub.Worker` (worker service)
  - `tests/ExportHub.Tests` (xUnit)
- Add project references and NuGet packages:
  - `Dapper`, `Npgsql` (Api & Worker)
  - `RabbitMQ.Client` (Api & Worker)
  - `ClosedXML` (Worker)
  - `Swashbuckle.AspNetCore` (Api)
  - `xunit`, `xunit.runner.visualstudio`, `Microsoft.NET.Test.Sdk` (Tests)

### Step 2: `ExportHub.Contracts` (Domain, DTOs, Policies)
- Enums: `ExportFormat` (`Csv`, `Xlsx`), `ExportJobStatus` (`Pending`, `Processing`, `Completed`, `Failed`, `Cancelled`), `OrderStatus`, `OrderRegion`.
- Records/DTOs: `ExportFilters`, `CreateExportRequest`, `ExportJobResponse`, `ExportJobListResponse`, `OrderRow`, `ExportRequestedMessage`.
- Pure domain policies (easily unit-tested):
  - `ExportFilterValidator`: validates `fromDate <= toDate` and valid enum values.
  - `ExportJobStateMachine`: `CanCancel`, `CanRetry`, `CanClaim`, `CanComplete`, `CanFail`.
  - `RetryPolicy`: maps `attemptCount` to `exports.retry.1` (`5s`), `exports.retry.2` (`15s`), `exports.retry.3` (`45s`), or `exports.dlq` when `attemptCount >= maxAttempts`.
- `RabbitMqTopology` constants & helper to declare exchanges, queues, retry TTL queues, and DLQ idempotently.

### Step 3: `ExportHub.Tests` (TDD for contracts, policies & writers)
- Write unit tests for `ExportFilterValidator`, `ExportJobStateMachine`, `RetryPolicy`.
- Write unit tests for `CsvExportWriter` (UTF-8, headers, RFC 4180 escaping for commas/quotes/newlines) and `XlsxExportWriter` (valid workbook, headers, row count via ClosedXML).
- Run `dotnet test` to verify green build.

### Step 4: `ExportHub.Api`
- `DatabaseOptions`, `RabbitMqOptions`, `ExportStorageOptions`.
- `DatabaseInitializer` (`IHostedService` or startup runner): creates `orders`, `export_jobs`, `outbox_messages` + indexes and seeds ~5,000 synthetic orders idempotently.
- `ExportJobRepository` (Dapper + Npgsql): atomic `CreateJobWithOutboxAsync`, `GetByIdempotencyKeyAsync`, `GetByIdAsync`, `ListAsync`, `CancelAsync`, `RetryJobWithOutboxAsync`, `ClaimOutboxBatchAsync`, `MarkOutboxPublishedAsync`, `MarkOutboxFailedAsync`.
- `OutboxRelayService` (`BackgroundService`): polls unpublished outbox rows, publishes to `exports.exchange` with publisher confirms & persistence, marks `published_at`.
- `ExportsController` (`/api/v1/exports`): `POST`, `GET`, `GET /{id}`, `GET /{id}/download`, `POST /{id}/cancel`, `POST /{id}/retry`.
- `GET /health` checking PostgreSQL connectivity.
- CORS enabled for local Angular dev (`http://localhost:4200`), Swagger/OpenAPI enabled via config.

### Step 5: `ExportHub.Worker`
- `ExportWriter` implementations (`CsvExportWriter`, `XlsxExportWriter`) writing in 500-row batches to a temp file and atomically moving to the final path.
- `WorkerJobRepository` (Dapper + Npgsql): atomic lease claim, batch keyset pagination (`WHERE id > @lastId ORDER BY id LIMIT 500`), snapshot count, progress + lease heartbeat update, cancel check, complete/retry/fail updates, release lease on shutdown.
- `ExportJobProcessor`: orchestrates claim → count → batch loop → cancel check → atomic finalize → error handling (`simulateFailure` support for demoing retry/DLQ).
- `ExportConsumerService` (`BackgroundService`): declares topology, consumes `exports.jobs` with `prefetch = 1` and manual ack, handles graceful `SIGTERM` release + requeue.

### Step 6: Docker Compose & End-to-End Verification (Back-end)
- `src/ExportHub.Api/Dockerfile` and `src/ExportHub.Worker/Dockerfile` (multi-stage .NET 10 builds).
- `docker-compose.yml` for `postgres`, `rabbitmq`, `api`, `worker` + shared `exports_data` volume + healthchecks.
- Verify `dotnet test` passes locally.
- Note: if Docker daemon is running, run `docker compose up --build -d` and verify end-to-end CSV/XLSX export, idempotency, cancel, and retry/DLQ.

---

## Phase 2 — Front-end UI (Gated on Google Stitch MCP)
- **PAUSE here** until the user connects **Google Stitch MCP**.
- Generate and approve the UI design in Google Stitch via MCP.
- Scaffold `web/` (Angular standalone SPA) matching the approved Stitch design, configure Nginx proxy (`/api` → `api`), and add `web` service to `docker-compose.yml`.

---

## Phase 3 — Documentation & Publishing
- Write English `README.md` with Mermaid architecture diagram, technical decisions, `docker compose up --build` instructions, API table, and screenshot from the running Angular UI.
- Optionally create GitHub repo `leogamaz/async-export-hub`, push, and add description + topics.
