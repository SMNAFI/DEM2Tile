using Microsoft.Data.Sqlite;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace DEM2Tile.Services
{
    public sealed class TerrainPreviewConfig
    {
        public string OutputFormat { get; init; } = "mbtiles"; // mbtiles | pmtiles | xyz
        public string OutputPath { get; init; } = string.Empty;
        public string TileFormat { get; init; } = "png";       // png | webp
        public string Encoding { get; init; } = "mapbox";      // mapbox | terrarium | custom
        public int TileSize { get; init; } = 512;
        public int MinZoom { get; init; } = 0;
        public int MaxZoom { get; init; } = 14;
        public double West { get; init; } = -180;
        public double South { get; init; } = -85;
        public double East { get; init; } = 180;
        public double North { get; init; } = 85;
    }

    /// <summary>
    /// Lightweight local HTTP server hosting a self-contained MapLibre GL JS 3D terrain preview
    /// for XYZ directories, MBTiles SQLite databases, and PMTiles archives (with HTTP Range support).
    /// </summary>
    public sealed class TerrainPreviewServer : IDisposable
    {
        private static readonly Regex TileRouteRegex = new(@"^/tiles/(\d+)/(\d+)/(\d+)\.(png|webp)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private HttpListener? _listener;
        private CancellationTokenSource? _cts;
        private TerrainPreviewConfig? _config;
        private int _port;

        public string? BaseUrl => _port > 0 ? $"http://127.0.0.1:{_port}/" : null;

        public string Start(TerrainPreviewConfig config)
        {
            _config = config;

            // Reuse existing listener and port if already running
            if (_listener != null && _listener.IsListening && _port > 0)
            {
                return $"http://127.0.0.1:{_port}/";
            }

            Stop();
            _config = config;
            _port = GetFreeTcpPort();
            _cts = new CancellationTokenSource();

            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
            _listener.Start();

            _ = Task.Run(() => ListenLoopAsync(_listener, _cts.Token));
            return $"http://127.0.0.1:{_port}/";
        }

        public void Stop()
        {
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            try { _listener?.Close(); } catch { }
            _listener = null;
            _cts?.Dispose();
            _cts = null;
            _port = 0;
            try { SqliteConnection.ClearAllPools(); } catch { }
        }

        public void Dispose() => Stop();

        private static int GetFreeTcpPort()
        {
            using var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            return ((IPEndPoint)socket.LocalEndpoint).Port;
        }

        private async Task ListenLoopAsync(HttpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && listener.IsListening)
            {
                try
                {
                    var context = await listener.GetContextAsync();
                    _ = Task.Run(() => HandleRequestAsync(context), ct);
                }
                catch
                {
                    break;
                }
            }
        }

        private async Task HandleRequestAsync(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var res = ctx.Response;
            res.Headers.Add("Access-Control-Allow-Origin", "*");
            res.Headers.Add("Access-Control-Allow-Headers", "Range");
            res.Headers.Add("Access-Control-Expose-Headers", "Accept-Ranges, Content-Range, Content-Length");

            try
            {
                if (req.HttpMethod == "OPTIONS")
                {
                    res.StatusCode = 204;
                    res.Close();
                    return;
                }

                string path = req.Url?.AbsolutePath ?? "/";
                var cfg = _config;
                if (cfg == null)
                {
                    res.StatusCode = 503;
                    res.Close();
                    return;
                }

                if (path == "/" || path == "/index.html")
                {
                    byte[] html = Encoding.UTF8.GetBytes(BuildPreviewHtml(cfg));
                    res.ContentType = "text/html; charset=utf-8";
                    res.ContentLength64 = html.Length;
                    await res.OutputStream.WriteAsync(html);
                    res.Close();
                    return;
                }

                if (path == "/terrain.pmtiles" && string.Equals(cfg.OutputFormat, "pmtiles", StringComparison.OrdinalIgnoreCase))
                {
                    await ServeFileWithRangesAsync(req, res, cfg.OutputPath, "application/octet-stream");
                    return;
                }

                var match = TileRouteRegex.Match(path);
                if (match.Success &&
                    int.TryParse(match.Groups[1].Value, out int z) &&
                    int.TryParse(match.Groups[2].Value, out int x) &&
                    int.TryParse(match.Groups[3].Value, out int y))
                {
                    string ext = match.Groups[4].Value.ToLowerInvariant();
                    byte[]? tileBytes = ReadTileBytes(cfg, z, x, y, ext);
                    if (tileBytes == null || tileBytes.Length == 0)
                    {
                        res.StatusCode = 404;
                        res.Close();
                        return;
                    }

                    res.ContentType = ext == "webp" ? "image/webp" : "image/png";
                    res.ContentLength64 = tileBytes.Length;
                    await res.OutputStream.WriteAsync(tileBytes);
                    res.Close();
                    return;
                }

                res.StatusCode = 404;
                res.Close();
            }
            catch
            {
                try { res.StatusCode = 500; res.Close(); } catch { }
            }
        }

        private static byte[]? ReadTileBytes(TerrainPreviewConfig cfg, int z, int x, int y, string ext)
        {
            if (string.Equals(cfg.OutputFormat, "xyz", StringComparison.OrdinalIgnoreCase))
            {
                string filePath = Path.Combine(cfg.OutputPath, z.ToString(), x.ToString(), $"{y}.{ext}");
                return File.Exists(filePath) ? File.ReadAllBytes(filePath) : null;
            }

            if (string.Equals(cfg.OutputFormat, "mbtiles", StringComparison.OrdinalIgnoreCase) && File.Exists(cfg.OutputPath))
            {
                int tmsY = (1 << z) - 1 - y;
                var csb = new SqliteConnectionStringBuilder
                {
                    DataSource = cfg.OutputPath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false
                };
                using var conn = new SqliteConnection(csb.ConnectionString);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT tile_data FROM tiles WHERE zoom_level = $z AND tile_column = $x AND tile_row = $y LIMIT 1;";
                cmd.Parameters.AddWithValue("$z", z);
                cmd.Parameters.AddWithValue("$x", x);
                cmd.Parameters.AddWithValue("$y", tmsY);
                return cmd.ExecuteScalar() as byte[];
            }

            return null;
        }

        private static async Task ServeFileWithRangesAsync(HttpListenerRequest req, HttpListenerResponse res, string filePath, string contentType)
        {
            if (!File.Exists(filePath))
            {
                res.StatusCode = 404;
                res.Close();
                return;
            }

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long totalLen = fs.Length;
            res.ContentType = contentType;
            res.Headers.Add("Accept-Ranges", "bytes");

            if (req.HttpMethod == "HEAD")
            {
                res.ContentLength64 = totalLen;
                res.StatusCode = 200;
                res.Close();
                return;
            }

            string? rangeHeader = req.Headers["Range"];
            if (!string.IsNullOrEmpty(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = rangeHeader["bytes=".Length..].Split('-');
                long start = long.TryParse(parts[0], out long s) ? s : 0;
                long end = (parts.Length > 1 && long.TryParse(parts[1], out long e)) ? Math.Min(e, totalLen - 1) : totalLen - 1;
                if (start > end || start < 0 || start >= totalLen)
                {
                    res.StatusCode = 416;
                    res.Close();
                    return;
                }

                long len = end - start + 1;
                res.StatusCode = 206;
                res.Headers.Add("Content-Range", $"bytes {start}-{end}/{totalLen}");
                res.ContentLength64 = len;

                fs.Seek(start, SeekOrigin.Begin);
                byte[] buffer = new byte[Math.Min(65536, len)];
                long remaining = len;
                while (remaining > 0)
                {
                    int read = await fs.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)));
                    if (read <= 0) break;
                    await res.OutputStream.WriteAsync(buffer.AsMemory(0, read));
                    remaining -= read;
                }
                res.Close();
                return;
            }

            res.StatusCode = 200;
            res.ContentLength64 = totalLen;
            await fs.CopyToAsync(res.OutputStream);
            res.Close();
        }

        private static string BuildPreviewHtml(TerrainPreviewConfig cfg)
        {
            string inv(double v) => v.ToString("F6", CultureInfo.InvariantCulture);
            double centerLon = (cfg.West + cfg.East) / 2.0;
            double centerLat = (cfg.South + cfg.North) / 2.0;
            string maplibreEncoding = string.Equals(cfg.Encoding, "terrarium", StringComparison.OrdinalIgnoreCase)
                ? "terrarium"
                : "mapbox";

            bool isPmtiles = string.Equals(cfg.OutputFormat, "pmtiles", StringComparison.OrdinalIgnoreCase);
            string sourceDef = isPmtiles
                ? $"url: 'pmtiles://' + window.location.origin + '/terrain.pmtiles'"
                : $"tiles: [window.location.origin + '/tiles/{{z}}/{{x}}/{{y}}.{cfg.TileFormat}'], minzoom: {cfg.MinZoom}, maxzoom: {cfg.MaxZoom}";

            return $$"""
<!DOCTYPE html>
<html lang="en">
<head>
  <meta charset="utf-8"/>
  <meta name="viewport" content="width=device-width, initial-scale=1"/>
  <title>DEM2Tile Studio — 3D Terrain Preview</title>
  <link href="https://unpkg.com/maplibre-gl@4.7.1/dist/maplibre-gl.css" rel="stylesheet"/>
  <script src="https://unpkg.com/maplibre-gl@4.7.1/dist/maplibre-gl.js"></script>
  <script src="https://unpkg.com/pmtiles@3.2.0/dist/pmtiles.js"></script>
  <style>
    html, body, #map { margin: 0; padding: 0; width: 100%; height: 100%; background: #0c0d11; font-family: system-ui, -apple-system, sans-serif; }
    .hud {
      position: absolute; top: 16px; left: 16px; z-index: 10;
      background: rgba(18, 19, 26, 0.9); color: #f4f5f8;
      border: 1px solid #2a2e40; border-radius: 10px; padding: 14px 16px;
      width: 260px; backdrop-filter: blur(8px); box-shadow: 0 8px 24px rgba(0,0,0,0.4);
    }
    .hud h3 { margin: 0 0 4px 0; font-size: 14px; font-weight: 600; }
    .hud .meta { font-size: 11px; color: #a1a6bc; margin-bottom: 12px; }
    .hud label { display: flex; justify-content: space-between; font-size: 12px; margin: 8px 0 4px; color: #d4d7e2; }
    .hud input[type=range] { width: 100%; accent-color: #6366f1; }
    .hud .row { display: flex; align-items: center; gap: 8px; margin-top: 10px; font-size: 12px; }
    .hud button {
      margin-top: 12px; width: 100%; padding: 7px 10px; border-radius: 6px;
      border: 1px solid #32374c; background: #202331; color: #f4f5f8; cursor: pointer; font-size: 12px;
    }
    .hud button:hover { background: #2b2f42; }
  </style>
</head>
<body>
  <div id="map"></div>
  <div class="hud">
    <h3>DEM2Tile 3D Preview</h3>
    <div class="meta">{{cfg.OutputFormat.ToUpperInvariant()}} • {{maplibreEncoding}} • {{cfg.TileSize}}px {{cfg.TileFormat.ToUpperInvariant()}} • Z{{cfg.MinZoom}}–Z{{cfg.MaxZoom}}</div>
    <label><span>Terrain Exaggeration</span><span id="exagVal">1.5x</span></label>
    <input id="exagSlider" type="range" min="0.5" max="5.0" step="0.1" value="1.5"/>
    <div class="row"><input id="hillshadeToggle" type="checkbox" checked/><span>Hillshade Layer</span></div>
    <div class="row"><input id="osmToggle" type="checkbox" checked/><span>OpenStreetMap Basemap</span></div>
    <button id="fitBtn">Reset Camera to DEM Bounds</button>
  </div>
  <script>
    const protocol = new pmtiles.Protocol();
    maplibregl.addProtocol('pmtiles', protocol.tile);

    const bounds = [[{{inv(cfg.West)}}, {{inv(cfg.South)}}], [{{inv(cfg.East)}}, {{inv(cfg.North)}}]];
    const map = new maplibregl.Map({
      container: 'map',
      center: [{{inv(centerLon)}}, {{inv(centerLat)}}],
      zoom: {{Math.Max(cfg.MinZoom, Math.Min(cfg.MaxZoom, 10))}},
      pitch: 55,
      bearing: -20,
      maxPitch: 85,
      style: {
        version: 8,
        sources: {
          osm: {
            type: 'raster',
            tiles: ['https://tile.openstreetmap.org/{z}/{x}/{y}.png'],
            tileSize: 256,
            attribution: '© OpenStreetMap contributors'
          },
          terrainSource: {
            type: 'raster-dem',
            {{sourceDef}},
            encoding: '{{maplibreEncoding}}',
            tileSize: {{cfg.TileSize}}
          },
          hillshadeSource: {
            type: 'raster-dem',
            {{sourceDef}},
            encoding: '{{maplibreEncoding}}',
            tileSize: {{cfg.TileSize}}
          }
        },
        layers: [
          { id: 'osm', type: 'raster', source: 'osm' },
          {
            id: 'hills',
            type: 'hillshade',
            source: 'hillshadeSource',
            paint: { 'hillshade-shadow-color': '#1e2433', 'hillshade-exaggeration': 0.55 }
          }
        ],
        terrain: { source: 'terrainSource', exaggeration: 1.5 }
      }
    });

    map.addControl(new maplibregl.NavigationControl({ visualizePitch: true }));

    map.on('load', () => {
      map.fitBounds(bounds, { padding: 40, pitch: 55, bearing: -20, duration: 800 });
    });

    document.getElementById('exagSlider').addEventListener('input', (e) => {
      const val = parseFloat(e.target.value);
      document.getElementById('exagVal').textContent = val.toFixed(1) + 'x';
      map.setTerrain({ source: 'terrainSource', exaggeration: val });
    });

    document.getElementById('hillshadeToggle').addEventListener('change', (e) => {
      map.setLayoutProperty('hills', 'visibility', e.target.checked ? 'visible' : 'none');
    });

    document.getElementById('osmToggle').addEventListener('change', (e) => {
      map.setLayoutProperty('osm', 'visibility', e.target.checked ? 'visible' : 'none');
    });

    document.getElementById('fitBtn').addEventListener('click', () => {
      map.fitBounds(bounds, { padding: 40, pitch: 55, bearing: -20, duration: 700 });
    });
  </script>
</body>
</html>
""";
        }
    }
}
