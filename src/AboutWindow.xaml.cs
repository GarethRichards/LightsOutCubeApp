using LightsOutCube.Services;
using LightsOutCube.ViewModels;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Navigation;

namespace LightsOutCube
{
    public partial class AboutWindow : Window
    {
        private readonly AboutViewModel _vm;
        private GridViewColumnHeader _lastHeader;
        private ListSortDirection _lastDirection = ListSortDirection.Ascending;

        public AboutWindow()
        {
            InitializeComponent();
            _vm = new AboutViewModel();
            DataContext = _vm;
            CloudSharingCheckBox.IsChecked = PlayFabLeaderboardService.Instance.HasConsent;
            RetryOptOutButton.Visibility = PlayFabLeaderboardService.Instance.OptOutSaveFailed ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void CloudSharingCheckBox_Click(object sender, RoutedEventArgs e)
        {
            var wanted = CloudSharingCheckBox.IsChecked == true;
            try
            {
                CloudSharingCheckBox.IsEnabled = false;
                await _vm.SetCloudSharingEnabledAsync(wanted);
            }
            catch (Exception ex)
            {
                var message = wanted ? "Could not save your sharing preference. Please retry." : "Could not save your sharing preference. Sharing is disabled for this session, but may be enabled again after restart. Please retry.";
                MessageBox.Show(this, $"{message}\n\n{ex.Message}", "Cloud sharing", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                CloudSharingCheckBox.IsChecked = PlayFabLeaderboardService.Instance.HasConsent;
                CloudSharingCheckBox.IsEnabled = true;
                RetryOptOutButton.Visibility = PlayFabLeaderboardService.Instance.OptOutSaveFailed ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private async void RetryOptOutButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                RetryOptOutButton.IsEnabled = false;
                await _vm.SetCloudSharingEnabledAsync(false);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Could not save your preference. Sharing is disabled for this session, but may be enabled again after restart. Please retry.\n\n{ex.Message}", "Cloud sharing", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                RetryOptOutButton.IsEnabled = true;
                RetryOptOutButton.Visibility = PlayFabLeaderboardService.Instance.OptOutSaveFailed ? Visibility.Visible : Visibility.Collapsed;
                CloudSharingCheckBox.IsChecked = PlayFabLeaderboardService.Instance.HasConsent;
            }
        }

        private async void CloudEntry_Expanded(object sender, RoutedEventArgs e)
        {
            if (ReferenceEquals(sender, e.OriginalSource) && ((Expander)sender).DataContext is CloudLeaderboardDisplayEntry entry)
                await _vm.LoadCloudDetailsAsync(entry);
        }

        private async void RefreshCloudButton_Click(object sender, RoutedEventArgs e)
        {
            await RefreshCloudAsync(true);
        }

        private async Task RefreshCloudAsync(bool userRequested)
        {
            try
            {
                await _vm.RefreshCloudLeaderboardAsync(userRequested);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Cloud leaderboard refresh failed: {ex}");
            }
            finally
            {
                CloudSharingCheckBox.IsChecked = PlayFabLeaderboardService.Instance.HasConsent;
            }
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                // Refresh VM data; UI bindings will reflect the collections
                _vm.Refresh();
                _vm.RefreshHighScores();
            }
            catch { /* Ignore error */ }

            // Load without prompting; the Refresh button is where the player can opt in.
            await RefreshCloudAsync(false);
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            this.Close();
        }

        private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            try
            {
                var psi = new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true };
                Process.Start(psi);
            }
            catch { /* best-effort */ }
            e.Handled = true;
        }

        private void GridViewColumnHeader_Click(object sender, RoutedEventArgs e)
        {
            if (!(e.OriginalSource is GridViewColumnHeader header) || header.Column == null)
                return;

            // determine sort property name: prefer Tag, fallback to binding path
            string sortBy = header.Tag as string;
            if (string.IsNullOrEmpty(sortBy) && header.Column.DisplayMemberBinding is Binding b && b.Path != null)
                sortBy = b.Path.Path;

            if (string.IsNullOrEmpty(sortBy)) return;

            // find the ListView that owns this header
            var listView = FindAncestor<ListView>(header);
            if (listView == null) return;

            var view = CollectionViewSource.GetDefaultView(listView.ItemsSource);
            if (view == null) return;

            // toggle direction if same column clicked twice
            var direction = ListSortDirection.Ascending;
            if (_lastHeader == header)
            {
                direction = _lastDirection == ListSortDirection.Ascending
                    ? ListSortDirection.Descending
                    : ListSortDirection.Ascending;
            }

            view.SortDescriptions.Clear();
            view.SortDescriptions.Add(new SortDescription(sortBy, direction));
            view.Refresh();

            _lastHeader = header;
            _lastDirection = direction;
        }

        // small visual-tree helper
        private static T FindAncestor<T>(DependencyObject current) where T : DependencyObject
        {
            while (current != null)
            {
                if (current is T t) return t;
                current = System.Windows.Media.VisualTreeHelper.GetParent(current);
            }
            return null;
        }
    }
}
