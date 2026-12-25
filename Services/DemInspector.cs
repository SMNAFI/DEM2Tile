using OSGeo.GDAL;
using OSGeo.OSR;
using System.IO;

namespace DEM2Tile.Services
{
    public sealed class DemInspectionResult
    {
        public int FileCount { get; init; }
        public long TotalSizeBytes { get; init; }
        public bool HasValidGeoMetadata { get; init; }
        public bool HasMixedCrs { get; init; }
        public bool HasMultiBand { get; init; }
        public bool HasMissingCrs { get; init; }
        public string CrsSummary { get; init; } = "Unknown";
        public double West { get; init; }
        public double South { get; init; }
        public double East { get; init; }
        public double North { get; init; }
        public double ResolutionMeters { get; init; }
        public double? MinElevation { get; init; }
        public double? MaxElevation { get; init; }
        public string NoDataSummary { get; init; } = "None";
        public int RecommendedMaxZoom { get; init; } = 14;
        public string? WarningMessage { get; init; }
    }

    public static class DemInspector
    {
        private const double MaxMercatorLat = 85.05112878;
        private const double EarthCircumferenceMeters = 40075016.68557849;

        public static DemInspectionResult InspectFiles(IReadOnlyList<string> filePaths, int tileSize = 512)
        {
            if (filePaths == null || filePaths.Count == 0)
            {
                return new DemInspectionResult
                {
                    FileCount = 0,
                    HasValidGeoMetadata = false
                };
            }

            long totalBytes = 0;
            double west = double.PositiveInfinity;
            double south = double.PositiveInfinity;
            double east = double.NegativeInfinity;
            double north = double.NegativeInfinity;
            double finestResMeters = double.PositiveInfinity;
            double minElev = double.PositiveInfinity;
            double maxElev = double.NegativeInfinity;
            bool hasElevStats = false;

            var crsLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rawWkts = new HashSet<string>(StringComparer.Ordinal);
            var noDataValues = new HashSet<string>(StringComparer.Ordinal);
            bool hasMultiBand = false;
            bool hasMissingCrs = false;
            int validGeoCount = 0;

            using var wgs84 = new SpatialReference(string.Empty);
            wgs84.ImportFromEPSG(4326);
            wgs84.SetAxisMappingStrategy(AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);

            foreach (string path in filePaths)
            {
                if (File.Exists(path))
                {
                    try { totalBytes += new FileInfo(path).Length; } catch { }
                }

                try
                {
                    using Dataset? ds = Gdal.Open(path, Access.GA_ReadOnly);
                    if (ds == null) continue;

                    if (ds.RasterCount > 1)
                        hasMultiBand = true;

                    string projWkt = ds.GetProjectionRef() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(projWkt))
                    {
                        hasMissingCrs = true;
                        continue;
                    }

                    rawWkts.Add(projWkt);
                    using var srcSrs = new SpatialReference(projWkt);
                    srcSrs.SetAxisMappingStrategy(AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);

                    string crsLabel = FormatCrsLabel(srcSrs);
                    crsLabels.Add(crsLabel);

                    double[] gt = new double[6];
                    ds.GetGeoTransform(gt);

                    int width = ds.RasterXSize;
                    int height = ds.RasterYSize;

                    // Compute 4 corners in native SRS and transform to WGS84
                    double[][] corners =
                    {
                        new[] { gt[0], gt[3] },
                        new[] { gt[0] + width * gt[1], gt[3] + width * gt[4] },
                        new[] { gt[0] + height * gt[2], gt[3] + height * gt[5] },
                        new[] { gt[0] + width * gt[1] + height * gt[2], gt[3] + width * gt[4] + height * gt[5] }
                    };

                    using var ct = new CoordinateTransformation(srcSrs, wgs84);
                    double fileWest = double.PositiveInfinity, fileSouth = double.PositiveInfinity;
                    double fileEast = double.NegativeInfinity, fileNorth = double.NegativeInfinity;

                    foreach (var c in corners)
                    {
                        double[] pt = { c[0], c[1], 0.0 };
                        ct.TransformPoint(pt);
                        if (double.IsFinite(pt[0]) && double.IsFinite(pt[1]))
                        {
                            fileWest = Math.Min(fileWest, pt[0]);
                            fileEast = Math.Max(fileEast, pt[0]);
                            fileSouth = Math.Min(fileSouth, pt[1]);
                            fileNorth = Math.Max(fileNorth, pt[1]);
                        }
                    }

                    if (double.IsFinite(fileWest) && double.IsFinite(fileEast) &&
                        double.IsFinite(fileSouth) && double.IsFinite(fileNorth))
                    {
                        west = Math.Min(west, Math.Clamp(fileWest, -180.0, 180.0));
                        east = Math.Max(east, Math.Clamp(fileEast, -180.0, 180.0));
                        south = Math.Min(south, Math.Clamp(fileSouth, -MaxMercatorLat, MaxMercatorLat));
                        north = Math.Max(north, Math.Clamp(fileNorth, -MaxMercatorLat, MaxMercatorLat));
                        validGeoCount++;

                        // Estimate ground resolution in meters/pixel
                        double centerLat = (fileSouth + fileNorth) / 2.0;
                        double pxW = Math.Sqrt(gt[1] * gt[1] + gt[4] * gt[4]);
                        double pxH = Math.Sqrt(gt[2] * gt[2] + gt[5] * gt[5]);
                        double resMeters;
                        if (srcSrs.IsGeographic() != 0)
                        {
                            double cosLat = Math.Max(0.05, Math.Cos(centerLat * Math.PI / 180.0));
                            double mX = pxW * 111319.49 * cosLat;
                            double mY = pxH * 110574.0;
                            resMeters = Math.Min(mX, mY);
                        }
                        else
                        {
                            double linearUnit = srcSrs.GetLinearUnits();
                            if (linearUnit <= 0 || !double.IsFinite(linearUnit)) linearUnit = 1.0;
                            resMeters = Math.Min(pxW, pxH) * linearUnit;
                        }

                        if (resMeters > 0 && double.IsFinite(resMeters))
                            finestResMeters = Math.Min(finestResMeters, resMeters);
                    }

                    // Band 1 metadata: NoData and fast approximate elevation stats
                    if (ds.RasterCount >= 1)
                    {
                        using Band band = ds.GetRasterBand(1);
                        band.GetNoDataValue(out double nodata, out int hasNoData);
                        if (hasNoData != 0 && double.IsFinite(nodata))
                            noDataValues.Add(nodata.ToString("G6"));

                        try
                        {
                            if (band.GetStatistics(1, 1, out double bMin, out double bMax, out _, out _) == CPLErr.CE_None)
                            {
                                if (double.IsFinite(bMin) && double.IsFinite(bMax))
                                {
                                    minElev = Math.Min(minElev, bMin);
                                    maxElev = Math.Max(maxElev, bMax);
                                    hasElevStats = true;
                                }
                            }
                        }
                        catch
                        {
                            // Stats optional if raster has no valid pixels
                        }
                    }
                }
                catch
                {
                    // Skip unreadable file; validation will catch it at generation time
                }
            }

            bool hasValid = validGeoCount > 0 && double.IsFinite(west) && double.IsFinite(east);
            bool hasMixedCrs = crsLabels.Count > 1 || (crsLabels.Count == 0 && rawWkts.Count > 1);

            string crsSummary = hasMissingCrs && validGeoCount == 0
                ? "Missing CRS"
                : hasMixedCrs
                    ? $"Mixed ({crsLabels.Count} CRS)"
                    : crsLabels.FirstOrDefault() ?? "Unknown";

            int recommendedZoom = 14;
            if (hasValid && double.IsFinite(finestResMeters) && finestResMeters > 0)
            {
                double centerLat = (south + north) / 2.0;
                recommendedZoom = ComputeRecommendedMaxZoom(finestResMeters, centerLat, tileSize);
            }

            var warnings = new List<string>();
            if (hasMissingCrs) warnings.Add("One or more files lack CRS metadata");
            if (hasMixedCrs) warnings.Add("Mixed CRS (will auto-warp per file)");
            if (hasMultiBand) warnings.Add("Multi-band TIFF detected (band 1 used)");

            return new DemInspectionResult
            {
                FileCount = filePaths.Count,
                TotalSizeBytes = totalBytes,
                HasValidGeoMetadata = hasValid,
                HasMixedCrs = hasMixedCrs,
                HasMultiBand = hasMultiBand,
                HasMissingCrs = hasMissingCrs,
                CrsSummary = crsSummary,
                West = hasValid ? west : 0,
                South = hasValid ? south : 0,
                East = hasValid ? east : 0,
                North = hasValid ? north : 0,
                ResolutionMeters = double.IsFinite(finestResMeters) ? finestResMeters : 0,
                MinElevation = hasElevStats ? minElev : null,
                MaxElevation = hasElevStats ? maxElev : null,
                NoDataSummary = noDataValues.Count == 0 ? "None" : string.Join(", ", noDataValues.Take(3)),
                RecommendedMaxZoom = recommendedZoom,
                WarningMessage = warnings.Count > 0 ? string.Join(" • ", warnings) : null
            };
        }

        public static int ComputeRecommendedMaxZoom(double resolutionMetersPerPixel, double centerLatDegrees, int tileSize = 512)
        {
            if (resolutionMetersPerPixel <= 0 || !double.IsFinite(resolutionMetersPerPixel))
                return 14;

            double cosLat = Math.Max(0.05, Math.Cos(Math.Clamp(centerLatDegrees, -MaxMercatorLat, MaxMercatorLat) * Math.PI / 180.0));
            double baseMetersPerPixelZ0 = (EarthCircumferenceMeters * cosLat) / tileSize;
            double exactZoom = Math.Log2(baseMetersPerPixelZ0 / resolutionMetersPerPixel);
            return Math.Clamp((int)Math.Round(exactZoom), 0, 18);
        }

        public static long EstimateTileCount(double west, double south, double east, double north, int minZoom, int maxZoom)
        {
            if (minZoom > maxZoom || west >= east || south >= north)
                return 0;

            const double eps = 1e-10;
            double w = Math.Clamp(west + eps, -180.0, 180.0);
            double e = Math.Clamp(east - eps, -180.0, 180.0);
            double s = Math.Clamp(south + eps, -MaxMercatorLat, MaxMercatorLat);
            double n = Math.Clamp(north - eps, -MaxMercatorLat, MaxMercatorLat);

            long total = 0;
            for (int z = minZoom; z <= maxZoom; z++)
            {
                int maxIndex = (1 << z) - 1;
                int xMin = Math.Clamp(LonToTileX(w, z), 0, maxIndex);
                int xMax = Math.Clamp(LonToTileX(e, z), 0, maxIndex);
                int yMin = Math.Clamp(LatToTileY(n, z), 0, maxIndex);
                int yMax = Math.Clamp(LatToTileY(s, z), 0, maxIndex);

                long countX = Math.Max(0, (long)xMax - xMin + 1);
                long countY = Math.Max(0, (long)yMax - yMin + 1);
                total += countX * countY;
            }
            return total;
        }

        private static int LonToTileX(double lon, int z)
        {
            return (int)Math.Floor((lon + 180.0) / 360.0 * (1 << z));
        }

        private static int LatToTileY(double lat, int z)
        {
            double latRad = lat * Math.PI / 180.0;
            return (int)Math.Floor((1.0 - Math.Log(Math.Tan(latRad) + 1.0 / Math.Cos(latRad)) / Math.PI) / 2.0 * (1 << z));
        }

        private static string FormatCrsLabel(SpatialReference srs)
        {
            string? authName = srs.GetAuthorityName(null);
            string? authCode = srs.GetAuthorityCode(null);
            if (!string.IsNullOrWhiteSpace(authName) && !string.IsNullOrWhiteSpace(authCode))
                return $"{authName}:{authCode}";

            string? name = srs.IsProjected() != 0
                ? srs.GetAttrValue("PROJCS", 0)
                : srs.GetAttrValue("GEOGCS", 0);

            return string.IsNullOrWhiteSpace(name) ? "Custom CRS" : name;
        }
    }
}
