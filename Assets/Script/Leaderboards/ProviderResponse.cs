using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YARG.Core.Song;

namespace YARG.Leaderboards
{
    public sealed class SubmissionUnavailableException : InvalidOperationException
    {
        public SongStatus Status { get; }

        internal SubmissionUnavailableException(SongStatus status) : base("Submissions are unavailable for this song.")
        {
            Status = status;
        }
    }

    public sealed class ProviderException : Exception
    {
        public HttpStatusCode Status { get; }
        public string Code { get; }
        public bool Retryable { get; }

        public IReadOnlyDictionary<string, string[]> Errors { get; }
        public TimeSpan? RetryAfter { get; }

        internal ProviderException(HttpStatusCode status, string code, bool retryable,
            IReadOnlyDictionary<string, string[]> errors = null, RetryConditionHeaderValue retryAfter = null)
            : base($"Leaderboard provider returned {(int) status} ({code}).")
        {
            Status = status;
            Code = code;
            Retryable = retryable;
            Errors = errors ?? new Dictionary<string, string[]>();
            var delay = retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow);
            RetryAfter = delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
        }
    }

    internal sealed class ProviderResponse<T>
    {
        [JsonRequired] public bool Success { get; set; }
        [JsonRequired] public T Data { get; set; }

        private sealed class Problem
        {
            [JsonRequired] public int Status { get; set; }
            [JsonRequired] public string Code { get; set; }
            [JsonRequired] public bool Retryable { get; set; }
            public Dictionary<string, string[]> Errors { get; set; }
        }

        public static T Parse(HttpStatusCode status, string body, RetryConditionHeaderValue retryAfter = null)
        {
            try
            {
                using var reader = new JsonTextReader(new StringReader(body))
                {
                    DateParseHandling = DateParseHandling.None,
                    MaxDepth = 32
                };
                // Reject duplicate keys before the serializer can overwrite a required field.
                var json = JObject.Load(reader, new JsonLoadSettings
                {
                    DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error
                });
                if (reader.Read())
                {
                    throw new InvalidDataException("Unexpected content after the provider response.");
                }

                var serializer = JsonSerializer.Create(new JsonSerializerSettings
                {
                    MetadataPropertyHandling = MetadataPropertyHandling.Ignore,
                    Converters = { new ProviderValueConverter() }
                });
                if ((int) status >= 400)
                {
                    var error = json.ToObject<Problem>(serializer);
                    if (error.Status != (int) status || error.Code.Length == 0)
                    {
                        throw new InvalidDataException("Invalid provider error.");
                    }
                    throw new ProviderException(status, error.Code, error.Retryable, error.Errors, retryAfter);
                }
                var result = json.ToObject<ProviderResponse<T>>(serializer);
                return result.Success ? result.Data : throw new InvalidDataException("Expected a successful provider response.");
            }
            catch (JsonException e)
            {
                throw new InvalidDataException("Malformed provider response.", e);
            }
        }
    }

    // Json.NET otherwise accepts quoted numbers, quoted booleans and numeric enum names.
    internal sealed class ProviderValueConverter : JsonConverter
    {
        public override bool CanConvert(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            return type.IsEnum || type.IsPrimitive || type == typeof(string) || type == typeof(HashWrapper) || type == typeof(Guid);
        }

        public override object ReadJson(JsonReader reader, Type type, object existingValue, JsonSerializer serializer)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            return reader.Value switch
            {
                null when reader.TokenType == JsonToken.Null => null,
                var value when type.IsInstanceOfType(value) => value,
                long n when type == typeof(int) && n is >= int.MinValue and <= int.MaxValue => (int) n,
                string s when type.IsEnum && Enum.IsDefined(type, s) => Enum.Parse(type, s),
                string s when type == typeof(Guid) && Guid.TryParseExact(s, "D", out var id) => id,
                string s when type == typeof(HashWrapper) && s.Length == 2 * HashWrapper.HASH_SIZE_IN_BYTES &&
                    s.All(Uri.IsHexDigit) => HashWrapper.FromString(s),
                _ => throw new JsonSerializationException($"Invalid value at {reader.Path}.")
            };
        }

        public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer) =>
            throw new NotSupportedException();
    }
}
