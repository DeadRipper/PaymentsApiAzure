# PaymentsApiAzure

[![CI](https://github.com/DeadRipper/PaymentsApiAzure/actions/workflows/ci.yml/badge.svg)](https://github.com/DeadRipper/PaymentsApiAzure/actions/workflows/ci.yml)

A payments API on .NET 10, built to be hosted on Azure Container Apps. It focuses on two things that matter in payment systems: **idempotent requests** and **secured endpoints**.

> **Status: work in progress (stage 3 of 6).** Implemented: API skeleton, EF Core + SQL Server, request idempotency, payment state machine, signed webhooks, Entra ID authentication and authorization, rate limiting, tests, Docker Compose.
> Not yet implemented: outbox/Service Bus, Azure deployment. Nothing here is deployed to Azure yet. The bank is a fake sandbox; no real bank is integrated.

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
| Secrets | Nothing in the repository: only `.env.example`. In Azure they come from Key Vault through a managed identity (stage 5) |

## Run locally

```bash
cp .env.example .env        # set SA_PASSWORD, WEBHOOK_SECRET and the Entra ID values
docker compose up --build
```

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

The tests run the real API, with tokens signed by a test key, against SQLite (a file database, so concurrent requests behave like separate connections). They cover idempotency (replay, key reuse with a different body, per-client isolation, TTL expiry, a race of 20 identical requests that must create exactly one payment), every allowed and forbidden state transition, authentication (missing, expired, wrong issuer, audience or key), role checks (403), cross-client access (404), rate limiting, and that errors do not leak internals,, bank declines, concurrent transitions, and webhooks (wrong or missing signature, tampered body, old timestamp, redelivery, concurrent redelivery).

## Trade-offs

- Entra ID is not called in tests: they use a test signing key, so the real token flow is verified by hand with docs/entra-setup.md, not in CI.
- Rate limit counters live in memory, so with several replicas the limit is per replica. A shared limiter (for example Redis) would be needed for a strict global limit.
- Tests use SQLite, production uses SQL Server. Both enforce the unique index, but concurrency details can differ; a SQL Server test run in CI is a planned improvement.
- A losing concurrent request gets `409` instead of waiting for the winner's response. This keeps the code simple; clients retry.
- The bank call happens before the status is saved. If two requests race, both may reach the bank and only one is saved. A real gateway needs its own idempotency key per operation; the fake one has no side effects.
- The idempotency record is saved only for successful creation. Validation errors are not stored, so the client can fix the request and reuse the key.

## Roadmap

1. ~~Skeleton, idempotency, tests, Compose~~
2. ~~Payment state machine, signed webhooks (HMAC, replay window, dedup)~~
3. ~~Entra ID authentication, roles, IDOR protection, rate limiting~~ (this stage)
4. Outbox and Azure Service Bus worker
5. Bicep and GitHub Actions deploy (OIDC) to Azure Container Apps
6. Architecture diagram, "what I would do in production"
