using System;
using Microsoft.UI.Xaml;


namespace FluentTaskbarKit
{
    // a page the flyout drills into, like a page of the Windows quick settings: a header with the back button and
    // the title, the content below it; FlyoutWindow.Navigate shows it
    public sealed class FlyoutPage
    {
        public FlyoutPage(string title, UIElement content)
        {
            Title = title;
            Content = content;
        }

        public string Title { get; }
        public UIElement Content { get; }

        // raised on the ui thread when the page comes into view and once it has left it (back, or the flyout hid)
        public event Action<bool>? ShownChanged;

        internal void RaiseShownChanged(bool shown) => ShownChanged?.Invoke(shown);
    }
}
