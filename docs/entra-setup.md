# Setting up Microsoft Entra ID for PaymentsApi

The API accepts access tokens from Microsoft Entra ID (the client-credentials flow: one application calls the API as itself, no user). You need two app registrations in your own tenant:

| Registration | Role |
|---|---|
| `PaymentsApi` | represents the API; defines the roles `Payments.Read` and `Payments.Write` |
| `PaymentsApi-client` | a caller (for example a test script); gets the roles and a secret |

Entra ID is free for this use. Never commit secrets, tenant ids you consider private, or tokens to the repository.

## 1. Register the API

1. Open the [Microsoft Entra admin center](https://entra.microsoft.com) → **App registrations** → **New registration**.
2. Name: `PaymentsApi`. Supported account types: **Single tenant**. Leave the redirect URI empty. Click **Register**.
3. On the overview page copy the **Application (client) ID** (call it `API_CLIENT_ID`) and the **Directory (tenant) ID** (`TENANT_ID`).
4. **Expose an API** → next to *Application ID URI* click **Add** → accept the suggested `api://<API_CLIENT_ID>` → **Save**.
5. **App roles** → **Create app role**, twice:
   - Display name `Payments.Read`, allowed member types **Applications**, value `Payments.Read`, description "Read payments".
   - Display name `Payments.Write`, allowed member types **Applications**, value `Payments.Write`, description "Create payments and change their state".
6. **Manifest** (in the new portal: *Microsoft Graph App Manifest* or the *API* section): make sure `requestedAccessTokenVersion` is `2`. With version 2 the token `aud` is the API client id and the issuer is `https://login.microsoftonline.com/<TENANT_ID>/v2.0`, which is what the API expects.

## 2. Register a caller

1. **App registrations** → **New registration** → name `PaymentsApi-client`, single tenant → **Register**. Copy its **Application (client) ID** (`CALLER_CLIENT_ID`).
2. **Certificates & secrets** → **New client secret** → copy the **Value** right away (`CALLER_SECRET`). It is shown only once.
3. **API permissions** → **Add a permission** → **My APIs** → `PaymentsApi` → **Application permissions** → tick `Payments.Read` and `Payments.Write` → **Add permissions**.
4. Click **Grant admin consent for <your tenant>** and confirm. The status column must show a green check.

## 3. Configure the API

Set these values (environment variables, `.env`, or Container App settings; never in a committed file):

| Setting | Value |
|---|---|
| `Auth__Authority` | `https://login.microsoftonline.com/<TENANT_ID>/v2.0` |
| `Auth__Audience` | `<API_CLIENT_ID>` |

For `docker compose`, put `AUTH_AUTHORITY` and `AUTH_AUDIENCE` in `.env` (see `.env.example`).

## 4. Get a token and call the API

```bash
curl -s -X POST "https://login.microsoftonline.com/<TENANT_ID>/oauth2/v2.0/token" \
  -d "grant_type=client_credentials" \
  -d "client_id=<CALLER_CLIENT_ID>" \
  -d "client_secret=<CALLER_SECRET>" \
  -d "scope=<API_CLIENT_ID>/.default"
```

The response contains `access_token`. Use it as `Authorization: Bearer <token>`.

Check the token claims (decode it locally, or on https://jwt.ms for a test tenant): `aud` = `<API_CLIENT_ID>`, `iss` ends with `/<TENANT_ID>/v2.0`, `roles` = `["Payments.Read","Payments.Write"]`, `azp` = `<CALLER_CLIENT_ID>`. The API uses `azp` as the caller identity, so each caller only sees its own payments.

## Troubleshooting

- **401 and `invalid_token`, audience**: `Auth__Audience` does not match the token `aud`. Check `requestedAccessTokenVersion` is `2` and that the token request used `scope=<API_CLIENT_ID>/.default`.
- **401, issuer**: `Auth__Authority` must contain your tenant id and end with `/v2.0`.
- **403**: the token has no `roles` claim. Admin consent was not granted, or the roles were added after the token was issued (request a new token).
- **`AADSTS7000215` when requesting a token**: wrong client secret value (you copied the secret *id* instead of the *value*).
