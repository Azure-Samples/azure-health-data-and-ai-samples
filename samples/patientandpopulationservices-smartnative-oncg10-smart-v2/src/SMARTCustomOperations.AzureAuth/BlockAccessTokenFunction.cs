// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Net;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;
using SMARTCustomOperations.AzureAuth.Services;

namespace SMARTCustomOperations.AzureAuth
{
    /// <summary>
    /// Revokes (blocklists) a token. The caller POSTs the raw token in the request body. Microsoft
    /// Entra cannot natively revoke a self-contained access token, so this gateway-side blocklist
    /// provides the revocation behavior required by the SMART/ONC token revocation test.
    ///
    /// Possession of the genuine token is the authorization to revoke it. Access tokens are accepted
    /// only after signature, issuer, audience and lifetime validation; refresh tokens are accepted
    /// only if this gateway issued them. Anything else is rejected without writing to the store.
    /// </summary>
    public class BlockAccessTokenFunction
    {
        // Generous upper bound for an Entra access token; anything larger is not a token we issue.
        private const int MaxBodyChars = 32 * 1024;

        // Revocation outlives the token's exp to cover downstream validators' clock-skew tolerance.
        private static readonly TimeSpan ExpiryBuffer = TimeSpan.FromMinutes(5);

        private readonly ILogger<BlockAccessTokenFunction> _logger;
        private readonly ITokenBlocklistService _blocklist;
        private readonly IFhirAccessTokenValidator? _accessTokenValidator;

        public BlockAccessTokenFunction(
            ILogger<BlockAccessTokenFunction> logger,
            ITokenBlocklistService blocklist,
            IFhirAccessTokenValidator? accessTokenValidator = null)
        {
            _logger = logger;
            _blocklist = blocklist;
            _accessTokenValidator = accessTokenValidator;
        }

        [Function("BlockAccessToken")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "api/block-access-token")] HttpRequestData req)
        {
            var token = await ReadBoundedBodyAsync(req.Body);
            if (token is null)
            {
                return await Text(req, HttpStatusCode.RequestEntityTooLarge, "Request body is too large.");
            }

            // Allow the token to arrive either as the raw body or as a bare "Bearer <token>".
            if (token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                token = token.Substring("Bearer ".Length).Trim();
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                return await Text(req, HttpStatusCode.BadRequest, "Request body must contain the token to revoke.");
            }

            var refreshTokenExpiry = await _blocklist.GetRefreshTokenExpiryAsync(token);
            if (refreshTokenExpiry is not null)
            {
                await _blocklist.BlockAsync(RevocationKey.ForRefreshToken(token), refreshTokenExpiry.Value);
                _logger.LogInformation("Refresh token revoked.");
                return req.CreateResponse(HttpStatusCode.NoContent);
            }

            if (_accessTokenValidator is null)
            {
                return await Text(req, HttpStatusCode.BadRequest, "Token is not a valid access token or a refresh token issued by this gateway.");
            }

            FhirTokenValidationResult validated;
            try
            {
                validated = await _accessTokenValidator.ValidateAsync(token);
            }
            catch (UnauthorizedAccessException)
            {
                _logger.LogWarning("Revocation rejected: token is not a valid access token or a known refresh token.");
                return await Text(req, HttpStatusCode.BadRequest, "Token is not a valid access token or a refresh token issued by this gateway.");
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogError(ex, "Revocation failed: token signing metadata unavailable.");
                return await Text(req, HttpStatusCode.ServiceUnavailable, "Unable to validate the token right now. Try again later.");
            }

            await _blocklist.BlockAsync(RevocationKey.ForAccessToken(token), validated.ExpiresUtc.Add(ExpiryBuffer));
            _logger.LogInformation("Access token revoked for client {ClientId}.", validated.ClientId);

            // 204 No Content — matches the reference sample's revocation response.
            return req.CreateResponse(HttpStatusCode.NoContent);
        }

        // Returns the trimmed body, or null when it exceeds MaxBodyChars.
        private static async Task<string?> ReadBoundedBodyAsync(Stream body)
        {
            using var reader = new StreamReader(body);
            var buffer = new char[MaxBodyChars + 1];
            var read = 0;
            int count;
            while (read < buffer.Length && (count = await reader.ReadAsync(buffer, read, buffer.Length - read)) > 0)
            {
                read += count;
            }

            return read > MaxBodyChars ? null : new string(buffer, 0, read).Trim();
        }

        private static async Task<HttpResponseData> Text(HttpRequestData req, HttpStatusCode status, string message)
        {
            var response = req.CreateResponse(status);
            await response.WriteStringAsync(message);
            return response;
        }
    }
}
