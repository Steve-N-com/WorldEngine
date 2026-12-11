using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Ticket #89: a hash of everything a plan holds (each Layer's plan and the report), so a change
    /// that only makes planning faster can be shown to plan exactly the same. Reflection over public
    /// properties; the source datasets the plan carries for later Layers are inputs, not hashed.
    /// "fingerprint &lt;place&gt;" plans a recorded place at Everything with every Layer.
    /// </summary>
    internal static class PlanFingerprint
    {
        public static async Task<int> Place(string name, bool timing = false, double? timingLimit = null, string? expectedPath = null, bool streets = false)
        {
            TestPlace place = TestPlaces.All.Single(p => p.Name == name);
            string folder = TestPlaces.RecordingFolder(place);
            if (!Directory.Exists(Path.Combine(folder, "requests")))
            {
                Console.Error.WriteLine("No recording for " + name + " at " + folder);
                return 1;
            }
            string? catalogue = Environment.GetEnvironmentVariable("WORLDENGINE_CATALOGUE");
            double roadsSeconds = double.PositiveInfinity;
            Layer[] layers = streets ? new[] { Layer.Terrain, Layer.Water, Layer.Roads, Layer.Trees } : (Layer[])Enum.GetValues(typeof(Layer));
            var request = new ImportRequest(place.Latitude, place.Longitude, layers, place.MapSizeMetres)
            {
                RoadCatalogue = string.IsNullOrEmpty(catalogue)
                    ? (streets ? RoadsLayerTests.FixtureCatalogue() : RailTests.FixtureCatalogue()) : Roads.RoadCatalogue.Load(catalogue),
                DetailLevel = streets ? DetailLevel.Streets : DetailLevel.Everything,
                RoadRetryPause = TimeSpan.Zero,
                Log = timing ? line =>
                {
                    const string roads = "plan Roads: ";
                    if (line.StartsWith(roads, StringComparison.Ordinal))
                        roadsSeconds = double.Parse(line.Substring(roads.Length).Split(' ')[0], CultureInfo.InvariantCulture);
                    Console.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + line);
                } : null
            };
            var timer = System.Diagnostics.Stopwatch.StartNew();
            ImportResult result = await ImportPlanner.PlanAsync(request, new RecordedSourceData(folder), null, CancellationToken.None);
            double seconds = timer.Elapsed.TotalSeconds;
            Console.WriteLine(name + " planned in " + seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");
            if (result.Plan.Roads == null || result.Plan.Roads.Submissions.Count == 0)
            {
                Console.Error.WriteLine("No road pieces planned for " + name);
                return 1;
            }
            if (timing)
            {
                Console.WriteLine(result.Plan.Roads.Submissions.Count + " road pieces planned");
                if (timingLimit.HasValue && (streets ? seconds : roadsSeconds) >= timingLimit.Value) return 1;
                if (expectedPath == null) return 0;
            }

            var fingerprint = new List<string>();
            foreach (PropertyInfo p in typeof(ImportPlan).GetProperties().OrderBy(p => p.Name, StringComparer.Ordinal))
                fingerprint.Add(name + " " + p.Name + ": " + Of(p.GetValue(result.Plan)));
            foreach (LayerReport layer in result.Report.Layers)
                fingerprint.Add(name + " report " + layer.Layer + ": " + Of(layer));
            foreach (string line in fingerprint) Console.WriteLine(line);
            if (expectedPath == null) return 0;
            string[] expected = File.ReadAllLines(expectedPath).Where(line => !line.StartsWith(name + " planned in ", StringComparison.Ordinal)).ToArray();
            if (fingerprint.SequenceEqual(expected)) return 0;
            Console.Error.WriteLine("Plan differs from " + expectedPath);
            return 1;
        }

        public static string Of(object? value)
        {
            using (var sha = SHA256.Create())
            {
                var w = new Writer(sha);
                w.Write(value, 0);
                w.Flush();
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return string.Concat(sha.Hash!.Take(8).Select(b => b.ToString("x2", CultureInfo.InvariantCulture))) + " (" + w.Count.ToString(CultureInfo.InvariantCulture) + " values)";
            }
        }

        private sealed class Writer
        {
            private readonly SHA256 _sha;
            private readonly StringBuilder _text = new StringBuilder();
            private readonly HashSet<object> _path = new HashSet<object>(ReferenceEqualityComparer.Instance);
            public long Count;

            public Writer(SHA256 sha) { _sha = sha; }

            public void Flush()
            {
                byte[] bytes = Encoding.UTF8.GetBytes(_text.ToString());
                _sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
                _text.Clear();
            }

            private void Token(string s)
            {
                _text.Append(s).Append('\u001f');
                Count++;
                if (_text.Length > 1 << 20) Flush();
            }

            public void Write(object? value, int depth)
            {
                if (value == null) { Token("null"); return; }
                Type type = value.GetType();
                switch (value)
                {
                    case string s: Token("s:" + s); return;
                    case double d: Token("d:" + d.ToString("R", CultureInfo.InvariantCulture)); return;
                    case float f: Token("f:" + f.ToString("R", CultureInfo.InvariantCulture)); return;
                    case IFormattable when type.IsPrimitive || type.IsEnum || value is decimal: Token(type.Name + ":" + Convert.ToString(value, CultureInfo.InvariantCulture)); return;
                    case bool b: Token(b ? "true" : "false"); return;
                    case char c: Token("c:" + c); return;
                    case Delegate: Token("delegate"); return;
                    case Type t: Token("type:" + t.FullName); return;
                }
                if (type.IsArray && type.GetElementType()!.IsPrimitive)
                {
                    var array = (Array)value;
                    int size = System.Runtime.InteropServices.Marshal.SizeOf(type.GetElementType()!);
                    var bytes = new byte[array.Length * size];
                    Buffer.BlockCopy(array, 0, bytes, 0, bytes.Length);
                    Flush();
                    _sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
                    Token("array:" + array.Length.ToString(CultureInfo.InvariantCulture));
                    return;
                }
                if (depth > 40) { Token("deep"); return; }
                if (!type.IsValueType && !_path.Add(value)) { Token("cycle"); return; }
                try
                {
                    if (value is IEnumerable list)
                    {
                        Token("[");
                        foreach (object? item in list) Write(item, depth + 1);
                        Token("]");
                        return;
                    }
                    Token("{" + type.Name);
                    foreach (PropertyInfo p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0).OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        // Inputs carried for later Layers.
                        if (p.PropertyType.Name == "TransportDataset") continue;
                        Token(p.Name);
                        Write(p.GetValue(value), depth + 1);
                    }
                    if (value is TreesPlan trees)
                    {
                        Token("Tree placements");
                        for (int i = 0; i < trees.Count; i++)
                        {
                            Write(trees.X(i), depth + 1);
                            Write(trees.Z(i), depth + 1);
                            Write(trees.Seed(i), depth + 1);
                            Write(trees.Origin(i), depth + 1);
                            Write(trees.Class(i), depth + 1);
                            Write(trees.MappedGenus(i), depth + 1);
                            Write(trees.MappedSourceId(i), depth + 1);
                        }
                    }
                    Token("}");
                }
                finally { if (!type.IsValueType) _path.Remove(value); }
            }
        }

        private sealed class ReferenceEqualityComparer : IEqualityComparer<object>
        {
            public static readonly ReferenceEqualityComparer Instance = new ReferenceEqualityComparer();
            public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        }
    }
}
