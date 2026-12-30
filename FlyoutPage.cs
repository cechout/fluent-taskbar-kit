using System;
using Microsoft.UI.Xaml;


namespace FluentTaskbarKit
{
    // a page the flyout drills into, like a page of the Windows quick settings:
    // a page header with the back-button and the title, the content below it; FlyoutWindow.Navigate shows it
    public sealed class FlyoutPage
    {
        // === constructor ===

        public FlyoutPage(string title, UIElement content)
        {
            Title = title;
            Content = content;
        }



        // === public api ===

        // the text in the page header
        public string Title { get; }

        // what scrolls under the page header
        public UIElement Content { get; }

        // stays under the page header while the content scrolls (a mode row, tabs)
        public UIElement? Top { get; init; }

        // takes the place of the flyout footer while the page shows (an action for the whole page)
        public UIElement? Footer { get; init; }

        // raised on the ui thread when the page comes into view and once it has left it (back, or the flyout hid)
        public event Action<bool>? ShownChanged;

        internal void RaiseShownChanged(bool shown) => ShownChanged?.Invoke(shown);
    }
}
