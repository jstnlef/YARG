using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using YARG.Helpers.Extensions;
using YARG.Menu.Navigation;
using YARG.Menu.Persistent;

namespace YARG.Menu.Dialogs
{
    public class ListDialog : Dialog
    {
        [Space]
        [SerializeField]
        private Transform _listContainer;
        [SerializeField]
        private ColoredButton _listButtonPrefab;

        private UnityAction _backAction;

        protected override void Cancel()
        {
            if (_backAction != null)
            {
                _backAction();
                return;
            }
            base.Cancel();
        }

        public ColoredButton AddListButton(string text, UnityAction handler = null, bool closeOnClick = true)
        {
            var button = AddListEntry(_listButtonPrefab);

            var navigatable = button.GetComponentInChildren<NavigatableUnityButton>();
            NavigationGroup.InsertNavigatable(GetListEndIndex(), navigatable);

            button.Text.text = text;
            if (closeOnClick)
            {
                if (handler != null)
                {
                    button.OnClick.AddListener(() =>
                    {
                        handler();
                        DialogManager.Instance.ClearDialog();
                    });
                }
                else
                {
                    button.OnClick.AddListener(() => DialogManager.Instance.ClearDialog());
                }
            }
            else if (handler != null)
            {
                button.OnClick.AddListener(handler);
            }

            return button;
        }

        private int GetListEndIndex()
        {
            int index = 0;
            foreach (var navigatable in NavigationGroup.Navigatables)
            {
                if (navigatable.transform.IsChildOf(DialogButtonContainer))
                {
                    break;
                }

                index++;
            }

            return index;
        }

        public T AddListEntry<T>(T prefab)
            where T : Object
        {
            return Instantiate(prefab, _listContainer);
        }

        public void ClearList()
        {
            _listContainer.DestroyChildren();
        }

        public override void ClearDialog()
        {
            base.ClearDialog();

            ClearList();
            _backAction = null;
        }

        public void ResetPage(string title, UnityAction back = null)
        {
            ClearDialog();
            Title.text = title;
            _backAction = back;
            var scroll = _listContainer.GetComponentInParent<ScrollRect>(true);
            if (scroll != null)
            {
                scroll.StopMovement();
                scroll.verticalNormalizedPosition = 1;
            }
        }
    }
}
