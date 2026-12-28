# Async Export Hub

[![CI](https://github.com/leogamaz/async-export-hub/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/leogamaz/async-export-hub/actions/workflows/ci.yml)

An asynchronous e-commerce order export platform built with **.NET 10**, **RabbitMQ**, **PostgreSQL**, **Angular**, and **Docker Compose**.

Designed as a compact, production-style reference implementation demonstrating reliable messaging patterns: **transactional outbox**, **atomic worker leases**, **manual acknowledgements**, **exponential-backoff retry queues with DLQ**, **idempotent job creation**, **keyset-paginated batch export**, and **graceful cancellation**.

![Dashboard listing export jobs in pending, completed, cancelled and failed states](docs/dashboard.png)

## Architecture

```mermaid
flowchart LR
    UI["Angular Dashboard<br/>(Nginx :4200)"] -->|"/api/v1/exports"| API["ExportHub.Api<br/>(.NET 10 :5000)"]
    API -->|"1. Tx: job + outbox"| PG[("PostgreSQL 16<br/>(orders, export_jobs, outbox)")]
    API -->|"2. Outbox Relay<br/>(publisher confirms)"| RMQ["RabbitMQ<br/>exports.exchange → exports.jobs"]
    RMQ -->|"3. Manual ack<br/>prefetch = 1"| W["ExportHub.Worker<br/>(.NET 10 BackgroundService)"]
    W -->|"4. Atomic lease +<br/>500-row batches"| PG
    W -->|"5. CSV / XLSX"| VOL[("Shared Volume<br/>exports_data")]
    API -.->|"Download stream"| VOL
    W -.->|"Transient error"| RETRY["Retry Queues (TTL)<br/>5s → 15s"]
    RETRY -.->|"Dead-letter back"| RMQ
    W -.->|"Exhausted attempts"| DLQ["exports.dlq"]
```

## Key Engineering Decisions

- **Transactional Outbox (`outbox_messages`)** — `POST /api/v1/exports` writes the `export_jobs` row and the `outbox_messages` row inside a single PostgreSQL transaction and returns `202 Accepted`. A background relay inside the API publishes pending messages with RabbitMQ publisher confirms and marks `published_at`.
- **Atomic Worker Lease** — Before processing, the worker executes a conditional `UPDATE` checking status and `lease_expires_at`. Leases are extended on every 500-row batch and released on graceful shutdown (`SIGTERM`). Final status updates require the current lease, so a worker that lost it cannot overwrite a cancelled job or the work of another instance. A crash counts as an attempt, so a job that keeps crashing its worker ends in the DLQ instead of looping; a graceful shutdown does not count.
- **Explicit RabbitMQ Topology** — Direct exchanges and durable queues with manual acknowledgements (`prefetch = 1`). With the default of 3 attempts, a failing job waits `5s` and then `15s` in TTL-based retry queues before landing in `exports.dlq`. A third `45s` queue is used only by jobs with a higher `max_attempts`.
- **Idempotency** — Clients can pass `Idempotency-Key` on `POST /api/v1/exports` to safely retry requests without creating duplicate export jobs.
- **Keyset-Paginated Batch Writers** — Orders are read in 500-row batches (`WHERE id > @lastId ORDER BY id LIMIT 500`) and written to a temp file that is atomically renamed on completion. **CSV** (UTF-8, RFC 4180 escaping) is streamed to disk batch by batch. **XLSX** is built in memory by ClosedXML and saved at the end, so CSV is the better choice for very large exports.
- **Demo Failure Simulation** — Toggle *"Simulate transient failure (demo retry / DLQ)"* in the UI (or pass `"simulateFailure": true`) to watch the retry counter climb from `1/3` to `3/3` and route to the DLQ.
- **Automatic Seed Data** — On first startup, the API initializes the schema and seeds **5,000 synthetic e-commerce orders** using PostgreSQL binary `COPY` (idempotent).

## Project Structure

```text
async-export-hub/
├── src/
│   ├── ExportHub.Contracts/   # Enums, DTOs, state machine, retry policy & RabbitMQ topology
│   ├── ExportHub.Api/         # ASP.NET Core (.NET 10), Dapper/Npgsql, outbox relay & Swagger
│   └── ExportHub.Worker/      # BackgroundService consumer, atomic lease & CSV/XLSX writers
├── tests/
│   ├── ExportHub.Tests/       # xUnit tests (policies, state transitions, CSV/XLSX writers)
│   └── ExportHub.IntegrationTests/ # API + worker against real PostgreSQL and RabbitMQ (Testcontainers)
├── web/                       # Angular standalone dashboard (UI designed with Google Stitch)
└── docker-compose.yml         # postgres, rabbitmq, api, worker, web
```

## Quick Start

```bash
docker compose up --build
```

Once healthy:

| Service | URL |
| --- | --- |
| Angular Dashboard | http://localhost:4200 |
| REST API / Swagger | http://localhost:5000/swagger |
| Health Check | http://localhost:5000/health |
| RabbitMQ Management | http://localhost:15672 (`guest` / `guest`) |

## REST API

| Method | Endpoint | Description |
| --- | --- | --- |
| `POST` | `/api/v1/exports` | Queue a new export job (`Csv` or `Xlsx`, optional filters & `Idempotency-Key` header) |
| `GET` | `/api/v1/exports` | List export jobs (paginated) with summary KPIs |
| `GET` | `/api/v1/exports/{id}` | Get a single job's status and progress |
| `GET` | `/api/v1/exports/{id}/download` | Stream the completed CSV/XLSX file |
| `POST` | `/api/v1/exports/{id}/cancel` | Cancel a `Pending` or `Processing` job |
| `POST` | `/api/v1/exports/{id}/retry` | Re-queue a `Failed` or `Cancelled` job via outbox |

## Running Tests

The unit tests need no external broker or database:

```bash
dotnet test tests/ExportHub.Tests -c Release
```

The integration tests start disposable PostgreSQL and RabbitMQ containers, so Docker must be running:

```bash
dotnet test tests/ExportHub.IntegrationTests -c Release
```

## License

[MIT](LICENSE)
