// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.IdentityModel.Tokens.Jwt;
using System.Security.Cryptography;
using System.Text;

namespace SMARTCustomOperations.AzureAuth.Services
{
    /// <summary>
    /// Derives stable revocation keys. Access tokens are keyed by their unique token id ("uti", or
    /// "jti"), falling back to a SHA-256 hash of the token. Refresh tokens are opaque and always keyed
    /// by hash. The same derivation is used when registering, blocking and checking a token.
    /// Claims are read without validation here, so callers must only write a revocation entry for an
    /// access token after validating it.
    /// </summary>
    public static class RevocationKey
    {
        public static string ForAccessToken(string token)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(token);

            var handler = new JwtSecurityTokenHandler();
            if (handler.CanReadToken(token))
            {
                try
                {
                    var jwt = handler.ReadJwtToken(token);
                    var id = jwt.Claims.FirstOrDefault(c => c.Type == "uti")?.Value
                          ?? jwt.Claims.FirstOrDefault(c => c.Type == "jti")?.Value;
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        return id;
                    }
                }
                catch
                {
                    // Not a parseable JWT; fall through to the hash-based key.
                }
            }

            return Hash(token);
        }

        public static string ForRefreshToken(string token)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(token);
            return Hash(token);
        }

        private static string Hash(string token)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            return "sha256:" + Convert.ToHexString(hash).ToLowerInvariant();
        }
    }
}
