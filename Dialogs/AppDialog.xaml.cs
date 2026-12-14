using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace DEM2Tile.Dialogs
{
    public enum AppDialogKind
    {
        Info,
        Success,
        Warning,
        Error,
        Confirm
    }

    public interface IModalBackdropHost
    {
        void SetModalBackdropVisible(bool visible);
    }

    public partial class AppDialog : Window
    {
        public bool Confirmed { get; private set; }

        public AppDialog(
            string title,
            string message,
            AppDialogKind kind,
            string primaryText = "OK",
            string? cancelText = null,
            bool isDanger = false)
        {
            InitializeComponent();

            Title = title;
            TitleText.Text = title;
            MessageText.Text = message;
            PrimaryButton.Content = primaryText;

            if (!string.IsNullOrEmpty(cancelText))
            {
                CancelButton.Content = cancelText;
                CancelButton.Visibility = Visibility.Visible;
            }

            if (isDanger)
            {
                PrimaryButton.Style = (Style)FindResource("DialogDangerButton");
            }

            ApplyKindStyle(kind);
        }

        private void ApplyKindStyle(AppDialogKind kind)
        {
            string bgKey, borderKey, textKey, glyph;
            switch (kind)
            {
                case AppDialogKind.Success:
                    bgKey = "SuccessBgBrush";
                    borderKey = "SuccessBorderBrush";
                    textKey = "SuccessTextBrush";
                    glyph = "✓";
                    break;
                case AppDialogKind.Warning:
                    bgKey = "WarningBgBrush";
                    borderKey = "WarningBorderBrush";
                    textKey = "WarningTextBrush";
                    glyph = "!";
                    break;
                case AppDialogKind.Error:
                    bgKey = "DangerBgBrush";
                    borderKey = "DangerBorderBrush";
                    textKey = "DangerTextBrush";
                    glyph = "✕";
                    break;
                case AppDialogKind.Confirm:
                    bgKey = "AccentSoftBrush";
                    borderKey = "AccentBrush";
                    textKey = "AccentTextBrush";
                    glyph = "?";
                    break;
                default:
                    bgKey = "InfoBgBrush";
                    borderKey = "InfoBorderBrush";
                    textKey = "InfoTextBrush";
                    glyph = "i";
                    break;
            }

            IconBadge.SetResourceReference(BackgroundProperty, bgKey);
            IconBadge.SetResourceReference(BorderBrushProperty, borderKey);
            IconText.SetResourceReference(ForegroundProperty, textKey);
            IconText.Text = glyph;
        }

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
                DragMove();
        }

        private void PrimaryButton_Click(object sender, RoutedEventArgs e)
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
                PrimaryButton_Click(sender, e);
            }
        }

        private static bool ShowCore(
            Window? owner,
            string title,
            string message,
            AppDialogKind kind,
            string primaryText = "OK",
            string? cancelText = null,
            bool isDanger = false)
        {
            var dlg = new AppDialog(title, message, kind, primaryText, cancelText, isDanger);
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

        public static void ShowInfo(Window? owner, string title, string message) =>
            ShowCore(owner, title, message, AppDialogKind.Info);

        public static void ShowSuccess(Window? owner, string title, string message) =>
            ShowCore(owner, title, message, AppDialogKind.Success);

        public static void ShowWarning(Window? owner, string title, string message) =>
            ShowCore(owner, title, message, AppDialogKind.Warning);

        public static void ShowError(Window? owner, string title, string message) =>
            ShowCore(owner, title, message, AppDialogKind.Error);

        public static bool ShowConfirm(
            Window? owner,
            string title,
            string message,
            string confirmText = "Confirm",
            string cancelText = "Cancel",
            bool isDanger = false) =>
            ShowCore(owner, title, message, AppDialogKind.Confirm, confirmText, cancelText, isDanger);
    }
}
