using System.IO;
using System.Text.Json;

namespace DEM2Tile.Services
{
    public sealed class AppSettings
    {
        public string Theme { get; set; } = nameof(AppThemeMode.Dark);
        public int MinZoom { get; set; } = 0;
        public int MaxZoom { get; set; } = 14;
        public string OutputFormat { get; set; } = "mbtiles";
        public string OutputFileName { get; set; } = "output.mbtiles";
        public string TargetDirectory { get; set; } = string.Empty;

        // Phase 3: Encoding, Raster, Metadata & Performance
        public string EncodingPreset { get; set; } = "mapbox";
        public double CustomBaseVal { get; set; } = -10000.0;
        public double CustomInterval { get; set; } = 0.1;
        public string TileFormat { get; set; } = "png";
        public int TileSize { get; set; } = 512;
        public string Resampling { get; set; } = "bilinear";
        public double NoDataFill { get; set; } = 0.0;
        public bool SkipEmptyTiles { get; set; } = false;
        public int WorkerCount { get; set; } = Math.Max(1, Environment.ProcessorCount - 1);
        public string MetaName { get; set; } = string.Empty;
        public string MetaDescription { get; set; } = string.Empty;
        public string MetaAttribution { get; set; } = string.Empty;

        public double WindowWidth { get; set; } = 1220;
        public double WindowHeight { get; set; } = 780;
        public bool IsMaximized { get; set; } = false;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true
        };

        public static string SettingsFilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DEM2Tile",
            "settings.json");

        public static AppSettings Load()
        {
            try
            {
                if (File.Exists(SettingsFilePath))
                {
                    string json = File.ReadAllText(SettingsFilePath);
                    var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                    if (loaded != null)
                        return loaded;
                }
            }
            catch
            {
                // Fallback to defaults on corrupt or unreadable file
            }
            return new AppSettings();
        }

        public void Save()
        {
            try
            {
                string? dir = Path.GetDirectoryName(SettingsFilePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                string json = JsonSerializer.Serialize(this, JsonOptions);
                File.WriteAllText(SettingsFilePath, json);
            }
            catch
            {
                // Best-effort persistence
            }
        }
    }
}
