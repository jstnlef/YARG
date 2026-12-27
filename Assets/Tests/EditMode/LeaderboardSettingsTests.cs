using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using YARG.Core.Game;
using YARG.Leaderboards;
using static YARG.Tests.EditMode.ProductionObjects;

namespace YARG.Tests.EditMode
{
    public class LeaderboardSettingsTests
    {
        private static readonly Uri Official = new("https://official.example.org/");
        private static readonly Uri First = new("https://example.org/api/");
        private static readonly Uri Second = new("https://example.org/other/");

        [TestCase("https://EXAMPLE.org:443/api", "https://example.org/api/")]
        [TestCase("http://localhost:5080/boards/", "http://localhost:5080/boards/")]
        [TestCase("example.org", null)]
        [TestCase("http://example.org", null)]
        [TestCase("https://user:pass@example.org", null)]
        [TestCase("https://example.org/?key=value", null)]
        [TestCase("https://example.org/#fragment", null)]
        public void ProviderInputUsesTheSameDestinationRulesAsSavedSettings(string input, string expected)
        {
            Assert.AreEqual(expected, LeaderboardSettings.ParseAddress(input)?.AbsoluteUri);
        }

        [Test]
        public void OfficialAndCustomProvidersCanBeEnabledIndependently()
        {
            var settings = new LeaderboardSettings(Official);
            settings.Add(First, "Community");
            Assert.IsEmpty(settings.EnabledProviders);
            settings.SetEnabled(Official, true);
            settings.Add(Second, "Another");
            settings.SetEnabled(First, true);
            settings.SetEnabled(new Uri("https://EXAMPLE.org:443/api"), true);
            CollectionAssert.AreEquivalent(new[] { Official, First }, settings.EnabledProviders);

            settings.SetEnabled(Official, false);
            settings.SetEnabled(Official, false);
            settings.Remove(Second);
            CollectionAssert.AreEqual(new[] { First }, settings.EnabledProviders);
            settings.SetEnabled(First, false);
            Assert.IsEmpty(settings.EnabledProviders);
            Assert.AreEqual("Community", settings.CustomProviders[First]);
            Assert.Throws<ArgumentException>(() => settings.SetEnabled(Second, true));
        }

        [Test]
        public void OfficialProviderCannotBeOverriddenOrRemoved()
        {
            var settings = new LeaderboardSettings(Official);
            settings.SetEnabled(Official, true);
            Assert.Throws<ArgumentException>(() => settings.Add(new Uri("https://OFFICIAL.example.org:443"), "Other"));
            Assert.Throws<ArgumentException>(() => settings.Edit(Official, First, "New"));
            Assert.Throws<ArgumentException>(() => settings.Remove(Official));
            CollectionAssert.AreEqual(new[] { Official }, settings.EnabledProviders);
        }

        [Test]
        public void OnlyTheChangedDestinationNeedsToBeEnabledAgain()
        {
            var settings = new LeaderboardSettings(Official);
            var equivalent = new Uri("https://EXAMPLE.org:443/api");
            settings.Add(equivalent, "First");
            settings.SetEnabled(Official, true);
            settings.SetEnabled(equivalent, true);
            Assert.Throws<ArgumentException>(() => settings.Add(First, "Duplicate"));
            settings.Edit(First, equivalent, "  Renamed  ");
            Assert.AreEqual("Renamed", settings.CustomProviders[First]);
            CollectionAssert.AreEquivalent(new[] { First, Official }, settings.EnabledProviders);
            settings.Edit(First, Second, "Renamed");
            CollectionAssert.AreEqual(new[] { Official }, settings.EnabledProviders);
            Assert.IsFalse(settings.CustomProviders.ContainsKey(First));
            settings.SetEnabled(Second, true);
            settings.Remove(Second);
            CollectionAssert.AreEqual(new[] { Official }, settings.EnabledProviders);
        }

        [Test]
        public void RejectedEditLeavesEnabledProvidersAlone()
        {
            var settings = new LeaderboardSettings();
            settings.Add(First, "First");
            settings.Add(Second, "Second");
            settings.SetEnabled(First, true);
            Assert.Throws<ArgumentException>(() => settings.Edit(First, Second, "Replacement"));
            Assert.Throws<ArgumentException>(() => settings.Edit(First, new Uri("http://example.org"), "Other"));
            Assert.Throws<ArgumentException>(() => settings.Edit(First, First, " "));
            Assert.AreEqual("First", settings.CustomProviders[First]);
            Assert.AreEqual("Second", settings.CustomProviders[Second]);
            CollectionAssert.AreEqual(new[] { First }, settings.EnabledProviders);
        }

        [Test]
        public void SettingsFileRoundTripsMultipleEnabledProvidersAndLocalLabels()
        {
            WithSettingsFile((file, container, path) =>
            {
                var providers = (LeaderboardSettings) GetMember(container, "Leaderboards");
                providers.Add(First, "Café");
                var local = new Uri("http://127.0.0.1:5080/");
                providers.Add(local, "Local");
                providers.SetEnabled(First, true);
                providers.SetEnabled(local, true);
                Call(file, "Save", container);
                var restored = Call(file, "Load");
                var saved = (LeaderboardSettings) GetMember(restored, "Leaderboards");
                CollectionAssert.AreEquivalent(new[] { First, local }, saved.EnabledProviders);
                Assert.AreEqual("Café", saved.CustomProviders[First]);
                Assert.AreEqual(2, saved.CustomProviders.Count);
                saved.SetEnabled(First, false);
                Call(file, "Save", restored);
                var updated = (LeaderboardSettings) GetMember(Call(file, "Load"), "Leaderboards");
                CollectionAssert.AreEqual(new[] { local }, updated.EnabledProviders);
                Assert.AreEqual(2, updated.CustomProviders.Count);
            });
        }

        [Test]
        public void LoadingIgnoresUnknownOrMalformedDestinationsAndKeepsValidOnes()
        {
            WithSettingsFile((file, container, path) =>
            {
                File.WriteAllText(path, @"{
                    ""ShowFlashingLightsDialog"":false,
                    ""Leaderboards"":{
                        ""OfficialProvider"":""https://spoof.example.org/"",
                        ""EnabledProviders"":[
                            ""https://missing.example.org/"", ""https://spoof.example.org/"", null, {},
                            ""https://example.org/api"", ""https://example.org/api/""
                        ],
                        ""CustomProviders"":{
                            ""http://example.org/"":""Insecure"",
                            ""https://user:pass@example.org/"":""Credentials"",
                            ""https://example.org/api"":""Valid"",
                            ""https://example.org/api/"":""Duplicate"",
                            ""https://other.example.org/"":{}
                        }
                    }
                }");
                var loaded = Call(file, "Load");
                Assert.IsFalse((bool) GetMember(loaded, "ShowFlashingLightsDialog"));
                var settings = (LeaderboardSettings) GetMember(loaded, "Leaderboards");
                CollectionAssert.AreEqual(new[] { First }, settings.EnabledProviders);
                Assert.IsNull(settings.OfficialProvider);
                Assert.AreEqual(1, settings.CustomProviders.Count);
                Assert.AreEqual("Valid", settings.CustomProviders[First]);
            });
        }

        internal sealed class Tokens : ITokenStore
        {
            private readonly Dictionary<string, string> _tokens = new();
            public int Count => _tokens.Count;
            public bool Available = true;
            public Action OnWrite;

            public Task<bool> WriteAsync(string key, string token)
            {
                bool written = Available && _tokens.TryAdd(key, token);
                OnWrite?.Invoke();
                return Task.FromResult(written);
            }

            public Task<string> ReadAsync(string key) =>
                Task.FromResult(Available && _tokens.TryGetValue(key, out string value) ? value : null);
            public Task DeleteAsync(string key) => Task.FromResult(_tokens.Remove(key));
        }

        internal static LeaderboardSession Session(Uri provider, string id, string token = "test-secret",
            string displayName = "Alice")
        {
            var account = ProviderResponse<PlayerAccount>.Parse(HttpStatusCode.OK,
                "{\"success\":true,\"data\":{\"accountId\":\"" + id + "\",\"displayName\":\"" + displayName + "\"}}");
            return new LeaderboardSession(provider, account, DateTimeOffset.UtcNow.AddDays(1), token);
        }

        internal static LeaderboardSettings Reload(LeaderboardSettings settings, string from = null, string to = null)
        {
            LeaderboardSettings saved = null;
            WithSettingsFile((file, container, path) =>
            {
                SetMember(container, "Leaderboards", settings);
                Call(file, "Save", container);
                string json = File.ReadAllText(path);
                StringAssert.DoesNotContain("test-secret", json);
                if (from != null)
                {
                    StringAssert.Contains(from, json);
                    File.WriteAllText(path, json.Replace(from, to));
                }
                saved = (LeaderboardSettings) GetMember(Call(file, "Load"), "Leaderboards");
                saved.Tokens = settings.Tokens;
            });
            return saved;
        }

        [Test]
        public async Task SubmissionsAreOptInPerProfileAndDestinationIndependentOfBrowsing()
        {
            var settings = new LeaderboardSettings { Tokens = new Tokens() };
            settings.Add(First, "One");
            settings.Add(Second, "Two");
            settings.SetEnabled(First, true);
            var alice = Guid.NewGuid();
            var bob = Guid.NewGuid();
            var link = await settings.LinkAsync(alice, Session(First, "a"));
            await settings.LinkAsync(bob, Session(First, "b"));
            var other = await settings.LinkAsync(alice, Session(Second, "a"));
            Assert.AreEqual(SubmissionMode.Off, settings.GetSubmissionMode(First, new[] { alice }));
            link.Submissions = SubmissionMode.Automatic;
            other.Submissions = SubmissionMode.Ask;
            settings.SetEnabled(First, false);
            settings.Edit(First, First, "Renamed");
            settings = Reload(settings);
            Assert.IsEmpty(settings.EnabledProviders);
            Assert.AreEqual(SubmissionMode.Automatic, settings.GetSubmissionMode(First, new[] { alice }));
            Assert.AreEqual(SubmissionMode.Ask, settings.GetSubmissionMode(Second, new[] { alice }));
            Assert.AreEqual(SubmissionMode.Off, settings.GetSubmissionMode(First, new[] { bob }));
            Assert.AreEqual(SubmissionMode.Off, Reload(settings, "Automatic", "Unknown")
                .FindLink(First, alice).Submissions);
        }

        [Test]
        public async Task RenewalKeepsTheCurrentConsentButRelinkingOrMovingProvidersResetsIt()
        {
            var store = new Tokens();
            var settings = new LeaderboardSettings { Tokens = store };
            settings.Add(First, "One");
            var id = Guid.NewGuid();
            var link = await settings.LinkAsync(id, Session(First, "a"));
            link.Submissions = SubmissionMode.Automatic;
            settings.ForgetSession(link);
            settings = Reload(settings);
            link = settings.FindLink(First, id);
            Assert.IsTrue(link.RequiresSignIn);
            Assert.AreEqual(SubmissionMode.Automatic, link.Submissions);
            store.OnWrite = () => link.Submissions = SubmissionMode.Ask;
            var renewed = await settings.LinkAsync(id, Session(First, "a"));
            store.OnWrite = null;
            Assert.AreEqual(SubmissionMode.Ask, renewed.Submissions);
            settings.Unlink(renewed);
            Assert.AreEqual(SubmissionMode.Off, renewed.Submissions);
            var replacement = await settings.LinkAsync(id, Session(First, "b"));
            Assert.AreEqual(SubmissionMode.Off, replacement.Submissions);
            replacement.Submissions = SubmissionMode.Automatic;
            settings.Edit(First, Second, "Moved");
            var moved = await settings.LinkAsync(id, Session(Second, "b"));
            Assert.AreEqual(SubmissionMode.Off, moved.Submissions);
        }

        [Test]
        public async Task BandsRequireEveryoneToOptInAndGuestsAlwaysNeedConfirmation()
        {
            var settings = new LeaderboardSettings(Official) { Tokens = new Tokens() };
            var alice = Guid.NewGuid();
            var bob = Guid.NewGuid();
            var guest = Guid.NewGuid();
            var first = await settings.LinkAsync(alice, Session(Official, "a"));
            var second = await settings.LinkAsync(bob, Session(Official, "b"));
            SubmissionMode Mode(params Guid[] profiles) => settings.GetSubmissionMode(Official, profiles);

            first.Submissions = SubmissionMode.Automatic;
            Assert.AreEqual(SubmissionMode.Off, Mode(alice, bob));
            Assert.AreEqual(SubmissionMode.Off, Mode(guest));
            Assert.AreEqual(SubmissionMode.Off, Mode());
            second.Submissions = SubmissionMode.Ask;
            Assert.AreEqual(SubmissionMode.Ask, Mode(alice, bob));
            Assert.AreEqual(SubmissionMode.Ask, Mode(bob, alice));
            second.Submissions = SubmissionMode.Automatic;
            Assert.AreEqual(SubmissionMode.Automatic, Mode(bob, alice));
            Assert.AreEqual(SubmissionMode.Ask, Mode(alice, guest, bob));
            Assert.AreEqual(SubmissionMode.Ask, Mode(Guid.Empty, alice));
            var duplicate = await settings.LinkAsync(guest, Session(Official, "a"));
            duplicate.Submissions = SubmissionMode.Automatic;
            Assert.AreEqual(SubmissionMode.Off, Mode(alice, guest));
            first.Submissions = SubmissionMode.Off;
            Assert.AreEqual(SubmissionMode.Off, Mode(bob, alice, Guid.Empty));
        }

        [Test]
        public async Task PublicationRequiresEveryPlayerAtSongStartAndSurvivesOnlyWhileConsented()
        {
            var settings = new LeaderboardSettings { Tokens = new Tokens() };
            settings.Add(First, "First");
            settings.Add(Second, "Second");
            var profiles = new[] { Guid.NewGuid(), Guid.NewGuid() };
            var alice = await settings.LinkAsync(profiles[0], Session(First, "a"));
            alice.Submissions = SubmissionMode.Automatic;
            var solo = settings.CaptureTargets(new[] { profiles[0] }).Single();
            Assert.IsFalse(solo.PublishReplay);
            alice.PublishReplays = true;
            Assert.IsFalse(solo.PublishReplay);
            Assert.IsTrue(solo.IsCurrent(settings, new[] { profiles[0] }));
            Assert.IsFalse(settings.CaptureTargets(profiles).Single().PublishReplay);
            var bob = await settings.LinkAsync(profiles[1], Session(First, "b"));
            bob.Submissions = SubmissionMode.Ask;
            Assert.IsFalse(settings.CaptureTargets(profiles).Single().PublishReplay);
            bob.PublishReplays = true;
            var band = settings.CaptureTargets(profiles).Single();
            Assert.IsTrue(band.PublishReplay);
            Assert.IsTrue(band.IsCurrent(Reload(settings), profiles));
            Assert.IsFalse(band.IsCurrent(Reload(settings, "PublicReplayConsentId", "Unknown"), profiles));
            var other = await settings.LinkAsync(profiles[0], Session(Second, "a"));
            other.Submissions = SubmissionMode.Automatic;
            Assert.IsFalse(other.PublishReplays);
            var renewed = await settings.LinkAsync(profiles[1], Session(First, "b", "new"));
            Assert.IsTrue(band.IsCurrent(settings, profiles));
            renewed.PublishReplays = false;
            renewed.PublishReplays = true;
            Assert.IsFalse(band.IsCurrent(settings, profiles));
            alice.PublishReplays = false;
            Assert.IsTrue(solo.IsCurrent(settings, new[] { profiles[0] }));
            renewed.Submissions = SubmissionMode.Off;
            renewed.Submissions = SubmissionMode.Automatic;
            Assert.IsFalse(renewed.PublishReplays);
        }

        [Test]
        public async Task SubmissionTargetsPreserveSlotOrderAndGuestPositionsAcrossProviders()
        {
            var settings = new LeaderboardSettings(Official) { Tokens = new Tokens() };
            var alice = Guid.NewGuid();
            var bob = Guid.NewGuid();
            var profiles = new[] { bob, alice };
            settings.Add(First, "One");
            settings.Add(Second, "Browsing");
            settings.SetEnabled(Second, true);
            Assert.IsFalse(settings.HasSubmissionPreferences);
            (await settings.LinkAsync(alice, Session(First, "a"))).Submissions = SubmissionMode.Automatic;
            (await settings.LinkAsync(bob, Session(Official, "b2"))).Submissions = SubmissionMode.Automatic;
            (await settings.LinkAsync(alice, Session(Official, "a2"))).Submissions = SubmissionMode.Automatic;

            var targets = settings.CaptureTargets(profiles);
            Assert.AreEqual(2, targets.Count);
            var first = targets.Find(t => t.Provider == First);
            var official = targets.Find(t => t.Provider == Official);
            Assert.AreEqual(SubmissionMode.Ask, first.Mode);
            CollectionAssert.AreEqual(new[] { null, "a" }, first.AccountIds);
            Assert.AreEqual(SubmissionMode.Automatic, official.Mode);
            CollectionAssert.AreEqual(new[] { "b2", "a2" }, official.AccountIds);
            Assert.IsTrue(first.IsCurrent(settings, profiles));
            Assert.IsFalse(official.IsCurrent(settings, new[] { alice, bob }));

            // A new link cannot claim a guest slot, even if the provider would still ask for permission.
            (await settings.LinkAsync(bob, Session(First, "b"))).Submissions = SubmissionMode.Ask;
            Assert.IsFalse(first.IsCurrent(settings, profiles));
            Assert.IsNull(first.AccountIds[0]);
            var renewed = await settings.LinkAsync(bob, Session(Official, "b2", "replacement"));
            Assert.IsTrue(official.IsCurrent(settings, profiles));
            renewed.Submissions = SubmissionMode.Ask;
            Assert.IsFalse(official.IsCurrent(settings, profiles));
            settings.Unlink(renewed);
            (await settings.LinkAsync(bob, Session(Official, "other"))).Submissions = SubmissionMode.Automatic;
            Assert.IsFalse(official.IsCurrent(settings, profiles));
        }

        [Test]
        public async Task MyRanksOnlyOffersConnectedHumanPlayersOnTheSelectedProvider()
        {
            using var temporary = new TemporarySettings();
            var providers = (LeaderboardSettings) GetMember(temporary.Current, "Leaderboards");
            providers.Tokens = new Tokens();
            providers.Add(First, "First");
            providers.Add(Second, "Second");
            providers.SetEnabled(First, true);

            var container = Find("YARG.Player.PlayerContainer");
            var players = (IList) GetMember(container, "_players");
            var browser = Find("YARG.Menu.MusicLibrary.LeaderboardBrowser");
            IEnumerable<(YargProfile, LeaderboardLink)> Choices(Uri provider) =>
                (IEnumerable<(YargProfile, LeaderboardLink)>) Call(browser, "LinkedPlayers", provider);

            var profile = new YargProfile(Guid.NewGuid());
            var first = await providers.LinkAsync(profile.Id, Session(First, "1"));
            var second = await providers.LinkAsync(profile.Id, Session(Second, "2"));
            Assert.IsEmpty(Choices(First));
            var player = Call(container, "CreatePlaceholderPlayer", profile);
            players.Add(player);
            try
            {
                CollectionAssert.AreEqual(new[] { (profile, first) }, Choices(First));
                providers.SetEnabled(Second, true);
                CollectionAssert.AreEqual(new[] { (profile, first) }, Choices(First));
                CollectionAssert.AreEqual(new[] { (profile, second) }, Choices(Second));
                profile.IsBot = true;
                Assert.IsEmpty(Choices(First));
                profile.IsBot = false;
                SetMember(player, "IsReplay", true);
                Assert.IsEmpty(Choices(First));
            }
            finally
            {
                players.Remove(player);
                Call(container, "UntrackPlaceholderPlayer", player);
                Call(player, "Dispose");
            }
        }

        [Test]
        public async Task DateLikeNamesAndAccountIdsRemainExactAcrossRestarts()
        {
            const string name = "2026-01-02T03:04:05Z";
            const string accountId = "2026-01-02T03:04:05.123+03:00";
            var id = Guid.NewGuid();
            var settings = new LeaderboardSettings { Tokens = new Tokens() };
            settings.Add(First, name);
            await settings.LinkAsync(id, Session(First, accountId, displayName: name));
            settings = Reload(settings);
            Assert.AreEqual(name, settings.CustomProviders[First]);
            var link = settings.FindLink(First, id);
            Assert.AreEqual(accountId, link.Account.AccountId);
            Assert.AreEqual(name, link.Account.DisplayName);
            Assert.AreEqual("test-secret", (await settings.GetSessionAsync(link)).Token);
        }

        [Test]
        public async Task LockedStoreRequiresSignInUntilTheCredentialIsAvailableAgain()
        {
            var store = new Tokens();
            var settings = new LeaderboardSettings { Tokens = store };
            var id = Guid.NewGuid();
            settings.Add(First, "One");
            await settings.LinkAsync(id, Session(First, "1"));
            settings = Reload(settings);
            var link = settings.FindLink(First, id);
            store.Available = false;
            Assert.IsNull(await settings.GetSessionAsync(link));
            Assert.IsTrue(link.RequiresSignIn);
            Assert.IsTrue(link.IsSessionSaved);
            store.Available = true;
            Assert.AreEqual("test-secret", (await settings.GetSessionAsync(link)).Token);
            Assert.IsFalse(link.RequiresSignIn);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task DeletingAnUnloadedRecordRespectsALoadedProfileWithTheSameId(bool duplicate)
        {
            var store = new Tokens();
            var settings = new LeaderboardSettings { Tokens = store };
            var id = Guid.NewGuid();
            settings.Add(First, "One");
            await settings.LinkAsync(id, Session(First, "1"));

            WithSettingsFile((file, container, path) =>
            {
                SetMember(container, "Leaderboards", settings);
                var players = Find("YARG.Player.PlayerContainer");
                var loaded = (IDictionary) GetMember(players, "_profilesById");
                var unloaded = (IList) GetMember(players, "_unloadedProfiles");
                var record = Activator.CreateInstance(Find("YARG.Player.PlayerContainer+UnloadedProfile"));
                SetMember(record, "Record", Call(Find("Newtonsoft.Json.Linq.JObject"), "Parse", $"{{\"Id\":\"{id}\"}}"));
                Directory.CreateDirectory((string) GetMember(players, "ProfilesDirectory"));
                try
                {
                    if (duplicate)
                    {
                        loaded.Add(id, new YargProfile(id));
                    }
                    unloaded.Add(record);
                    Assert.IsTrue((bool) Call(players, "DeleteUnloadedProfile", record));
                    Assert.AreEqual(duplicate, settings.FindLink(First, id) != null);
                    Assert.AreEqual(duplicate ? 1 : 0, store.Count);
                }
                finally
                {
                    loaded.Remove(id);
                    unloaded.Remove(record);
                }
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task MovingOrRemovingAProviderDeletesOnlyItsCredentials(bool move)
        {
            var store = new Tokens();
            var settings = new LeaderboardSettings { Tokens = store };
            settings.Add(First, "One");
            settings.Add(Second, "Two");
            var alice = Guid.NewGuid();
            await settings.LinkAsync(alice, Session(First, "1"));
            await settings.LinkAsync(Guid.NewGuid(), Session(First, "1", "another-session"));
            await settings.LinkAsync(alice, Session(Second, "2"));
            settings.Edit(First, First, "Renamed");
            Assert.AreEqual(2, settings.LinkedProfileCount(First));
            Assert.AreEqual(3, store.Count);
            if (move)
            {
                settings.Edit(First, Official, "Moved");
            }
            else
            {
                settings.Remove(First);
            }
            Assert.AreEqual(0, settings.LinkedProfileCount(First));
            Assert.AreEqual(1, settings.LinkedProfileCount(Second));
            Assert.AreEqual(1, store.Count);
            settings = Reload(settings);
            Assert.IsNotNull(await settings.GetSessionAsync(settings.FindLink(Second, alice)));
        }

        [Test]
        public async Task LinksSurviveRestartByProfileAndProviderUntilRemoved()
        {
            var settings = new LeaderboardSettings { Tokens = new Tokens() };
            var alice = Guid.NewGuid();
            var bob = Guid.NewGuid();
            settings.Add(First, "One");
            settings.Add(Second, "Two");
            await settings.LinkAsync(alice, Session(First, "1"));
            await settings.LinkAsync(alice, Session(Second, "1", "test-secret-two"));
            await settings.LinkAsync(bob, Session(First, "2", "test-secret-bob"));
            settings.Edit(First, First, "Renamed");
            settings = Reload(settings);
            var one = settings.FindLink(First, alice);
            Assert.IsFalse(one.RequiresSignIn);
            Assert.AreEqual("test-secret", (await settings.GetSessionAsync(one)).Token);
            Assert.AreEqual("test-secret-two", (await settings.GetSessionAsync(settings.FindLink(Second, alice))).Token);
            Assert.AreEqual("test-secret-bob", (await settings.GetSessionAsync(settings.FindLink(First, bob))).Token);
            settings.RemoveProfile(alice);
            Assert.IsNull(await settings.GetSessionAsync(one));
            Assert.IsNull(settings.FindLink(Second, alice));
            Assert.IsNotNull(settings.FindLink(First, bob));
            settings.Edit(First, Official, "Moved");
            Assert.IsNull(settings.FindLink(First, bob));
            Assert.IsNull(settings.FindLink(Official, bob));
        }

        [Test]
        public async Task EditingSettingsCannotRedirectStoredCredentials()
        {
            var settings = new LeaderboardSettings { Tokens = new Tokens() };
            var id = Guid.NewGuid();
            settings.Add(First, "One");
            await settings.LinkAsync(id, Session(First, "1"));
            var redirected = Reload(settings, First.AbsoluteUri, Second.AbsoluteUri);
            var link = redirected.FindLink(Second, id);
            Assert.IsNotNull(link);
            Assert.IsNull(await redirected.GetSessionAsync(link));
            var other = Guid.NewGuid();
            var reassigned = Reload(settings, id.ToString(), other.ToString());
            Assert.IsNull(await reassigned.GetSessionAsync(reassigned.FindLink(First, other)));
        }

        [Test]
        public async Task SessionLossPreservesAttributionAndRequiresExplicitUnlinkToChangeAccount()
        {
            var store = new Tokens { Available = false };
            var settings = new LeaderboardSettings { Tokens = store };
            var id = Guid.NewGuid();
            settings.Add(First, "One");
            var link = await settings.LinkAsync(id, Session(First, "1"));
            Assert.IsFalse(link.IsSessionSaved);
            Assert.IsFalse(link.RequiresSignIn);
            Assert.IsNotNull(await settings.GetSessionAsync(link));
            settings = Reload(settings);
            link = settings.FindLink(First, id);
            Assert.AreEqual("1", link.Account.AccountId);
            Assert.IsTrue(link.RequiresSignIn);
            Assert.IsNull(await settings.GetSessionAsync(link));
            Assert.ThrowsAsync<InvalidOperationException>(() => settings.LinkAsync(id, Session(First, "2")));
            store.Available = true;
            link = await settings.LinkAsync(id, Session(First, "1"));
            settings.ForgetSession(link);
            Assert.IsNull(await settings.GetSessionAsync(link));
            Assert.AreSame(link, settings.FindLink(First, id));
            settings.Unlink(link);
            Assert.AreEqual("2", (await settings.LinkAsync(id, Session(First, "2"))).Account.AccountId);
        }

        [Test]
        public async Task CancellingDuringCredentialStorageRemovesOnlyTheNewToken()
        {
            var store = new Tokens();
            var settings = new LeaderboardSettings { Tokens = store };
            var id = Guid.NewGuid();
            settings.Add(First, "One");
            var original = await settings.LinkAsync(id, Session(First, "1"));
            using var cancellation = new CancellationTokenSource();
            store.OnWrite = cancellation.Cancel;
            Assert.CatchAsync<OperationCanceledException>(() =>
                settings.LinkAsync(id, Session(First, "1", "replacement"), cancellation.Token));
            Assert.AreSame(original, settings.FindLink(First, id));
            Assert.AreEqual(1, store.Count);
            settings = Reload(settings);
            Assert.AreEqual("test-secret", (await settings.GetSessionAsync(settings.FindLink(First, id))).Token);
        }

        [Test]
        public async Task ExpiredAndCancelledSessionsDoNotSignIn()
        {
            var settings = new LeaderboardSettings { Tokens = new Tokens() };
            var id = Guid.NewGuid();
            settings.Add(First, "One");
            var session = Session(First, "1");
            Assert.CatchAsync<OperationCanceledException>(() => settings.LinkAsync(id, session, new CancellationToken(true)));
            Assert.IsNull(settings.FindLink(First, id));
            var link = await settings.LinkAsync(id, session);
            SetMember(link, "ExpiresAt", DateTimeOffset.UtcNow.AddDays(-1));
            Assert.IsTrue(link.RequiresSignIn);
            Assert.IsNull(await settings.GetSessionAsync(link));
            Assert.IsFalse(link.IsSessionSaved);
            Assert.AreSame(link, settings.FindLink(First, id));
        }

        private static void WithSettingsFile(Action<Type, object, string> test)
        {
            using var settings = new TemporarySettings();
            var paths = Find("YARG.Helpers.PathHelper");
            var file = Find("YARG.Settings.SettingsFile");
            var previous = GetMember(paths, "PersistentDataPath");
            var canOverwrite = GetMember(file, "_canOverwrite");
            var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()));
            try
            {
                SetMember(paths, "PersistentDataPath", folder.FullName);
                SetMember(file, "_canOverwrite", true);
                test(file, settings.Current, Path.Combine(folder.FullName, "settings.json"));
            }
            finally
            {
                SetMember(paths, "PersistentDataPath", previous);
                SetMember(file, "_canOverwrite", canOverwrite);
                folder.Delete(true);
            }
        }
    }
}
