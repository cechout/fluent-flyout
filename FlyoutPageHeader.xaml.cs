using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;


namespace FluentTaskbarKit
{
    // the header of a page below the root: back button and title
    public sealed partial class FlyoutPageHeader : UserControl
    {
        public event Action? BackRequested;

        public FlyoutPageHeader(string title)
        {
            InitializeComponent();

            TitleText.Text = title;
            AutomationProperties.SetName(BackButton, FlyoutWindow.BackButtonName);
            ToolTipService.SetToolTip(BackButton, FlyoutWindow.BackButtonName);
        }

        public void FocusBackButton() => BackButton.Focus(FocusState.Programmatic);

        public void ShowLine(bool visible) => Line.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

        private void BackButton_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke();
    }
}
