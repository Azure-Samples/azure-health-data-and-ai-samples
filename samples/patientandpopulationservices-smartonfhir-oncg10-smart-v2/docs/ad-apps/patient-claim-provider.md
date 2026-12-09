> [!TIP]
> *If you encounter any issues during configuration, deployment, or testing, please refer to the [Trouble Shooting Document](../troubleshooting.md)*

> Note - Throughout this document, the term `FHIR Server` refers to either AHDS FHIR service or Azure API for FHIR, depending on the configuration or user preference.

# Patient Claim Provider (optional)

> [!IMPORTANT]
> This feature has been built and unit tested, but it has **not** been run end to end against Microsoft Entra ID or a FHIR Server. The items under [Not yet verified](#not-yet-verified) are open. Try it in a test tenant first.

## Why

The FHIR Server binds patient-level SMART scopes such as `patient/Patient.read` to one patient. It reads that patient from a `patient` claim in the access token. When a practitioner starts an app from the EHR with patient scopes, the access token carries a Practitioner `fhirUser` and no `patient` claim, so the FHIR Server cannot tell which patient the scope refers to and rejects the request with `400 Bad Request`.

Without this feature the sample returns the launch patient only in the token *response*. With it, Microsoft Entra ID also adds the launch patient to the access token as the `patient` claim.

The FHIR Server requires that the claim:

- is named exactly `patient`,
- appears once,
- holds a bare FHIR id such as `123` (not `Patient/123` and not a URL).

## How it works

Microsoft Entra ID supports a [custom claims provider](https://learn.microsoft.com/entra/identity-platform/custom-claims-provider-overview): before it issues a token it calls a REST API (the *token issuance start* event) and adds the claims the API returns, as selected by a claims mapping policy. To add claims to an *access* token, the provider is assigned to the *resource* application, which here is the FHIR Resource application.

The call from Microsoft Entra ID contains the user and the client application, but not the `launch` parameter of the authorize request. The patient therefore comes from the launch context cache this sample already keeps.

```mermaid
  sequenceDiagram
    participant App
    participant Auth Context Frontend
    participant Auth Function
    participant Microsoft Entra ID

    App ->> Auth Context Frontend: /authorize with launch (through APIM)
    Auth Context Frontend ->> Auth Function: POST /context-cache (user, client, launch)
    note over Auth Function: Stores the launch. Decides whether the patient may become a claim.
    Auth Context Frontend ->> Microsoft Entra ID: /authorize for the app
    Microsoft Entra ID ->> Auth Function: POST /api/patient-claim (user id, client app id)
    Auth Function ->> Microsoft Entra ID: claims: { patient }
    Microsoft Entra ID ->> App: access token with the patient claim
```

- `ContextCacheInputFilter` stores the launch under the user id and the client application id. It records the patient as a claim candidate only when the signed-in user's `fhirUser` is a `Practitioner` or `PractitionerRole` and the patient is a valid FHIR id.
- `PatientClaimFunction` (`/api/patient-claim` on the auth Function App) is called by Microsoft Entra ID. It validates the caller's token, looks up the launch for that user and client application, and returns the patient. It returns no claim when there is no launch, when the launch is older than `PatientClaimMaxAgeMinutes` (10 by default), or when anything goes wrong.
- A claims mapping policy on the FHIR Resource application maps the returned value to the `patient` claim.

The endpoint is disabled until `PatientClaimProviderAppId` is configured, so existing deployments do not change.

## Security considerations

- **The `launch` parameter is not signed.** In this sample it is produced by the caller (see [Simulate EHR Launch](./smart-ehr-launch-Inferno-Setup.md)). A practitioner can therefore name any patient. That is already true for the launch context this sample returns in the token response; with this feature the value also reaches the access token. A real EHR must supply the launch context from a source the user cannot change.
- **Only practitioners get the claim.** A `patient` claim takes precedence over `fhirUser` in the FHIR Server. To stop a patient from naming someone else in a forged `launch`, the claim is only issued when the user's `fhirUser` is a `Practitioner` or `PractitionerRole`. Other users, and users without a `fhirUser`, never get it.
- **The endpoint is public and validates its caller.** It accepts only tokens issued by your tenant, for the provider application, to the Microsoft Entra authentication events service (`99045fe1-7639-4a75-9d4a-577b6ca3810f`).
- **A failing endpoint blocks sign-in.** When the call fails or times out, Microsoft Entra ID does not issue a token for the FHIR Resource application at all. That affects every application and user of this FHIR Server, not only EHR launches. The setup script configures a timeout of 2 seconds and one retry. A Function App on a Consumption plan can take longer than that after being idle; use a plan that keeps an instance warm for anything beyond testing.
- **One launch per user and application.** Two simultaneous launches of the same application by the same user share one cache entry; the later one wins.

## Setup

Complete the [sample deployment](../deployment.md) first, including the FHIR Resource application and the `fhirUser` mapping.

You need:

- the Application Administrator (or Global Administrator) role;
- the `Microsoft.Graph.Authentication` PowerShell module (`Install-Module Microsoft.Graph.Authentication -Scope CurrentUser`). The scripts sign in to Microsoft Graph interactively and ask for consent to manage applications, custom authentication extensions, authentication event listeners and claims mapping policies. The Azure CLI cannot be used here, because its Microsoft Graph token cannot manage custom authentication extensions. The first sign-in adds the **Microsoft Graph Command Line Tools** enterprise application to your tenant if it is not there yet.

1. Create the custom claims provider. This registers an application for the endpoint, the custom authentication extension and the `patient` entry of the claims mapping policy. It does not switch anything on yet.

    Windows:
    ```powershell
    powershell ./scripts/Configure-PatientClaimProvider.ps1
    ```

    Mac/Linux
    ```bash
    pwsh ./scripts/Configure-PatientClaimProvider.ps1
    ```

    The script signs in to the home tenant of your account by default. To use another tenant, add `-TenantId <tenant id>`.

1. Deploy the endpoint with the application id the script saved in your environment (`PatientClaimProviderAppId`).
    ```
    azd up
    ```

1. Run the script from step 1 again. It checks that the endpoint answers and then creates the authentication event listener for the FHIR Resource application. From this point Microsoft Entra ID calls the endpoint for every token issued for the FHIR Server.

### Claims mapping policy

A service principal can have one claims mapping policy. The script adds `patient` to the policy already assigned to the FHIR Resource application (the one that maps `fhirUser`, see [Set fhirUser Claims Mapping](./set-fhir-user-mapping.md)). If there is none it creates one with both claims. If the existing policy is shared with other applications the script stops; give the FHIR Resource application a policy of its own first.

## Verify

1. Sign in as a practitioner test user through an EHR launch that requests a patient scope, for example `launch openid fhirUser patient/Patient.read`.
1. Decode the access token from the token response. It should contain one `patient` claim with the launched patient's id next to the Practitioner `fhirUser`.
1. Request the launched patient and another patient from the FHIR Server with that token.

If sign-in fails after step 3 of the setup, open **Microsoft Entra ID** → **Enterprise applications** → **Sign-in logs**, select the sign-in and look at the **Authentication Events** tab. The Function App logs `Patient claim lookup ...` and `Patient claim callout handled ...` for every call.

## Not yet verified

- Whether Microsoft Entra ID adds the claim to the **v1 access tokens** this sample uses. Microsoft's documentation tells you to set `requestedAccessTokenVersion` to `2` on the application that receives the claims. The script does not do that, because v2 tokens have a different audience, issuer and client id claim, which the FHIR Server configuration and this sample depend on.
- Whether Microsoft Entra ID calls the endpoint again when a **refresh token** is redeemed. The launch is removed from the cache when the first token response is returned, so a later call finds nothing and the refreshed token may lose the claim.
- Whether a claims mapping policy created through the portal's **Attributes & Claims** page can be extended by the script.
- Whether the FHIR Server deployed by this sample honors the claim as described above.
- Whether the token the Auth Context Frontend sends to `/context-cache` carries the `fhirUser` claim. The practitioner check depends on it; without the claim no `patient` claim is issued.

## Remove

Windows:
```powershell
powershell ./scripts/Remove-PatientClaimProvider.ps1
```

Mac/Linux
```bash
pwsh ./scripts/Remove-PatientClaimProvider.ps1
```

Then run `azd up` to disable the endpoint. The claims mapping policy and its `fhirUser` claim are kept.

**[Back to Previous Page](../deployment.md#7-create-inferno-test-applications-in-microsoft-entra-id)**
