using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using NUnit.Framework;
using YARG.Core;
using YARG.Core.Chart;
using YARG.Core.Song;
using YARG.Leaderboards;
using static YARG.Tests.EditMode.ProductionObjects;

namespace YARG.Tests.EditMode
{
    public class LeaderboardBoardTests
    {
        internal static SongEntry Song(AvailableParts parts)
        {
            var song = (SongEntry) FormatterServices.GetUninitializedObject(Find("YARG.Core.Song.UnpackedIniEntry"));
            SetMember(song, "_parts", parts);
            return song;
        }

        private static SoloBoard[] Boards(AvailableParts parts)
        {
            var type = Find("YARG.Menu.MusicLibrary.LeaderboardBoards");
            return ((IEnumerable<SoloBoard>) Call(type, "ForSong", Song(parts))).ToArray();
        }

        [Test]
        public void GuitarPlayedOnKeysHasItsOwnBoardForEachChartedDifficulty()
        {
            var parts = AvailableParts.Default;
            parts.FiveFretGuitar = new PartValues { Difficulties = DifficultyMask.Easy | DifficultyMask.Expert };
            var boards = Boards(parts);
            var expected = from mode in new[] { GameMode.FiveFretGuitar, GameMode.SixFretGuitar, GameMode.ProKeys }
                           from difficulty in new[] { Difficulty.Easy, Difficulty.Expert }
                           select new SoloBoard(mode, Instrument.FiveFretGuitar, difficulty);
            CollectionAssert.AreEquivalent(expected, boards);
        }

        [Test]
        public void DrumConversionsRetainThePlayableDifficulty()
        {
            var parts = AvailableParts.Default;
            parts.FiveLaneDrums = new PartValues { Difficulties = DifficultyMask.ExpertPlus };
            var boards = Boards(parts);
            CollectionAssert.Contains(boards, new SoloBoard(GameMode.FourLaneDrums, Instrument.ProDrums, Difficulty.ExpertPlus));
            CollectionAssert.Contains(boards, new SoloBoard(GameMode.FiveLaneDrums, Instrument.FiveLaneDrums, Difficulty.ExpertPlus));
            Assert.IsTrue(boards.All(b => b.Difficulty == Difficulty.ExpertPlus));
        }

        [Test]
        public void VocalsOfferOnlyDistinctEffectiveCharts()
        {
            var parts = AvailableParts.Default;
            parts.LeadVocals = new PartValues { Difficulties = DifficultyMask.Easy };
            var solo = Boards(parts);
            Assert.AreEqual(5, solo.Length);
            Assert.IsTrue(solo.All(b => b.GameMode == GameMode.Vocals && b.Instrument == Instrument.PartyVocals &&
                b.VocalSelection == VocalChartSelection.Solo && b.Difficulty != Difficulty.ExpertPlus));
            parts.HarmonyVocals = parts.LeadVocals;
            var both = Boards(parts);
            Assert.AreEqual(10, both.Length);
            Assert.AreEqual(5, both.Count(b => b.VocalSelection == VocalChartSelection.Harmonies));
        }
    }
}
