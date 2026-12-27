import argparse
import atexit
import io
import os
import shutil
import sqlite3
import sys
import time
import uuid
import warnings
from multiprocessing import Pool

# Narrow warning suppression for known noisy geospatial deprecations
warnings.filterwarnings("ignore", category=UserWarning, module="rasterio")
warnings.filterwarnings("ignore", category=DeprecationWarning, module="rio_rgbify")

try:
    import mercantile
    import numpy as np
    from PIL import Image
    import rasterio
    import rasterio.warp
    from rasterio import transform
    from rasterio.enums import Resampling
    from rasterio.warp import reproject

    # Monkeypatch transform_bounds to fix newer GDAL/rasterio incompatibility where densify_pts=0 fails
    _orig_transform_bounds = rasterio.warp.transform_bounds

    def _patched_transform_bounds(*args, **kwargs):
        if "densify_pts" in kwargs and kwargs["densify_pts"] is not None and kwargs["densify_pts"] < 2:
            kwargs["densify_pts"] = 21
        args_list = list(args)
        if len(args_list) > 6 and args_list[6] is not None and args_list[6] < 2:
            args_list[6] = 21
        return _orig_transform_bounds(*args_list, **kwargs)

    rasterio.warp.transform_bounds = _patched_transform_bounds

    from rio_rgbify.encoders import data_to_rgb
    from rio_rgbify.mbtiler import RGBTiler, _make_tiles
except ImportError as e:
    print(f"ERROR: Missing python package dependency: {e}", file=sys.stderr, flush=True)
    sys.exit(1)


RESAMPLING_MAP = {
    "bilinear": Resampling.bilinear,
    "cubic": Resampling.cubic,
    "cubicspline": Resampling.cubic_spline,
    "lanczos": Resampling.lanczos,
    "nearest": Resampling.nearest,
}

# Worker process globals (initialized once per worker via _safe_main_worker)
_worker_env = None
_worker_src = None
_worker_args = None


def _close_worker_src():
    """Close worker rasterio dataset and GDAL env cleanly before interpreter shutdown."""
    global _worker_env, _worker_src
    if _worker_src is not None:
        try:
            _worker_src.close()
        except Exception:
            pass
        _worker_src = None
    if _worker_env is not None:
        try:
            _worker_env.__exit__(None, None, None)
        except Exception:
            pass
        _worker_env = None


def _safe_main_worker(inpath, g_work_func, g_args):
    """Initialize rasterio dataset and encoding config in each worker process."""
    global _worker_env, _worker_src, _worker_args
    _worker_args = g_args
    _worker_env = rasterio.Env(GDAL_CACHEMAX=64)
    _worker_env.__enter__()
    _worker_src = rasterio.open(inpath)
    atexit.register(_close_worker_src)


def _encode_terrarium(data):
    """
    Encode 2D float elevation array (meters) to AWS/Mapzen Terrarium (3, H, W) uint8 RGB.
    Formula: elevation = (R * 256 + G + B / 256) - 32768
    """
    shifted = np.clip(data.astype(np.float64) + 32768.0, 0.0, 65535.99609375)
    floored = np.floor(shifted)
    r = np.floor(floored / 256.0).astype(np.uint8)
    g = (floored % 256.0).astype(np.uint8)
    b = np.floor((shifted - floored) * 256.0).astype(np.uint8)
    return np.stack([r, g, b], axis=0)


def _encode_tile_image(rgb_data, image_format):
    """Encode a (3, H, W) uint8 RGB array to lossless PNG or lossless WebP bytes via Pillow."""
    img = Image.fromarray(np.moveaxis(rgb_data, 0, 2), mode="RGB")
    with io.BytesIO() as buf:
        if image_format == "webp":
            img.save(buf, format="WEBP", lossless=True)
        else:
            img.save(buf, format="PNG")
        return buf.getvalue()


def _safe_tile_worker(tile):
    """
    Reproject a single Web Mercator tile from the open DEM source,
    optionally skip 100%-NoData tiles, clean/clamp NoData values,
    and encode to Terrain-RGB or Terrarium PNG/WebP bytes.
    """
    x, y, z = tile
    tile_size = _worker_args["tile_size"]
    encoding = _worker_args["encoding"]
    base_val = _worker_args["base_val"]
    interval = _worker_args["interval"]
    nodata_fill = _worker_args["nodata_fill"]
    skip_empty = _worker_args["skip_empty"]
    resampling = RESAMPLING_MAP.get(_worker_args["resampling"], Resampling.bilinear)
    image_format = _worker_args["image_format"]

    b = mercantile.xy_bounds(x, y, z)
    toaffine = transform.from_bounds(b.left, b.bottom, b.right, b.top, tile_size, tile_size)

    # Initialize buffer with NaN so pixels outside DEM bounds never contain random memory
    out = np.full((tile_size, tile_size), np.nan, dtype=np.float32)

    reproject_kwargs = {
        "dst_transform": toaffine,
        "dst_crs": "EPSG:3857",
        "dst_nodata": np.nan,
        "resampling": resampling,
        "warp_mem_limit": 64,
        "num_threads": 1,
    }
    if _worker_src.nodata is not None:
        reproject_kwargs["src_nodata"] = _worker_src.nodata

    reproject(rasterio.band(_worker_src, 1), out, **reproject_kwargs)

    invalid_mask = ~np.isfinite(out)
    if skip_empty and np.all(invalid_mask):
        return tile, None

    if np.any(invalid_mask):
        out[invalid_mask] = nodata_fill

    if encoding == "terrarium":
        rgb = _encode_terrarium(out)
    else:
        max_val = base_val + ((256**3) - 1) * interval
        np.clip(out, base_val, max_val, out=out)
        rgb = data_to_rgb(out, base_val, interval)

    return tile, _encode_tile_image(rgb, image_format)


class ProgressRGBTiler(RGBTiler):
    """
    High-performance Terrain-RGB / Terrarium tiler supporting:
    - Direct MBTiles output with WAL/batched commits, tile_index, and full MBTiles 1.3 metadata
    - Direct XYZ directory output without intermediate SQLite storage
    - Configurable encoding, tile size, resampling, NoData fill, and empty tile skipping
    - Safe multiprocessing teardown and throttled progress reporting
    """

    def __init__(
        self,
        inpath,
        outpath,
        min_z,
        max_z,
        interval=0.1,
        base_val=-10000.0,
        bounding_tile=None,
        format="png",
        output_mode="mbtiles",
        encoding="mapbox",
        tile_size=512,
        resampling="bilinear",
        nodata_fill=0.0,
        skip_empty=False,
        meta_name="",
        meta_description="",
        meta_attribution="",
        **kwargs,
    ):
        super().__init__(
            inpath=inpath,
            outpath=outpath,
            min_z=min_z,
            max_z=max_z,
            interval=interval,
            base_val=base_val,
            bounding_tile=bounding_tile,
            format=format,
            **kwargs,
        )
        self.output_mode = output_mode
        self.encoding = encoding
        self.meta_name = meta_name
        self.meta_description = meta_description
        self.meta_attribution = meta_attribution
        self.run_function = _safe_tile_worker
        self.global_args = {
            "encoding": encoding,
            "base_val": float(base_val),
            "interval": float(interval),
            "tile_size": int(tile_size),
            "resampling": resampling,
            "nodata_fill": float(nodata_fill),
            "skip_empty": bool(skip_empty),
            "image_format": self.image_format,
        }
        self.pool = None

    def _compute_wgs84_bounds(self, bbox, src_crs):
        west, south, east, north = rasterio.warp.transform_bounds(
            src_crs, "EPSG:4326", *bbox, densify_pts=21
        )
        west = max(-180.0, min(180.0, west))
        east = max(-180.0, min(180.0, east))
        south = max(-85.05112878, min(85.05112878, south))
        north = max(-85.05112878, min(85.05112878, north))
        return west, south, east, north

    def run(self, processes=4):
        with rasterio.open(self.inpath) as src:
            bbox = list(src.bounds)
            src_crs = src.crs
            overviews = src.overviews(1) if src.count >= 1 else []

        if overviews:
            print(f"Using GDAL overview pyramid levels: {overviews}", flush=True)

        if self.bounding_tile is None:
            tiles = list(_make_tiles(bbox, src_crs, self.min_z, self.max_z))
            wgs84_bounds = self._compute_wgs84_bounds(bbox, src_crs)
        else:
            constrained_bbox = list(mercantile.bounds(self.bounding_tile))
            tiles = list(_make_tiles(constrained_bbox, "EPSG:4326", self.min_z, self.max_z))
            wgs84_bounds = tuple(constrained_bbox)

        total_tiles = len(tiles)
        print(f"TOTAL_TILES: {total_tiles}", flush=True)

        if total_tiles == 0:
            raise RuntimeError(
                "No tiles intersect the input DEM extent for the selected zoom range."
            )

        if self.output_mode == "xyz":
            return self._run_xyz(tiles, total_tiles, processes)
        if self.output_mode == "pmtiles":
            return self._run_pmtiles(tiles, total_tiles, wgs84_bounds, processes)
        return self._run_mbtiles(tiles, total_tiles, wgs84_bounds, processes)

    def _create_pool(self, processes):
        if processes <= 1:
            from riomucho.single_process_pool import MockTub

            return MockTub(
                _safe_main_worker, (self.inpath, self.run_function, self.global_args)
            )
        return Pool(
            processes,
            _safe_main_worker,
            (self.inpath, self.run_function, self.global_args),
        )

    def _shutdown_pool(self, completed_cleanly):
        if self.pool is None:
            return
        try:
            if completed_cleanly:
                self.pool.close()
                self.pool.join()
            else:
                if hasattr(self.pool, "terminate"):
                    self.pool.terminate()
                else:
                    self.pool.close()
                self.pool.join()
        finally:
            self.pool = None

    def _run_xyz(self, tiles, total_tiles, processes):
        os.makedirs(self.outpath, exist_ok=True)
        self.pool = self._create_pool(processes)
        completed_cleanly = False
        created_dirs = set()
        last_report = 0.0
        skipped = 0
        written = 0

        try:
            processed = 0
            for tile, contents in self.pool.imap_unordered(self.run_function, tiles):
                if contents is None:
                    skipped += 1
                else:
                    x, y, z = tile
                    z_x_dir = os.path.join(self.outpath, str(z), str(x))
                    if z_x_dir not in created_dirs:
                        os.makedirs(z_x_dir, exist_ok=True)
                        created_dirs.add(z_x_dir)

                    tile_path = os.path.join(z_x_dir, f"{y}.{self.image_format}")
                    with open(tile_path, "wb") as f:
                        f.write(contents)
                    written += 1

                processed += 1
                now = time.monotonic()
                if processed == total_tiles or (now - last_report) >= 0.1:
                    print(f"TILE_PROCESSED: {processed}/{total_tiles}", flush=True)
                    last_report = now

            if skipped > 0:
                print(f"Written {written} tiles, skipped {skipped} empty (100% NoData) tiles.", flush=True)
            completed_cleanly = True
        finally:
            self._shutdown_pool(completed_cleanly)
        return None

    def _run_pmtiles(self, tiles, total_tiles, wgs84_bounds, processes):
        from pmtiles.tile import Compression, TileType, zxy_to_tileid
        from pmtiles.writer import write as pmtiles_write

        if os.path.exists(self.outpath):
            os.unlink(self.outpath)

        west, south, east, north = wgs84_bounds
        center_lon = (west + east) / 2.0
        center_lat = (south + north) / 2.0
        center_zoom = self.min_z

        name = self.meta_name.strip() if self.meta_name else os.path.splitext(os.path.basename(self.outpath))[0]
        description = (
            self.meta_description.strip()
            if self.meta_description
            else f"Terrain elevation tiles ({self.encoding}) generated by DEM2Tile"
        )
        attribution = self.meta_attribution.strip() if self.meta_attribution else ""

        self.pool = self._create_pool(processes)
        completed_cleanly = False
        skipped = 0
        written = 0
        last_report = 0.0

        try:
            with pmtiles_write(self.outpath) as writer:
                processed = 0
                for tile, contents in self.pool.imap_unordered(self.run_function, tiles):
                    if contents is None:
                        skipped += 1
                    else:
                        x, y, z = tile
                        writer.write_tile(zxy_to_tileid(z, x, y), contents)
                        written += 1

                    processed += 1
                    now = time.monotonic()
                    if processed == total_tiles or (now - last_report) >= 0.1:
                        print(f"TILE_PROCESSED: {processed}/{total_tiles}", flush=True)
                        last_report = now

                header = {
                    "tile_type": TileType.WEBP if self.image_format == "webp" else TileType.PNG,
                    "tile_compression": Compression.NONE,
                    "min_zoom": self.min_z,
                    "max_zoom": self.max_z,
                    "min_lon_e7": int(round(west * 1e7)),
                    "min_lat_e7": int(round(south * 1e7)),
                    "max_lon_e7": int(round(east * 1e7)),
                    "max_lat_e7": int(round(north * 1e7)),
                    "center_zoom": center_zoom,
                    "center_lon_e7": int(round(center_lon * 1e7)),
                    "center_lat_e7": int(round(center_lat * 1e7)),
                }
                metadata = {
                    "name": name,
                    "description": description,
                    "version": "1.0",
                    "type": "baselayer",
                    "format": self.image_format,
                    "encoding": self.encoding,
                }
                if attribution:
                    metadata["attribution"] = attribution

                writer.finalize(header, metadata)

            if skipped > 0:
                print(f"Written {written} tiles, skipped {skipped} empty (100% NoData) tiles.", flush=True)
            completed_cleanly = True
        finally:
            self._shutdown_pool(completed_cleanly)
        return None

    def _run_mbtiles(self, tiles, total_tiles, wgs84_bounds, processes):
        if os.path.exists(self.outpath):
            os.unlink(self.outpath)

        west, south, east, north = wgs84_bounds
        center_lon = (west + east) / 2.0
        center_lat = (south + north) / 2.0
        center_zoom = self.min_z

        name = self.meta_name.strip() if self.meta_name else os.path.splitext(os.path.basename(self.outpath))[0]
        description = (
            self.meta_description.strip()
            if self.meta_description
            else f"Terrain elevation tiles ({self.encoding}) generated by DEM2Tile"
        )
        attribution = self.meta_attribution.strip() if self.meta_attribution else ""

        conn = sqlite3.connect(self.outpath)
        completed_cleanly = False
        skipped = 0
        written = 0

        try:
            cur = conn.cursor()
            cur.execute("PRAGMA synchronous = OFF;")
            cur.execute("PRAGMA journal_mode = OFF;")
            cur.execute("PRAGMA temp_store = MEMORY;")
            cur.execute("PRAGMA cache_size = -32000;")

            cur.execute(
                "CREATE TABLE tiles "
                "(zoom_level integer, tile_column integer, "
                "tile_row integer, tile_data blob);"
            )
            cur.execute("CREATE TABLE metadata (name text, value text);")

            metadata_rows = [
                ("name", name),
                ("description", description),
                ("version", "1.0"),
                ("type", "baselayer"),
                ("format", self.image_format),
                ("encoding", self.encoding),
                ("bounds", f"{west:.6f},{south:.6f},{east:.6f},{north:.6f}"),
                ("center", f"{center_lon:.6f},{center_lat:.6f},{center_zoom}"),
                ("minzoom", str(self.min_z)),
                ("maxzoom", str(self.max_z)),
            ]
            if attribution:
                metadata_rows.append(("attribution", attribution))

            cur.executemany(
                "INSERT INTO metadata (name, value) VALUES (?, ?);",
                metadata_rows,
            )
            conn.commit()

            self.pool = self._create_pool(processes)
            processed = 0
            batch_size = 500
            last_report = 0.0

            for tile, contents in self.pool.imap_unordered(self.run_function, tiles):
                if contents is None:
                    skipped += 1
                else:
                    x, y, z = tile
                    # MBTiles uses TMS inverse-Y indexing
                    tiley = (1 << z) - 1 - y

                    cur.execute(
                        "INSERT INTO tiles "
                        "(zoom_level, tile_column, tile_row, tile_data) "
                        "VALUES (?, ?, ?, ?);",
                        (z, x, tiley, sqlite3.Binary(contents)),
                    )
                    written += 1

                    if written % batch_size == 0:
                        conn.commit()

                processed += 1
                now = time.monotonic()
                if processed == total_tiles or (now - last_report) >= 0.1:
                    print(f"TILE_PROCESSED: {processed}/{total_tiles}", flush=True)
                    last_report = now

            # Finalize unique tile index before moving the temp archive
            cur.execute(
                "CREATE UNIQUE INDEX tile_index "
                "ON tiles (zoom_level, tile_column, tile_row);"
            )
            conn.commit()

            if skipped > 0:
                print(f"Written {written} tiles, skipped {skipped} empty (100% NoData) tiles.", flush=True)
            completed_cleanly = True
        finally:
            conn.close()
            self._shutdown_pool(completed_cleanly)
        return None


def validate_tiff(filepath):
    if not os.path.exists(filepath):
        print(f"ERROR: File '{filepath}' does not exist.", file=sys.stderr, flush=True)
        return False
    try:
        with rasterio.open(filepath) as src:
            if not src.crs:
                print(
                    f"ERROR: File '{os.path.basename(filepath)}' is missing spatial reference/projection information (CRS is None). Ensure the GeoTIFF is correctly projected.",
                    file=sys.stderr,
                    flush=True,
                )
                return False
            if src.count < 1:
                print(
                    f"ERROR: File '{os.path.basename(filepath)}' has no raster bands. Invalid pixel source.",
                    file=sys.stderr,
                    flush=True,
                )
                return False
            if src.count > 1:
                print(
                    f"WARNING: File '{os.path.basename(filepath)}' has {src.count} bands; only band 1 will be encoded as elevation.",
                    flush=True,
                )

            dtype = src.dtypes[0]
            if "int" not in dtype and "float" not in dtype:
                print(
                    f"ERROR: File '{os.path.basename(filepath)}' has unsupported pixel type '{dtype}'. Pixel format must be integer or float.",
                    file=sys.stderr,
                    flush=True,
                )
                return False
    except Exception as e:
        print(
            f"ERROR: Failed to read TIFF file '{os.path.basename(filepath)}': {e}",
            file=sys.stderr,
            flush=True,
        )
        return False
    return True


def extract_mbtiles_to_xyz(mbtiles_path, target_dir):
    """Stream tiles from an existing MBTiles database to a /z/x/y directory tree without loading all blobs into RAM."""
    if not os.path.exists(mbtiles_path):
        raise FileNotFoundError(f"MBTiles database not found: {mbtiles_path}")

    os.makedirs(target_dir, exist_ok=True)
    conn = sqlite3.connect(mbtiles_path)
    try:
        cur = conn.cursor()

        cur.execute("SELECT value FROM metadata WHERE name = 'format'")
        row = cur.fetchone()
        img_format = row[0] if row else "png"

        cur.execute("SELECT COUNT(*) FROM tiles")
        total_extract = cur.fetchone()[0]
        print(f"Extracting {total_extract} tiles to XYZ structure...", flush=True)

        if total_extract == 0:
            return

        cur.execute("SELECT zoom_level, tile_column, tile_row, tile_data FROM tiles")
        created_dirs = set()
        step = max(1, total_extract // 20)

        for idx, (z, x, tms_y, tile_data) in enumerate(cur):
            xyz_y = (1 << z) - 1 - tms_y
            z_x_dir = os.path.join(target_dir, str(z), str(x))
            if z_x_dir not in created_dirs:
                os.makedirs(z_x_dir, exist_ok=True)
                created_dirs.add(z_x_dir)

            tile_path = os.path.join(z_x_dir, f"{xyz_y}.{img_format}")
            with open(tile_path, "wb") as f:
                f.write(tile_data)

            if idx % step == 0 or idx == total_extract - 1:
                print(
                    f"Extraction progress: {idx + 1}/{total_extract} tiles written.",
                    flush=True,
                )
    finally:
        conn.close()


def main():
    default_workers = max(1, (os.cpu_count() or 4) - 1)

    parser = argparse.ArgumentParser(description="DEM2Tile Geospatial Processing Script")
    parser.add_argument("--min-zoom", type=int, required=True, help="Minimum Zoom Level (0-22)")
    parser.add_argument("--max-zoom", type=int, required=True, help="Maximum Zoom Level (0-22)")
    parser.add_argument("--format", choices=["mbtiles", "pmtiles", "xyz"], required=True, help="Output Format")
    parser.add_argument("--output", required=True, help="Output target directory (for XYZ) or filepath (for MBTiles/PMTiles)")
    parser.add_argument("--workers", type=int, default=default_workers, help=f"Number of worker processes (default: {default_workers})")
    parser.add_argument("--encoding", choices=["mapbox", "terrarium", "custom"], default="mapbox", help="Elevation RGB encoding preset (default: mapbox)")
    parser.add_argument("--base-val", type=float, default=-10000.0, help="Custom base elevation value (default: -10000.0)")
    parser.add_argument("--interval", type=float, default=0.1, help="Custom elevation interval/precision (default: 0.1)")
    parser.add_argument("--tile-format", choices=["png", "webp"], default="png", help="Tile image format (default: png)")
    parser.add_argument("--tile-size", type=int, choices=[256, 512], default=512, help="Tile pixel dimensions (default: 512)")
    parser.add_argument("--resampling", choices=list(RESAMPLING_MAP.keys()), default="bilinear", help="Resampling method (default: bilinear)")
    parser.add_argument("--nodata-fill", type=float, default=0.0, help="Elevation value (meters) used for NoData pixels (default: 0.0)")
    parser.add_argument("--skip-empty", action="store_true", help="Skip writing tiles that are 100%% NoData")
    parser.add_argument("--meta-name", default="", help="Optional tileset name metadata")
    parser.add_argument("--meta-description", default="", help="Optional tileset description metadata")
    parser.add_argument("--meta-attribution", default="", help="Optional tileset attribution metadata")
    parser.add_argument("--temp-dir", default="", help="Optional parent directory for temporary staging files")
    parser.add_argument("tiff", help="Input pre-processed warped GeoTIFF/VRT path")

    args = parser.parse_args()

    if args.min_zoom < 0 or args.max_zoom > 22 or args.min_zoom > args.max_zoom:
        print(
            f"ERROR: Invalid zoom range ({args.min_zoom}..{args.max_zoom}). Must satisfy 0 <= min_zoom <= max_zoom <= 22.",
            file=sys.stderr,
            flush=True,
        )
        sys.exit(2)

    if args.workers < 1:
        print("ERROR: --workers must be >= 1.", file=sys.stderr, flush=True)
        sys.exit(2)

    if args.encoding == "custom" and args.interval <= 0:
        print("ERROR: --interval must be > 0 for custom encoding.", file=sys.stderr, flush=True)
        sys.exit(2)

    base_val = -10000.0 if args.encoding == "mapbox" else args.base_val
    interval = 0.1 if args.encoding == "mapbox" else args.interval

    print("Validating input GeoTIFF file...", flush=True)
    if not validate_tiff(args.tiff):
        sys.exit(2)

    temp_dir = None
    try:
        print(
            f"Starting RGB matrix encoding engine (encoding={args.encoding}, workers={args.workers}, tile={args.tile_size}px {args.tile_format}, resampling={args.resampling}, skip_empty={args.skip_empty})...",
            flush=True,
        )

        common_kwargs = dict(
            inpath=args.tiff,
            min_z=args.min_zoom,
            max_z=args.max_zoom,
            base_val=base_val,
            interval=interval,
            format=args.tile_format,
            encoding=args.encoding,
            tile_size=args.tile_size,
            resampling=args.resampling,
            nodata_fill=args.nodata_fill,
            skip_empty=args.skip_empty,
            meta_name=args.meta_name,
            meta_description=args.meta_description,
            meta_attribution=args.meta_attribution,
        )

        if args.format in ("mbtiles", "pmtiles"):
            out_parent = os.path.dirname(os.path.abspath(args.output))
            os.makedirs(out_parent, exist_ok=True)
            # Use os.makedirs instead of tempfile.mkdtemp so Windows inherits normal folder ACLs
            staging_root = os.path.abspath(args.temp_dir) if args.temp_dir else out_parent
            temp_dir = os.path.join(staging_root, f"dem2tile_py_{uuid.uuid4().hex[:12]}")
            os.makedirs(temp_dir, exist_ok=True)
            temp_archive = os.path.join(temp_dir, os.path.basename(args.output))

            with ProgressRGBTiler(outpath=temp_archive, output_mode=args.format, **common_kwargs) as tiler:
                tiler.run(processes=args.workers)

            print("RGB matrix encoding completed.", flush=True)
            print(f"Moving compiled {args.format.upper()} file to target destination: {args.output}", flush=True)
            os.replace(temp_archive, args.output)
        else:
            os.makedirs(args.output, exist_ok=True)
            with ProgressRGBTiler(outpath=args.output, output_mode="xyz", **common_kwargs) as tiler:
                tiler.run(processes=args.workers)

            print("RGB matrix encoding completed.", flush=True)
            print("XYZ directory layout finalized.", flush=True)

    except Exception as e:
        print(f"ERROR: Spatial pipeline exception: {e}", file=sys.stderr, flush=True)
        sys.exit(5)
    finally:
        if temp_dir and os.path.exists(temp_dir):
            print("Cleaning up temporary workspace files...", flush=True)
            try:
                shutil.rmtree(temp_dir)
            except Exception as e:
                print(f"Warning: Failed to clean up temp dir '{temp_dir}': {e}", flush=True)

    print("Process finished successfully.", flush=True)


if __name__ == "__main__":
    main()
