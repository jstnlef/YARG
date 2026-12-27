using System;
using System.Collections.Generic;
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
        private readonly TimeSpan _timeout;

        public Uri BaseAddress => _http.BaseAddress;
        public ProviderInfo Provider { get; private set; }

        private LeaderboardClient(Uri address, HttpMessageHandler handler, TimeSpan timeout)
        {
            _timeout = timeout;
            _http = CreateClient(address, handler, Timeout.InfiniteTimeSpan);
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

        public Task<SubmissionReceipt> SubmitAsync(ReplaySubmission submission,
            IReadOnlyList<LeaderboardSession> sessions, CancellationToken cancellationToken = default, bool publishReplay = false) =>
            SubmitAsync(submission, sessions, cancellationToken, publishReplay, null);

        internal async Task<SubmissionReceipt> SubmitAsync(ReplaySubmission submission,
            IReadOnlyList<LeaderboardSession> sessions, CancellationToken cancellationToken, bool publishReplay,
            PendingSubmission pending)
        {
            if (submission == null || submission.Provider != BaseAddress)
            {
                throw new ArgumentException("Expected a submission for this provider.", nameof(submission));
            }
            if (!Provider.SupportsAccounts || !Provider.SupportsReplayUpload ||
                (submission.AccountIds.Count > 1 && !Provider.SupportsBand))
            {
                throw new NotSupportedException("This provider does not support the requested submission.");
            }

            bool publish = publishReplay && (pending?.SentPublishReplay ?? Provider.SupportsReplayPublishing);
            using var request = submission.CreateRequest(sessions, publish);
            // Only preflight a new attempt. A retry may need a receipt for a song that has since left the catalog.
            if (pending?.SentPublishReplay == null)
            {
                var status = await GetSongStatusAsync(submission.SongHash, cancellationToken).ConfigureAwait(false);
                if (!status.SubmissionAllowed)
                {
                    throw new SubmissionUnavailableException(status);
                }
                if (pending != null)
                {
                    await Task.Run(() => pending.PrepareUpload(publish), cancellationToken).ConfigureAwait(false);
                }
            }

            // Sharing may have been revoked while the eligibility check was in flight.
            cancellationToken.ThrowIfCancellationRequested();
            // Verification alone can take up to 30 seconds in the pilot.
            var receipt = await SendAsync<SubmissionReceipt>(request, TimeSpan.FromSeconds(60), cancellationToken)
                .ConfigureAwait(false);
            receipt.Validate(submission, Provider);
            return receipt;
        }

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
                if (!Provider.SupportsAccounts)
                {
                    throw new ArgumentException("The session does not belong to this provider.", nameof(session));
                }
                session.ValidateFor(BaseAddress);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
            }
            return await SendAsync<T>(request, _timeout, cancellationToken, path == "user/logout").ConfigureAwait(false);
        }

        private async Task<T> SendAsync<T>(HttpRequestMessage request, TimeSpan timeout, CancellationToken cancellationToken,
            bool logout = false)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            try
            {
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                    .ConfigureAwait(false);
                var expected = logout ? HttpStatusCode.NoContent : HttpStatusCode.OK;
                if (response.StatusCode != expected && (int) response.StatusCode < 400)
                {
                    throw new InvalidDataException("Unexpected provider response status.");
                }
                if (response.StatusCode == HttpStatusCode.NoContent)
                {
                    return default;
                }
                if (response.Content == null)
                {
                    throw new InvalidDataException("Missing provider response body.");
                }
                using var body = new MemoryStream();
                await CopyBodyAsync(response.Content, body, MAX_RESPONSE_BYTES, deadline.Token).ConfigureAwait(false);
                string json = Encoding.UTF8.GetString(body.GetBuffer(), 0, (int) body.Length);
                return ProviderResponse<T>.Parse(response.StatusCode, json, response.Headers.RetryAfter);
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
