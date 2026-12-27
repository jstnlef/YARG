using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using Cysharp.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using YARG.Core;
using YARG.Core.Game;
using YARG.Core.Replays;
using YARG.Core.Song;
using YARG.Leaderboards;
using YARG.Localization;
using YARG.Menu.Dialogs;
using YARG.Menu.History;
using YARG.Menu.Persistent;
using YARG.Menu.ScoreScreen;
using YARG.Player;
using YARG.Replays;
using YARG.Settings;
using Object = UnityEngine.Object;

namespace YARG.Menu.MusicLibrary
{
    internal sealed class LeaderboardBrowser
    {
        private const string KEYS = "Menu.MusicLibrary.Leaderboards";
        private readonly CancellationTokenSource _lifetime = new();
        private readonly SongEntry _song;
        private readonly SoloBoard[] _boards;
        private readonly ListDialog _dialog;
        private readonly LeaderboardSettings _providers = SettingsManager.Settings.Leaderboards;
        private Stack<string> _cursors = new();
        private (StandingPage Page, Stack<string> Cursors) _standings;
        private (YargProfile Profile, LeaderboardLink Link)[] _accounts;
        private LeaderboardLink _link;
        private string _title;
        private Uri _address;
        private LeaderboardClient _client;
        private SoloBoard? _solo;
        private string _preset;
        private StandingPage _page;
        private LeaderboardPerformance _performance;

        private LeaderboardBrowser(SongEntry song)
        {
            _song = song;
            _boards = LeaderboardBoards.ForSong(song).OrderByDescending(b => b.Difficulty == Difficulty.Expert)
                .ThenByDescending(b => b.Difficulty).ToArray();
            if (_boards.Length > 0)
            {
                _solo = _boards[0];
            }
            _dialog = DialogManager.Instance.ShowList(song.Name.Original);
            _dialog.Title.richText = false;
            _dialog.Title.parseCtrlCharacters = false;
            _dialog.Title.textWrappingMode = TextWrappingModes.NoWrap;
            _dialog.Title.enableAutoSizing = true;
            _dialog.Title.fontSizeMax = 30;
            _dialog.Title.overflowMode = TextOverflowModes.Ellipsis;
        }

        public static UniTask Open(SongEntry song) => OpenResults(song, null);

        public static async UniTask OpenResults(SongEntry song, LeaderboardPerformance performance)
        {
            var browser = new LeaderboardBrowser(song) { _performance = performance };
            try
            {
                if (performance != null)
                {
                    browser.ShowResults();
                }
                else if (browser._providers.EnabledProviders.Count == 1)
                {
                    browser.Connect(browser._providers.EnabledProviders[0]);
                }
                else
                {
                    browser.ChooseProvider();
                }
                await browser._dialog.WaitUntilClosed();
            }
            finally
            {
                if (performance != null)
                {
                    performance.Changed -= browser.ShowResults;
                }
                browser._lifetime.Cancel();
                browser._lifetime.Dispose();
                browser._client?.Dispose();
            }
        }

        private string ProviderName(Uri address) => Localize.ProviderName(_providers, address);

        private void ShowResults()
        {
            if (!_dialog.IsOpen)
            {
                return;
            }
            const string keys = "Menu.ScoreScreen.Leaderboards.";
            _performance.Changed -= ShowResults;
            _performance.Changed += ShowResults;
            Reset($"{Localize.Key(keys + "Title")}   ·   {_song.Name.Original}");
            foreach (var (provider, status) in _performance.Results)
            {
                Label(ProviderName(provider));
                if (status.Receipt == null)
                {
                    Label(Localize.SubmissionLabel(status));
                    continue;
                }

                foreach (var result in status.Receipt.Results)
                {
                    string target = result.Slot is int slot
                        ? Localize.KeyFormat(keys + "Player", slot + 1)
                        : Instrument.Band.ToLocalizedName();
                    if (result.Standing is not { } standing)
                    {
                        string reasons = Localize.List(result.Reasons.Select(Localize.SubmissionReason));
                        Label($"{target}   ·   {Localize.Key(keys + "Declined")}   ·   {reasons}");
                        continue;
                    }

                    // A slot identifies the performance. Credit and the ranked score come from the returned standing.
                    string owner = standing.IsBand ? target : $"{target}   ·   {PlayerName(standing.Slots[0])}";
                    Label($"{owner}   ·   {Localize.LeaderboardRank(result)}   ·   {Score(standing)}");
                    if (!GlobalVariables.OfflineMode && _providers.EnabledProviders.Contains(provider))
                    {
                        string board = standing.IsBand ? target : LeaderboardBoards.PartName(standing.Slots[0].Part);
                        Choice($"{Localize.Key(keys + "View")}   ·   {board}", () =>
                        {
                            _performance.Changed -= ShowResults;
                            _solo = standing.IsBand ? null : standing.Slots[0].Part;
                            Connect(provider, standing.EnginePreset);
                        });
                    }
                }
            }
        }

        private void ChooseProvider()
        {
            Reset(Localize.Key(KEYS, "ChooseProvider"), _page == null ? null : ShowPage);
            foreach (var address in _providers.EnabledProviders)
            {
                Choice($"{ProviderName(address)}   ·   {address.AbsoluteUri}", () => Connect(address));
            }
        }

        private static IEnumerable<(YargProfile Profile, LeaderboardLink Link)> LinkedPlayers(Uri provider)
        {
            var providers = SettingsManager.Settings.Leaderboards;
            foreach (var player in PlayerContainer.Players)
            {
                if (player.IsReplay || !LeaderboardAccounts.CanLink(player.Profile))
                {
                    continue;
                }
                var link = providers.FindLink(provider, player.Profile.Id);
                if (link != null)
                {
                    yield return (player.Profile, link);
                }
            }
        }

        private void ChooseAccount()
        {
            if (_accounts.Length == 1)
            {
                ShowRanks(_accounts[0].Link);
                return;
            }

            Reset(Localize.Key(KEYS, "ChooseAccount"), ReturnToBoard);
            foreach (var (profile, link) in _accounts)
            {
                Choice($"{profile.Name}   ·   {link.Account.DisplayName}", () => ShowRanks(link));
            }
        }

        private void ShowRanks(LeaderboardLink link)
        {
            _standings = (_page, _cursors);
            _cursors = new();
            _link = link;
            Reload();
        }

        private void BackToStandings()
        {
            _link = null;
            (_page, _cursors) = _standings;
            _standings = default;
            ReturnToBoard();
        }

        private void Connect(Uri address, string preset = null)
        {
            _client?.Dispose();
            _client = null;
            _address = address;
            _title = $"{_song.Name.Original}   ·   {ProviderName(address)}";
            _preset = preset;
            Reload();
        }

        private void Reload()
        {
            _cursors.Clear();
            _cursors.Push(null);
            Load().Forget();
        }

        private async UniTask Load()
        {
            _page = null;
            Reset(_title);
            Label(Localize.Key(KEYS, "Loading"));
            var token = _lifetime.Token;
            try
            {
                if (_client == null)
                {
                    var client = await LeaderboardClient.ConnectAsync(_address, token);
                    if (!_dialog.IsOpen)
                    {
                        client.Dispose();
                        return;
                    }
                    _client = client;
                }

                var info = _client.Provider;
                if (!info.SupportsLeaderboardRead)
                {
                    Unavailable(Localize.Key(KEYS, "NoBoards"));
                    return;
                }
                if (_link != null)
                {
                    await LoadSummary(token);
                    return;
                }
                if (_preset != null && !info.EnginePresets.Contains(_preset))
                {
                    if (info.EnginePresets.Count > 0)
                    {
                        Unavailable(Localize.Key(KEYS, "NoBoard"), showFilters: true);
                        return;
                    }
                    _preset = null;
                }
                if (!_solo.HasValue && !info.SupportsBand)
                {
                    if (_boards.Length == 0)
                    {
                        Unavailable(Localize.Key(KEYS, "NoBoard"));
                        return;
                    }
                    _solo = _boards[0];
                }

                // An open board can be read even when the provider is not accepting submissions.
                _page = _solo is { } part
                    ? await _client.GetSoloAsync(_song.Hash, part, _preset, cursor: _cursors.Peek(), cancellationToken: token)
                    : await _client.GetBandAsync(_song.Hash, cursor: _cursors.Peek(), cancellationToken: token);
                if (_dialog.IsOpen)
                {
                    ShowPage();
                }
            }
            catch (OperationCanceledException) when (!_dialog.IsOpen)
            {
            }
            catch (ProviderException e) when (e.Code is "cursor_expired" or "invalid_cursor" && _cursors.Count > 1)
            {
                if (_dialog.IsOpen)
                {
                    Reload();
                }
            }
            catch (Exception e) when (Localize.LeaderboardError(e) is string message)
            {
                if (_dialog.IsOpen)
                {
                    Unavailable(message, e is not ProviderException { Code: "board_not_found" });
                    if (e is not ProviderException { Retryable: false } and not NotSupportedException)
                    {
                        Footer(KEYS + ".Retry", () => Load().Forget());
                    }
                }
            }
        }

        private async UniTask LoadSummary(CancellationToken token)
        {
            var session = await _providers.GetSessionAsync(_link);
            if (!_dialog.IsOpen)
            {
                return;
            }
            if (session != null)
            {
                try
                {
                    _page = await _client.GetSummaryAsync(session, _song.Hash, cursor: _cursors.Peek(), cancellationToken: token);
                    if (_dialog.IsOpen)
                    {
                        ShowPage();
                    }
                    return;
                }
                catch (ProviderException e) when (e.Code == "session_expired")
                {
                    _providers.ForgetSession(_link);
                    SettingsManager.SaveSettings();
                }
            }

            if (_dialog.IsOpen)
            {
                Unavailable(Localize.Key("Settings.Leaderboards.SignInAgain"));
                Footer("Settings.Leaderboards.Accounts", () =>
                {
                    DialogManager.Instance.ClearDialog();
                    LeaderboardAccounts.ShowForProvider(_address);
                });
            }
        }

        private void Unavailable(string message, bool showFilters = false)
        {
            Reset(_title, _link != null ? BackToStandings : _performance != null ? ShowResults : null);
            Label(message);
            Controls(showFilters);
        }

        private void Controls(bool showFilters)
        {
            if (_link != null)
            {
                return;
            }
            if (_performance == null && _providers.EnabledProviders.Count > 1)
            {
                Footer(KEYS + ".Provider", ChooseProvider);
            }
            if (!showFilters || _client == null)
            {
                return;
            }
            _accounts = _client.Provider.SupportsAccounts
                ? LinkedPlayers(_address).ToArray()
                : Array.Empty<(YargProfile, LeaderboardLink)>();
            if (_accounts.Length > 0)
            {
                Footer(KEYS + ".MyRanks", ChooseAccount);
            }
            Footer(KEYS + ".Board", ChooseBoard);
            if (_solo.HasValue)
            {
                Footer(KEYS + ".Difficulty", ChooseDifficulty);
                if (_client.Provider.EnginePresets.Count > 1)
                {
                    Footer(KEYS + ".Preset", ChoosePreset);
                }
            }
        }

        private void ChooseBoard()
        {
            Reset(Localize.Key(KEYS, "ChooseBoard"), ReturnToBoard);
            if (_client.Provider.SupportsBand)
            {
                Choice(Instrument.Band.ToLocalizedName(), () => Select(null));
            }
            foreach (var group in _boards.GroupBy(b => (b.GameMode, b.Instrument, b.VocalSelection)))
            {
                var board = group.OrderByDescending(b => b.Difficulty == _solo?.Difficulty).First();
                Choice(LeaderboardBoards.PartName(board), () => Select(board));
            }
        }

        private void Select(SoloBoard? part)
        {
            _solo = part;
            Reload();
        }

        private void ChooseDifficulty()
        {
            Reset(Localize.Key(KEYS, "ChooseDifficulty"), ReturnToBoard);
            var part = _solo.Value;
            foreach (var board in _boards.Where(b => b.GameMode == part.GameMode && b.Instrument == part.Instrument &&
                         b.VocalSelection == part.VocalSelection).OrderByDescending(b => b.Difficulty))
            {
                Choice(board.Difficulty.ToLocalizedName(), () => Select(board));
            }
        }

        private void ChoosePreset()
        {
            Reset(Localize.Key(KEYS, "ChoosePreset"), ReturnToBoard);
            foreach (var preset in _client.Provider.EnginePresets)
            {
                Choice(preset, () =>
                {
                    _preset = preset;
                    Reload();
                });
            }
        }

        private void ReturnToBoard()
        {
            if (_page == null)
            {
                Load().Forget();
                return;
            }
            ShowPage();
        }

        private void ShowPage()
        {
            Reset(_title, _link != null ? BackToStandings : _performance != null ? ShowResults : null);
            Label(_link == null ? BoardLabel(_solo, _preset) :
                Localize.KeyFormat((KEYS, "RanksFor"), _link.Account.DisplayName));
            Controls(showFilters: true);
            if (_page.Entries.Count == 0)
            {
                Label(Localize.Key(KEYS, _link == null ? "Empty" : "NoRanks"));
            }
            foreach (var entry in _page.Entries)
            {
                string description = _link == null || entry.IsBand
                    ? string.Join(", ", entry.Slots.Select(PlayerName))
                    : BoardLabel(entry.Slots[0].Part, entry.EnginePreset);
                if (_link != null && entry.IsBand)
                {
                    description = $"{Instrument.Band.ToLocalizedName()}   ·   {description}";
                }
                var text = Choice(description, () => ShowDetails(entry));
                if (_link == null && _accounts.Any(a => entry.Includes(a.Link.Account)))
                {
                    text.fontStyle |= FontStyles.Bold;
                }
                text.alignment = TextAlignmentOptions.MidlineLeft;
                Column(Object.Instantiate(text, text.transform.parent), 0.02f, 0.15f, $"#{entry.Rank}");
                var score = Object.Instantiate(text, text.transform.parent);
                score.alignment = TextAlignmentOptions.MidlineRight;
                Column(score, 0.71f, 0.98f, Score(entry));
                Column(text, 0.16f, 0.70f, description);
            }
            if (_cursors.Count > 1)
            {
                Footer("Menu.Common.Previous", () =>
                {
                    _cursors.Pop();
                    Load().Forget();
                });
            }
            if (_page.NextCursor is { } cursor)
            {
                Footer("Menu.Common.Next", () =>
                {
                    _cursors.Push(cursor);
                    Load().Forget();
                });
            }
        }

        private string BoardLabel(SoloBoard? board, string preset)
        {
            if (board is not { } part)
            {
                return Instrument.Band.ToLocalizedName();
            }
            string label = $"{LeaderboardBoards.PartName(part)}   ·   {part.Difficulty.ToLocalizedName()}";
            if (_client.Provider.EnginePresets.Count > 1)
            {
                label += "   ·   " + (preset ?? _client.Provider.EnginePresets[0]);
            }
            return label;
        }

        private static string PlayerName(StandingSlot slot) => slot.IsGuest ? Localize.Key(KEYS, "Guest") : slot.DisplayName;

        private static string Score(Standing entry) => entry.ExpertPercentage is { } percentage
            ? $"{percentage:N2}%"
            : Localize.KeyFormat((KEYS, "Score"), entry.Score);

        private void ShowDetails(Standing entry, ReplayInfo replay = null, string error = null)
        {
            Reset($"#{entry.Rank}   ·   {Score(entry)}   ·   {ProviderName(_address)}", ShowPage);
            if (replay != null)
            {
                Label(Localize.Key(KEYS, "ReplaySaved"));
                Footer("Menu.ScoreScreen.ViewReplay", () =>
                {
                    DialogManager.Instance.ClearDialog();
                    ReplayViewType.ViewReplay(replay, _song).Forget();
                });
            }
            else if (_performance == null && entry.ReplayUrl != null)
            {
                if (error != null)
                {
                    Label(error);
                }
                Footer(KEYS + ".DownloadReplay", () => DownloadReplay(entry).Forget());
            }
            if (entry.ExpertReferenceScore is { } reference)
            {
                Label(Localize.KeyFormat((KEYS, "Reference"), entry.Score, reference));
            }
            foreach (var slot in entry.Slots)
            {
                var part = slot.Part;
                Choice($"{PlayerName(slot)}   ·   {LeaderboardBoards.PartName(part)}   ·   {part.Difficulty.ToLocalizedName()}", ShowPage);
            }
        }

        private async UniTask DownloadReplay(Standing entry)
        {
            Reset(_title);
            Label(Localize.Key(KEYS, "DownloadingReplay"));
            try
            {
                var replay = await ReplayContainer.DownloadAsync(_address, entry, _lifetime.Token);
                if (_dialog.IsOpen)
                {
                    ShowDetails(entry, replay);
                }
            }
            catch (OperationCanceledException) when (!_dialog.IsOpen)
            {
            }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException
                                         or HttpRequestException or TimeoutException)
            {
                if (_dialog.IsOpen)
                {
                    ShowDetails(entry, error: Localize.Key(KEYS, "DownloadFailed"));
                }
            }
        }

        private void Reset(string title, UnityAction back = null)
        {
            _dialog.ResetPage(title, back);
            Footer(back == null ? "Menu.Common.Close" : "Menu.Common.Back", back ?? DialogManager.Instance.ClearDialog);
        }

        private void Footer(string key, UnityAction action)
        {
            var text = _dialog.AddDialogButton(key, action).Text;
            text.enableAutoSizing = true;
            text.fontSizeMax = 24;
        }

        private void Label(string value)
        {
            var label = _dialog.AddListEntry(_dialog.Title);
            label.fontStyle = FontStyles.Normal;
            label.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, 48);
            label.text = value;
        }

        private TextMeshProUGUI Choice(string value, UnityAction action)
        {
            var label = _dialog.AddListButton(value, action, closeOnClick: false).Text;
            label.richText = false;
            label.enableAutoSizing = true;
            label.fontSizeMax = 30;
            label.parseCtrlCharacters = false;
            label.textWrappingMode = TextWrappingModes.NoWrap;
            label.overflowMode = TextOverflowModes.Ellipsis;
            return label;
        }

        private static void Column(TextMeshProUGUI label, float left, float right, string text)
        {
            var rect = label.rectTransform;
            rect.anchorMin = new Vector2(left, 0);
            rect.anchorMax = new Vector2(right, 1);
            rect.offsetMin = rect.offsetMax = Vector2.zero;
            label.text = text;
        }
    }
}
