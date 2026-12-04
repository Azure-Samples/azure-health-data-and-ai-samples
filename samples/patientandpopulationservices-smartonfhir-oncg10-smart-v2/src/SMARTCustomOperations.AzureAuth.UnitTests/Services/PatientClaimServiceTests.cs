// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using Microsoft.AzureHealth.DataServices.Caching;
using Microsoft.Extensions.Logging;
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
        private const string CacheKey = "90847c2a-e29d-4d2f-9f54-c5b4d3f26471:aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";

        private static readonly string Callout = new JObject
        {
            ["type"] = "microsoft.graph.authenticationEvent.tokenIssuanceStart",
            ["data"] = new JObject
            {
                ["authenticationContext"] = new JObject
                {
                    ["correlationId"] = "00000000-0000-0000-0000-000000000001",
                    ["clientServicePrincipal"] = new JObject { ["appId"] = ClientId },
                    ["resourceServicePrincipal"] = new JObject { ["appId"] = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb" },
                    ["user"] = new JObject { ["id"] = UserId },
                },
            },
        }.ToString();

        private readonly IJsonObjectCache _cache = Substitute.For<IJsonObjectCache>();

        private PatientClaimService CreateService() =>
            new(new AzureAuthOperationsConfig(), _cache, Substitute.For<ILogger<PatientClaimService>>());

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
            _cache.GetAsync<LaunchCacheObject>(CacheKey).Returns(new LaunchCacheObject { PatientClaim = "123", CreatedOn = DateTimeOffset.UtcNow });

            var claims = await CreateService().GetClaimsAsync(Callout);

            Assert.Equal("123", Assert.Single(claims).Value);
            Assert.Equal("patient", claims.Keys.Single());
        }

        [Fact]
        public async Task GivenNoLaunch_WhenCalledOut_ThenNoClaimIsReturned()
        {
            _cache.GetAsync<LaunchCacheObject>(Arg.Any<string>()).Returns((LaunchCacheObject)null!);

            Assert.Empty(await CreateService().GetClaimsAsync(Callout));
        }

        [Fact]
        public async Task GivenALaunchCachedForAnotherClient_WhenCalledOut_ThenNoClaimIsReturned()
        {
            _cache.GetAsync<LaunchCacheObject>(Arg.Any<string>()).Returns((LaunchCacheObject)null!);
            _cache.GetAsync<LaunchCacheObject>($"{UserId}:another-client").Returns(new LaunchCacheObject { PatientClaim = "123", CreatedOn = DateTimeOffset.UtcNow });

            Assert.Empty(await CreateService().GetClaimsAsync(Callout));
        }

        [Fact]
        public async Task GivenAnExpiredLaunch_WhenCalledOut_ThenNoClaimIsReturned()
        {
            _cache.GetAsync<LaunchCacheObject>(CacheKey).Returns(new LaunchCacheObject { PatientClaim = "123", CreatedOn = DateTimeOffset.UtcNow.AddMinutes(-11) });

            Assert.Empty(await CreateService().GetClaimsAsync(Callout));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("Patient/123")]
        public async Task GivenALaunchWithoutAValidPatientClaim_WhenCalledOut_ThenNoClaimIsReturned(string? patientClaim)
        {
            _cache.GetAsync<LaunchCacheObject>(CacheKey).Returns(new LaunchCacheObject { PatientClaim = patientClaim, CreatedOn = DateTimeOffset.UtcNow });

            Assert.Empty(await CreateService().GetClaimsAsync(Callout));
        }

        [Fact]
        public async Task GivenTheCacheFails_WhenCalledOut_ThenNoClaimIsReturnedAndNothingIsThrown()
        {
            _cache.GetAsync<LaunchCacheObject>(Arg.Any<string>()).ThrowsAsync(new TimeoutException());

            Assert.Empty(await CreateService().GetClaimsAsync(Callout));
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
    }
}
