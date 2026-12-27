# Async Export Hub — Design Specification

**Date:** 2026-12-27  
**Repository path:** `D:\Projetos V2\async-export-hub`  
**Status:** Draft for review  
**Language convention:** All code, API contracts, comments, commit messages, and README are in **English**.

---

## 1. Purpose & Success Criteria

A compact, self-contained showcase repository demonstrating the full core stack in one runnable system:

- **Back-end:** C#, .NET 10, ASP.NET Core, Dapper, Npgsql
- **Messaging:** RabbitMQ (explicit topology, manual ack, publisher confirms, retry with backoff, DLQ)
- **Worker:** Dedicated `BackgroundService` process separate from the API
- **Database:** PostgreSQL 16 (with automatic schema initialization and idempotent seed data)
- **Front-end:** Angular (standalone components) — **UI design will be created via Google Stitch MCP** (paused until the user connects Stitch MCP and approves the screens)
- **Testing:** xUnit unit tests for domain rules, state transitions, retry/backoff, and file generation
- **Operations:** Single-command startup via `docker compose up --build`
- **Documentation:** English `README.md` with Mermaid architecture diagram, technical decisions, and screenshots

The domain is **E-commerce / Orders** (`orders` table, ~5,000 seeded synthetic orders). Everything is 100% original and contains no proprietary or confidential company data.

---

## 2. Repository Structure

```text
async-export-hub/
├── docs/
│   └── superpowers/
│       └── specs/
│           └── 2026-12-27-async-export-hub-design.md
├── src/
│   ├── ExportHub.Contracts/   # Enums, DTOs, RabbitMQ message contract, state & retry policies
│   ├── ExportHub.Api/         # ASP.NET Core (.NET 10), Dapper/Npgsql, Outbox relay, Swagger/OpenAPI
│   └── ExportHub.Worker/      # BackgroundService, RabbitMQ consumer, atomic lease, CSV/XLSX writers
├── tests/
│   └── ExportHub.Tests/       # xUnit tests for policies, state transitions, CSV/XLSX generation
├── web/                       # Angular standalone SPA + Nginx (UI design via Google Stitch MCP)
├── docker-compose.yml         # postgres, rabbitmq, api, worker, web
├── .gitignore
└── README.md
```

---

## 3. Data Model (PostgreSQL)

Access uses **Dapper + Npgsql** with parameterized SQL. On API startup, `DatabaseInitializer` runs idempotent `CREATE TABLE IF NOT EXISTS` statements and seeds ~5,000 synthetic e-commerce orders **only if `orders` is empty**.

### `orders`
| Column | Type | Notes |
| --- | --- | --- |
| `id` | `BIGSERIAL PK` | Internal key |
| `order_number` | `VARCHAR(32) UNIQUE NOT NULL` | e.g., `ORD-000001` |
| `customer_name` | `VARCHAR(120) NOT NULL` | Synthetic name |
| `customer_email` | `VARCHAR(160) NOT NULL` | Synthetic email |
| `status` | `VARCHAR(24) NOT NULL` | `Pending`, `Paid`, `Shipped`, `Delivered`, `Cancelled` |
| `region` | `VARCHAR(32) NOT NULL` | `North`, `South`, `East`, `West` |
| `total_amount` | `NUMERIC(12,2) NOT NULL` | Order total |
| `created_at` | `TIMESTAMPTZ NOT NULL` | Distributed over the last 12 months |

### `export_jobs`
| Column | Type | Notes |
| --- | --- | --- |
| `id` | `UUID PK` | Job identifier |
| `idempotency_key` | `VARCHAR(128) UNIQUE NULL` | Prevents duplicate jobs on retries/double-clicks |
| `format` | `VARCHAR(16) NOT NULL` | `Csv` or `Xlsx` |
| `filters_json` | `JSONB NOT NULL` | `{ fromDate, toDate, status, region, simulateFailure }` |
| `status` | `VARCHAR(24) NOT NULL` | `Pending`, `Processing`, `Completed`, `Failed`, `Cancelled` |
| `total_rows` | `INT NOT NULL DEFAULT 0` | Snapshot count computed when processing begins |
| `processed_rows` | `INT NOT NULL DEFAULT 0` | Updated after each 500-row batch |
| `attempt_count` | `INT NOT NULL DEFAULT 0` | Incremented on each processing attempt |
| `max_attempts` | `INT NOT NULL DEFAULT 3` | Configurable retry ceiling |
| `lease_owner` | `VARCHAR(128) NULL` | Worker instance identifier |
| `lease_expires_at` | `TIMESTAMPTZ NULL` | Atomic claim expiration |
| `file_path` | `TEXT NULL` | Relative file name inside shared `exports_data` volume |
| `error_message` | `TEXT NULL` | Last error summary for failed jobs |
| `created_at` | `TIMESTAMPTZ NOT NULL` | Creation timestamp |
| `started_at` | `TIMESTAMPTZ NULL` | First processing timestamp |
| `completed_at` | `TIMESTAMPTZ NULL` | Completion/failure/cancellation timestamp |

### `outbox_messages`
| Column | Type | Notes |
| --- | --- | --- |
| `id` | `UUID PK` | Message identifier |
| `job_id` | `UUID NOT NULL REFERENCES export_jobs(id)` | Associated export job |
| `payload_json` | `JSONB NOT NULL` | Serialized `ExportRequestedMessage` |
| `published_at` | `TIMESTAMPTZ NULL` | `NULL` until RabbitMQ publisher confirm succeeds |
| `attempt_count` | `INT NOT NULL DEFAULT 0` | Outbox publish attempts |
| `last_error` | `TEXT NULL` | Last publish error if any |
| `created_at` | `TIMESTAMPTZ NOT NULL` | Enqueued timestamp |

Indexes: `orders (created_at, status, region)`, `export_jobs (created_at DESC)`, `outbox_messages (published_at, created_at)`.

---

## 4. Asynchronous Flow & RabbitMQ Topology

### Reliable Publishing (Transactional Outbox)
1. `POST /api/v1/exports` checks `Idempotency-Key` (header or request field). If a job with the same key already exists, returns that job (`200 OK`).
2. Otherwise, inside a **single PostgreSQL transaction**, inserts into `export_jobs` (`Pending`) and `outbox_messages` (`published_at = NULL`).
3. API responds `202 Accepted` with the created job DTO.
4. `OutboxRelayService` (`BackgroundService` inside `ExportHub.Api`) polls unpublished rows in small batches, publishes to RabbitMQ with **publisher confirms** and `Persistent = true`, and sets `published_at = NOW()`.

### RabbitMQ Topology
- Main exchange: `exports.exchange` (direct, durable)
- Main queue: `exports.jobs` (durable, routing key `export.requested`, worker `prefetch = 1`, manual ack)
- Retry exchange: `exports.retry.exchange` (direct, durable)
- Retry queues with per-queue TTL that dead-letter back to `exports.exchange` (`export.requested`):
  - `exports.retry.1` (`x-message-ttl: 5000ms`)
  - `exports.retry.2` (`x-message-ttl: 15000ms`)
  - `exports.retry.3` (`x-message-ttl: 45000ms`)
- Dead-letter exchange & queue: `exports.dlx` → `exports.dlq` (durable, routing key `export.dead`)

### Worker Execution, Atomic Lease & Cancellation
1. On receiving a message, the worker attempts an atomic claim in PostgreSQL:
   - Succeeds only when `status IN ('Pending', 'Processing')` and `(lease_expires_at IS NULL OR lease_expires_at < NOW())`.
   - Sets `status = 'Processing'`, `lease_owner = <hostname-guid>`, `lease_expires_at = NOW() + 2 minutes`, increments `attempt_count`, and clears stale error message.
   - If the job is already `Completed`, `Cancelled`, or `Failed`, the worker logs and **acks** immediately (idempotent redelivery).
   - If another worker holds an active lease, the worker nacks with requeue disabled or delays briefly to avoid busy loops.
2. Reads matching `orders` in **500-row keyset-paginated batches** (`WHERE id > @lastId ORDER BY id LIMIT 500`).
3. Writes output to a temporary file inside the shared `exports_data` volume (UTF-8 streaming **CSV** or **ClosedXML XLSX**), then atomically renames to the final filename on completion.
4. After each batch: updates `processed_rows`, extends `lease_expires_at`, and checks whether `status = 'Cancelled'`. If cancelled, removes the temp file, records `completed_at`, and acks.
5. On completion: sets `status = 'Completed'`, `file_path`, clears lease, and acks.
6. On transient error (including `simulateFailure = true` for demo purposes, which fails until attempt 2 or permanently if configured):
   - If `attempt_count < max_attempts`: clears lease, resets `status = 'Pending'`, publishes to `exports.retry.{attempt_count}` with publisher confirms, and acks the original delivery.
   - If `attempt_count >= max_attempts`: sets `status = 'Failed'`, `error_message`, `completed_at`, clears lease, publishes to `exports.dlq`, and acks.
7. On graceful shutdown (`SIGTERM`), releases the lease and nacks with `requeue = true` so another worker can resume cleanly.

---

## 5. REST API (`/api/v1`)

| Method | Route | Behavior |
| --- | --- | --- |
| `POST` | `/api/v1/exports` | Creates an export job (`format`: `Csv`/`Xlsx`, optional `fromDate`, `toDate`, `status`, `region`, `simulateFailure`), honors `Idempotency-Key` header → `202 Accepted` (or `200 OK` if duplicate key). |
| `GET` | `/api/v1/exports` | Lists jobs ordered by `created_at DESC` (supports `page`, `pageSize`). |
| `GET` | `/api/v1/exports/{id}` | Returns single job details and progress. |
| `GET` | `/api/v1/exports/{id}/download` | Streams completed file with proper `Content-Type` and `Content-Disposition`. |
| `POST` | `/api/v1/exports/{id}/cancel` | Cancels a `Pending` or `Processing` job (`200 OK` / `409 Conflict` for terminal states). |
| `POST` | `/api/v1/exports/{id}/retry` | Resets a `Failed` or `Cancelled` job to `Pending` and inserts a new `outbox_messages` row in one transaction → `202 Accepted`. |
| `GET` | `/health` | Health check verifying PostgreSQL connectivity. |

Swagger / OpenAPI is exposed in `Development` (and optionally toggled via env var for local Docker inspection).

---

## 6. Front-end (`web/` — Google Stitch MCP Gate)

The Angular SPA will consume `/api/v1/exports` (proxied through Nginx in Docker Compose) with:
- Summary KPI cards (`Total`, `Active`, `Completed`, `Failed`)
- Export request form (`CSV`/`XLSX`, date range, order status, region, optional "Simulate transient failure" toggle for demoing retry/DLQ)
- Jobs table with status badges, progress bar (`processed_rows / total_rows`), attempt counter, timestamps, and actions (`Download`, `Cancel`, `Retry`)
- Light polling (every 2 seconds) only while at least one job is `Pending` or `Processing`

**Gate:** Visual design and layout will be generated using **Google Stitch via MCP** once the user connects it. Back-end, worker, tests, and Docker Compose (for infra + API + worker) can be designed and implemented first.

---

## 7. Testing Strategy (`ExportHub.Tests` — xUnit)

Focused, fast, deterministic tests (no external broker required to run `dotnet test`):
- **Job state machine / transition policy:** validates allowed transitions for `Cancel`, `Retry`, `Claim`, `Complete`, and `Fail`.
- **Retry / backoff policy:** maps attempt counts to the right retry queue (`exports.retry.1..3`) and routes to `exports.dlq` once `max_attempts` is reached.
- **CSV writer:** UTF-8 output, header row, RFC 4180 escaping (commas, quotes, newlines), formatting of decimals/dates.
- **XLSX writer:** creates valid workbook with expected sheet name, headers, and row count (verified by reopening with ClosedXML).
- **Filter serialization & validation:** rejects invalid date ranges (`fromDate > toDate`) and unsupported formats.

---

## 8. Docker Compose Services

- `postgres` (`postgres:16-alpine`) with named volume and healthcheck
- `rabbitmq` (`rabbitmq:3-management-alpine`) with management UI on `:15672` and healthcheck
- `api` (`ExportHub.Api`) on `:5000`, waits for healthy `postgres` and `rabbitmq`, shares `exports_data` volume
- `worker` (`ExportHub.Worker`), waits for healthy `postgres` and `rabbitmq`, shares `exports_data` volume
- `web` (Angular build served by Nginx) on `:4200`, proxies `/api` to `api` (added once the Stitch MCP UI is ready)

Environment variables live in `.env.example` (never commit real secrets).

---

## 9. Out of Scope (YAGNI)

- Authentication / multi-tenancy (not needed for a local single-command demo)
- Cloud storage (S3/Azure Blob) — local shared Docker volume is enough and clearly documented
- Kubernetes manifests / Helm charts
- SignalR/WebSockets (2s conditional polling is simpler and sufficient for export jobs)
