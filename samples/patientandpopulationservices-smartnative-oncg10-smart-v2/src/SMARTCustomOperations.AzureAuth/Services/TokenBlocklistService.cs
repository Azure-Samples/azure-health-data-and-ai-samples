// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Globalization;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;

namespace SMARTCustomOperations.AzureAuth.Services
{
    /// <summary>
    /// Revocation store backed by <see cref="IDistributedCache"/> so each entry expires with its token.
    /// In-memory by default; Redis-backed (shared across instances and restarts) when
    /// AZURE_CacheConnectionString is configured.
    /// </summary>
    public sealed class TokenBlocklistService : ITokenBlocklistService
    {
        // Matches Microsoft Entra's refresh-token lifetime for single-page (browser) apps.
        public static readonly TimeSpan RefreshTokenRetention = TimeSpan.FromHours(24);

        private const string RevokedPrefix = "revoked-token:";
        private const string IssuedRefreshPrefix = "issued-refresh-token:";

        private readonly IDistributedCache _cache;
        private readonly ILogger<TokenBlocklistService> _logger;

        public TokenBlocklistService(IDistributedCache cache, ILogger<TokenBlocklistService> logger)
        {
            _cache = cache;
            _logger = logger;
        }

        public async Task BlockAsync(string revocationKey, DateTimeOffset expiresUtc)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(revocationKey);

            if (expiresUtc <= DateTimeOffset.UtcNow)
            {
                return;
            }

            await _cache.SetStringAsync(
                RevokedPrefix + revocationKey,
                expiresUtc.ToString("O", CultureInfo.InvariantCulture),
                new DistributedCacheEntryOptions { AbsoluteExpiration = expiresUtc });
            _logger.LogInformation("Revocation key {RevocationKey} blocked until {ExpiresUtc}.", revocationKey, expiresUtc);
        }

        public async Task<bool> IsBlockedAsync(string revocationKey)
        {
            if (string.IsNullOrWhiteSpace(revocationKey))
            {
                return false;
            }

            try
            {
                return await _cache.GetStringAsync(RevokedPrefix + revocationKey) is not null;
            }
            catch (Exception ex)
            {
                // Fail open on cache errors (do not block legitimate traffic on a cache hiccup),
                // but log so operators can see it.
                _logger.LogWarning(ex, "Blocklist lookup failed for revocation key {RevocationKey}; treating as not blocked.", revocationKey);
                return false;
            }
        }

        public async Task RegisterRefreshTokenAsync(string refreshToken)
        {
            var expiresUtc = DateTimeOffset.UtcNow.Add(RefreshTokenRetention);
            await _cache.SetStringAsync(
                IssuedRefreshPrefix + RevocationKey.ForRefreshToken(refreshToken),
                expiresUtc.ToString("O", CultureInfo.InvariantCulture),
                new DistributedCacheEntryOptions { AbsoluteExpiration = expiresUtc });
        }

        public async Task<DateTimeOffset?> GetRefreshTokenExpiryAsync(string refreshToken)
        {
            var value = await _cache.GetStringAsync(IssuedRefreshPrefix + RevocationKey.ForRefreshToken(refreshToken));
            return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiresUtc)
                ? expiresUtc
                : null;
        }
    }
}
