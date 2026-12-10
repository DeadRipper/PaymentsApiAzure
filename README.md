# PaymentsApiAzure

[![CI](https://github.com/DeadRipper/PaymentsApiAzure/actions/workflows/ci.yml/badge.svg)](https://github.com/DeadRipper/PaymentsApiAzure/actions/workflows/ci.yml)

A payments API on .NET 10, built to be hosted on Azure Container Apps. It focuses on two things that matter in payment systems: **idempotent requests** and **secured endpoints**.

> **Status: deployed and verified (all six stages done); a portfolio demo, not a production system.** Implemented: API skeleton, EF Core + SQL Server, request idempotency, payment state machine, signed webhooks, Entra ID authentication and authorization, rate limiting, transactional outbox with a Service Bus transport, tests, Docker Compose, and a real deployment to Azure Container Apps (Sweden Central) from GitHub Actions with OIDC.
> The deployed instance was checked by hand: managed-identity access to SQL and Service Bus, a real Entra ID token, create / replay / authorize / capture of a payment, and the outbox -> Service Bus -> consumer loop (see "Deployed and verified"). The bank is a fake sandbox; no real bank is integrated.

## Idempotency

`POST /payments` requires an `Idempotency-Key` header.

| Situation | Result |
|---|---|
| New key | `201 Created`, header `Idempotent-Replayed: false` |
| Same key, same body | stored response, header `Idempotent-Replayed: true`, no second payment |
| Same key, different body | `422 Unprocessable Entity` |
| Same key sent concurrently | one request wins, the others get `409 Conflict` (retry returns the stored response) |
| Key older than the TTL (24 h) | treated as a new key |

How it works: the payment and the idempotency record are written in **one transaction**. A unique index on `(ClientId, IdempotencyKey)` lets the database decide which concurrent request wins, so there is no lock in application code. Keys are scoped per client. The request hash is computed from the normalized body (`usd` and `USD` are the same request).

## Payment lifecycle

```
Created --authorize--> Authorized --capture--> Captured --refund--> Refunded
   |                       |
   +-------> Failed <------+
```

`POST /payments/{id}/authorize`, `/capture`, `/refund`. All allowed transitions live in one place (`PaymentStateMachine`); anything else returns `409 Conflict`. `Status` is an EF Core concurrency token, so two simultaneous transitions cannot both succeed: the second one updates zero rows and gets `409`.

The bank is behind `IBankGateway`. The sandbox implementation is deterministic: an amount ending in `51` declines authorization, `53` declines capture, `55` declines refund. A declined authorization or capture moves the payment to `Failed`; a declined refund returns `422` and keeps the payment `Captured`.

## Webhooks

`POST /webhooks/bank` receives events from the bank (`payment.failed`, `payment.refunded`).

- **Signature:** header `X-Signature: t=<unix seconds>,v1=<hex HMAC-SHA256>`, computed over `"{t}.{raw body}"` with the shared secret `Webhooks:Secret`. The comparison is constant-time.
- **Replay protection:** the timestamp is inside the signed data and must be within 5 minutes of the server time, so an old valid message cannot be re-sent.
- **Deduplication:** the event id is stored in a table with a unique index, in the same transaction as the status change. A redelivered event gets `200` with `"status": "duplicate"` and changes nothing, even when copies arrive at the same moment.
- Events that are valid but cannot apply (for example `payment.failed` for a captured payment) and unknown event types are acknowledged with `200` so the bank does not retry them forever.

## Events: outbox and Service Bus

Every change to a payment (`created`, `authorized`, `captured`, `failed`, `refunded`) writes an event row to an **outbox table in the same transaction** as the change. There is no moment where the payment is saved but the event is lost, or the event is sent for a change that was rolled back.

```
API request --(one transaction)--> Payments + Outbox
                                       |
              OutboxDispatcher (polls, claims rows)
                                       |
                    IEventPublisher: Azure Service Bus queue  (or an in-process channel locally)
                                       |
              Consumer: skips already-handled message ids, then runs the handler
```

- **At-least-once delivery.** If the process dies after the bus accepted a message but before the row is marked as sent, the message is sent again. The message id equals the outbox row id, and the consumer records handled ids in a table, so a redelivered message is ignored. (Service Bus Basic has no broker-side duplicate detection, so the consumer does it.)
- **Several instances.** Each dispatcher claims a row with a conditional update (`ClaimToken`) before sending, so two replicas do not send the same row. A claim expires after one minute if an instance dies.
- **Failures.** A failed send keeps the row, counts the attempt and retries with exponential backoff (up to 5 minutes). A message the consumer cannot parse is dead-lettered; a message whose handler throws is retried by the broker until its delivery limit, then dead-lettered.
- **Polly** is not used here on purpose: retry with backoff is stored in the outbox row, so it survives restarts. Polly is for transient errors inside one call.
- **Transport.** `Messaging:Provider` is `InMemory` (default; `docker compose` works without Azure) or `ServiceBus`. With Service Bus the API connects with `DefaultAzureCredential` to `Messaging:ServiceBus:Namespace` (for example `my-bus.servicebus.windows.net`); there is no connection string. In Azure the identity of the Container App needs the *Azure Service Bus Data Sender* and *Data Receiver* roles on the queue.
- **Scaling out.** The dispatcher and the consumer run inside the API process, switched by `Outbox:PublisherEnabled` and `Consumer:Enabled`. Running the same image as a second Container App with the API-facing parts turned off would separate them; I kept one deployable to keep the demo small.

## Azure deployment

```mermaid
flowchart LR
    caller["Caller application"]
    entra["Microsoft Entra ID"]
    bank["Bank sandbox (signed webhooks)"]
    gh["GitHub Actions<br/>OIDC, no stored credentials"]

    subgraph rg["Azure resource group"]
        api["Container Apps: Payments API<br/>scale 0..2"]
        sql[("Azure SQL<br/>payments, idempotency keys,<br/>outbox, inbox")]
        sb[["Service Bus queue<br/>payment-events"]]
        kv["Key Vault<br/>webhook secret"]
        ai["Application Insights"]
        mi(("Managed identity"))
    end

    caller -->|"1. client credentials"| entra
    caller -->|"2. HTTPS, Bearer token, Idempotency-Key"| api
    bank -->|"HMAC signature"| api
    api -->|"payment change + outbox row, one transaction"| sql
    api -->|"dispatcher publishes the outbox"| sb
    sb -->|"consumer, deduplicated by inbox"| api
    api -.->|"telemetry"| ai
    api -.->|"runs as"| mi
    mi -.->|"Entra authentication, no passwords"| sql
    mi -.-> sb
    mi -.-> kv
    gh -->|"test, build image, az deployment"| rg
```

Everything is created from [infra/main.bicep](infra/main.bicep) in one resource group, and there are **no passwords or connection strings** anywhere: the app uses a user-assigned managed identity for SQL, Service Bus and Key Vault; SQL has Entra-only authentication; Service Bus has local auth disabled; the only secret (the webhook signing key) lives in Key Vault and is read through the identity. Step-by-step guide, costs and clean-up: [docs/azure-deploy.md](docs/azure-deploy.md).

### Deployed and verified

The stack above was deployed with the workflow in this repository to Azure Container Apps (Sweden Central) and checked by hand with a real Entra ID token:

- `/health` answers over HTTPS; a call without a token gets `401`.
- `POST /payments` creates a payment. The same `Idempotency-Key` and body returns the stored response with `Idempotent-Replayed: true` and creates nothing new.
- `authorize` and `capture` move the payment to `Captured`. The database row belongs to the calling client (the `azp` claim of the token, not a request field).
- Every change wrote an outbox row. The dispatcher published it to Service Bus about 12 seconds later (the poll interval is 15 s) and the consumer recorded it in `ProcessedMessages` about a second after that, with no retries and no errors. The replayed request produced no extra event.
- The app reaches SQL and Service Bus only through its managed identity.

Not checked on the deployed instance: webhooks (checked locally with Docker Compose) and refunds (covered by the automated tests only), load, and failure of the Service Bus namespace.

![Application Insights overview after the manual checks](docs/img/app-insights-overview.png)

*Application Insights overview after the checks above: 96 server requests, average server response time 20.67 ms. The 6 failed requests are rejected (`401`) calls made without a valid token during testing. The empty Availability chart is expected: no availability test is configured.*

## Security

| Concern | What the API does |
|---|---|
| Authentication | Microsoft Entra ID access tokens (JWT, client-credentials flow). Issuer, audience, signature and lifetime are validated. Setup guide: [docs/entra-setup.md](docs/entra-setup.md) |
| Authorization | App roles from the token: `Payments.Read` for `GET`, `Payments.Write` for `POST`. A fallback policy requires an authenticated caller for every endpoint that does not say otherwise, so a new endpoint is closed by default. Only `/health` and the signed webhook are anonymous |
| Object-level access (IDOR) | The caller is the `azp` claim of the token, never a request field. Every query is scoped to it, so another caller's payment returns `404`, the same as a payment that does not exist |
| Mass assignment | Request DTOs contain only the fields a client may set; `status`, `clientId` and `id` in a body are ignored |
| Rate limiting | Fixed window per calling application (per IP when unauthenticated); `429` with `Retry-After` |
| Errors | `ProblemDetails` only; exception messages and stack traces are never returned (there is a test for it) |
| Input | Validated amounts, currency and lengths; request body capped at 64 KB |
| Headers and CORS | `nosniff`, `no-store`, a deny-all CSP, `X-Frame-Options: DENY`; no `Server` header; no CORS policy, so browsers cannot call the API cross-origin |
| Secrets | Nothing in the repository: only `.env.example`. In Azure they come from Key Vault through a managed identity (verified on the deployed instance) |

## Run locally

```bash
cp .env.example .env        # set SA_PASSWORD, WEBHOOK_SECRET and the Entra ID values
docker compose up --build
```

Verified on 2026-12-10 with Docker Desktop: the image builds, SQL Server 2022 starts, migrations apply, and the flow below works (token, payment create and authorize, signed webhook: applied, duplicate, bad signature).

Get a token as described in [docs/entra-setup.md](docs/entra-setup.md), then:

```bash
curl -X POST http://localhost:8080/payments \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" -H "Idempotency-Key: $(uuidgen)" \
  -d '{"amountMinor": 1500, "currency": "EUR", "reference": "order-1"}'
```

## Tests

```bash
dotnet test
```

CI runs the suite on every push and pull request (see the badge at the top). Last local run, 2026-12-10: 81 passed, 0 failed, 0 skipped, in about 4 seconds.

The tests run the real API, with tokens signed by a test key, against SQLite (a file database, so concurrent requests behave like separate connections). They cover idempotency (replay, key reuse with a different body, per-client isolation, TTL expiry, a race of 20 identical requests that must create exactly one payment), every allowed and forbidden state transition, authentication (missing, expired, wrong issuer, audience or key), role checks (403), cross-client access (404), rate limiting, that errors do not leak internals, and the outbox (events written with the change, no event for a rejected change, retry with backoff, parallel dispatchers, duplicate delivery), bank declines, concurrent transitions, and webhooks (wrong or missing signature, tampered body, old timestamp, redelivery, concurrent redelivery).

## Trade-offs

- The SQL firewall uses "Allow Azure services" for simplicity. For production I would use a private endpoint and a VNet-integrated Container Apps environment.
- Migrations run at application start with a DDL-capable identity. For production they would run from the pipeline with a separate identity and the app would get read/write only.
- Scale-to-zero keeps the demo free but delays the first request and pauses the outbox while no replica runs.
- Entra ID is not called in tests: they use a test signing key, so the real token flow is verified by hand with docs/entra-setup.md, not in CI.
- Rate limit counters live in memory, so with several replicas the limit is per replica. A shared limiter (for example Redis) would be needed for a strict global limit.
- Tests use SQLite, production uses SQL Server. Both enforce the unique index, but concurrency details can differ; a SQL Server test run in CI is a planned improvement.
- A losing concurrent request gets `409` instead of waiting for the winner's response. This keeps the code simple; clients retry.
- Events of one payment can arrive out of order (a plain queue has no ordering guarantee across messages). Each event carries a status and a timestamp, so a consumer can ignore a stale one; Service Bus sessions would give strict order but need the Standard tier.
- The outbox table grows: processed rows should be deleted after some days. That clean-up job is not written yet.
- The consumer handler only writes a log entry. It stands in for a real downstream action such as a notification.
- The bank call happens before the status is saved. If two requests race, both may reach the bank and only one is saved. A real gateway needs its own idempotency key per operation; the fake one has no side effects.
- The idempotency record is saved only for successful creation. Validation errors are not stored, so the client can fix the request and reuse the key.

## What I would do in production

- **Network.** Private endpoints for SQL, Service Bus and Key Vault, the Container Apps environment inside a VNet, no "Allow Azure services" firewall rule, and a WAF (Front Door or API Management) in front of the public endpoint.
- **Database identity.** Migrations as a separate pipeline step with their own identity; the app identity gets read/write only, not `db_ddladmin`. A zone-redundant, non-serverless database tier instead of the free serverless one.
- **Availability.** At least two replicas across zones instead of scale-to-zero, so the first request is never slow and the outbox never pauses. Service Bus Standard or Premium with sessions when the order of events per payment matters.
- **Callers and secrets.** Federated credentials or certificates for callers instead of a client secret; a separate Entra app registration per environment; webhook secret rotation with two valid secrets during the change-over.
- **Rate limiting and quotas.** A shared store (Redis, or API Management policies) so the limit is global and not per replica, plus per-client quotas.
- **Events.** A scheduled clean-up of processed outbox rows, an alert on the age of the oldest unprocessed row and on dead-letter depth, a tool to replay dead-lettered messages, and versioned event schemas.
- **Observability.** Alerts on the 5xx rate, outbox lag and dead-letter count; a dashboard; sampling; structured logs without personal data.
- **Testing.** Run the integration tests against SQL Server (Testcontainers) in CI, load-test the concurrent-duplicate case, add contract tests for the webhook, and rehearse a Service Bus outage.
- **Delivery.** One subscription or resource group per environment, deploy on a tag with an approval step, `az deployment what-if` on pull requests, image scanning and pinning by digest, Dependabot.
- **Payment specifics.** A real bank gateway with its own idempotency key per call, daily reconciliation against the bank statement, an audit log, and no card data stored (only references), which keeps the system out of PCI card-data scope.
- **Cost.** Budgets and tags per environment; the budget alert on this demo already exists.

## Roadmap

1. ~~Skeleton, idempotency, tests, Compose~~
2. ~~Payment state machine, signed webhooks (HMAC, replay window, dedup)~~
3. ~~Entra ID authentication, roles, IDOR protection, rate limiting~~
4. ~~Outbox and Azure Service Bus worker~~
5. ~~Bicep and GitHub Actions deploy (OIDC) to Azure Container Apps~~ (deployed and verified by hand)
6. ~~Architecture diagram, "what I would do in production"~~
