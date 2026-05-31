using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media.Animation;

namespace DEM2Tile
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {
        private bool _isProcessing = false;

        public MainWindow()
        {
            InitializeComponent();
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {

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

        private void BrowseGdal_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog { Title = "Select GDAL Installation Bin Directory" };
            if (dialog.ShowDialog() == true)
            {
                GdalPathTextBox.Text = dialog.FolderName;
                // TODO: Verify GDAL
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

        private void GenerateButton_Click(object sender, RoutedEventArgs e)
        {

        }
    }
}