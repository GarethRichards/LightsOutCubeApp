using LightsOutCube.Model;
using LightsOutCube.ViewModels;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LightsOutCube
{
    public partial class PuzzleSelectorWindow : Window
    {
        private static readonly Brush SelectedBorder = Freeze("#5EC7F5");

        private readonly CubeViewModel _viewModel;

        // Set when the player picks a tile; 0 means Speed Run.
        public int? SelectedPuzzleId { get; private set; }

        public PuzzleSelectorWindow(CubeViewModel viewModel)
        {
            InitializeComponent();
            _viewModel = viewModel;

            var speedRun = CreateSpeedRunItem();
            SpeedRunButton.DataContext = speedRun;
            SpeedRunButton.IsEnabled = !_viewModel.IsSpeedRunMode;
            PuzzleGrid.ItemsSource = CreatePuzzleItems();
        }

        private void OnTileClick(object sender, RoutedEventArgs e)
        {
            if (((FrameworkElement)sender).DataContext is PuzzleGridItem item)
            {
                SelectedPuzzleId = item.PuzzleId;
                DialogResult = true;
            }
        }

        private List<PuzzleGridItem> CreatePuzzleItems()
        {
            // Index the scores once rather than reading the file per puzzle.
            var bestByPuzzle = ScoreStore.LoadAll()
                .GroupBy(r => r.PuzzleId)
                .ToDictionary(g => g.Key, g => g.OrderBy(r => r.Duration).First());

            var items = new List<PuzzleGridItem>();
            foreach (int puzzleId in _viewModel.PuzzleList.Where(id => id != 0))
            {
                bool isCurrent = !_viewModel.IsSpeedRunMode && puzzleId == _viewModel.SelectedPuzzle;
                bestByPuzzle.TryGetValue(puzzleId, out var record);
                items.Add(CreatePuzzleItem(puzzleId, isCurrent, record));
            }

            return items;
        }

        private static PuzzleGridItem CreatePuzzleItem(int puzzleId, bool isCurrent, ScoreRecord record)
        {
            if (record == null)
            {
                return new PuzzleGridItem
                {
                    PuzzleId = puzzleId,
                    DisplayText = puzzleId.ToString(),
                    StatusSymbol = "·",
                    BackgroundBrush = Freeze("#40202A35"),
                    BorderBrush = isCurrent ? SelectedBorder : Freeze("#557A91"),
                    StatusBrush = Freeze("#B8C2CC")
                };
            }

            var perfect = record.IsPerfect;
            var statusColor = perfect ? "#FFD36A" : "#63D58B";
            var backgroundColor = perfect ? "#55A27A24" : "#55358F62";
            return new PuzzleGridItem
            {
                PuzzleId = puzzleId,
                DisplayText = puzzleId.ToString(),
                StatusSymbol = perfect ? "★" : "✓",
                BackgroundBrush = Freeze(backgroundColor),
                BorderBrush = isCurrent ? SelectedBorder : Freeze(statusColor),
                StatusBrush = Freeze(statusColor)
            };
        }

        private PuzzleGridItem CreateSpeedRunItem() => new()
        {
            PuzzleId = 0,
            DisplayText = _viewModel.IsSpeedRunMode ? "Speed Run (active)" : "Speed Run",
            IsEnabled = !_viewModel.IsSpeedRunMode,
            StatusSymbol = "⚡",
            BackgroundBrush = Freeze("#552A9DF4"),
            BorderBrush = _viewModel.IsSpeedRunMode ? SelectedBorder : Freeze("#557A91"),
            StatusBrush = Freeze("#9CE5FF")
        };

        private static Brush Freeze(string color)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            brush.Freeze();
            return brush;
        }
    }

    public sealed class PuzzleGridItem
    {
        public int PuzzleId { get; init; }
        public string DisplayText { get; init; } = string.Empty;
        public string StatusSymbol { get; init; } = string.Empty;
        public string AutomationName
        {
            get
            {
                if (PuzzleId == 0)
                    return DisplayText;

                var status = StatusSymbol switch
                {
                    "★" => "perfect",
                    "✓" => "solved",
                    _ => "unsolved"
                };
                return $"Puzzle {PuzzleId}, {status}";
            }
        }
        public bool IsEnabled { get; init; } = true;
        public Brush BackgroundBrush { get; init; }
        public Brush BorderBrush { get; init; }
        public Brush StatusBrush { get; init; }
    }
}
