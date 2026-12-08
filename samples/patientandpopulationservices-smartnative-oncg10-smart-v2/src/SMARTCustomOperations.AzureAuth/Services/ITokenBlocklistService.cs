// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace SMARTCustomOperations.AzureAuth.Services
{
    /// <summary>
    /// Maintains revocation state so the gateway can reject revoked tokens even though Microsoft
    /// Entra cannot natively revoke a self-contained access token. Also remembers refresh tokens the
    /// gateway issued, so only those can be revoked as opaque tokens.
    /// </summary>
    public interface ITokenBlocklistService
    {
        /// <summary>Marks the revocation key as revoked until <paramref name="expiresUtc"/>. Idempotent.</summary>
        Task BlockAsync(string revocationKey, DateTimeOffset expiresUtc);

        /// <summary>Returns true if the revocation key has been revoked.</summary>
        Task<bool> IsBlockedAsync(string revocationKey);

        /// <summary>Records a refresh token returned by the upstream IdP through this gateway.</summary>
        Task RegisterRefreshTokenAsync(string refreshToken);

        /// <summary>Returns when a refresh token issued through this gateway stops being tracked, or null if it is unknown.</summary>
        Task<DateTimeOffset?> GetRefreshTokenExpiryAsync(string refreshToken);
    }
}
