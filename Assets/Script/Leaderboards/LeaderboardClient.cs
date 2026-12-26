using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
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
            _http = CreateClient(address, handler, timeout);
        }

        internal static HttpClient CreateClient(Uri baseAddress, HttpMessageHandler handler, TimeSpan timeout)
        {
            var address = LeaderboardSettings.NormalizeAddress(baseAddress);
            return new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            {
                BaseAddress = address,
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

            string path = PagePath($"song/{songHash.ToString().ToLowerInvariant()}/solo", limit, cursor, query);
            var page = await GetAsync<StandingPage>(path, cancellationToken).ConfigureAwait(false);
            string preset = enginePreset ?? Provider.EnginePresets.FirstOrDefault();
            page.Validate(songHash, limit, entry => !entry.IsBand && entry.Slots[0].Part.Equals(board) &&
                (preset == null || entry.EnginePreset == preset));
            return page;
        }

        public async Task<StandingPage> GetBandAsync(HashWrapper songHash, int limit = 25, string cursor = null,
            CancellationToken cancellationToken = default)
        {
            if (!Provider.SupportsBand)
            {
                throw new NotSupportedException("This provider does not support bands.");
            }
            string path = PagePath($"song/{songHash.ToString().ToLowerInvariant()}/band", limit, cursor);
            var page = await GetAsync<StandingPage>(path, cancellationToken).ConfigureAwait(false);
            page.Validate(songHash, limit, entry => entry.IsBand);
            return page;
        }

        public async Task<StandingPage> GetSummaryAsync(LeaderboardSession session, HashWrapper? songHash = null,
            int limit = 25, string cursor = null, CancellationToken cancellationToken = default)
        {
            if (!Provider.SupportsAccounts)
            {
                throw new NotSupportedException("This provider does not support accounts.");
            }

            string filter = songHash is { } hash ? $"songHash={hash.ToString().ToLowerInvariant()}" : null;
            string path = PagePath("me/summary", limit, cursor, filter);
            var page = await SendAsync<StandingPage>(HttpMethod.Get, path, cancellationToken,
                session: session ?? throw new ArgumentNullException(nameof(session))).ConfigureAwait(false);

            page.Validate(songHash, limit, entry =>
                entry.Includes(session.Account) &&
                (entry.IsBand ? Provider.SupportsBand :
                    Provider.EnginePresets.Count == 0 || Provider.EnginePresets.Contains(entry.EnginePreset)));
            return page;
        }

        private string PagePath(string board, int limit, string cursor, string filters = null)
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
            return $"leaderboards/{board}?{query}";
        }

        public async Task<LeaderboardSession> SignInAsync(string username, string password, bool register,
            CancellationToken cancellationToken = default)
        {
            if (!Provider.SupportsAccounts || (register && !Provider.SupportsAccountRegistration))
            {
                throw new NotSupportedException("Provider does not support this account action.");
            }

            var credentials = new JObject { ["username"] = username, ["password"] = password };
            var result = await SendAsync<SignInResponse>(HttpMethod.Post, register ? "user/register" : "user/login",
                cancellationToken, credentials).ConfigureAwait(false);
            return new LeaderboardSession(BaseAddress, result.Account, result.ExpiresAt, result.Token);
        }

        public async Task<PlayerAccount> GetProfileAsync(LeaderboardSession session, CancellationToken cancellationToken = default)
        {
            var account = await SendAsync<PlayerAccount>(HttpMethod.Post, "user/profile", cancellationToken,
                session: session ?? throw new ArgumentNullException(nameof(session)));
            session.Account.Refresh(account);
            return session.Account;
        }

        public Task LogoutAsync(LeaderboardSession session, CancellationToken cancellationToken = default) =>
            SendAsync<object>(HttpMethod.Post, "user/logout", cancellationToken,
                session: session ?? throw new ArgumentNullException(nameof(session)));

        private Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) =>
            SendAsync<T>(HttpMethod.Get, path, cancellationToken);

        private async Task<T> SendAsync<T>(HttpMethod method, string path, CancellationToken cancellationToken,
            JObject payload = null, LeaderboardSession session = null)
        {
            using var request = new HttpRequestMessage(method, path);
            if (payload != null)
            {
                request.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
            }
            if (session != null)
            {
                if (!Provider.SupportsAccounts || session.Provider != BaseAddress)
                {
                    throw new ArgumentException("The session does not belong to this provider.", nameof(session));
                }
                if (session.IsExpired)
                {
                    throw new ProviderException(HttpStatusCode.Unauthorized, "session_expired", false);
                }
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(_http.Timeout);
            try
            {
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                    .ConfigureAwait(false);
                if (path == "user/logout" && response.IsSuccessStatusCode)
                {
                    if (response.StatusCode != HttpStatusCode.NoContent)
                    {
                        throw new InvalidDataException("Expected a no-content logout response.");
                    }
                    return default;
                }
                if (response.Content == null || (int) response.StatusCode is >= 300 and < 400)
                {
                    throw new InvalidDataException("Expected a provider response without redirects.");
                }
                using var body = new MemoryStream();
                await CopyBodyAsync(response.Content, body, MAX_RESPONSE_BYTES, deadline.Token).ConfigureAwait(false);
                string json = Encoding.UTF8.GetString(body.GetBuffer(), 0, (int) body.Length);
                return ProviderResponse<T>.Parse(response.StatusCode, json);
            }
            catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("The leaderboard provider timed out.", e);
            }
        }

        // Unity's Mono runtime does not consistently enforce HttpClient.MaxResponseContentBufferSize.
        internal static async Task CopyBodyAsync(HttpContent content, Stream body, int limit, CancellationToken token)
        {
            if (content.Headers.ContentLength > limit)
            {
                throw new InvalidDataException("Provider response exceeds the size limit.");
            }

            using var stream = await content.ReadAsStreamAsync().ConfigureAwait(false);
            var buffer = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) > 0)
            {
                if (body.Length + read > limit)
                {
                    throw new InvalidDataException("Provider response exceeds the size limit.");
                }
                body.Write(buffer, 0, read);
            }
            token.ThrowIfCancellationRequested();
        }
    }
}
