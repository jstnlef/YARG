using System.Collections.Generic;
using System.Linq;
using YARG.Core;
using YARG.Core.Chart;
using YARG.Core.Extensions;
using YARG.Core.Song;
using YARG.Leaderboards;
using YARG.Localization;
using YARG.Menu.DifficultySelect;

namespace YARG.Menu.MusicLibrary
{
    internal static class LeaderboardBoards
    {
        // Offer the same playable parts as song selection, including chart conversions.
        // Browsing does not require joining with the corresponding controller.
        public static IEnumerable<SoloBoard> ForSong(SongEntry song)
        {
            var instruments = new List<Instrument>();
            PlayerSelectionRules.CollectSongInstruments(song, new[] { song }, instruments);
            foreach (var instrument in instruments)
            {
                if (instrument == Instrument.PartyVocals)
                {
                    foreach (var chart in new[] { VocalChartSelection.Solo, VocalChartSelection.Harmonies })
                    {
                        if (song.HasInstrument(chart.ToSourceInstrument()))
                        {
                            foreach (var board in Difficulties(GameMode.Vocals, instrument, chart))
                            {
                                yield return board;
                            }
                        }
                    }
                    continue;
                }

                foreach (var mode in EnumExtensions<GameMode>.Values)
                {
                    if (mode is GameMode.Menu or GameMode.ProGuitar ||
                        !mode.PossibleInstrumentsForSong(song).Contains(instrument))
                    {
                        continue;
                    }
                    foreach (var board in Difficulties(mode, instrument))
                    {
                        yield return board;
                    }
                }
            }

            IEnumerable<SoloBoard> Difficulties(GameMode mode, Instrument part, VocalChartSelection? vocals = null)
            {
                foreach (var difficulty in EnumExtensions<Difficulty>.Values)
                {
                    if (PlayerSelectionRules.HasPlayableDifficulty(song, part, difficulty))
                    {
                        yield return new SoloBoard(mode, part, difficulty, vocals);
                    }
                }
            }
        }

        public static string PartName(SoloBoard board)
        {
            var instrument = board.Instrument.ToLocalizedName();
            if (board.VocalSelection is { } chart)
            {
                return $"{instrument} · {chart.ToLocalizedName()}";
            }
            return board.GameMode == board.Instrument.ToNativeGameMode()
                ? instrument
                : Localize.KeyFormat("Menu.MusicLibrary.Leaderboards.Part", instrument, board.GameMode.ToLocalizedNameShort());
        }
    }
}
