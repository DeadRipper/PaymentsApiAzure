# PaymentsApiAzure

[![CI](https://github.com/DeadRipper/PaymentsApiAzure/actions/workflows/ci.yml/badge.svg)](https://github.com/DeadRipper/PaymentsApiAzure/actions/workflows/ci.yml)

A payments API on .NET 10, built to be hosted on Azure Container Apps. It focuses on two things that matter in payment systems: **idempotent requests** and **secured endpoints**.

> **Status: work in progress (stage 2 of 6).** Implemented: API skeleton, EF Core + SQL Server, request idempotency, payment state machine, signed webhooks, tests, Docker Compose.
> Not yet implemented: Entra ID authentication, outbox/Service Bus, Azure deployment. Nothing here is deployed to Azure yet. The bank is a fake sandbox; no real bank is integrated.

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

## Run locally

```bash
cp .env.example .env        # set a strong SA_PASSWORD and WEBHOOK_SECRET
docker compose up --build
curl -X POST http://localhost:8080/payments \
  -H "Content-Type: application/json" -H "X-Client-Id: demo" -H "Idempotency-Key: $(uuidgen)" \
  -d '{"amountMinor": 1500, "currency": "EUR", "reference": "order-1"}'
```

`X-Client-Id` is a temporary stand-in for authentication. It will be replaced by an Entra ID access token in stage 3.

## Tests

```bash
dotnet test
```

The tests run the real API against SQLite (a file database, so concurrent requests behave like separate connections). They cover idempotency (replay, key reuse with a different body, per-client isolation, TTL expiry, a race of 20 identical requests that must create exactly one payment), every allowed and forbidden state transition, bank declines, concurrent transitions, and webhooks (wrong or missing signature, tampered body, old timestamp, redelivery, concurrent redelivery).

## Trade-offs

- Tests use SQLite, production uses SQL Server. Both enforce the unique index, but concurrency details can differ; a SQL Server test run in CI is a planned improvement.
- A losing concurrent request gets `409` instead of waiting for the winner's response. This keeps the code simple; clients retry.
- The bank call happens before the status is saved. If two requests race, both may reach the bank and only one is saved. A real gateway needs its own idempotency key per operation; the fake one has no side effects.
- The idempotency record is saved only for successful creation. Validation errors are not stored, so the client can fix the request and reuse the key.

## Roadmap

1. ~~Skeleton, idempotency, tests, Compose~~
2. ~~Payment state machine, signed webhooks (HMAC, replay window, dedup)~~ (this stage)
3. Entra ID authentication, roles, IDOR protection, rate limiting
4. Outbox and Azure Service Bus worker
5. Bicep and GitHub Actions deploy (OIDC) to Azure Container Apps
6. Architecture diagram, "what I would do in production"
