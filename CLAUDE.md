# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

---

## Commands

### .NET Services

Run a single service (from its directory):
```bash
dotnet run --project src/OrderService
```

Build the entire solution:
```bash
dotnet build DistributedOrderSystem.sln
```

Run all tests (xUnit + FluentAssertions; EF InMemory for persistence tests; projects in `tests/`):
```bash
dotnet test DistributedOrderSystem.sln
```

Add a new EF Core migration for a service:
```bash
dotnet ef migrations add <MigrationName> --project src/OrderService
```

Apply migrations (OrderService and InventoryService also run `Database.Migrate()` on startup):
```bash
dotnet ef database update --project src/OrderService
```

A database originally built by the old `EnsureCreated()` has no `__EFMigrationsHistory` table, so `Migrate()` fails with "relation already exists". Drop it once (`dotnet ef database drop --project src/OrderService`, same for InventoryService), then re-seed inventory with `POST /api/inventory/seed`.

### Infrastructure (Docker)

Start all infrastructure (PostgreSQL, Redis, Kafka, Kafka UI):
```bash
docker compose -f docker/docker-compose.yml up -d dos_postgres dos_redis dos_kafka dos_kafka_ui
```

Start everything including all services:
```bash
docker compose -f docker/docker-compose.yml up -d
```

### Angular Frontend

From `src/frontend/distributed-order-app/`:
```bash
npm install       # first time
ng serve          # dev server at http://localhost:4200
ng build          # production build → dist/
ng test           # unit tests via Karma
```

---

## Architecture

### Request Flow

```
Angular SPA (4200)
    └── HTTP → GatewayBff (5189)
                    ├── ProductService (5198)   — product catalog
                    ├── InventoryService (5051) — stock levels
                    └── OrderService (5003)     — order creation
                                └── Kafka (9092) → InventoryService (consumer)
```

The GatewayBff is a **custom MediatR-based BFF** (not Ocelot/YARP). Each incoming request maps to a MediatR command or query; the handlers call downstream services via named `IHttpClientFactory` clients. Downstream URLs are configured in `appsettings.Development.json` under `ServiceUrls`.

### Event-Driven Flow (order/inventory saga)

Contracts live in `src/Shared/Messages/`. Kafka topics:

| Topic | Producer | Consumer | Purpose |
|---|---|---|---|
| `order-created` | OrderService (outbox) | InventoryService `OrderEventsConsumer` | Reserve stock, all-or-nothing |
| `inventory-reservation-result` | InventoryService | OrderService `InventoryReservationResultConsumer` | Order → `Confirmed`, or `Cancelled` (compensation) |
| `order-status-changed` | OrderService (outbox) | InventoryService `OrderEventsConsumer` | On `Cancelled`, release the reserved stock |

1. **Transactional outbox.** Aggregates raise domain events. `OrderContext.SaveChangesAsync` maps them (`DomainEventOutboxMapper`) to `OutboxMessages` rows in the same transaction as the aggregate change. `OutboxDispatcherService` claims due rows with `FOR UPDATE SKIP LOCKED`, which makes it safe with several instances, and publishes them.
   - Failures back off from 5s, doubling up to a 5-minute cap.
   - After 10 attempts a row is dead-lettered (`DeadLetteredOnUtc`) and logged.
   - After a successful Kafka publish, older dead-lettered rows with known event types are automatically requeued. Unknown types remain dead-lettered for manual correction.
   - `GET /health` reports Degraded while there are dead-lettered rows or pending rows older than 5 minutes.
   - To manually replay dead-lettered rows after correction: `UPDATE "OutboxMessages" SET "DeadLetteredOnUtc" = NULL, "Attempts" = 0, "NextAttemptAtUtc" = now() WHERE "DeadLetteredOnUtc" IS NOT NULL;`
2. **At-least-once delivery, so every consumer is idempotent.**
   - InventoryService records each order in `ProcessedOrders`. Reserving and releasing each run in one DB transaction.
   - A redelivered `order-created` republishes the stored outcome without decrementing again.
   - If a cancellation arrives before `order-created`, the order is recorded as failed, so it is never reserved.
   - OrderService's `Order.Confirm()` and `Order.Cancel()` are no-ops when the order is already in that state.
3. Ordering is only per order within one topic: the key is `order-{id}`. Handlers must tolerate events from different topics arriving in any order.

### Trust boundary

GatewayBff is the only intended caller of OrderService. It validates products and stock and **sets every `UnitPrice` from ProductService**, and OrderService trusts those prices. For that reason docker-compose only `expose`s OrderService on `dos_network`; it doesn't publish a host port. `PUT api/commands/orders/{id}/status` accepts only `Shipped` and `Delivered`: `Confirmed` is set by the saga, and cancelling uses `/cancel`.

### DDD in OrderService (reference implementation)

OrderService is the only service with a full DDD structure:

```
Domain/
  Aggregates/   — Order (aggregate root), OrderItem (child entity)
  ValueObjects/ — Money, OrderStatus (with enforced state transitions)
  Events/       — OrderCreatedDomainEvent, OrderStatusChangedDomainEvent
  Interfaces/   — IOrderRepository (contract, implemented in Infrastructure)
  SeedWork/     — AggregateRoot, Entity, ValueObject, IDomainEvent base types
Application/
  Services/     — OrderApplicationService (orchestrates Domain + Infrastructure; no business logic here)
Infrastructure/
  Data/         — OrderContext (EF Core; SaveChangesAsync writes domain events to the outbox)
  Outbox/       — OutboxMessage, DomainEventOutboxMapper
  Messaging/    — OrderEventProducer, OutboxDispatcherService, InventoryReservationResultConsumer, OutboxHealthCheck
  Repositories/ — OrderRepository (implements IOrderRepository)
Migrations/     — EF Core migrations (applied on startup)
Controllers/    — thin; delegate entirely to IOrderApplicationService
```

Business rules live exclusively in the Domain layer.

- The aggregate exposes a factory method (`Order.Create(...)`) instead of a public constructor.
- Status changes go through intent methods (`Confirm`, `Ship`, `Deliver`, `Cancel`).
- Allowed transitions are enforced inside the value object (`OrderStatus.TransitionTo`).

Other services (ProductService, InventoryService, etc.) use simpler layering without full DDD aggregates.

### Key Services

| Service | Persistence | Notes |
|---------|------------|-------|
| OrderService | PostgreSQL | DDD aggregate, transactional outbox, saga consumer; internal-only (behind GatewayBff) |
| ProductService | PostgreSQL + Redis | MediatR commands/queries |
| InventoryService | PostgreSQL + Redis | Kafka saga participant (`OrderEventsConsumer`), idempotent via `ProcessedOrders` |
| CustomerService | Redis only | No DB — cart/wishlist are ephemeral |
| NotificationService | PostgreSQL + Hangfire | SMS (Twilio), Email (MailKit), Push (Firebase), SignalR |
| UserService | PostgreSQL | ASP.NET Identity + JWT (15 min expiry) + Google/Facebook OAuth2 |
| ChatbotService | PostgreSQL + Redis | ONNX Runtime + TensorFlow inference |
| PaymentService | PostgreSQL | Stub — no business logic yet |
| GatewayBff | None | Stateless; MediatR + named HttpClients |
| AgentService | None (Qdrant optional) | Python/LangGraph demo agent wired to the local GatewayBff; not part of `DistributedOrderSystem.sln` |

### Infrastructure

- **PostgreSQL 16** — primary database; EF Core 10 + Npgsql; each service has its own DB
- **Redis** — distributed cache (TTL 30 min for products/inventory) and session/cart storage
- **Kafka 7.4 KRaft** — no Zookeeper; single broker; Kafka UI at port 8080
- **Hangfire** — background job scheduler in NotificationService, backed by PostgreSQL

### Frontend

- **Angular 20.1** at `src/frontend/distributed-order-app/` — uses standalone components and the Signals API for reactive state; SSR enabled
- **ASP.NET Razor Pages** at `src/frontend/customer-facing e-commerce/` — customer-facing e-commerce site

### What doesn't exist yet

- No CI/CD (`.github/workflows/` is empty)
- No Kubernetes or Helm charts
- No integration tests against real PostgreSQL/Kafka (the outbox's `FOR UPDATE SKIP LOCKED` claim query is only exercised at runtime)
