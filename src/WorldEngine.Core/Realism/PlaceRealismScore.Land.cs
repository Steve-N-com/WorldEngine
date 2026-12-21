using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Ground;
using WorldEngine.Core.Import;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Realism
{
    internal sealed partial class PlaceRealismScore
    {
        private const int TreeMetres = 100;
        private const double WoodedFraction = 0.3;

        private async Task MeasureLand(ImportResult result, ImportRequest request, MapCoordinateContext context,
            ISourceData source, CancellationToken token)
        {
            WorldCover? cover = null;
            string failure = string.Empty;
            try
            {
                cover = await WorldCover.ReadAsync(context, source, null, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                failure = ex.Message;
            }

            if (request.Includes(Layer.Trees))
                MeasureTrees(_layers[Layer.Trees], result, request, context,
                    cover == null ? null : (x, z) => CoverAt(cover, context, x, z), Wooded, 0,
                    "ESA WorldCover", failure, token);
            if (request.Includes(Layer.Ground))
                await MeasureGround(_layers[Layer.Ground], result, context, source, cover, failure, token).ConfigureAwait(false);
        }

        private static async Task<LayerRealismScore> MeasureCanopy(ImportResult result, ImportRequest request,
            MapCoordinateContext context, ISourceData source, CancellationToken token)
        {
            var layer = new LayerRealismScore(0);
            CanopyHeight? canopy = null;
            string failure = string.Empty;
            try
            {
                canopy = await CanopyHeight.ReadAsync(context, source, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                failure = ex.Message;
            }

            MeasureTrees(layer, result, request, context, canopy == null ? null : HeightAt,
                height => height >= 5, CanopyHeight.NoData, "Meta/WRI CHMv2", failure, token);
            layer.Notes.Add("Canopy tallies p95 height of at least 5 m as tree presence per 10 m sample. Building or canopy-edge pixels can register as canopy.");

            return layer;

            byte HeightAt(double x, double z)
            {
                Wgs84Coordinate point = context.CS2ToReal(new Cs2HorizontalCoordinate(x, z));
                return canopy!.MetresAt(point.LatitudeDegrees, point.LongitudeDegrees);
            }
        }

        private static void MeasureTrees(LayerRealismScore layer, ImportResult result, ImportRequest request,
            MapCoordinateContext context, Func<double, double, byte>? sample, Func<byte, bool> isWooded,
            byte noData, string reference, string failure, CancellationToken token)
        {
            int n = InteriorCells(context, TreeMetres);
            if (n <= 0)
            {
                layer.Omit(RealismStatus.NoComparableTruth, "no 100 m cells fit inside the playable interior");
                return;
            }

            int cells = n * n;
            if (sample == null)
            {
                layer.Omit(RealismStatus.SourceGap, "recorded " + reference + " is unavailable (" + failure + ")");
                layer.Cells(0, 0, 0, cells, 0);
                return;
            }

            const int samplesPerSide = TreeMetres / WaterMetres;
            int samples = checked(n * samplesPerSide);
            var raster = new byte[checked(samples * samples)];
            var known = new int[cells];
            var wooded = new int[cells];
            for (int row = 0; row < samples; row++)
            {
                token.ThrowIfCancellationRequested();
                double z = Centre(samples, row, WaterMetres);
                for (int col = 0; col < samples; col++)
                {
                    double x = -Centre(samples, col, WaterMetres);
                    byte code = sample(x, z);
                    raster[row * samples + col] = code;
                    if (code == noData) continue;
                    int cell = row / samplesPerSide * n + col / samplesPerSide;
                    known[cell]++;
                    if (isWooded(code)) wooded[cell]++;
                }
            }
            layer.TruthHash = Hash(raster);

            TreesPlan? plan = result.Plan.Trees;
            ReportEntry? cap = Entries(result, Layer.Trees).FirstOrDefault(e => e.Outcome == Outcome.Skipped && e.Feature == "Trees over the density cap");
            int mapped = 0;
            for (int i = 0; i < (plan?.Count ?? 0); i++)
                if (plan!.Origin(i) == TreeOrigin.Mapped) mapped++;
            int scattered = (plan?.Count ?? 0) - mapped;
            int removed = cap?.Count ?? 0;
            double retained = removed == 0 ? 1 : scattered / (double)(scattered + removed);
            layer.Metrics["scatter_retained"] = retained;
            layer.Metrics["trees_omitted_by_cap"] = removed;
            if (cap != null) layer.Notes.Add("#97: density cap — " + cap.Reason);

            int knownSamples = known.Sum();
            int knownCells = known.Count(k => k > 0);
            layer.Metrics["known_sample_share"] = LayerRealismScore.Portion(knownSamples, raster.Length);
            layer.Metrics["truth_tree_fraction"] = LayerRealismScore.Portion(wooded.Sum(), knownSamples);
            if (knownCells == 0)
            {
                layer.Omit(RealismStatus.SourceGap, reference + " has no data inside the playable interior");
                layer.Cells(0, 0, 0, cells, 0);
                return;
            }
            if (retained == 0)
            {
                layer.Omit(RealismStatus.NoComparableTruth, "mapped trees used the entire density cap; no scatter remains to estimate cover");
                layer.Cells(0, 0, knownCells, cells - knownCells, 0);
                return;
            }

            double half = n * TreeMetres / 2d;
            double spacing = TreeScatter.Spacing(request.TreeDensity);
            double scatterArea = spacing * spacing / retained;
            double mappedArea = Math.PI * MappedTreePlanting.ScatterClearanceMetres * MappedTreePlanting.ScatterClearanceMetres;
            var area = new double[cells];
            int parkAdditions = 0, orchardAdditions = 0, mappedAdditions = 0;
            for (int i = 0; i < (plan?.Count ?? 0); i++)
            {
                double x = plan!.X(i), z = plan.Z(i);
                int row = (int)Math.Floor((half - z) / TreeMetres), col = (int)Math.Floor((half + x) / TreeMetres);
                if (row < 0 || col < 0 || row >= n || col >= n) continue;
                int cell = row * n + col;
                if (known[cell] == 0) continue;
                byte code = sample(x, z);
                if (code == noData) continue;
                TreeOrigin origin = plan.Origin(i);
                if (!isWooded(code))
                {
                    if (origin == TreeOrigin.Park) { parkAdditions++; continue; }
                    if (origin == TreeOrigin.Orchard) { orchardAdditions++; continue; }
                    if (origin == TreeOrigin.Mapped) { mappedAdditions++; continue; }
                }

                area[cell] += origin switch
                {
                    TreeOrigin.Park => scatterArea / TreeScatter.ParkShareAt(spacing),
                    TreeOrigin.Orchard => scatterArea / TreeScatter.OrchardShare,
                    TreeOrigin.Mapped => mappedArea,
                    _ => scatterArea / TreeScatter.TreeCoverShare
                };
            }

            double error = 0, sumTruth = 0, sumPlanned = 0, sumTruth2 = 0, sumPlanned2 = 0, sumProduct = 0;
            int matches = 0, bothWooded = 0, eitherWooded = 0;
            for (int i = 0; i < cells; i++)
            {
                if (known[i] == 0) continue;
                double expected = wooded[i] / (double)known[i];
                double actual = Math.Min(1, area[i] / (known[i] * WaterMetres * WaterMetres));
                error += Math.Abs(expected - actual);
                sumTruth += expected;
                sumPlanned += actual;
                sumTruth2 += expected * expected;
                sumPlanned2 += actual * actual;
                sumProduct += expected * actual;
                bool truthWooded = expected >= WoodedFraction, planWooded = actual >= WoodedFraction;
                if (truthWooded == planWooded) matches++;
                if (truthWooded && planWooded) bothWooded++;
                if (truthWooded || planWooded) eitherWooded++;
            }

            double truthVariance = sumTruth2 - sumTruth * sumTruth / knownCells;
            double planVariance = sumPlanned2 - sumPlanned * sumPlanned / knownCells;
            double denominator = Math.Sqrt(Math.Max(0, truthVariance) * Math.Max(0, planVariance));
            double meanError = error / knownCells;
            layer.Metrics["mean_absolute_error"] = meanError;
            layer.Metrics["pearson_correlation"] = denominator > 1e-10
                ? Math.Max(-1, Math.Min(1, (sumProduct - sumTruth * sumPlanned / knownCells) / denominator)) : (double?)null;
            layer.Metrics["wooded_cell_iou"] = LayerRealismScore.Portion(bothWooded, eitherWooded);
            layer.Metrics["park_additions"] = parkAdditions;
            layer.Metrics["orchard_additions"] = orchardAdditions;
            layer.Metrics["mapped_additions"] = mappedAdditions;
            layer.Cells(matches, 0, 0, cells - knownCells, knownCells - matches);
            layer.Notes.Add("Tree score uses mean absolute cover error. Cell counts use at least 30% cover to mark woodland. The density cap is corrected at the measured scatter-retention rate.");
            layer.Notes.Add("Mapped trees inside recorded cover represent the area kept clear for them in the scatter plan.");
            layer.Score = 100d * (1 - meanError);
            if (layer.Metrics["truth_tree_fraction"] < TinyShare)
                layer.Omit(RealismStatus.TinyTruth, "recorded tree cover is under 0.5% of the sampled area with data");
        }

        private enum CoarseGround : byte { NoData, OutsideScope, Crop, Grass, Bare, Built, Forest }

        private static async Task MeasureGround(LayerRealismScore layer, ImportResult result, MapCoordinateContext context,
            ISourceData source, WorldCover? cover, string coverFailure, CancellationToken token)
        {
            int n = GroundLayer.Resolution;
            VectorTileLandcover? landuse = null;
            string landuseFailure = string.Empty;
            try
            {
                WaterLayer.VectorTileSet tiles = await WaterLayer.DownloadTiles(context, source, null, "Ground", "land use", token).ConfigureAwait(false);
                var mapped = new VectorTileLandcover(context, tiles.Zoom, n, previewMappedPaint: false);
                for (int i = 0; i < tiles.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    mapped.AddTile(tiles.X(i), tiles.Y(i), tiles.Bytes(i));
                }
                landuse = mapped;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                landuseFailure = ex.Message;
            }

            if (cover == null) layer.Notes.Add("ESA WorldCover source gap — " + coverFailure);
            if (landuse == null) layer.Notes.Add("OpenStreetMap land-use source gap — " + landuseFailure);
            double size = context.GeometryProfile.Cs2WidthMeters, step = size / n;
            int first = Math.Max(0, (int)Math.Ceiling(Drivability.Net.EdgeBandMetres / step - 0.5));
            int inner = n - 2 * first;
            if (inner <= 0)
            {
                layer.Omit(RealismStatus.NoComparableTruth, "no ground cells fit inside the playable interior");
                return;
            }

            var raster = new byte[inner * inner];
            var expectedCounts = new int[7];
            var matchCounts = new int[7];
            GroundPlan? plan = result.Plan.Ground;
            WaterPlan? water = result.Plan.Water;
            for (int row = first; row < n - first; row++)
            {
                token.ThrowIfCancellationRequested();
                double z = size / 2 - (row + 0.5) * step;
                for (int col = first; col < n - first; col++)
                {
                    double x = (col + 0.5) * step - size / 2;
                    GroundClass? mapped = landuse?.At(row, col);
                    CoarseGround expected = mapped != null ? GroundGroup(mapped.Value)
                        : WorldCoverGroup(cover == null ? (byte)0 : CoverAt(cover, context, x, z));
                    raster[(row - first) * inner + col - first] = (byte)expected;
                    expectedCounts[(int)expected]++;
                    if (expected <= CoarseGround.OutsideScope || plan == null) continue;
                    GroundClass kind = plan.ClassAtPoint(x, z);
                    CoarseGround actual = kind == GroundClass.None && water?.IsWaterAt(x, z) == true ? CoarseGround.OutsideScope
                        : kind == GroundClass.None && expected == CoarseGround.Built ? CoarseGround.Built
                        : GroundGroup(kind);
                    if (actual == expected) matchCounts[(int)expected]++;
                }
            }

            layer.TruthHash = cover == null && landuse == null ? null : Hash(raster);
            foreach (CoarseGround group in Enum.GetValues(typeof(CoarseGround)))
            {
                if (group <= CoarseGround.OutsideScope) continue;
                string name = group.ToString().ToLowerInvariant();
                layer.Metrics[name + "_truth_cells"] = expectedCounts[(int)group];
                layer.Metrics[name + "_matched_cells"] = matchCounts[(int)group];
                layer.Metrics[name + "_agreement"] = LayerRealismScore.Portion(matchCounts[(int)group], expectedCounts[(int)group]);
            }

            int gap = expectedCounts[(int)CoarseGround.NoData];
            int deferred = expectedCounts[(int)CoarseGround.OutsideScope];
            int comparable = raster.Length - gap - deferred;
            int matches = matchCounts.Sum();
            layer.Cells(matches, 0, deferred, gap, comparable - matches);
            layer.Metrics["cell_metres"] = step;
            layer.Metrics["class_agreement"] = LayerRealismScore.Portion(matches, comparable);
            layer.Notes.Add("#106: agreement measures the planned ground class. Built-up cells agree when left unpainted as intended or when the plan assigns Town paint.");
            layer.Notes.Add("#106: water, snow and wetland are outside the five scored ground classes.");
            layer.Score = LayerRealismScore.Portion(100d * matches, comparable);
            if (gap == raster.Length)
                layer.Omit(RealismStatus.SourceGap, "neither recorded land-use source supplies a ground class in the playable interior");
            else if (comparable < TinyShare * raster.Length)
                layer.Omit(RealismStatus.TinyTruth, "the five comparable recorded ground classes cover under 0.5% of the playable interior");
        }

        private static CoarseGround WorldCoverGroup(byte code) => code switch
        {
            10 => CoarseGround.Forest,
            20 or 30 => CoarseGround.Grass,
            40 => CoarseGround.Crop,
            50 => CoarseGround.Built,
            60 or 100 => CoarseGround.Bare,
            70 or 80 or 90 or 95 => CoarseGround.OutsideScope,
            _ => CoarseGround.NoData
        };

        private static CoarseGround GroundGroup(GroundClass kind) => kind switch
        {
            GroundClass.None or GroundClass.DryGrass => CoarseGround.Grass,
            GroundClass.Bare or GroundClass.Sand => CoarseGround.Bare,
            GroundClass.Town => CoarseGround.Built,
            GroundClass.ForestFloor => CoarseGround.Forest,
            _ => GroundPaintTable.IsFarmland(kind) ? CoarseGround.Crop : CoarseGround.OutsideScope
        };

        private static byte CoverAt(WorldCover cover, MapCoordinateContext context, double x, double z)
        {
            Wgs84Coordinate p = context.CS2ToReal(new Cs2HorizontalCoordinate(x, z));
            return cover.ClassAt(p.LatitudeDegrees, p.LongitudeDegrees);
        }

        private static bool Wooded(byte code) => code == WorldCover.TreeCover || code == WorldCover.Mangroves;
    }
}
