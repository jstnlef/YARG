using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace YARG.Leaderboards
{
    /// <summary>The configured URL, including its path prefix, identifies a provider.</summary>
    [JsonConverter(typeof(SettingsConverter))]
    public sealed class LeaderboardSettings
    {
        private readonly Dictionary<Uri, string> _custom = new();
        private readonly List<Uri> _enabled = new();
        private readonly List<LeaderboardLink> _links = new();
        internal ITokenStore Tokens { get; set; } = new SystemCredentialStore();

        public IReadOnlyDictionary<Uri, string> CustomProviders { get; }
        public Uri OfficialProvider { get; }
        // This list controls browsing only. Each profile controls its own submissions.
        public ReadOnlyCollection<Uri> EnabledProviders { get; }

        // Only the game can designate the official destination.
        public LeaderboardSettings(Uri officialProvider = null)
        {
            OfficialProvider = officialProvider == null ? null : NormalizeAddress(officialProvider);
            CustomProviders = new ReadOnlyDictionary<Uri, string>(_custom);
            EnabledProviders = _enabled.AsReadOnly();
        }

        public void SetEnabled(Uri address, bool enabled)
        {
            var provider = NormalizeAddress(address);
            if (!IsConfigured(provider))
            {
                throw new ArgumentException("Expected a configured provider.", nameof(address));
            }

            if (!enabled)
            {
                _enabled.Remove(provider);
            }
            else if (!_enabled.Contains(provider))
            {
                _enabled.Add(provider);
            }
        }

        public bool IsConfigured(Uri address)
        {
            var provider = Normalize(address);
            return provider != null && (provider == OfficialProvider || _custom.ContainsKey(provider));
        }

        public int LinkedProfileCount(Uri address)
        {
            var provider = NormalizeAddress(address);
            return _links.Count(link => link.Provider == provider);
        }

        public void Add(Uri address, string name)
        {
            var provider = NormalizeAddress(address);
            if (IsConfigured(provider) || string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Expected a provider name and a unique destination.");
            }
            _custom.Add(provider, name.Trim());
        }

        public void Edit(Uri address, Uri newAddress, string name)
        {
            var previous = NormalizeAddress(address);
            if (!_custom.ContainsKey(previous) || string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Expected a saved custom provider and a name.");
            }
            if (previous == NormalizeAddress(newAddress))
            {
                _custom[previous] = name.Trim();
                return;
            }

            // Enabling a provider applies only to its original destination.
            Add(newAddress, name);
            Remove(previous);
        }

        public void Remove(Uri address)
        {
            var provider = NormalizeAddress(address);
            if (!_custom.Remove(provider))
            {
                throw new ArgumentException("Expected a saved custom provider.", nameof(address));
            }
            _enabled.Remove(provider);
            foreach (var link in _links.Where(l => l.Provider == provider).ToArray())
            {
                Unlink(link);
            }
        }

        public LeaderboardLink FindLink(Uri address, Guid profileId)
        {
            var provider = NormalizeAddress(address);
            return _links.Find(l => l.Provider == provider && l.ProfileId == profileId);
        }

        // Browsing can be off at a destination that still accepts this profile's submissions.
        public bool HasSubmissionPreferences => _links.Any(link => link.Submissions != SubmissionMode.Off);

        public List<SubmissionTarget> CaptureTargets(IReadOnlyList<Guid> profiles)
        {
            var targets = new List<SubmissionTarget>();
            foreach (var provider in _links.Select(link => link.Provider).Distinct())
            {
                var mode = GetSubmissionMode(provider, profiles);
                if (mode != SubmissionMode.Off)
                {
                    var links = profiles.Select(id => FindLink(provider, id)).ToArray();
                    bool publish = links.All(l => l?.PublishReplays == true);
                    targets.Add(new SubmissionTarget(provider, mode, links.Select(l => l?.Account.AccountId).ToArray(),
                        links.Select(l => l?.ConsentFor(publish)).ToArray(), publish));
                }
            }
            return targets;
        }

        // A guest has no saved consent. Ask before sharing a band replay with any guests.
        public SubmissionMode GetSubmissionMode(Uri address, IReadOnlyList<Guid> profiles)
        {
            if (profiles == null || profiles.Count is < 1 or > 32)
            {
                return SubmissionMode.Off;
            }

            var mode = SubmissionMode.Automatic;
            var accounts = new HashSet<string>();
            foreach (var profile in profiles)
            {
                var link = FindLink(address, profile);
                if (link == null)
                {
                    mode = SubmissionMode.Ask;
                    continue;
                }
                if (link.Submissions is not (SubmissionMode.Ask or SubmissionMode.Automatic) ||
                    !accounts.Add(link.Account.AccountId))
                {
                    return SubmissionMode.Off;
                }
                if (link.Submissions == SubmissionMode.Ask)
                {
                    mode = SubmissionMode.Ask;
                }
            }
            return accounts.Count == 0 ? SubmissionMode.Off : mode;
        }

        public async Task<LeaderboardLink> LinkAsync(Guid profileId, LeaderboardSession session,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var provider = session.Provider;
            var previous = FindLink(provider, profileId);
            if (!IsConfigured(provider) || profileId == Guid.Empty || session.IsExpired ||
                (previous != null && previous.Account.AccountId != session.Account.AccountId))
            {
                throw new InvalidOperationException("Unlink the previous account before changing identity.");
            }

            var link = new LeaderboardLink(profileId, session);
            await link.SaveAsync(Tokens);
            if (cancellationToken.IsCancellationRequested || !IsConfigured(provider) || FindLink(provider, profileId) != previous)
            {
                link.ForgetSession(Tokens);
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException("The leaderboard link changed during sign-in.");
            }
            if (previous != null)
            {
                // Renewing the same account preserves the latest choice, even if it changed during sign-in.
                link.RenewConsent(previous);
                Unlink(previous);
            }
            _links.Add(link);
            return link;
        }

        public Task<LeaderboardSession> GetSessionAsync(LeaderboardLink link) =>
            _links.Contains(link) ? link.RestoreAsync(Tokens) : Task.FromResult<LeaderboardSession>(null);

        public void ForgetSession(LeaderboardLink link) => link.ForgetSession(Tokens);

        public void Unlink(LeaderboardLink link)
        {
            if (_links.Remove(link))
            {
                link.Submissions = SubmissionMode.Off;
                link.ForgetSession(Tokens);
            }
        }

        public bool RemoveProfile(Guid profileId)
        {
            var links = _links.Where(l => l.ProfileId == profileId).ToArray();
            foreach (var link in links)
            {
                Unlink(link);
            }
            return links.Length != 0;
        }

        public static Uri ParseAddress(string text) =>
            Uri.TryCreate(text, UriKind.Absolute, out var address) ? Normalize(address) : null;

        internal static Uri NormalizeAddress(Uri address) => Normalize(address) ??
            throw new ArgumentException("Expected an HTTPS provider base URL or a loopback development URL.", nameof(address));

        private static Uri Normalize(Uri address)
        {
            if (address == null || !address.IsAbsoluteUri || address.Host.Length == 0 ||
                (address.Scheme != "https" && !(address.Scheme == "http" && address.IsLoopback)) ||
                address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0)
            {
                return null;
            }
            return Uri.TryCreate(address.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute, out var normalized) ? normalized : null;
        }

        private sealed class SettingsConverter : JsonConverter<LeaderboardSettings>
        {
            public override void WriteJson(JsonWriter writer, LeaderboardSettings value, JsonSerializer serializer)
            {
                serializer.Serialize(writer, new { value.EnabledProviders, value.CustomProviders, Links = value._links });
            }

            public override LeaderboardSettings ReadJson(JsonReader reader, Type objectType, LeaderboardSettings existingValue,
                bool hasExistingValue, JsonSerializer serializer)
            {
                var settings = existingValue ?? new LeaderboardSettings();
                settings._custom.Clear();
                settings._enabled.Clear();
                settings._links.Clear();
                // Standalone readers may still use Json.NET's default ISO date inference.
                var dateHandling = reader.DateParseHandling;
                JObject data;
                try
                {
                    reader.DateParseHandling = DateParseHandling.None;
                    data = JToken.Load(reader) as JObject;
                }
                finally
                {
                    reader.DateParseHandling = dateHandling;
                }

                // A bad destination must not reset unrelated settings or enable a different provider.
                if (data?["CustomProviders"] is JObject providers)
                {
                    foreach (var item in providers.Properties())
                    {
                        var address = ParseAddress(item.Name);
                        if (address != null && !settings.IsConfigured(address) &&
                            item.Value is JValue { Value: string name } && !string.IsNullOrWhiteSpace(name))
                        {
                            settings._custom.Add(address, name.Trim());
                        }
                    }
                }
                if (data?["EnabledProviders"] is JArray enabled)
                {
                    foreach (var item in enabled)
                    {
                        var address = ParseAddress((item as JValue)?.Value as string);
                        if (address != null && settings.IsConfigured(address))
                        {
                            settings.SetEnabled(address, true);
                        }
                    }
                }
                if (data?["Links"] is JArray links)
                {
                    foreach (var item in links.OfType<JObject>())
                    {
                        try
                        {
                            var link = item.ToObject<LeaderboardLink>();
                            if (link.IsValid && settings.IsConfigured(link.Provider) &&
                                settings.FindLink(link.Provider, link.ProfileId) == null)
                            {
                                settings._links.Add(link);
                            }
                        }
                        catch (JsonException)
                        {
                            // Ignore a malformed link without losing other profiles or settings.
                        }
                    }
                }
                return settings;
            }
        }
    }
}
