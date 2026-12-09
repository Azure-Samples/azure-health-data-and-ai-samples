// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Microsoft.AzureHealth.DataServices.Caching;
using Microsoft.AzureHealth.DataServices.Caching.StorageProviders;
using Microsoft.Extensions.Logging;
using SMARTCustomOperations.AzureAuth.Configuration;
using SMARTCustomOperations.AzureAuth.Models;

#pragma warning disable CA1002 // Do not expose generic lists

namespace SMARTCustomOperations.AzureAuth.Services
{
    public class ContextCacheService : BaseContextAppService
    {
        private readonly ILogger<BaseContextAppService> _logger;
        private readonly bool _debug;
        private readonly string _contextAppClientId;
        private readonly IJsonObjectCache _cache;
        private readonly ICacheBackingStoreProvider _store;

        public ContextCacheService(AzureAuthOperationsConfig configuration, IJsonObjectCache cache, ICacheBackingStoreProvider store, ILogger<BaseContextAppService> logger) : base(configuration, logger)
        {
            _logger = logger;
            _debug = configuration.Debug;
            _contextAppClientId = configuration.ContextAppClientId!;
            _cache = cache;
            _store = store;
        }

        /// <summary>
        /// Cache key for a launch. Scoped to the client application when known, so launches of
        /// different apps by the same user do not overwrite each other.
        /// </summary>
        public static string GetLaunchCacheKey(string userId, string? clientId)
        {
            return string.IsNullOrEmpty(clientId) ? userId : $"{userId}:{clientId.ToLowerInvariant()}";
        }

        // Launches are read from and written to the shared store directly. The in-memory layer of IJsonObjectCache is
        // per function instance: another instance removing or replacing a launch does not update it, so it can return
        // the launch of an earlier session.
        public async Task<LaunchCacheObject> GetLaunchCacheObjectAsync(string key)
        {
            return await _store.GetAsync<LaunchCacheObject>(key);
        }

        public async Task SetLaunchCacheObjectAsync(string key, LaunchCacheObject item)
        {
            await _store.AddAsync<LaunchCacheObject>(key, item);
        }

        public async Task RemoveLaunchCacheObjectAsync(string key)
        {
            await _store.RemoveAsync(key);
        }

        public async Task<ClaimCacheObject> GetClaimCacheObjectAsync(string key)
        {
            return await _cache.GetAsync<ClaimCacheObject>(key);
        }

        public async Task SetClaimCacheObjectAsync(string key, ClaimCacheObject item)
        {
            await _cache.AddAsync<ClaimCacheObject>(key, item);
        }

        public async Task RemoveClaimCacheObjectAsync(string key)
        {
            await _cache.RemoveAsync(key);
        }
    }
}
