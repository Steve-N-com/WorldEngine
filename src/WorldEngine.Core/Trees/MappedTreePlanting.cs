using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Trees
{
    internal readonly struct MappedTreeSpot
    {
        public MappedTreeSpot(float x, float z, uint seed, StreetTrees.Feature feature)
        {
            X = x;
            Z = z;
            Seed = seed;
            SourceId = feature.SourceId;
            Genus = feature.Genus;
            Leaf = feature.Leaf != MappedLeaf.Unknown || !feature.Genus.HasValue
                ? feature.Leaf : SpeciesNames.IsConifer(feature.Genus.Value) ? MappedLeaf.Conifer : MappedLeaf.Broadleaf;
        }

        public float X { get; }
        public float Z { get; }
        public uint Seed { get; }
        public string SourceId { get; }
        public MappedLeaf Leaf { get; }
        public TreeGenus? Genus { get; }
    }

    internal static class MappedTreePlanting
    {
        private const double RowSpacingMetres = 8d;
        internal const double ScatterClearanceMetres = 3d;

        public static List<MappedTreeSpot> Plan(IReadOnlyList<StreetTrees.Feature> features, double mapWidth, int cap,
            IReadOnlyList<KeepClear> keepClear, List<ReportEntry> report, CancellationToken token)
        {
            double half = mapWidth / 2d;
            var spots = new List<MappedTreeSpot>();
            foreach (StreetTrees.Feature feature in features)
            {
                token.ThrowIfCancellationRequested();
                int first = spots.Count, index = 0;
                SortedSet<string>? skipped = null;
                foreach (RoadPoint point in feature.IsRow ? AlongRow(feature.Points) : feature.Points)
                {
                    token.ThrowIfCancellationRequested();
                    uint seed = TreeScatter.Mix(unchecked((uint)feature.Id ^ TreeScatter.Mix((uint)(feature.Id >> 32))
                        ^ TreeScatter.Mix((uint)index++ + (feature.IsRow ? 0x9E3779B9u : 0u))));
                    float x = (float)point.X, z = (float)point.Z;
                    if (Math.Abs(x) > half || Math.Abs(z) > half) Skip("outside the playable map");
                    else if (keepClear.FirstOrDefault(area => area.Contains(x, z)) is KeepClear blocked) Skip("kept clear of " + blocked.What);
                    else if (spots.Count == cap) Skip("over the density cap");
                    else spots.Add(new MappedTreeSpot(x, z, seed, feature));
                }
                if (index == 0) Skip("no usable tree row geometry");
                string limitations = skipped == null ? string.Empty : string.Join("; ", skipped);
                int planted = spots.Count - first;
                if (planted == 0)
                    report.Add(new ReportEntry(Outcome.Skipped, feature.SourceId, limitations));
                else if (feature.IsRow)
                {
                    string placements = planted == 1 ? "1 tree" : planted + " trees";
                    report.Add(new ReportEntry(Outcome.Approximated, feature.SourceId,
                        "mapped row represented by " + placements + " along its line"
                        + (skipped == null ? string.Empty : "; remaining spots " + limitations)));
                }
                else
                    report.Add(new ReportEntry(Outcome.Built, feature.SourceId, string.Empty));

                void Skip(string reason) => (skipped ??= new SortedSet<string>(StringComparer.Ordinal)).Add(reason);
            }
            return spots;
        }

        public static KeepClear ClearScatterAround(IReadOnlyList<MappedTreeSpot> spots) =>
            KeepClear.Corridors("mapped trees", spots.Select(spot =>
            {
                var at = new Cs2HorizontalCoordinate(spot.X, spot.Z);
                return ((IReadOnlyList<Cs2HorizontalCoordinate>)new[] { at, at }, ScatterClearanceMetres);
            }));

        private static IEnumerable<RoadPoint> AlongRow(IReadOnlyList<RoadPoint> line)
        {
            var lengths = new double[line.Count];
            for (int i = 1; i < line.Count; i++)
            {
                double dx = line[i].X - line[i - 1].X, dz = line[i].Z - line[i - 1].Z;
                lengths[i] = lengths[i - 1] + Math.Sqrt(dx * dx + dz * dz);
            }
            if (lengths.Length < 2 || lengths[lengths.Length - 1] <= 0d) yield break;
            double length = lengths[lengths.Length - 1];
            int count = Math.Max(1, (int)Math.Round(length / RowSpacingMetres));
            int end = 1;
            for (int i = 0; i < count; i++)
            {
                double distance = (i + 0.5d) * length / count;
                while (lengths[end] < distance) end++;
                RoadPoint a = line[end - 1], b = line[end];
                double t = (distance - lengths[end - 1]) / (lengths[end] - lengths[end - 1]);
                yield return new RoadPoint(a.X + (b.X - a.X) * t, a.Z + (b.Z - a.Z) * t);
            }
        }
    }
}
