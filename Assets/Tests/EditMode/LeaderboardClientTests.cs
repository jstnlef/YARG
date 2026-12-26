using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using YARG.Core;
using YARG.Core.Chart;
using YARG.Core.Engine.Guitar;
using YARG.Core.Game;
using YARG.Core.Input;
using YARG.Core.Replays;
using YARG.Core.Song;
using YARG.Leaderboards;

namespace YARG.Tests.EditMode
{
    public class LeaderboardClientTests
    {
        private const string HASH = "8fb221dbbe1f3206663e695520ed1b988e0e2a89";
        private static readonly HashWrapper Song = HashWrapper.FromString(HASH);
        private static readonly Uri Address = new("https://example.org/yarg/api");
        private static readonly SoloBoard Guitar = new(GameMode.FiveFretGuitar, Instrument.FiveFretGuitar, Difficulty.Expert);
        private const string INFO = @"{
            'displayName':'Example', 'providerType':'community', 'apiVersion':'v1',
            'replayVersion':99, 'engineVersion':0, 'extra':true,
            'capabilities':{ 'supportsBand':true, 'supportsLeaderboardRead':true,
                'supportsAccounts':false, 'supportsReplayUpload':false, 'supportsAccountRegistration':false }
        }";
        private static readonly string Accounts = INFO.Replace("'supportsAccounts':false", "'supportsAccounts':true")
            .Replace("'supportsAccountRegistration':false", "'supportsAccountRegistration':true");
        private const string ACCOUNT = @"{'accountId':'p1','displayName':'Alice'}";
        private const string SESSION = @"{'token':'test-token','expiresAt':'2099-01-01T00:00:00Z','account':" + ACCOUNT + "}";
        private const string PLAYER = @"{'gameMode':'FiveFretGuitar','instrument':'FiveFretGuitar',
            'difficulty':'Expert','account':{'accountId':'p1','displayName':'Alice'}}";
        private const string GUEST = @"{'gameMode':'FiveFretGuitar','instrument':'FiveFretGuitar',
            'difficulty':'Expert','account':null}";
        private const string SOLO = "{'entryId':'1','songHash':'" + HASH + "','rank':1,'score':120,'slots':[" + PLAYER + "]}";

        private sealed class Handler : HttpMessageHandler
        {
            public readonly Queue<(string Path, string Bearer, string Json)> Posts = new();
            public readonly List<Uri> Requests = new();
            public readonly Queue<HttpResponseMessage> Responses = new();

            public void Success(string data)
            {
                Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(("{'success':true,'data':" + data + "}").Replace('\'', '"'))
                });
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                if (request.Method == HttpMethod.Post)
                {
                    var expected = Posts.Dequeue();
                    Assert.AreEqual("/yarg/api/user/" + expected.Path, request.RequestUri.AbsolutePath);
                    Assert.AreEqual(expected.Bearer, request.Headers.Authorization?.ToString());
                    Assert.AreEqual(expected.Json, request.Content == null ? null : await request.Content.ReadAsStringAsync());
                }
                else
                {
                    Assert.AreEqual(HttpMethod.Get, request.Method);
                    string expected = request.RequestUri.AbsolutePath.EndsWith("/leaderboards/me/summary")
                        ? "Bearer test-token" : null;
                    Assert.AreEqual(expected, request.Headers.Authorization?.ToString());
                }
                Requests.Add(request.RequestUri);
                if (Responses.Count == 0)
                {
                    await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                }
                return Responses.Dequeue();
            }
        }

        private static Task<LeaderboardClient> Connect(Handler handler, string info = INFO)
        {
            handler.Success(info);
            return LeaderboardClient.ConnectAsync(Address, handler, TimeSpan.FromSeconds(1));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task AccountRequestsAreScopedToTheProviderAndPublicReadsStayAnonymous(bool register)
        {
            var handler = new Handler();
            using var client = await Connect(handler, Accounts);
            handler.Posts.Enqueue((register ? "register" : "login", null, "{\"username\":\"a\",\"password\":\" p\\\" \"}"));
            handler.Success(SESSION);
            var session = await client.SignInAsync("a", " p\" ", register);
            Assert.AreEqual("p1", session.Account.AccountId);
            handler.Posts.Enqueue(("profile", "Bearer test-token", null));
            handler.Success(ACCOUNT.Replace("Alice", "Bob"));
            Assert.AreEqual("Bob", (await client.GetProfileAsync(session)).DisplayName);
            Assert.AreEqual("Bob", session.Account.DisplayName);
            handler.Success("{'songEligible':true,'submissionAllowed':true,'sourceFamily':'yarg','reasonCode':null}");
            await client.GetSongStatusAsync(Song);
            handler.Posts.Enqueue(("logout", "Bearer test-token", null));
            handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.NoContent));
            await client.LogoutAsync(session);
            Assert.IsEmpty(handler.Posts);
        }

        private static LeaderboardSession Session(LeaderboardClient client) =>
            new(client.BaseAddress, ProviderResponse<PlayerAccount>.Parse(HttpStatusCode.OK,
                "{'success':true,'data':" + ACCOUNT + "}"), DateTimeOffset.UtcNow.AddHours(1), "test-token");

        [Test]
        public async Task PersonalSummaryPreservesMixedBoardOrderFiltersAndCursors()
        {
            var handler = new Handler();
            using var client = await Connect(handler, Accounts.Replace("'extra':true", "'enginePresets':['Default','Precision']"));
            var session = Session(client);
            string solo = SOLO.Replace("'rank':1", "'rank':9,'enginePreset':'Precision'");
            string band = SOLO.Replace(PLAYER, GUEST + "," + PLAYER)
                .Replace("'rank':1", "'rank':2,'expertReferenceScore':100");
            handler.Success($"{{'entries':[{solo},{band}],'nextCursor':'a/b?+'}}");
            handler.Success("{'entries':[],'nextCursor':null}");
            var page = await client.GetSummaryAsync(session, Song, 2);
            Assert.AreEqual(9, page.Entries[0].Rank);
            Assert.AreEqual("Precision", page.Entries[0].EnginePreset);
            Assert.IsFalse(page.Entries[0].IsBand);
            Assert.IsTrue(page.Entries[1].IsBand);
            Assert.IsTrue(page.Entries[1].Slots[0].IsGuest);
            Assert.AreEqual(120d, page.Entries[1].ExpertPercentage);
            var last = await client.GetSummaryAsync(session, Song, 2, page.NextCursor);
            string path = $"/yarg/api/leaderboards/me/summary?songHash={HASH}&limit=2";
            Assert.AreEqual(path, handler.Requests[1].PathAndQuery);
            Assert.AreEqual(path + "&cursor=a%2Fb%3F%2B", handler.Requests[2].PathAndQuery);
            Assert.IsEmpty(last.Entries);
            Assert.IsNull(last.NextCursor);

            handler.Success("{'entries':[],'nextCursor':null}");
            await client.GetBandAsync(Song);
        }

        [Test]
        public async Task UnfilteredSummaryAcceptsMultipleSongsAndBandsWithoutAReference()
        {
            var handler = new Handler();
            using var client = await Connect(handler, Accounts);
            string band = SOLO.Replace(PLAYER, PLAYER + "," + GUEST).Replace(HASH, new string('a', 40));
            handler.Success($"{{'entries':[{SOLO},{band}],'nextCursor':null}}");
            var page = await client.GetSummaryAsync(Session(client));
            Assert.AreEqual("/yarg/api/leaderboards/me/summary?limit=25", handler.Requests[1].PathAndQuery);
            Assert.AreNotEqual(page.Entries[0].SongHash, page.Entries[1].SongHash);
            Assert.IsNull(page.Entries[1].ExpertPercentage);
        }

        [TestCase("p1", "someone-else", false)]
        [TestCase(HASH, "0123456789abcdef0123456789abcdef01234567", false)]
        [TestCase("'rank':1", "'rank':1,'expertReferenceScore':100", false)]
        [TestCase("'enginePreset':'Default'", "'enginePreset':'Casual'", false)]
        [TestCase(",'enginePreset':'Default'", "", false)]
        [TestCase(PLAYER, GUEST, false)]
        [TestCase(PLAYER, "", false)]
        [TestCase(PLAYER, PLAYER + "," + GUEST, true)]
        public async Task PersonalSummaryRejectsUnrelatedOrUnsupportedStandings(string original, string replacement,
            bool band)
        {
            var handler = new Handler();
            string info = Accounts.Replace("'supportsBand':true", "'supportsBand':false")
                .Replace("'extra':true", "'enginePresets':['Default']");
            using var client = await Connect(handler, info);
            string valid = band ? SOLO : SOLO.Replace("'rank':1", "'rank':1,'enginePreset':'Default'");
            string row = valid.Replace(original, replacement);
            handler.Success($"{{'entries':[{row}],'nextCursor':null}}");
            Assert.ThrowsAsync<InvalidDataException>(() => client.GetSummaryAsync(Session(client), Song));
        }

        [Test]
        public async Task SummaryRequiresAnAccountAndReadAccessToThisProvider()
        {
            var handler = new Handler();
            using var client = await Connect(handler, Accounts);
            var session = Session(client);
            Assert.ThrowsAsync<ArgumentNullException>(() => client.GetSummaryAsync(null));
            Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetSummaryAsync(session, limit: 101));
            Assert.ThrowsAsync<ArgumentException>(() => client.GetSummaryAsync(session, cursor: ""));
            var other = new Handler();
            other.Success(Accounts);
            using var second = await LeaderboardClient.ConnectAsync(new Uri(Address, "/other/"), other, TimeSpan.FromSeconds(1));
            Assert.ThrowsAsync<ArgumentException>(() => second.GetSummaryAsync(session));
            using var anonymous = await Connect(new Handler());
            Assert.ThrowsAsync<NotSupportedException>(() => anonymous.GetSummaryAsync(session));
            using var noRead = await Connect(new Handler(), Accounts.Replace("'supportsLeaderboardRead':true", "'supportsLeaderboardRead':false"));
            Assert.ThrowsAsync<NotSupportedException>(() => noRead.GetSummaryAsync(session));
            Assert.AreEqual(1, handler.Requests.Count);
            Assert.AreEqual(1, other.Requests.Count);
        }

        [Test]
        public async Task CredentialsRequireProviderCapabilities()
        {
            var handler = new Handler();
            using var client = await Connect(handler);
            Assert.ThrowsAsync<NotSupportedException>(() => client.SignInAsync("a", "p", false));
            Assert.AreEqual(1, handler.Requests.Count);
            var loginOnly = new Handler();
            using var second = await Connect(loginOnly, Accounts.Replace("'supportsAccountRegistration':true",
                "'supportsAccountRegistration':false"));
            Assert.ThrowsAsync<NotSupportedException>(() => second.SignInAsync("a", "p", true));
            Assert.AreEqual(1, loginOnly.Requests.Count);
        }

        [TestCase("test-token", "token\\r\\nInjected")]
        [TestCase("test-token", "")]
        [TestCase("2099", "2000")]
        [TestCase("2099-01-01T00:00:00Z", "invalid")]
        [TestCase("p1", "")]
        public async Task InvalidSessionsAreRejected(string original, string replacement)
        {
            var handler = new Handler();
            using var client = await Connect(handler, Accounts);
            handler.Posts.Enqueue(("login", null, "{\"username\":\"a\",\"password\":\"p\"}"));
            handler.Success(SESSION.Replace(original, replacement));
            Assert.ThrowsAsync<InvalidDataException>(() => client.SignInAsync("a", "p", false));
        }

        [Test]
        public async Task ASessionCannotBeRedirectedToAnotherPathOrChangeIdentity()
        {
            var handler = new Handler();
            using var client = await Connect(handler, Accounts);
            handler.Posts.Enqueue(("login", null, "{\"username\":\"a\",\"password\":\"p\"}"));
            handler.Success(SESSION);
            var session = await client.SignInAsync("a", "p", false);
            var other = new Handler();
            other.Success(Accounts);
            using var second = await LeaderboardClient.ConnectAsync(new Uri(Address, "/other/"), other, TimeSpan.FromSeconds(1));
            Assert.ThrowsAsync<ArgumentException>(() => second.GetProfileAsync(session));
            Assert.ThrowsAsync<ArgumentException>(() => second.LogoutAsync(session));
            Assert.AreEqual(1, other.Requests.Count);
            handler.Posts.Enqueue(("profile", "Bearer test-token", null));
            handler.Success(ACCOUNT.Replace("p1", "p2"));
            Assert.ThrowsAsync<InvalidDataException>(() => client.GetProfileAsync(session));
        }

        [TestCase("http://example.org/")]
        [TestCase("https://user:pass@example.org/")]
        [TestCase("https://example.org/api?q=1")]
        [TestCase("https://example.org/api#other")]
        [TestCase("file:///tmp/provider")]
        public void RejectsInvalidDestinations(string address)
        {
            Assert.ThrowsAsync<ArgumentException>(() => LeaderboardClient.ConnectAsync(new Uri(address)));
        }

        [Test]
        public async Task DiscoveryPreservesPrefixAndAllowsDifferentReplayAndEngineVersions()
        {
            var handler = new Handler();
            using var client = await Connect(handler);
            Assert.AreEqual("https://example.org/yarg/api/provider/info", handler.Requests[0].AbsoluteUri);
            Assert.AreEqual("Example", client.Provider.DisplayName);
            Assert.AreEqual(99, client.Provider.ReplayVersion);
            Assert.IsEmpty(client.Provider.EnginePresets);
            Assert.IsTrue(client.Provider.SupportsLeaderboardRead);
        }

        [TestCase("'supportsBand':true,", "")]
        [TestCase("'supportsBand':true", "'supportsBand':'true'")]
        [TestCase("'supportsAccounts':false", "'supportsAccounts':false,'supportsAccounts':true")]
        [TestCase("'supportsReplayUpload':false", "'supportsReplayUpload':true")]
        [TestCase("'supportsAccountRegistration':false", "'supportsAccountRegistration':true")]
        [TestCase("'extra':true", "'enginePresets':['Default','Default']")]
        [TestCase("'engineVersion':0", "'engineVersion':-1")]
        [TestCase("'supportsBand':true", "'supportsBand':null")]
        [TestCase("'engineVersion':0", "'engineVersion':1.5")]
        [TestCase("'engineVersion':0", "'engineVersion':2147483648")]
        [TestCase("'displayName':'Example'", "'displayName':1")]
        [TestCase("'extra':true", "'enginePresets':[null]")]
        [TestCase("'extra':true", "'enginePresets':[]")]
        [TestCase("'extra':true", "'enginePresets':null")]
        public void RejectsInvalidDiscovery(string original, string replacement)
        {
            Assert.ThrowsAsync<InvalidDataException>(() => Connect(new Handler(), INFO.Replace(original, replacement)));
        }

        [Test]
        public void RejectsIncompatibleApiVersion()
        {
            Assert.ThrowsAsync<NotSupportedException>(() => Connect(new Handler(), INFO.Replace("v1", "v2")));
        }

        [Test]
        public async Task EligibilityIsIndependentOfBoardReadsAndUploads()
        {
            var handler = new Handler();
            using var client = await Connect(handler, INFO.Replace("'supportsLeaderboardRead':true", "'supportsLeaderboardRead':false"));
            handler.Success("{'songEligible':true,'submissionAllowed':false,'sourceFamily':'yarg','reasonCode':'paused'}");
            var status = await client.GetSongStatusAsync(Song);
            Assert.AreEqual($"/yarg/api/songs/{HASH}/status", handler.Requests[1].AbsolutePath);
            Assert.IsTrue(status.SongEligible);
            Assert.IsFalse(status.SubmissionAllowed);
            Assert.AreEqual("paused", status.ReasonCode);
            Assert.ThrowsAsync<NotSupportedException>(() => client.GetSoloAsync(Song, Guitar));
            Assert.AreEqual(2, handler.Requests.Count);
        }

        [Test]
        public async Task UnknownSongIsAStatusAndDisabledBandsAreNotRequested()
        {
            var handler = new Handler();
            using var client = await Connect(handler, INFO.Replace("'supportsBand':true", "'supportsBand':false"));
            handler.Success("{'songEligible':false,'submissionAllowed':false,'sourceFamily':null,'reasonCode':'unknown'}");
            Assert.IsFalse((await client.GetSongStatusAsync(Song)).SongEligible);
            Assert.ThrowsAsync<NotSupportedException>(() => client.GetBandAsync(Song));
            Assert.AreEqual(2, handler.Requests.Count);
        }

        [Test]
        public async Task VocalBoardPreservesFiltersAndEscapesCursorAndPreset()
        {
            var handler = new Handler();
            using var client = await Connect(handler, INFO.Replace("'extra':true", "'enginePresets':['Default','A&B +']"));
            var board = new SoloBoard(GameMode.Vocals, Instrument.Harmony, Difficulty.Expert, VocalChartSelection.Harm2);
            handler.Success("{'entries':[],'nextCursor':'x/y+=&'}");
            handler.Success("{'entries':[],'nextCursor':null}");
            var page = await client.GetSoloAsync(Song, board, "A&B +", 10);
            var last = await client.GetSoloAsync(Song, board, "A&B +", 10, page.NextCursor);
            string path = $"/yarg/api/leaderboards/song/{HASH}/solo?gameMode=Vocals&instrument=Harmony" +
                "&difficulty=Expert&vocalSelection=Harm2&enginePreset=A%26B%20%2B&limit=10";
            Assert.AreEqual(path, handler.Requests[1].PathAndQuery);
            Assert.AreEqual(path + "&cursor=x%2Fy%2B%3D%26", handler.Requests[2].PathAndQuery);
            Assert.IsEmpty(last.Entries);
            Assert.IsNull(last.NextCursor);
        }

        [Test]
        public async Task DefaultPresetAndOptionalReplayLinks()
        {
            var handler = new Handler();
            using var client = await Connect(handler, INFO.Replace("'extra':true", "'enginePresets':['Default']"));
            string row = SOLO.Replace("'rank':1", "'rank':1,'enginePreset':'Default','replayUrl':'file/1.replay'");
            string other = row.Replace("file/1.replay", "../secret").Replace("'entryId':'1'", "'entryId':'2'");
            handler.Success($"{{'entries':[{row},{other}],'nextCursor':null}}");
            var page = await client.GetSoloAsync(Song, Guitar);
            Assert.AreEqual("Default", page.Entries[0].EnginePreset);
            Assert.AreEqual("file/1.replay", page.Entries[0].ReplayUrl);
            Assert.IsNull(page.Entries[1].ReplayUrl);
            Assert.IsNull(page.Entries[0].ExpertPercentage);
            Assert.ThrowsAsync<ArgumentException>(() => client.GetSoloAsync(Song, Guitar, "default"));
        }

        [Test]
        public async Task BandPreservesTiesGapsGuestsAndBothScoreFormats()
        {
            var handler = new Handler();
            using var client = await Connect(handler);
            string row = SOLO.Replace(PLAYER, GUEST + "," + PLAYER);
            string next = row.Replace("'entryId':'1'", "'entryId':'2'").Replace("'score':120", "'score':3000000000");
            string third = row.Replace("'entryId':'1'", "'entryId':'3'").Replace("'rank':1", "'rank':3");
            row = row.Replace("'rank':1", "'rank':1,'expertReferenceScore':100");
            handler.Success($"{{'entries':[{row},{next},{third}],'nextCursor':null}}");
            var entries = (await client.GetBandAsync(Song)).Entries;
            Assert.AreEqual($"/yarg/api/leaderboards/song/{HASH}/band?limit=25", handler.Requests[1].PathAndQuery);
            Assert.AreEqual(120d, entries[0].ExpertPercentage);
            Assert.IsTrue(entries[0].Slots[0].IsGuest);
            Assert.AreEqual("Alice", entries[0].Slots[1].DisplayName);
            Assert.AreEqual(1, entries[1].Rank);
            Assert.AreEqual(3000000000L, entries[1].Score);
            Assert.IsNull(entries[1].ExpertPercentage);
            Assert.AreEqual(3, entries[2].Rank);
        }

        [TestCase("'rank':1", "'rank':0")]
        [TestCase("'score':120", "'score':'120'")]
        [TestCase("Expert", "Hard")]
        [TestCase("Expert", "4")]
        [TestCase(HASH, "0123456789abcdef0123456789abcdef01234567")]
        [TestCase(PLAYER, GUEST)]
        [TestCase(PLAYER, PLAYER + "," + GUEST)]
        [TestCase("Expert", "expert")]
        [TestCase("'rank':1", "'rank':null")]
        [TestCase("'score':120", "'score':1.5")]
        [TestCase("'entryId':'1'", "'entryId':1")]
        [TestCase("'rank':1", "'rank':1,'expertReferenceScore':null")]
        [TestCase("'difficulty':'Expert'", "'difficulty':'Expert','vocalSelection':null")]
        [TestCase(PLAYER, "null")]
        [TestCase(PLAYER, "{'gameMode':'FiveFretGuitar','instrument':'FiveFretGuitar','difficulty':'Expert'}")]
        public async Task RejectsMalformedAndMismatchedStandings(string original, string replacement)
        {
            var handler = new Handler();
            using var client = await Connect(handler);
            handler.Success("{'entries':[" + SOLO.Replace(original, replacement) + "],'nextCursor':null}");
            Assert.ThrowsAsync<InvalidDataException>(() => client.GetSoloAsync(Song, Guitar));
        }

        [TestCase("{'songEligible':true,'submissionAllowed':true,'reasonCode':null}")]
        [TestCase("{'songEligible':true,'submissionAllowed':false,'sourceFamily':null,'reasonCode':null}")]
        [TestCase("{'songEligible':false,'submissionAllowed':true,'sourceFamily':null,'reasonCode':null}")]
        public async Task RejectsIncompleteOrInconsistentStatus(string status)
        {
            var handler = new Handler();
            using var client = await Connect(handler);
            handler.Success(status);
            Assert.ThrowsAsync<InvalidDataException>(() => client.GetSongStatusAsync(Song));
        }

        [Test]
        public async Task AcceptsOptionalReleaseMetadataAndNullReason()
        {
            var handler = new Handler();
            using var client = await Connect(handler);
            var id = Guid.NewGuid();
            handler.Success($@"{{'songEligible':true,'submissionAllowed':true,'reasonCode':null,'sourceFamily':null,
                'releaseId':'{id}','profileId':null,'releaseTag':'2026-01-01T00:00:00Z'}}");
            var status = await client.GetSongStatusAsync(Song);
            Assert.AreEqual(id, status.ReleaseId);
            Assert.AreEqual("2026-01-01T00:00:00Z", status.ReleaseTag);
        }

        [Test]
        public async Task AcceptsVocalPartAndIgnoresInvalidReplayLink()
        {
            var handler = new Handler();
            using var client = await Connect(handler);
            var board = new SoloBoard(GameMode.Vocals, Instrument.Harmony, Difficulty.Expert, VocalChartSelection.Harm2);
            string row = SOLO.Replace("'gameMode':'FiveFretGuitar'", "'gameMode':'Vocals','vocalSelection':'Harm2'")
                .Replace("'instrument':'FiveFretGuitar'", "'instrument':'Harmony'").Replace("'rank':1", "'rank':1,'replayUrl':{}");
            handler.Success($"{{'entries':[{row}],'nextCursor':null}}");
            var entry = (await client.GetSoloAsync(Song, board)).Entries[0];
            Assert.AreEqual(board, entry.Slots[0].Part);
            Assert.IsNull(entry.ReplayUrl);
        }

        private static Standing ReplayStanding(string path = "file/replay/1.replay")
        {
            var row = SOLO.Replace("'rank':1", $"'rank':1,'replayUrl':'{path}'");
            return ProviderResponse<Standing>.Parse(HttpStatusCode.OK, "{'success':true,'data':" + row + "}");
        }

        private static HttpResponseMessage ReplayResponse(byte[] bytes, HttpStatusCode status = HttpStatusCode.OK,
            string mediaType = "application/octet-stream")
        {
            var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(bytes) };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
            return response;
        }

        private static byte[] RecordReplay(string directory, string scenario)
        {
            var song = LeaderboardBoardTests.Song(AvailableParts.Default);
            var hash = scenario == "different song" ? HashWrapper.FromString(new string('a', 40)) : Song;
            ProductionObjects.SetMember(song, "_hash", hash);
            ProductionObjects.SetMember(song, "_name", new SortString("Test"));
            ProductionObjects.SetMember(song, "_artist", new SortString("Artist"));
            ProductionObjects.SetMember(song, "_charter", new SortString("Charter"));
            var profile = new YargProfile { Name = "Player", CurrentInstrument = Instrument.FiveFretGuitar };
            var parameters = EnginePreset.Default.FiveFretGuitar.Create(Array.Empty<float>(), Array.Empty<float>(), false);
            parameters.SongSpeed = scenario == "invalid speed" ? double.NaN : 1;
            var stats = new GuitarStats();
            var inputs = new[] { GameInput.Create(scenario == "invalid input" ? double.NaN : 0, GuitarAction.Fret1, true) };
            var frame = new ReplayFrame(profile, parameters, stats, inputs);
            var data = new ReplayData(new(), new(), new(), false, new[] { frame, frame }, Array.Empty<double>());
            var player = new GuitarReplayStats(profile.Name, false, stats);
            var pauses = scenario == "invalid pause" ? new[] { new PauseInfo { PauseLength = -1 } } : Array.Empty<PauseInfo>();
            var (saved, info) = ReplayIO.TrySerialize(directory, song, 1, 60, 0, StarAmount.None,
                pauses, false, new ReplayStats[] { player, player }, data);
            Assert.IsTrue(saved);
            return File.ReadAllBytes(info.FilePath);
        }

        [TestCase("valid")]
        [TestCase("different song")]
        [TestCase("corrupt data")]
        [TestCase("invalid speed")]
        [TestCase("invalid input")]
        [TestCase("invalid pause")]
        public async Task ReplayDownloadChecksTheWholeRecordingForTheRequestedSong(string scenario)
        {
            string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;
            try
            {
                var bytes = RecordReplay(directory, scenario);
                if (scenario == "corrupt data")
                {
                    bytes[^1] ^= 1;
                }
                var handler = new Handler();
                handler.Responses.Enqueue(ReplayResponse(bytes));
                string path = Path.Combine(directory, "download.tmp");
                Task<ReplayInfo> Download() => ReplayDownload.DownloadAsync(Address, ReplayStanding(), path, default, handler);
                if (scenario == "valid")
                {
                    var info = await Download();
                    Assert.AreEqual(2, info.Stats.Length);
                    CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
                }
                else
                {
                    Assert.ThrowsAsync<InvalidDataException>(() => Download());
                }
                CollectionAssert.AreEqual(new[] { new Uri("https://example.org/yarg/api/file/replay/1.replay") }, handler.Requests);
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        [TestCase("../outside")]
        [TestCase("file/../outside")]
        [TestCase("//other.example/file")]
        [TestCase("https://other.example/file")]
        [TestCase("file/%2e%2e/path")]
        [TestCase("file/data?token=value")]
        public void BadReplayPathsNeverStartADownload(string url)
        {
            var handler = new Handler();
            var entry = ReplayStanding(url);
            Assert.IsNull(entry.ReplayUrl);
            Assert.ThrowsAsync<InvalidOperationException>(() =>
                ReplayDownload.DownloadAsync(Address, entry, null, default, handler));
            Assert.IsEmpty(handler.Requests);
        }

        [TestCase(HttpStatusCode.Redirect, "application/octet-stream", 1)]
        [TestCase(HttpStatusCode.PartialContent, "application/octet-stream", 1)]
        [TestCase(HttpStatusCode.OK, "text/html", 1)]
        [TestCase(HttpStatusCode.OK, "application/octet-stream", 33554433)]
        public void RejectsUnexpectedReplayResponses(HttpStatusCode status, string type, long size)
        {
            var handler = new Handler();
            var response = ReplayResponse(new byte[1], status, type);
            response.Content.Headers.ContentLength = size;
            handler.Responses.Enqueue(response);
            string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            try
            {
                Assert.ThrowsAsync<InvalidDataException>(() =>
                    ReplayDownload.DownloadAsync(Address, ReplayStanding(), path, default, handler));
                Assert.AreEqual(1, handler.Requests.Count);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Test]
        public void StreamingLimitAppliesWithoutContentLength()
        {
            using var content = new ByteArrayContent(new byte[8193]);
            content.Headers.ContentLength = null;
            using var output = new MemoryStream();
            Assert.ThrowsAsync<InvalidDataException>(() => LeaderboardClient.CopyBodyAsync(content, output, 8192, default));
            Assert.LessOrEqual(output.Length, 8192);
        }

        [Test]
        public async Task ProviderErrorRetainsRecoveryInformation()
        {
            var handler = new Handler();
            using var client = await Connect(handler);
            handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.Conflict)
            {
                Content = new StringContent(@"{""status"":409,""code"":""cursor_expired"",""retryable"":false}")
            });
            var error = Assert.ThrowsAsync<ProviderException>(() => client.GetBandAsync(Song, cursor: "expired"));
            Assert.AreEqual(HttpStatusCode.Conflict, error.Status);
            Assert.AreEqual("cursor_expired", error.Code);
            Assert.IsFalse(error.Retryable);
        }

        [Test]
        public async Task RejectsInvalidFiltersBeforeSending()
        {
            var handler = new Handler();
            using var client = await Connect(handler);
            Assert.Throws<ArgumentException>(() => new SoloBoard(GameMode.Vocals, Instrument.Vocals, Difficulty.Easy));
            Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetBandAsync(Song, 101));
            Assert.ThrowsAsync<ArgumentException>(() => client.GetBandAsync(Song, cursor: ""));
            Assert.AreEqual(1, handler.Requests.Count);
        }

        [Test]
        public async Task RedirectCannotReplaceTheProvider()
        {
            var handler = new Handler();
            using var client = await Connect(handler);
            var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
            redirect.Headers.Location = new Uri("https://other.example.org/");
            handler.Responses.Enqueue(redirect);
            Assert.ThrowsAsync<InvalidDataException>(() => client.GetSongStatusAsync(Song));
            Assert.AreEqual(2, handler.Requests.Count);
        }

        private sealed class UnseekableStream : MemoryStream
        {
            public override bool CanSeek => false;

            public UnseekableStream(byte[] bytes) : base(bytes)
            {
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task LimitsResponseSize(bool knownLength)
        {
            var handler = new Handler();
            using var client = await Connect(handler);
            // Valid JSON padded beyond the limit, so a parser error cannot mask unbounded buffering.
            var bytes = System.Text.Encoding.UTF8.GetBytes(@"{""success"":true,""data"":{""entries"":[],""nextCursor"":null}}"
                .PadRight(2 * 1024 * 1024 + 1));
            handler.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = knownLength ? new ByteArrayContent(bytes) : new StreamContent(new UnseekableStream(bytes))
            });
            Assert.ThrowsAsync<InvalidDataException>(() => client.GetBandAsync(Song));
        }

        [Test]
        public void DistinguishesTimeoutFromCallerCancellation()
        {
            Assert.ThrowsAsync<TimeoutException>(() =>
                LeaderboardClient.ConnectAsync(Address, new Handler(), TimeSpan.FromMilliseconds(50)));
            using var source = new CancellationTokenSource();
            var request = LeaderboardClient.ConnectAsync(Address, new Handler(), TimeSpan.FromSeconds(1), source.Token);
            source.Cancel();
            Assert.CatchAsync<OperationCanceledException>(() => request);
        }
    }
}
