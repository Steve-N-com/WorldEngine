using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Ground;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Diagnostic (ticket #97): plans a recorded place's ground paint and writes pictures of the
    /// planned splatmap (whole map and a full-resolution crop) in colours representing the paint slots,
    /// with blockiness measures and the Ground step time. Run with: ground-pictures place folder [--mapped-ground].
    /// </summary>
    internal static class GroundPictures
    {
        // Default looks: the game's grass where nothing is painted, then slots 1..4.
        private static readonly double[] Grass = { 96, 112, 50 };
        private static readonly double[][] SlotColours =
        {
            new double[] { 196, 176, 104 }, // 1 dry grass
            new double[] { 64, 56, 34 },    // 2 forest floor
            new double[] { 150, 116, 78 },  // 3 light dirt
            new double[] { 226, 208, 160 }  // 4 sand
        };

        private static readonly double[] Gravel = { 161, 156, 147 };

        public static async Task<int> Run(string name, string folder, bool previewMappedGroundPaint = false)
        {
            TestPlace place = new[] { TestPlaces.Davis, TestPlaces.SanFrancisco, TestPlaces.Innsbruck, TestPlaces.Amsterdam, TestPlaces.MountHoreb, TestPlaces.Yosemite, TestPlaces.Monaco, TestPlaces.RioTidalFlats }
                .Single(p => p.Name == name);
            ISourceData source = TestPlaces.OpenRecording(place) ?? throw new Exception("no recording of " + name);
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads, Layer.Ground }, place.MapSizeMetres)
            {
                RoadCatalogue = RailTests.FixtureCatalogue(), DetailLevel = DetailLevel.Everything, RoadRetryPause = TimeSpan.Zero,
                PreviewMappedGroundPaint = previewMappedGroundPaint
            };
            string groundTime = "plan Ground: ?";
            request.Log = line => { if (line.StartsWith("plan Ground", StringComparison.Ordinal)) groundTime = line; };
            var progress = new Timed();
            ImportResult result = await ImportPlanner.PlanAsync(request, source, progress, CancellationToken.None);
            GroundPlan ground = result.Plan.Ground ?? throw new Exception(name + " has no ground plan: " + TreesPlaceTests.Reasons(result));
            Directory.CreateDirectory(folder);

            int t = ground.Texels;
            WaterPlan? water = result.Plan.Water;
            const int whole = 2048;
            int step = t / whole;
            WritePng(Path.Combine(folder, name + "-whole.png"), whole, whole, (px, py) =>
            {
                // Average step x step texels; image row 0 is north.
                var sum = new double[3];
                for (int dy = 0; dy < step; dy++)
                    for (int dx = 0; dx < step; dx++)
                    {
                        double[] c = Colour(ground, t - 1 - (py * step + dy), px * step + dx);
                        sum[0] += c[0]; sum[1] += c[1]; sum[2] += c[2];
                    }
                double k = 1d / (step * step);
                double x = -ground.MapSizeMetres / 2 + (px + 0.5) * ground.MapSizeMetres / whole, z = ground.MapSizeMetres / 2 - (py + 0.5) * ground.MapSizeMetres / whole;
                if (water != null && water.IsWaterAt(x, z)) return new[] { 40.0, 80, 120 };
                return new[] { sum[0] * k, sum[1] * k, sum[2] * k };
            });
            // A 1024-texel (3.6 km) crop at full resolution, south-west of the centre where the farmland is.
            const int crop = 1024;
            int left = t / 2 - crop, top = t / 2 - crop / 2;
            WritePng(Path.Combine(folder, name + "-crop.png"), crop, crop, (px, py) =>
            {
                int row = t - 1 - (top + py), column = left + px;
                double x = -ground.MapSizeMetres / 2 + (column + 0.5) * ground.TexelMetres, z = -ground.MapSizeMetres / 2 + (row + 0.5) * ground.TexelMetres;
                if (water != null && water.IsWaterAt(x, z)) return new[] { 40.0, 80, 120 };
                return Colour(ground, row, column);
            });

            Console.WriteLine(name + ": " + Measures(ground) + "; " + groundTime + " (steps: "
                + string.Join(", ", progress.GroundSteps().Select(s => s.Item1 + " " + s.Item2.ToString("0.0", CultureInfo.InvariantCulture))) + ")");
            Console.WriteLine("  paint SHA-256: " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(ground.PackedTexels)));
            foreach (ReportEntry e in result.Report.Layers.Single(l => l.Layer == Layer.Ground).Entries) Console.WriteLine("  " + e.Outcome + " " + e.Feature + " [" + e.Count + "]: " + e.Reason);
            foreach (string note in result.Report.Layers.Single(l => l.Layer == Layer.Ground).Notes) Console.WriteLine("  note: " + note);
            return 0;
        }

        /// <summary>Blockiness: share of painted texels on a hard step, and the largest square of one exact paint value.</summary>
        internal static string Measures(GroundPlan ground)
        {
            (long painted, double hardShare, double square) = Blockiness(ground);
            return "painted texels " + painted.ToString("N0", CultureInfo.InvariantCulture) + ", on a hard step (>= 8 of 15 to a neighbour) "
                + (100 * hardShare).ToString("0.00", CultureInfo.InvariantCulture) + "%, largest square of one exact paint value "
                + square.ToString("0", CultureInfo.InvariantCulture) + " m, largest flat square (28 m blocks within half a step) "
                + LargestFlatSquareMetres(ground).ToString("0", CultureInfo.InvariantCulture) + " m";
        }

        /// <summary>
        /// The side, in metres, of the largest square of 8 x 8-texel blocks (28 m on a 14 km map) whose
        /// mean paint per slot is the same to half a step: flat-looking ground, whatever the dither.
        /// </summary>
        internal static double LargestFlatSquareMetres(GroundPlan ground)
        {
            const int block = 8;
            int t = ground.Texels, b = t / block;
            var keys = new int[b * b];
            Parallel.For(0, b, by =>
            {
                for (int bx = 0; bx < b; bx++)
                {
                    int key = 0;
                    for (int slot = 1; slot <= GroundPlan.Slots; slot++)
                    {
                        int sum = 0;
                        for (int y = by * block; y < (by + 1) * block; y++)
                            for (int x = bx * block; x < (bx + 1) * block; x++) sum += ground.TexelWeight(slot, y, x);
                        key = key * 32 + (int)Math.Round(2.0 * sum / (block * block));
                    }
                    keys[by * b + bx] = key;
                }
            });
            var run = new int[b];
            int best = 0;
            for (int y = 0; y < b; y++)
            {
                int diagonal = 0;
                for (int x = 0; x < b; x++)
                {
                    int i = y * b + x, above = run[x], value;
                    if (keys[i] == 0) value = 0;
                    else if (x == 0 || y == 0) value = 1;
                    else value = keys[i - 1] == keys[i] && keys[i - b] == keys[i] && keys[i - b - 1] == keys[i] ? 1 + Math.Min(diagonal, Math.Min(above, run[x - 1])) : 1;
                    diagonal = above;
                    run[x] = value;
                    best = Math.Max(best, value);
                }
            }
            return best * block * ground.TexelMetres;
        }

        /// <summary>Painted texels, the share of them on a hard step (8 or more of 15 to a neighbour in any slot), and the largest square of one exact painted value in metres.</summary>
        internal static (long Painted, double HardShare, double LargestSquareMetres) Blockiness(GroundPlan ground)
        {
            int t = ground.Texels;
            byte[] p = ground.PackedTexels;
            long painted = 0, hard = 0;
            var run = new int[t];
            int best = 0;
            for (int y = 0; y < t; y++)
            {
                int diagonal = 0;
                for (int x = 0; x < t; x++)
                {
                    int i = (y * t + x) * 2;
                    bool any = p[i] != 0 || p[i + 1] != 0;
                    if (any)
                    {
                        painted++;
                        if ((x + 1 < t && Step(p, i, i + 2) >= 8) || (y + 1 < t && Step(p, i, i + 2 * t) >= 8)
                            || (x > 0 && Step(p, i, i - 2) >= 8) || (y > 0 && Step(p, i, i - 2 * t) >= 8)) hard++;
                    }
                    // Largest square of one painted value (dynamic programming over rows).
                    int above = run[x];
                    int value;
                    if (!any) value = 0;
                    else if (x == 0 || y == 0) value = 1;
                    else
                    {
                        int j = i - 2, k = i - 2 * t, d = i - 2 * t - 2;
                        bool same = p[j] == p[i] && p[j + 1] == p[i + 1] && p[k] == p[i] && p[k + 1] == p[i + 1] && p[d] == p[i] && p[d + 1] == p[i + 1];
                        value = same ? 1 + Math.Min(diagonal, Math.Min(above, run[x - 1])) : 1;
                    }
                    diagonal = above;
                    run[x] = value;
                    if (value > best) best = value;
                }
            }
            return (painted, painted == 0 ? 0 : (double)hard / painted, best * ground.TexelMetres);
        }

        private static int Step(byte[] p, int a, int b) =>
            Math.Max(Math.Max(Math.Abs((p[a] & 15) - (p[b] & 15)), Math.Abs((p[a] >> 4) - (p[b] >> 4))),
                Math.Max(Math.Abs((p[a + 1] & 15) - (p[b + 1] & 15)), Math.Abs((p[a + 1] >> 4) - (p[b + 1] >> 4))));

        private static double[] Colour(GroundPlan ground, int rowFromSouth, int column)
        {
            double r = Grass[0], g = Grass[1], b = Grass[2];
            for (int slot = 1; slot <= GroundPlan.Slots; slot++)
            {
                double w = ground.TexelWeight(slot, rowFromSouth, column) / 15d;
                if (w <= 0) continue;
                double[] c = slot == GroundPaintTable.DirtSlot && ground.TerrainSet == TerrainSet.Alpine ? Gravel : SlotColours[slot - 1];
                r += (c[0] - r) * w; g += (c[1] - g) * w; b += (c[2] - b) * w;
            }
            return new[] { r, g, b };
        }

        internal static void WritePng(string path, int width, int height, Func<int, int, double[]> pixel)
        {
            var raw = new byte[height * (width * 3 + 1)];
            Parallel.For(0, height, y =>
            {
                int o = y * (width * 3 + 1);
                raw[o++] = 0;
                for (int x = 0; x < width; x++)
                {
                    double[] c = pixel(x, y);
                    raw[o++] = (byte)Math.Max(0, Math.Min(255, c[0])); raw[o++] = (byte)Math.Max(0, Math.Min(255, c[1])); raw[o++] = (byte)Math.Max(0, Math.Min(255, c[2]));
                }
            });
            using var file = File.Create(path);
            file.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
            var header = new byte[13];
            BigEndian(header, 0, width); BigEndian(header, 4, height);
            header[8] = 8; header[9] = 2;
            Chunk(file, "IHDR", header);
            using (var packed = new MemoryStream())
            {
                using (var z = new ZLibStream(packed, CompressionLevel.Fastest, true)) z.Write(raw, 0, raw.Length);
                Chunk(file, "IDAT", packed.ToArray());
            }
            Chunk(file, "IEND", new byte[0]);
        }

        private static void Chunk(Stream s, string type, byte[] data)
        {
            var length = new byte[4];
            BigEndian(length, 0, data.Length);
            s.Write(length);
            byte[] typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
            s.Write(typeBytes);
            s.Write(data);
            uint crc = Crc(Crc(0xFFFFFFFFu, typeBytes), data) ^ 0xFFFFFFFFu;
            var c = new byte[4];
            BigEndian(c, 0, (int)crc);
            s.Write(c);
        }

        private static uint Crc(uint crc, byte[] data)
        {
            foreach (byte b in data)
            {
                crc ^= b;
                for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            }
            return crc;
        }

        private static void BigEndian(byte[] b, int at, int v)
        {
            b[at] = (byte)(v >> 24); b[at + 1] = (byte)(v >> 16); b[at + 2] = (byte)(v >> 8); b[at + 3] = (byte)v;
        }

        /// <summary>Progress with a clock: the Ground step's time from its messages.</summary>
        private sealed class Timed : IProgress<string>
        {
            private readonly Stopwatch _clock = Stopwatch.StartNew();
            private readonly List<(string, double)> _lines = new List<(string, double)>();

            public void Report(string value) { lock (_lines) _lines.Add((value, _clock.Elapsed.TotalSeconds)); }

            public double GroundSeconds()
            {
                var steps = GroundSteps();
                return steps.Sum(s => s.Item2);
            }

            /// <summary>Each Ground message with the time until the next message.</summary>
            public List<(string, double)> GroundSteps()
            {
                var steps = new List<(string, double)>();
                lock (_lines)
                    for (int k = 0; k < _lines.Count; k++)
                        if (_lines[k].Item1.StartsWith("Ground: ", StringComparison.Ordinal) && !_lines[k].Item1.Contains("download"))
                            steps.Add((_lines[k].Item1.Substring(8), (k + 1 < _lines.Count ? _lines[k + 1].Item2 : _clock.Elapsed.TotalSeconds) - _lines[k].Item2));
                return steps;
            }
        }
    }
}
