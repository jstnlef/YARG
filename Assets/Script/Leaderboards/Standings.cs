using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YARG.Core;
using YARG.Core.Chart;
using YARG.Core.Song;

namespace YARG.Leaderboards
{
    public readonly struct SoloBoard
    {
        public GameMode GameMode { get; }
        public Instrument Instrument { get; }
        public Difficulty Difficulty { get; }
        public VocalChartSelection? VocalSelection { get; }

        public SoloBoard(GameMode gameMode, Instrument instrument, Difficulty difficulty,
            VocalChartSelection? vocalSelection = null)
        {
            if ((gameMode is GameMode.Vocals or GameMode.PartyVocals) != vocalSelection.HasValue)
            {
                throw new ArgumentException("Only vocal boards require a vocal selection.", nameof(vocalSelection));
            }
            GameMode = gameMode;
            Instrument = instrument;
            Difficulty = difficulty;
            VocalSelection = vocalSelection;
        }
    }

    public sealed class StandingPage
    {
        [JsonRequired] public IReadOnlyList<Standing> Entries { get; private set; }
        [JsonProperty(Required = Required.AllowNull)] public string NextCursor { get; private set; }

        // Preserve the provider's order, including ties and rank gaps across pages.
        internal void Validate(HashWrapper song, int limit, SoloBoard? solo = null, string preset = null)
        {
            if (NextCursor == "" || Entries.Count > limit ||
                !Entries.All(entry => entry != null && entry.SongHash.Equals(song) && entry.Matches(solo, preset)))
            {
                throw new InvalidDataException("Invalid standings page for the requested board.");
            }
        }
    }

    public sealed class Standing
    {
        private static readonly Regex ReplayPath = new(@"\A[A-Za-z0-9_~-][A-Za-z0-9._~-]*(/[A-Za-z0-9_~-][A-Za-z0-9._~-]*)*\z");

        [JsonRequired] public string EntryId { get; private set; }
        [JsonRequired] public HashWrapper SongHash { get; private set; }
        [JsonRequired] public int Rank { get; private set; }
        [JsonRequired] public long Score { get; private set; }
        [JsonRequired] public IReadOnlyList<StandingSlot> Slots { get; private set; }
        [JsonProperty(Required = Required.DisallowNull)] public long? ExpertReferenceScore { get; private set; }
        [JsonProperty(Required = Required.DisallowNull)] public string EnginePreset { get; private set; }

        public double? ExpertPercentage => 100d * Score / ExpertReferenceScore;
        [JsonIgnore] public string ReplayUrl { get; private set; }

        internal bool Matches(SoloBoard? solo, string preset)
        {
            if (EntryId.Length == 0 || Rank < 1 || Score < 0 ||
                Slots.Any(slot => slot == null || !slot.IsValid) || Slots.All(slot => slot.IsGuest))
            {
                return false;
            }
            if (solo.HasValue)
            {
                return Slots.Count == 1 && Slots[0].Part.Equals(solo.Value) && ExpertReferenceScore == null &&
                    EnginePreset != "" && (preset == null || EnginePreset == preset);
            }
            return Slots.Count > 1 && EnginePreset == null && ExpertReferenceScore is null or > 0;
        }

        // An unusable download link must leave the standing visible.
        [JsonProperty("replayUrl")]
        private JToken Download
        {
            set => ReplayUrl = value is JValue { Value: string path } && ReplayPath.IsMatch(path) ? path : null;
        }
    }

    public sealed class StandingSlot
    {
        [JsonRequired] private GameMode GameMode { get; set; }
        [JsonRequired] private Instrument Instrument { get; set; }
        [JsonRequired] private Difficulty Difficulty { get; set; }
        [JsonProperty(Required = Required.DisallowNull)] private VocalChartSelection? VocalSelection { get; set; }
        [JsonProperty(Required = Required.AllowNull)] private PlayerAccount Account { get; set; }

        public SoloBoard Part => new(GameMode, Instrument, Difficulty, VocalSelection);
        public string AccountId => Account?.AccountId;
        public string DisplayName => Account?.DisplayName;
        public bool IsGuest => Account == null;
        internal bool IsValid => GameMode != GameMode.Menu && Instrument != Instrument.Band &&
            (GameMode is GameMode.Vocals or GameMode.PartyVocals) == VocalSelection.HasValue &&
            AccountId != "" && DisplayName != "";

        private sealed class PlayerAccount
        {
            [JsonRequired] public string AccountId { get; set; }
            [JsonRequired] public string DisplayName { get; set; }
        }
    }
}
