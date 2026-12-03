# PaymentsApiAzure

[![CI](https://github.com/DeadRipper/PaymentsApiAzure/actions/workflows/ci.yml/badge.svg)](https://github.com/DeadRipper/PaymentsApiAzure/actions/workflows/ci.yml)

A payments API on .NET 10, built to be hosted on Azure Container Apps. It focuses on two things that matter in payment systems: **idempotent requests** and **secured endpoints**.

> **Status: work in progress (stage 1 of 6).** Implemented: API skeleton, EF Core + SQL Server, request idempotency with concurrency tests, Docker Compose.
> Not yet implemented: payment state machine, webhooks, Entra ID authentication, outbox/Service Bus, Azure deployment. Nothing here is deployed to Azure yet.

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

## Run locally

```bash
cp .env.example .env        # set a strong SA_PASSWORD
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

The tests run the real API against SQLite (a file database, so concurrent requests behave like separate connections). They cover replay, key reuse with a different body, per-client isolation, TTL expiry, and a race of 20 simultaneous identical requests that must create exactly one payment.

## Trade-offs

- Tests use SQLite, production uses SQL Server. Both enforce the unique index, but concurrency details can differ; a SQL Server test run in CI is a planned improvement.
- A losing concurrent request gets `409` instead of waiting for the winner's response. This keeps the code simple; clients retry.
- The idempotency record is saved only for successful creation. Validation errors are not stored, so the client can fix the request and reuse the key.

## Roadmap

1. ~~Skeleton, idempotency, tests, Compose~~ (this stage)
2. Payment state machine, signed webhooks (HMAC, replay window, dedup)
3. Entra ID authentication, roles, IDOR protection, rate limiting
4. Outbox and Azure Service Bus worker
5. Bicep and GitHub Actions deploy (OIDC) to Azure Container Apps
6. Architecture diagram, "what I would do in production"
