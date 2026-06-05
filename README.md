# DEM2Tile Studio

DEM2Tile Studio is a high-performance desktop application built with .NET 10 (WPF) and Python to process and convert Digital Elevation Model (DEM) data in GeoTIFF format (`.tif` / `.tiff`) into web-ready Mapbox Terrain-RGB tilesets. 

It supports packaging tiles into a single SQLite-based `.mbtiles` container or writing them directly to a standard cascading `/z/x/y` XYZ directory structure. These tiles can be directly consumed by 3D web mapping frameworks such as MapLibre GL, Mapbox GL JS, Cesium, and Leaflet.

---

## 🌟 Key Features

* **Smart GDAL Orchestration:**
  * **Multi-file Mosaic Support:** Automatically builds a virtual raster dataset (`gdalbuildvrt`) to compile multiple adjacent GeoTIFFs into a single seamless dataset.
  * **Web Mercator Reprojection:** Reprojects source files into the web-standard Web Mercator (`EPSG:3857`) projection using `gdalwarp` via high-speed virtual streams (VRT).
  * **Robust Fallbacks:** Intelligently falls back to original files or unprojected streams if specific GDAL binaries are missing.
* **Rapid Terrain-RGB Encoding:** Utilizes `rio-rgbify` to encode floating-point elevation values into RGB colors (using the standard formula: $Elevation = -10000 + (R \times 256^2 + G \times 256 + B) \times 0.1$) on a multi-threaded process pool.
* **Automated Environment Setup:** Automatically detects the system Python installation and handles the background installation of spatial dependency libraries (`rasterio`, `mercantile`, `rio-rgbify`) silently on startup.

---

## ⚙️ Architecture & Pipeline Flow

The workflow below illustrates the spatial orchestration pipeline executed when you click **Generate**:

```mermaid
graph TD
    A[WPF App: Select Files] --> B[Environment Check: Python & GDAL]
    B --> C{Multiple Files?}
    C -- Yes --> D[Run gdalbuildvrt: Compile VRT Mosaic]
    C -- No --> E[Source TIFF File]
    D --> F{GDAL Path Provided?}
    E --> F
    F -- Yes --> G[Run gdalwarp: Reproject to EPSG:3857 Web Mercator]
    F -- No --> H[Direct Feed: Original TIFF/VRT]
    G --> I[Python script.py: ProgressRGBTiler Engine]
    H --> I
    I --> J[Tiling & RGB Matrix Encoding: rio-rgbify]
    J --> K{Output Format Selection}
    K -- MBTiles --> L[SQLite Database Package: TerrainRGB.mbtiles]
    K -- XYZ --> M[Cascading Folder Structure: /z/x/y.png]
```

---

## 📋 Prerequisites & System Requirements

Before running the application, make sure your system meets the following requirements:

1. **Python 3.x**: Ensure Python is installed and added to your system `PATH`.
2. **GDAL Binaries (Optional but Recommended)**: Required for processing multiple files or reprojecting to Web Mercator. You can acquire GDAL by installing:
   * [OSGeo4W Installer](https://trac.osgeo.org/osgeo4w/)
   * [GIS Internals GDAL Binaries](https://www.gisinternals.com/)
   * *Tip: Point the application to your GDAL installation's `bin` folder (e.g. `C:\OSGeo4W\bin`).*

---

## 🚀 Getting Started

### Running/Building from Source
Ensure you have the .NET 10 SDK installed. Clone the repository and execute the following commands in the project folder:

```bash
# Restore project dependencies
dotnet restore

# Build the project (will copy script.py into the output directory)
dotnet build

# Run the WPF Application
dotnet run --project DEM2Tile.csproj
```

---

## 📖 How to Use

1. **Add Input Files:** Drag and drop your `.tif` or `.tiff` elevation maps directly into the list box, or click the **Add Files** button.
2. **Configure Zoom Levels:** Use the sliders to define the **Minimum Zoom** and **Maximum Zoom** levels for the output tiles.
3. **Configure GDAL (Optional):** If GDAL is not in your system environment PATH, browse and select the path to your GDAL binaries folder (e.g. containing `gdalbuildvrt.exe` and `gdalwarp.exe`).
4. **Select Output Destination:** Choose between **MBTiles** or **XYZ Tileset** format and select your target directory.
5. **Generate Tiles:** Click **Generate TerrainRGB Tiles**. Monitor progress through the interactive status bar and the terminal console logs.

---

## 📄 License

This project is licensed under the MIT License - see the LICENSE file for details.
