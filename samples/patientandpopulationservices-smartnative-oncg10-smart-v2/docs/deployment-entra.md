# Deploy with Microsoft Entra ID

This guide walks through deploying the ONC (g)(10) SMART on FHIR v2 native sample using **Microsoft Entra ID** as the upstream authorization server. In this mode the gateway translates SMART scopes to Entra application scopes, injects SMART launch context into token responses, and provides SMART v2 Backend Services support backed by a Key Vault.

> [!TIP]
> If you encounter any issues during configuration, deployment, or testing, please refer to the [Troubleshooting Guide](./troubleshooting.md).

The deployment provisions:

- A new resource group (`<env-name>-rg`)
- An Azure Health Data Services workspace and FHIR Service *(skipped when reusing an existing FHIR service — see [Reuse mode](#reuse-mode-optional) below)*
- An Azure Function App (the SMART gateway) and its dependencies (App Service Plan, Storage, App Insights, Log Analytics)
- A Key Vault for SMART Backend Services client registrations
- A dedicated Storage Account for FHIR Bulk Data export output
- Integration with an externally provisioned Redis-compatible cache when `AZURE_CacheConnectionString` is supplied

You will also create two **Microsoft Entra App Registrations** before running `azd up`:

- **FHIR Resource App** — represents the FHIR API and carries the custom `fhirUser` claim mapping.
- **Auth Context Frontend App** — used by EHR launch initiators to deliver launch context to the gateway.

---

## 1. Prerequisites

In addition to the [common prerequisites](./deployment.md#common-prerequisites), this path needs:

- An Azure subscription with **Owner** privileges and the ability to assign Microsoft Entra ID roles.
- **Microsoft Entra ID Global Administrator** privileges (or equivalent) to:
  - Create app registrations.
  - Create Microsoft Graph directory extensions.
  - Configure Enterprise Application claim mappings.
- Two test user accounts in your Entra tenant (Patient persona and Practitioner persona) with their **object IDs** noted.

---

## 2. Sign in and create the deployment environment

From the repository root:

```powershell
az login --tenant <tenant-id>
azd auth login --tenant-id <tenant-id>
azd env new <env-name>
```

Naming rules for the environment:

- Lowercase letters and numbers only.
- 18 characters or fewer.
- Used as the prefix for all resource names.

You can switch environments with `azd env select <env-name>` and inspect the active one with `azd env list`.

---

## 3. Create the FHIR Resource App Registration

Follow the steps in [FHIR Resource App Registration](./ad-apps/fhir-resource-app-registration.md). When you are done you will have:

- A FHIR Resource App registered in your Entra tenant.
- An Application ID URI (the FHIR audience).
- A Microsoft Graph **directory extension** for the `fhirUser` attribute.
- The `FhirResourceAppId` set on the `azd` environment.

---

## 4. Create the Auth Context Frontend App Registration

Follow the steps in [Auth Context Frontend App Registration](./ad-apps/auth-context-frontend-app-registration.md). When you are done you will have:

- A second app registration (an SPA) used by EHR launch initiators to deliver launch context to the gateway.

---

## 5. Set environment values

Set the required value:

```powershell
azd env set IdpType "EntraId"
```

Optional values:

```powershell
# Only if your Entra tenant differs from the subscription tenant.
azd env set TenantId "<your-entra-tenant-id>"

# Only if you want a distributed EHR launch context cache (e.g. Azure Managed Redis).
azd env set AZURE_CacheConnectionString "<redis-connection-string>"

# Only if you want to reuse an existing AHDS FHIR service instead of creating a new one.
# See the "Reuse mode" section below for the two manual configuration steps required afterwards.
azd env set ExistingFhirServiceId "/subscriptions/<sub>/resourceGroups/<fhir-rg>/providers/Microsoft.HealthcareApis/workspaces/<ws>/fhirservices/<svc>"

# Only when UPGRADING an environment first deployed with the old backend Key Vault name.
# See the "Upgrading from a previous version" section below.
azd env set backendVaultName "<your-existing-vault-name>"
```

---

## 6. Deploy infrastructure and the Function App

```powershell
azd up
```

`azd up` will prompt for subscription, `AZURE_LOCATION`, and `IdpType` if they are not already set. The deployment provisions the resource group, FHIR Service, Function App, Key Vault, and supporting resources, then deploys the gateway code from `src/SMARTCustomOperations.AzureAuth/`.

When deployment completes, `azd` writes outputs to `.azure/<env-name>/.env`, including:

- `AZURE_RESOURCE_GROUP`
- `FhirUrl`
- `FhirAudience`
- `FhirResourceAppId`
- `FhirServiceId` — full resource id of the FHIR service (new or reused)
- `FhirResourceGroup` — RG containing the FHIR service (equal to `AZURE_RESOURCE_GROUP` in create-new mode; the reused FHIR's RG in reuse mode)
- `TenantId`
- `FunctionBaseUrl`
- `FunctionAppManagedIdentityPrincipalId`
- `BackendServiceKeyVaultName` and `BackendServiceKeyVaultUri`
- `ExportStorageAccountName` and `ExportStorageBlobUri`

The deployment sets `AZURE_Debug` to `false` by default, with no deployment prompt. For temporary troubleshooting, go to **Azure Portal → Function App → Settings → Environment variables**, set `AZURE_Debug` to `true`, and apply the change (this restarts the app). Debug mode can expose sensitive information in responses and logs; set it back to `false` immediately after troubleshooting. Subsequent infrastructure deployments reset it to `false`.

For subsequent code-only redeploys (no infrastructure changes), use:

```powershell
azd deploy auth
```

### Grant Microsoft Graph permissions to the gateway

The Entra consent picker reads application registrations and narrows per-user delegated permission grants through Microsoft Graph. Bicep does not grant these tenant-level Graph application permissions, so run the idempotent post-deployment script once for each environment:

```powershell
pwsh ./scripts/Grant-FunctionAppGraphPermissions.ps1
```

The script reads `FunctionAppManagedIdentityPrincipalId` and `TenantId` from the active `azd` environment and grants the Function App managed identity:

- `Application.Read.All`
- `DelegatedPermissionGrant.ReadWrite.All`

You must run the script while signed in with sufficient Microsoft Entra privileges to assign Microsoft Graph application roles. Verify the assignments under **Microsoft Entra ID → Enterprise applications → \<Function App managed identity\> → Permissions**.

Without these permissions, `/api/appConsentInfo` returns `403` and the built-in consent picker cannot complete.

### Reuse mode (optional)

If `ExistingFhirServiceId` was set in step 5, `azd up` **does not** touch the existing FHIR service. Three things the create-new path does automatically must therefore be done by you, one time, against the reused FHIR:

1. **Align the FHIR service audience** to your Application ID URI (the `FhirAudience` value).

   Portal: open the FHIR service → **Authentication** → set **Audience** to the `FhirAudience` value → **Save**. The **Authority** should be `https://login.microsoftonline.com/<TenantId>`.
   

2. **Grant yourself FHIR Data Contributor** on the reused FHIR service if you plan to run `Load-ProfilesData.ps1` or hit the data plane directly. Reuse mode intentionally skips this role assignment (see the note in step 7 below).

3. **Configure Bulk Data export if you want to use the group-export flow.** The deployment still creates `ExportStorageAccountName`, grants the gateway read access, and sets `AZURE_ExportStorageBlobUri`, but it does not modify the reused FHIR service.

   - Enable a system-assigned managed identity on the reused FHIR service if it does not already have one.
   - Configure the FHIR service export storage account to `ExportStorageAccountName`.
   - Grant the FHIR service managed identity **Storage Blob Data Contributor** on that storage account.

   Skip this step if bulk export is not required. Other SMART launch and token flows do not depend on it.

Everything else — the Function App, Key Vault, monitoring, and the app settings that point the gateway at `FhirUrl` / `FhirAudience` — is wired up automatically.

### Upgrading from a previous version (optional)

The backend services Key Vault name changed from `<env-name>-bk-kv` to `<nameCleanShort>-bk-kv`. If you originally deployed with the old name, pin it before redeploying so the existing vault (and its secrets) is preserved instead of a new empty one being created:

```powershell
azd env set backendVaultName "<your-existing-vault-name>"
azd up
```

Fresh deployments do not need to set this.


## 7. Add sample data and US Core resources

See [Sample Data](./sample-data.md) for the full procedure. In short, on Windows:

```powershell
powershell ./scripts/Load-ProfilesData.ps1
```

The user account running the script needs the **FHIR Data Contributor** role on the FHIR Service. The `azd up` deployment automatically grants this role to the deployer (via the `principalId` parameter) **in create-new mode only**. In [reuse mode](#reuse-mode-optional) the role is intentionally not granted — assign it manually on the reused FHIR before running the script, or skip data loading entirely if the reused FHIR already contains the data you need.

---

## 8. Map test users to the sample data

Each test user in Entra ID must have its `fhirUser` directory extension set to the matching sample data resource. Run the helper script for each test user:

```powershell
# Patient persona
powershell ./scripts/Add-FhirUserInfoToUser.ps1 -ApplicationId "<FhirResourceAppId>" -UserObjectId "<patient-test-user-object-id>" -FhirUserValue "Patient/PatientA"

# Practitioner persona
powershell ./scripts/Add-FhirUserInfoToUser.ps1 -ApplicationId "<FhirResourceAppId>" -UserObjectId "<practitioner-test-user-object-id>" -FhirUserValue "Practitioner/PractitionerC1"
```

Then assign the **FHIR SMART User** role to each test user on the FHIR Service:

1. Open the FHIR Service in the Azure Portal.
2. Go to **Access control (IAM) → Add → Add role assignment**.
3. Select role **FHIR SMART User**, assign to the test users, and save.

This role is required for the SMART scope evaluation to apply on the FHIR Service.

---

## 9. Validate the deployment

Run a few quick checks to confirm the gateway and the FHIR Service are wired up correctly:

- `GET <FunctionBaseUrl>/.well-known/smart-configuration` returns the gateway-published version of the same document.
- `GET <FunctionBaseUrl>/api/consent-ui` opens the Entra consent picker.
- `GET <FunctionBaseUrl>/api/ehr-launch` opens the built-in EHR launch initiator.

If you use Bulk Data export, also verify that the FHIR service export configuration names `ExportStorageAccountName` and that both the FHIR service and gateway managed identities have their required storage roles.

### End-to-end test with the SMART client sample app

Before running the SMART client sample app, register up to four client applications in Entra ID — one for each launch flow you want to demo:

> See [Inferno Test Applications](./ad-apps/inferno-test-app-registration.md) for step-by-step instructions covering all four launches:
>
> 1. Standalone Patient Launch — Confidential client (Web)
> 2. Standalone Patient Launch — Public client (SPA)
> 3. EHR Practitioner Launch — Confidential client (Web)
> 4. Backend Service Client (Key Vault-backed `private_key_jwt`)

Then point the SMART client sample app at this deployment to exercise all four SMART v2 launch flows — **EHR launch**, **Standalone launch**, **Backend Services**, and **Refresh**:

> **SMART Client Sample App**: [SMART Client Application](https://github.com/Azure-Samples/azure-health-data-and-ai-samples/tree/main/samples/SMART-Client-Application)

That repository documents how to:

- Configure the sample app with the **Client ID** (and secret, where applicable) of each registration above.
- Configure the sample app to point at this deployment's `FunctionBaseUrl` and `FhirUrl`.
- Drive each of the four launch flows end to end and inspect the resulting access tokens and FHIR responses.

Once the four flows succeed against your deployment, the Entra path is fully validated.

[Back to Deployment Overview](./deployment.md) · [Back to README](../README.md)
