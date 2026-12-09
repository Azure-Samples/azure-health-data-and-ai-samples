<#
    Removes the Microsoft Entra custom claims provider created by Configure-PatientClaimProvider.ps1:
    the authentication event listener, the "patient" entry of the claims mapping policy, the custom
    authentication extension and the application registration that protects the patient claim endpoint.

    The claims mapping policy itself and its other claims (fhirUser) are kept.
#>
param (
    [Parameter(Mandatory=$false)]
    [string]$FhirResourceAppId,

    # Tenant to sign in to. Defaults to the home tenant of the account you sign in with.
    [Parameter(Mandatory=$false)]
    [string]$TenantId
)

$ErrorActionPreference = 'Stop'

$SCRIPT_PATH = Split-Path -parent $MyInvocation.MyCommand.Definition
$SAMPLE_ROOT = (Get-Item $SCRIPT_PATH).Parent.FullName
$GRAPH = "https://graph.microsoft.com/v1.0"
$CLAIM_NAME = "patient"

function Remove-PatientClaimFromPolicyDefinition {
    param ([string]$Definition, [string]$ClaimName)

    $policy = $Definition | ConvertFrom-Json
    $schema = @($policy.ClaimsMappingPolicy.ClaimsSchema | Where-Object { $null -ne $_ })
    $remaining = @($schema | Where-Object { -not ($_.Source -eq "CustomClaimsProvider" -and $_.ID -eq $ClaimName) })

    if ($remaining.Count -eq $schema.Count) {
        return $null
    }

    $policy.ClaimsMappingPolicy | Add-Member -NotePropertyName ClaimsSchema -NotePropertyValue $remaining -Force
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

if ([string]::IsNullOrWhiteSpace($FhirResourceAppId)) {

    Write-Host "FhirResourceAppId parameter blank, looking in azd environment configuration...."

    $AZD_ENVIRONMENT = $(azd env get-values --cwd $SAMPLE_ROOT)
    $AZD_ENVIRONMENT | ForEach-Object {
        $name, $value = $_.split('=')
        if ([string]::IsNullOrWhiteSpace($name) -or $name.Contains('#')) {
            return
        }

        if ([string]::IsNullOrWhiteSpace($FhirResourceAppId) -and $name -eq "FhirResourceAppId") {
            $FhirResourceAppId = $value.Trim('"')
        }
    }
}

if (-not $FhirResourceAppId) {
    Write-Error "FhirResourceAppId is not set. Exiting."
    exit 1
}

if (-not (Get-Module -ListAvailable -Name Microsoft.Graph.Authentication)) {
    Write-Error "The Microsoft.Graph.Authentication module is required. Install it with 'Install-Module Microsoft.Graph.Authentication -Scope CurrentUser'. Exiting."
    exit 1
}

$connectArguments = @{
    Scopes = @(
        "Application.ReadWrite.All",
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

$resourceApp = Invoke-Graph -Path "/applications(appId='$FhirResourceAppId')"
$resourcePrincipal = Invoke-Graph -Path "/servicePrincipals(appId='$FhirResourceAppId')"
$providerName = "$($resourceApp.displayName) Patient Claim Provider"

$extension = (Invoke-Graph -Path "/identity/customAuthenticationExtensions").value | Where-Object { $_.displayName -eq $providerName } | Select-Object -First 1

# Remove the listener first so Microsoft Entra ID stops calling the endpoint.
if ($extension) {
    (Invoke-Graph -Path "/identity/authenticationEventListeners").value | Where-Object { $_.handler.customExtension.id -eq $extension.id } | ForEach-Object {
        Write-Host "Removing authentication event listener $($_.id)..."
        Invoke-Graph -Method Delete -Path "/identity/authenticationEventListeners/$($_.id)" | Out-Null
    }
}

$policy = (Invoke-Graph -Path "/servicePrincipals/$($resourcePrincipal.id)/claimsMappingPolicies").value | Select-Object -First 1
if ($policy) {
    $definition = Remove-PatientClaimFromPolicyDefinition -Definition $policy.definition[0] -ClaimName $CLAIM_NAME
    if ($definition) {
        Write-Host "Removing the $CLAIM_NAME claim from claims mapping policy '$($policy.displayName)'..."
        Invoke-Graph -Method Patch -Path "/policies/claimsMappingPolicies/$($policy.id)" -Body @{ definition = @($definition) } | Out-Null
    }
}

if ($extension) {
    Write-Host "Removing custom authentication extension..."
    Invoke-Graph -Method Delete -Path "/identity/customAuthenticationExtensions/$($extension.id)" | Out-Null
}

$providerApp = (Invoke-Graph -Path "/applications?`$filter=displayName eq '$providerName'").value | Select-Object -First 1
if ($providerApp) {
    Write-Host "Removing application registration '$providerName'..."
    Invoke-Graph -Method Delete -Path "/applications/$($providerApp.id)" | Out-Null
}

azd env set PatientClaimProviderAppId "" --cwd $SAMPLE_ROOT

Write-Host "Done. Run 'azd up' to disable the patient claim endpoint."
