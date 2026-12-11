using System;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Water;

namespace WorldEngine.Core.Realism
{
    internal sealed partial class PlaceRealismScore
    {
        public const string SurfaceWaterVersion = "jrc-water-realism/1";
        public LayerRealismScore? SurfaceWater { get; private set; }

        private static async Task<LayerRealismScore> MeasureSurfaceWater(ImportResult result, MapCoordinateContext context,
            WaterMap? coast, ISourceData source, CancellationToken token)
        {
            var layer = new LayerRealismScore(0);
            int n = InteriorCells(context, WaterMetres);
            if (n <= 0)
            {
                layer.Omit(RealismStatus.NoComparableTruth, "no 10 m cells fit inside the playable interior");
                return layer;
            }
            if (coast == null)
            {
                layer.Omit(RealismStatus.SourceGap, "recorded OSM sea mask is unavailable");
                layer.Cells(0, 0, 0, checked(n * n), 0);
                return layer;
            }

            SurfaceWaterOccurrence occurrence;
            try
            {
                occurrence = await SurfaceWaterOccurrence.ReadAsync(context, source, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                layer.Omit(RealismStatus.SourceGap, "recorded JRC surface water is unavailable (" + ex.Message + ")");
                layer.Cells(0, 0, 0, checked(n * n), 0);
                return layer;
            }

            var samples = new byte[checked(n * n)];
            int ocean = 0, missing = 0, wet = 0, planned = 0, overlap = 0;
            WaterPlan? plan = result.Plan.Water;
            for (int row = 0; row < n; row++)
            {
                token.ThrowIfCancellationRequested();
                double z = Centre(n, row, WaterMetres);
                for (int col = 0; col < n; col++)
                {
                    int i = row * n + col;
                    if (coast.Classes[i] == WaterClass.Ocean)
                    {
                        samples[i] = 254;
                        ocean++;
                        continue;
                    }
                    double x = -Centre(n, col, WaterMetres);
                    Wgs84Coordinate point = context.CS2ToReal(new Cs2HorizontalCoordinate(x, z));
                    byte sample = occurrence.At(point.LatitudeDegrees, point.LongitudeDegrees);
                    samples[i] = sample;
                    if (sample == SurfaceWaterOccurrence.NoData)
                    {
                        missing++;
                        continue;
                    }

                    bool expected = sample >= SurfaceWaterOccurrence.WetThreshold;
                    bool actual = plan?.IsSeaAt(x, z) == true || (plan?.SeedDepthAt(x, z) ?? 0) > 0;
                    if (expected) wet++;
                    if (actual) planned++;
                    if (expected && actual) overlap++;
                }
            }

            int inland = samples.Length - ocean;
            int known = inland - missing;
            int union = wet + planned - overlap;
            layer.Metrics["known_sample_share"] = LayerRealismScore.Portion(known, inland);
            layer.Metrics["sea_excluded_cells"] = ocean;
            layer.Metrics["sea_excluded_share"] = LayerRealismScore.Portion(ocean, samples.Length);
            layer.Metrics["inland_truth_share"] = LayerRealismScore.Portion(wet, known);
            layer.Metrics["inland_truth_m2"] = wet * (double)(WaterMetres * WaterMetres);
            layer.Metrics["inland_planned_m2"] = planned * (double)(WaterMetres * WaterMetres);
            layer.Metrics["inland_iou"] = LayerRealismScore.Portion(overlap, union);
            layer.Metrics["inland_area_ratio"] = LayerRealismScore.Portion(planned, wet);
            layer.Cells(overlap, 0, 0, missing, union - overlap);
            layer.TruthHash = Hash(samples);
            layer.Notes.Add("Recorded OSM ocean cells define the excluded sea area. The independent JRC occurrence raster supplies water presence elsewhere.");
            layer.Notes.Add("The 30 m source can miss narrow streams and records historical water frequency. Only planned filled water contributes to overlap.");
            if (inland == 0)
                layer.Omit(RealismStatus.NoComparableTruth, "the playable interior is entirely mapped sea");
            else if (known == 0)
                layer.Omit(RealismStatus.SourceGap, "JRC occurrence has no samples outside mapped sea");
            else if (wet / (double)known < TinyShare)
                layer.Omit(RealismStatus.TinyTruth, "JRC occurrence water is under 0.5% of the observed inland area");
            layer.Score = LayerRealismScore.Portion(100d * overlap, union);
            return layer;
        }
    }
}
