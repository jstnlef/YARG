using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using YARG.Core.Song;

[assembly: InternalsVisibleTo("YARG.EditModeTests")]

namespace YARG.Leaderboards
{
    /// <summary>One connection per configured provider, including its URL prefix.</summary>
    public sealed class LeaderboardClient : IDisposable
    {
        private const int MAX_RESPONSE_BYTES = 2 * 1024 * 1024;
        private readonly HttpClient _http;

        public Uri BaseAddress => _http.BaseAddress;
        public ProviderInfo Provider { get; private set; }

        private LeaderboardClient(Uri address, HttpMessageHandler handler, TimeSpan timeout)
        {
            if (address == null || !address.IsAbsoluteUri || address.Host.Length == 0 ||
                (address.Scheme != "https" && !(address.Scheme == "http" && address.IsLoopback)) ||
                address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0)
            {
                throw new ArgumentException("Expected an HTTPS provider base URL or a loopback development URL.", nameof(address));
            }
            _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            {
                BaseAddress = new Uri(address.AbsoluteUri.TrimEnd('/') + "/"),
                Timeout = timeout
            };
        }

        public void Dispose() => _http.Dispose();

        public static Task<LeaderboardClient> ConnectAsync(Uri address, CancellationToken cancellationToken = default) =>
            ConnectAsync(address, null, TimeSpan.FromSeconds(15), cancellationToken);

        internal static async Task<LeaderboardClient> ConnectAsync(Uri address, HttpMessageHandler handler,
            TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            var client = new LeaderboardClient(address, handler, timeout);
            try
            {
                client.Provider = await client.GetAsync<ProviderInfo>("provider/info", cancellationToken).ConfigureAwait(false);
                client.Provider.Validate();
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        public async Task<SongStatus> GetSongStatusAsync(HashWrapper songHash, CancellationToken cancellationToken = default)
        {
            string path = $"songs/{songHash.ToString().ToLowerInvariant()}/status";
            var status = await GetAsync<SongStatus>(path, cancellationToken).ConfigureAwait(false);
            if (!status.IsValid)
            {
                throw new InvalidDataException("Inconsistent song eligibility response.");
            }
            return status;
        }

        public async Task<StandingPage> GetSoloAsync(HashWrapper songHash, SoloBoard board, string enginePreset = null,
            int limit = 25, string cursor = null, CancellationToken cancellationToken = default)
        {
            string query = $"gameMode={board.GameMode}&instrument={board.Instrument}&difficulty={board.Difficulty}";
            if (board.VocalSelection.HasValue)
            {
                query += $"&vocalSelection={board.VocalSelection}";
            }
            if (enginePreset != null)
            {
                if (!Provider.EnginePresets.Contains(enginePreset))
                {
                    throw new ArgumentException("Unknown engine preset.", nameof(enginePreset));
                }
                query += "&enginePreset=" + Uri.EscapeDataString(enginePreset);
            }

            string path = BoardPath(songHash, "solo", limit, cursor, query);
            var page = await GetAsync<StandingPage>(path, cancellationToken).ConfigureAwait(false);
            page.Validate(songHash, limit, board, enginePreset ?? Provider.EnginePresets.FirstOrDefault());
            return page;
        }

        public async Task<StandingPage> GetBandAsync(HashWrapper songHash, int limit = 25, string cursor = null,
            CancellationToken cancellationToken = default)
        {
            if (!Provider.SupportsBand)
            {
                throw new NotSupportedException("This provider does not support bands.");
            }
            string path = BoardPath(songHash, "band", limit, cursor);
            var page = await GetAsync<StandingPage>(path, cancellationToken).ConfigureAwait(false);
            page.Validate(songHash, limit);
            return page;
        }

        private string BoardPath(HashWrapper songHash, string board, int limit, string cursor, string filters = null)
        {
            if (!Provider.SupportsLeaderboardRead)
            {
                throw new NotSupportedException("This provider does not support the requested leaderboard.");
            }
            if (limit is < 1 or > 100)
            {
                throw new ArgumentOutOfRangeException(nameof(limit));
            }
            if (cursor == "")
            {
                throw new ArgumentException("Expected a non-empty cursor.", nameof(cursor));
            }
            string query = filters == null ? $"limit={limit}" : $"{filters}&limit={limit}";
            if (cursor != null)
            {
                query += "&cursor=" + Uri.EscapeDataString(cursor);
            }
            return $"leaderboards/song/{songHash.ToString().ToLowerInvariant()}/{board}?{query}";
        }

        private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(_http.Timeout);
            try
            {
                using var response = await _http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                    .ConfigureAwait(false);
                if (response.Content == null || (int) response.StatusCode is >= 300 and < 400)
                {
                    throw new InvalidDataException("Expected a provider response without redirects.");
                }
                string body = await ReadBodyAsync(response.Content, deadline.Token).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
                return ProviderResponse<T>.Parse(response.StatusCode, body);
            }
            catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("The leaderboard provider timed out.", e);
            }
        }

        // Unity's Mono runtime does not consistently enforce HttpClient.MaxResponseContentBufferSize.
        private static async Task<string> ReadBodyAsync(HttpContent content, CancellationToken token)
        {
            if (content.Headers.ContentLength > MAX_RESPONSE_BYTES)
            {
                throw new InvalidDataException("Provider response exceeds the size limit.");
            }

            using var stream = await content.ReadAsStreamAsync().ConfigureAwait(false);
            using var body = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) > 0)
            {
                if (body.Length + read > MAX_RESPONSE_BYTES)
                {
                    throw new InvalidDataException("Provider response exceeds the size limit.");
                }
                body.Write(buffer, 0, read);
            }
            return Encoding.UTF8.GetString(body.GetBuffer(), 0, (int) body.Length);
        }
    }
}
