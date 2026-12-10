// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Microsoft.AzureHealth.DataServices.Caching.StorageProviders;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using SMARTCustomOperations.AzureAuth.Configuration;
using SMARTCustomOperations.AzureAuth.Models;
using SMARTCustomOperations.AzureAuth.Services;

namespace SMARTCustomOperations.AzureAuth.UnitTests.Services
{
    public class PatientClaimServiceTests
    {
        private const string UserId = "90847c2a-e29d-4d2f-9f54-c5b4d3f26471";
        private const string ClientId = "AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA";
        private const string LaunchKey = "90847c2a-e29d-4d2f-9f54-c5b4d3f26471:aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        private const string RefreshToken = "refresh-token-1";
        private const string RequestId = "00000000-0000-0000-0000-000000000002";

        private readonly InMemoryStore _store = new();

        private PatientClaimService CreateService(bool enabled = true, ICacheBackingStoreProvider? store = null) =>
            new(
                new AzureAuthOperationsConfig { PatientClaimProviderAppId = enabled ? "22222222-2222-2222-2222-222222222222" : null },
                store ?? _store,
                Substitute.For<ILogger<PatientClaimService>>());

        private static string Callout(string userId = UserId, string clientId = ClientId, string correlationId = "00000000-0000-0000-0000-000000000001") => new JObject
        {
            ["type"] = "microsoft.graph.authenticationEvent.tokenIssuanceStart",
            ["data"] = new JObject
            {
                ["authenticationContext"] = new JObject
                {
                    ["correlationId"] = correlationId,
                    ["clientServicePrincipal"] = new JObject { ["appId"] = clientId },
                    ["resourceServicePrincipal"] = new JObject { ["appId"] = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb" },
                    ["user"] = new JObject { ["id"] = userId },
                },
            },
        }.ToString();

        private Task AddLaunch(string? patientClaim, double ageMinutes = 0, string key = LaunchKey) =>
            _store.AddAsync(key, new LaunchCacheObject { PatientClaim = patientClaim, CreatedOn = DateTimeOffset.UtcNow.AddMinutes(-ageMinutes) });

        [Theory]
        [InlineData("Practitioner/abc", "123", "123")]
        [InlineData("https://fhir.example.com/Practitioner/abc", "pat-1.a", "pat-1.a")]
        [InlineData("PractitionerRole/abc", "123", "123")]
        [InlineData("Patient/123", "456", null)]
        [InlineData("RelatedPerson/abc", "123", null)]
        [InlineData("Practitioner", "123", null)]
        [InlineData(null, "123", null)]
        [InlineData("Practitioner/abc", "Patient/123", null)]
        [InlineData("Practitioner/abc", "https://fhir.example.com/Patient/123", null)]
        [InlineData("Practitioner/abc", "", null)]
        [InlineData("Practitioner/abc", null, null)]
        [InlineData("Practitioner/abc", "12345678901234567890123456789012345678901234567890123456789012345", null)]
        public void GivenAFhirUserAndLaunchPatient_WhenResolved_ThenOnlyPractitionersGetAValidPatientId(string? fhirUser, string? launchPatient, string? expected)
        {
            Assert.Equal(expected, PatientClaimService.ResolvePatientClaim(fhirUser, launchPatient));
        }

        [Fact]
        public async Task GivenAFreshLaunchForTheUserAndClient_WhenCalledOut_ThenPatientClaimIsReturned()
        {
            await AddLaunch("123");

            var claims = await CreateService().GetClaimsAsync(Callout());

            Assert.Equal("123", Assert.Single(claims).Value);
            Assert.Equal("patient", claims.Keys.Single());
        }

        [Fact]
        public async Task GivenNoLaunch_WhenCalledOut_ThenNoClaimIsReturned()
        {
            Assert.Empty(await CreateService().GetClaimsAsync(Callout()));
        }

        [Fact]
        public async Task GivenALaunchCachedForAnotherClient_WhenCalledOut_ThenNoClaimIsReturned()
        {
            await AddLaunch("123", key: $"{UserId}:another-client");

            Assert.Empty(await CreateService().GetClaimsAsync(Callout()));
        }

        [Fact]
        public async Task GivenAnExpiredLaunch_WhenCalledOut_ThenNoClaimIsReturned()
        {
            await AddLaunch("123", ageMinutes: 11);

            Assert.Empty(await CreateService().GetClaimsAsync(Callout()));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("Patient/123")]
        public async Task GivenALaunchWithoutAValidPatientClaim_WhenCalledOut_ThenNoClaimIsReturned(string? patientClaim)
        {
            await AddLaunch(patientClaim);

            Assert.Empty(await CreateService().GetClaimsAsync(Callout()));
        }

        [Fact]
        public async Task GivenTheStoreFails_WhenCalledOut_ThenNoClaimIsReturnedAndNothingIsThrown()
        {
            var failingStore = Substitute.For<ICacheBackingStoreProvider>();
            failingStore.GetAsync<PatientClaimRecord>(Arg.Any<string>()).ThrowsAsync(new TimeoutException());
            failingStore.GetAsync<LaunchCacheObject>(Arg.Any<string>()).ThrowsAsync(new TimeoutException());

            Assert.Empty(await CreateService(store: failingStore).GetClaimsAsync(Callout()));
        }

        [Theory]
        [InlineData("")]
        [InlineData("not json")]
        [InlineData("{\"data\":{}}")]
        public async Task GivenAnUnusableCalloutBody_WhenCalledOut_ThenNoClaimIsReturnedAndNothingIsThrown(string body)
        {
            Assert.Empty(await CreateService().GetClaimsAsync(body));
        }

        [Fact]
        public async Task GivenARefreshOfARememberedGrant_WhenCalledOutWithItsRequestId_ThenThePatientClaimIsReturned()
        {
            var service = CreateService();
            await service.RememberGrantAsync(UserId, ClientId, "123", RefreshToken);

            Assert.True(await service.PrepareRefreshAsync(RefreshToken, RequestId));

            Assert.Equal("123", Assert.Single(await service.GetClaimsAsync(Callout(correlationId: RequestId))).Value);
        }

        [Fact]
        public async Task GivenARefreshInFlight_WhenCalledOutForAnotherRequest_ThenNoClaimIsReturned()
        {
            var service = CreateService();
            await service.RememberGrantAsync(UserId, ClientId, "123", RefreshToken);
            await service.PrepareRefreshAsync(RefreshToken, RequestId);

            Assert.Empty(await service.GetClaimsAsync(Callout()));
        }

        [Fact]
        public async Task GivenARefreshInFlight_WhenCalledOutForAnotherUser_ThenNoClaimIsReturned()
        {
            var service = CreateService();
            await service.RememberGrantAsync(UserId, ClientId, "123", RefreshToken);
            await service.PrepareRefreshAsync(RefreshToken, RequestId);

            Assert.Empty(await service.GetClaimsAsync(Callout(userId: "11111111-1111-1111-1111-111111111111", correlationId: RequestId)));
        }

        [Fact]
        public async Task GivenARefreshInFlightAndANewLaunchForAnotherPatient_WhenCalledOutForTheRefresh_ThenTheGrantsPatientIsReturned()
        {
            var service = CreateService();
            await service.RememberGrantAsync(UserId, ClientId, "123", RefreshToken);
            await service.PrepareRefreshAsync(RefreshToken, RequestId);
            await AddLaunch("456");

            Assert.Equal("123", Assert.Single(await service.GetClaimsAsync(Callout(correlationId: RequestId))).Value);
            Assert.Equal("456", Assert.Single(await service.GetClaimsAsync(Callout())).Value);
        }

        [Fact]
        public async Task GivenARefreshThatWasAnswered_WhenCalledOutAgain_ThenNoClaimIsReturned()
        {
            var service = CreateService();
            await service.RememberGrantAsync(UserId, ClientId, "123", RefreshToken);
            await service.PrepareRefreshAsync(RefreshToken, RequestId);

            await service.ReleaseRefreshAsync(RequestId);

            Assert.Empty(await service.GetClaimsAsync(Callout(correlationId: RequestId)));
        }

        [Fact]
        public async Task GivenAnUnknownRefreshToken_WhenPrepared_ThenNothingIsStaged()
        {
            var service = CreateService();
            await service.RememberGrantAsync(UserId, ClientId, "123", RefreshToken);
            var keysBefore = _store.Keys.ToList();

            Assert.False(await service.PrepareRefreshAsync("another-refresh-token", RequestId));
            Assert.Equal(keysBefore, _store.Keys.ToList());
        }

        [Theory]
        [InlineData(null)]
        [InlineData("Patient/123")]
        public async Task GivenAnAccessTokenWithoutAValidPatientClaim_WhenGrantRemembered_ThenNothingIsStored(string? patientClaim)
        {
            await CreateService().RememberGrantAsync(UserId, ClientId, patientClaim, RefreshToken);

            Assert.Empty(_store.Keys);
        }

        [Fact]
        public async Task GivenAGrant_WhenRemembered_ThenTheRefreshTokenItselfIsNotStored()
        {
            await CreateService().RememberGrantAsync(UserId, ClientId, "123", RefreshToken);

            Assert.DoesNotContain(RefreshToken, _store.Dump());
        }

        [Fact]
        public async Task GivenTheProviderIsNotConfigured_WhenGrantRememberedAndRefreshPrepared_ThenNothingIsStored()
        {
            var service = CreateService(enabled: false);

            await service.RememberGrantAsync(UserId, ClientId, "123", RefreshToken);

            Assert.False(await service.PrepareRefreshAsync(RefreshToken, RequestId));
            Assert.Empty(_store.Keys);
        }

        [Fact]
        public void GivenAPatientClaim_WhenResponseBuilt_ThenItFollowsTheTokenIssuanceStartContract()
        {
            var response = JObject.Parse(PatientClaimService.BuildResponse(new Dictionary<string, string> { ["patient"] = "123" }));

            Assert.Equal("microsoft.graph.onTokenIssuanceStartResponseData", response["data"]!["@odata.type"]!.Value<string>());
            var action = Assert.Single((JArray)response["data"]!["actions"]!);
            Assert.Equal("microsoft.graph.tokenIssuanceStart.provideClaimsForToken", action["@odata.type"]!.Value<string>());
            Assert.Equal("123", action["claims"]!["patient"]!.Value<string>());
        }

        [Fact]
        public void GivenNoClaims_WhenResponseBuilt_ThenClaimsIsAnEmptyObject()
        {
            var response = JObject.Parse(PatientClaimService.BuildResponse(new Dictionary<string, string>()));

            Assert.Empty((JObject)response["data"]!["actions"]![0]!["claims"]!);
        }

        // Stores JSON strings, as the Redis provider of the toolkit does.
        private sealed class InMemoryStore : ICacheBackingStoreProvider
        {
            private readonly Dictionary<string, string> _items = new();

            public IEnumerable<string> Keys => _items.Keys;

            public string Dump() => string.Join("\n", _items.Select(x => x.Key + "=" + x.Value));

            public Task AddAsync<T>(string key, T value)
            {
                _items[key] = JsonConvert.SerializeObject(value);
                return Task.CompletedTask;
            }

            public Task AddAsync(string key, object value) => AddAsync<object>(key, value);

            public Task<T> GetAsync<T>(string key) =>
                Task.FromResult(_items.TryGetValue(key, out string? json) ? JsonConvert.DeserializeObject<T>(json)! : default(T)!);

            public Task<string> GetAsync(string key) => Task.FromResult(_items.TryGetValue(key, out string? json) ? json : null!);

            public Task<bool> RemoveAsync(string key) => Task.FromResult(_items.Remove(key));
        }
    }
}