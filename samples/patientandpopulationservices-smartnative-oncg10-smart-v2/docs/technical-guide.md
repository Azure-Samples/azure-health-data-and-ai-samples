# Technical Guide

This document explains how the ONC (g)(10) SMART on FHIR v2 native sample works on top of Azure Health Data Services with Microsoft Entra ID as the identity provider. It covers the deployed components, the role of the gateway, the discovery mechanism, and the four supported SMART flows.

For step-by-step deployment, see:

- [Deploy with Microsoft Entra ID](./deployment-entra.md)

<!-- Additional identity providers: add a link to their deployment guide here once they are supported. -->

---

## 1. Architecture overview

```mermaid
flowchart LR
    subgraph Clients["SMART clients"]
        EHR["EHR launch initiator"]
        UApp["User-facing SMART app<br/>(public / confidential)"]
        BApp["Backend service client<br/>(private_key_jwt)"]
    end

    subgraph Azure["Azure subscription · resource group &lt;env&gt;-rg"]
        direction TB
        GW{{"Function App<br/>SMART gateway"}}
        Cache[("External Redis-compatible cache<br/>optional · not provisioned")]
        KV[("Key Vault<br/>backend client registrations")]
        Export[("Storage Account<br/>bulk export output")]
        FHIR[("FHIR Service")]
        Insights["App Insights<br/>+ Log Analytics"]
    end

    IdP{{"Identity Provider<br/>Microsoft Entra ID"}}

    EHR -->|launch context| GW
    UApp -->|/authorize and /token| GW
    BApp -->|backend services| GW

    GW -->|discovery| FHIR
    GW -->|/authorize and /token| IdP
    GW <-.->|cache| Cache
    GW -.->|secret + JWKS| KV
    FHIR -->|bulk export output| Export
    GW -->|authenticated export reads| Export
    GW -->|traces| Insights

    UApp -->|FHIR resources| FHIR
    BApp -->|FHIR resources| FHIR
    FHIR -->|validate token| IdP
```

| Component | Purpose |
| --- | --- |
| **Azure Health Data Services FHIR Service** | Stores FHIR resources, evaluates SMART scopes natively, and acts as the source of truth for SMART discovery. Validates incoming access tokens against the configured authority and audience. |
| **Azure Function App (SMART gateway)** | Hosts SMART endpoints (`/authorize`, `/token`, `/context-cache`, `/.well-known/*`) and translates SMART concepts into terms Microsoft Entra ID understands. The Function App uses a **system-assigned managed identity** for outbound access (FHIR, Key Vault). |
| **Storage Account, App Service Plan** | Function App runtime dependencies (Linux, dotnet-isolated 8). |
| **Application Insights + Log Analytics** | Function App observability and tracing. FHIR data-plane diagnostics require separate diagnostic settings. |
| **Redis-compatible cache (optional, externally provisioned)** | Distributed EHR launch context and revocation backing store. When absent, the gateway falls back to process-local memory. |
| **Backend Services Key Vault** | Stores SMART backend service client registrations as secrets keyed by `client_id`. |
| **Export Storage Account** | Stores FHIR Bulk Data NDJSON output. The FHIR service writes exports and the gateway reads files through managed identity. |

---

## 2. Why a gateway is needed

The FHIR Service understands SMART scopes natively (e.g. `patient/Observation.rs`, `user/*.read`) and enforces compartment access using the `fhirUser` claim. It does **not**:

- Host `/authorize` or `/token` endpoints.
- Issue or enrich tokens with SMART launch context (`patient`, `encounter`, `launch`, `fhirUser`).
- Publish a SMART discovery document tailored to the deployment's IdP.

The gateway provides exactly those capabilities:

| Concern | Microsoft Entra ID |
| --- | --- |
| **SMART scope syntax** | Entra does not understand `patient/*.rs` or `user/*.read`. The gateway translates SMART scopes into Entra application scopes on the way out and re-injects SMART scopes on the way back. |
| **Launch context** (`patient`, `encounter`, `launch`) | Not issued by Entra. The gateway caches launch context during EHR launch and merges it into the token response. |
| **Backend Services** (`private_key_jwt` + JWKS URL) | Entra does not accept the SMART self-published-JWKS confidential-client model — its asymmetric option is uploaded certificates, not `jwks_url`. The gateway validates the SMART `client_assertion` (ES384 / RS384) against the client's registered JWKS, then exchanges it for an Entra access token using a Key Vault-stored Entra client secret. |
| **Discovery** (`.well-known/smart-configuration`) | Built by the gateway, anchored on the FHIR Service. |

<!-- Additional identity providers: add a column to the table above once they are supported. -->

---

## 3. Discovery — the source of truth

There are two discovery endpoints in SMART on FHIR:

- `/.well-known/smart-configuration` — SMART-specific authorization metadata.
- `/metadata` — the FHIR capability statement.

In this sample, the FHIR Service's `.well-known/smart-configuration` is the **single source of truth** for upstream IdP endpoints. The gateway proxies it through `<FunctionBaseUrl>/.well-known/smart-configuration`, rewriting `authorization_endpoint` and `token_endpoint` to itself for the flows that need to be intercepted.

```mermaid
sequenceDiagram
    participant App as SMART App
    participant GW as SMART Gateway
    participant FHIR as FHIR Service

    App->>GW: GET /.well-known/smart-configuration
    GW->>FHIR: GET /.well-known/smart-configuration
    FHIR-->>GW: { authorization_endpoint, token_endpoint, ... }
    GW-->>App: { authorization_endpoint=GW/authorize, token_endpoint=GW/token, ... }
```

The gateway also caches the upstream discovery document so per-request token forwarding does not pay the discovery latency.

---

## 4. Endpoints reference

| Endpoint | Method | Purpose | Mode |
| --- | --- | --- | --- |
| `/.well-known/smart-configuration` | GET | SMART discovery (proxied + rewritten) | EntraId |
| `/.well-known/openid-configuration` | GET | OIDC discovery (proxied) | EntraId |
| `/api/authorize` | GET, POST | Begins SMART authorization. Translates SMART scopes/launch parameters into the upstream IdP's authorize request and redirects. POST (form-encoded) is supported for the SMART `authorize-post` capability. | EntraId |
| `/api/token` | POST | Exchanges authorization code or client credentials for an access token. Enriches the response with SMART launch context. | EntraId |
| `/api/context-cache` | POST | Validates the launch initiator token and stores launch context against the authenticated user. Returns `204 No Content`. | EntraId |
| `/api/ehr-launch` | GET | Built-in browser-based EHR launch initiator used by the sample and Inferno tests. | EntraId |
| `/api/consent-ui` | GET | Built-in Entra consent picker page. | EntraId |
| `/api/appConsentInfo` | GET, POST | Reads and narrows the authenticated user's delegated grants for the consent picker. On POST, grants are looked up server-side for the signed-in user and requesting app; client-supplied grant IDs are ignored, so a user can only change their own consent. Requires Function managed-identity Graph permissions. | EntraId |
| `/api/block-access-token` | POST | Revokes an access token or a refresh token. The body is the raw token (max 32 KB). Access tokens must pass signature, issuer, audience and lifetime validation; refresh tokens must have been issued through this gateway. Revoked access tokens are rejected with 401 on FHIR and bulk export requests, and revoked refresh tokens with 400 on `/token`. Advertised as `revocation_endpoint` in SMART discovery. Use a distributed (Redis) cache for multi-instance deployments. | EntraId |
| `/{fhir-path}` | FHIR methods | Proxies FHIR traffic, enforces the gateway token blocklist, and rewrites selected discovery and capability responses. | EntraId |
| `/Group/{id}/$export` | GET | Starts an asynchronous FHIR Bulk Data group export and forces output into a client-specific container. | EntraId |
| `/_operations/export/{id}` | GET, DELETE | Polls or cancels an export job through the gateway. | EntraId |
| `/_export/{container}/{file}` | GET | Authenticates and streams an exported NDJSON file from Blob Storage. | EntraId |

---

## 5. Configuration reference

Application settings on the Function App (set automatically by Bicep):

| Setting | Required | Description |
| --- | :---: | --- |
| `AZURE_IdpType` | ✓ | `EntraId`. |
| `AZURE_TenantId` | ✓ | Microsoft Entra tenant id. |
| `AZURE_FhirServerUrl` | ✓ | Base URL of the FHIR Service. |
| `AZURE_FhirAudience` | ✓ | Expected token audience. Defaults to `FhirServerUrl`. |
| `AZURE_FhirResourceAppId` | ✓ | Client ID of the FHIR Resource App registration. |
| `AZURE_ContextAppClientId` | optional | Client ID of the Auth Context Frontend App; when set, restricts callers of `/api/context-cache`. |
| `AZURE_CacheConnectionString` | optional | Redis-compatible connection string. Blank = in-memory cache. |
| `AZURE_BackendServiceKeyVaultStore` | backend services | Key Vault name (or vault URI) hosting backend client registrations. Empty disables backend services on the gateway. |
| `AZURE_ConsentPickerAudience` | optional | Audience used by the consent picker when acquiring its API token. Blank derives `api://<ContextAppClientId>`. |
| `AZURE_ExportStorageBlobUri` | bulk export | Blob service URI used to stream FHIR Bulk Data export files. Blank disables gateway bulk-export handling. |
| `AZURE_Debug` | optional | Defaults to `false` in Bicep, with no deployment prompt. For temporary troubleshooting, set it to `true` in the Function App's environment variables in Azure Portal and apply (restarts the app). Debug mode can expose sensitive information in responses and logs; disable it immediately afterward. Infrastructure redeployment resets it to `false`. |

`AZURE_CacheConnectionString` points to a separately provisioned service; the Bicep deployment does not create Redis.

---

## 6. Flow — EHR Launch

EHR launch begins inside an EHR session. The launch initiator authenticates the practitioner and posts the selected patient, encounter, and launch payload to the gateway. The gateway validates that the payload user matches the token user, stores the context against that authenticated user, and returns `204 No Content`. The initiator then redirects the SMART app with the launch value. During token exchange, the gateway resolves and consumes the authenticated user's cached context and merges it into the token response.

### EntraId mode

```mermaid
sequenceDiagram
    participant EHR
    participant App as SMART App
    participant GW as SMART Gateway
    participant Entra as Microsoft Entra ID
    participant FHIR as FHIR Service

    EHR->>GW: POST /api/context-cache (launch context)
    GW-->>EHR: 204 No Content
    EHR->>App: Launch URL with launch value
    App->>GW: GET /.well-known/smart-configuration
    GW-->>App: discovery (gateway endpoints)
    App->>GW: GET /api/authorize (SMART scopes + launch)
    GW->>Entra: GET /authorize (translated scopes)
    Entra-->>App: authorization code
    App->>GW: POST /api/token (code)
    GW->>Entra: POST /token (translated)
    Entra-->>GW: access_token (Entra scopes)
    GW->>GW: Resolve launch context from cache
    GW-->>App: access_token + SMART scopes + patient/encounter/launch
    App->>FHIR: GET /Patient/{id}
    FHIR-->>App: 200 OK
```

<!-- Additional identity providers: add an EHR launch sequence diagram for each one here once they are supported. -->

---

## 7. Flow — Standalone Launch

Standalone launch is for applications launched outside an EHR session — typically patient-facing apps. There is no pre-cached launch context, so the gateway relies on Entra claim mappings (and the user's selection where applicable) to populate `patient`, `fhirUser`, and similar context.

```mermaid
sequenceDiagram
    participant App as SMART App
    participant GW as SMART Gateway
    participant IdP as Microsoft Entra ID
    participant FHIR as FHIR Service

    App->>GW: GET /.well-known/smart-configuration
    GW-->>App: discovery (gateway endpoints)
    App->>GW: GET /api/authorize (SMART scopes, PKCE for public clients)
    GW->>IdP: /authorize (translated scopes)
    IdP-->>App: authorization code
    App->>GW: POST /api/token (code, code_verifier or client_secret)
    GW->>IdP: /token
    IdP-->>GW: access_token
    GW-->>App: access_token + SMART scopes + fhirUser
    App->>FHIR: GET /Patient/{me}
    FHIR-->>App: 200 OK
```

The same endpoint handles both **public clients** (PKCE, no secret) and **confidential clients with a symmetric secret**. The choice is driven by the request body (presence of `code_verifier` vs `client_secret`). Confidential clients with `private_key_jwt` use the Backend Services flow described next.

### Entra consent picker

`/api/authorize` can redirect the user to the built-in `/api/consent-ui` before continuing to Microsoft Entra. The browser acquires a token using the Auth Context Frontend App registration and calls `/api/appConsentInfo`. The gateway uses its managed identity to read the requesting application, list the authenticated user's delegated grants, and narrow those grants when the user removes scopes.

After `azd up`, run `scripts/Grant-FunctionAppGraphPermissions.ps1` so the Function App managed identity has `Application.Read.All` and `DelegatedPermissionGrant.ReadWrite.All`.

---

## 8. Flow — Backend Services

SMART v2 Backend Services use `grant_type=client_credentials` with a `client_assertion` signed by an asymmetric key the client publishes via JWKS.

### EntraId mode — gateway validates and swaps

Entra does not accept arbitrary client-published JWKS as a credential model. The gateway therefore does the SMART-side validation itself, then exchanges to Entra using a stored client secret.

```mermaid
sequenceDiagram
    participant Client as Backend Service Client
    participant GW as SMART Gateway
    participant KV as Key Vault
    participant JWKS as Client JWKS endpoint
    participant Entra as Microsoft Entra ID
    participant FHIR as FHIR Service

    Client->>GW: POST /api/token (client_credentials, client_assertion)
    GW->>KV: Get secret named <client_id>
    KV-->>GW: { value: entra_client_secret, tag: jwks_url }
    GW->>JWKS: GET <jwks_url>
    JWKS-->>GW: keys
    GW->>GW: Validate signature (ES384/RS384), iss=sub=client_id,<br/>aud=token URL, jti replay, lifetime ≤ 5 min
    GW->>Entra: POST /token (client_credentials + entra_client_secret)
    Entra-->>GW: access_token
    GW-->>Client: access_token (SMART system scopes)
    Client->>FHIR: GET /Patient
    FHIR-->>Client: 200 OK
```

<!-- Additional identity providers: add a Backend Services sequence diagram for each one here once they are supported. -->

---

## 9. Token revocation

The gateway advertises `/api/block-access-token` as the SMART `revocation_endpoint`. The caller posts the raw token (up to 32 KB); possession of the genuine token is the authorization to revoke it.

- **Access tokens** are accepted only after the gateway validates their signature, issuer, audience and lifetime. The revocation entry is keyed by the token's `uti`/`jti` and expires 5 minutes after the token does.
- **Refresh tokens** are opaque, so the gateway remembers a SHA-256 hash of every refresh token returned through its `/token` endpoint for 24 hours (Entra's refresh-token lifetime for single-page apps). Only a remembered refresh token can be revoked, and its revocation lasts until that 24-hour window ends.
- Any other input is rejected with `400` and nothing is stored.

Revoked access tokens are rejected with `401` on FHIR and bulk export requests through the gateway. Revoked refresh tokens are rejected with `400` on refresh-token grants.

Limitations:

- Revocation is enforced by the gateway, not by the upstream FHIR service or IdP. Clients that call the FHIR service directly bypass this check.
- Refresh tokens issued before this behavior was deployed, or more than 24 hours ago, cannot be revoked through the gateway. Entra can issue refresh tokens that live longer than 24 hours for non-browser apps; after 24 hours their gateway revocation also lapses.
- Revocation state is stored with `IDistributedCache`. For multi-instance deployments, configure `AZURE_CacheConnectionString` so all gateway instances share it; otherwise it is process-local and lost on restart.

---

## 10. FHIR Bulk Data group export

The deployment always creates a dedicated export storage account. For a newly created FHIR service, Bicep configures that account as the FHIR export destination, grants the FHIR managed identity write access, and grants the gateway managed identity read access.

The gateway export proxy reads export files through its managed identity:

```mermaid
sequenceDiagram
    participant Client as Backend Service Client
    participant GW as SMART Gateway
    participant FHIR as FHIR Service
    participant Blob as Export Storage

    Client->>GW: GET /Group/{id}/$export
    GW->>GW: Validate bearer token and derive client id
    GW->>FHIR: GET /Group/{id}/$export?_container={client-container}
    FHIR-->>GW: 202 + Content-Location
    GW-->>Client: 202 + gateway status URL
    FHIR->>Blob: Write NDJSON export files
    Client->>GW: GET /_operations/export/{id}
    GW->>FHIR: Poll export status
    GW-->>Client: Manifest with gateway file URLs
    Client->>GW: GET /_export/{container}/{file}
    GW->>Blob: Read with managed identity
    GW-->>Client: NDJSON stream
```

For a reused FHIR service, the deployment remains non-destructive. Configure the reused service's export storage and grant its managed identity **Storage Blob Data Contributor** manually. The gateway read role and `AZURE_ExportStorageBlobUri` are still configured by the sample deployment.

---

## 11. Resources

- [SMART App Launch v2 Implementation Guide (HL7)](https://hl7.org/fhir/smart-app-launch/)
- [SMART Backend Services](http://hl7.org/fhir/smart-app-launch/backend-services.html)
- [Azure Health Data Services FHIR Service — SMART on FHIR (proxy)](https://learn.microsoft.com/azure/healthcare-apis/fhir/smart-on-fhir)
- [Microsoft Entra ID — `acceptMappedClaims`](https://learn.microsoft.com/azure/active-directory/develop/reference-app-manifest#acceptmappedclaims-attribute)

[Back to README](../README.md)
