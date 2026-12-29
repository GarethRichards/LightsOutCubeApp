using LightsOutCube.Model;
using LightsOutCube.Services;
using LightsOutCube.Utilities;
using LightsOutCube.ViewModels;
using System;
using System.Collections;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace LightsOutCube.Controls
{
    public partial class CelebrationView : UserControl
    {
        public CelebrationView()
        {
            InitializeComponent();
        }

        // Applies the player's cloud choice and returns a status message to display.
        public Func<CloudConsentResult, Task<string>> CloudConsentHandler { get; set; }

        public void Show(SpeedRunSummary summary, IEnumerable runs, bool offerCloudUpload = false, string suggestedName = null)
        {
            try
            {
                ShowConsentPrompt(offerCloudUpload, suggestedName);
                Visibility = Visibility.Visible;
                SubtitleText.Text = $"You completed {summary.SolvedCount} puzzles";
                var ts = TimeSpan.FromMilliseconds(summary.TotalElapsedMs);
                var timeStr = ts.TotalMinutes >= 1 ? ts.ToString(@"mm\:ss\.fff") : ts.ToString(@"s\.fff") + "s";
                TimeText.Text = $"in {timeStr}!";
                SpeedRunsList.ItemsSource = runs;

                // Highlight the matching run in the list: match by timestamp formatted the same way used in AboutViewModel
                var formatted = summary.Timestamp.LocalDateTime.ToString("g", CultureInfo.CurrentCulture);
                int rank = 1;
                foreach (var item in runs)
                {
                    if (item is SpeedRunEntryWrapper wrapper)
                    {
                        wrapper.IsLatest = string.Equals(wrapper.Timestamp, formatted, StringComparison.CurrentCulture);
                        rank = wrapper.Rank;
                    }
                }
                HighScoreText.Visibility = rank == 1 ? Visibility.Visible : Visibility.Collapsed;
                // ensure UI scrolls to the latest entry
                try { SpeedRunsList.AnimateLatestVisible(TimeSpan.FromSeconds(5)); } catch { /* Ignore */ }
                // start confetti and ribbons using centralized Effects helper, routing shapes into CelebrationView
                Effects.StartConfetti(this, (elem) => AddConfetti(elem), (elem) => RemoveConfetti(elem));
                Effects.StartRibbons(this, (elem) => AddRibbon(elem));
                // also start fireworks particle bursts
                Effects.StartFireworks(this, (elem) => AddConfetti(elem), (elem) => RemoveConfetti(elem));
            }
            catch { /* best-effort */ }
        }


        // Methods to allow outer code to add/remove visual elements (confetti/ribbons)
        public void AddConfetti(UIElement element)
        {
            try { Dispatcher.Invoke(() => this.ConfettiCanvas.Children.Add(element)); } catch { /* best-effort */ }
        }

        public void RemoveConfetti(UIElement element)
        {
            try { Dispatcher.Invoke(() => this.ConfettiCanvas.Children.Remove(element)); } catch { /* best-effort */ }
        }

        public void AddRibbon(UIElement element)
        {
            try { Dispatcher.Invoke(() => this.RibbonCanvas.Children.Add(element)); } catch { /* best-effort */ }
        }

        void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Visibility = Visibility.Collapsed;
        }

        private void ShowConsentPrompt(bool offer, string suggestedName)
        {
            var visibility = offer ? Visibility.Visible : Visibility.Collapsed;
            ConsentPanel.Visibility = visibility;
            ConsentInput.Visibility = Visibility.Visible;
            UploadButton.Visibility = visibility;
            DeclineButton.Visibility = visibility;
            UploadButton.IsEnabled = true;
            DeclineButton.IsEnabled = true;
            ConsentError.Visibility = Visibility.Collapsed;
            ConsentText.Text = ConsentPrompt;
            if (offer)
                NameBox.Text = suggestedName ?? string.Empty;
        }

        private const string ConsentPrompt =
            "Enable automatic sharing of your puzzle bests and speed runs to the PlayFab leaderboard? Your user name, times and per-level results will be visible to all players. You can turn score sharing off later in About.";

        private async void UploadButton_Click(object sender, RoutedEventArgs e)
        {
            var name = NameBox.Text?.Trim() ?? string.Empty;
            if (!PlayFabLeaderboardService.IsValidDisplayName(name))
            {
                ConsentError.Text = "Enter a user name of 3 to 25 characters.";
                ConsentError.Visibility = Visibility.Visible;
                return;
            }

            await ApplyChoiceAsync(new CloudConsentResult(true, name), "Uploading your score...");
        }

        private async void DeclineButton_Click(object sender, RoutedEventArgs e)
        {
            await ApplyChoiceAsync(new CloudConsentResult(false, null), null);
        }

        private async Task ApplyChoiceAsync(CloudConsentResult choice, string progressText)
        {
            UploadButton.IsEnabled = false;
            DeclineButton.IsEnabled = false;
            ConsentError.Visibility = Visibility.Collapsed;
            ConsentInput.Visibility = Visibility.Collapsed;
            if (progressText != null)
                ConsentText.Text = progressText;

            string result = null;
            try
            {
                if (CloudConsentHandler != null)
                    result = await CloudConsentHandler(choice);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Cloud consent handling failed: {ex}");
                result = choice.Accepted ? "Could not enable sharing or upload your score. Please retry." : "Could not save your preference. Sharing is disabled for this session, but may be enabled again after restart. Please retry.";
            }

            if ((choice.Accepted && !PlayFabLeaderboardService.Instance.IsLoggedIn) || (!choice.Accepted && !string.IsNullOrEmpty(result)))
            {
                ConsentInput.Visibility = Visibility.Visible;
                ConsentError.Text = result ?? "Could not enable sharing. Please try again.";
                ConsentError.Visibility = Visibility.Visible;
                ConsentText.Text = ConsentPrompt;
                UploadButton.IsEnabled = true;
                DeclineButton.IsEnabled = true;
                return;
            }
            UploadButton.Visibility = Visibility.Collapsed;
            DeclineButton.Visibility = Visibility.Collapsed;
            if (string.IsNullOrEmpty(result))
                ConsentPanel.Visibility = Visibility.Collapsed;
            else
                ConsentText.Text = result;
        }
    }
}
