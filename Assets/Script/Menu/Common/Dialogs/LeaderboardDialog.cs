using TMPro;
using UnityEngine;
using UnityEngine.Events;
using YARG.Menu.Persistent;

namespace YARG.Menu.Dialogs
{
    // Provider and account names are plain text, including when they contain TMP markup.
    internal abstract class LeaderboardDialog
    {
        protected readonly ListDialog _dialog;

        protected LeaderboardDialog(string title)
        {
            _dialog = DialogManager.Instance.ShowList(title);
            _dialog.Title.richText = false;
            _dialog.Title.parseCtrlCharacters = false;
            _dialog.Title.textWrappingMode = TextWrappingModes.NoWrap;
            _dialog.Title.enableAutoSizing = true;
            _dialog.Title.fontSizeMax = 30;
            _dialog.Title.overflowMode = TextOverflowModes.Ellipsis;
        }

        protected void Reset(string title, UnityAction back = null)
        {
            _dialog.ResetPage(title, back);
            Footer(back == null ? "Menu.Common.Close" : "Menu.Common.Back", back ?? DialogManager.Instance.ClearDialog);
        }

        protected void Footer(string key, UnityAction action)
        {
            var text = _dialog.AddDialogButton(key, action).Text;
            text.enableAutoSizing = true;
            text.fontSizeMax = 24;
        }

        protected void Label(string value)
        {
            var label = _dialog.AddListEntry(_dialog.Title);
            label.fontStyle = FontStyles.Normal;
            label.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, 48);
            label.text = value;
        }

        protected TextMeshProUGUI Choice(string value, UnityAction action)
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
    }
}
