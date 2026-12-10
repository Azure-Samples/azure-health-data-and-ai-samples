// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;
using SMARTCustomOperations.AzureAuth.Configuration;
using SMARTCustomOperations.AzureAuth.Services;

namespace SMARTCustomOperations.AzureAuth.UnitTests.Services
{
    public class PatientClaimTokenValidatorTests
    {
        private const string TenantId = "11111111-1111-1111-1111-111111111111";
        private const string ProviderAppId = "22222222-2222-2222-2222-222222222222";
        private const string Issuer = $"https://login.microsoftonline.com/{TenantId}/v2.0";

        private static readonly RsaSecurityKey SigningKey = new(RSA.Create(2048)) { KeyId = "test-key" };

        private static PatientClaimTokenValidator CreateValidator(string? providerAppId = ProviderAppId)
        {
            var metadata = new OpenIdConnectConfiguration { Issuer = Issuer };
            metadata.SigningKeys.Add(SigningKey);

            return new PatientClaimTokenValidator(
                new AzureAuthOperationsConfig { TenantId = TenantId, PatientClaimProviderAppId = providerAppId },
                new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata),
                Substitute.For<ILogger<PatientClaimTokenValidator>>());
        }

        private static string CreateHeader(
            string issuer = Issuer,
            string audience = ProviderAppId,
            string callerClaim = "azp",
            string caller = PatientClaimTokenValidator.AuthenticationEventsServiceAppId,
            SecurityKey? key = null,
            int expiresInMinutes = 5)
        {
            var token = new JwtSecurityToken(
                issuer,
                audience,
                new[] { new Claim(callerClaim, caller) },
                DateTime.UtcNow.AddMinutes(-10),
                DateTime.UtcNow.AddMinutes(expiresInMinutes),
                new SigningCredentials(key ?? SigningKey, SecurityAlgorithms.RsaSha256));

            return "Bearer " + new JwtSecurityTokenHandler().WriteToken(token);
        }

        [Theory]
        [InlineData("azp")]
        [InlineData("appid")]
        public async Task GivenATokenIssuedToTheAuthenticationEventsService_WhenValidated_ThenItIsAccepted(string callerClaim)
        {
            Assert.True(await CreateValidator().IsValidAsync(CreateHeader(callerClaim: callerClaim)));
        }

        [Fact]
        public async Task GivenATokenForAnotherAudience_WhenValidated_ThenItIsRejected()
        {
            Assert.False(await CreateValidator().IsValidAsync(CreateHeader(audience: "33333333-3333-3333-3333-333333333333")));
        }

        [Fact]
        public async Task GivenATokenFromAnotherTenant_WhenValidated_ThenItIsRejected()
        {
            Assert.False(await CreateValidator().IsValidAsync(CreateHeader(issuer: "https://login.microsoftonline.com/44444444-4444-4444-4444-444444444444/v2.0")));
        }

        [Fact]
        public async Task GivenATokenIssuedToAnotherApplication_WhenValidated_ThenItIsRejected()
        {
            Assert.False(await CreateValidator().IsValidAsync(CreateHeader(caller: "55555555-5555-5555-5555-555555555555")));
        }

        [Fact]
        public async Task GivenATokenSignedWithAnUnknownKey_WhenValidated_ThenItIsRejected()
        {
            var otherKey = new RsaSecurityKey(RSA.Create(2048)) { KeyId = "other-key" };

            Assert.False(await CreateValidator().IsValidAsync(CreateHeader(key: otherKey)));
        }

        [Fact]
        public async Task GivenAnExpiredToken_WhenValidated_ThenItIsRejected()
        {
            Assert.False(await CreateValidator().IsValidAsync(CreateHeader(expiresInMinutes: -6)));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("Basic abc")]
        [InlineData("Bearer not-a-token")]
        public async Task GivenNoUsableBearerToken_WhenValidated_ThenItIsRejected(string? header)
        {
            Assert.False(await CreateValidator().IsValidAsync(header));
        }

        [Fact]
        public async Task GivenTheProviderIsNotConfigured_WhenValidated_ThenEverythingIsRejected()
        {
            Assert.False(await CreateValidator(providerAppId: null).IsValidAsync(CreateHeader()));
        }
    }
}
