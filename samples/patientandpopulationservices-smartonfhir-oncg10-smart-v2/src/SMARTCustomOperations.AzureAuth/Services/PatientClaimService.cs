// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AzureHealth.DataServices.Caching.StorageProviders;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using SMARTCustomOperations.AzureAuth.Configuration;
using SMARTCustomOperations.AzureAuth.Models;

namespace SMARTCustomOperations.AzureAuth.Services
{
    /// <summary>
    /// Resolves the "patient" access token claim for the Microsoft Entra custom claims provider
    /// (onTokenIssuanceStart).
    ///
    /// Microsoft Entra ID calls the provider when an authorization code is redeemed and again every time
    /// the refresh token is redeemed. The call names the user, the client application and a correlation id:
    ///  - For the code, the claim comes from the launch the context application cached for that user and client.
    ///  - For a refresh, the token endpoint looks up the patient recorded for the refresh token it is about to
    ///    forward and stages it under the request id it sends to Microsoft Entra ID, which comes back as the
    ///    correlation id of the call (<see cref="PrepareRefreshAsync"/>).
    ///
    /// Everything is read from the shared store, never from the per-instance memory cache.
    /// </summary>
    public class PatientClaimService
    {
        public const string PatientClaimName = "patient";

        // Request header whose value Microsoft Entra ID uses as the correlation id of the request.
        public const string RequestIdHeaderName = "client-request-id";

        // How long a staged refresh may be picked up by the callout. The callout happens while the refresh request is in flight.
        private static readonly TimeSpan RefreshWindow = TimeSpan.FromMinutes(2);

        // FHIR id: letters, digits, '-' and '.', at most 64 characters.
        private static readonly Regex FhirIdRegex = new("^[A-Za-z0-9\\-\\.]{1,64}$", RegexOptions.Compiled);

        // Only these fhirUser types may launch in the context of an arbitrary patient.
        private static readonly string[] LaunchingUserTypes = { "Practitioner", "PractitionerRole" };

        private readonly ICacheBackingStoreProvider _store;
        private readonly bool _enabled;
        private readonly TimeSpan _launchMaxAge;
        private readonly ILogger<PatientClaimService> _logger;

        public PatientClaimService(AzureAuthOperationsConfig configuration, ICacheBackingStoreProvider store, ILogger<PatientClaimService> logger)
        {
            _store = store;
            _enabled = !string.IsNullOrEmpty(configuration.PatientClaimProviderAppId);
            _launchMaxAge = TimeSpan.FromMinutes(configuration.PatientClaimMaxAgeMinutes);
            _logger = logger;
        }

        public static bool IsValidFhirId(string? value)
        {
            return value is not null && FhirIdRegex.IsMatch(value);
        }

        /// <summary>
        /// Decides which patient, if any, may be emitted as a claim for a launch. The launch parameter is
        /// supplied by the client and is not signed, so it is only honored for practitioner users. Other
        /// users keep being restricted by their own fhirUser.
        /// </summary>
        public static string? ResolvePatientClaim(string? fhirUser, string? launchPatient)
        {
            if (!IsValidFhirId(launchPatient) || string.IsNullOrEmpty(fhirUser))
            {
                return null;
            }

            var segments = fhirUser.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length < 2 || !LaunchingUserTypes.Contains(segments[^2], StringComparer.Ordinal))
            {
                return null;
            }

            return launchPatient;
        }

        /// <summary>
        /// Returns the claims for a token issuance start callout. Never throws: a failing callout blocks
        /// token issuance for every user of the resource application, so anything unexpected yields no claims.
        /// </summary>
        public async Task<IDictionary<string, string>> GetClaimsAsync(string calloutBody)
        {
            var claims = new Dictionary<string, string>();

            try
            {
                var context = JObject.Parse(calloutBody).SelectToken("data.authenticationContext");
                var userId = context?.SelectToken("user.id")?.Value<string>();
                var clientId = context?.SelectToken("clientServicePrincipal.appId")?.Value<string>();
                var correlationId = context?.SelectToken("correlationId")?.Value<string>();

                if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(clientId))
                {
                    return claims;
                }

                string? patient = null;
                string source = "none";

                var refresh = string.IsNullOrEmpty(correlationId) ? null : await _store.GetAsync<PatientClaimRecord>(GetRefreshKey(correlationId));
                if (refresh is not null)
                {
                    // Staged by the token endpoint for exactly this request. The user and client must still match.
                    if (IsFresh(refresh.CreatedOn, RefreshWindow) &&
                        string.Equals(refresh.UserId, userId, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(refresh.ClientId, clientId, StringComparison.OrdinalIgnoreCase))
                    {
                        patient = refresh.PatientClaim;
                        source = "refresh";
                    }
                }
                else
                {
                    var launch = await _store.GetAsync<LaunchCacheObject>(ContextCacheService.GetLaunchCacheKey(userId, clientId));
                    if (IsFresh(launch?.CreatedOn, _launchMaxAge))
                    {
                        patient = launch!.PatientClaim;
                        source = "launch";
                    }
                    else if (launch is not null)
                    {
                        // The user took longer than PatientClaimMaxAgeMinutes between starting the launch and redeeming the code.
                        source = "expired launch";
                    }
                }

                if (IsValidFhirId(patient))
                {
                    claims[PatientClaimName] = patient!;
                }

                _logger.LogInformation(
                    "Patient claim lookup for client {ClientId}, correlation id {CorrelationId}. Source: {Source}. Claim returned: {ClaimReturned}",
                    clientId,
                    correlationId,
                    source,
                    claims.Count > 0);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not resolve the patient claim. No claim is returned.");
            }

            return claims;
        }

        /// <summary>
        /// Records the patient of a launch against the refresh token issued for it.
        /// </summary>
        public async Task RememberGrantAsync(string? userId, string? clientId, string? patientClaim, string? refreshToken)
        {
            if (!_enabled || string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(refreshToken) || !IsValidFhirId(patientClaim))
            {
                return;
            }

            try
            {
                await _store.AddAsync(GetGrantKey(refreshToken), new PatientClaimRecord
                {
                    UserId = userId,
                    ClientId = clientId,
                    PatientClaim = patientClaim,
                    CreatedOn = DateTimeOffset.UtcNow,
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not record the patient claim for a refresh token. Refreshed tokens will not carry the claim.");
            }
        }

        /// <summary>
        /// Called before a refresh token is forwarded to Microsoft Entra ID. When a patient was recorded for
        /// that refresh token, stages it under the request id so the callout made during the refresh can
        /// return it. Returns true when something was staged.
        /// </summary>
        public async Task<bool> PrepareRefreshAsync(string? refreshToken, string requestId)
        {
            if (!_enabled || string.IsNullOrEmpty(refreshToken))
            {
                return false;
            }

            try
            {
                var grant = await _store.GetAsync<PatientClaimRecord>(GetGrantKey(refreshToken));
                if (grant is null || string.IsNullOrEmpty(grant.UserId) || string.IsNullOrEmpty(grant.ClientId) || !IsValidFhirId(grant.PatientClaim))
                {
                    return false;
                }

                await _store.AddAsync(GetRefreshKey(requestId), new PatientClaimRecord
                {
                    UserId = grant.UserId,
                    ClientId = grant.ClientId,
                    PatientClaim = grant.PatientClaim,
                    CreatedOn = DateTimeOffset.UtcNow,
                });

                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not stage the patient claim for a refresh. The refreshed token will not carry the claim.");
                return false;
            }
        }

        /// <summary>
        /// Removes what <see cref="PrepareRefreshAsync"/> staged, once the refresh request has been answered.
        /// </summary>
        public async Task ReleaseRefreshAsync(string? requestId)
        {
            if (!_enabled || string.IsNullOrEmpty(requestId))
            {
                return;
            }

            try
            {
                await _store.RemoveAsync(GetRefreshKey(requestId));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not remove the staged patient claim for request {RequestId}.", requestId);
            }
        }
        public static string BuildResponse(IDictionary<string, string> claims)
        {
            return new JObject
            {
                ["data"] = new JObject
                {
                    ["@odata.type"] = "microsoft.graph.onTokenIssuanceStartResponseData",
                    ["actions"] = new JArray
                    {
                        new JObject
                        {
                            ["@odata.type"] = "microsoft.graph.tokenIssuanceStart.provideClaimsForToken",
                            ["claims"] = JObject.FromObject(claims),
                        },
                    },
                },
            }.ToString(Newtonsoft.Json.Formatting.None);
        }

        // Refresh tokens are never stored, only their hash.
        private static string GetGrantKey(string refreshToken)
        {
            return "patient-claim-grant:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(refreshToken)));
        }

        private static string GetRefreshKey(string requestId)
        {
            return "patient-claim-refresh:" + requestId.ToLowerInvariant();
        }

        private static bool IsFresh(DateTimeOffset? createdOn, TimeSpan maxAge)
        {
            return createdOn is not null && DateTimeOffset.UtcNow - createdOn <= maxAge;
        }
    }
}