using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DEM2Tile
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {
        private bool _isPythonValid = false;
        private bool _isProcessing = false;

        // Log colors
        private static readonly SolidColorBrush LogColorDefault = new(Color.FromRgb(212, 212, 216)); // #d4d4d8
        private static readonly SolidColorBrush LogColorError = new(Color.FromRgb(252, 100, 100)); // red
        private static readonly SolidColorBrush LogColorWarning = new(Color.FromRgb(251, 191, 36));  // amber
        private static readonly SolidColorBrush LogColorSuccess = new(Color.FromRgb(52, 211, 153));  // green
        private static readonly SolidColorBrush LogColorInfo = new(Color.FromRgb(129, 140, 248)); // indigo
        private static readonly SolidColorBrush LogColorMuted = new(Color.FromRgb(82, 82, 91));    // muted

        public MainWindow()
        {
            InitializeComponent();
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            await VerifyEnvironmentAsync();
        }

        #region Title Bar Controls

        private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        private void MaximizeButton_Click(object sender, RoutedEventArgs e)
        {
            if (WindowState == WindowState.Maximized)
            {
                WindowState = WindowState.Normal;
                MaximizeButton.Content = "▢";
                MaximizeButton.ToolTip = "Maximize";
            }
            else
            {
                WindowState = WindowState.Maximized;
                MaximizeButton.Content = "❐";
                MaximizeButton.ToolTip = "Restore";
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

        #endregion

        #region Drag and Drop Glow Feedback

        private int _dragEnterCount = 0; // guard against child element re-fire
        private bool _lastDragWasRejected = false;

        private bool IsDragAcceptable(DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return false;
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return false;
            return files.Any(f =>
            {
                string ext = Path.GetExtension(f).ToLower();
                return ext == ".tif" || ext == ".tiff";
            });
        }

        private bool IsDragAllBad(DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return true;
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return true;
            return files.All(f =>
            {
                string ext = Path.GetExtension(f).ToLower();
                return ext != ".tif" && ext != ".tiff";
            });
        }

        private void DropZone_DragEnter(object sender, DragEventArgs e)
        {
            if (_isProcessing) return;
            _dragEnterCount++;
            if (_dragEnterCount == 1)
            {
                bool rejected = IsDragAllBad(e);
                _lastDragWasRejected = rejected;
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
                _lastDragWasRejected = false;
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

        private void TifFilesListBox_Drop(object sender, DragEventArgs e)
        {
            _dragEnterCount = 0;
            AnimateDragOverlay(false);
            AnimateDragRejectOverlay(false);

            if (_isProcessing || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;

            string[] files = (string[])e.Data.GetData(DataFormats.FileDrop);

            var rejected = files.Where(f =>
            {
                string ext = Path.GetExtension(f).ToLower();
                return ext != ".tif" && ext != ".tiff";
            }).ToList();

            var accepted = files.Where(f =>
            {
                string ext = Path.GetExtension(f).ToLower();
                return (ext == ".tif" || ext == ".tiff") && !TifFilesListBox.Items.Contains(f);
            }).ToList();

            foreach (var file in accepted)
                TifFilesListBox.Items.Add(file);

            UpdateFileControls();
            e.Handled = true;
        }

        private void TifFilesListBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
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
                    if (!TifFilesListBox.Items.Contains(file))
                        TifFilesListBox.Items.Add(file);
                UpdateFileControls();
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
            bool hasItems = TifFilesListBox.Items.Count > 0;
            PlaceholderPanel.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
            RemoveButton.IsEnabled = hasItems && TifFilesListBox.SelectedItems.Count > 0 && !_isProcessing;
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
        }

        private async void BrowseGdal_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog { Title = "Select GDAL Installation Bin Directory" };
            if (dialog.ShowDialog() == true)
            {
                GdalPathTextBox.Text = dialog.FolderName;

                LogToConsole("Verifying GDAL installation...\n", LogColorMuted);

                bool status = await CheckGdalExistsAsync();

                GdalAlertPanel.Visibility = status ? Visibility.Collapsed : Visibility.Visible;

                if (status)
                {
                    LogToConsole("GDAL detected successfully.\n", LogColorSuccess);
                }
                else
                {
                    LogToConsole(
                        "GDAL executable (gdalbuildvrt.exe) not found in the selected directory.\n",
                        LogColorError);

                    LogToConsole(
                        "Please select the GDAL 'bin' folder or install GDAL first.\n",
                        LogColorWarning);
                }
            }
        }

        private void BrowseTarget_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog { Title = "Select Output Destination Folder" };
            if (dialog.ShowDialog() == true)
                TargetDirTextBox.Text = dialog.FolderName;
        }

        #endregion

        #region Actions & Alert Links

        private void DownloadPython_Click(object sender, RoutedEventArgs e) => OpenUrl("https://www.python.org/downloads/");
        private void DownloadOsgeo_Click(object sender, RoutedEventArgs e) => OpenUrl("https://trac.osgeo.org/osgeo4w/");
        private void DownloadGisInternals_Click(object sender, RoutedEventArgs e) => OpenUrl("https://www.gisinternals.com/");

        private void CopyLogs_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var range = new TextRange(LogConsoleTextBox.Document.ContentStart, LogConsoleTextBox.Document.ContentEnd);
                Clipboard.SetText(range.Text);
                MessageBox.Show("Console output copied to clipboard.", "Copied", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to copy logs: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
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
                MessageBox.Show($"Could not open web link: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        #endregion

        #region Environment Validation

        private async Task VerifyEnvironmentAsync()
        {
            EnvStatusText.Text = "Checking Python...";
            EnvStatusText.Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248));
            PythonAlertPanel.Visibility = Visibility.Collapsed;
            GdalAlertPanel.Visibility = Visibility.Collapsed;

            _isPythonValid = await CheckCommandExistsAsync("python", "--version");
            if (!_isPythonValid)
            {
                PythonAlertPanel.Visibility = Visibility.Visible;
                EnvStatusText.Text = "Python Missing";
                EnvStatusText.Foreground = new SolidColorBrush(Color.FromRgb(239, 68, 68));
                GenerateButton.IsEnabled = false;
                return;
            }

            EnvStatusText.Text = "Verifying packages...";
            bool packagesInstalled = await CheckPythonPackagesAsync();
            if (!packagesInstalled)
            {
                EnvStatusText.Text = "Installing dependencies...";
                LogToConsole("Python spatial packages (rasterio, rio-rgbify) not found. Starting silent background installation...\n", LogColorWarning);

                bool installSuccess = await RunSilentPackageInstallAsync();
                if (installSuccess)
                {
                    LogToConsole("Python dependencies successfully installed!\n", LogColorSuccess);
                }
                else
                {
                    LogToConsole("ERROR: Failed to install python packages automatically. Please run 'pip install rasterio rio-rgbify' in an elevated console.\n", LogColorError);
                    EnvStatusText.Text = "Package error";
                    EnvStatusText.Foreground = new SolidColorBrush(Color.FromRgb(239, 68, 68));
                    MessageBox.Show("Could not install python dependencies. Please run 'pip install rasterio rio-rgbify' manually.",
                                    "Dependency Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }

            EnvStatusText.Text = "Environment Ready";
            EnvStatusText.Foreground = new SolidColorBrush(Color.FromRgb(16, 185, 129));
            GenerateButton.IsEnabled = _isPythonValid;
        }

        private async Task<bool> CheckCommandExistsAsync(string command, string arguments)
        {
            try
            {
                using var process = new Process();
                process.StartInfo = new ProcessStartInfo
                {
                    FileName = command,
                    Arguments = arguments,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                process.Start();
                await process.WaitForExitAsync();

                return process.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        private async Task<bool> CheckPythonPackagesAsync()
        {
            try
            {
                using var process = new Process();
                process.StartInfo = new ProcessStartInfo
                {
                    FileName = "python",
                    Arguments = "-c \"import rasterio, rio_rgbify, mercantile\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                process.Start();
                await process.WaitForExitAsync();

                return process.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        private async Task<bool> RunSilentPackageInstallAsync()
        {
            try
            {
                using var process = new Process();
                process.StartInfo = new ProcessStartInfo
                {
                    FileName = "python",
                    Arguments = "-m pip install rasterio rio-rgbify",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                process.Start();
                await Task.WhenAll(
                    PipeStreamToConsoleAsync(process.StandardOutput),
                    PipeStreamToConsoleAsync(process.StandardError));
                await process.WaitForExitAsync();

                return process.ExitCode == 0;
            }
            catch (Exception ex)
            {
                LogToConsole($"Exception during package installer run: {ex.Message}\n", LogColorError);
                return false;
            }
        }

        private async Task<bool> CheckGdalExistsAsync()
        {
            string gdalBin = "gdalbuildvrt";
            string customPath = GdalPathTextBox.Text;
            if (!string.IsNullOrWhiteSpace(customPath))
            {
                string f1 = Path.Combine(customPath, "gdalbuildvrt.exe");
                string f2 = Path.Combine(customPath, "bin", "gdalbuildvrt.exe");
                if (File.Exists(f1)) gdalBin = f1;
                else if (File.Exists(f2)) gdalBin = f2;
            }
            try
            {
                using var process = new Process();
                process.StartInfo = new ProcessStartInfo
                {
                    FileName = gdalBin,
                    Arguments = "--version",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                process.Start();
                await process.WaitForExitAsync();

                return process.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        #endregion

        private void GenerateButton_Click(object sender, RoutedEventArgs e)
        {

        }

        #region Log

        /// <summary>Appends a colored run to the RichTextBox console.</summary>
        private void LogToConsole(string text, SolidColorBrush? color = null)
        {
            var doc = LogConsoleTextBox.Document;
            if (doc.Blocks.LastBlock is not Paragraph para)
            {
                para = new Paragraph { Margin = new Thickness(0), LineHeight = 16 };
                doc.Blocks.Add(para);
            }

            // Split on newlines so each \n starts a new paragraph
            var parts = text.Split('\n');
            for (int i = 0; i < parts.Length; i++)
            {
                if (i > 0)
                {
                    para = new Paragraph { Margin = new Thickness(0), LineHeight = 16 };
                    doc.Blocks.Add(para);
                }
                if (parts[i].Length > 0)
                {
                    var run = new Run(parts[i])
                    {
                        Foreground = color ?? LogColorDefault
                    };
                    para.Inlines.Add(run);
                }
            }

            LogConsoleTextBox.ScrollToEnd();
        }

        private async Task PipeStreamToConsoleAsync(StreamReader reader)
        {
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                string l = line;
                _ = Dispatcher.BeginInvoke(() => LogToConsole(l + "\n", LogColorDefault));
            }
        }

        #endregion
    }
}