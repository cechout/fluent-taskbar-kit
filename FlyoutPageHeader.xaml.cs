using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;


namespace FluentTaskbarKit
{
    // the page header of a page below the root: back-button and title
    public sealed partial class FlyoutPageHeader : UserControl
    {
        // === constructor ===

        public FlyoutPageHeader(string title)
        {
            InitializeComponent();

            TitleText.Text = title;
            AutomationProperties.SetName(BackButton, FlyoutWindow.BackButtonName);
            ToolTipService.SetToolTip(BackButton, FlyoutWindow.BackButtonName);
        }


        // === public api ===

        // raised by a click on the back-button
        public event Action? BackRequested;

        // the focus goes to the back-button, as it does when a page of the Windows quick settings opens
        public void FocusBackButton() => BackButton.Focus(FocusState.Programmatic);

        // the line under the page header shows only while the content is scrolled
        public void ShowLine(bool visible) => ScrollLine.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

        // the same line for the fixed top of a page; parsed, so its brush follows the theme as the one in the page header
        public static Border CreateLine() => (Border)XamlReader.Load(
            "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Height='1' Margin='0,0,0,-1' " +
            "VerticalAlignment='Bottom' Background='{ThemeResource DividerStrokeColorDefaultBrush}' IsHitTestVisible='False' " +
            "Visibility='Collapsed' />");


        // === user interaction ===

        private void BackButton_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke();
    }
}
