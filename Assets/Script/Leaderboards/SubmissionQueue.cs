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
        internal Func<Uri, CancellationToken, Task<LeaderboardClient>> Connect = LeaderboardClient.ConnectAsync;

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
                return;
            }

            try
            {
                await Task.Run(() => PendingSubmission.Save(_root, profiles, target, submission));
                if (_wake.CurrentCount == 0)
                {
                    _wake.Release();
                }
            }
            catch (Exception)
            {
                YargLogger.LogError("Could not queue the leaderboard submission. The score remains local.");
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
            var pending = await Task.Run(() => PendingSubmission.Load(_root), token);
            var providers = pending.GroupBy(item => item.Target.Provider);
            await Task.WhenAll(providers.Select(group => ProcessProviderAsync(group, now, token)));
            return pending.Count != 0;
        }

        private async Task ProcessProviderAsync(IEnumerable<PendingSubmission> items, DateTimeOffset now, CancellationToken token)
        {
            // A busy destination should not receive the rest of its backlog during backoff.
            bool waiting = items.Any(item => item.RetryAt > now && item.Target.IsCurrent(_settings, item.Profiles));
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (!item.Target.IsCurrent(_settings, item.Profiles))
                    {
                        await Task.Run(item.Delete);
                    }
                    else if (!waiting)
                    {
                        await SendAsync(item, token);
                        waiting = item.RetryAt > now;
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // A damaged or inaccessible file must not block unrelated attempts.
                    YargLogger.LogWarning("Could not process a queued leaderboard submission.");
                }
            }
        }

        private async Task SendAsync(PendingSubmission item, CancellationToken token)
        {
            var target = item.Target;
            var links = item.Profiles.Select(id => _settings.FindLink(target.Provider, id)).ToArray();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            foreach (var link in links)
            {
                if (link != null)
                {
                    link.Changed += attempt.Cancel;
                }
            }

            bool contactingProvider = false;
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
                            return;
                        }
                    }
                }

                var submission = await Task.Run(item.Read, attempt.Token);
                contactingProvider = true;
                using var client = await Connect(target.Provider, attempt.Token);
                if (!target.IsCurrent(_settings, item.Profiles))
                {
                    return;
                }
                await client.SubmitAsync(submission, sessions, attempt.Token);
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested)
            {
                return;
            }
            catch (ProviderException e) when (e.Status == HttpStatusCode.Unauthorized)
            {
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
                e is HttpRequestException or IOException or TimeoutException or InvalidDataException or ProviderException { Retryable: true })
            {
                await Task.Run(() => item.Retry((e as ProviderException)?.RetryAfter));
                return;
            }
            catch (Exception e) when (e is ProviderException or SubmissionUnavailableException or NotSupportedException)
            {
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
            await Task.Run(item.Delete);
        }
    }
}
