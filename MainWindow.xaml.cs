using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using OSGeo.GDAL;

namespace DEM2Tile
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {
        private const int MaxLogLines = 1000;

        private bool _isPythonValid = false;
        private bool _isProcessing = false;
        private volatile bool _cancelRequested = false;
        private string _pythonExePath = "python";
        private Process? _activeProcess;
        private readonly object _processLock = new();
        private Stopwatch? _tileStopwatch;

        // Frozen log & status colors
        private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private static readonly SolidColorBrush LogColorDefault = CreateFrozenBrush(212, 212, 216); // #d4d4d8
        private static readonly SolidColorBrush LogColorError = CreateFrozenBrush(252, 100, 100);   // red
        private static readonly SolidColorBrush LogColorWarning = CreateFrozenBrush(251, 191, 36);  // amber
        private static readonly SolidColorBrush LogColorSuccess = CreateFrozenBrush(52, 211, 153);  // green
        private static readonly SolidColorBrush LogColorInfo = CreateFrozenBrush(129, 140, 248);    // indigo
        private static readonly SolidColorBrush LogColorMuted = CreateFrozenBrush(82, 82, 91);      // muted

        private static readonly SolidColorBrush StatusColorInfo = CreateFrozenBrush(56, 189, 248);
        private static readonly SolidColorBrush StatusColorSuccess = CreateFrozenBrush(16, 185, 129);
        private static readonly SolidColorBrush StatusColorError = CreateFrozenBrush(239, 68, 68);

        public MainWindow()
        {
            InitializeComponent();
            UpdateMaximizeButton();

            try
            {
                MaxRev.Gdal.Core.GdalBase.ConfigureAll();
                Gdal.AllRegister();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to initialize GDAL library: {ex.Message}", "GDAL Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            await VerifyEnvironmentAsync();
        }

        private void Window_Closing(object? sender, CancelEventArgs e)
        {
            if (_isProcessing)
            {
                _cancelRequested = true;
                KillActiveProcess();
            }
        }

        #region Title Bar Controls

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

        private int _dragEnterCount = 0; // guard against child element re-fire

        private static bool IsTiffFile(string path)
        {
            string ext = Path.GetExtension(path);
            return ext.Equals(".tif", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".tiff", StringComparison.OrdinalIgnoreCase);
        }

        private bool IsDragAcceptable(DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return false;
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return false;
            return files.Any(IsTiffFile);
        }

        private bool IsDragAllBad(DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return true;
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return true;
            return files.All(f => !IsTiffFile(f));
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

        private void TifFilesListBox_Drop(object sender, DragEventArgs e)
        {
            _dragEnterCount = 0;
            AnimateDragOverlay(false);
            AnimateDragRejectOverlay(false);

            if (_isProcessing || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;

            if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;

            var rejected = files.Where(f => !IsTiffFile(f)).ToList();
            var accepted = files.Where(f => IsTiffFile(f) && !ContainsFileCaseInsensitive(f)).ToList();

            foreach (var file in accepted)
                TifFilesListBox.Items.Add(file);

            if (rejected.Count > 0)
            {
                LogToConsole($"Warning: Skipped {rejected.Count} unsupported file(s) (only .tif/.tiff files are accepted).\n", LogColorWarning);
            }

            e.Handled = true;
            UpdateFileControls();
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
                {
                    if (!ContainsFileCaseInsensitive(file))
                        TifFilesListBox.Items.Add(file);
                }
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

            if (_isPythonValid)
            {
                EnvStatusText.Text = "Environment Ready";
                EnvStatusText.Foreground = StatusColorSuccess;
            }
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

        private void OutputFormat_Changed(object sender, RoutedEventArgs e)
        {
            if (MbtilesFileNamePanel == null || FormatMbtilesRadio == null) return;
            MbtilesFileNamePanel.Visibility = FormatMbtilesRadio.IsChecked == true
                ? Visibility.Visible
                : Visibility.Collapsed;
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
            EnvStatusText.Text = "Checking Python environment...";
            EnvStatusText.Foreground = StatusColorInfo;
            PythonAlertPanel.Visibility = Visibility.Collapsed;

            string venvDir = GetVenvDirectory();
            string venvPython = Path.Combine(venvDir, "Scripts", "python.exe");

            // Fast path: existing local venv already has all packages
            if (File.Exists(venvPython) && await CheckPythonPackagesAsync(venvPython))
            {
                _pythonExePath = venvPython;
                _isPythonValid = true;
                EnvStatusText.Text = "Environment Ready";
                EnvStatusText.Foreground = StatusColorSuccess;
                GenerateButton.IsEnabled = true;
                return;
            }

            // Locate system Python (try "python", then Windows "py -3")
            var (sysPythonCmd, sysPythonPrefixArgs) = await FindSystemPythonAsync();
            if (sysPythonCmd == null)
            {
                PythonAlertPanel.Visibility = Visibility.Visible;
                EnvStatusText.Text = "Python Missing";
                EnvStatusText.Foreground = StatusColorError;
                GenerateButton.IsEnabled = false;
                return;
            }

            // Create local virtual environment if missing
            if (!File.Exists(venvPython))
            {
                EnvStatusText.Text = "Creating Python venv...";
                LogToConsole($"Creating isolated Python environment at '{venvDir}'...\n", LogColorInfo);

                var venvArgs = new List<string>(sysPythonPrefixArgs) { "-m", "venv", venvDir };
                var (exitCode, _, stderr) = await RunProcessCaptureAsync(sysPythonCmd, venvArgs);
                if (exitCode != 0 || !File.Exists(venvPython))
                {
                    LogToConsole($"ERROR: Failed to create Python virtual environment: {stderr}\n", LogColorError);
                    EnvStatusText.Text = "Venv error";
                    EnvStatusText.Foreground = StatusColorError;
                    GenerateButton.IsEnabled = false;
                    return;
                }
            }

            // Verify packages inside venv
            EnvStatusText.Text = "Verifying packages...";
            bool packagesInstalled = await CheckPythonPackagesAsync(venvPython);
            if (!packagesInstalled)
            {
                EnvStatusText.Text = "Installing dependencies...";
                LogToConsole("Installing Python spatial dependencies into local environment...\n", LogColorWarning);

                bool installSuccess = await RunVenvPackageInstallAsync(venvPython);
                if (installSuccess)
                {
                    packagesInstalled = await CheckPythonPackagesAsync(venvPython);
                }

                if (packagesInstalled)
                {
                    LogToConsole("Python dependencies successfully installed!\n", LogColorSuccess);
                }
                else
                {
                    LogToConsole("ERROR: Failed to install Python packages automatically. Check network connection or Python version compatibility.\n", LogColorError);
                    EnvStatusText.Text = "Package error";
                    EnvStatusText.Foreground = StatusColorError;
                    GenerateButton.IsEnabled = false;
                    MessageBox.Show("Could not install Python dependencies into the local environment. Check the console log for details.",
                                    "Dependency Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }

            _pythonExePath = venvPython;
            _isPythonValid = true;
            EnvStatusText.Text = "Environment Ready";
            EnvStatusText.Foreground = StatusColorSuccess;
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
                new[] { "-c", "import rasterio, rio_rgbify.mbtiler, mercantile, riomucho, PIL, numpy" });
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
                LogToConsole($"Exception during package installer run: {ex.Message}\n", LogColorError);
                return false;
            }
        }

        #endregion

        #region Asynchronous Engine Execution

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_isProcessing) return;
            _cancelRequested = true;
            CancelButton.IsEnabled = false;
            ProgressBarStatusText.Text = "Cancelling...";
            LogToConsole("Cancellation requested by user. Terminating worker processes...\n", LogColorWarning);
            KillActiveProcess();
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
                MessageBox.Show("Please add at least one input GeoTIFF file (.tif).", "No Input Files", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (string.IsNullOrWhiteSpace(TargetDirTextBox.Text))
            {
                MessageBox.Show("Please select a target output directory.", "No Output Folder Chosen", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string targetDir = TargetDirTextBox.Text.Trim();
            try
            {
                Directory.CreateDirectory(targetDir);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Invalid or inaccessible target directory:\n{ex.Message}", "Output Directory Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            bool isMbtiles = FormatMbtilesRadio.IsChecked == true;
            string destination;
            if (isMbtiles)
            {
                string fileName = OutputFileNameTextBox.Text.Trim();
                if (string.IsNullOrWhiteSpace(fileName))
                    fileName = "output.mbtiles";
                if (!fileName.EndsWith(".mbtiles", StringComparison.OrdinalIgnoreCase))
                    fileName += ".mbtiles";

                if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                {
                    MessageBox.Show("The MBTiles filename contains invalid characters.", "Invalid Filename", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                destination = Path.Combine(targetDir, fileName);
            }
            else
            {
                destination = targetDir;
            }

            string scriptPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "script.py");
            if (!File.Exists(scriptPath))
            {
                MessageBox.Show($"Processing script not found at:\n{scriptPath}", "Missing Script", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            _cancelRequested = false;
            SetControlsEnabled(false);
            LogConsoleTextBox.Document.Blocks.Clear();

            // Show progress UI
            GenerationProgressBar.Visibility = Visibility.Visible;
            ProgressBarStatusText.Visibility = Visibility.Visible;
            GenerationProgressBar.Value = 0;
            GenerationProgressBar.Maximum = 100;
            ProgressPercentageText.Visibility = Visibility.Collapsed;
            ProgressBarStatusText.Text = "Starting execution pipeline...";

            var stopwatch = Stopwatch.StartNew();
            _tileStopwatch = null;

            LogToConsole($"--- DEM2Tile Elevation Pipeline Launched: {DateTime.Now} ---\n", LogColorMuted);
            LogToConsole("Initializing geospatial processing tools...\n", LogColorInfo);

            int minZoom = (int)MinZoomSlider.Value;
            int maxZoom = (int)MaxZoomSlider.Value;
            string outputFormat = isMbtiles ? "mbtiles" : "xyz";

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

                    if (rawFiles.Length > 1)
                    {
                        if (HaveMatchingCrs(rawFiles))
                        {
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                ProgressBarStatusText.Text = "Building virtual VRT mosaic...";
                                LogToConsole("Compiling virtual raster dataset (VRT)...\n", LogColorInfo);
                            });
                            BuildVrt(tempVrt, rawFiles);
                            _ = Dispatcher.BeginInvoke(() => LogToConsole("Virtual raster dataset compiled successfully.\n", LogColorSuccess));

                            if (_cancelRequested) return;

                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                ProgressBarStatusText.Text = "Reprojecting raster to Web Mercator...";
                                LogToConsole("Reprojecting virtual raster to Web Mercator (EPSG:3857)...\n", LogColorInfo);
                            });
                            WarpToWebMercator(tempVrt, warpedVrt);
                            _ = Dispatcher.BeginInvoke(() => LogToConsole("Virtual raster reprojected successfully.\n", LogColorSuccess));
                        }
                        else
                        {
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                ProgressBarStatusText.Text = "Reprojecting mixed-CRS rasters...";
                                LogToConsole("Mixed coordinate systems detected across input files. Reprojecting each file to EPSG:3857 before mosaicking...\n", LogColorWarning);
                            });
                            var warpedParts = new string[rawFiles.Length];
                            for (int i = 0; i < rawFiles.Length; i++)
                            {
                                if (_cancelRequested) return;
                                string partVrt = Path.Combine(tempWorkspace, $"part_warped_{i}.vrt");
                                WarpToWebMercator(rawFiles[i], partVrt);
                                warpedParts[i] = partVrt;
                            }
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                ProgressBarStatusText.Text = "Building virtual VRT mosaic...";
                                LogToConsole("Compiling virtual raster mosaic in EPSG:3857...\n", LogColorInfo);
                            });
                            BuildVrt(warpedVrt, warpedParts);
                            _ = Dispatcher.BeginInvoke(() => LogToConsole("Mixed-CRS mosaic compiled successfully.\n", LogColorSuccess));
                        }
                    }
                    else
                    {
                        _ = Dispatcher.BeginInvoke(() =>
                        {
                            ProgressBarStatusText.Text = "Reprojecting raster to Web Mercator...";
                            LogToConsole("Reprojecting single TIFF to Web Mercator (EPSG:3857)...\n", LogColorInfo);
                        });
                        WarpToWebMercator(rawFiles[0], warpedVrt);
                        _ = Dispatcher.BeginInvoke(() => LogToConsole("TIFF reprojected successfully.\n", LogColorSuccess));
                    }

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
                    process.StartInfo.ArgumentList.Add("--output");
                    process.StartInfo.ArgumentList.Add(destination);
                    process.StartInfo.ArgumentList.Add(warpedVrt);

                    lock (_processLock)
                    {
                        _activeProcess = process;
                    }

                    try
                    {
                        process.Start();
                        await Task.WhenAll(
                            ReadPipelineStdoutAsync(process.StandardOutput),
                            ReadPipelineStderrAsync(process.StandardError),
                            process.WaitForExitAsync());
                        pipelineSuccess = !_cancelRequested && process.ExitCode == 0;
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
                        _ = Dispatcher.BeginInvoke(() =>
                            LogToConsole($"EXCEPTION: Failed in execution pipeline: {ex.Message}\n", LogColorError));
                    }
                }
                finally
                {
                    // Cleanup workspace files
                    if (Directory.Exists(tempWorkspace))
                    {
                        try { Directory.Delete(tempWorkspace, true); } catch { }
                    }
                }
            });

            stopwatch.Stop();
            SetControlsEnabled(true);

            if (_cancelRequested)
            {
                ProgressBarStatusText.Text = "Cancelled.";
                LogToConsole($"--- Pipeline cancelled after {stopwatch.Elapsed.TotalSeconds:F2} seconds ---\n", LogColorWarning);
            }
            else if (pipelineSuccess)
            {
                GenerationProgressBar.Value = GenerationProgressBar.Maximum;
                ProgressPercentageText.Text = "100%";
                ProgressBarStatusText.Text = "Process finished successfully!";
                LogToConsole($"Total time elapsed: {stopwatch.Elapsed.TotalSeconds:F2} seconds\n", LogColorMuted);
                LogToConsole("--- Elevation Data Successfully Converted to RGB Terrain Tiles! ---\n", LogColorSuccess);
                MessageBox.Show($"Elevation Data Successfully Converted to RGB Terrain Tiles!\nOutput: {destination}\nElapsed: {stopwatch.Elapsed.TotalSeconds:F2}s", "Success", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                ProgressBarStatusText.Text = "Execution failed.";
                LogToConsole($"Total time elapsed before failure: {stopwatch.Elapsed.TotalSeconds:F2} seconds\n", LogColorMuted);
                LogToConsole("--- Failed to Convert Elevation Data to RGB Terrain Tiles. Check logs for details. ---\n", LogColorError);
                MessageBox.Show("Failed to Convert Elevation Data to RGB Terrain Tiles. Check logs for details.", "Execution Failed", MessageBoxButton.OK, MessageBoxImage.Error);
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

                    var color = ClassifyLogLine(l);
                    LogToConsole(l + "\n", color);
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
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (_cancelRequested) return;
                    LogToConsole($"[ERROR] {l}\n", LogColorError);
                });
            }
        }

        private static SolidColorBrush ClassifyLogLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return LogColorDefault;

            string lower = line.ToLowerInvariant();

            if (lower.Contains("error") || lower.Contains("exception") || lower.Contains("failed") || lower.Contains("traceback"))
                return LogColorError;

            if (lower.Contains("warn") || lower.Contains("deprecated") || lower.Contains("missing"))
                return LogColorWarning;

            if (lower.StartsWith("tile_processed:") || lower.StartsWith("total_tiles:"))
                return LogColorMuted;

            if (lower.Contains("success") || lower.Contains("completed") || lower.Contains("done") || lower.Contains("finished"))
                return LogColorSuccess;

            if (lower.StartsWith("---") || lower.StartsWith("compiling") || lower.StartsWith("extracting") || lower.StartsWith("starting") || lower.StartsWith("orchestrat") || lower.StartsWith("reprojecting") || lower.StartsWith("virtual raster"))
                return LogColorInfo;

            return LogColorDefault;
        }

        private void ParsePipelineOutput(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;

            if (line.StartsWith("TOTAL_TILES:", StringComparison.Ordinal))
            {
                var match = Regex.Match(line, @"TOTAL_TILES:\s*(\d+)");
                if (match.Success && int.TryParse(match.Groups[1].Value, out int total))
                {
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
            FormatXyzRadio.IsEnabled = enabled;
            TargetDirTextBox.IsEnabled = enabled;
            OutputFileNameTextBox.IsEnabled = enabled;
            AddFileButton.IsEnabled = enabled;
            ClearAllButton.IsEnabled = enabled;
            BrowseDirButton.IsEnabled = enabled;

            UpdateFileControls();
        }

        /// <summary>Appends a colored run to the RichTextBox console with a bounded line cap.</summary>
        private void LogToConsole(string text, SolidColorBrush? color = null)
        {
            var doc = LogConsoleTextBox.Document;
            if (doc.Blocks.LastBlock is not Paragraph para)
            {
                para = new Paragraph { Margin = new Thickness(0), LineHeight = 16 };
                doc.Blocks.Add(para);
            }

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
                _ = Dispatcher.BeginInvoke(() => LogToConsole(l + "\n", LogColorDefault));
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

        private static void WarpToWebMercator(string sourceFile, string destWarpedVrt)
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
                "-r", "bilinear"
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
