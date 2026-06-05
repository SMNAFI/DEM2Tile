import argparse
import sys
import os
import math
import shutil
import sqlite3
import subprocess
from multiprocessing import Pool
import warnings

# Define a safe excepthook to suppress noisy teardown errors when multiprocessing pool workers exit
def _safe_excepthook(exctype, value, traceback):
    if exctype is SystemExit or exctype is KeyboardInterrupt:
        return
    if sys is None or exctype is None:
        return
    try:
        sys.__excepthook__(exctype, value, traceback)
    except Exception:
        pass

sys.excepthook = _safe_excepthook

# Suppress warnings to clean up standard error logs (Mercantile, Rasterio, etc.)
warnings.filterwarnings("ignore")

# Import rasterio and mercantile
try:
    import rasterio
    import rasterio.warp
    
    # Monkeypatch transform_bounds to fix newer GDAL/rasterio incompatibility where densify_pts=0 fails
    _orig_transform_bounds = rasterio.warp.transform_bounds
    def _patched_transform_bounds(*args, **kwargs):
        if 'densify_pts' in kwargs and kwargs['densify_pts'] < 2:
            kwargs['densify_pts'] = 21
        args_list = list(args)
        if len(args_list) > 6 and args_list[6] < 2:
            args_list[6] = 21
        return _orig_transform_bounds(*args_list, **kwargs)
        
    rasterio.warp.transform_bounds = _patched_transform_bounds
    
    from rasterio.warp import transform_bounds
    import mercantile
except ImportError as e:
    print(f"ERROR: Missing python package dependency: {str(e)}", file=sys.stderr, flush=True)
    sys.exit(1)

# Import tiler components
from rio_rgbify.mbtiler import RGBTiler, _main_worker, _make_tiles, _encode_as_png, _encode_as_webp

class ProgressRGBTiler(RGBTiler):
    def run(self, processes=4):
        # get the bounding box + crs of the file to tile
        with rasterio.open(self.inpath) as src:
            bbox = list(src.bounds)
            src_crs = src.crs

        # remove the output filepath if it exists
        if os.path.exists(self.outpath):
            os.unlink(self.outpath)

        # create a connection to the mbtiles file
        conn = sqlite3.connect(self.outpath)
        try:
            cur = conn.cursor()

            # create the tiles table
            cur.execute(
                "CREATE TABLE tiles "
                "(zoom_level integer, tile_column integer, "
                "tile_row integer, tile_data blob);"
            )
            # create empty metadata
            cur.execute("CREATE TABLE metadata (name text, value text);")
            conn.commit()

            # populate metadata with required fields
            cur.execute(
                "INSERT INTO metadata (name, value) VALUES ('format', ?);",
                (self.image_format,),
            )
            cur.execute("INSERT INTO metadata (name, value) VALUES ('name', '');")
            cur.execute("INSERT INTO metadata (name, value) VALUES ('description', '');")
            cur.execute("INSERT INTO metadata (name, value) VALUES ('version', '1');")
            cur.execute("INSERT INTO metadata (name, value) VALUES ('type', 'baselayer');")
            conn.commit()

            if processes == 1:
                from riomucho.single_process_pool import MockTub
                self.pool = MockTub(
                    _main_worker, (self.inpath, self.run_function, self.global_args)
                )
            else:
                self.pool = Pool(
                    processes,
                    _main_worker,
                    (self.inpath, self.run_function, self.global_args),
                )

            # generator of tiles to make
            if self.bounding_tile is None:
                tiles = list(_make_tiles(bbox, src_crs, self.min_z, self.max_z))
            else:
                constrained_bbox = list(mercantile.bounds(self.bounding_tile))
                tiles = list(_make_tiles(constrained_bbox, "epsg:4326", self.min_z, self.max_z))

            total_tiles = len(tiles)
            print(f"TOTAL_TILES: {total_tiles}", flush=True)

            if total_tiles == 0:
                return None

            processed = 0
            for tile, contents in self.pool.imap_unordered(self.run_function, tiles):
                x, y, z = tile

                # mbtiles use inverse y indexing
                tiley = int(math.pow(2, z)) - y - 1

                # insert tile object
                cur.execute(
                    "INSERT INTO tiles "
                    "(zoom_level, tile_column, tile_row, tile_data) "
                    "VALUES (?, ?, ?, ?);",
                    (z, x, tiley, bytes(contents)),
                )
                conn.commit()
                processed += 1
                print(f"TILE_PROCESSED: {processed}/{total_tiles}", flush=True)
        finally:
            conn.close()
            if hasattr(self, 'pool') and self.pool is not None:
                self.pool.close()
                self.pool.join()
        return None

def validate_tiff(filepath):
    if not os.path.exists(filepath):
        print(f"ERROR: File '{filepath}' does not exist.", file=sys.stderr, flush=True)
        return False
    try:
        with rasterio.open(filepath) as src:
            if not src.crs:
                print(f"ERROR: File '{os.path.basename(filepath)}' is missing spatial reference/projection information (CRS is None). Ensure the GeoTIFF is correctly projected.", file=sys.stderr, flush=True)
                return False
            if src.count < 1:
                print(f"ERROR: File '{os.path.basename(filepath)}' has no raster bands. Invalid pixel source.", file=sys.stderr, flush=True)
                return False
            
            # Read first band metadata to check if we can parse it
            dtype = src.dtypes[0]
            if 'int' not in dtype and 'float' not in dtype:
                print(f"ERROR: File '{os.path.basename(filepath)}' has unsupported pixel type '{dtype}'. Pixel format must be integer or float.", file=sys.stderr, flush=True)
                return False
    except Exception as e:
        print(f"ERROR: Failed to read TIFF file '{os.path.basename(filepath)}': {str(e)}", file=sys.stderr, flush=True)
        return False
    return True

def extract_mbtiles_to_xyz(mbtiles_path, target_dir):
    if not os.path.exists(mbtiles_path):
        raise FileNotFoundError(f"MBTiles database not found: {mbtiles_path}")
        
    os.makedirs(target_dir, exist_ok=True)
    conn = sqlite3.connect(mbtiles_path)
    cur = conn.cursor()
    
    # Get image format (default png)
    cur.execute("SELECT value FROM metadata WHERE name = 'format'")
    row = cur.fetchone()
    img_format = row[0] if row else "png"
    
    cur.execute("SELECT zoom_level, tile_column, tile_row, tile_data FROM tiles")
    tiles = cur.fetchall()
    
    total_extract = len(tiles)
    print(f"Extracting {total_extract} tiles to XYZ structure...", flush=True)
    
    for idx, (z, x, tms_y, tile_data) in enumerate(tiles):
        # Convert TMS coordinate to XYZ coordinate
        xyz_y = (1 << z) - 1 - tms_y
        
        # Folder z/x/
        z_x_dir = os.path.join(target_dir, str(z), str(x))
        os.makedirs(z_x_dir, exist_ok=True)
        
        # File y.extension
        tile_path = os.path.join(z_x_dir, f"{xyz_y}.{img_format}")
        with open(tile_path, "wb") as f:
            f.write(tile_data)
            
        if idx % max(1, total_extract // 20) == 0 or idx == total_extract - 1:
            print(f"Extraction progress: {idx + 1}/{total_extract} tiles written.", flush=True)
            
    conn.close()

def find_gdal_binary(binary_name, gdal_dir=None):
    if gdal_dir:
        # Check direct folder
        p1 = os.path.join(gdal_dir, f"{binary_name}.exe")
        p2 = os.path.join(gdal_dir, f"{binary_name}")
        # Check bin subfolder
        p3 = os.path.join(gdal_dir, "bin", f"{binary_name}.exe")
        p4 = os.path.join(gdal_dir, "bin", f"{binary_name}")
        for path in [p1, p2, p3, p4]:
            if os.path.exists(path):
                return path
    # Check in PATH
    resolved = shutil.which(binary_name)
    if resolved:
        return resolved
    return None

def main():
    parser = argparse.ArgumentParser(description="DEM2Tile Geospatial Processing Script")
    parser.add_argument("--min-zoom", type=int, required=True, help="Minimum Zoom Level")
    parser.add_argument("--max-zoom", type=int, required=True, help="Maximum Zoom Level")
    parser.add_argument("--format", choices=["mbtiles", "xyz"], required=True, help="Output Format")
    parser.add_argument("--output", required=True, help="Output target directory (for XYZ) or filepath (for MBTiles)")
    parser.add_argument("--gdal-dir", default="", help="Custom directory containing GDAL binaries (optional)")
    parser.add_argument("tiffs", nargs="+", help="Input GeoTIFF file paths")
    
    args = parser.parse_args()
    
    print("Validating input GeoTIFF files...", flush=True)
    for tif in args.tiffs:
        if not validate_tiff(tif):
            sys.exit(2)
            
    # Set up GDAL binary execution paths
    gdalbuildvrt_bin = find_gdal_binary("gdalbuildvrt", args.gdal_dir)
    gdalwarp_bin = find_gdal_binary("gdalwarp", args.gdal_dir)
                
    # Set up paths
    temp_dir = os.path.join(os.path.dirname(args.output) if args.format == "mbtiles" else args.output, "temp_workspace")
    os.makedirs(temp_dir, exist_ok=True)
    
    temp_vrt = os.path.join(temp_dir, "temp_dataset.vrt")
    temp_mbtiles = os.path.join(temp_dir, "temp_output.mbtiles")
    
    try:
        input_for_tiler = None
        
        if len(args.tiffs) > 1:
            # Multiple files: gdalbuildvrt is REQUIRED
            if not gdalbuildvrt_bin:
                print("ERROR: gdalbuildvrt is required for multiple files but was not found.", file=sys.stderr, flush=True)
                sys.exit(3)
                
            print("Compiling virtual raster dataset (VRT)...", flush=True)
            vrt_cmd = [gdalbuildvrt_bin, "-resolution", "highest", "-addalpha", temp_vrt] + args.tiffs
            result = subprocess.run(vrt_cmd, capture_output=True, text=True)
            if result.returncode != 0:
                print(f"ERROR: gdalbuildvrt failed with code {result.returncode}.", file=sys.stderr, flush=True)
                print(result.stderr, file=sys.stderr, flush=True)
                sys.exit(4)
            print("Virtual raster dataset compiled successfully.", flush=True)
            
            input_for_tiler = temp_vrt
            
            # Reproject VRT using gdalwarp if present
            if gdalwarp_bin:
                print("Reprojecting virtual raster to Web Mercator (EPSG:3857)...", flush=True)
                temp_warped_vrt = os.path.join(temp_dir, "temp_warped.vrt")
                warp_cmd = [gdalwarp_bin, "-t_srs", "EPSG:3857", "-r", "bilinear", "-of", "VRT", temp_vrt, temp_warped_vrt]
                result = subprocess.run(warp_cmd, capture_output=True, text=True)
                if result.returncode == 0:
                    input_for_tiler = temp_warped_vrt
                    print("Virtual raster reprojected successfully.", flush=True)
                else:
                    print(f"Warning: gdalwarp failed with code {result.returncode}. Proceeding with unprojected VRT.", file=sys.stderr, flush=True)
                    print(result.stderr, file=sys.stderr, flush=True)
            else:
                print("Warning: gdalwarp not found. Proceeding with unprojected VRT.", flush=True)
                
        else:
            # Single file
            input_for_tiler = args.tiffs[0]
            
            # Reproject single file using gdalwarp if present
            if gdalwarp_bin:
                print("Reprojecting single TIFF to Web Mercator (EPSG:3857)...", flush=True)
                temp_warped_vrt = os.path.join(temp_dir, "temp_warped.vrt")
                warp_cmd = [gdalwarp_bin, "-t_srs", "EPSG:3857", "-r", "bilinear", "-of", "VRT", args.tiffs[0], temp_warped_vrt]
                result = subprocess.run(warp_cmd, capture_output=True, text=True)
                if result.returncode == 0:
                    input_for_tiler = temp_warped_vrt
                    print("TIFF reprojected successfully.", flush=True)
                else:
                    print(f"Warning: gdalwarp failed with code {result.returncode}. Proceeding with original TIFF.", file=sys.stderr, flush=True)
                    print(result.stderr, file=sys.stderr, flush=True)
            else:
                print("GDAL not provided/found. Proceeding with direct generation on the original TIFF.", flush=True)
        
        # Step 2: Run ProgressRGBTiler to encode DEM to RGB
        print("Starting RGB matrix encoding engine (rio-rgbify)...", flush=True)
        
        # Industry standard terrain parameters: base_val = -10000.0, interval = 0.1
        with ProgressRGBTiler(
            inpath=input_for_tiler,
            outpath=temp_mbtiles,
            min_z=args.min_zoom,
            max_z=args.max_zoom,
            base_val=-10000.0,
            interval=0.1,
            format="png"
        ) as tiler:
            tiler.run(processes=4)
            
        print("RGB matrix encoding completed.", flush=True)
        
        # Step 3: Handle output pathways
        if args.format == "mbtiles":
            print(f"Moving compiled MBTiles file to target destination: {args.output}", flush=True)
            if os.path.exists(args.output):
                os.remove(args.output)
            shutil.move(temp_mbtiles, args.output)
        else: # xyz
            print(f"Extracting tiles to XYZ tree structure in directory: {args.output}", flush=True)
            extract_mbtiles_to_xyz(temp_mbtiles, args.output)
            print("XYZ directory layout finalized.", flush=True)
            
    except Exception as e:
        print(f"ERROR: Spatial pipeline exception: {str(e)}", file=sys.stderr, flush=True)
        sys.exit(5)
    finally:
        # Cleanup temporary workspace
        print("Cleaning up temporary workspace files...", flush=True)
        if os.path.exists(temp_dir):
            try:
                shutil.rmtree(temp_dir)
            except Exception as e:
                print(f"Warning: Failed to clean up temp dir '{temp_dir}': {str(e)}", flush=True)
                
    print("Process finished successfully.", flush=True)

if __name__ == "__main__":
    main()
