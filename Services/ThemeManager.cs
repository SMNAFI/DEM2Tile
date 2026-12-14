using Microsoft.Win32;
using System.Windows;

namespace DEM2Tile.Services
{
    public enum AppThemeMode
    {
        System,
        Dark,
        Light
    }

    public static class ThemeManager
    {
        private const string DarkThemeUri = "Themes/DarkTheme.xaml";
        private const string LightThemeUri = "Themes/LightTheme.xaml";

        public static AppThemeMode CurrentMode { get; private set; } = AppThemeMode.Dark;
        public static bool IsLightActive { get; private set; } = false;

        public static void ApplyTheme(AppThemeMode mode)
        {
            CurrentMode = mode;
            bool useLight = mode switch
            {
                AppThemeMode.Light => true,
                AppThemeMode.Dark => false,
                AppThemeMode.System => IsWindowsLightThemeEnabled(),
                _ => false
            };

            IsLightActive = useLight;
            string targetUri = useLight ? LightThemeUri : DarkThemeUri;

            var merged = Application.Current.Resources.MergedDictionaries;
            for (int i = merged.Count - 1; i >= 0; i--)
            {
                var src = merged[i].Source?.OriginalString;
                if (src != null && (src.EndsWith(DarkThemeUri, StringComparison.OrdinalIgnoreCase) ||
                                    src.EndsWith(LightThemeUri, StringComparison.OrdinalIgnoreCase)))
                {
                    merged.RemoveAt(i);
                }
            }

            merged.Add(new ResourceDictionary
            {
                Source = new Uri(targetUri, UriKind.Relative)
            });
        }

        public static AppThemeMode ParseMode(string? value)
        {
            return Enum.TryParse<AppThemeMode>(value, ignoreCase: true, out var parsed)
                ? parsed
                : AppThemeMode.Dark;
        }

        private static bool IsWindowsLightThemeEnabled()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                if (key?.GetValue("AppsUseLightTheme") is int intVal)
                {
                    return intVal != 0;
                }
            }
            catch
            {
                // Fallback to Dark if registry is unavailable
            }
            return false;
        }
    }
}
