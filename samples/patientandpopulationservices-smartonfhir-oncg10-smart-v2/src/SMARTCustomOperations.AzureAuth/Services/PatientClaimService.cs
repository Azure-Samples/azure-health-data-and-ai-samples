// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Text.RegularExpressions;
using Microsoft.AzureHealth.DataServices.Caching;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using SMARTCustomOperations.AzureAuth.Configuration;
using SMARTCustomOperations.AzureAuth.Models;

namespace SMARTCustomOperations.AzureAuth.Services
{
    /// <summary>
    /// Resolves the "patient" access token claim for the Microsoft Entra custom claims provider
    /// (onTokenIssuanceStart) from the EHR launch context cache.
    /// </summary>
    public class PatientClaimService
    {
        public const string PatientClaimName = "patient";

        // FHIR id: letters, digits, '-' and '.', at most 64 characters.
        private static readonly Regex FhirIdRegex = new("^[A-Za-z0-9\\-\\.]{1,64}$", RegexOptions.Compiled);

        // Only these fhirUser types may launch in the context of an arbitrary patient.
        private static readonly string[] LaunchingUserTypes = { "Practitioner", "PractitionerRole" };

        private readonly IJsonObjectCache _cache;
        private readonly TimeSpan _maxAge;
        private readonly ILogger<PatientClaimService> _logger;

        public PatientClaimService(AzureAuthOperationsConfig configuration, IJsonObjectCache cache, ILogger<PatientClaimService> logger)
        {
            _cache = cache;
            _maxAge = TimeSpan.FromMinutes(configuration.PatientClaimMaxAgeMinutes);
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

                if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(clientId))
                {
                    return claims;
                }

                var cached = await _cache.GetAsync<LaunchCacheObject>(ContextCacheService.GetLaunchCacheKey(userId, clientId));

                _logger.LogInformation(
                    "Patient claim lookup for client {ClientId}, correlation id {CorrelationId}. Launch found: {LaunchFound}",
                    clientId,
                    context?.SelectToken("correlationId")?.Value<string>(),
                    cached is not null);

                if (cached?.CreatedOn is null || DateTimeOffset.UtcNow - cached.CreatedOn > _maxAge)
                {
                    return claims;
                }

                if (IsValidFhirId(cached.PatientClaim))
                {
                    claims[PatientClaimName] = cached.PatientClaim!;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not resolve the patient claim. No claim is returned.");
            }

            return claims;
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
    }
}
