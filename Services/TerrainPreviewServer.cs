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
  <link href="https://unpkg.com/maplibre-gl@5.2.0/dist/maplibre-gl.css" rel="stylesheet"/>
  <script src="https://unpkg.com/maplibre-gl@5.2.0/dist/maplibre-gl.js"></script>
  <script src="https://unpkg.com/pmtiles@3.2.0/dist/pmtiles.js"></script>
  <style>
    * { box-sizing: border-box; }
    html, body, #map { margin: 0; padding: 0; width: 100%; height: 100%; background: #0c0d11; font-family: system-ui, -apple-system, sans-serif; overflow: hidden; }
    .hud {
      position: absolute; top: 16px; left: 16px; z-index: 10;
      background: rgba(16, 18, 26, 0.90); color: #f4f5f8;
      border: 1px solid rgba(255,255,255,0.10); border-radius: 12px;
      width: 280px; backdrop-filter: blur(12px); box-shadow: 0 12px 32px rgba(0,0,0,0.45);
      overflow: hidden;
    }
    .hud-header {
      display: flex; align-items: center; justify-content: space-between;
      padding: 12px 14px; border-bottom: 1px solid rgba(255,255,255,0.08);
    }
    .hud-header h3 { margin: 0; font-size: 13.5px; font-weight: 600; letter-spacing: 0.2px; }
    .hud-toggle {
      background: transparent; border: none; color: #a1a6bc; cursor: pointer;
      font-size: 12px; padding: 2px 6px; border-radius: 4px;
    }
    .hud-toggle:hover { background: rgba(255,255,255,0.08); color: #fff; }
    .hud-body { padding: 12px 14px 14px; }
    .hud.collapsed .hud-body { display: none; }
    .meta { font-size: 11px; color: #9aa0b8; margin-bottom: 12px; }
    .section-label { font-size: 10.5px; font-weight: 700; text-transform: uppercase; letter-spacing: 0.6px; color: #7e85a1; margin: 12px 0 6px; }
    .hud select {
      width: 100%; padding: 6px 8px; border-radius: 6px;
      border: 1px solid #2e3347; background: #141722; color: #f4f5f8; font-size: 12px; outline: none;
    }
    .hud select:focus { border-color: #6366f1; }
    .slider-label { display: flex; justify-content: space-between; font-size: 12px; margin: 8px 0 3px; color: #d4d7e2; }
    .hud input[type=range] { width: 100%; accent-color: #6366f1; margin: 0; }
    .check-row { display: flex; align-items: center; gap: 8px; margin-top: 8px; font-size: 12px; color: #d4d7e2; cursor: pointer; }
    .btn-row { display: grid; grid-template-columns: 1fr 1fr; gap: 8px; margin-top: 12px; }
    .btn {
      padding: 7px 10px; border-radius: 6px; border: 1px solid #32374c;
      background: #202331; color: #f4f5f8; cursor: pointer; font-size: 11.5px; font-weight: 500;
    }
    .btn:hover { background: #2b2f42; }
    .btn-primary { background: #4f46e5; border-color: #6366f1; }
    .btn-primary:hover { background: #4338ca; }
    .telemetry {
      position: absolute; bottom: 16px; left: 16px; z-index: 10;
      display: flex; gap: 14px; align-items: center;
      background: rgba(16, 18, 26, 0.88); color: #d4d7e2;
      border: 1px solid rgba(255,255,255,0.10); border-radius: 8px;
      padding: 7px 12px; font-size: 11.5px; font-variant-numeric: tabular-nums;
      backdrop-filter: blur(10px); box-shadow: 0 6px 20px rgba(0,0,0,0.35);
    }
    .telemetry b { color: #a5b4fc; font-weight: 600; }
    .telemetry .elev { color: #34d399; font-weight: 700; }
  </style>
</head>
<body>
  <div id="map"></div>

  <div class="hud" id="hud">
    <div class="hud-header">
      <h3>DEM2Tile 3D Preview</h3>
      <button class="hud-toggle" id="collapseBtn" title="Toggle panel">−</button>
    </div>
    <div class="hud-body">
      <div class="meta">{{cfg.OutputFormat.ToUpperInvariant()}} • {{maplibreEncoding}} • {{cfg.TileSize}}px {{cfg.TileFormat.ToUpperInvariant()}} • Z{{cfg.MinZoom}}–Z{{cfg.MaxZoom}}</div>

      <div class="section-label">Background &amp; Sky</div>
      <select id="basemapSelect" title="Basemap / Background">
        <option value="satellite" selected>Satellite Imagery (Esri)</option>
        <option value="osm">OpenStreetMap</option>
        <option value="topo">OpenTopoMap</option>
        <option value="dark">Clean Dark Studio (DEM Only)</option>
        <option value="light">Clean Light Studio (DEM Only)</option>
      </select>

      <select id="skySelect" title="Sky Atmosphere" style="margin-top: 6px;">
        <option value="daylight" selected>Sky: Daylight Atmosphere</option>
        <option value="sunset">Sky: Golden Hour / Sunset</option>
        <option value="dusk">Sky: Dusk / Twilight</option>
        <option value="none">Sky: Off (Solid Background)</option>
      </select>

      <div class="section-label">Terrain &amp; Lighting</div>
      <div class="slider-label"><span>Terrain Exaggeration</span><span id="exagVal">1.5x</span></div>
      <input id="exagSlider" type="range" min="0.5" max="5.0" step="0.1" value="1.5"/>

      <div class="slider-label"><span>Hillshade Intensity</span><span id="hillVal">0.55</span></div>
      <input id="hillSlider" type="range" min="0.0" max="1.0" step="0.05" value="0.55"/>

      <div class="slider-label"><span>Sun Direction (Azimuth)</span><span id="sunVal">315°</span></div>
      <input id="sunSlider" type="range" min="0" max="360" step="5" value="315"/>

      <label class="check-row"><input id="hillshadeToggle" type="checkbox" checked/><span>Hillshade Shading</span></label>
      <label class="check-row"><input id="demBoundsToggle" type="checkbox" checked/><span>Show DEM Extent Bounds</span></label>
      <label class="check-row"><input id="tileGridToggle" type="checkbox"/><span>Show Tile Boundaries</span></label>

      <div class="btn-row">
        <button class="btn" id="toggle3DBtn">Switch to 2D</button>
        <button class="btn btn-primary" id="fitBtn">Fit DEM Bounds</button>
      </div>
    </div>
  </div>

  <div class="telemetry">
    <span>Lat/Lon: <b id="coordVal">—</b></span>
    <span>Elevation: <span class="elev" id="elevVal">—</span></span>
    <span>Zoom: <b id="zoomVal">—</b></span>
  </div>

  <script>
    const protocol = new pmtiles.Protocol();
    maplibregl.addProtocol('pmtiles', protocol.tile);

    const SKY_PRESETS = {
      daylight: {
        'sky-color': '#5fa8f5',
        'sky-horizon-blend': 0.5,
        'horizon-color': '#d8e8f8',
        'horizon-fog-blend': 0.65,
        'fog-color': '#cbd9e8',
        'fog-ground-blend': 0.25,
        'atmosphere-blend': ['interpolate', ['linear'], ['zoom'], 0, 1, 12, 0.7]
      },
      sunset: {
        'sky-color': '#2b3a67',
        'sky-horizon-blend': 0.55,
        'horizon-color': '#f59e6c',
        'horizon-fog-blend': 0.75,
        'fog-color': '#e0a98d',
        'fog-ground-blend': 0.30,
        'atmosphere-blend': ['interpolate', ['linear'], ['zoom'], 0, 1, 12, 0.8]
      },
      dusk: {
        'sky-color': '#0b1026',
        'sky-horizon-blend': 0.45,
        'horizon-color': '#35426b',
        'horizon-fog-blend': 0.70,
        'fog-color': '#1e2438',
        'fog-ground-blend': 0.35,
        'atmosphere-blend': ['interpolate', ['linear'], ['zoom'], 0, 1, 12, 0.85]
      },
      none: undefined
    };

    const bounds = [[{{inv(cfg.West)}}, {{inv(cfg.South)}}], [{{inv(cfg.East)}}, {{inv(cfg.North)}}]];
    const map = new maplibregl.Map({
      container: 'map',
      center: [{{inv(centerLon)}}, {{inv(centerLat)}}],
      zoom: {{Math.Max(cfg.MinZoom, Math.Min(cfg.MaxZoom, 10))}},
      pitch: 58,
      bearing: -20,
      maxPitch: 85,
      style: {
        version: 8,
        sky: SKY_PRESETS.daylight,
        sources: {
          satellite: {
            type: 'raster',
            tiles: ['https://server.arcgisonline.com/ArcGIS/rest/services/World_Imagery/MapServer/tile/{z}/{y}/{x}'],
            tileSize: 256,
            attribution: '© Esri World Imagery'
          },
          osm: {
            type: 'raster',
            tiles: ['https://tile.openstreetmap.org/{z}/{x}/{y}.png'],
            tileSize: 256,
            attribution: '© OpenStreetMap contributors'
          },
          topo: {
            type: 'raster',
            tiles: ['https://tile.opentopomap.org/{z}/{x}/{y}.png'],
            tileSize: 256,
            attribution: '© OpenTopoMap'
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
          },
          demBoundsSource: {
            type: 'geojson',
            data: {
              type: 'Feature',
              geometry: {
                type: 'LineString',
                coordinates: [
                  [{{inv(cfg.West)}}, {{inv(cfg.South)}}],
                  [{{inv(cfg.East)}}, {{inv(cfg.South)}}],
                  [{{inv(cfg.East)}}, {{inv(cfg.North)}}],
                  [{{inv(cfg.West)}}, {{inv(cfg.North)}}],
                  [{{inv(cfg.West)}}, {{inv(cfg.South)}}]
                ]
              }
            }
          }
        },
        layers: [
          { id: 'bg', type: 'background', paint: { 'background-color': '#11131a' } },
          { id: 'satellite', type: 'raster', source: 'satellite', layout: { visibility: 'visible' } },
          { id: 'osm', type: 'raster', source: 'osm', layout: { visibility: 'none' } },
          { id: 'topo', type: 'raster', source: 'topo', layout: { visibility: 'none' } },
          {
            id: 'hills',
            type: 'hillshade',
            source: 'hillshadeSource',
            paint: {
              'hillshade-shadow-color': '#111827',
              'hillshade-highlight-color': '#ffffff',
              'hillshade-accent-color': '#374151',
              'hillshade-exaggeration': 0.55,
              'hillshade-illumination-direction': 315
            }
          },
          {
            id: 'dem-bounds-line',
            type: 'line',
            source: 'demBoundsSource',
            paint: {
              'line-color': '#818cf8',
              'line-width': 2.2,
              'line-dasharray': [4, 3],
              'line-opacity': 0.9
            }
          }
        ],
        terrain: { source: 'terrainSource', exaggeration: 1.5 }
      }
    });

    map.addControl(new maplibregl.NavigationControl({ visualizePitch: true }));
    map.addControl(new maplibregl.ScaleControl({ unit: 'metric' }), 'bottom-right');

    map.on('load', () => {
      map.fitBounds(bounds, { padding: 40, pitch: 58, bearing: -20, duration: 900 });
      document.getElementById('zoomVal').textContent = map.getZoom().toFixed(2);
    });

    map.on('zoom', () => {
      document.getElementById('zoomVal').textContent = map.getZoom().toFixed(2);
    });

    map.on('mousemove', (e) => {
      document.getElementById('coordVal').textContent = `${e.lngLat.lat.toFixed(5)}, ${e.lngLat.lng.toFixed(5)}`;
      const elev = map.queryTerrainElevation(e.lngLat);
      document.getElementById('elevVal').textContent = (elev !== null && elev !== undefined) ? `${elev.toFixed(1)} m` : '—';
    });

    // Basemap / Background switcher
    document.getElementById('basemapSelect').addEventListener('change', (e) => {
      const val = e.target.value;
      ['satellite', 'osm', 'topo'].forEach((id) => {
        map.setLayoutProperty(id, 'visibility', id === val ? 'visible' : 'none');
      });
      if (val === 'light') {
        map.setPaintProperty('bg', 'background-color', '#e5e7eb');
      } else {
        map.setPaintProperty('bg', 'background-color', '#11131a');
      }
    });

    // Sky atmosphere switcher
    document.getElementById('skySelect').addEventListener('change', (e) => {
      map.setSky(SKY_PRESETS[e.target.value]);
    });

    // Terrain & lighting controls
    document.getElementById('exagSlider').addEventListener('input', (e) => {
      const val = parseFloat(e.target.value);
      document.getElementById('exagVal').textContent = val.toFixed(1) + 'x';
      map.setTerrain({ source: 'terrainSource', exaggeration: val });
    });

    document.getElementById('hillSlider').addEventListener('input', (e) => {
      const val = parseFloat(e.target.value);
      document.getElementById('hillVal').textContent = val.toFixed(2);
      map.setPaintProperty('hills', 'hillshade-exaggeration', val);
    });

    document.getElementById('sunSlider').addEventListener('input', (e) => {
      const val = parseInt(e.target.value, 10);
      document.getElementById('sunVal').textContent = val + '°';
      map.setPaintProperty('hills', 'hillshade-illumination-direction', val);
    });

    document.getElementById('hillshadeToggle').addEventListener('change', (e) => {
      map.setLayoutProperty('hills', 'visibility', e.target.checked ? 'visible' : 'none');
    });

    document.getElementById('demBoundsToggle').addEventListener('change', (e) => {
      map.setLayoutProperty('dem-bounds-line', 'visibility', e.target.checked ? 'visible' : 'none');
    });

    document.getElementById('tileGridToggle').addEventListener('change', (e) => {
      map.showTileBoundaries = e.target.checked;
    });

    // 2D / 3D toggle
    let is3D = true;
    const toggle3DBtn = document.getElementById('toggle3DBtn');
    toggle3DBtn.addEventListener('click', () => {
      is3D = !is3D;
      map.easeTo({ pitch: is3D ? 58 : 0, bearing: is3D ? -20 : 0, duration: 500 });
      toggle3DBtn.textContent = is3D ? 'Switch to 2D' : 'Switch to 3D';
    });

    // Fit bounds
    document.getElementById('fitBtn').addEventListener('click', () => {
      map.fitBounds(bounds, { padding: 40, pitch: is3D ? 58 : 0, bearing: is3D ? -20 : 0, duration: 700 });
    });

    // Collapse HUD
    const hud = document.getElementById('hud');
    const collapseBtn = document.getElementById('collapseBtn');
    collapseBtn.addEventListener('click', () => {
      hud.classList.toggle('collapsed');
      collapseBtn.textContent = hud.classList.contains('collapsed') ? '+' : '−';
    });
  </script>
</body>
</html>
""";
        }
    }
}
