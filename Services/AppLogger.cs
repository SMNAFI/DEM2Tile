using Serilog;
using Serilog.Events;
using System.IO;

namespace DEM2Tile.Services
{
    public static class AppLogger
    {
        public static string LogDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DEM2Tile",
            "logs");

        public static void Initialize()
        {
            Directory.CreateDirectory(LogDirectory);

            string logPath = Path.Combine(LogDirectory, "dem2tile-.log");

#if DEBUG
            const LogEventLevel minLevel = LogEventLevel.Debug;
#else
            const LogEventLevel minLevel = LogEventLevel.Error;
#endif

            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Is(minLevel)
                .Enrich.FromLogContext()
                .WriteTo.File(
                    path: logPath,
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 14,
                    shared: true,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                .CreateLogger();

            Log.Information("DEM2Tile started (MinLevel={MinLevel}, LogDir={LogDir})", minLevel, LogDirectory);
        }

        public static void Shutdown()
        {
            Log.Information("DEM2Tile shutting down");
            Log.CloseAndFlush();
        }
    }
}
