using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The last check of the Roads Layer: planned pieces stacked over one another with less height
    /// between their surfaces than the game allows, and the model of the game's rule that
    /// <see cref="DeckClearance"/> plans with.
    /// </summary>
    /// <remarks>
    /// The game's rule (Game.Net.ValidationHelpers.CheckOverlap and Intersect, NetUtils.GetCollisionMask,
    /// Game.Prefabs.NetCompositionHelpers.GetElevationFlags; Game.dll 1.6.4f1, read with ilspycmd):
    /// <list type="bullet">
    /// <item>The game compares edge and endpoint-node outlines where they overlap, each outline
    /// extended up and down by its composition's height range. Their outlines need not cross at their
    /// centre lines: a deck running along above a street overlaps it the whole way.</item>
    /// <item>Where the boxes meet, the error is "not enough clearance" only when the upper edge is
    /// elevated and, at every place they meet, its surface stands at least the deck's height range
    /// minimum (2 m) over the lower surface; anywhere less is an overlap (which the Import switches
    /// off). So the game wants the lower range's maximum less the deck range's minimum (5 - (-2) = 7 m
    /// for the roads the game ships) between the surfaces, wherever the outlines overlap.</item>
    /// <item>An edge is elevated when its start, its end or its middle stands 8 m or more over the
    /// ground (the largest of the three), not when all three do.</item>
    /// </list>
    /// </remarks>
    internal static class Clearance
    {
        /// <summary>Spacing of the samples compared along each piece.</summary>
        internal const double SampleMetres = 2d;

        /// <summary>The game marks a road elevated from this elevation on (NetCompositionHelpers, twice m_ElevationLimit).</summary>
        public const double ElevatedMetres = 8d;

        /// <summary>
        /// With the deck's height range unknown (older catalogues): below this the game reports two
        /// stacked roads as overlapping (switched off), not as short of clearance.
        /// </summary>
        public const double UnknownDeckMetres = 2d;

        /// <summary>
        /// With the height ranges unknown: what the game wants between the surfaces, as for every road
        /// type the game ships (ground and elevated maximum 5 m, elevated minimum -2 m).
        /// </summary>
        public const double UnknownNeedMetres = 7d;

        private const double CellMetres = 32d;

        /// <summary>Samples of overlapping road widths. This estimate uses centre curves and omits node geometry.</summary>
        internal sealed class Overlap
        {
            public Overlap(int a, int b) { A = a; B = b; }
            public int A { get; }
            public int B { get; }
            /// <summary>Per overlapping sample of A: its parameter on A, the nearest sample's on B, and the ground there.</summary>
            public List<(double Ta, double Tb, double X, double Z, double GroundA, double GroundB)> Samples { get; } = new List<(double, double, double, double, double, double)>();
        }

        /// <summary>The pairs of <paramref name="pieces"/> whose outlines overlap (see <see cref="Overlap"/>).</summary>
        internal static List<Overlap> Overlaps(IReadOnlyList<RoadSubmission> pieces, Func<RoadSubmission, double> width, Func<double, double, double> ground, int? focus = null,
            Func<int, bool>? anchor = null, Func<int, int, bool>? pairFilter = null, bool[]? changing = null)
        {
            anchor ??= i => pieces[i].Level > 0;
            bool[] anchors = Enumerable.Range(0, pieces.Count).Select(anchor).ToArray();
            var samples = new (double X, double Z, double T)[pieces.Count][];
            var grid = new Dictionary<(int, int), List<(int Piece, int Sample)>>();
            var halfWidths = pieces.Select(s => width(s) / 2).ToArray();
            double widestHalf = halfWidths.Length == 0 ? 0d : halfWidths.Max();
            var deckCells = new HashSet<(int, int)>();
            // In a move trial only pairs containing a changed road need checking.
            // Keep the original sample order even when the changed road comes second.
            foreach (RoadSubmission deck in pieces.Where((s, i) => changing?[i] ?? anchors[i]))
            {
                var (minX, maxX, minZ, maxZ) = Bounds(deck);
                for (int x = minX - 1; x <= maxX + 1; x++)
                    for (int z = minZ - 1; z <= maxZ + 1; z++) deckCells.Add((x, z));
            }
            for (int i = 0; i < pieces.Count; i++)
            {
                RoadSubmission s = pieces[i];
                if (!anchors[i] && s.Level < 0) continue;
                if (!(changing?[i] ?? anchors[i]) && !NearDeck(s)) continue;
                int n = Math.Max(2, (int)Math.Ceiling(RoadsFinish.LengthOf(s) / SampleMetres));
                samples[i] = new (double, double, double)[n + 1];
                for (int k = 0; k <= n; k++)
                {
                    double t = k / (double)n;
                    RoadPoint p = RoadsFinish.PointAt(s, t);
                    samples[i][k] = (p.X, p.Z, t);
                    var cell = (Cell(p.X), Cell(p.Z));
                    if (!grid.TryGetValue(cell, out var list)) grid.Add(cell, list = new List<(int, int)>());
                    list.Add((i, k));
                }
            }
            var pairs = new Dictionary<(int, int), Overlap>();
            var eligibility = new (int Anchor, bool Include)[pieces.Count];
            for (int i = 0; i < pieces.Count; i++)
            {
                RoadSubmission a = pieces[i];
                if (!anchors[i] || samples[i] == null) continue;
                // An earlier anchor has already checked this pair in the opposite direction.
                if (focus.HasValue && i > focus.Value && anchors[focus.Value]) continue;
                int anchorId = i + 1;
                double half = halfWidths[i];
                var best = new Dictionary<int, (double D, int K)>();
                foreach ((double x, double z, double t) in samples[i])
                {
                    best.Clear();
                    int cellX = Cell(x), cellZ = Cell(z);
                    // Skip neighbouring cells even the widest other road cannot reach.
                    // Keep the original traversal order and the individual distance test.
                    double radius = half + widestHalf + 1e-6;
                    int lastX = Math.Min(cellX + 1, Cell(x + radius)), lastZ = Math.Min(cellZ + 1, Cell(z + radius));
                    int firstZ = Math.Max(cellZ - 1, Cell(z - radius));
                    for (int cx = Math.Max(cellX - 1, Cell(x - radius)); cx <= lastX; cx++)
                        for (int cz = firstZ; cz <= lastZ; cz++)
                        {
                            if (!grid.TryGetValue((cx, cz), out var list)) continue;
                            foreach ((int j, int k) in list)
                            {
                                if (j == i || focus.HasValue && i != focus.Value && j != focus.Value) continue;
                                if (anchors[j] && j < i) continue;
                                if (changing != null && !changing[i] && !changing[j]) continue;
                                var q = samples[j][k];
                                double d2 = (x - q.X) * (x - q.X) + (z - q.Z) * (z - q.Z), reach = half + halfWidths[j];
                                if (d2 > reach * reach) continue;
                                if (eligibility[j].Anchor != anchorId)
                                    eligibility[j] = (anchorId, !Touch(a, pieces[j]) && pairFilter?.Invoke(i, j) != false);
                                if (!eligibility[j].Include) continue;
                                if (!best.TryGetValue(j, out var bb) || d2 < bb.D) best[j] = (d2, k);
                            }
                        }
                    foreach (var pair in best)
                    {
                        if (!pairs.TryGetValue((i, pair.Key), out Overlap? o)) pairs.Add((i, pair.Key), o = new Overlap(i, pair.Key));
                        var q = samples[pair.Key][pair.Value.K];
                        o.Samples.Add((t, q.T, x, z, ground(x, z), ground(q.X, q.Z)));
                    }
                }
            }
            return pairs.Values.ToList();

            // A cubic is contained by its control points. A ground road outside the cells
            // scanned by all decks cannot contribute any sample to the existing check.
            bool NearDeck(RoadSubmission s)
            {
                var (minX, maxX, minZ, maxZ) = Bounds(s);
                for (int x = minX; x <= maxX; x++)
                    for (int z = minZ; z <= maxZ; z++)
                        if (deckCells.Contains((x, z))) return true;
                return false;
            }

            static (int MinX, int MaxX, int MinZ, int MaxZ) Bounds(RoadSubmission s) => (
                Cell(Math.Min(Math.Min(s.Start.X, s.End.X), Math.Min(s.Control1.X, s.Control2.X))),
                Cell(Math.Max(Math.Max(s.Start.X, s.End.X), Math.Max(s.Control1.X, s.Control2.X))),
                Cell(Math.Min(Math.Min(s.Start.Z, s.End.Z), Math.Min(s.Control1.Z, s.Control2.Z))),
                Cell(Math.Max(Math.Max(s.Start.Z, s.End.Z), Math.Max(s.Control1.Z, s.Control2.Z))));
        }

        /// <summary>
        /// One pair under the game's rule, with each piece's surface height given: which piece is above,
        /// the least height between the surfaces where the outlines overlap, and what the game wants there.
        /// </summary>
        internal static (int Upper, int Lower, double Gap, RoadPoint At, double Need, double Bottom) Measure(Overlap o, Func<int, double, double, double> height,
            IReadOnlyList<RoadSubmission> pieces, IReadOnlyDictionary<string, RoadType> types, Func<int, bool> elevated, bool actualUpperRange = false)
        {
            double sum = 0;
            foreach (var s in o.Samples) sum += height(o.A, s.Ta, s.GroundA) - height(o.B, s.Tb, s.GroundB);
            bool aUp = sum >= 0;
            int upper = aUp ? o.A : o.B, lower = aUp ? o.B : o.A;
            double gap = double.PositiveInfinity;
            RoadPoint at = default;
            foreach (var s in o.Samples)
            {
                double g = (height(o.A, s.Ta, s.GroundA) - height(o.B, s.Tb, s.GroundB)) * (aUp ? 1 : -1);
                if (g < gap) { gap = g; at = new RoadPoint(s.X, s.Z); }
            }
            types.TryGetValue(pieces[upper].PrefabId, out RoadType? up);
            types.TryGetValue(pieces[lower].PrefabId, out RoadType? low);
            HeightRange? lowerRange = elevated(lower) ? low?.ElevatedHeight : low?.GroundHeight;
            HeightRange? deck = actualUpperRange && !elevated(upper) ? up?.GroundHeight : up?.ElevatedHeight;
            double need = lowerRange.HasValue && deck.HasValue ? lowerRange.Value.Max - deck.Value.Min : UnknownNeedMetres;
            double bottom = deck.HasValue ? -deck.Value.Min : UnknownDeckMetres;
            return (upper, lower, gap, at, need, bottom);
        }

        /// <summary>Whether the game builds a piece as elevated (its start, end or middle 8 m or more over the ground).</summary>
        internal static bool Elevated(RoadSubmission s, Func<double, double, double> ground)
        {
            if (s.Level <= 0) return false;
            RoadPoint mid = RoadsFinish.PointAt(s, 0.5);
            return Math.Max(Math.Max(s.StartElevationMetres, s.EndElevationMetres), s.HeightAt(0.5) - ground(mid.X, mid.Z)) >= ElevatedMetres - 1e-9;
        }

        public static IReadOnlyList<RoadClearanceConflict> Check(RoadsPlan plan, RoadCatalogue catalogue, Func<double, double, double>? ground, List<ReportEntry> report, IReadOnlyList<Overlap>? overlaps = null)
        {
            var types = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            IReadOnlyList<RoadSubmission> pieces = plan.Submissions;
            Func<double, double, double> g = ground ?? ((x, z) => 0d);
            double Width(RoadSubmission s) => types.TryGetValue(s.PrefabId, out RoadType? t) ? t.WidthMeters : 8d;
            var elevated = new bool[pieces.Count];
            for (int i = 0; i < pieces.Count; i++) elevated[i] = Elevated(pieces[i], g);
            double Height(int i, double t, double groundHere) => pieces[i].Level > 0 ? pieces[i].HeightAt(t) : groundHere;

            var conflicts = new List<RoadClearanceConflict>();
            foreach (Overlap o in overlaps ?? Overlaps(pieces, Width, g))
            {
                var m = Measure(o, Height, pieces, types, i => elevated[i]);
                // Only an elevated upper road is short of clearance; less than the bottom anywhere is an overlap.
                if (!elevated[m.Upper] || m.Gap < m.Bottom || m.Gap >= m.Need) continue;
                conflicts.Add(new RoadClearanceConflict(pieces[m.Upper], pieces[m.Lower], m.At, m.Gap, m.Need));
            }
            conflicts = conflicts.OrderBy(c => c.Upper.Feature, StringComparer.Ordinal).ThenBy(c => c.Lower.Feature, StringComparer.Ordinal).ThenBy(c => c.GapMetres).ToList();
            var notes = conflicts.GroupBy(c => c.Upper.Feature, StringComparer.Ordinal)
                .ToDictionary(gr => gr.Key, gr => gr.GroupBy(c => c.Lower.Feature, StringComparer.Ordinal).Select(l => l.OrderBy(c => c.GapMetres).First()).ToArray(), StringComparer.Ordinal);
            for (int i = 0; i < report.Count; i++)
            {
                ReportEntry e = report[i];
                if (e.Outcome == Outcome.Skipped || !notes.TryGetValue(e.Feature, out var list)) continue;
                // Crossings found too low by the bridge plan already say so.
                var news = list.Where(c => !e.Reason.Contains("over " + c.Lower.Feature + ",")).ToArray();
                if (news.Length == 0) continue;
                string note = string.Join("; ", news.Select(c => string.Format(CultureInfo.InvariantCulture, "{0} {1:0.0} m over {2}, less than the game's {3:0.0} m clearance", RoadsReport.StackedNote, c.GapMetres, c.Lower.Feature, c.ClearanceMetres)));
                report[i] = new ReportEntry(Outcome.Approximated, e.Feature, (e.Reason.Length > 0 ? e.Reason + "; " : string.Empty) + note, e.Count);
            }
            return conflicts;
        }

        private static int Cell(double v) => (int)Math.Floor(v / CellMetres);

        internal static bool Touch(RoadSubmission a, RoadSubmission b) =>
            a.StartEndpoint == b.StartEndpoint || a.StartEndpoint == b.EndEndpoint || a.EndEndpoint == b.StartEndpoint || a.EndEndpoint == b.EndEndpoint;
    }
}
