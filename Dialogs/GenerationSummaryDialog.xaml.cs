using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DEM2Tile.Dialogs
{
    public sealed class GenerationSummaryInfo
    {
        public int FileCount { get; init; }
        public string TotalSizeText { get; init; } = "0 MB";
        public string InputSummary { get; init; } = string.Empty;
        public string CrsSummary { get; init; } = string.Empty;
        public string ResolutionSummary { get; init; } = string.Empty;
        public int MinZoom { get; init; }
        public int MaxZoom { get; init; }
        public int? RecommendedMaxZoom { get; init; }
        public long? EstimatedTiles { get; init; }
        public string OutputFormat { get; init; } = string.Empty;
        public string DestinationPath { get; init; } = string.Empty;
        public bool WillOverwriteExisting { get; init; }
        public string EncodingSummary { get; init; } = string.Empty;
        public string TileImageSummary { get; init; } = string.Empty;
        public string Resampling { get; init; } = string.Empty;
        public string NoDataSummary { get; init; } = string.Empty;
        public int Workers { get; init; }
        public int LogicalCores { get; init; }
        public string? MetadataSummary { get; init; }
        public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    }

    public partial class GenerationSummaryDialog : Window
    {
        public bool Confirmed { get; private set; }

        public GenerationSummaryDialog(GenerationSummaryInfo info)
        {
            InitializeComponent();
            Populate(info);
        }

        private void Populate(GenerationSummaryInfo info)
        {
            // Dataset & Zoom
            string fileCountText = info.FileCount == 1 ? "1 file" : $"{info.FileCount} files";
            InputFilesText.Text = string.IsNullOrWhiteSpace(info.InputSummary)
                ? $"{fileCountText} • {info.TotalSizeText}"
                : $"{fileCountText} • {info.TotalSizeText} ({info.InputSummary})";

            bool hasCrs = !string.IsNullOrWhiteSpace(info.CrsSummary);
            CrsLabel.Visibility = hasCrs ? Visibility.Visible : Visibility.Collapsed;
            CrsText.Visibility = hasCrs ? Visibility.Visible : Visibility.Collapsed;
            CrsText.Text = info.CrsSummary;

            bool hasRes = !string.IsNullOrWhiteSpace(info.ResolutionSummary);
            ResolutionLabel.Visibility = hasRes ? Visibility.Visible : Visibility.Collapsed;
            ResolutionText.Visibility = hasRes ? Visibility.Visible : Visibility.Collapsed;
            ResolutionText.Text = info.ResolutionSummary;

            ZoomRangeText.Text = info.RecommendedMaxZoom.HasValue
                ? $"Z{info.MinZoom} → Z{info.MaxZoom}  (recommended max Z{info.RecommendedMaxZoom.Value})"
                : $"Z{info.MinZoom} → Z{info.MaxZoom}";

            EstimatedTilesText.Text = info.EstimatedTiles.HasValue
                ? $"~{info.EstimatedTiles.Value:N0} tiles"
                : "Unavailable";

            // Output
            OutputFormatText.Text = info.OutputFormat;
            DestinationText.Text = info.DestinationPath;

            // Encoding & Raster
            EncodingText.Text = info.EncodingSummary;
            TileImageText.Text = info.TileImageSummary;
            ResamplingText.Text = info.Resampling;
            NoDataText.Text = info.NoDataSummary;

            // Performance & Metadata
            WorkersText.Text = $"{info.Workers} / {info.LogicalCores} logical cores";

            if (!string.IsNullOrWhiteSpace(info.MetadataSummary))
            {
                MetadataLabel.Visibility = Visibility.Visible;
                MetadataText.Visibility = Visibility.Visible;
                MetadataText.Text = info.MetadataSummary;
            }

            // Warnings
            if (info.Warnings.Count > 0)
            {
                WarningsBanner.Visibility = Visibility.Visible;
                WarningsBodyText.Text = string.Join("\n", info.Warnings.Select(w => $"• {w}"));

                if (info.WillOverwriteExisting)
                {
                    WarningsTitleText.Text = "OVERWRITE & PRE-FLIGHT WARNINGS";
                    WarningsBanner.SetResourceReference(Border.BackgroundProperty, "DangerBgBrush");
                    WarningsBanner.SetResourceReference(Border.BorderBrushProperty, "DangerBorderBrush");
                    WarningsTitleText.SetResourceReference(TextBlock.ForegroundProperty, "DangerTextBrush");
                    WarningsBodyText.SetResourceReference(TextBlock.ForegroundProperty, "DangerTextBrush");
                }
            }

            if (info.WillOverwriteExisting)
            {
                StartButton.Content = "Overwrite & Start";
                StartButton.Style = (Style)FindResource("DialogDangerButton");
            }
        }

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
                DragMove();
        }

        private void StartButton_Click(object sender, RoutedEventArgs e)
        {
            Confirmed = true;
            DialogResult = true;
            Close();
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            Confirmed = false;
            DialogResult = false;
            Close();
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                CancelButton_Click(sender, e);
            }
            else if (e.Key == Key.Enter)
            {
                StartButton_Click(sender, e);
            }
        }

        public static bool Show(Window? owner, GenerationSummaryInfo info)
        {
            var dlg = new GenerationSummaryDialog(info);
            if (owner != null && owner.IsVisible)
            {
                dlg.Owner = owner;
            }
            else
            {
                dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }

            var host = owner as IModalBackdropHost;
            host?.SetModalBackdropVisible(true);
            try
            {
                dlg.ShowDialog();
                return dlg.Confirmed;
            }
            finally
            {
                host?.SetModalBackdropVisible(false);
            }
        }
    }
}
