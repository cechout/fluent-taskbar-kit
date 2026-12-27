using System;
using Microsoft.UI.Xaml;


namespace FluentTaskbarKit
{
    // a page the flyout drills into, like a page of the Windows quick settings: a header with the back button and
    // the title, the content below it; FlyoutWindow.Navigate shows it
    // Top stays under the header while the content scrolls (a mode row, tabs); Footer takes the place of the flyout
    // footer while the page shows (an action for the whole page)
    public sealed class FlyoutPage
    {
        public FlyoutPage(string title, UIElement content)
        {
            Title = title;
            Content = content;
        }

        public string Title { get; }
        public UIElement Content { get; }
        public UIElement? Top { get; init; }
        public UIElement? Footer { get; init; }

        // raised on the ui thread when the page comes into view and once it has left it (back, or the flyout hid)
        public event Action<bool>? ShownChanged;

        internal void RaiseShownChanged(bool shown) => ShownChanged?.Invoke(shown);
    }
}
