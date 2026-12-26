using System;
using System.IO;
using NUnit.Framework;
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
