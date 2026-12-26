using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace YARG.Leaderboards
{
    /// <summary>The configured URL, including its path prefix, identifies a provider. Each destination is enabled independently.</summary>
    [JsonConverter(typeof(SettingsConverter))]
    public sealed class LeaderboardSettings
    {
        private readonly Dictionary<Uri, string> _custom = new();
        private readonly List<Uri> _enabled = new();

        public IReadOnlyDictionary<Uri, string> CustomProviders { get; }
        public Uri OfficialProvider { get; }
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
                serializer.Serialize(writer, new { value.EnabledProviders, value.CustomProviders });
            }

            public override LeaderboardSettings ReadJson(JsonReader reader, Type objectType, LeaderboardSettings existingValue,
                bool hasExistingValue, JsonSerializer serializer)
            {
                var settings = existingValue ?? new LeaderboardSettings();
                settings._custom.Clear();
                settings._enabled.Clear();
                var data = JToken.Load(reader) as JObject;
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
                return settings;
            }
        }
    }
}
