# Deploying PaymentsApi to Azure

This guide creates everything in **one resource group** with infrastructure as code (`infra/main.bicep`) and deploys from GitHub Actions without any stored credentials (OpenID Connect). Commands are for PowerShell with the [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli) (`winget install Microsoft.AzureCLI`).

## What gets created

| Resource | Purpose | Cost note |
|---|---|---|
| Container Apps environment + app | runs the API image, HTTPS ingress, scales 0 to 2 replicas | Consumption plan: the first 180,000 vCPU-seconds, 360,000 GiB-seconds and 2 million requests per subscription per month are free |
| Azure SQL Database (serverless, **free offer**) | payments, idempotency keys, outbox | 100,000 vCore-seconds and 32 GB per month are free; with `AutoPause` it never bills, it pauses until next month instead |
| Service Bus namespace (Basic) + queue `payment-events` | event transport | billed per million operations; at demo volume this is cents |
| Key Vault | webhook secret | cents per month |
| Log Analytics + Application Insights | logs, requests, dependencies | daily ingestion cap of 0.2 GB so the bill cannot run away |
| User-assigned managed identity | the app's identity for SQL, Service Bus and Key Vault | free |

Container image: GitHub Container Registry (free for a public repository), not Azure Container Registry, so there is no registry bill.

Prices and free allowances change; check the Azure pricing pages and set a **budget alert** (step 8) before the first deploy.

Important consequence of the free SQL database: it only pauses when nothing touches it. The outbox dispatcher polls the database while a replica is running, so the app is configured to scale to zero (`minReplicas = 0`) and to poll every 15 seconds. Events are therefore delivered while the app is awake, and the first request after a quiet period wakes both the app and the database (a few seconds of delay). Set `minReplicas` to 1 only if you accept that the free SQL allowance will run out in about a day.

## 1. Prepare

```powershell
az login
$sub = az account show --query id -o tsv
$tenant = az account show --query tenantId -o tsv
$rg = "rg-paymentsapi"
$location = "swedencentral"   # must be open for your subscription, see Troubleshooting
az group create --name $rg --location $location
```

## 2. Identity for GitHub Actions (OIDC, no secrets)

```powershell
$appId = az ad app create --display-name "github-paymentsapi-deploy" --query appId -o tsv
az ad sp create --id $appId

@'
{
  "name": "github-main",
  "issuer": "https://token.actions.githubusercontent.com",
  "subject": "repo:DeadRipper/PaymentsApiAzure:ref:refs/heads/main",
  "audiences": ["api://AzureADTokenExchange"]
}
'@ | Set-Content federated.json
az ad app federated-credential create --id $appId --parameters federated.json
Remove-Item federated.json

$scope = "/subscriptions/$sub/resourceGroups/$rg"
az role assignment create --assignee $appId --role "Contributor" --scope $scope
az role assignment create --assignee $appId --role "User Access Administrator" --scope $scope
```

The federated credential says: only a workflow run on the `main` branch of this repository may sign in as this identity. The two roles apply to the one resource group only. "User Access Administrator" is needed because the template assigns roles to the app's managed identity.

## 3. Values the template needs

```powershell
$me = az ad signed-in-user show --query "{id:id,upn:userPrincipalName}" -o json | ConvertFrom-Json
$me.upn   # SQL_ADMIN_LOGIN
$me.id    # SQL_ADMIN_OBJECT_ID
```

You become the Entra administrator of the SQL server (there is no SQL password). Also have the two values from [entra-setup.md](entra-setup.md): the API's client id (`AUTH_AUDIENCE`) and the authority `https://login.microsoftonline.com/<tenant-id>/v2.0`.

## 4. Configure the GitHub repository

Settings → Secrets and variables → Actions.

**Variables** (not secret):

| Name | Value |
|---|---|
| `AZURE_CLIENT_ID` | `$appId` from step 2 |
| `AZURE_TENANT_ID` | `$tenant` |
| `AZURE_SUBSCRIPTION_ID` | `$sub` |
| `AZURE_RESOURCE_GROUP` | `rg-paymentsapi` |
| `AZURE_LOCATION` | region for the resources, e.g. `swedencentral` (see Troubleshooting) |
| `AUTH_AUTHORITY` | `https://login.microsoftonline.com/<tenant-id>/v2.0` |
| `AUTH_AUDIENCE` | the API app registration's client id |
| `SQL_ADMIN_LOGIN` | your UPN |
| `SQL_ADMIN_OBJECT_ID` | your object id |

**Secret:**

| Name | Value |
|---|---|
| `WEBHOOK_SECRET` | a long random string (32+ characters) |

## 5. First deployment

Actions → **Deploy to Azure** → **Run workflow**. It runs the tests, builds the image, pushes it to `ghcr.io/deadripper/paymentsapiazure`, deploys `infra/main.bicep` and then waits for `/health`.

Two things are expected on the **first** run:

1. The image package is created **private**. Azure cannot pull it. Open GitHub → your profile → Packages → `paymentsapiazure` → Package settings → Change visibility → **Public**, then run the workflow again.
2. The app starts but cannot sign in to SQL yet (step 6). The revision shows `Activation failed` and the health check returns `504` until the database user exists, so the workflow can fail at the last step. This is not a deployment error; see Troubleshooting.

## 6. Give the app access to the database (once)

The managed identity must exist as a user inside the database. Azure cannot do this from the template; run it as the SQL admin (you). In the Azure portal open the database `Payments` → **Query editor**, sign in with Entra ID (add your client IP to the server firewall when it asks), and run:

```sql
CREATE USER [id-payapi] FROM EXTERNAL PROVIDER;
ALTER ROLE db_datareader ADD MEMBER [id-payapi];
ALTER ROLE db_datawriter ADD MEMBER [id-payapi];
ALTER ROLE db_ddladmin ADD MEMBER [id-payapi];
```

`id-payapi` is the managed identity name (`id-` plus the `prefix` parameter, default `payapi`). `db_ddladmin` lets the app create its own tables on start (`Database__MigrateOnStartup`). In production, migrations would run from the pipeline with a separate identity and the app would only get read/write.

Run the workflow again (or restart the revision). The app now applies the migrations and `/health` answers.

## 7. Verify

```powershell
$fqdn = az deployment group show --resource-group $rg --name main --query properties.outputs.appFqdn.value -o tsv
curl.exe "https://$fqdn/health"
```

Then get a token as described in [entra-setup.md](entra-setup.md), create a payment, and check:

- the payment moves through `authorize` and `capture`;
- the Service Bus queue `payment-events` received messages (portal → queue → Overview), or in Application Insights → Transaction search: dependency calls to Service Bus and a log line `Payment ...: payment.captured`;
- a call without a token returns `401`.

(The deployment is named after the template file, `main`.)

## 8. Budget and clean-up

Create a budget alert before you leave it running: portal → Cost Management → Budgets → Add (for example 5 USD per month, alert at 50% and 90%).

To remove everything and stop all charges:

```powershell
az group delete --name $rg --yes
```

The Key Vault stays in a soft-deleted state for 7 days; the name cannot be reused until then (or run `az keyvault purge`).

## Troubleshooting

- **`AADSTS700213: No matching federated identity record` at `azure/login`**: GitHub now puts numeric owner and repository ids into the OIDC subject (`repo:OWNER@<owner-id>/REPO@<repo-id>:ref:refs/heads/main`). Copy the exact subject from the error text and add it as one more federated credential on the deploy app (`az ad app federated-credential create`). The old-format credential from step 2 can stay.
- **Revision shows `Activation failed` / `Deployment Progress Deadline Exceeded` and `/health` returns 504**: expected until step 6 is done, because the app cannot log in to the database. Create the SQL user, then restart the revision (`az containerapp revision restart`) or wait for the next replica start. The container log (`az containerapp logs show --type console`) shows the migrations running once the login works.
- **`RequestDisallowedByAzure` / "region is currently not accepting new customers"**: the region is closed to your subscription (`aka.ms/locationineligible`). The template deploys into `AZURE_LOCATION`, not into the resource group's region, so just change that variable. To find an open region, try creating an empty SQL server (the most restricted service) in a few candidates and delete it; on the author's subscription `swedencentral` and `polandcentral` were open, `westeurope`, `northeurope` and `germanywestcentral` were not.
- **`AuthorizationFailed` creating role assignments**: the deploy identity lacks "User Access Administrator" on the resource group (step 2).
- **App is stuck, logs show `Login failed for user`**: step 6 was not done, or the user name does not match the managed identity name.
- **`ImagePullBackOff`-like errors**: the ghcr package is still private (step 5).
- **First request is slow (several seconds)**: scale-to-zero plus a paused free database. This is the cost of staying free.
