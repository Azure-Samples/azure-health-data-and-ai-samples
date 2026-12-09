// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace SMARTCustomOperations.AzureAuth.Models
{
    /// <summary>
    /// The patient an authorization was launched for, kept so that tokens issued when the
    /// authorization is refreshed can carry the same "patient" claim.
    /// </summary>
    public class PatientClaimRecord
    {
        public string? UserId { get; set; }

        public string? ClientId { get; set; }

        public string? PatientClaim { get; set; }

        public DateTimeOffset? CreatedOn { get; set; }
    }
}
