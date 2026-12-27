using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace YARG.Leaderboards
{
    public sealed class ProviderInfo
    {
        [JsonRequired] public string DisplayName { get; private set; }
        [JsonRequired] public string ProviderType { get; private set; }
        [JsonRequired] public string ApiVersion { get; private set; }
        [JsonRequired] public int ReplayVersion { get; private set; }
        [JsonRequired] public int EngineVersion { get; private set; }
        [JsonRequired] private ProviderCapabilities Capabilities { get; set; }
        [JsonProperty(Required = Required.DisallowNull)]
        public IReadOnlyList<string> EnginePresets { get; private set; }

        public bool SupportsBand => Capabilities.SupportsBand;
        public bool SupportsLeaderboardRead => Capabilities.SupportsLeaderboardRead;
        public bool SupportsAccounts => Capabilities.SupportsAccounts;
        public bool SupportsReplayUpload => Capabilities.SupportsReplayUpload;
        public bool SupportsReplayPublishing => Capabilities.SupportsReplayPublishing;
        public bool SupportsAccountRegistration => Capabilities.SupportsAccountRegistration;

        private sealed class ProviderCapabilities
        {
            [JsonRequired] public bool SupportsBand { get; set; }
            [JsonRequired] public bool SupportsLeaderboardRead { get; set; }
            [JsonRequired] public bool SupportsAccounts { get; set; }
            [JsonRequired] public bool SupportsReplayUpload { get; set; }
            [JsonProperty] public bool SupportsReplayPublishing { get; set; }
            [JsonRequired] public bool SupportsAccountRegistration { get; set; }
        }

        internal void Validate()
        {
            if (ApiVersion != "v1")
            {
                throw new NotSupportedException("Unsupported leaderboard API version.");
            }
            if (DisplayName.Length == 0 || ProviderType.Length == 0 || ReplayVersion < 1 || EngineVersion < 0 ||
                (!SupportsAccounts && (SupportsReplayUpload || SupportsAccountRegistration)))
            {
                throw new InvalidDataException("Invalid provider information.");
            }
            if (EnginePresets != null && (EnginePresets.Count == 0 || EnginePresets.Any(string.IsNullOrEmpty) ||
                EnginePresets.Distinct().Count() != EnginePresets.Count))
            {
                throw new InvalidDataException("Expected unique engine preset names.");
            }
            EnginePresets ??= Array.Empty<string>();
        }
    }

    public sealed class SongStatus
    {
        [JsonRequired] public bool SongEligible { get; private set; }
        [JsonRequired] public bool SubmissionAllowed { get; private set; }
        [JsonProperty(Required = Required.AllowNull)] public string SourceFamily { get; private set; }
        [JsonProperty(Required = Required.AllowNull)] public string ReasonCode { get; private set; }
        [JsonProperty] public Guid? ProfileId { get; private set; }
        [JsonProperty] public Guid? ReleaseId { get; private set; }
        [JsonProperty] public string ReleaseTag { get; private set; }

        internal bool IsValid => SubmissionAllowed
            ? SongEligible && ReasonCode == null
            : !string.IsNullOrEmpty(ReasonCode);
    }
}
