using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using YARG.Core.Logging;

namespace YARG.Leaderboards
{
    // Settings and account changes stay on the game thread. Only file operations run on workers.
    public sealed class SubmissionQueue
    {
        private readonly string _root;
        private readonly LeaderboardSettings _settings;
        private readonly SemaphoreSlim _wake = new(0, 1);
        private readonly HashSet<Guid> _requested = new();
        private readonly HashSet<Guid> _uploading = new();
        internal Func<Uri, CancellationToken, Task<LeaderboardClient>> Connect = LeaderboardClient.ConnectAsync;

        public event Action<Guid, SubmissionStatus> Updated;

        private void Report(Guid key, SubmissionState state, SubmissionReceipt receipt = null, string reason = null)
        {
            try
            {
                Updated?.Invoke(key, new SubmissionStatus(state, receipt, reason));
            }
            catch (Exception)
            {
                // A display failure must never cause another upload or discard a queued attempt.
                YargLogger.LogWarning("Could not display the leaderboard submission status.");
            }
        }

        public SubmissionQueue(string root, LeaderboardSettings settings)
        {
            _root = root;
            _settings = settings;
        }

        public async Task EnqueueAsync(IReadOnlyList<Guid> profiles, SubmissionTarget target, ReplaySubmission submission)
        {
            if (!target.IsCurrent(_settings, profiles) || submission.Provider != target.Provider ||
                !submission.AccountIds.SequenceEqual(target.AccountIds))
            {
                Report(submission.Key, SubmissionState.Skipped);
                return;
            }

            try
            {
                Report(submission.Key, SubmissionState.Saving);
                await Task.Run(() => PendingSubmission.Save(_root, profiles, target, submission));
                Report(submission.Key, SubmissionState.Queued);
                if (_wake.CurrentCount == 0)
                {
                    _wake.Release();
                }
            }
            catch (Exception)
            {
                Report(submission.Key, SubmissionState.Failed);
                YargLogger.LogError("Could not queue the leaderboard submission. The score remains local.");
            }
        }

        public async Task<IReadOnlyList<SubmissionHistoryEntry>> HistoryAsync(int offset, int count)
        {
            var pending = await Task.Run(() => PendingSubmission.Load(_root, forHistory: true));
            var delays = pending.Where(item => item.HasConsent(_settings))
                .GroupBy(item => item.Target.Provider).ToDictionary(g => g.Key, g => g.Max(i => i.RetryAfter));
            var page = pending.OrderByDescending(item => item.CreatedAt).Skip(offset).Take(count)
                .Select(item => SubmissionHistoryEntry.Pending(item, _settings,
                    delays.GetValueOrDefault(item.Target.Provider), _uploading.Contains(item.Key))).ToList();
            if (page.Count < count)
            {
                var finished = await Task.Run(() => SubmissionHistoryEntry.Read(_root,
                    Math.Max(0, offset - pending.Count), count - page.Count).ToList());
                page.AddRange(finished.Where(entry => pending.All(item => item.Key != entry.Key)));
            }
            return page;
        }

        // Only wake the existing worker. A request cannot create an attempt or substitute a file or account.
        public void RequestRetry(SubmissionHistoryEntry entry)
        {
            if (entry.CanRetry && !_uploading.Contains(entry.Key) && _requested.Add(entry.Key) && _wake.CurrentCount == 0)
            {
                _wake.Release();
            }
        }

        public async Task RunAsync(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    bool pending = true;
                    try
                    {
                        pending = await ProcessAsync(DateTimeOffset.UtcNow, token);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        YargLogger.LogWarning("Could not access the leaderboard submission queue.");
                    }
                    await _wake.WaitAsync(pending ? 15000 : Timeout.Infinite, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Shutdown leaves unfinished attempts on disk with their original keys.
            }
        }

        internal async Task<bool> ProcessAsync(DateTimeOffset now, CancellationToken token)
        {
            var requests = new HashSet<Guid>(_requested);
            _requested.Clear();
            var pending = await Task.Run(() => PendingSubmission.Load(_root), token);
            var providers = pending.GroupBy(item => item.Target.Provider);
            await Task.WhenAll(providers.Select(group => ProcessProviderAsync(group, requests, now, token)));
            return pending.Count != 0;
        }

        private async Task ProcessProviderAsync(IEnumerable<PendingSubmission> items, HashSet<Guid> requests,
            DateTimeOffset now, CancellationToken token)
        {
            // A manual retry can shorten local backoff, never a provider's Retry-After.
            var current = items.Where(item => item.HasConsent(_settings));
            bool blocked = current.Any(item => item.RetryAfter > now);
            bool offline = current.Any(item => item.ConnectionFailed && item.RetryAt > now);
            foreach (var item in items.OrderBy(item => item.CreatedAt))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (!item.HasConsent(_settings))
                    {
                        Report(item.Key, SubmissionState.Skipped);
                        await Task.Run(item.Delete);
                    }
                    else if (!blocked && (requests.Contains(item.Key) ||
                        (!offline && !item.ManualRetryOnly && item.RetryAt <= now)))
                    {
                        _uploading.Add(item.Key);
                        await SendAsync(item, token);
                        blocked = item.RetryAfter > now;
                        offline |= item.ConnectionFailed && item.RetryAt > now;
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    Report(item.Key, SubmissionState.Failed);
                    // A damaged or inaccessible file must not block unrelated attempts.
                    YargLogger.LogWarning("Could not process a queued leaderboard submission.");
                }
                finally
                {
                    _uploading.Remove(item.Key);
                }
            }
        }

        private async Task SendAsync(PendingSubmission item, CancellationToken token)
        {
            var target = item.Target;
            var links = item.Links(_settings);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            foreach (var link in links)
            {
                if (link != null)
                {
                    link.Changed += attempt.Cancel;
                }
            }

            bool contactingProvider = false;
            bool connected = false;
            SubmissionHistoryEntry decision;
            try
            {
                var sessions = new LeaderboardSession[links.Length];
                for (int i = 0; i < links.Length; i++)
                {
                    if (links[i] != null)
                    {
                        sessions[i] = await _settings.GetSessionAsync(links[i]);
                        if (sessions[i] == null)
                        {
                            Report(item.Key, SubmissionState.SignInRequired);
                            return;
                        }
                    }
                }

                ReplaySubmission submission;
                try
                {
                    submission = await Task.Run(item.Read, attempt.Token);
                }
                catch (Exception e) when (e is InvalidDataException or FileNotFoundException)
                {
                    Report(item.Key, SubmissionState.Failed);
                    await Task.Run(() => item.Finish(new SubmissionHistoryEntry(item, SubmissionState.Failed)));
                    return;
                }
                Report(item.Key, SubmissionState.Uploading);
                contactingProvider = true;
                using var client = await Connect(target.Provider, attempt.Token);
                connected = true;
                if (!item.HasConsent(_settings))
                {
                    Report(item.Key, SubmissionState.Skipped);
                    return;
                }
                var receipt = await client.SubmitAsync(submission, sessions, attempt.Token, target.PublishReplay, item);
                decision = new SubmissionHistoryEntry(item, SubmissionState.Completed, receipt: receipt);
                Report(item.Key, SubmissionState.Completed, receipt);
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested)
            {
                Report(item.Key, item.HasConsent(_settings) ? SubmissionState.Queued : SubmissionState.Skipped);
                return;
            }
            catch (ProviderException e) when (e.Status == HttpStatusCode.Unauthorized)
            {
                Report(item.Key, SubmissionState.SignInRequired);
                // A provider may identify just the expired slots. Preserve everyone else's session.
                bool Identified(int i) => e.Errors.ContainsKey($"participants[{i}].token");
                bool any = Enumerable.Range(0, links.Length).Any(Identified);
                for (int i = 0; i < links.Length; i++)
                {
                    if (links[i] != null && (!any || Identified(i)))
                    {
                        _settings.ForgetSession(links[i]);
                    }
                }
                return;
            }
            catch (Exception e) when (contactingProvider &&
                e is HttpRequestException or IOException or TimeoutException or InvalidDataException or NotSupportedException
                    or SubmissionUnavailableException { Status: { SongEligible: true } }
                    or ProviderException { Retryable: true } or ProviderException { Code: "replay_upload_disabled" })
            {
                string reason = e switch
                {
                    ProviderException error => error.Code,
                    SubmissionUnavailableException error => error.Status.ReasonCode,
                    NotSupportedException => "submission_unsupported",
                    _ => null
                };
                bool offline = !connected && e is HttpRequestException or IOException or TimeoutException;
                await Task.Run(() => item.Retry((e as ProviderException)?.RetryAfter, reason, offline));
                Report(item.Key, SubmissionState.Retrying, reason: reason);
                return;
            }
            catch (ProviderException e) when (e.Status == HttpStatusCode.InternalServerError ||
                e.Code is "verification_limit" or "eligibility_unresolved")
            {
                // Verification ended without a decision. Keep the files for an explicit retry after a fix.
                await Task.Run(() => item.Hold(e.Code));
                Report(item.Key, SubmissionState.Failed, reason: e.Code);
                return;
            }
            catch (Exception e) when (e is ProviderException or SubmissionUnavailableException)
            {
                string reason = e is ProviderException error ? error.Code : ((SubmissionUnavailableException) e).Status.ReasonCode;
                decision = new SubmissionHistoryEntry(item, SubmissionState.Declined, reason);
                Report(item.Key, SubmissionState.Declined, reason: reason);
                YargLogger.LogInfo("The provider declined the leaderboard submission. The score remains local.");
            }
            finally
            {
                foreach (var link in links)
                {
                    if (link != null)
                    {
                        link.Changed -= attempt.Cancel;
                    }
                }
            }

            // A validated receipt is final, including rejection or a mix of outcomes.
            await Task.Run(() => item.Finish(decision));
        }
    }
}
