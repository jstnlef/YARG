using System;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using YARG.Leaderboards;
using YARG.Localization;
using YARG.Menu.Persistent;
using YARG.Menu.Settings;
using YARG.Settings;

namespace YARG.Menu.Dialogs
{
    public sealed class LeaderboardProviderDialog : Dialog
    {
        private const string KEYS = "Settings.Leaderboards";

        [SerializeField] private TMP_InputField _address;
        [SerializeField] private TMP_InputField _providerName;
        [SerializeField] private TextMeshProUGUI _addressLabel;
        [SerializeField] private TextMeshProUGUI _nameLabel;
        [SerializeField] private TextMeshProUGUI _error;

        private Uri _previous;

        public void Initialize(Uri previous)
        {
            _previous = previous;
            Title.text = Localize.Key(KEYS, previous == null ? "Add" : "EditProvider");
            _addressLabel.text = Localize.Key(KEYS, "Address");
            _nameLabel.text = Localize.Key(KEYS, "Name");
            ((TMP_Text) _providerName.placeholder).text = Localize.Key(KEYS, "NameHint");
            if (previous != null)
            {
                _address.SetTextWithoutNotify(previous.AbsoluteUri);
                _providerName.SetTextWithoutNotify(SettingsManager.Settings.Leaderboards.CustomProviders[previous]);
            }

            _address.onValueChanged.AddListener(_ => _error.text = string.Empty);
            _address.onSubmit.AddListener(_ => _providerName.ActivateInputField());
            _providerName.onSubmit.AddListener(_ => Submit());
            _address.ActivateInputField();
        }

        private void Update()
        {
            if (Keyboard.current?.tabKey.wasPressedThisFrame == true)
            {
                var next = _address.isFocused ? _providerName : _address;
                next.ActivateInputField();
            }
        }

        public override void Submit()
        {
            var providers = SettingsManager.Settings.Leaderboards;
            var address = LeaderboardSettings.ParseAddress(_address.text.Trim());
            if (address == null)
            {
                _error.text = Localize.Key(KEYS, "InvalidAddress");
                _address.ActivateInputField();
                return;
            }
            if (address != _previous && (address == providers.OfficialProvider || providers.CustomProviders.ContainsKey(address)))
            {
                _error.text = Localize.Key(KEYS, "Duplicate");
                _address.ActivateInputField();
                return;
            }

            string name = string.IsNullOrWhiteSpace(_providerName.text) ? address.Host : _providerName.text;
            if (_previous == null)
            {
                providers.Add(address, name);
            }
            else
            {
                providers.Edit(_previous, address, name);
            }
            DialogManager.Instance.ClearDialog();
            SettingsMenu.Instance.RefreshSettingsKeepPosition();
        }
    }
}
