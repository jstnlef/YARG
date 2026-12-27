using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Runtime.Serialization;
using NUnit.Framework;
using UnityEngine;
using YARG.Core;
using YARG.Core.Chart;
using YARG.Core.Engine;
using YARG.Core.Engine.Guitar;
using YARG.Core.Engine.Vocals;
using YARG.Core.Game;
using YARG.Core.Input;
using YARG.Core.Replays;
using YARG.Core.Song;
using YARG.Leaderboards;
using static YARG.Tests.EditMode.ProductionObjects;

namespace YARG.Tests.EditMode
{
    /// <summary>
    /// Pausing, practice, highway menu and venue seeking rules that span several gameplay objects.
    /// </summary>
    public class GameplayStateTests
    {
        private const string DIALOG_MANAGER = "YARG.Menu.Persistent.DialogManager";

        private GameObject _host;
        private TemporarySettings _settings;
        private object _previousDialogManager;

        [SetUp]
        public void SetUp()
        {
            _host = new GameObject("Gameplay state test");
            _host.SetActive(false);

            _settings = new TemporarySettings();

            _previousDialogManager = GetMember(Find(DIALOG_MANAGER), "Instance");
            SetMember(Find(DIALOG_MANAGER), "Instance", NewComponent(DIALOG_MANAGER));
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var behaviour in _host.GetComponentsInChildren(Find("YARG.Gameplay.GameplayBehaviour"), includeInactive: true))
            {
                SetMember(behaviour, "GameManager", null);
            }

            SetMember(Find(DIALOG_MANAGER), "Instance", _previousDialogManager);
            UnityEngine.Object.DestroyImmediate(_host);
            _settings.Dispose();
        }

        [TestCase(GameMode.FiveFretGuitar, Instrument.FiveFretBass, "YARG.Gameplay.Player.FiveFretGuitarPlayer")]
        [TestCase(GameMode.SixFretGuitar, Instrument.FiveFretBass, "YARG.Gameplay.Player.SixFretGuitarPlayer")]
        [TestCase(GameMode.SixFretGuitar, Instrument.SixFretBass, "YARG.Gameplay.Player.SixFretGuitarPlayer")]
        [TestCase(GameMode.ProKeys, Instrument.FiveFretBass, "YARG.Assets.Script.Gameplay.Player.FiveLaneKeysPlayer")]
        public void BassChartsKeepTheirMultiplierAcrossControllers(GameMode mode, Instrument instrument, string playerType)
        {
            var profile = new YargProfile { GameMode = mode, CurrentInstrument = instrument };
            var player = GameplayPlayer(playerType, profile, EnginePreset.Default);
            var parameters = (BaseEngineParameters) Call(player, "GetEngineParameters");

            Assert.That(parameters.MaxMultiplier, Is.EqualTo(6));
            Assert.That(parameters.StarMultiplierThresholds[0], Is.EqualTo(0.05f));
        }

        [Test]
        public void LivePlayUsesTheSelectedPresetAndReplayKeepsItsRecordedSettings()
        {
            var profile = new YargProfile { GameMode = GameMode.FiveFretGuitar, CurrentInstrument = Instrument.FiveFretGuitar };
            var preset = new EnginePreset("Custom");
            preset.FiveFretGuitar.HopoLeniency = 0.123;
            var player = GameplayPlayer("YARG.Gameplay.Player.FiveFretGuitarPlayer", profile, preset);
            var live = (GuitarEngineParameters) Call(player, "GetEngineParameters");
            Assert.That(live.HopoLeniency, Is.EqualTo(0.123));

            var recorded = EnginePreset.Default.CreateParameters(profile);
            recorded.SongSpeed = 0.75;
            var person = GetMember(player, "Player");
            SetMember(person, "IsReplay", true);
            SetMember(person, "EngineParameterOverride", recorded);
            Assert.That(Call(player, "GetEngineParameters"), Is.SameAs(recorded));
            Assert.That(recorded.SongSpeed, Is.EqualTo(0.75));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void LiveVocalsUseTheSelectedActivationSetting(bool enabled)
        {
            SetSetting(_settings.Current, "VoiceActivatedVocalStarPower", enabled);
            var profile = new YargProfile { CurrentDifficulty = Difficulty.Hard };
            VocalProfileMigration.SelectVocals(profile);
            var player = GameplayPlayer("YARG.Gameplay.Player.VocalsPlayer", profile, EnginePreset.Default);
            var session = new VocalSessionDefinition(VocalChartSelection.Harmonies, VocalChartSelection.Harmonies, 2);
            SetMember(GetMember(player, "Player"), "VocalSession", session);

            var parameters = (VocalsEngineParameters) Call(player, "GetEngineParameters");
            Assert.That(parameters.SingToActivateStarPower, Is.EqualTo(enabled));
            Assert.That(parameters.PartyVocalsMicCount, Is.EqualTo(2));
        }

        private Component GameplayPlayer(string playerType, YargProfile profile, EnginePreset preset)
        {
            var person = FormatterServices.GetUninitializedObject(Find("YARG.Player.YargPlayer"));
            SetMember(person, "Profile", profile);
            SetMember(person, "EnginePreset", preset);
            var player = NewComponent(playerType);
            SetMember(player, "Player", person);
            return player;
        }

        [TestCase("live")]
        [TestCase("allow")]
        [TestCase("skip")]
        [TestCase("leave")]
        [TestCase("revoked on score screen")]
        [TestCase("practice")]
        [TestCase("replay")]
        [TestCase("replay player")]
        [TestCase("bot")]
        [TestCase("dropout")]
        [TestCase("reordered")]
        [TestCase("save failed")]
        [TestCase("revoked")]
        public async Task OnlyCompletedLiveRostersProduceSubmissions(string scenario)
        {
            var address = new Uri("https://example.org/boards/");
            var settings = (LeaderboardSettings) GetMember(_settings.Current, "Leaderboards");
            settings.Tokens = new LeaderboardSettingsTests.Tokens();
            settings.Add(address, "One");
            var second = new Uri("https://second.example.org/");
            bool ask = scenario is "allow" or "skip" or "leave" or "revoked on score screen";
            if (ask)
            {
                settings.Add(second, "Two");
            }
            var manager = NewComponent("YARG.Gameplay.GameManager");
            var players = (IList) Activator.CreateInstance(typeof(List<>).MakeGenericType(Find("YARG.Gameplay.Player.BasePlayer")));
            var roster = Array.CreateInstance(Find("YARG.Player.YargPlayer"), 3);
            var profiles = new[] { new YargProfile(), new YargProfile(), new YargProfile { IsBot = true } };
            for (int i = 0; i < profiles.Length; i++)
            {
                var player = GameplayPlayer("YARG.Gameplay.Player.FiveFretGuitarPlayer", profiles[i], EnginePreset.Default);
                var person = GetMember(player, "Player");
                roster.SetValue(person, i);
                if (i == 2)
                {
                    SetMember(person, "SittingOut", true);
                    continue;
                }
                players.Add(player);
                SetMember(person, "IsActive", true);
                var link = await settings.LinkAsync(profiles[i].Id, LeaderboardSettingsTests.Session(address, $"p{i}"));
                link.Submissions = SubmissionMode.Automatic;
                settings.ForgetSession(link);
                if (ask)
                {
                    var other = await settings.LinkAsync(profiles[i].Id, LeaderboardSettingsTests.Session(second, $"p{i}"));
                    other.Submissions = SubmissionMode.Ask;
                    settings.ForgetSession(other);
                }
            }
            SetMember(manager, "YargPlayers", roster);
            SetMember(manager, "_players", players);
            SetMember(manager, "IsPractice", scenario == "practice");
            SetMember(roster.GetValue(0), "IsReplay", scenario == "replay player");
            profiles[1].IsBot = scenario == "bot";

            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()));
            try
            {
                var bytes = LeaderboardClientTests.RecordReplay(directory.FullName, "valid");
                var replay = ReplayIO.TryReadMetadata(directory.GetFiles("*.replay").Single().FullName).Info;
                var song = LeaderboardBoardTests.Song(AvailableParts.Default);
                SetMember(song, "_hash", replay.SongChecksum);
                SetMember(song, "_rawGenre", SortString.Empty);
                SetMember(manager, "Song", song);
                if (scenario == "replay")
                {
                    SetMember(manager, "ReplayInfo", replay);
                }

                // Neither submission mode needs a dialog or session lookup during loading.
                Call(manager, "PrepareSubmissions");
                var chart = new SongChart(192);
                SetMember(manager, "Chart", chart);
                Call(manager, "CaptureScoringChart");
                if (scenario is "practice" or "replay" or "replay player" or "bot")
                {
                    Assert.IsNull(GetMember(manager, "_scoringChart"));
                    return;
                }

                var original = ScoringChartIO.Serialize(chart);
                SetMember(manager, "Chart", new SongChart(480));
                if (scenario == "dropout")
                {
                    Call(roster.GetValue(1), "DropOut");
                }
                if (scenario == "reordered")
                {
                    (players[0], players[1]) = (players[1], players[0]);
                }
                if (scenario == "revoked")
                {
                    settings.FindLink(address, profiles[1].Id).Submissions = SubmissionMode.Off;
                }

                var root = Path.Combine(directory.FullName, "queue");
                var queue = new SubmissionQueue(root, settings);
                var saved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int expected = scenario == "allow" ? 2 : 1;
                int queued = 0;
                queue.Updated += (key, status) =>
                {
                    if (status.State == SubmissionState.Queued && ++queued == expected)
                    {
                        saved.TrySetResult(true);
                    }
                };
                var result = Call(manager, "CompleteSubmissions", scenario == "save failed" ? null : replay, "test", queue);
                Assert.IsNull(Call(manager, "CompleteSubmissions", replay, "test", queue));
                if (scenario != "live" && !ask)
                {
                    Assert.IsFalse(Directory.Exists(root));
                    Assert.IsNull(result);
                    return;
                }

                using var performance = (IDisposable) result;
                CollectionAssert.AreEqual(profiles.Take(2).Select(p => p.Id), (IEnumerable) GetMember(result, "ProfileIds"));
                if (ask)
                {
                    Assert.AreEqual(second, GetMember(result, "NextProvider"));
                    if (scenario == "revoked on score screen")
                    {
                        settings.FindLink(second, profiles[0].Id).Submissions = SubmissionMode.Off;
                    }
                    if (scenario == "leave")
                    {
                        performance.Dispose();
                    }
                    Call(result, "Resolve", second, scenario != "skip");
                    Assert.IsNull(GetMember(result, "NextProvider"));
                    Call(result, "Resolve", second, true);
                }
                Assert.AreSame(saved.Task, await Task.WhenAny(saved.Task, Task.Delay(5000)));
                var approved = PendingSubmission.Load(root);
                Assert.AreEqual(expected, approved.Count);
                Assert.IsTrue(approved.Any(item => item.Target.Provider == address));
                var submission = approved.Single(item => item.Target.Provider == (scenario == "allow" ? second : address)).Read();
                CollectionAssert.AreEqual(new[] { "p0", "p1" }, submission.AccountIds);
                CollectionAssert.AreEqual(original, submission.ScoringChart);
                CollectionAssert.AreEqual(bytes, submission.Replay);
                if (scenario == "live")
                {
                    var results = (IReadOnlyCollection<(Uri Provider, SubmissionStatus Status)>) GetMember(result, "Results");
                    var update = new SubmissionStatus(SubmissionState.Uploading);
                    Call(result, "Update", Guid.NewGuid(), update);
                    Assert.AreEqual(SubmissionState.Queued, results.Single().Status.State);
                    Call(result, "Update", submission.Key, update);
                    Assert.AreEqual(SubmissionState.Uploading, results.Single().Status.State);
                    performance.Dispose();
                    await queue.ProcessAsync(DateTimeOffset.UtcNow, default);
                    Assert.AreEqual(SubmissionState.Uploading, results.Single().Status.State);
                }
            }
            finally
            {
                directory.Delete(true);
            }
        }

        [Test]
        public void SongThatWasPausedStaysPausedWhenAForcedPauseEnds()
        {
            var runner = PausedSongRunner();

            Call(runner, "OverridePause");
            var isPlaying = Call(runner, "OverrideResume");

            Assert.That(isPlaying, Is.False);
            Assert.That(GetMember(runner, "Paused"), Is.True);
        }

        [TestCase("YARG.Gameplay.Player.FiveFretGuitarPlayer", (int) GuitarAction.StarPower)]
        [TestCase("YARG.Assets.Script.Gameplay.Player.FiveLaneKeysPlayer", (int) ProKeysAction.StarPower)]
        [TestCase("YARG.Gameplay.Player.ProKeysPlayer", (int) ProKeysAction.StarPower)]
        public void PracticeStarPowerFollowsItsSetting(string playerType, int starPowerAction)
        {
            var manager = NewComponent("YARG.Gameplay.GameManager");
            SetMember(manager, "IsPractice", true);
            var player = NewComponent(playerType);
            SetMember(player, "GameManager", manager);
            var press = new GameInput(0, starPowerAction, true);

            SetSetting(_settings.Current, "EnablePracticeSP", false);
            Assert.That(Call(player, "InterceptInput", press), Is.True);

            SetSetting(_settings.Current, "EnablePracticeSP", true);
            Assert.That(Call(player, "InterceptInput", press), Is.False);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void PressThatLeavesHudEditingKeepsTheSongPaused(bool didMenuHandlePressFirst)
        {
            var (manager, hud, runner) = PausedHudEditing();

            if (didMenuHandlePressFirst)
            {
                Call(manager, "SetEditHUD", false);
            }

            Call(manager, "TogglePause");

            Assert.That(GetMember(hud, "EditMode"), Is.False);
            Assert.That(GetMember(runner, "Paused"), Is.True);
        }

        [Test]
        public void OpenDialogKeepsHudEditingOpenWhenPauseIsPressed()
        {
            var (manager, hud, runner) = PausedHudEditing();
            var dialogs = GetMember(Find(DIALOG_MANAGER), "Instance");
            SetMember(dialogs, "_currentDialog", NewComponent("YARG.Menu.Dialogs.MessageDialog"));

            Call(manager, "TogglePause");

            Assert.That(GetMember(hud, "EditMode"), Is.True);
            Assert.That(GetMember(runner, "Paused"), Is.True);
        }

        [Test]
        public void ElementCountsAsMovedDuringItsFirstDrag()
        {
            var hud = NewComponent("YARG.Gameplay.HUD.DraggableHudManager");
            var element = NewComponent("YARG.Gameplay.HUD.DraggableHudElement");
            SetMember(element, "_manager", hud);
            SetMember(element, "_draggableElementName", "highwayTrack");
            Assert.That(GetMember(element, "HasCustomPosition"), Is.False);

            Call(element, "BeginDrag", new object[] { null });

            Assert.That(GetMember(element, "HasCustomPosition"), Is.True);
        }

        [Test]
        public void OpeningSettingsInThePauseMenuHighlightsTheFirstRow()
        {
            var menu = NewComponent("YARG.Gameplay.HUD.QuickSettings");
            FillEmptyComponents(menu);
            var panel = new GameObject("Settings panel");
            panel.transform.SetParent(menu.transform);
            panel.SetActive(false);
            SetMember(menu, "_subSettingsObject", panel);

            var backButton = (Transform) GetMember(menu, "_subSettingsBackButton");
            var row = backButton.gameObject.AddComponent(Find("YARG.Menu.Navigation.NavigatableButton"));
            var highlight = new GameObject("Highlight");
            highlight.transform.SetParent(backButton);
            SetMember(row, "_selectedVisual", highlight);
            backButton.SetParent(panel.transform);
            backButton.gameObject.SetActive(true);
            menu.gameObject.SetActive(true);
            _host.SetActive(true);

            Call(menu, "OpenSubSettings", new List<string>(), null);

            Assert.That(GetMember(row, "Selected"), Is.True);
        }

        [TestCase(false, false, true)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        public void PauseMenuOffersNoFailOnlyWhereItWorks(bool isPractice, bool isReplay, bool isOffered)
        {
            var manager = NewComponent("YARG.Gameplay.GameManager");
            SetMember(manager, "_players",
                Activator.CreateInstance(typeof(List<>).MakeGenericType(Find("YARG.Gameplay.Player.BasePlayer"))));
            SetMember(manager, "IsPractice", isPractice);
            SetMember(manager, "ReplayInfo",
                isReplay ? FormatterServices.GetUninitializedObject(typeof(ReplayInfo)) : null);
            var menu = NewComponent("YARG.Gameplay.HUD.QuickSettings");
            FillEmptyComponents(menu);
            SetMember(menu, "GameManager", manager);
            var noFail = NewComponent("TMPro.TextMeshProUGUI").gameObject;
            var venue = NewComponent("TMPro.TextMeshProUGUI").gameObject;
            SetMember(menu, "_editHudButton", NewComponent("UnityEngine.CanvasGroup").gameObject);
            SetMember(menu, "_noFailButton", noFail);
            SetMember(menu, "_venuePostProcessingButton", venue);
            noFail.SetActive(true);
            venue.SetActive(true);
            _host.SetActive(true);

            Call(menu, "OnSongStarted");

            Assert.That(noFail.activeSelf, Is.EqualTo(isOffered));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ChangingNoFailShowsTheFailMeterOnlyOutsidePractice(bool isPractice)
        {
            var manager = NewComponent("YARG.Gameplay.GameManager");
            var meter = InitializedFailMeter(manager);
            SetMember(manager, "IsPractice", isPractice);
            SetMember(manager, "_failMeter", meter);
            Call(meter, "SetActive", false);

            Call(manager, "OnNoFailModeChanged", Enum.Parse(Find("YARG.Gameplay.HUD.NoFailMode"), "On"));

            var isMovingOnscreen = GetMember(GetMember(meter, "_meterPositionTweener"), "isBackwards");
            Assert.That(isMovingOnscreen, Is.EqualTo(!isPractice));
        }

        [Test]
        public void HiddenFailMeterReturnsToWhereThePlayerMovedIt()
        {
            SetSetting(_settings.Current, "NoFail", "NoMeter");
            var meter = InitializedFailMeter(NewComponent("YARG.Gameplay.GameManager"));
            var container = ((GameObject) GetMember(meter, "_meterContainer")).transform;
            meter.transform.position += new Vector3(400, -250);

            Call(meter, "SetActive", true);
            Call(Find("DG.Tweening.TweenExtensions"), "Rewind", GetMember(meter, "_meterPositionTweener"), true);

            Assert.That(container.position, Is.EqualTo(meter.transform.position));
        }

        [Test]
        public void ResettingTheTrackEndsTheSoloThatHidNotifications()
        {
            var track = NewComponent("YARG.Gameplay.HUD.TrackView");
            FillEmptyComponents(track);
            foreach (var part in new[] { "_soloBox", "_textNotifications", "_countdownDisplay" })
            {
                FillEmptyComponents((Component) GetMember(track, part));
            }

            SetMember(track, "_isSoloActive", true);
            SetMember(track, "_isUnisonActive", true);
            SetMember(track, "_isCodaActive", true);
            Call(track, "ForceReset");
            Call(track, "UpdateTextNotificationStatus");

            var notifications = GetMember(track, "_textNotifications");
            var container = (Component) GetMember(notifications, "_containerRect");
            Assert.That(container.gameObject.activeSelf, Is.True);
        }

        [TestCase(0, 1f)]
        [TestCase(9, 0f)]
        public void BestPracticeAccuracyOnlyCountsWholeRuns(int notesPassedAtSpeedChange, float expectedBest)
        {
            var hud = NewComponent("YARG.Gameplay.HUD.PracticeHud");
            FillEmptyComponents(hud);
            SetMember(hud, "_sections", Array.Empty<Section>());
            SetMember(hud, "_offsetNotesPassed", notesPassedAtSpeedChange);
            SetMember(hud, "_percentHit", 1f);

            Call(hud, "ResetPractice");
            Assert.That(GetMember(hud, "_bestPercentHit"), Is.EqualTo(expectedBest));

            SetMember(hud, "_percentHit", 1f);
            Call(hud, "ResetPractice");
            Assert.That(GetMember(hud, "_bestPercentHit"), Is.EqualTo(1f));
        }

        [TestCase("HideImmediate")]
        [TestCase("OnDisable")]
        public void HidingAnOpenPlayerMenuStopsCountingIt(string hide)
        {
            var menu = NewComponent("YARG.Gameplay.HUD.TrackPlayerMenu");
            SetMember(menu, "_panel", menu.gameObject.AddComponent<RectTransform>());
            SetMember(menu, "IsOpen", true);
            SetMember(menu.GetType(), "openCount", 1);

            try
            {
                Call(menu, hide);
                Assert.That(GetMember(menu.GetType(), "openCount"), Is.Zero);

                Call(menu, hide);
                Assert.That(GetMember(menu.GetType(), "openCount"), Is.Zero);
            }
            finally
            {
                SetMember(menu.GetType(), "openCount", 0);
            }
        }

        [Test]
        public void SeekingTheVenueRestoresTheLookWithoutReplayingMoments()
        {
            var queue = Activator.CreateInstance(Find("YARG.Venue.AnimatorCommandQueue"));
            var hashes = FormatterServices.GetUninitializedObject(Find("YARG.Venue.VenueHashLibrary"));
            var commandType = Find("YARG.Venue.AnimatorCommand");
            var pendingOffs = Activator.CreateInstance(typeof(List<>).MakeGenericType(commandType));
            var animator = _host.AddComponent<Animator>();
            var played = new List<string>();

            foreach (var time in new[] { 1.0, 5.0, 9.0 })
            {
                Action onLook = () => played.Add($"look {time}");
                Action onMoment = () => played.Add($"moment {time}");
                Call(queue, "Add", commandType.GetMethod("Cue").Invoke(null, new object[] { time, animator, 0, onLook }));
                var trigger = commandType.GetMethod("Trigger",
                    new[] { typeof(double), typeof(Animator), typeof(Action), typeof(int) });
                Call(queue, "Add", trigger.Invoke(null, new object[] { time, animator, onMoment, 0 }));
            }

            Call(queue, "Flush", 10.0, pendingOffs, hashes);
            played.Clear();

            Call(queue, "Seek", 6.0, hashes);
            Assert.That(played, Is.EqualTo(new[] { "look 5" }));

            Call(queue, "Flush", 10.0, pendingOffs, hashes);
            Assert.That(played, Is.EquivalentTo(new[] { "look 5", "look 9", "moment 9" }));
        }

        [TestCase(0.0, 0)]
        [TestCase(5.0, 2)]
        [TestCase(20.0, 3)]
        public void SeekingMovesStageEffectsToThatPointInTheSong(double time, int expectedNextEvent)
        {
            var stage = NewComponent("YARG.Venue.Stage.StageManager");
            SetMember(stage, "_stageEvents", new List<StageEffectEvent>
            {
                new(StageEffect.FogOn, VenueEventFlags.None, 1, 480),
                new(StageEffect.BonusFx, VenueEventFlags.None, 4, 960),
                new(StageEffect.FogOff, VenueEventFlags.None, 9, 1440),
            });
            SetMember(stage, "_stageEventIndex", 3);

            Call(stage, "ResetTime", time);

            Assert.That(GetMember(stage, "_stageEventIndex"), Is.EqualTo(expectedNextEvent));
        }

        private Component NewComponent(string typeName)
        {
            var child = new GameObject(typeName);
            child.SetActive(false);
            child.transform.SetParent(_host.transform);
            return child.AddComponent(Find(typeName));
        }

        private (Component manager, Component hud, object runner) PausedHudEditing()
        {
            var hud = NewComponent("YARG.Gameplay.HUD.DraggableHudManager");
            SetMember(hud, "EditMode", true);
            SetMember(hud, "_draggableElements",
                Activator.CreateInstance(typeof(List<>).MakeGenericType(Find("YARG.Gameplay.HUD.DraggableHudElement"))));
            var manager = NewComponent("YARG.Gameplay.GameManager");
            var runner = PausedSongRunner();
            SetMember(manager, "_draggableHud", hud);
            SetMember(manager, "_pauseMenu", NewComponent("YARG.Gameplay.HUD.PauseMenuManager"));
            SetMember(manager, "_songRunner", runner);
            return (manager, hud, runner);
        }

        private Component InitializedFailMeter(Component manager)
        {
            var engines = new EngineManager();
            SetMember(manager, "EngineManager", engines);
            SetMember(manager, "_players",
                Activator.CreateInstance(typeof(List<>).MakeGenericType(Find("YARG.Gameplay.Player.BasePlayer"))));
            var meter = NewComponent("YARG.Gameplay.HUD.FailMeter");
            FillEmptyComponents(meter);
            var container = new GameObject("Meter");
            container.transform.SetParent(meter.transform);
            SetMember(meter, "_meterContainer", container);
            Call(meter, "Initialize", engines, manager);
            return meter;
        }

        private static object PausedSongRunner()
        {
            var runner = FormatterServices.GetUninitializedObject(Find("YARG.Playback.SongRunner"));
            SetMember(runner, "Paused", true);
            GC.SuppressFinalize(runner);
            return runner;
        }
    }
}
