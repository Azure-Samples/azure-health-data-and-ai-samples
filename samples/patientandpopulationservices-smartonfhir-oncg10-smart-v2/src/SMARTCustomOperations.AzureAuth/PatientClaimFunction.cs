// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Net;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;
using SMARTCustomOperations.AzureAuth.Configuration;
using SMARTCustomOperations.AzureAuth.Services;

namespace SMARTCustomOperations.AzureAuth
{
    /// <summary>
    /// REST API for a Microsoft Entra custom claims provider (onTokenIssuanceStart). Returns the patient
    /// of the user's current EHR launch so Microsoft Entra ID can add it to the access token.
    /// Microsoft Entra ID calls this endpoint directly; it is not exposed through API Management.
    /// </summary>
    public class PatientClaimFunction
    {
        private readonly AzureAuthOperationsConfig _configuration;
        private readonly IPatientClaimTokenValidator _tokenValidator;
        private readonly PatientClaimService _patientClaimService;
        private readonly ILogger _logger;

        public PatientClaimFunction(
            AzureAuthOperationsConfig configuration,
            IPatientClaimTokenValidator tokenValidator,
            PatientClaimService patientClaimService,
            ILogger<PatientClaimFunction> logger)
        {
            _configuration = configuration;
            _tokenValidator = tokenValidator;
            _patientClaimService = patientClaimService;
            _logger = logger;
        }

        [Function("PatientClaim")]
        public async Task<HttpResponseData> RunPatientClaimFunction([HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "patient-claim")] HttpRequestData req)
        {
            if (string.IsNullOrEmpty(_configuration.PatientClaimProviderAppId))
            {
                return req.CreateResponse(HttpStatusCode.NotFound);
            }

            req.Headers.TryGetValues("Authorization", out IEnumerable<string>? authorization);
            if (!await _tokenValidator.IsValidAsync(authorization?.FirstOrDefault()))
            {
                return req.CreateResponse(HttpStatusCode.Unauthorized);
            }

            using var reader = new StreamReader(req.Body);
            var claims = await _patientClaimService.GetClaimsAsync(await reader.ReadToEndAsync());

            _logger.LogInformation("Patient claim callout handled. Patient claim returned: {PatientClaimReturned}", claims.Count > 0);

            HttpResponseData response = req.CreateResponse(HttpStatusCode.OK);
            response.Headers.Add("Content-Type", "application/json");
            await response.WriteStringAsync(PatientClaimService.BuildResponse(claims));
            return response;
        }
    }
}
