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

        [Test]
        public void SelectionIsExplicitAndDisablingKeepsProviders()
        {
            var settings = new LeaderboardSettings(Official);
            settings.Add(First, "Community");
            Assert.IsNull(settings.ActiveProvider);
            settings.Select(Official);
            settings.Add(Second, "Another");
            Assert.AreEqual(Official, settings.ActiveProvider);
            settings.Select(First);
            settings.Remove(Second);
            Assert.AreEqual(First, settings.ActiveProvider);
            settings.Select(null);
            Assert.IsNull(settings.ActiveProvider);
            Assert.AreEqual("Community", settings.CustomProviders[First]);
            Assert.Throws<ArgumentException>(() => settings.Select(Second));
        }

        [Test]
        public void OfficialProviderCannotBeOverriddenOrRemoved()
        {
            var settings = new LeaderboardSettings(Official);
            settings.Select(Official);
            Assert.Throws<ArgumentException>(() => settings.Add(new Uri("https://OFFICIAL.example.org:443"), "Other"));
            Assert.Throws<ArgumentException>(() => settings.Edit(Official, First, "New"));
            Assert.Throws<ArgumentException>(() => settings.Remove(Official));
            Assert.AreEqual(Official, settings.ActiveProvider);
        }

        [Test]
        public void RenamePreservesSelectionButChangingDestinationOrRemovingClearsIt()
        {
            var settings = new LeaderboardSettings();
            var equivalent = new Uri("https://EXAMPLE.org:443/api");
            settings.Add(equivalent, "First");
            settings.Select(equivalent);
            Assert.Throws<ArgumentException>(() => settings.Add(First, "Duplicate"));
            settings.Edit(First, equivalent, "  Renamed  ");
            Assert.AreEqual("Renamed", settings.CustomProviders[First]);
            Assert.AreEqual(First, settings.ActiveProvider);
            settings.Edit(First, Second, "Renamed");
            Assert.IsNull(settings.ActiveProvider);
            Assert.IsFalse(settings.CustomProviders.ContainsKey(First));
            settings.Select(Second);
            settings.Remove(Second);
            Assert.IsNull(settings.ActiveProvider);
        }

        [Test]
        public void RejectedEditDoesNotLoseOrSwitchProvider()
        {
            var settings = new LeaderboardSettings();
            settings.Add(First, "First");
            settings.Add(Second, "Second");
            settings.Select(First);
            Assert.Throws<ArgumentException>(() => settings.Edit(First, Second, "Replacement"));
            Assert.Throws<ArgumentException>(() => settings.Edit(First, new Uri("http://example.org"), "Other"));
            Assert.Throws<ArgumentException>(() => settings.Edit(First, First, " "));
            Assert.AreEqual("First", settings.CustomProviders[First]);
            Assert.AreEqual("Second", settings.CustomProviders[Second]);
            Assert.AreEqual(First, settings.ActiveProvider);
        }

        [Test]
        public void SettingsFileRoundTripsSelectionAndLocalLabels()
        {
            WithSettingsFile((file, container, path) =>
            {
                var providers = (LeaderboardSettings) GetMember(container, "Leaderboards");
                providers.Add(First, "Café");
                providers.Add(new Uri("http://127.0.0.1:5080/"), "Local");
                providers.Select(First);
                Call(file, "Save", container);
                var restored = Call(file, "Load");
                var saved = (LeaderboardSettings) GetMember(restored, "Leaderboards");
                Assert.AreEqual(First, saved.ActiveProvider);
                Assert.AreEqual("Café", saved.CustomProviders[First]);
                Assert.AreEqual(2, saved.CustomProviders.Count);
                saved.Select(null);
                Call(file, "Save", restored);
                var disabled = (LeaderboardSettings) GetMember(Call(file, "Load"), "Leaderboards");
                Assert.IsNull(disabled.ActiveProvider);
                Assert.AreEqual(2, disabled.CustomProviders.Count);
            });
        }

        [Test]
        public void InvalidDestinationDoesNotResetGameSettingsOrSelectAnotherProvider()
        {
            WithSettingsFile((file, container, path) =>
            {
                File.WriteAllText(path, @"{
                    ""ShowFlashingLightsDialog"":false,
                    ""Leaderboards"":{
                        ""OfficialProvider"":""https://spoof.example.org/"",
                        ""ActiveProvider"":""https://missing.example.org/"",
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
                Assert.IsNull(settings.ActiveProvider);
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
