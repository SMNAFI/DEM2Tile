# DEM2Tile Studio

DEM2Tile Studio is a high-performance desktop application built with .NET 10 (WPF) and Python to process and convert Digital Elevation Model (DEM) data in GeoTIFF format (`.tif` / `.tiff`) into web-ready Mapbox Terrain-RGB tilesets. 

It supports packaging tiles into a single SQLite-based `.mbtiles` container or writing them directly to a standard cascading `/z/x/y` XYZ directory structure. These tiles can be directly consumed by 3D web mapping frameworks such as MapLibre GL, Mapbox GL JS, Cesium, and Leaflet.

---

## 🌟 Key Features

* **Zero-Dependency GDAL Preprocessing:** Fully self-contained GDAL pipeline. Users do not need to install system GDAL binaries, configure path variables, or compile complex setups.
* **Smart Geospatial Preprocessing:**
  * **Multi-file Mosaic Support:** Automatically builds a virtual raster dataset (VRT) to compile multiple adjacent GeoTIFFs into a single seamless dataset.
  * **On-the-Fly Web Mercator Reprojection:** Reprojects source files or the virtual VRT dataset into the web-standard pseudo-Mercator projection (`EPSG:3857`).
* **Rapid Terrain-RGB Encoding:** Utilizes `rio-rgbify` to encode floating-point elevation values into RGB colors (using the standard formula: $Elevation = -10000 + (R \times 256^2 + G \times 256 + B) \times 0.1$) on a multi-threaded process pool.
* **Automated Environment Setup:** Automatically detects the system Python installation and handles the background installation of spatial dependency libraries (`rasterio`, `mercantile`, `rio-rgbify`) silently on startup.

---

## ⚙️ Architecture & Pipeline Flow

The workflow below illustrates the spatial orchestration pipeline executed when you click **Generate**:

```mermaid
graph TD
    A[Add GeoTIFFs] --> B[Environment Check: Python]
    B --> C{Multiple Files?}
    C -- Yes --> D[Compile VRT Mosaic]
    C -- No --> E[Source TIFF File]
    D --> F[Reproject to EPSG:3857 Web Mercator]
    E --> F
    F --> G[Python script.py: ProgressRGBTiler Engine]
    G --> H[Tiling & RGB Matrix Encoding: rio-rgbify]
    H --> I{Output Format Selection}
    I -- MBTiles --> J[SQLite Database Package: output.mbtiles]
    I -- XYZ --> K[Cascading Folder Structure: /z/x/y.png]
```

---

## 📋 Prerequisites & System Requirements

Before running the application, make sure your system meets the following requirements:

1. **Python 3.x**: Ensure Python is installed and added to your system `PATH`.
   * *Note: GDAL bindings are fully embedded inside the .NET WPF desktop application via NuGet. No system-level OSGeo4W or GIS Internals GDAL installation is required.*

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
3. **Select Output Destination:** Choose between **MBTiles** or **XYZ Tileset** format and select your target directory.
4. **Generate Tiles:** Click **Generate TerrainRGB Tiles**. Preprocessing (VRT compilation and reprojection) will run instantly inside C#, followed by the Python TerrainRGB tile generator. Monitor progress through the interactive status bar and the terminal console logs.

---

## 📄 License

This project is licensed under the MIT License.
