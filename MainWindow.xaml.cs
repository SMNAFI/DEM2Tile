using DEM2Tile.Dialogs;
using DEM2Tile.Services;
using Microsoft.Win32;
using Serilog;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using OSGeo.GDAL;

namespace DEM2Tile
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window, IModalBackdropHost
    {
        private const int MaxLogLines = 1000;

        private readonly AppSettings _settings;
        private bool _isInitialized = false;
        private bool _isPythonValid = false;
        private bool _isProcessing = false;
        private volatile bool _cancelRequested = false;
        private string _pythonExePath = "python";
        private Process? _activeProcess;
        private readonly object _processLock = new();
        private Stopwatch? _tileStopwatch;
        private Stopwatch? _pythonStartStopwatch;
        private bool _firstTileLogged = false;
        private DemInspectionResult? _lastInspection;
        private int _inspectionVersion = 0;
        private readonly TerrainPreviewServer _previewServer = new();
        private TerrainPreviewConfig? _lastCompletedConfig;

        public MainWindow()
        {
            _settings = AppSettings.Load();
            ThemeManager.ApplyTheme(ThemeManager.ParseMode(_settings.Theme));

            InitializeComponent();
            WorkersSlider.Maximum = Math.Max(1, Environment.ProcessorCount);
            ApplyLoadedSettings();
            UpdateMaximizeButton();

            try
            {
                var gdalSw = Stopwatch.StartNew();
                MaxRev.Gdal.Core.GdalBase.ConfigureAll();
                Gdal.AllRegister();
                Log.Debug("GDAL initialized in {ElapsedMs} ms", gdalSw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to initialize GDAL library");
                AppDialog.ShowError(this, "GDAL Initialization Error", $"Failed to initialize GDAL library:\n{ex.Message}");
            }

            _isInitialized = true;
        }

        public void SetModalBackdropVisible(bool visible)
        {
            ModalBackdropOverlay.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ApplyLoadedSettings()
        {
            if (_settings.WindowWidth >= MinWidth) Width = _settings.WindowWidth;
            if (_settings.WindowHeight >= MinHeight) Height = _settings.WindowHeight;
            if (_settings.IsMaximized) WindowState = WindowState.Maximized;

            MinZoomSlider.Value = Math.Clamp(_settings.MinZoom, 0, 20);
            MaxZoomSlider.Value = Math.Clamp(_settings.MaxZoom, (int)MinZoomSlider.Value, 20);

            if (string.Equals(_settings.OutputFormat, "xyz", StringComparison.OrdinalIgnoreCase))
                FormatXyzRadio.IsChecked = true;
            else if (string.Equals(_settings.OutputFormat, "pmtiles", StringComparison.OrdinalIgnoreCase))
                FormatPmtilesRadio.IsChecked = true;
            else
                FormatMbtilesRadio.IsChecked = true;

            OutputFileNameTextBox.Text = string.IsNullOrWhiteSpace(_settings.OutputFileName)
                ? "output.mbtiles"
                : _settings.OutputFileName;

            if (!string.IsNullOrWhiteSpace(_settings.TargetDirectory))
                TargetDirTextBox.Text = _settings.TargetDirectory;

            switch (ThemeManager.CurrentMode)
            {
                case AppThemeMode.System: ThemeSystemRadio.IsChecked = true; break;
                case AppThemeMode.Light: ThemeLightRadio.IsChecked = true; break;
                default: ThemeDarkRadio.IsChecked = true; break;
            }

            // Phase 3 settings
            SelectComboByTag(EncodingPresetCombo, _settings.EncodingPreset);
            CustomBaseValTextBox.Text = _settings.CustomBaseVal.ToString("G", CultureInfo.InvariantCulture);
            CustomIntervalTextBox.Text = _settings.CustomInterval.ToString("G", CultureInfo.InvariantCulture);
            CustomEncodingPanel.Visibility = string.Equals(_settings.EncodingPreset, "custom", StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible : Visibility.Collapsed;

            if (string.Equals(_settings.TileFormat, "webp", StringComparison.OrdinalIgnoreCase))
                TileFormatWebpRadio.IsChecked = true;
            else
                TileFormatPngRadio.IsChecked = true;
            UpdateXyzFormatLabel();

            if (_settings.TileSize == 256)
                TileSize256Radio.IsChecked = true;
            else
                TileSize512Radio.IsChecked = true;

            SelectComboByTag(ResamplingCombo, _settings.Resampling);
            NoDataFillTextBox.Text = _settings.NoDataFill.ToString("G", CultureInfo.InvariantCulture);
            SkipEmptyTilesCheckBox.IsChecked = _settings.SkipEmptyTiles;

            int maxCores = Math.Max(1, Environment.ProcessorCount);
            WorkersSlider.Value = Math.Clamp(_settings.WorkerCount, 1, maxCores);
            UpdateWorkerBadge();

            MetaNameTextBox.Text = _settings.MetaName ?? string.Empty;
            MetaDescriptionTextBox.Text = _settings.MetaDescription ?? string.Empty;
            MetaAttributionTextBox.Text = _settings.MetaAttribution ?? string.Empty;
        }

        private static void SelectComboByTag(ComboBox combo, string? tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return;
            foreach (var item in combo.Items)
            {
                if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedItem = cbi;
                    return;
                }
            }
        }

        private static string GetSelectedComboTag(ComboBox combo, string fallback)
        {
            return (combo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? fallback;
        }

        private string GetSelectedOutputFormat()
        {
            if (FormatPmtilesRadio?.IsChecked == true) return "pmtiles";
            if (FormatXyzRadio?.IsChecked == true) return "xyz";
            return "mbtiles";
        }

        private int GetSelectedTileSize() => TileSize256Radio?.IsChecked == true ? 256 : 512;

        private string GetSelectedTileFormat() => TileFormatWebpRadio?.IsChecked == true ? "webp" : "png";

        private void UpdateXyzFormatLabel()
        {
            if (FormatXyzRadio == null) return;
            string ext = GetSelectedTileFormat();
            FormatXyzRadio.Content = $"XYZ Tileset (/z/x/y.{ext})";
        }

        private void UpdateWorkerBadge()
        {
            if (WorkerCountBadgeText == null || WorkersSlider == null) return;
            int val = (int)WorkersSlider.Value;
            WorkerCountBadgeText.Text = $"{val} / {Environment.ProcessorCount} cores";
        }

        private void SaveCurrentSettings()
        {
            if (!_isInitialized) return;

            _settings.Theme = ThemeManager.CurrentMode.ToString();
            _settings.MinZoom = (int)MinZoomSlider.Value;
            _settings.MaxZoom = (int)MaxZoomSlider.Value;
            _settings.OutputFormat = GetSelectedOutputFormat();
            _settings.OutputFileName = OutputFileNameTextBox.Text.Trim();
            _settings.TargetDirectory = TargetDirTextBox.Text.Trim();

            _settings.EncodingPreset = GetSelectedComboTag(EncodingPresetCombo, "mapbox");
            if (double.TryParse(CustomBaseValTextBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double bVal))
                _settings.CustomBaseVal = bVal;
            if (double.TryParse(CustomIntervalTextBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double iVal) && iVal > 0)
                _settings.CustomInterval = iVal;
            _settings.TileFormat = GetSelectedTileFormat();
            _settings.TileSize = GetSelectedTileSize();
            _settings.Resampling = GetSelectedComboTag(ResamplingCombo, "bilinear");
            if (double.TryParse(NoDataFillTextBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double ndVal))
                _settings.NoDataFill = ndVal;
            _settings.SkipEmptyTiles = SkipEmptyTilesCheckBox.IsChecked == true;
            _settings.WorkerCount = (int)WorkersSlider.Value;
            _settings.MetaName = MetaNameTextBox.Text.Trim();
            _settings.MetaDescription = MetaDescriptionTextBox.Text.Trim();
            _settings.MetaAttribution = MetaAttributionTextBox.Text.Trim();

            _settings.IsMaximized = WindowState == WindowState.Maximized;
            if (WindowState == WindowState.Normal)
            {
                _settings.WindowWidth = Width;
                _settings.WindowHeight = Height;
            }
            _settings.Save();
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            await VerifyEnvironmentAsync();
        }

        private void Window_Closing(object? sender, CancelEventArgs e)
        {
            SaveCurrentSettings();
            _previewServer.Dispose();

            if (_isProcessing)
            {
                _cancelRequested = true;
                KillActiveProcess();
            }
        }

        #region Title Bar & Theme Controls

        private void ThemeRadio_Click(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton rb && rb.Tag is string tag)
            {
                var mode = ThemeManager.ParseMode(tag);
                ThemeManager.ApplyTheme(mode);
                SaveCurrentSettings();
            }
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        private void MaximizeButton_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
        }

        protected override void OnStateChanged(EventArgs e)
        {
            base.OnStateChanged(e);
            UpdateMaximizeButton();
        }

        private void UpdateMaximizeButton()
        {
            bool isMaximized = WindowState == WindowState.Maximized;

            MaximizeButton.Content = isMaximized ? "❐" : "▢";
            MaximizeButton.ToolTip = isMaximized ? "Restore" : "Maximize";
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

        #endregion

        #region Drag and Drop Glow Feedback

        private int _dragEnterCount = 0;

        private static bool IsTiffFile(string path)
        {
            string ext = Path.GetExtension(path);
            return ext.Equals(".tif", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".tiff", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsTiffOrDirectory(string path)
        {
            return IsTiffFile(path) || Directory.Exists(path);
        }

        private bool IsDragAcceptable(DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return false;
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return false;
            return files.Any(IsTiffOrDirectory);
        }

        private bool IsDragAllBad(DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return true;
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return true;
            return files.All(f => !IsTiffOrDirectory(f));
        }

        private void DropZone_DragEnter(object sender, DragEventArgs e)
        {
            if (_isProcessing) return;
            _dragEnterCount++;
            if (_dragEnterCount == 1)
            {
                bool rejected = IsDragAllBad(e);
                if (rejected)
                {
                    AnimateDragOverlay(false);
                    AnimateDragRejectOverlay(true);
                }
                else
                {
                    AnimateDragRejectOverlay(false);
                    AnimateDragOverlay(true);
                }
            }
        }

        private void DropZone_DragLeave(object sender, DragEventArgs e)
        {
            if (_isProcessing) return;
            _dragEnterCount--;
            if (_dragEnterCount <= 0)
            {
                _dragEnterCount = 0;
                AnimateDragOverlay(false);
                AnimateDragRejectOverlay(false);
            }
        }

        private void AnimateDragOverlay(bool show)
        {
            var anim = new DoubleAnimation
            {
                To = show ? 1.0 : 0.0,
                Duration = TimeSpan.FromMilliseconds(140),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            DragOverlayBorder.BeginAnimation(OpacityProperty, anim);
        }

        private void AnimateDragRejectOverlay(bool show)
        {
            var anim = new DoubleAnimation
            {
                To = show ? 1.0 : 0.0,
                Duration = TimeSpan.FromMilliseconds(140),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            DragRejectOverlayBorder.BeginAnimation(OpacityProperty, anim);
        }

        #endregion

        #region Drag and Drop / Files Management

        private bool ContainsFileCaseInsensitive(string path)
        {
            return TifFilesListBox.Items
                .Cast<object>()
                .Any(item => string.Equals(item.ToString(), path, StringComparison.OrdinalIgnoreCase));
        }

        private void TifFilesListBox_DragOver(object sender, DragEventArgs e)
        {
            if (_isProcessing)
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
                return;
            }

            e.Effects = IsDragAcceptable(e) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private static (List<string> TiffFiles, int FolderCount, int RejectedCount) ExpandDroppedPaths(IEnumerable<string> paths)
        {
            var tiffs = new List<string>();
            int folders = 0;
            int rejected = 0;

            foreach (string p in paths)
            {
                if (Directory.Exists(p))
                {
                    folders++;
                    try
                    {
                        foreach (string file in Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories))
                        {
                            if (IsTiffFile(file))
                                tiffs.Add(file);
                        }
                    }
                    catch
                    {
                        // Ignore inaccessible subdirectories
                    }
                }
                else if (IsTiffFile(p))
                {
                    tiffs.Add(p);
                }
                else
                {
                    rejected++;
                }
            }

            return (tiffs, folders, rejected);
        }

        private void TifFilesListBox_Drop(object sender, DragEventArgs e)
        {
            _dragEnterCount = 0;
            AnimateDragOverlay(false);
            AnimateDragRejectOverlay(false);

            if (_isProcessing || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;

            if (e.Data.GetData(DataFormats.FileDrop) is not string[] droppedPaths) return;

            var (tiffs, folderCount, rejectedCount) = ExpandDroppedPaths(droppedPaths);
            int addedCount = 0;
            foreach (string file in tiffs)
            {
                if (!ContainsFileCaseInsensitive(file))
                {
                    TifFilesListBox.Items.Add(file);
                    addedCount++;
                }
            }

            if (folderCount > 0)
            {
                LogToConsole($"Scanned {folderCount} folder(s) and added {addedCount} GeoTIFF file(s).\n", "LogInfoBrush");
            }
            if (rejectedCount > 0)
            {
                LogToConsole($"Warning: Skipped {rejectedCount} unsupported file(s) (only .tif/.tiff files or folders are accepted).\n", "LogWarningBrush");
            }

            e.Handled = true;
            UpdateFileControls();
        }

        private void TifFilesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            RemoveButton.IsEnabled = TifFilesListBox.SelectedItems.Count > 0 && !_isProcessing;
        }

        private void AddFiles_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Filter = "GeoTIFF maps (*.tif;*.tiff)|*.tif;*.tiff|All files (*.*)|*.*",
                Multiselect = true,
                Title = "Select Input Elevation GeoTIFF Files"
            };
            if (dlg.ShowDialog() == true)
            {
                foreach (string file in dlg.FileNames)
                {
                    if (!ContainsFileCaseInsensitive(file))
                        TifFilesListBox.Items.Add(file);
                }
                UpdateFileControls();
            }
        }

        private void AddFolder_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFolderDialog
            {
                Title = "Select Folder Containing GeoTIFF Files"
            };
            if (dlg.ShowDialog() == true)
            {
                var (tiffs, _, _) = ExpandDroppedPaths(new[] { dlg.FolderName });
                int added = 0;
                foreach (string file in tiffs)
                {
                    if (!ContainsFileCaseInsensitive(file))
                    {
                        TifFilesListBox.Items.Add(file);
                        added++;
                    }
                }

                if (tiffs.Count == 0)
                {
                    AppDialog.ShowInfo(this, "No GeoTIFF Files Found", $"No .tif or .tiff files were found in:\n{dlg.FolderName}");
                }
                else
                {
                    LogToConsole($"Added {added} GeoTIFF file(s) from '{dlg.FolderName}'.\n", "LogInfoBrush");
                    UpdateFileControls();
                }
            }
        }

        private void RemoveFiles_Click(object sender, RoutedEventArgs e)
        {
            var selected = TifFilesListBox.SelectedItems.Cast<object>().ToList();
            foreach (var item in selected)
                TifFilesListBox.Items.Remove(item);
            UpdateFileControls();
        }

        private void ClearAll_Click(object sender, RoutedEventArgs e)
        {
            TifFilesListBox.Items.Clear();
            UpdateFileControls();
        }

        private void UpdateFileControls()
        {
            int count = TifFilesListBox.Items.Count;
            bool hasItems = count > 0;
            PlaceholderPanel.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
            RemoveButton.IsEnabled = hasItems && TifFilesListBox.SelectedItems.Count > 0 && !_isProcessing;

            FileCountBadgeText.Text = count == 1 ? "1 file" : $"{count} files";

            if (!hasItems)
            {
                _inspectionVersion++;
                _lastInspection = null;
                InspectorStatusText.Text = string.Empty;
                DatasetSummaryText.Text = "Add GeoTIFF elevation files to inspect CRS, resolution, and bounds.";
                DatasetSizeText.Text = "0 MB";
                InspectorMetricsGrid.Visibility = Visibility.Collapsed;
                InspectorWarningBanner.Visibility = Visibility.Collapsed;
                ZoomEstimateBar.Visibility = Visibility.Collapsed;
                return;
            }

            var files = TifFilesListBox.Items.Cast<object>().Select(x => x.ToString()!).ToList();
            DatasetSummaryText.Text = count == 1
                ? Path.GetFileName(files[0])
                : $"{count} GeoTIFF files queued for VRT mosaic";

            _ = RunDemInspectionAsync(files);
        }

        private async Task RunDemInspectionAsync(List<string> files)
        {
            int version = ++_inspectionVersion;
            int tileSize = GetSelectedTileSize();
            InspectorStatusText.Text = "Inspecting...";

            DemInspectionResult result = await Task.Run(() => DemInspector.InspectFiles(files, tileSize: tileSize));

            if (version != _inspectionVersion) return; // Stale result

            _lastInspection = result;
            InspectorStatusText.Text = string.Empty;
            DatasetSizeText.Text = FormatFileSize(result.TotalSizeBytes);

            if (result.HasValidGeoMetadata)
            {
                InspectorMetricsGrid.Visibility = Visibility.Visible;
                InspectorCrsText.Text = result.CrsSummary;
                InspectorResText.Text = result.ResolutionMeters > 0
                    ? (result.ResolutionMeters >= 1.0 ? $"{result.ResolutionMeters:F1} m/px" : $"{result.ResolutionMeters * 100.0:F1} cm/px")
                    : "Unknown";
                InspectorElevText.Text = (result.MinElevation.HasValue && result.MaxElevation.HasValue)
                    ? $"{result.MinElevation.Value:F0} m .. {result.MaxElevation.Value:F0} m"
                    : "Unavailable";
                InspectorNoDataText.Text = result.NoDataSummary;
                InspectorBoundsText.Text = $"{result.West:F4}, {result.South:F4}, {result.East:F4}, {result.North:F4}";

                RecommendedZoomText.Text = $"Recommended: Z{result.RecommendedMaxZoom}";
                ZoomEstimateBar.Visibility = Visibility.Visible;
                UpdateTileCountEstimate();
            }
            else
            {
                InspectorMetricsGrid.Visibility = Visibility.Collapsed;
                ZoomEstimateBar.Visibility = Visibility.Collapsed;
            }

            if (!string.IsNullOrWhiteSpace(result.WarningMessage))
            {
                InspectorWarningText.Text = result.WarningMessage;
                InspectorWarningBanner.Visibility = Visibility.Visible;
            }
            else
            {
                InspectorWarningBanner.Visibility = Visibility.Collapsed;
            }
        }

        private void UpdateTileCountEstimate()
        {
            if (ZoomEstimateBar == null) return;

            if (_lastInspection == null || !_lastInspection.HasValidGeoMetadata)
            {
                ZoomEstimateBar.Visibility = Visibility.Collapsed;
                return;
            }

            int minZ = (int)MinZoomSlider.Value;
            int maxZ = (int)MaxZoomSlider.Value;
            long estimated = DemInspector.EstimateTileCount(
                _lastInspection.West,
                _lastInspection.South,
                _lastInspection.East,
                _lastInspection.North,
                minZ,
                maxZ);

            bool isLarge = estimated > 50_000;
            EstimatedTilesText.Text = isLarge
                ? $"⚠ ~{estimated:N0} tiles (large)"
                : $"~{estimated:N0} tiles";

            if (isLarge)
            {
                EstimatedTilesBadge.SetResourceReference(Border.BackgroundProperty, "WarningBgBrush");
                EstimatedTilesBadge.SetResourceReference(Border.BorderBrushProperty, "WarningBorderBrush");
                EstimatedTilesText.SetResourceReference(TextBlock.ForegroundProperty, "WarningTextBrush");
            }
            else
            {
                EstimatedTilesBadge.SetResourceReference(Border.BackgroundProperty, "InfoBgBrush");
                EstimatedTilesBadge.SetResourceReference(Border.BorderBrushProperty, "InfoBorderBrush");
                EstimatedTilesText.SetResourceReference(TextBlock.ForegroundProperty, "InfoTextBrush");
            }
        }

        private void ApplyRecommendedZoom_Click(object sender, RoutedEventArgs e)
        {
            if (_lastInspection == null || !_lastInspection.HasValidGeoMetadata) return;
            int rec = Math.Clamp(_lastInspection.RecommendedMaxZoom, 0, 20);
            if (MinZoomSlider.Value > rec)
                MinZoomSlider.Value = rec;
            MaxZoomSlider.Value = rec;
            UpdateTileCountEstimate();
            LogToConsole($"Applied recommended Max Zoom: Z{rec} (based on {_lastInspection.ResolutionMeters:F1} m/px native resolution).\n", "LogInfoBrush");
        }

        private static string FormatFileSize(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return $"{kb:F1} KB";
            double mb = kb / 1024.0;
            if (mb < 1024) return $"{mb:F1} MB";
            return $"{mb / 1024.0:F2} GB";
        }

        #endregion

        #region UI Handlers & Parameters

        private void ZoomSliders_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (MinZoomSlider == null || MaxZoomSlider == null) return;
            if (MinZoomSlider.Value > MaxZoomSlider.Value)
            {
                if (sender == MinZoomSlider) MaxZoomSlider.Value = MinZoomSlider.Value;
                else MinZoomSlider.Value = MaxZoomSlider.Value;
            }
            UpdateTileCountEstimate();
        }

        private void OutputFormat_Changed(object sender, RoutedEventArgs e)
        {
            if (MbtilesFileNamePanel == null || FormatMbtilesRadio == null) return;
            string fmt = GetSelectedOutputFormat();
            bool isArchive = fmt == "mbtiles" || fmt == "pmtiles";
            MbtilesFileNamePanel.Visibility = isArchive ? Visibility.Visible : Visibility.Collapsed;

            if (isArchive && OutputFileNameTextBox != null)
            {
                string current = OutputFileNameTextBox.Text.Trim();
                if (fmt == "pmtiles" && current.EndsWith(".mbtiles", StringComparison.OrdinalIgnoreCase))
                    OutputFileNameTextBox.Text = current[..^".mbtiles".Length] + ".pmtiles";
                else if (fmt == "mbtiles" && current.EndsWith(".pmtiles", StringComparison.OrdinalIgnoreCase))
                    OutputFileNameTextBox.Text = current[..^".pmtiles".Length] + ".mbtiles";
            }
        }

        private void EncodingPresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CustomEncodingPanel == null || EncodingPresetCombo == null) return;
            string preset = GetSelectedComboTag(EncodingPresetCombo, "mapbox");
            CustomEncodingPanel.Visibility = string.Equals(preset, "custom", StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void TileFormat_Changed(object sender, RoutedEventArgs e)
        {
            UpdateXyzFormatLabel();
        }

        private void TileSize_Changed(object sender, RoutedEventArgs e)
        {
            if (!_isInitialized || _lastInspection == null || !_lastInspection.HasValidGeoMetadata) return;
            if (_lastInspection.ResolutionMeters > 0)
            {
                double centerLat = (_lastInspection.South + _lastInspection.North) / 2.0;
                int rec = DemInspector.ComputeRecommendedMaxZoom(_lastInspection.ResolutionMeters, centerLat, GetSelectedTileSize());
                RecommendedZoomText.Text = $"Recommended: Z{rec}";
            }
        }

        private void WorkersSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            UpdateWorkerBadge();
        }

        private void BrowseTarget_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog { Title = "Select Output Destination Folder" };
            if (dialog.ShowDialog() == true)
            {
                TargetDirTextBox.Text = dialog.FolderName;
                SaveCurrentSettings();
            }
        }

        #endregion

        #region Actions & Alert Links

        private void DownloadPython_Click(object sender, RoutedEventArgs e) => OpenUrl("https://www.python.org/downloads/");

        private void CopyLogs_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var range = new TextRange(LogConsoleTextBox.Document.ContentStart, LogConsoleTextBox.Document.ContentEnd);
                Clipboard.SetText(range.Text);
                AppDialog.ShowInfo(this, "Copied", "Console output copied to clipboard.");
            }
            catch (Exception ex)
            {
                AppDialog.ShowError(this, "Copy Error", $"Failed to copy logs:\n{ex.Message}");
            }
        }

        private void ClearLogs_Click(object sender, RoutedEventArgs e)
        {
            LogConsoleTextBox.Document.Blocks.Clear();
        }

        private void OpenUrl(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                AppDialog.ShowError(this, "Link Error", $"Could not open web link:\n{ex.Message}");
            }
        }

        #endregion

        #region Environment Validation

        private void SetEnvStatus(string text, string bgKey, string borderKey, string textKey)
        {
            EnvStatusText.Text = text;
            EnvStatusBadge.SetResourceReference(Border.BackgroundProperty, bgKey);
            EnvStatusBadge.SetResourceReference(Border.BorderBrushProperty, borderKey);
            EnvStatusText.SetResourceReference(TextBlock.ForegroundProperty, textKey);
            EnvStatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, textKey);
        }

        private static string GetVenvDirectory()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DEM2Tile",
                ".venv");
        }

        private async Task VerifyEnvironmentAsync()
        {
            _isPythonValid = false;
            GenerateButton.IsEnabled = false;
            SetEnvStatus("Checking Python...", "InfoBgBrush", "InfoBorderBrush", "InfoTextBrush");
            PythonAlertPanel.Visibility = Visibility.Collapsed;

            string venvDir = GetVenvDirectory();
            string venvPython = Path.Combine(venvDir, "Scripts", "python.exe");

            if (File.Exists(venvPython) && await CheckPythonPackagesAsync(venvPython))
            {
                _pythonExePath = venvPython;
                _isPythonValid = true;
                SetEnvStatus("Environment Ready", "SuccessBgBrush", "SuccessBorderBrush", "SuccessTextBrush");
                GenerateButton.IsEnabled = true;
                return;
            }

            var (sysPythonCmd, sysPythonPrefixArgs) = await FindSystemPythonAsync();
            if (sysPythonCmd == null)
            {
                PythonAlertPanel.Visibility = Visibility.Visible;
                SetEnvStatus("Python Missing", "DangerBgBrush", "DangerBorderBrush", "DangerTextBrush");
                GenerateButton.IsEnabled = false;
                return;
            }

            if (!File.Exists(venvPython))
            {
                SetEnvStatus("Creating venv...", "InfoBgBrush", "InfoBorderBrush", "InfoTextBrush");
                LogToConsole($"Creating isolated Python environment at '{venvDir}'...\n", "LogInfoBrush");

                var venvArgs = new List<string>(sysPythonPrefixArgs) { "-m", "venv", venvDir };
                var (exitCode, _, stderr) = await RunProcessCaptureAsync(sysPythonCmd, venvArgs);
                if (exitCode != 0 || !File.Exists(venvPython))
                {
                    LogToConsole($"ERROR: Failed to create Python virtual environment: {stderr}\n", "LogErrorBrush");
                    SetEnvStatus("Venv Error", "DangerBgBrush", "DangerBorderBrush", "DangerTextBrush");
                    GenerateButton.IsEnabled = false;
                    return;
                }
            }

            SetEnvStatus("Verifying packages...", "InfoBgBrush", "InfoBorderBrush", "InfoTextBrush");
            bool packagesInstalled = await CheckPythonPackagesAsync(venvPython);
            if (!packagesInstalled)
            {
                SetEnvStatus("Installing dependencies...", "WarningBgBrush", "WarningBorderBrush", "WarningTextBrush");
                LogToConsole("Installing Python spatial dependencies into local environment...\n", "LogWarningBrush");

                bool installSuccess = await RunVenvPackageInstallAsync(venvPython);
                if (installSuccess)
                {
                    packagesInstalled = await CheckPythonPackagesAsync(venvPython);
                }

                if (packagesInstalled)
                {
                    LogToConsole("Python dependencies successfully installed!\n", "LogSuccessBrush");
                }
                else
                {
                    LogToConsole("ERROR: Failed to install Python packages automatically. Check network connection or Python version compatibility.\n", "LogErrorBrush");
                    SetEnvStatus("Package Error", "DangerBgBrush", "DangerBorderBrush", "DangerTextBrush");
                    GenerateButton.IsEnabled = false;
                    AppDialog.ShowWarning(this, "Dependency Error", "Could not install Python dependencies into the local environment. Check the console log for details.");
                    return;
                }
            }

            _pythonExePath = venvPython;
            _isPythonValid = true;
            SetEnvStatus("Environment Ready", "SuccessBgBrush", "SuccessBorderBrush", "SuccessTextBrush");
            GenerateButton.IsEnabled = true;
        }

        private static async Task<(string? Command, string[] PrefixArgs)> FindSystemPythonAsync()
        {
            var candidates = new (string Cmd, string[] Prefix)[]
            {
                ("python", Array.Empty<string>()),
                ("py", new[] { "-3" })
            };

            foreach (var (cmd, prefix) in candidates)
            {
                var args = new List<string>(prefix) { "--version" };
                var (exitCode, stdout, stderr) = await RunProcessCaptureAsync(cmd, args);
                string combined = (stdout + " " + stderr).Trim();
                if (exitCode == 0 && combined.Contains("Python 3.", StringComparison.OrdinalIgnoreCase))
                {
                    return (cmd, prefix);
                }
            }

            return (null, Array.Empty<string>());
        }

        private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessCaptureAsync(string fileName, IEnumerable<string> arguments)
        {
            try
            {
                using var process = new Process();
                process.StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                foreach (var arg in arguments)
                    process.StartInfo.ArgumentList.Add(arg);

                process.Start();
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();
                await Task.WhenAll(stdoutTask, stderrTask, process.WaitForExitAsync());

                return (process.ExitCode, stdoutTask.Result, stderrTask.Result);
            }
            catch (Exception ex)
            {
                return (-1, string.Empty, ex.Message);
            }
        }

        private static async Task<bool> CheckPythonPackagesAsync(string pythonExe)
        {
            var (exitCode, _, _) = await RunProcessCaptureAsync(
                pythonExe,
                new[] { "-c", "import rasterio, rio_rgbify.mbtiler, mercantile, riomucho, PIL, numpy, pmtiles" });
            return exitCode == 0;
        }

        private async Task<bool> RunVenvPackageInstallAsync(string venvPython)
        {
            try
            {
                string reqPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "requirements.txt");

                using var process = new Process();
                process.StartInfo = new ProcessStartInfo
                {
                    FileName = venvPython,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                process.StartInfo.ArgumentList.Add("-m");
                process.StartInfo.ArgumentList.Add("pip");
                process.StartInfo.ArgumentList.Add("install");
                if (File.Exists(reqPath))
                {
                    process.StartInfo.ArgumentList.Add("-r");
                    process.StartInfo.ArgumentList.Add(reqPath);
                }
                else
                {
                    process.StartInfo.ArgumentList.Add("rasterio");
                    process.StartInfo.ArgumentList.Add("rio-rgbify");
                    process.StartInfo.ArgumentList.Add("mercantile");
                    process.StartInfo.ArgumentList.Add("rio-mucho");
                    process.StartInfo.ArgumentList.Add("Pillow");
                    process.StartInfo.ArgumentList.Add("numpy");
                    process.StartInfo.ArgumentList.Add("pmtiles");
                }

                process.Start();
                await Task.WhenAll(
                    PipeStreamToConsoleAsync(process.StandardOutput),
                    PipeStreamToConsoleAsync(process.StandardError),
                    process.WaitForExitAsync());

                return process.ExitCode == 0;
            }
            catch (Exception ex)
            {
                LogToConsole($"Exception during package installer run: {ex.Message}\n", "LogErrorBrush");
                return false;
            }
        }

        #endregion

        #region Asynchronous Engine Execution

        private void OpenOutputFolder_Click(object sender, RoutedEventArgs e)
        {
            if (_lastCompletedConfig == null) return;
            try
            {
                string path = _lastCompletedConfig.OutputPath;
                if (File.Exists(path))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
                }
                else if (Directory.Exists(path))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                AppDialog.ShowError(this, "Explorer Error", $"Could not open output folder:\n{ex.Message}");
            }
        }

        private void Preview3D_Click(object sender, RoutedEventArgs e)
        {
            if (_lastCompletedConfig == null) return;
            try
            {
                string url = _previewServer.Start(_lastCompletedConfig);
                LogToConsole($"3D Terrain Preview server started at {url}\n", "LogInfoBrush");
                OpenUrl(url);
            }
            catch (Exception ex)
            {
                AppDialog.ShowError(this, "Preview Error", $"Could not start 3D terrain preview:\n{ex.Message}");
            }
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_isProcessing) return;
            _cancelRequested = true;
            CancelButton.IsEnabled = false;
            ProgressBarStatusText.Text = "Cancelling...";
            LogToConsole("Cancellation requested by user. Terminating worker processes...\n", "LogWarningBrush");
            KillActiveProcess();
        }

        private static void DeleteDirectoryWithRetry(string path, int maxAttempts = 5, int delayMs = 200)
        {
            if (!Directory.Exists(path)) return;
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                try
                {
                    if (!Directory.Exists(path)) return;
                    Directory.Delete(path, true);
                    return;
                }
                catch
                {
                    if (attempt < maxAttempts - 1)
                        Thread.Sleep(delayMs);
                }
            }
        }

        private void KillActiveProcess()
        {
            lock (_processLock)
            {
                if (_activeProcess != null)
                {
                    try
                    {
                        if (!_activeProcess.HasExited)
                            _activeProcess.Kill(entireProcessTree: true);
                    }
                    catch
                    {
                        // Ignore race condition if process already exited
                    }
                }
            }
        }

        private async void GenerateButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isProcessing) return;

            if (TifFilesListBox.Items.Count == 0)
            {
                AppDialog.ShowWarning(this, "No Input Files", "Please add at least one input GeoTIFF file (.tif / .tiff).");
                return;
            }
            if (string.IsNullOrWhiteSpace(TargetDirTextBox.Text))
            {
                AppDialog.ShowWarning(this, "No Output Folder Chosen", "Please select a target output directory.");
                return;
            }

            string targetDir = TargetDirTextBox.Text.Trim();
            try
            {
                Directory.CreateDirectory(targetDir);
            }
            catch (Exception ex)
            {
                AppDialog.ShowError(this, "Output Directory Error", $"Invalid or inaccessible target directory:\n{ex.Message}");
                return;
            }

            string outputFormat = GetSelectedOutputFormat();
            bool isArchive = outputFormat == "mbtiles" || outputFormat == "pmtiles";
            string destination;
            bool willOverwrite = false;
            if (isArchive)
            {
                string ext = outputFormat == "pmtiles" ? ".pmtiles" : ".mbtiles";
                string fileName = OutputFileNameTextBox.Text.Trim();
                if (string.IsNullOrWhiteSpace(fileName))
                    fileName = "output" + ext;
                if (!fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                    fileName += ext;

                if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                {
                    AppDialog.ShowWarning(this, "Invalid Filename", $"The {outputFormat.ToUpperInvariant()} filename contains invalid characters.");
                    return;
                }
                destination = Path.Combine(targetDir, fileName);
                willOverwrite = File.Exists(destination);
            }
            else
            {
                destination = targetDir;
            }

            string encodingPreset = GetSelectedComboTag(EncodingPresetCombo, "mapbox");
            double baseVal = -10000.0;
            double interval = 0.1;
            if (string.Equals(encodingPreset, "custom", StringComparison.OrdinalIgnoreCase))
            {
                if (!double.TryParse(CustomBaseValTextBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out baseVal) || !double.IsFinite(baseVal))
                {
                    AppDialog.ShowWarning(this, "Invalid Base Value", "Please enter a valid numeric Base Value for custom encoding.");
                    return;
                }
                if (!double.TryParse(CustomIntervalTextBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out interval) || !double.IsFinite(interval) || interval <= 0)
                {
                    AppDialog.ShowWarning(this, "Invalid Interval", "Please enter a positive numeric Interval (> 0) for custom encoding.");
                    return;
                }
            }

            if (!double.TryParse(NoDataFillTextBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double noDataFill) || !double.IsFinite(noDataFill))
            {
                AppDialog.ShowWarning(this, "Invalid NoData Fill", "Please enter a valid numeric NoData Fill value (in meters).");
                return;
            }

            string tileFormat = GetSelectedTileFormat();
            int tileSize = GetSelectedTileSize();
            string resampling = GetSelectedComboTag(ResamplingCombo, "bilinear");
            bool skipEmpty = SkipEmptyTilesCheckBox.IsChecked == true;
            int workers = Math.Max(1, (int)WorkersSlider.Value);
            string metaName = MetaNameTextBox.Text.Trim();
            string metaDescription = MetaDescriptionTextBox.Text.Trim();
            string metaAttribution = MetaAttributionTextBox.Text.Trim();

            string scriptPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "script.py");
            if (!File.Exists(scriptPath))
            {
                AppDialog.ShowError(this, "Missing Script", $"Processing script not found at:\n{scriptPath}");
                return;
            }

            int minZoom = (int)MinZoomSlider.Value;
            int maxZoom = (int)MaxZoomSlider.Value;

            // Build pre-flight configuration review summary
            int inputCount = TifFilesListBox.Items.Count;
            long totalSizeBytes = _lastInspection?.TotalSizeBytes ?? 0;
            if (totalSizeBytes == 0)
            {
                foreach (var item in TifFilesListBox.Items)
                {
                    string? p = item.ToString();
                    if (!string.IsNullOrEmpty(p) && File.Exists(p))
                    {
                        try { totalSizeBytes += new FileInfo(p).Length; } catch { }
                    }
                }
            }

            string inputSummary = inputCount == 1
                ? Path.GetFileName(TifFilesListBox.Items[0].ToString() ?? string.Empty)
                : "VRT mosaic";

            bool hasMeta = _lastInspection?.HasValidGeoMetadata == true;
            long? estimatedTiles = hasMeta
                ? DemInspector.EstimateTileCount(
                    _lastInspection!.West,
                    _lastInspection.South,
                    _lastInspection.East,
                    _lastInspection.North,
                    minZoom,
                    maxZoom)
                : null;

            string crsSummary = hasMeta ? _lastInspection!.CrsSummary : string.Empty;
            string resolutionSummary = hasMeta && _lastInspection!.ResolutionMeters > 0
                ? (_lastInspection.ResolutionMeters >= 1.0
                    ? $"{_lastInspection.ResolutionMeters:F1} m/px"
                    : $"{_lastInspection.ResolutionMeters * 100.0:F1} cm/px")
                : string.Empty;

            string formatDisplay = outputFormat switch
            {
                "pmtiles" => "PMTiles (.pmtiles)",
                "xyz" => $"XYZ Tileset (/z/x/y.{tileFormat})",
                _ => "MBTiles (.mbtiles)"
            };

            string encodingDisplay = encodingPreset.ToLowerInvariant() switch
            {
                "terrarium" => "Terrarium (AWS / Mapzen)",
                "custom" => $"Custom (base={baseVal.ToString("G", CultureInfo.InvariantCulture)}, interval={interval.ToString("G", CultureInfo.InvariantCulture)})",
                _ => "Mapbox Terrain-RGB (-10000, 0.1)"
            };

            string tileImageDisplay = $"{(tileFormat == "webp" ? "WebP (Lossless)" : "PNG (Lossless)")} • {tileSize} × {tileSize} px";
            string noDataDisplay = $"Fill {noDataFill.ToString("G", CultureInfo.InvariantCulture)} m • Skip empty tiles: {(skipEmpty ? "On" : "Off")}";

            string? metadataSummary = null;
            if (isArchive)
            {
                var metaParts = new List<string>();
                if (!string.IsNullOrEmpty(metaName)) metaParts.Add($"Name: {metaName}");
                if (!string.IsNullOrEmpty(metaDescription)) metaParts.Add($"Desc: {metaDescription}");
                if (!string.IsNullOrEmpty(metaAttribution)) metaParts.Add($"Attr: {metaAttribution}");
                metadataSummary = metaParts.Count > 0 ? string.Join(" • ", metaParts) : "Default";
            }

            var preflightWarnings = new List<string>();
            if (willOverwrite)
                preflightWarnings.Add($"Existing file will be overwritten: {Path.GetFileName(destination)}");
            if (estimatedTiles.HasValue && estimatedTiles.Value > 50_000)
                preflightWarnings.Add($"High tile count (~{estimatedTiles.Value:N0} tiles) — generation may take significant time and disk space.");
            if (hasMeta && maxZoom > _lastInspection!.RecommendedMaxZoom + 1)
                preflightWarnings.Add($"Max Zoom (Z{maxZoom}) exceeds native DEM resolution (recommended Z{_lastInspection.RecommendedMaxZoom}).");
            if (!string.IsNullOrWhiteSpace(_lastInspection?.WarningMessage))
                preflightWarnings.Add(_lastInspection.WarningMessage);

            var summary = new GenerationSummaryInfo
            {
                FileCount = inputCount,
                TotalSizeText = FormatFileSize(totalSizeBytes),
                InputSummary = inputSummary,
                CrsSummary = crsSummary,
                ResolutionSummary = resolutionSummary,
                MinZoom = minZoom,
                MaxZoom = maxZoom,
                RecommendedMaxZoom = hasMeta ? _lastInspection!.RecommendedMaxZoom : null,
                EstimatedTiles = estimatedTiles,
                OutputFormat = formatDisplay,
                DestinationPath = destination,
                WillOverwriteExisting = willOverwrite,
                EncodingSummary = encodingDisplay,
                TileImageSummary = tileImageDisplay,
                Resampling = resampling,
                NoDataSummary = noDataDisplay,
                Workers = workers,
                LogicalCores = Environment.ProcessorCount,
                MetadataSummary = metadataSummary,
                Warnings = preflightWarnings
            };

            if (!GenerationSummaryDialog.Show(this, summary))
                return;

            SaveCurrentSettings();
            if (_lastCompletedConfig != null &&
                string.Equals(_lastCompletedConfig.OutputPath, destination, StringComparison.OrdinalIgnoreCase))
            {
                _previewServer.Stop();
            }
            _cancelRequested = false;
            SetControlsEnabled(false);
            LogConsoleTextBox.Document.Blocks.Clear();

            GenerationProgressBar.Value = 0;
            GenerationProgressBar.Maximum = 100;
            ProgressPercentageText.Visibility = Visibility.Collapsed;
            ProgressBarStatusText.Text = "Starting execution pipeline...";

            var stopwatch = Stopwatch.StartNew();
            _tileStopwatch = null;
            _pythonStartStopwatch = null;
            _firstTileLogged = false;

            Log.Information(
                "Pipeline started: Files={FileCount}, Zoom=Z{MinZoom}..Z{MaxZoom}, Format={Format}, Encoding={Encoding}, Tile={TileSize}px {TileFormat}, Resampling={Resampling}, Workers={Workers}, SkipEmpty={SkipEmpty}, Output={Output}",
                inputCount, minZoom, maxZoom, outputFormat, encodingPreset, tileSize, tileFormat, resampling, workers, skipEmpty, destination);

            LogToConsole($"--- DEM2Tile Elevation Pipeline Launched: {DateTime.Now} ---\n", "LogMutedBrush");
            LogToConsole("Initializing geospatial processing tools...\n", "LogInfoBrush");

            OpenOutputButton.Visibility = Visibility.Collapsed;
            Preview3DButton.Visibility = Visibility.Collapsed;
            _lastCompletedConfig = null;

            string tempWorkspace = Path.Combine(targetDir, $"temp_workspace_cs_{Guid.NewGuid():N}");
            string tempVrt = Path.Combine(tempWorkspace, "temp_dataset.vrt");
            string warpedVrt = Path.Combine(tempWorkspace, "temp_warped.vrt");

            var rawFiles = TifFilesListBox.Items.Cast<object>().Select(f => f.ToString()!).ToArray();

            bool pipelineSuccess = false;
            await Task.Run(async () =>
            {
                try
                {
                    Directory.CreateDirectory(tempWorkspace);

                    if (_cancelRequested) return;

                    var gdalPreprocessSw = Stopwatch.StartNew();
                    string warpSourcePath = warpedVrt;
                    if (rawFiles.Length > 1)
                    {
                        if (HaveMatchingCrs(rawFiles))
                        {
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                ProgressBarStatusText.Text = "Building virtual VRT mosaic...";
                                LogToConsole("Compiling virtual raster dataset (VRT)...\n", "LogInfoBrush");
                            });
                            BuildVrt(tempVrt, rawFiles);
                            warpSourcePath = tempVrt;
                            _ = Dispatcher.BeginInvoke(() => LogToConsole("Virtual raster dataset compiled successfully.\n", "LogSuccessBrush"));

                            if (_cancelRequested) return;

                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                ProgressBarStatusText.Text = "Reprojecting raster to Web Mercator...";
                                LogToConsole($"Reprojecting virtual raster to Web Mercator (EPSG:3857, resampling={resampling})...\n", "LogInfoBrush");
                            });
                            WarpToWebMercator(tempVrt, warpedVrt, resampling);
                            _ = Dispatcher.BeginInvoke(() => LogToConsole("Virtual raster reprojected successfully.\n", "LogSuccessBrush"));
                        }
                        else
                        {
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                ProgressBarStatusText.Text = "Reprojecting mixed-CRS rasters...";
                                LogToConsole("Mixed coordinate systems detected across input files. Reprojecting each file to EPSG:3857 before mosaicking...\n", "LogWarningBrush");
                            });
                            var warpedParts = new string[rawFiles.Length];
                            for (int i = 0; i < rawFiles.Length; i++)
                            {
                                if (_cancelRequested) return;
                                string partVrt = Path.Combine(tempWorkspace, $"part_warped_{i}.vrt");
                                WarpToWebMercator(rawFiles[i], partVrt, resampling);
                                warpedParts[i] = partVrt;
                            }
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                ProgressBarStatusText.Text = "Building virtual VRT mosaic...";
                                LogToConsole("Compiling virtual raster mosaic in EPSG:3857...\n", "LogInfoBrush");
                            });
                            BuildVrt(warpedVrt, warpedParts);
                            warpSourcePath = warpedVrt;
                            _ = Dispatcher.BeginInvoke(() => LogToConsole("Mixed-CRS mosaic compiled successfully.\n", "LogSuccessBrush"));
                        }
                    }
                    else
                    {
                        warpSourcePath = rawFiles[0];
                        _ = Dispatcher.BeginInvoke(() =>
                        {
                            ProgressBarStatusText.Text = "Reprojecting raster to Web Mercator...";
                            LogToConsole($"Reprojecting single TIFF to Web Mercator (EPSG:3857, resampling={resampling})...\n", "LogInfoBrush");
                        });
                        WarpToWebMercator(rawFiles[0], warpedVrt, resampling);
                        _ = Dispatcher.BeginInvoke(() => LogToConsole("TIFF reprojected successfully.\n", "LogSuccessBrush"));
                    }
                    Log.Debug("GDAL VRT/Warp preprocessing finished in {ElapsedMs} ms", gdalPreprocessSw.ElapsedMilliseconds);

                    if (_cancelRequested) return;

                    string tilerInputPath = PrepareTiledPyramidIfNeeded(warpSourcePath, warpedVrt, tempWorkspace, resampling, maxZoom, tileSize);

                    if (_cancelRequested) return;

                    using var process = new Process();
                    process.StartInfo = new ProcessStartInfo
                    {
                        FileName = _pythonExePath,
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    process.StartInfo.ArgumentList.Add(scriptPath);
                    process.StartInfo.ArgumentList.Add("--min-zoom");
                    process.StartInfo.ArgumentList.Add(minZoom.ToString(CultureInfo.InvariantCulture));
                    process.StartInfo.ArgumentList.Add("--max-zoom");
                    process.StartInfo.ArgumentList.Add(maxZoom.ToString(CultureInfo.InvariantCulture));
                    process.StartInfo.ArgumentList.Add("--format");
                    process.StartInfo.ArgumentList.Add(outputFormat);
                    process.StartInfo.ArgumentList.Add("--workers");
                    process.StartInfo.ArgumentList.Add(workers.ToString(CultureInfo.InvariantCulture));
                    process.StartInfo.ArgumentList.Add("--encoding");
                    process.StartInfo.ArgumentList.Add(encodingPreset);
                    if (string.Equals(encodingPreset, "custom", StringComparison.OrdinalIgnoreCase))
                    {
                        process.StartInfo.ArgumentList.Add("--base-val");
                        process.StartInfo.ArgumentList.Add(baseVal.ToString("G17", CultureInfo.InvariantCulture));
                        process.StartInfo.ArgumentList.Add("--interval");
                        process.StartInfo.ArgumentList.Add(interval.ToString("G17", CultureInfo.InvariantCulture));
                    }
                    process.StartInfo.ArgumentList.Add("--tile-format");
                    process.StartInfo.ArgumentList.Add(tileFormat);
                    process.StartInfo.ArgumentList.Add("--tile-size");
                    process.StartInfo.ArgumentList.Add(tileSize.ToString(CultureInfo.InvariantCulture));
                    process.StartInfo.ArgumentList.Add("--resampling");
                    process.StartInfo.ArgumentList.Add(resampling);
                    process.StartInfo.ArgumentList.Add("--nodata-fill");
                    process.StartInfo.ArgumentList.Add(noDataFill.ToString("G17", CultureInfo.InvariantCulture));
                    if (skipEmpty)
                    {
                        process.StartInfo.ArgumentList.Add("--skip-empty");
                    }
                    if (!string.IsNullOrEmpty(metaName))
                    {
                        process.StartInfo.ArgumentList.Add("--meta-name");
                        process.StartInfo.ArgumentList.Add(metaName);
                    }
                    if (!string.IsNullOrEmpty(metaDescription))
                    {
                        process.StartInfo.ArgumentList.Add("--meta-description");
                        process.StartInfo.ArgumentList.Add(metaDescription);
                    }
                    if (!string.IsNullOrEmpty(metaAttribution))
                    {
                        process.StartInfo.ArgumentList.Add("--meta-attribution");
                        process.StartInfo.ArgumentList.Add(metaAttribution);
                    }
                    process.StartInfo.ArgumentList.Add("--temp-dir");
                    process.StartInfo.ArgumentList.Add(tempWorkspace);
                    process.StartInfo.ArgumentList.Add("--output");
                    process.StartInfo.ArgumentList.Add(destination);
                    process.StartInfo.ArgumentList.Add(tilerInputPath);

                    lock (_processLock)
                    {
                        _activeProcess = process;
                    }

                    try
                    {
                        _pythonStartStopwatch = Stopwatch.StartNew();
                        process.Start();
                        Log.Debug("Spawned Python process (PID={Pid})", process.Id);
                        await Task.WhenAll(
                            ReadPipelineStdoutAsync(process.StandardOutput),
                            ReadPipelineStderrAsync(process.StandardError),
                            process.WaitForExitAsync());
                        pipelineSuccess = !_cancelRequested && process.ExitCode == 0;
                        Log.Debug("Python process exited with ExitCode={ExitCode} after {ElapsedMs} ms", process.ExitCode, _pythonStartStopwatch.ElapsedMilliseconds);
                    }
                    finally
                    {
                        lock (_processLock)
                        {
                            _activeProcess = null;
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (!_cancelRequested)
                    {
                        Log.Error(ex, "Unhandled exception during tile generation pipeline");
                        _ = Dispatcher.BeginInvoke(() =>
                            LogToConsole($"EXCEPTION: Failed in execution pipeline: {ex.Message}\n", "LogErrorBrush"));
                    }
                }
                finally
                {
                    string dirToClean = tempWorkspace;
                    _ = Task.Run(() =>
                    {
                        var cleanupSw = Stopwatch.StartNew();
                        DeleteDirectoryWithRetry(dirToClean, maxAttempts: 10, delayMs: 500);
                        Log.Debug("Temp workspace cleanup finished in {ElapsedMs} ms", cleanupSw.ElapsedMilliseconds);
                    });
                }
            });

            stopwatch.Stop();
            SetControlsEnabled(true);

            if (_cancelRequested)
            {
                Log.Warning("Pipeline cancelled by user after {ElapsedSec:F2}s", stopwatch.Elapsed.TotalSeconds);
                ProgressBarStatusText.Text = "Cancelled.";
                LogToConsole($"--- Pipeline cancelled after {stopwatch.Elapsed.TotalSeconds:F2} seconds ---\n", "LogWarningBrush");
            }
            else if (pipelineSuccess)
            {
                Log.Information("Pipeline completed successfully in {ElapsedSec:F2}s (Output={Output})", stopwatch.Elapsed.TotalSeconds, destination);
                GenerationProgressBar.Value = GenerationProgressBar.Maximum;
                ProgressPercentageText.Text = "100%";
                ProgressBarStatusText.Text = "Process finished successfully!";
                LogToConsole($"Total time elapsed: {stopwatch.Elapsed.TotalSeconds:F2} seconds\n", "LogMutedBrush");
                LogToConsole("--- Elevation Data Successfully Converted to RGB Terrain Tiles! ---\n", "LogSuccessBrush");

                _lastCompletedConfig = new TerrainPreviewConfig
                {
                    OutputFormat = outputFormat,
                    OutputPath = destination,
                    TileFormat = tileFormat,
                    Encoding = encodingPreset,
                    TileSize = tileSize,
                    MinZoom = minZoom,
                    MaxZoom = maxZoom,
                    West = _lastInspection?.HasValidGeoMetadata == true ? _lastInspection.West : -180,
                    South = _lastInspection?.HasValidGeoMetadata == true ? _lastInspection.South : -85,
                    East = _lastInspection?.HasValidGeoMetadata == true ? _lastInspection.East : 180,
                    North = _lastInspection?.HasValidGeoMetadata == true ? _lastInspection.North : 85
                };
                OpenOutputButton.Visibility = Visibility.Visible;
                Preview3DButton.Visibility = Visibility.Visible;

                AppDialog.ShowSuccess(
                    this,
                    "Generation Complete",
                    $"Elevation data successfully converted to Terrain-RGB tiles.\n\nOutput: {destination}\nElapsed: {stopwatch.Elapsed.TotalSeconds:F2}s\n\nUse 'Open Folder' or 'Preview 3D' in the bottom bar to inspect the result.");
            }
            else
            {
                Log.Error("Pipeline failed after {ElapsedSec:F2}s (Output={Output})", stopwatch.Elapsed.TotalSeconds, destination);
                ProgressBarStatusText.Text = "Execution failed.";
                LogToConsole($"Total time elapsed before failure: {stopwatch.Elapsed.TotalSeconds:F2} seconds\n", "LogMutedBrush");
                LogToConsole("--- Failed to Convert Elevation Data to RGB Terrain Tiles. Check logs for details. ---\n", "LogErrorBrush");
                AppDialog.ShowError(this, "Execution Failed", "Failed to convert elevation data to Terrain-RGB tiles. Check the console output for details.");
            }
        }

        private async Task ReadPipelineStdoutAsync(StreamReader reader)
        {
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                if (_cancelRequested) continue;
                string l = line;
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (_cancelRequested) return;
                    if (l.StartsWith("TILE_PROCESSED:", StringComparison.Ordinal))
                    {
                        ParsePipelineOutput(l);
                        return;
                    }

                    string colorKey = ClassifyLogLineKey(l);
                    LogToConsole(l + "\n", colorKey);
                    ParsePipelineOutput(l);
                });
            }
        }

        private async Task ReadPipelineStderrAsync(StreamReader reader)
        {
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                if (_cancelRequested) continue;
                string l = line;
                Log.Error("Python stderr: {Line}", l);
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (_cancelRequested) return;
                    LogToConsole($"[ERROR] {l}\n", "LogErrorBrush");
                });
            }
        }

        private static string ClassifyLogLineKey(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return "LogDefaultBrush";

            string lower = line.ToLowerInvariant();

            if (lower.Contains("error") || lower.Contains("exception") || lower.Contains("failed") || lower.Contains("traceback"))
                return "LogErrorBrush";

            if (lower.Contains("warn") || lower.Contains("deprecated") || lower.Contains("missing"))
                return "LogWarningBrush";

            if (lower.StartsWith("tile_processed:") || lower.StartsWith("total_tiles:"))
                return "LogMutedBrush";

            if (lower.Contains("success") || lower.Contains("completed") || lower.Contains("done") || lower.Contains("finished"))
                return "LogSuccessBrush";

            if (lower.StartsWith("---") || lower.StartsWith("compiling") || lower.StartsWith("extracting") || lower.StartsWith("starting") || lower.StartsWith("orchestrat") || lower.StartsWith("reprojecting") || lower.StartsWith("virtual raster"))
                return "LogInfoBrush";

            return "LogDefaultBrush";
        }

        private void ParsePipelineOutput(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;

            if (line.StartsWith("TOTAL_TILES:", StringComparison.Ordinal))
            {
                var match = Regex.Match(line, @"TOTAL_TILES:\s*(\d+)");
                if (match.Success && int.TryParse(match.Groups[1].Value, out int total))
                {
                    Log.Debug("Python reported TOTAL_TILES={TotalTiles} ({StartupMs} ms after spawn)", total, _pythonStartStopwatch?.ElapsedMilliseconds ?? 0);
                    _tileStopwatch = Stopwatch.StartNew();
                    GenerationProgressBar.Maximum = Math.Max(1, total);
                    GenerationProgressBar.Value = 0;
                    ProgressPercentageText.Visibility = Visibility.Visible;
                    ProgressPercentageText.Text = $"0 / {total} (0%)";
                    ProgressBarStatusText.Text = "Generating Terrain-RGB tiles...";
                }
            }
            else if (line.StartsWith("TILE_PROCESSED:", StringComparison.Ordinal))
            {
                var match = Regex.Match(line, @"TILE_PROCESSED:\s*(\d+)/(\d+)");
                if (match.Success &&
                    int.TryParse(match.Groups[1].Value, out int current) &&
                    int.TryParse(match.Groups[2].Value, out int total))
                {
                    if (!_firstTileLogged)
                    {
                        _firstTileLogged = true;
                        Log.Debug("First tile batch processed ({Current}/{Total}) in {FirstTileMs} ms after TOTAL_TILES", current, total, _tileStopwatch?.ElapsedMilliseconds ?? 0);
                    }
                    if (current == total && _tileStopwatch != null)
                    {
                        double rate = _tileStopwatch.Elapsed.TotalSeconds > 0 ? total / _tileStopwatch.Elapsed.TotalSeconds : 0;
                        Log.Debug("All {Total} tiles processed in {EncodeMs} ms ({Rate:F1} tiles/s)", total, _tileStopwatch.ElapsedMilliseconds, rate);
                    }
                    GenerationProgressBar.Maximum = Math.Max(1, total);
                    GenerationProgressBar.Value = Math.Min(current, total);
                    double pct = total > 0 ? (double)current / total * 100.0 : 0;

                    string etaSuffix = string.Empty;
                    if (_tileStopwatch != null && current > 0 && _tileStopwatch.Elapsed.TotalSeconds > 0.5)
                    {
                        double rate = current / _tileStopwatch.Elapsed.TotalSeconds;
                        int remaining = Math.Max(0, total - current);
                        double etaSec = rate > 0 ? remaining / rate : 0;
                        etaSuffix = $" • {rate:F1} tiles/s • ETA {FormatEta(etaSec)}";
                    }

                    ProgressPercentageText.Text = $"{current} / {total} ({(int)pct}%){etaSuffix}";
                }
            }
            else if (line.StartsWith("Extracting", StringComparison.Ordinal) && line.Contains("tiles to XYZ", StringComparison.Ordinal))
            {
                ProgressBarStatusText.Text = "Extracting SQLite tiles to XYZ folders...";
            }
        }

        private static string FormatEta(double seconds)
        {
            if (seconds < 60) return $"{(int)Math.Ceiling(seconds)}s";
            var ts = TimeSpan.FromSeconds(seconds);
            return ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours}h {ts.Minutes}m"
                : $"{ts.Minutes}m {ts.Seconds}s";
        }

        private void SetControlsEnabled(bool enabled)
        {
            _isProcessing = !enabled;

            GenerateButton.IsEnabled = enabled && _isPythonValid;
            CancelButton.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
            CancelButton.IsEnabled = !enabled;
            MinZoomSlider.IsEnabled = enabled;
            MaxZoomSlider.IsEnabled = enabled;
            FormatMbtilesRadio.IsEnabled = enabled;
            FormatPmtilesRadio.IsEnabled = enabled;
            FormatXyzRadio.IsEnabled = enabled;
            TargetDirTextBox.IsEnabled = enabled;
            OutputFileNameTextBox.IsEnabled = enabled;
            AddFileButton.IsEnabled = enabled;
            AddFolderButton.IsEnabled = enabled;
            ClearAllButton.IsEnabled = enabled;
            BrowseDirButton.IsEnabled = enabled;
            ApplyRecommendedZoomButton.IsEnabled = enabled;

            EncodingPresetCombo.IsEnabled = enabled;
            CustomBaseValTextBox.IsEnabled = enabled;
            CustomIntervalTextBox.IsEnabled = enabled;
            TileFormatPngRadio.IsEnabled = enabled;
            TileFormatWebpRadio.IsEnabled = enabled;
            TileSize512Radio.IsEnabled = enabled;
            TileSize256Radio.IsEnabled = enabled;
            ResamplingCombo.IsEnabled = enabled;
            NoDataFillTextBox.IsEnabled = enabled;
            SkipEmptyTilesCheckBox.IsEnabled = enabled;
            WorkersSlider.IsEnabled = enabled;
            MetaNameTextBox.IsEnabled = enabled;
            MetaDescriptionTextBox.IsEnabled = enabled;
            MetaAttributionTextBox.IsEnabled = enabled;

            RemoveButton.IsEnabled = enabled && TifFilesListBox.Items.Count > 0 && TifFilesListBox.SelectedItems.Count > 0;
        }

        /// <summary>Appends a dynamically theme-colored run to the RichTextBox console with a bounded line cap.</summary>
        private void LogToConsole(string text, string brushResourceKey = "LogDefaultBrush")
        {
            var doc = LogConsoleTextBox.Document;
            if (doc.Blocks.LastBlock is not Paragraph para)
            {
                para = new Paragraph { Margin = new Thickness(0), LineHeight = 17 };
                doc.Blocks.Add(para);
            }

            var parts = text.Split('\n');
            for (int i = 0; i < parts.Length; i++)
            {
                if (i > 0)
                {
                    para = new Paragraph { Margin = new Thickness(0), LineHeight = 17 };
                    doc.Blocks.Add(para);
                }
                if (parts[i].Length > 0)
                {
                    var run = new Run(parts[i]);
                    run.SetResourceReference(TextElement.ForegroundProperty, brushResourceKey);
                    para.Inlines.Add(run);
                }
            }

            while (doc.Blocks.Count > MaxLogLines)
            {
                doc.Blocks.Remove(doc.Blocks.FirstBlock);
            }

            LogConsoleTextBox.ScrollToEnd();
        }

        private async Task PipeStreamToConsoleAsync(StreamReader reader)
        {
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                string l = line;
                _ = Dispatcher.BeginInvoke(() => LogToConsole(l + "\n", "LogDefaultBrush"));
            }
        }

        private static bool HaveMatchingCrs(string[] sourceFiles)
        {
            string? firstProj = null;
            foreach (string file in sourceFiles)
            {
                using Dataset? ds = Gdal.Open(file, Access.GA_ReadOnly);
                if (ds == null) continue;
                string proj = ds.GetProjectionRef() ?? string.Empty;
                if (firstProj == null)
                {
                    firstProj = proj;
                }
                else if (!string.Equals(firstProj, proj, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return true;
        }

        private static void BuildVrt(string destVrt, string[] sourceFiles)
        {
            using var options = new GDALBuildVRTOptions(Array.Empty<string>());
            using var ds = Gdal.BuildVRT(destVrt, sourceFiles, options, null, null);
            if (ds == null)
            {
                string gdalErr = Gdal.GetLastErrorMsg();
                throw new Exception($"gdalbuildvrt failed to compile dataset: {gdalErr}");
            }
        }

        private string PrepareTiledPyramidIfNeeded(
            string warpSourcePath,
            string warpedVrtPath,
            string tempWorkspace,
            string resampling,
            int maxZoom,
            int tileSize)
        {
            const long overviewThresholdPixels = 16_000_000;
            const int maxOverviewFactor = 256;
            const int minOverviewDim = 256;
            const double earthCircumferenceMeters = 40075016.68557849;

            string pyramidPath = Path.Combine(tempWorkspace, "temp_pyramid.tif");
            var totalSw = Stopwatch.StartNew();
            try
            {
                int srcWidth;
                int srcHeight;
                long totalPixels;
                double nativeRes;
                double effectiveRes;
                double nodata = 0;
                int hasNoData = 0;

                // Inspect warped VRT metadata first to decide whether a tiled pyramid is needed
                using (Dataset? inspectDs = Gdal.Open(warpedVrtPath, Access.GA_ReadOnly))
                {
                    if (inspectDs == null || inspectDs.RasterCount < 1) return warpedVrtPath;

                    srcWidth = inspectDs.RasterXSize;
                    srcHeight = inspectDs.RasterYSize;
                    totalPixels = (long)srcWidth * srcHeight;
                    if (totalPixels <= overviewThresholdPixels)
                        return warpedVrtPath;

                    double[] gt = new double[6];
                    inspectDs.GetGeoTransform(gt);
                    nativeRes = Math.Min(Math.Abs(gt[1]), Math.Abs(gt[5]));

                    using Band band = inspectDs.GetRasterBand(1);
                    band.GetNoDataValue(out nodata, out hasNoData);
                }

                double maxZoomRes = earthCircumferenceMeters / ((double)tileSize * (1L << maxZoom));
                effectiveRes = (nativeRes > 0 && double.IsFinite(nativeRes))
                    ? Math.Max(nativeRes, maxZoomRes * 0.9)
                    : 0;

                _ = Dispatcher.BeginInvoke(() =>
                {
                    ProgressBarStatusText.Text = "Preparing tiled overview pyramid...";
                    GenerationProgressBar.Maximum = 100;
                    GenerationProgressBar.Value = 0;
                    ProgressPercentageText.Visibility = Visibility.Visible;
                    ProgressPercentageText.Text = "0%";
                    LogToConsole($"Large raster detected ({srcWidth}×{srcHeight}, {totalPixels / 1_000_000.0:F1} MP). Preparing tiled overview pyramid...\n", "LogInfoBrush");
                });

                Gdal.SetConfigOption("GDAL_NUM_THREADS", "ALL_CPUS");
                Gdal.SetConfigOption("GDAL_CACHEMAX", "256");
                Gdal.SetConfigOption("COMPRESS_OVERVIEW", "NONE");
                Gdal.SetConfigOption("BIGTIFF_OVERVIEW", "IF_SAFER");
                Gdal.SetConfigOption("GDAL_TIFF_OVR_BLOCKSIZE", "256");

                // Step A: Single multi-threaded warp directly from source/VRT into a tiled GeoTIFF
                var warpSw = Stopwatch.StartNew();
                using (Dataset? srcDs = Gdal.Open(warpSourcePath, Access.GA_ReadOnly))
                {
                    if (srcDs == null || srcDs.RasterCount < 1)
                    {
                        string gdalErr = Gdal.GetLastErrorMsg();
                        Log.Warning("Failed to open warp source '{Path}' ({GdalErr}); falling back to VRT tiling.", warpSourcePath, gdalErr);
                        return warpedVrtPath;
                    }

                    var warpArgs = new List<string>
                    {
                        "-of", "GTiff",
                        "-t_srs", "EPSG:3857",
                        "-r", resampling,
                        "-multi",
                        "-wo", "NUM_THREADS=ALL_CPUS",
                        "-wm", "256",
                        "-co", "TILED=YES",
                        "-co", "BLOCKXSIZE=256",
                        "-co", "BLOCKYSIZE=256",
                        "-co", "BIGTIFF=IF_SAFER"
                    };

                    if (nativeRes > 0 && effectiveRes > nativeRes * 1.05)
                    {
                        string resStr = effectiveRes.ToString("G17", CultureInfo.InvariantCulture);
                        warpArgs.Add("-tr");
                        warpArgs.Add(resStr);
                        warpArgs.Add(resStr);
                    }

                    if (hasNoData != 0 && double.IsFinite(nodata))
                    {
                        string nodataStr = nodata.ToString("G17", CultureInfo.InvariantCulture);
                        warpArgs.Add("-srcnodata");
                        warpArgs.Add(nodataStr);
                        warpArgs.Add("-dstnodata");
                        warpArgs.Add(nodataStr);
                    }

                    int lastPct = -1;
                    int WarpProgress(double complete, IntPtr message, IntPtr data)
                    {
                        if (_cancelRequested) return 0;
                        int pct = Math.Clamp((int)Math.Round(complete * 75.0), 0, 75);
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                ProgressBarStatusText.Text = $"Preparing tiled overview pyramid... {pct}%";
                                GenerationProgressBar.Value = pct;
                                ProgressPercentageText.Text = $"{pct}%";
                            });
                        }
                        return 1;
                    }

                    using var warpOpts = new GDALWarpAppOptions(warpArgs.ToArray());
                    using var warpedDs = Gdal.Warp(pyramidPath, new[] { srcDs }, warpOpts, WarpProgress, null);

                    if (_cancelRequested)
                    {
                        Log.Warning("Tiled pyramid preparation cancelled during warp after {ElapsedMs} ms", warpSw.ElapsedMilliseconds);
                        TryDeleteFile(pyramidPath);
                        return warpedVrtPath;
                    }

                    if (warpedDs == null)
                    {
                        string gdalErr = Gdal.GetLastErrorMsg();
                        Log.Warning("Gdal.Warp for tiled pyramid failed ({GdalErr}); falling back to VRT tiling.", gdalErr);
                        TryDeleteFile(pyramidPath);
                        _ = Dispatcher.BeginInvoke(() =>
                            LogToConsole($"Warning: Tiled pyramid preparation failed ({gdalErr}). Falling back to direct VRT tiling.\n", "LogWarningBrush"));
                        return warpedVrtPath;
                    }
                }
                long warpMs = warpSw.ElapsedMilliseconds;

                // Step B: Reopen tiled GeoTIFF in update mode and build real internal overviews
                int outWidth;
                int outHeight;
                var levels = new List<int>();
                var buildSw = Stopwatch.StartNew();

                using (Dataset? pyrDs = Gdal.Open(pyramidPath, Access.GA_Update))
                {
                    if (pyrDs == null || pyrDs.RasterCount < 1)
                    {
                        string gdalErr = Gdal.GetLastErrorMsg();
                        Log.Warning("Failed to reopen tiled pyramid '{Path}' for overviews ({GdalErr}); using tiled GeoTIFF without overviews.", pyramidPath, gdalErr);
                        return pyramidPath;
                    }

                    outWidth = pyrDs.RasterXSize;
                    outHeight = pyrDs.RasterYSize;
                    int maxDim = Math.Max(outWidth, outHeight);
                    for (int factor = 2; factor <= maxOverviewFactor && (maxDim / factor) >= minOverviewDim; factor *= 2)
                    {
                        levels.Add(factor);
                    }

                    if (levels.Count > 0)
                    {
                        string ovrResampling = resampling.ToLowerInvariant() switch
                        {
                            "nearest" => "NEAREST",
                            "cubic" => "CUBIC",
                            "cubicspline" => "CUBICSPLINE",
                            "lanczos" => "LANCZOS",
                            _ => "BILINEAR"
                        };

                        int lastPct = 75;
                        int OvrProgress(double complete, IntPtr message, IntPtr data)
                        {
                            if (_cancelRequested) return 0;
                            int pct = Math.Clamp(75 + (int)Math.Round(complete * 25.0), 75, 100);
                            if (pct != lastPct)
                            {
                                lastPct = pct;
                                _ = Dispatcher.BeginInvoke(() =>
                                {
                                    ProgressBarStatusText.Text = $"Building overview pyramid... {pct}%";
                                    GenerationProgressBar.Value = pct;
                                    ProgressPercentageText.Text = $"{pct}%";
                                });
                            }
                            return 1;
                        }

                        int err = pyrDs.BuildOverviews(ovrResampling, levels.ToArray(), OvrProgress, null);
                        if (_cancelRequested)
                        {
                            Log.Warning("Tiled pyramid overview build cancelled after {ElapsedMs} ms", buildSw.ElapsedMilliseconds);
                            TryDeleteFile(pyramidPath);
                            return warpedVrtPath;
                        }
                        if (err != (int)CPLErr.CE_None)
                        {
                            string gdalErr = Gdal.GetLastErrorMsg();
                            Log.Warning("BuildOverviews on tiled pyramid returned {ErrCode}: {GdalErr}. Continuing with tiled GeoTIFF.", err, gdalErr);
                        }
                    }
                }
                long ovrMs = buildSw.ElapsedMilliseconds;

                string levelsText = levels.Count > 0 ? string.Join(", ", levels) : "none";
                double finalRes = effectiveRes > 0 ? effectiveRes : nativeRes;
                Log.Debug("Prepared tiled pyramid {OutW}x{OutH} (from {SrcW}x{SrcH}, res={Res:F2}m, overviews=[{Levels}]) in {TotalMs} ms (warp={WarpMs} ms, ovr={OvrMs} ms)",
                    outWidth, outHeight, srcWidth, srcHeight, finalRes, levelsText, totalSw.ElapsedMilliseconds, warpMs, ovrMs);
                _ = Dispatcher.BeginInvoke(() =>
                    LogToConsole($"Tiled pyramid ready ({outWidth}×{outHeight}, overviews=[{levelsText}]) in {totalSw.Elapsed.TotalSeconds:F2}s.\n", "LogSuccessBrush"));
                return pyramidPath;
            }
            catch (Exception ex)
            {
                TryDeleteFile(pyramidPath);
                Log.Warning(ex, "Tiled pyramid preparation failed; falling back to direct VRT tiling.");
                _ = Dispatcher.BeginInvoke(() =>
                    LogToConsole($"Warning: Tiled pyramid preparation failed ({ex.Message}). Falling back to direct VRT tiling.\n", "LogWarningBrush"));
                return warpedVrtPath;
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // Ignore cleanup failure; tempWorkspace cleanup handles leftovers
            }
        }

        private static void WarpToWebMercator(string sourceFile, string destWarpedVrt, string resampling = "bilinear")
        {
            using Dataset? srcDs = Gdal.Open(sourceFile, Access.GA_ReadOnly);
            if (srcDs == null)
            {
                string gdalErr = Gdal.GetLastErrorMsg();
                throw new Exception($"Failed to open source file '{sourceFile}': {gdalErr}");
            }

            var warpArgs = new List<string>
            {
                "-of", "VRT",
                "-t_srs", "EPSG:3857",
                "-r", resampling
            };

            if (srcDs.RasterCount >= 1)
            {
                using Band band = srcDs.GetRasterBand(1);
                band.GetNoDataValue(out double nodata, out int hasNoData);
                if (hasNoData != 0 && !double.IsNaN(nodata) && !double.IsInfinity(nodata))
                {
                    string nodataStr = nodata.ToString("G17", CultureInfo.InvariantCulture);
                    warpArgs.Add("-srcnodata");
                    warpArgs.Add(nodataStr);
                    warpArgs.Add("-dstnodata");
                    warpArgs.Add(nodataStr);
                }
            }

            using var options = new GDALWarpAppOptions(warpArgs.ToArray());
            using var ds = Gdal.Warp(destWarpedVrt, new Dataset[] { srcDs }, options, null, null);
            if (ds == null)
            {
                string gdalErr = Gdal.GetLastErrorMsg();
                throw new Exception($"gdalwarp failed to reproject dataset: {gdalErr}");
            }
        }

        #endregion
    }
}
