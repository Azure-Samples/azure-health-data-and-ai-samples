// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.IdentityModel.Tokens.Jwt;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using SMARTCustomOperations.AzureAuth.Configuration;

namespace SMARTCustomOperations.AzureAuth.Services
{
    public interface IPatientClaimTokenValidator
    {
        /// <summary>
        /// Checks that the Authorization header holds a token Microsoft Entra issued to its
        /// authentication events service for the patient claim provider application.
        /// </summary>
        Task<bool> IsValidAsync(string? authorizationHeader);
    }

    public class PatientClaimTokenValidator : IPatientClaimTokenValidator
    {
        // Application id of the Microsoft Entra authentication events service, the only allowed caller.
        public const string AuthenticationEventsServiceAppId = "99045fe1-7639-4a75-9d4a-577b6ca3810f";

        private const string BearerPrefix = "Bearer ";

        private readonly string? _audience;
        private readonly string _issuer;
        private readonly IConfigurationManager<OpenIdConnectConfiguration> _configurationManager;
        private readonly ILogger<PatientClaimTokenValidator> _logger;

        public PatientClaimTokenValidator(AzureAuthOperationsConfig configuration, ILogger<PatientClaimTokenValidator> logger)
            : this(
                  configuration,
                  new ConfigurationManager<OpenIdConnectConfiguration>(
                      $"https://login.microsoftonline.com/{configuration.TenantId}/v2.0/.well-known/openid-configuration",
                      new OpenIdConnectConfigurationRetriever()),
                  logger)
        {
        }

        public PatientClaimTokenValidator(
            AzureAuthOperationsConfig configuration,
            IConfigurationManager<OpenIdConnectConfiguration> configurationManager,
            ILogger<PatientClaimTokenValidator> logger)
        {
            _audience = configuration.PatientClaimProviderAppId;
            _issuer = $"https://login.microsoftonline.com/{configuration.TenantId}/v2.0";
            _configurationManager = configurationManager;
            _logger = logger;
        }

        public async Task<bool> IsValidAsync(string? authorizationHeader)
        {
            if (string.IsNullOrEmpty(_audience) ||
                authorizationHeader is null ||
                !authorizationHeader.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            try
            {
                OpenIdConnectConfiguration metadata = await _configurationManager.GetConfigurationAsync(CancellationToken.None);

                var parameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = _issuer,
                    ValidateAudience = true,
                    ValidAudience = _audience,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKeys = metadata.SigningKeys,
                };

                new JwtSecurityTokenHandler().ValidateToken(authorizationHeader[BearerPrefix.Length..].Trim(), parameters, out SecurityToken validated);

                var claims = ((JwtSecurityToken)validated).Claims;
                var caller = claims.FirstOrDefault(x => x.Type == "azp")?.Value ?? claims.FirstOrDefault(x => x.Type == "appid")?.Value;

                if (!string.Equals(caller, AuthenticationEventsServiceAppId, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning("Patient claim callout rejected. Unexpected calling application {Caller}.", caller);
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Patient claim callout rejected. Token validation failed.");
                return false;
            }
        }
    }
}
