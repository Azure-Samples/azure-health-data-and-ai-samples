using Newtonsoft.Json;
using SMARTCustomOperations.AzureAuth.Extensions;

namespace SMARTCustomOperations.AzureAuth.Models
{
    /// <summary>
    /// Data storage object used to client launch information.
    /// </summary>
    public class LaunchCacheObject
    {
        private Dictionary<string, string>? _launchProperties;

        public string? UserId { get; set; }

        public string? Launch { get; set; }

        /// <summary>
        /// Application (client) id of the SMART app the launch is for.
        /// </summary>
        public string? ClientId { get; set; }

        /// <summary>
        /// Patient id the custom claims provider may emit as the "patient" access token claim.
        /// Always set by the server; a value supplied by the caller is overwritten.
        /// </summary>
        public string? PatientClaim { get; set; }

        /// <summary>
        /// When the launch was cached (UTC). Set by the server.
        /// </summary>
        public DateTimeOffset? CreatedOn { get; set; }

        [JsonIgnore]
        public Dictionary<string, string>? LaunchProperties { 
            get 
            {
                if (_launchProperties is not null)
                {
                    return _launchProperties;
                }

                if (Launch is not null)
                {
                    var launchDecoded = Launch.DecodeBase64();
                    if (launchDecoded is not null)
                    {
                        
                        _launchProperties = JsonConvert.DeserializeObject<Dictionary<string, string>>(launchDecoded);
                    }
                }

                return _launchProperties;
            }
        }
    }
}
