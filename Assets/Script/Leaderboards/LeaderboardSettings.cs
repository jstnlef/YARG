using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace YARG.Leaderboards
{
    /// <summary>The configured URL, including its path prefix, identifies a provider. A null selection means offline.</summary>
    [JsonConverter(typeof(SettingsConverter))]
    public sealed class LeaderboardSettings
    {
        private readonly Dictionary<Uri, string> _custom = new();

        public IReadOnlyDictionary<Uri, string> CustomProviders { get; }
        public Uri OfficialProvider { get; }
        public Uri ActiveProvider { get; private set; }

        // Only the game can designate the official destination.
        public LeaderboardSettings(Uri officialProvider = null)
        {
            OfficialProvider = officialProvider == null ? null : NormalizeAddress(officialProvider);
            CustomProviders = new ReadOnlyDictionary<Uri, string>(_custom);
        }

        public void Select(Uri address)
        {
            var provider = address == null ? null : NormalizeAddress(address);
            if (provider != null && !IsConfigured(provider))
            {
                throw new ArgumentException("Select a configured provider.", nameof(address));
            }
            ActiveProvider = provider;
        }

        private bool IsConfigured(Uri address) => address == OfficialProvider || _custom.ContainsKey(address);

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

            // Changing destinations requires an explicit selection, even when the label stays the same.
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
            if (ActiveProvider == provider)
            {
                ActiveProvider = null;
            }
        }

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
                serializer.Serialize(writer, new { value.ActiveProvider, value.CustomProviders });
            }

            public override LeaderboardSettings ReadJson(JsonReader reader, Type objectType, LeaderboardSettings existingValue,
                bool hasExistingValue, JsonSerializer serializer)
            {
                var settings = existingValue ?? new LeaderboardSettings();
                settings._custom.Clear();
                var data = JToken.Load(reader) as JObject;
                // A bad destination must not reset unrelated settings or silently select a different provider.
                if (data?["CustomProviders"] is JObject providers)
                {
                    foreach (var item in providers.Properties())
                    {
                        var address = Parse(item.Name);
                        if (address != null && !settings.IsConfigured(address) &&
                            item.Value is JValue { Value: string name } && !string.IsNullOrWhiteSpace(name))
                        {
                            settings._custom.Add(address, name.Trim());
                        }
                    }
                }
                var selected = Parse((data?["ActiveProvider"] as JValue)?.Value as string);
                settings.ActiveProvider = selected != null && settings.IsConfigured(selected) ? selected : null;
                return settings;
            }

            private static Uri Parse(string text) =>
                Uri.TryCreate(text, UriKind.Absolute, out var address) ? Normalize(address) : null;
        }
    }
}
