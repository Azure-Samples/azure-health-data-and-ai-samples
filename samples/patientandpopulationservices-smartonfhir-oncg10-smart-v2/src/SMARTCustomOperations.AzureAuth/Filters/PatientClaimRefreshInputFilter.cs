// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Web;
using Microsoft.AzureHealth.DataServices.Clients.Headers;
using Microsoft.AzureHealth.DataServices.Filters;
using Microsoft.AzureHealth.DataServices.Pipelines;
using Microsoft.Extensions.Logging;
using SMARTCustomOperations.AzureAuth.Services;

namespace SMARTCustomOperations.AzureAuth.Filters
{
    /// <summary>
    /// Runs after <see cref="TokenInputFilter"/>. When a refresh token is about to be forwarded to
    /// Microsoft Entra ID, stages the patient recorded for it so the custom claims provider can add the
    /// "patient" claim to the refreshed access token. Does nothing unless the provider is configured.
    /// </summary>
    public sealed class PatientClaimRefreshInputFilter : IInputFilter
    {
        private readonly ILogger _logger;
        private readonly PatientClaimService _patientClaimService;
        private readonly string _id;

        public PatientClaimRefreshInputFilter(ILogger<PatientClaimRefreshInputFilter> logger, PatientClaimService patientClaimService)
        {
            _logger = logger;
            _patientClaimService = patientClaimService;
            _id = Guid.NewGuid().ToString();
        }

#pragma warning disable CS0067 // Needed to implement interface.
        public event EventHandler<FilterErrorEventArgs>? OnFilterError;
#pragma warning restore CS0067 // Needed to implement interface.

        public string Name => nameof(PatientClaimRefreshInputFilter);

        public StatusType ExecutionStatusType => StatusType.Normal;

        public string Id => _id;

        public async Task<OperationContext> ExecuteAsync(OperationContext context)
        {
            // Only execute for token requests
            var path = context.Request?.RequestUri?.LocalPath;
            if (path is null ||
                !path.Contains("token", StringComparison.InvariantCultureIgnoreCase) ||
                path.Contains("introspection", StringComparison.InvariantCultureIgnoreCase) ||
                context.Request!.Content is null)
            {
                return context;
            }

            try
            {
                var form = HttpUtility.ParseQueryString(await context.Request.Content.ReadAsStringAsync());
                if (form["grant_type"] != "refresh_token")
                {
                    return context;
                }

                // Microsoft Entra ID passes this request id to the custom claims provider as the correlation id.
                var requestId = Guid.NewGuid().ToString();
                if (await _patientClaimService.PrepareRefreshAsync(form["refresh_token"], requestId))
                {
                    context.Headers.Add(new HeaderNameValuePair(PatientClaimService.RequestIdHeaderName, requestId, CustomHeaderType.RequestStatic));
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not prepare the patient claim for a refresh. The refreshed token will not carry the claim.");
            }

            return context;
        }
    }
}
