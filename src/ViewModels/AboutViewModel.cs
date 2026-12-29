using CommunityToolkit.Mvvm.ComponentModel;
using LightsOutCube.Model;
using LightsOutCube.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

namespace LightsOutCube.ViewModels
{
    public class AboutViewModel : ObservableObject
    {
        public ObservableCollection<SpeedRunEntryWrapper> SpeedRuns { get; } = [];
        public ObservableCollection<HighScoreEntry> HighScores { get; } = [];
        public ObservableCollection<CloudLeaderboardDisplayEntry> CloudLeaderboard { get; } = [];

        private int _cloudRefreshGeneration;

        private string _cloudStatus = "Cloud leaderboard not loaded";
        public string CloudStatus
        {
            get => _cloudStatus;
            private set => SetProperty(ref _cloudStatus, value);
        }

        private bool _isCloudLoading;
        public bool IsCloudLoading
        {
            get => _isCloudLoading;
            private set => SetProperty(ref _isCloudLoading, value);
        }

        public bool IsCloudSharingEnabled => PlayFabLeaderboardService.Instance.HasConsent;
        string _version = "";
        public string Version
        {
            get
            {
                if (!string.IsNullOrEmpty(_version))
                    return _version;

                try
                {
                    var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
                    string version = null;
                    var infoAttr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
                    if (infoAttr != null && !string.IsNullOrWhiteSpace(infoAttr.InformationalVersion))
                        version = infoAttr.InformationalVersion;
                    if (string.IsNullOrEmpty(version))
                    {
                        var fileAttr = asm.GetCustomAttribute<AssemblyFileVersionAttribute>();
                        if (fileAttr != null && !string.IsNullOrWhiteSpace(fileAttr.Version))
                            version = fileAttr.Version;
                    }
                    if (string.IsNullOrEmpty(version))
                        version = asm.GetName().Version?.ToString() ?? "n/a";
                    _version = version;
                }
                catch
                {
                    _version = "n/a";
                }
                return _version;
            }
        }

        public void Refresh()
        {
            SpeedRuns.Clear();
            var runs = ScoreStore.LoadAllSpeedRuns() ?? Enumerable.Empty<SpeedRunSummary>();
            var ordered = runs.OrderByDescending(r => r.SolvedCount).ThenBy(r => r.TotalElapsedMs).ToList();
            int rank = 1;
            for (int idx = 0; idx < ordered.Count; idx++)
            {
                var run = ordered[idx];
                var times = run.TimesMs?.ToList() ?? [];
                var pressCounts = run.PressCounts ?? [];
                var perfects = run.IsPerfect ?? [];

                var wrapper = new SpeedRunEntryWrapper
                {
                    Rank = rank++,
                    SolvedCount = run.SolvedCount,
                    TotalTime = FormatDuration(TimeSpan.FromMilliseconds(run.TotalElapsedMs)),
                    LastPuzzle = run.LastPuzzleSolved,
                    Timestamp = run.Timestamp.LocalDateTime.ToString("g")
                };

                for (int i = 0; i < times.Count; i++)
                {
                    // insert header as first item when i == 0
                    if (i == 0 && wrapper.PuzzleTimes.Count == 0)
                    {
                        wrapper.PuzzleTimes.Add(new PuzzleTimeEntry
                        {
                            Index = 0,
                            Time = "Time",
                            PressCount = 0,
                            PerfectText = "Perfect",
                            IsHeader = true
                        });
                    }

                    var t = TimeSpan.FromMilliseconds(times[i]);
                    var press = pressCounts.ElementAtOrDefault(i);
                    var isPerf = perfects.ElementAtOrDefault(i);
                    wrapper.PuzzleTimes.Add(new PuzzleTimeEntry
                    {
                        Index = i + 1,
                        Time = FormatDuration(t),
                        PressCount = press,
                        PerfectText = isPerf ? "Yes" : "No"
                    });
                }
                SpeedRuns.Add(wrapper);
            }
        }

        public void RefreshHighScores()
        {
            HighScores.Clear();

            var records = ScoreStore.LoadAll() ?? Enumerable.Empty<ScoreRecord>();
            foreach (var rec in records.OrderByDescending(r => r.PuzzleId))
            {
                HighScores.Add(new HighScoreEntry
                {
                    Puzzle = rec.PuzzleId,
                    Time = FormatDuration(rec.Duration),
                    PressCount = rec.PressCount,
                    PerfectText = rec.IsPerfect ? "Yes" : "No",
                    Timestamp = rec.Timestamp.LocalDateTime.ToString("g")
                });
            }
        }

        public async Task SetCloudSharingEnabledAsync(bool enabled)
        {
            if (!enabled)
            {
                _cloudRefreshGeneration++;
                IsCloudLoading = false;
                CloudLeaderboard.Clear();
                CloudStatus = "Cloud score sharing is off";
            }
            var sharingEnabled = await PlayFabLeaderboardService.Instance.SetCloudSharingEnabledAsync(enabled);
            OnPropertyChanged(nameof(IsCloudSharingEnabled));

            if (!sharingEnabled)
            {
                CloudLeaderboard.Clear();
                CloudStatus = "Cloud score sharing is off";
                return;
            }

            await RefreshCloudLeaderboardAsync(false);
        }

        // userRequested=true lets the player (re)answer the consent prompt if they haven't opted in.
        public async Task RefreshCloudLeaderboardAsync(bool userRequested)
        {
            var service = PlayFabLeaderboardService.Instance;
            if (userRequested && (!service.HasConsent || service.RequiresDisplayNameCorrection))
                service.ResetConsent();

            var generation = ++_cloudRefreshGeneration;
            IsCloudLoading = true;
            CloudStatus = service.IsConfigured
                ? "Loading PlayFab leaderboard..."
                : "Cloud leaderboard not configured";

            try
            {
                var entries = await service.GetSpeedRunLeaderboardAsync(50, userRequested);
                if (generation != _cloudRefreshGeneration) return;
                if (!service.HasConsent)
                {
                    CloudStatus = service.StatusMessage;
                    return;
                }
                CloudLeaderboard.Clear();
                foreach (var entry in entries)
                    CloudLeaderboard.Add(CreateCloudLeaderboardEntry(entry));

                CloudStatus = entries.Count == 0 ? service.StatusMessage : "Live PlayFab speed-run leaderboard";
            }
            finally
            {
                if (generation == _cloudRefreshGeneration)
                {
                    IsCloudLoading = false;
                    OnPropertyChanged(nameof(IsCloudSharingEnabled));
                }
            }
        }

        private static CloudLeaderboardDisplayEntry CreateCloudLeaderboardEntry(PlayFabLeaderboardEntry entry) =>
            new(entry, $"#{entry.Position} · {entry.DisplayName}",
                $"{entry.LevelsSolved} solved · {FormatCloudDuration(entry.DurationMilliseconds)}");

        public async Task LoadCloudDetailsAsync(CloudLeaderboardDisplayEntry entry)
        {
            if (entry.DetailsLoaded || entry.IsLoading) return;
            var generation = _cloudRefreshGeneration;
            entry.IsLoading = true;
            try
            {
                var details = await PlayFabLeaderboardService.Instance.GetLeaderboardEntryDetailsAsync(entry.Entry);
                if (generation != _cloudRefreshGeneration || !PlayFabLeaderboardService.Instance.HasConsent) return;
                entry.PuzzleDetails.Clear();
                if (details == null)
                    entry.PuzzleDetails.Add("Run details unavailable. Expand again to retry.");
                else
                {
                    entry.DetailsLoaded = true;
                    entry.Summary += details.Levels.All(level => level.Perfect) ? " · Perfect: Yes" : " · Perfect: No";
                    foreach (var level in details.Levels)
                        entry.PuzzleDetails.Add($"Puzzle {level.PuzzleId}: {FormatCloudDuration(level.TimeMs)} · Perfect: {(level.Perfect ? "Yes" : "No")}");
                }
            }
            finally { entry.IsLoading = false; }
        }
        private static string FormatCloudDuration(long milliseconds)
        {
            var duration = TimeSpan.FromTicks(milliseconds * TimeSpan.TicksPerMillisecond);
            return $"{(long)duration.TotalMinutes}:{duration.Seconds:D2}.{duration.Milliseconds:D3}";
        }

        private static string FormatDuration(TimeSpan ts)
        {
            // Format as minutes:seconds (e.g. 2:05)
            var minutes = (int)ts.TotalMinutes;
            var seconds = ts.Seconds;
            return $"{minutes}:{seconds:D2}";
        }
    }

    public class SpeedRunEntryWrapper : INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
        public int Rank { get; set; }
        public int SolvedCount { get; set; }
        public string TotalTime { get; set; }
        public int LastPuzzle { get; set; }
        public string Timestamp { get; set; }
        // When true this run is highlighted (used by Celebration UI)
        private bool _isLatest;
        public bool IsLatest
        {
            get => _isLatest;
            set
            {
                if (_isLatest == value) return;
                _isLatest = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsLatest)));
            }
        }
        public System.Collections.Generic.List<PuzzleTimeEntry> PuzzleTimes { get; set; } = [];
    }

    public class PuzzleTimeEntry
    {
        public int Index { get; set; }
        public string Time { get; set; }
        public int PressCount { get; set; }
        public string PerfectText { get; set; }
        // When true this entry represents the header row for a run's puzzle list
        public bool IsHeader { get; set; }
    }

    public class HighScoreEntry
    {
        public int Puzzle { get; set; }
        public string Time { get; set; }
        public int PressCount { get; set; }
        public string PerfectText { get; set; }
        public string Timestamp { get; set; }
    }

    public sealed class CloudLeaderboardDisplayEntry : ObservableObject
    {
        public CloudLeaderboardDisplayEntry(PlayFabLeaderboardEntry entry, string player, string summary)
        {
            Entry = entry;
            Player = player;
            _summary = summary;
            PuzzleDetails.Add("Expand to load run details.");
        }
        public PlayFabLeaderboardEntry Entry { get; }
        public string Player { get; }
        private string _summary;
        public string Summary { get => _summary; set => SetProperty(ref _summary, value); }
        public ObservableCollection<string> PuzzleDetails { get; } = [];
        public bool DetailsLoaded { get; set; }
        public bool IsLoading { get; set; }
    }
}
