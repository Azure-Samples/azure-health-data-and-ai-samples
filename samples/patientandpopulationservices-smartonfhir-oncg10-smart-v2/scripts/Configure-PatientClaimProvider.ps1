<#
    Configures a Microsoft Entra custom claims provider that adds the patient of an EHR launch to access
    tokens issued for the FHIR Resource application, as the "patient" claim.

    Creates (or reuses, the script can be run again):
      - an application registration that protects the patient claim endpoint
      - a custom authentication extension (onTokenIssuanceStart) that calls the endpoint
      - a "patient" entry in the claims mapping policy of the FHIR Resource application
      - an authentication event listener that runs the extension for the FHIR Resource application

    The listener is only created once the endpoint is deployed and enabled, because Microsoft Entra ID
    stops issuing tokens for the FHIR Resource application when the endpoint fails.

    Requires the Application Administrator (or Global Administrator) role and the Microsoft.Graph.Authentication
    PowerShell module. The script signs in to Microsoft Graph interactively, because the Azure CLI cannot be
    granted the permissions needed to manage custom authentication extensions.
    See docs/ad-apps/patient-claim-provider.md.
#>
param (
    [Parameter(Mandatory=$false)]
    [string]$FhirResourceAppId,

    # Example: https://myenv-aad-func.azurewebsites.net/api/patient-claim
    [Parameter(Mandatory=$false)]
    [string]$PatientClaimEndpoint,

    # Tenant to sign in to. Defaults to the home tenant of the account you sign in with.
    [Parameter(Mandatory=$false)]
    [string]$TenantId
)

$ErrorActionPreference = 'Stop'

$SCRIPT_PATH = Split-Path -parent $MyInvocation.MyCommand.Definition
$SAMPLE_ROOT = (Get-Item $SCRIPT_PATH).Parent.FullName
$GRAPH = "https://graph.microsoft.com/v1.0"
$GRAPH_APP_ID = "00000003-0000-0000-c000-000000000000"
$CLAIM_NAME = "patient"

function Add-PatientClaimToPolicyDefinition {
    param ([string]$Definition, [string]$ClaimName)

    $policy = $Definition | ConvertFrom-Json
    $schema = @($policy.ClaimsMappingPolicy.ClaimsSchema | Where-Object { $null -ne $_ })

    if ($schema | Where-Object { $_.Source -eq "CustomClaimsProvider" -and $_.ID -eq $ClaimName }) {
        return $null
    }

    $schema += [pscustomobject]@{ Source = "CustomClaimsProvider"; ID = $ClaimName; JwtClaimType = $ClaimName }
    $policy.ClaimsMappingPolicy | Add-Member -NotePropertyName ClaimsSchema -NotePropertyValue $schema -Force
    return ($policy | ConvertTo-Json -Depth 10 -Compress)
}

function Invoke-Graph {
    param ([string]$Method = "Get", [string]$Path, $Body)

    $request = @{ Method = $Method; Uri = "$GRAPH$Path"; OutputType = "PSObject" }
    if ($null -ne $Body) {
        $request.Body = ($Body | ConvertTo-Json -Depth 10 -Compress)
        $request.ContentType = "application/json"
    }

    Invoke-MgGraphRequest @request
}

if ([string]::IsNullOrWhiteSpace($FhirResourceAppId) -or [string]::IsNullOrWhiteSpace($PatientClaimEndpoint)) {

    Write-Host "Looking for missing parameters in the azd environment configuration...."

    $AZD_ENVIRONMENT = $(azd env get-values --cwd $SAMPLE_ROOT)
    $AZD_ENVIRONMENT | ForEach-Object {
        $name, $value = $_.split('=')
        if ([string]::IsNullOrWhiteSpace($name) -or $name.Contains('#')) {
            return
        }

        if ([string]::IsNullOrWhiteSpace($FhirResourceAppId) -and $name -eq "FhirResourceAppId") {
            $FhirResourceAppId = $value.Trim('"')
        }

        if ([string]::IsNullOrWhiteSpace($PatientClaimEndpoint) -and $name -eq "PatientClaimProviderEndpoint") {
            $PatientClaimEndpoint = $value.Trim('"')
        }
    }
}

if (-not $FhirResourceAppId) {
    Write-Error "FhirResourceAppId is not set. Exiting."
    exit 1
}

if (-not $PatientClaimEndpoint) {
    Write-Error "PatientClaimEndpoint is not set. Deploy the sample first (azd up) or pass -PatientClaimEndpoint. Exiting."
    exit 1
}

if (-not (Get-Module -ListAvailable -Name Microsoft.Graph.Authentication)) {
    Write-Error "The Microsoft.Graph.Authentication module is required. Install it with 'Install-Module Microsoft.Graph.Authentication -Scope CurrentUser'. Exiting."
    exit 1
}

$connectArguments = @{
    Scopes = @(
        "Application.ReadWrite.All",
        "AppRoleAssignment.ReadWrite.All",
        "CustomAuthenticationExtension.ReadWrite.All",
        "EventListener.ReadWrite.All",
        "Policy.Read.All",
        "Policy.ReadWrite.ApplicationConfiguration"
    )
    NoWelcome = $true
}
if ($TenantId) {
    $connectArguments.TenantId = $TenantId
}

Connect-MgGraph @connectArguments
if (-not (Get-MgContext)) {
    Write-Error "Sign-in to Microsoft Graph did not complete. Exiting."
    exit 1
}

# FHIR Resource application
$resourceApp = Invoke-Graph -Path "/applications(appId='$FhirResourceAppId')"
$resourcePrincipal = Invoke-Graph -Path "/servicePrincipals(appId='$FhirResourceAppId')"
Write-Host "FHIR Resource application: $($resourceApp.displayName) ($FhirResourceAppId)"

if ($resourceApp.api.acceptMappedClaims -ne $true) {
    Write-Error "acceptMappedClaims is not true on the FHIR Resource application. Run Configure-FhirResourceAppRegistration.ps1 first. Exiting."
    exit 1
}

# Application registration that protects the patient claim endpoint
$providerName = "$($resourceApp.displayName) Patient Claim Provider"
$endpointHost = ([Uri]$PatientClaimEndpoint).Host

$providerApp = (Invoke-Graph -Path "/applications?`$filter=displayName eq '$providerName'").value | Select-Object -First 1
if (-not $providerApp) {
    Write-Host "Creating application registration '$providerName'..."
    $providerApp = Invoke-Graph -Method Post -Path "/applications" -Body @{ displayName = $providerName; signInAudience = "AzureADMyOrg" }
}

$graphPrincipal = Invoke-Graph -Path "/servicePrincipals(appId='$GRAPH_APP_ID')?`$select=id,appRoles"
$receivePayloadRole = $graphPrincipal.appRoles | Where-Object { $_.value -eq "CustomAuthenticationExtension.Receive.Payload" }
$providerIdentifierUri = "api://$endpointHost/$($providerApp.appId)"

Invoke-Graph -Method Patch -Path "/applications/$($providerApp.id)" -Body @{
    identifierUris = @($providerIdentifierUri)
    api = @{ requestedAccessTokenVersion = 2 }
    requiredResourceAccess = @(
        @{ resourceAppId = $GRAPH_APP_ID; resourceAccess = @(@{ id = $receivePayloadRole.id; type = "Role" }) }
    )
} | Out-Null

$providerPrincipal = (Invoke-Graph -Path "/servicePrincipals?`$filter=appId eq '$($providerApp.appId)'").value | Select-Object -First 1
if (-not $providerPrincipal) {
    $providerPrincipal = Invoke-Graph -Method Post -Path "/servicePrincipals" -Body @{ appId = $providerApp.appId }
}

# Lets Microsoft Entra ID call the endpoint with a token for this application (same as "Grant permission" in the portal)
$granted = (Invoke-Graph -Path "/servicePrincipals/$($providerPrincipal.id)/appRoleAssignments").value | Where-Object { $_.appRoleId -eq $receivePayloadRole.id }
if (-not $granted) {
    Invoke-Graph -Method Post -Path "/servicePrincipals/$($providerPrincipal.id)/appRoleAssignments" -Body @{
        principalId = $providerPrincipal.id
        resourceId = $graphPrincipal.id
        appRoleId = $receivePayloadRole.id
    } | Out-Null
}

Write-Host "Patient claim provider application: $($providerApp.appId)"

# Custom authentication extension
$extensionBody = @{
    "@odata.type" = "#microsoft.graph.onTokenIssuanceStartCustomExtension"
    displayName = $providerName
    description = "Adds the patient of an EHR launch to FHIR access tokens"
    endpointConfiguration = @{ "@odata.type" = "#microsoft.graph.httpRequestEndpoint"; targetUrl = $PatientClaimEndpoint }
    authenticationConfiguration = @{ "@odata.type" = "#microsoft.graph.azureAdTokenAuthentication"; resourceId = $providerIdentifierUri }
    clientConfiguration = @{ timeoutInMilliseconds = 2000; maximumRetries = 1 }
    claimsForTokenConfiguration = @(@{ claimIdInApiResponse = $CLAIM_NAME })
}

$extension = (Invoke-Graph -Path "/identity/customAuthenticationExtensions").value | Where-Object { $_.displayName -eq $providerName } | Select-Object -First 1
if ($extension) {
    Invoke-Graph -Method Patch -Path "/identity/customAuthenticationExtensions/$($extension.id)" -Body $extensionBody | Out-Null
}
else {
    Write-Host "Creating custom authentication extension..."

    # A new application registration and its service principal can take a moment to become visible to this API.
    $notReplicated = "AppIdNotFound|ResourceIdNotFoundInIdentifierUris|PermissionNotFoundInApp|ResourceServicePrincipalNotFound"
    for ($attempt = 1; -not $extension; $attempt++) {
        try {
            $extension = Invoke-Graph -Method Post -Path "/identity/customAuthenticationExtensions" -Body $extensionBody
        }
        catch {
            if ($attempt -ge 9 -or "$_" -notmatch $notReplicated) {
                throw
            }

            Write-Host "The new application registration is not visible yet. Trying again in 10 seconds..."
            Start-Sleep -Seconds 10
        }
    }
}

# Claims mapping policy. A service principal can have one policy, so an existing one (fhirUser) is extended.
$policy = (Invoke-Graph -Path "/servicePrincipals/$($resourcePrincipal.id)/claimsMappingPolicies").value | Select-Object -First 1
if ($policy) {
    $definition = Add-PatientClaimToPolicyDefinition -Definition $policy.definition[0] -ClaimName $CLAIM_NAME
    if ($definition) {
        $appliesTo = (Invoke-Graph -Path "/policies/claimsMappingPolicies/$($policy.id)/appliesTo?`$select=id").value
        if (@($appliesTo).Count -gt 1) {
            Write-Error "Claims mapping policy '$($policy.displayName)' is also assigned to other applications. Assign a policy of its own to the FHIR Resource application, then run this script again. Exiting."
            exit 1
        }

        Write-Host "Adding the $CLAIM_NAME claim to claims mapping policy '$($policy.displayName)'..."
        Invoke-Graph -Method Patch -Path "/policies/claimsMappingPolicies/$($policy.id)" -Body @{ definition = @($definition) } | Out-Null
    }
}
else {
    $schema = @()
    $fhirUserExtension = (Invoke-Graph -Path "/applications/$($resourceApp.id)/extensionProperties").value | Where-Object { $_.name -like "*_fhirUser" } | Select-Object -First 1
    if ($fhirUserExtension) {
        $schema += @{ Source = "user"; ExtensionID = $fhirUserExtension.name; JwtClaimType = "fhirUser" }
    }

    $schema += @{ Source = "CustomClaimsProvider"; ID = $CLAIM_NAME; JwtClaimType = $CLAIM_NAME }
    $definition = @{ ClaimsMappingPolicy = @{ Version = 1; IncludeBasicClaimSet = "true"; ClaimsSchema = $schema } } | ConvertTo-Json -Depth 10 -Compress

    Write-Host "Creating a claims mapping policy for the FHIR Resource application..."
    $policy = Invoke-Graph -Method Post -Path "/policies/claimsMappingPolicies" -Body @{
        definition = @($definition)
        displayName = "$($resourceApp.displayName) claims mapping"
        isOrganizationDefault = $false
    }

    Invoke-Graph -Method Post -Path "/servicePrincipals/$($resourcePrincipal.id)/claimsMappingPolicies/`$ref" -Body @{
        "@odata.id" = "$GRAPH/policies/claimsMappingPolicies/$($policy.id)"
    } | Out-Null
}

azd env set PatientClaimProviderAppId $providerApp.appId --cwd $SAMPLE_ROOT

# Only activate once the endpoint answers. It returns 401 without a token when it is enabled and 404 when it is not.
$endpointStatus = 0
try {
    Invoke-WebRequest -Method Post -Uri $PatientClaimEndpoint -Body "{}" -ContentType "application/json" | Out-Null
}
catch {
    $endpointStatus = [int]$_.Exception.Response.StatusCode
}

if ($endpointStatus -ne 401) {
    Write-Warning "The patient claim endpoint is not enabled yet (expected HTTP 401 without a token, got $endpointStatus)."
    Write-Warning "Run 'azd up' to deploy the endpoint with PatientClaimProviderAppId, then run this script again to activate the custom claims provider."
    exit 0
}

# Authentication event listener for the FHIR Resource application
$listeners = (Invoke-Graph -Path "/identity/authenticationEventListeners").value | Where-Object {
    $_."@odata.type" -eq "#microsoft.graph.onTokenIssuanceStartListener" -and
    ($_.conditions.applications.includeApplications | Where-Object { $_.appId -eq $FhirResourceAppId })
}

$listener = $listeners | Where-Object { $_.handler.customExtension.id -eq $extension.id } | Select-Object -First 1
if (-not $listener) {
    if ($listeners) {
        Write-Error "Another token issuance start listener is already assigned to the FHIR Resource application. Remove it first. Exiting."
        exit 1
    }

    Write-Host "Creating authentication event listener..."
    Invoke-Graph -Method Post -Path "/identity/authenticationEventListeners" -Body @{
        "@odata.type" = "#microsoft.graph.onTokenIssuanceStartListener"
        conditions = @{ applications = @{ includeApplications = @(@{ appId = $FhirResourceAppId }) } }
        handler = @{
            "@odata.type" = "#microsoft.graph.onTokenIssuanceStartCustomExtensionHandler"
            customExtension = @{ id = $extension.id }
        }
    } | Out-Null
}

Write-Host "Done. Access tokens for the FHIR Resource application now include the $CLAIM_NAME claim after an EHR launch by a practitioner."
