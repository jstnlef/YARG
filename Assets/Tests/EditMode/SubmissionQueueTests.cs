using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using YARG.Leaderboards;
using static YARG.Tests.EditMode.LeaderboardClientTests;
using static YARG.Tests.EditMode.LeaderboardSettingsTests;

namespace YARG.Tests.EditMode
{
    public class SubmissionQueueTests
    {
        private static readonly Uri Provider = new("https://example.org/yarg/api/");
        private readonly Guid[] _profiles = { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        private LeaderboardSettings _settings;
        private string _root;
        private SubmissionQueue _queue;
        private ReplaySubmission _submission;
        private LeaderboardLink _alice;
        private LeaderboardLink _bob;
        private int _connections;
        private Handler _handler;
        private readonly List<SubmissionStatus> _updates = new();

        [SetUp]
        public async Task SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            _settings = new LeaderboardSettings { Tokens = new Tokens() };
            _settings.Add(Provider, "Test");
            _alice = await _settings.LinkAsync(_profiles[0], Session(Provider, "a"));
            _bob = await _settings.LinkAsync(_profiles[2], Session(Provider, "b"));
            _alice.Submissions = SubmissionMode.Automatic;
            _bob.Submissions = SubmissionMode.Ask;
            _connections = 0;
            _updates.Clear();
            _queue = NewQueue();
            var target = _settings.CaptureTargets(_profiles).Single();
            _submission = new ReplaySubmission(Provider, Guid.NewGuid(), Song, target.AccountIds,
                new byte[] { 3, 0, 2 }, new byte[] { 1, 0, 4 }, "nightly", new SongDisplayMetadata { Album = "Étude" });
            await _queue.EnqueueAsync(_profiles, target, _submission);
            Assert.AreEqual(0, _connections);
        }

        private SubmissionQueue NewQueue(bool retry = false)
        {
            _handler = new Handler();
            _handler.Success(Uploads);
            if (!retry)
            {
                _handler.Success(ALLOWED);
            }
            var queue = new SubmissionQueue(_root, _settings)
            {
                Connect = (url, token) =>
                {
                    _connections++;
                    return LeaderboardClient.ConnectAsync(url, _handler, TimeSpan.FromSeconds(1), token);
                }
            };
            queue.Updated += (key, status) =>
            {
                if (key == _submission.Key)
                {
                    _updates.Add(status);
                }
            };
            return queue;
        }

        [TearDown]
        public void CleanUp()
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }

        private Task Drain() => _queue.ProcessAsync(DateTimeOffset.UtcNow, CancellationToken.None);

        [TestCase(true)]
        [TestCase(false)]
        public async Task PublishedBandUsesTheSavedDecisionOnlyWithASupportingProvider(bool supportsPublishing)
        {
            _handler.Success(Receipt(REJECTED));
            await Drain();
            _alice.PublishReplays = _bob.PublishReplays = true;
            var profiles = new[] { _profiles[0], _profiles[2] };
            var target = _settings.CaptureTargets(profiles).Single();
            var attempt = new ReplaySubmission(Provider, Guid.NewGuid(), Song, target.AccountIds,
                _submission.Replay, _submission.ScoringChart);
            await _queue.EnqueueAsync(profiles, target, attempt);
            _settings = Reload(_settings);
            _queue = NewQueue();
            _handler.Responses.Clear();
            string publishing = Uploads.Replace("'supportsReplayUpload':true",
                "'supportsReplayUpload':true,'supportsReplayPublishing':true");
            _handler.Success(supportsPublishing ? publishing : Uploads);
            _handler.Success(ALLOWED);
            _handler.Success(Receipt(REJECTED));
            string claims = null;
            string first = null;
            async Task Inspect(HttpRequestMessage request)
            {
                var form = (MultipartFormDataContent) request.Content;
                claims = await form.Single(p => p.Headers.ContentDisposition.Name.Trim('"') == "participants")
                    .ReadAsStringAsync();
                if (first == null)
                {
                    first = claims;
                    throw new HttpRequestException();
                }
            }
            _handler.InspectUpload = Inspect;
            await Drain();
            var pending = PendingSubmission.Load(_root).Single();
            _queue = NewQueue(retry: true);
            _handler.Responses.Clear();
            _handler.Success(supportsPublishing ? Uploads : publishing);
            _handler.Success(Receipt(REJECTED));
            _handler.InspectUpload = Inspect;
            await _queue.ProcessAsync(pending.RetryAt, CancellationToken.None);
            Assert.IsEmpty(PendingSubmission.Load(_root));
            Assert.AreEqual(2, _handler.Requests.Count);
            Assert.AreEqual(first, claims);
            Assert.IsNotNull(claims);
            Assert.AreEqual(supportsPublishing ? 2 : 0, claims.Split(new[] { "\"publishReplay\":true" },
                StringSplitOptions.None).Length - 1);
        }

        [Test]
        public async Task RestartKeepsExactFilesAndClaimsAndWaitsForEveryOriginalAccount()
        {
            foreach (var file in Directory.GetFiles(_root, "*", SearchOption.AllDirectories))
            {
                StringAssert.DoesNotContain("test-secret", File.ReadAllText(file));
            }
            _settings.ForgetSession(_bob);
            _settings = Reload(_settings);
            _queue = NewQueue();
            await Drain();
            Assert.AreEqual(0, _connections);
            Assert.AreEqual(SubmissionState.SignInRequired, _updates.Last().State);
            var item = PendingSubmission.Load(_root).Single();
            CollectionAssert.AreEqual(_profiles, item.Profiles);
            var restored = item.Read();
            Assert.AreEqual(_submission.Key, restored.Key);
            Assert.AreEqual(Provider, restored.Provider);
            Assert.AreEqual(Song, restored.SongHash);
            Assert.AreEqual("nightly", restored.GameVersion);
            CollectionAssert.AreEqual(_submission.Metadata, restored.Metadata);
            CollectionAssert.AreEqual(_submission.Replay, restored.Replay);
            CollectionAssert.AreEqual(_submission.ScoringChart, restored.ScoringChart);

            await _settings.LinkAsync(_profiles[2], Session(Provider, "b", "fresh"));
            string claims = null;
            _handler.InspectUpload = async request =>
            {
                var parts = (MultipartFormDataContent) request.Content;
                claims = await parts.Single(p => p.Headers.ContentDisposition.Name.Trim('"') == "participants")
                    .ReadAsStringAsync();
            };
            _handler.Success(Receipt(REJECTED));
            await Drain();
            Assert.AreEqual("[{\"accountId\":\"a\",\"token\":\"test-secret\"},null,{\"accountId\":\"b\",\"token\":\"fresh\"}]", claims);
            Assert.IsEmpty(Directory.GetDirectories(_root));
            await Drain();
            Assert.AreEqual(1, _connections);
        }

        [Test]
        public async Task ApprovedAttemptKeepsGuestAndConsentAcrossPreferenceChanges()
        {
            _bob.Submissions = SubmissionMode.Automatic;
            _alice.Submissions = SubmissionMode.Ask;
            var guest = await _settings.LinkAsync(_profiles[1], Session(Provider, "guest", "guest-secret"));
            guest.Submissions = SubmissionMode.Ask;
            _settings.ForgetSession(guest);
            _settings = Reload(_settings);
            _queue = NewQueue();
            Assert.AreEqual(SubmissionState.Queued, (await _queue.HistoryAsync(0, 1)).Single().State);
            string claims = null;
            _handler.InspectUpload = async request => claims = await request.Content.ReadAsStringAsync();
            _handler.Success(Receipt(REJECTED));
            await Drain();
            Assert.AreEqual(SubmissionState.Completed, _updates.Last().State);
            StringAssert.Contains("},null,{", claims);
            StringAssert.DoesNotContain("guest", claims);
        }

        [TestCase("uploads")]
        [TestCase("band")]
        [TestCase("song")]
        public async Task TemporaryUnavailabilityWaitsForFreshPreflight(string paused)
        {
            _handler.Responses.Clear();
            _handler.Success(paused switch
            {
                "uploads" => Uploads.Replace("'supportsReplayUpload':true", "'supportsReplayUpload':false"),
                "band" => Uploads.Replace("'supportsBand':true", "'supportsBand':false"),
                _ => Uploads
            });
            _handler.Success("{'songEligible':true,'submissionAllowed':false,'sourceFamily':null,'reasonCode':'maintenance'}");
            await Drain();
            var item = PendingSubmission.Load(_root).Single();
            Assert.IsNull(item.SentPublishReplay);
            Assert.AreEqual(SubmissionState.Retrying, _updates.Last().State);
            _queue = NewQueue();
            _handler.Success(Receipt(REJECTED));
            await _queue.ProcessAsync(item.RetryAt, CancellationToken.None);
            Assert.AreEqual(SubmissionState.Completed, _updates.Last().State);
            Assert.AreEqual(3, _handler.Requests.Count);
        }

        [Test]
        public async Task AnIneligibleSongIsNeverUploaded()
        {
            _handler.Responses.Clear();
            _handler.Success(Uploads);
            _handler.Success("{'songEligible':false,'submissionAllowed':false,'sourceFamily':null,'reasonCode':'not_in_catalog'}");
            await Drain();
            Assert.AreEqual(SubmissionState.Declined, _updates.Last().State);
            Assert.AreEqual(2, _handler.Requests.Count);
        }

        [Test]
        public async Task AFailedUploadDoesNotDelayOtherAttemptsAtThisProvider()
        {
            var next = new ReplaySubmission(Provider, Guid.NewGuid(), Song, _submission.AccountIds,
                new byte[] { 42 }, _submission.ScoringChart);
            await _queue.EnqueueAsync(_profiles, _settings.CaptureTargets(_profiles).Single(), next);
            var keys = new List<Guid>();
            _handler.InspectUpload = request =>
            {
                var key = Guid.Parse(request.Headers.GetValues("Idempotency-Key").Single());
                keys.Add(key);
                if (key == _submission.Key)
                {
                    throw new HttpRequestException();
                }
                return Task.CompletedTask;
            };
            _handler.Success(Uploads);
            _handler.Success(ALLOWED);
            _handler.Success(Receipt(REJECTED));
            await Drain();
            CollectionAssert.AreEqual(new[] { _submission.Key, next.Key }, keys);
            Assert.AreEqual(_submission.Key, PendingSubmission.Load(_root).Single().Key);
            Assert.AreEqual(SubmissionState.Completed, (await _queue.HistoryAsync(0, 2)).Single(e => e.Key == next.Key).State);
        }

        [TestCase(500, "simulation_failed")]
        [TestCase(422, "verification_limit")]
        public async Task UndecidedVerificationWaitsForManualRetry(int status, string code)
        {
            _handler.Responses.Enqueue(new HttpResponseMessage((HttpStatusCode) status)
            {
                Content = new StringContent($"{{'status':{status},'code':'{code}','retryable':false}}")
            });
            await Drain();
            _queue = NewQueue(retry: true);
            await _queue.ProcessAsync(DateTimeOffset.UtcNow.AddDays(1), CancellationToken.None);
            Assert.AreEqual(1, _connections);
            var entry = (await _queue.HistoryAsync(0, 1)).Single();
            Assert.AreEqual(SubmissionState.Failed, entry.State);
            Assert.IsTrue(entry.CanRetry);
            Assert.AreEqual(code, entry.Reason);
            _handler.Success(Receipt(REJECTED));
            _queue.RequestRetry(entry);
            await Drain();
            Assert.AreEqual(SubmissionState.Completed, _updates.Last().State);
        }

        [TestCase("revoke")]
        [TestCase("relink")]
        [TestCase("move")]
        public async Task ChangedConsentOrOwnershipDiscardsWithoutContactingTheProvider(string change)
        {
            switch (change)
            {
                case "revoke":
                    _bob.Submissions = SubmissionMode.Off;
                    _bob.Submissions = SubmissionMode.Ask;
                    break;
                case "relink":
                    _settings.Unlink(_bob);
                    (await _settings.LinkAsync(_profiles[2], Session(Provider, "b"))).Submissions = SubmissionMode.Ask;
                    break;
                case "move":
                    _settings.Edit(Provider, new Uri("https://example.org/other/"), "Moved");
                    break;
            }
            await Drain();
            Assert.AreEqual(0, _connections);
            Assert.AreEqual(SubmissionState.Skipped, _updates.Last().State);
            Assert.IsEmpty(Directory.GetDirectories(_root));
        }

        [Test]
        public async Task ProviderExpiryHoldsTheBandAndOnlyInvalidatesAffectedSessions()
        {
            _handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent(@"{'status':401,'code':'session_expired','retryable':false,
                    'errors':{'participants[2].token':['session_expired']}}")
            });
            await Drain();
            Assert.AreEqual(SubmissionState.SignInRequired, _updates.Last().State);
            Assert.IsTrue(_bob.RequiresSignIn);
            Assert.IsFalse(_alice.RequiresSignIn);
            await Drain();
            Assert.AreEqual(1, _connections);
            Assert.AreEqual(_submission.Key, PendingSubmission.Load(_root).Single().Key);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task RetryPreservesKeyAndBackoffAcrossRestart(bool lostResponse)
        {
            string key = null;
            _handler.InspectUpload = request =>
            {
                key = request.Headers.GetValues("Idempotency-Key").Single();
                if (lostResponse)
                {
                    throw new HttpRequestException();
                }
                return Task.CompletedTask;
            };
            var busy = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent(@"{'status':503,'code':'submission_in_progress','retryable':true}")
            };
            busy.Headers.Add("Retry-After", "120");
            _handler.Responses.Enqueue(busy);
            var before = DateTimeOffset.UtcNow;
            await Drain();
            Assert.AreEqual(SubmissionState.Retrying, _updates.Last().State);
            Assert.AreEqual(_submission.Key.ToString("D"), key);
            _queue = NewQueue(retry: true);
            await Drain();
            Assert.AreEqual(1, _connections);
            var item = PendingSubmission.Load(_root).Single();
            Assert.GreaterOrEqual(item.RetryAt, before.AddSeconds(lostResponse ? 15 : 120));
            string retryKey = null;
            _handler.InspectUpload = request =>
            {
                retryKey = request.Headers.GetValues("Idempotency-Key").Single();
                return Task.CompletedTask;
            };
            _handler.Success(Receipt(REJECTED));
            await _queue.ProcessAsync(item.RetryAt, CancellationToken.None);
            Assert.AreEqual(key, retryKey);
            Assert.AreEqual(SubmissionState.Completed, _updates.Last().State);
            Assert.AreEqual("rejected", _updates.Last().Receipt.Results.Single().Outcome);
            Assert.IsEmpty(Directory.GetDirectories(_root));
        }

        [Test]
        public async Task ProviderBackoffDoesNotDelayOtherDestinationsOrLeakTheirCredentials()
        {
            var down = new Uri("https://unavailable.example.org/");
            _settings.Add(down, "Down");
            (await _settings.LinkAsync(_profiles[0], Session(down, "different", "other-token"))).Submissions = SubmissionMode.Ask;
            var target = _settings.CaptureTargets(_profiles).Single(t => t.Provider == down);
            for (int i = 0; i < 2; i++)
            {
                var submission = new ReplaySubmission(down, Guid.NewGuid(), Song, target.AccountIds,
                    _submission.Replay, _submission.ScoringChart);
                await _queue.EnqueueAsync(_profiles, target, submission);
            }

            int failures = 0;
            var connect = _queue.Connect;
            _queue.Connect = (url, token) =>
            {
                if (url == down)
                {
                    failures++;
                    throw new HttpRequestException();
                }
                return connect(url, token);
            };
            string body = null;
            _handler.InspectUpload = async request => body = await request.Content.ReadAsStringAsync();
            _handler.Success(Receipt(REJECTED));
            await Drain();
            await Drain();

            Assert.AreEqual(1, failures);
            Assert.AreEqual(1, _connections);
            StringAssert.Contains("test-secret", body);
            StringAssert.DoesNotContain("other-token", body);
            var pending = PendingSubmission.Load(_root);
            Assert.AreEqual(2, pending.Count);
            Assert.IsTrue(pending.All(item => item.Target.Provider == down));
        }

        [Test]
        public async Task ConsentChangeDuringDiscoveryPreventsTheUpload()
        {
            var connect = _queue.Connect;
            _queue.Connect = async (url, token) =>
            {
                var client = await connect(url, token);
                _alice.Submissions = SubmissionMode.Off;
                return client;
            };
            await Drain();
            await Drain();
            Assert.AreEqual(1, _handler.Requests.Count);
            Assert.IsEmpty(Directory.GetDirectories(_root));
        }

        [Test]
        public async Task ShutdownDuringDiscoveryKeepsTheAttemptForTheNextRun()
        {
            using var stop = new CancellationTokenSource();
            _queue.Connect = (url, token) =>
            {
                stop.Cancel();
                return Task.FromCanceled<LeaderboardClient>(token);
            };
            await _queue.ProcessAsync(DateTimeOffset.UtcNow, stop.Token);
            Assert.AreEqual(_submission.Key, PendingSubmission.Load(_root).Single().Key);
            _queue = NewQueue();
            _handler.Success(Receipt(REJECTED));
            await Drain();
            Assert.IsEmpty(Directory.GetDirectories(_root));
        }

        [Test]
        public async Task NonRetryableFailureStops()
        {
            _handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.Conflict)
            {
                Content = new StringContent(@"{'status':409,'code':'replay_already_submitted','retryable':false}")
            });
            await Drain();
            Assert.AreEqual(1, _connections);
            Assert.AreEqual(SubmissionState.Declined, _updates.Last().State);
            Assert.AreEqual("replay_already_submitted", _updates.Last().Reason);
            Assert.IsEmpty(Directory.GetDirectories(_root));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ReportsEveryResultAndTheProvidersBestAtDecisionTime(bool personalBest)
        {
            string credited = @"{'slot':1,'outcome':'credited','personalBest':" + (personalBest ? "true" : "false") +
                @",'standing':{'entryId':'77','songHash':'" + Song + @"','rank':33,'score':450,'slots':[{
                    'gameMode':'FiveFretGuitar','instrument':'FiveFretGuitar','difficulty':'Expert',
                    'account':{'accountId':'b','displayName':'Bob'}}]}}";
            _handler.Success(Receipt(credited + "," + REJECTED));
            await Drain();

            CollectionAssert.AreEqual(new[]
            {
                SubmissionState.Saving, SubmissionState.Queued, SubmissionState.Uploading, SubmissionState.Completed
            }, _updates.Select(update => update.State));
            var results = _updates.Last().Receipt.Results;
            Assert.AreEqual(2, results.Count);
            var individual = results.Single(result => result.Slot == 1);
            Assert.AreEqual(personalBest, individual.PersonalBest);
            Assert.AreEqual(33, individual.Standing.Rank);
            Assert.AreEqual("b", individual.Standing.Slots.Single().AccountId);
            Assert.AreEqual("provider_rule", results.Single(result => result.Slot == null).Reasons.Single());

            var archived = (await NewQueue().HistoryAsync(0, 10)).Single();
            Assert.AreEqual(SubmissionState.Completed, archived.State);
            Assert.AreEqual(Provider, archived.Provider);
            Assert.AreEqual(_submission.Key, archived.Key);
            Assert.AreEqual(Song.ToString(), archived.SongHash);
            Assert.IsFalse(archived.CanRetry);
            var saved = archived.Results.Single(result => result.Slot == 1);
            Assert.AreEqual("Bob", saved.Player);
            Assert.AreEqual(33, saved.Rank);
            Assert.AreEqual(450, saved.Score);
            Assert.AreEqual(personalBest, saved.PersonalBest);
            Assert.AreEqual("provider_rule", archived.Results.Single(result => result.Slot == null).Reasons.Single());
            var file = File.ReadAllText(Directory.GetFiles(_root).Single());
            StringAssert.DoesNotContain("test-secret", file);
            StringAssert.DoesNotContain(_profiles[0].ToString(), file);
            Assert.IsEmpty(Directory.GetDirectories(_root));
        }

        [Test]
        public async Task HistoryShowsOfflineAttemptsAndMissingSessionsWithoutPostingAnything()
        {
            var queued = (await _queue.HistoryAsync(0, 20)).Single();
            Assert.AreEqual(SubmissionState.Queued, queued.State);
            Assert.IsTrue(queued.CanRetry);
            _settings.ForgetSession(_bob);
            var held = (await NewQueue().HistoryAsync(0, 20)).Single();
            Assert.AreEqual(SubmissionState.SignInRequired, held.State);
            Assert.IsFalse(held.CanRetry);
            _queue.RequestRetry(queued);
            await Drain();
            Assert.AreEqual(0, _connections);
            Assert.AreEqual(queued.Key, held.Key);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ManualRetryCanShortenOnlyLocalBackoff(bool providerDelay)
        {
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent(@"{'status':503,'code':'provider_unavailable','retryable':true}")
            };
            if (providerDelay)
            {
                response.Headers.Add("Retry-After", "90");
            }
            _handler.Responses.Enqueue(response);
            var stale = (await _queue.HistoryAsync(0, 1)).Single();
            await Drain();
            _queue = NewQueue(retry: true);
            var pending = (await _queue.HistoryAsync(0, 1)).Single();
            Assert.AreEqual(SubmissionState.Retrying, pending.State);
            Assert.AreEqual("provider_unavailable", pending.Reason);
            Assert.AreEqual(!providerDelay, pending.CanRetry);
            Assert.Greater(pending.RetryAt, DateTimeOffset.UtcNow);
            string key = null;
            _handler.InspectUpload = request =>
            {
                key = request.Headers.GetValues("Idempotency-Key").Single();
                return Task.CompletedTask;
            };
            _handler.Success(Receipt(REJECTED));
            _queue.RequestRetry(stale);
            _queue.RequestRetry(pending);
            await Drain();
            Assert.AreEqual(providerDelay ? 1 : 2, _connections);
            Assert.AreEqual(providerDelay ? null : pending.Key.ToString("D"), key);
            Assert.AreEqual(providerDelay ? SubmissionState.Retrying : SubmissionState.Completed, _updates.Last().State);
            _queue.RequestRetry(stale);
            await Drain();
            Assert.AreEqual(providerDelay ? 1 : 2, _connections);
        }

        [Test]
        public async Task ProviderDelayIsBoundedAndAppliesToOtherAttempts()
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(@"{'status':429,'code':'rate_limited','retryable':true}")
            };
            response.Headers.Add("Retry-After", "9999999");
            _handler.Responses.Enqueue(response);
            await Drain();
            var next = new ReplaySubmission(Provider, Guid.NewGuid(), Song, _submission.AccountIds,
                new byte[] { 42 }, _submission.ScoringChart);
            await _queue.EnqueueAsync(_profiles, _settings.CaptureTargets(_profiles).Single(), next);
            await Drain();
            Assert.AreEqual(1, _connections);
            var entries = await _queue.HistoryAsync(0, 2);
            Assert.AreEqual(2, entries.Count);
            Assert.IsTrue(entries.All(entry => !entry.CanRetry && entry.RetryAt <= DateTimeOffset.UtcNow.AddDays(1)));
        }

        [Test]
        public async Task HistoryPagesPendingBeforeFinalAndNeverRequeuesADecision()
        {
            _handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.Conflict)
            {
                Content = new StringContent(@"{'status':409,'code':'replay_already_submitted','retryable':false}")
            });
            await Drain();
            var next = new ReplaySubmission(Provider, Guid.NewGuid(), Song, _submission.AccountIds,
                new byte[] { 42 }, _submission.ScoringChart);
            await _queue.EnqueueAsync(_profiles, _settings.CaptureTargets(_profiles).Single(), next);
            var first = (await _queue.HistoryAsync(0, 1)).Single();
            Assert.AreEqual(next.Key, first.Key);
            var last = (await _queue.HistoryAsync(1, 1)).Single();
            Assert.AreEqual(SubmissionState.Declined, last.State);
            Assert.AreEqual("replay_already_submitted", last.Reason);
            Assert.IsFalse(last.CanRetry);
            Assert.IsEmpty(await _queue.HistoryAsync(2, 1));
            Assert.AreEqual(1, _connections);
        }

        [Test]
        public async Task InterruptedCleanupCannotResubmitAFinishedAttempt()
        {
            string path = Path.Combine(_root, _submission.Key.ToString("N"));
            string copy = path + ".tmp";
            Directory.CreateDirectory(copy);
            foreach (var file in Directory.GetFiles(path))
            {
                File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));
            }
            _handler.Success(Receipt(REJECTED));
            await Drain();
            Directory.Move(copy, path);

            _queue = NewQueue();
            Assert.AreEqual(SubmissionState.Completed, (await _queue.HistoryAsync(0, 10)).Single().State);
            Assert.IsTrue(Directory.Exists(path));
            await Drain();
            Assert.AreEqual(1, _connections);
            Assert.IsFalse(Directory.Exists(path));
        }

        [Test]
        public async Task MalformedDecisionsDoNotHideOtherResults()
        {
            _handler.Success(Receipt(REJECTED));
            await Drain();
            string file = Directory.GetFiles(_root).Single();
            File.WriteAllText(Path.Combine(_root, "invalid.result"), File.ReadAllText(file).Replace("provider_rule", ""));
            Assert.AreEqual(_submission.Key, (await _queue.HistoryAsync(0, 10)).Single().Key);
        }

        [Test]
        public async Task IncompleteAndInterruptedWritesAreNeverSent()
        {
            Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N") + ".tmp"));
            File.WriteAllBytes(Path.Combine(_root, _submission.Key.ToString("N"), "chart"), new byte[] { 0 });
            await Drain();
            Assert.AreEqual(0, _connections);
            Assert.AreEqual(SubmissionState.Failed, _updates.Last().State);
            var entry = (await _queue.HistoryAsync(0, 1)).Single();
            Assert.AreEqual(SubmissionState.Failed, entry.State);
            Assert.IsFalse(entry.CanRetry);
            Assert.IsEmpty(PendingSubmission.Load(_root));
        }
    }
}
