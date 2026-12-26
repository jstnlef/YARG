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
        private Action<string, string, bool> _signIn;
        private bool _busy;

        // Account credentials share the provider editor's two input fields.
        private TMP_InputField Username => _address;
        private TMP_InputField Password => _providerName;

        public void InitializeSignIn(string profile, Uri provider, Action<string, string, bool> signIn)
        {
            _signIn = signIn;
            Title.richText = false;
            Title.text = Localize.KeyFormat((KEYS, "SignInTo"), profile);
            _addressLabel.richText = false;
            _addressLabel.text = provider.AbsoluteUri;
            _nameLabel.text = Localize.Key(KEYS, "Password");
            ((TMP_Text) Username.placeholder).text = Localize.Key(KEYS, "Username");
            ((TMP_Text) Password.placeholder).text = Localize.Key(KEYS, "Password");
            Password.contentType = TMP_InputField.ContentType.Password;
            Password.asteriskChar = '*';
            Password.restoreOriginalTextOnEscape = false;
            ConfigureInputs();
        }

        public void Register() => SignIn(true);

        private void SignIn(bool register)
        {
            if (_busy)
            {
                return;
            }
            if (string.IsNullOrWhiteSpace(Username.text) || Password.text.Length == 0)
            {
                ShowError(Localize.Key(KEYS, "MissingCredentials"));
                return;
            }

            _busy = Username.readOnly = Password.readOnly = true;
            _error.text = Localize.Key(KEYS, "SigningIn");
            string password = Password.text;
            Password.SetTextWithoutNotify(string.Empty);
            _signIn(Username.text, password, register);
        }

        public void ShowError(string error)
        {
            _busy = Username.readOnly = Password.readOnly = false;
            _error.text = error;
        }

        protected override void OnBeforeClose()
        {
            if (_signIn != null)
            {
                Password.SetTextWithoutNotify(string.Empty);
            }
        }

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

            ConfigureInputs();
        }

        private void ConfigureInputs()
        {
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
            if (_signIn != null)
            {
                SignIn(false);
                return;
            }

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
