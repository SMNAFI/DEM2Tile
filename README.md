# DEM2Tile Studio

Windows desktop application (.NET 10 WPF + Python) for converting GeoTIFF Digital Elevation Models (`.tif` / `.tiff`) into Mapbox Terrain-RGB, Terrarium, or custom RGB-encoded elevation tilesets.

Outputs can be written as `.mbtiles` (SQLite), `.pmtiles`, or a `/z/x/y` XYZ directory tree for use with MapLibre GL, Mapbox GL JS, Cesium, or Leaflet.

## Features

- **Embedded GDAL preprocessing:** Bundles GDAL via NuGet (`MaxRev.Gdal.*`), so no system GDAL/OSGeo4W installation is required. Builds VRT mosaics for multi-file inputs, handles mixed-CRS inputs by warping per file before mosaicking, and reprojects to Web Mercator (`EPSG:3857`) while preserving NoData. For rasters over 16 MP, automatically builds a temporary multi-threaded tiled GeoTIFF with internal GDAL overviews sized for the target max zoom, and caps per-worker GDAL memory (64 MB) during tiling.
- **DEM Inspector:** Reads added GeoTIFFs or dropped folders via GDAL to report CRS, WGS84 bounds, native resolution, elevation min/max, NoData values, a recommended max zoom, and live estimated tile count.
- **Encoding and raster options:**
  - Encoding presets: Mapbox Terrain-RGB (`base=-10000`, `interval=0.1`), AWS/Mapzen Terrarium, or custom base/interval.
  - Tile image format: lossless PNG or lossless WebP (`256x256` or `512x512`).
  - Resampling: `bilinear`, `cubic`, `cubicspline`, `lanczos`, or `nearest`.
  - NoData clamping/fill value and optional skipping of 100%-NoData tiles.
- **Output formats:**
  - **MBTiles (`.mbtiles`):** Batched SQLite writes, `tile_index` unique index, and standard metadata (`bounds`, `center`, `minzoom`, `maxzoom`, `format`, `encoding`, `name`, `description`, `attribution`).
  - **PMTiles (`.pmtiles`):** Single-file cloud-native archive with bounds, zoom headers, and JSON metadata.
  - **XYZ (`/z/x/y.{png|webp}`):** Written directly during tiling without an intermediate archive.
- **Local 3D preview:** Starts a localhost HTTP server on completion to inspect the generated XYZ, MBTiles, or PMTiles output in MapLibre GL JS with sky/atmosphere presets, basemap switcher, terrain exaggeration, hillshade/sun azimuth controls, DEM extent bounding box, and live cursor elevation readout.
- **UI & environment:** Dark, Light, and System themes, pre-flight configuration review modal (with overwrite, over-zoom, and high tile-count warnings), persisted settings (`%LocalAppData%\DEM2Tile\settings.json`), rolling daily Serilog file logs at `%LocalAppData%\DEM2Tile\logs\` (`Debug` level in Debug builds, `Error`/`Fatal` only in Release builds), configurable CPU worker count, live throughput/ETA, process-tree cancellation, and an isolated Python virtual environment (`%LocalAppData%\DEM2Tile\.venv`).

## Pipeline

```mermaid
flowchart TD
    A["GeoTIFF Files / Folders"] --> B["GDAL Inspector (CRS, Bounds, Resolution, Auto-Zoom)"]
    B --> C{"Multiple Files?"}
    C -->|Same CRS| D["Build VRT → Warp to EPSG:3857"]
    C -->|Mixed CRS| E["Warp Each to EPSG:3857 → Build VRT"]
    C -->|Single File| F["Warp to EPSG:3857"]
    D --> P["If > 16 MP: Build Tiled Pyramid & Overviews"]
    E --> P
    F --> P
    P --> G["script.py (Multiprocessing RGB Encoder)"]
    G --> H{"Output Format"}
    H -->|MBTiles| I[".mbtiles with tile_index & metadata"]
    H -->|PMTiles| J[".pmtiles archive"]
    H -->|XYZ| K["/z/x/y.png or .webp"]
    I --> L["Optional: Local MapLibre 3D Preview"]
    J --> L
    K --> L
```

## Requirements

- **Python 3.x** on `PATH` (or via the Windows `py` launcher). On first launch, the app creates `%LocalAppData%\DEM2Tile\.venv` and installs packages from `requirements.txt` (`rasterio`, `rio-rgbify`, `mercantile`, `rio-mucho`, `Pillow`, `numpy`, `pmtiles`).
- **.NET 10 SDK** (for building from source on Windows).

## Build and Run

```powershell
dotnet restore
dotnet build
dotnet run --project DEM2Tile.csproj
```

`dotnet build` copies `script.py` and `requirements.txt` into the output directory alongside `DEM2Tile.exe`.

## Headless CLI (`script.py`)

`script.py` can also be invoked directly on an `EPSG:3857` GeoTIFF or VRT:

```powershell
python script.py `
  --min-zoom 0 --max-zoom 14 `
  --format mbtiles `
  --encoding mapbox `
  --tile-format png `
  --tile-size 512 `
  --resampling bilinear `
  --nodata-fill 0.0 `
  --skip-empty `
  --workers 8 `
  --output output.mbtiles `
  input_3857.vrt
```

Supported flags:
- `--format`: `mbtiles` | `pmtiles` | `xyz`
- `--encoding`: `mapbox` | `terrarium` | `custom` (with `--base-val` and `--interval`)
- `--tile-format`: `png` | `webp`
- `--tile-size`: `256` | `512`
- `--resampling`: `bilinear` | `cubic` | `cubicspline` | `lanczos` | `nearest`
- `--nodata-fill`: elevation in meters for NoData pixels (default `0.0`)
- `--skip-empty`: omit tiles that are 100% NoData
- `--meta-name`, `--meta-description`, `--meta-attribution`: archive metadata fields
- `--temp-dir`: optional parent directory for temporary archive staging files

## License

MIT
