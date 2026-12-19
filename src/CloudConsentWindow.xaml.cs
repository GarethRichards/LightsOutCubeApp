using LightsOutCube.Services;
using System.Windows;

namespace LightsOutCube
{
    public partial class CloudConsentWindow : Window
    {
        public CloudConsentResult Result { get; private set; } = new(false, null);

        public CloudConsentWindow(string suggestedName)
        {
            InitializeComponent();
            NameBox.Text = suggestedName;
            Loaded += (_, _) =>
            {
                NameBox.Focus();
                NameBox.SelectAll();
            };
        }

        private void OnAcceptClick(object sender, RoutedEventArgs e)
        {
            var name = NameBox.Text?.Trim() ?? string.Empty;
            if (!PlayFabLeaderboardService.IsValidDisplayName(name))
            {
                ErrorText.Text = "Enter a user name of 3 to 25 characters.";
                ErrorText.Visibility = Visibility.Visible;
                return;
            }

            Result = new CloudConsentResult(true, name);
            DialogResult = true;
        }

        private void OnDeclineClick(object sender, RoutedEventArgs e)
        {
            Result = new CloudConsentResult(false, null);
            DialogResult = false;
        }
    }
}
