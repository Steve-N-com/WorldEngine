using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Aisle roads for the parking lots (the owner, 2026-12-06: lots in San Francisco and Isla Mujeres came out with
    /// stalls missing). A stall only works beside a built road, and every road of an Import goes to the game in one
    /// step, so the aisles a lot lacks are added to the roads' plan here, before anything else is planned on the roads:
    /// <para>
    /// the alleys already planned inside a lot are its aisles, whatever they are tagged; mapped aisles the roads left
    /// out are built; and the ground no aisle serves gets parallel aisles a stall module apart, along the lot's aisles
    /// (or its longest side). A drawn aisle ends in a junction where it meets a planned road, splitting that road
    /// when the junction is not near one of its ends, and every group of new aisles is joined to the nearest aisle or
    /// street by one straight piece. The new pieces are alleys, are named in the report as drawn by the mod, and
    /// with the lot's planned alleys they become the aisles its stalls are laid out on.
    /// </para>
    /// </summary>
    public static partial class ParkingAisles
    {
        /// <summary>How far a joining piece may run from a lot's aisle to another aisle or a street, in metres.</summary>
        public const double EntranceReach = 60d;
        /// <summary>A planned road running along a mapped aisle this close to it is that aisle, moved a little by the roads' own steps (metres).</summary>
        private const double AlongMetres = 8d;
        /// <summary>An aisle end this close to a planned road joins it there (metres).</summary>
        private const double JoinMetres = 3d;
        /// <summary>No aisle piece is shorter than this (metres).</summary>
        private const double MinimumPiece = 8d;
        /// <summary>A road is split for a join only when both parts stay this long; otherwise the join goes to its nearer end (metres).</summary>
        private const double MinimumHalf = 6d;
        /// <summary>A road crossing a drawn aisle at less than this angle runs along it rather than across it.</summary>
        private static readonly double SteepCos = Math.Cos(30d * Math.PI / 180d);

        /// <summary>The game's stall marking and alley, as measured by the Mod (2026-12-05/06): what a lot is drawn for.</summary>
        public static ParkingSpec GameSpec() => new ParkingSpec { StallWidth = 2.9d, StallDepth = 5.9d, AisleWidth = 6d, Overhang = 1d, RowOverlap = 0.6d };

        /// <summary>Adds the aisles to the plan; returns a line for the Roads Layer's notes.</summary>
        public static string Apply(RoadsPlan roads, ParkingAreas areas, RoadCatalogue catalogue, List<ReportEntry> report,
            Func<double, double, double>? ground = null, WaterPlan? water = null, double mapHalfWidth = double.PositiveInfinity, Action<string>? note = null)
        {
            if (roads == null) throw new ArgumentNullException(nameof(roads));
            if (areas == null) throw new ArgumentNullException(nameof(areas));
            if (catalogue == null) throw new ArgumentNullException(nameof(catalogue));
            var types = new Dictionary<string, RoadType>(StringComparer.Ordinal);
            foreach (RoadType t in catalogue.Types) types[t.PrefabId] = t;
            bool Plain(RoadType t) => !t.IsRoadBuilder && !t.OneWay && !t.Highway && !t.UpgradeOnly && t.BuildsOnGround;
            RoadType? aisle = catalogue.Types.Where(t => Plain(t) && RoadTypeFamilies.Of(t) == RoadTypeFamily.Alley).OrderBy(t => t.WidthMeters).FirstOrDefault()
                ?? catalogue.Types.Where(t => Plain(t) && RoadTypeFamilies.Of(t) == RoadTypeFamily.Street).OrderBy(t => t.WidthMeters).FirstOrDefault();
            if (aisle == null) return "Parking aisles: the game has no alley or small two-way road to draw them with, so lots without a built aisle stay without stalls";

            // Roads an aisle may join: on the ground, no highway, no bridge-only or special type, no tram street.
            bool Joinable(RoadSubmission s)
            {
                if (s.Level != 0 || s.TramTracks != RoadTramTracks.None || !types.TryGetValue(s.PrefabId, out RoadType? t) || t.Highway) return false;
                RoadTypeFamily family = RoadTypeFamilies.Of(t);
                return family == RoadTypeFamily.Street || family == RoadTypeFamily.Alley || family == RoadTypeFamily.Gravel;
            }
            bool IsAlley(RoadSubmission s) => s.Level == 0 && types.TryGetValue(s.PrefabId, out RoadType? t) && RoadTypeFamilies.Of(t) == RoadTypeFamily.Alley;
            var net = new Net(roads.Submissions, Joinable);
            Straighten(areas, roads.Submissions, net, IsAlley, types, GameShape.Nets(catalogue), ground ?? ((x, z) => 0d), water, mapHalfWidth, report, note);
            var added = new List<RoadSubmission>();
            ParkingSpec spec = GameSpec();
            // Drawn aisles a whole module apart: back-to-back rows share one back line (see ParkingLots.GridAisles).
            double module = spec.AisleWidth + 2d * spec.StallDepth, served = 0.75d * module;
            int lots = 0, fillPieces = 0, mappedPieces = 0, joinPieces = 0, unmappedLots = 0, noStreet = 0, alleyLots = 0, alleyMapped = 0;

            foreach (ParkingArea area in areas.Areas)
            {
                RoadPoint[] ring = Ring(area.Layout.Outline);
                if (ring.Length < 3) continue;
                bool hasMapped = area.Layout.Aisles.Any(a => a.Mapped);
                var lot = new Lot(area.WayId);

                // The alleys already planned inside the lot.
                List<RoadPoint[]> built = net.Inside(ring, IsAlley);

                // Mapped aisles the roads left out: built along their mapped course, joined where an end lies on a planned road.
                int mappedOwn = 0;
                foreach (IReadOnlyList<RoadPoint> line in area.MappedAisles)
                {
                    if (!line.Any(p => ParkingLots.Inside(ring, p)) || net.RunsAlong(line, AlongMetres)) continue;
                    var kept = new List<RoadPoint> { line[0] };
                    for (int i = 1; i + 1 < line.Count; i++)
                        if (Distance(kept[kept.Count - 1], line[i]) >= MinimumPiece && Distance(line[i], line[line.Count - 1]) >= MinimumPiece) kept.Add(line[i]);
                    kept.Add(line[line.Count - 1]);
                    if (Distance(kept[0], kept[kept.Count - 1]) < 1d && kept.Count == 2) continue;
                    int previous = -1;
                    for (int i = 0; i < kept.Count; i++)
                    {
                        int corner = -1;
                        if (i == 0 || i == kept.Count - 1)
                        {
                            (string Id, RoadPoint At)? joint = net.JoinAt(kept[i], JoinMetres, MinimumHalf);
                            if (joint != null) corner = lot.Joint(joint.Value.Id, joint.Value.At);
                        }
                        if (corner < 0) corner = lot.Corner(kept[i]);
                        if (previous >= 0 && lot.Add(previous, corner)) mappedOwn++;
                        previous = corner;
                    }
                }

                // The direction of the lot's aisles and one aisle's place across it, for the aisles drawn beside them.
                double? angle = null, anchor = null;
                {
                    var segments = new List<(RoadPoint A, RoadPoint B, double Inside)>();
                    foreach (RoadPoint[] line in built.Concat(lot.Lines()))
                        for (int i = 1; i < line.Length; i++)
                        {
                            double length = Distance(line[i - 1], line[i]);
                            if (length < 0.5d) continue;
                            int n = Math.Max(1, (int)Math.Ceiling(length / 2d)), inside = 0;
                            for (int k = 0; k < n; k++) if (ParkingLots.Inside(ring, Along(line[i - 1], line[i], (k + 0.5d) / n))) inside++;
                            if (inside != 0) segments.Add((line[i - 1], line[i], length * inside / n));
                        }
                    double total = segments.Sum(x => x.Inside);
                    if (total >= 10d)
                    {
                        double sx = 0d, sz = 0d;
                        foreach ((RoadPoint a, RoadPoint b, double inside) in segments) { double t = 4d * Math.Atan2(b.Z - a.Z, b.X - a.X); sx += inside * Math.Cos(t); sz += inside * Math.Sin(t); }
                        double axis = Math.Atan2(sz, sx) / 4d;
                        double Off(RoadPoint a, RoadPoint b, double of) => Math.Abs(Turn(Math.Atan2(b.Z - a.Z, b.X - a.X) - of, Math.PI));
                        double first = segments.Where(x => Off(x.A, x.B, axis) < 10d * Math.PI / 180d).Sum(x => x.Inside), second = segments.Where(x => Off(x.A, x.B, axis + Math.PI / 2d) < 10d * Math.PI / 180d).Sum(x => x.Inside);
                        double chosen = first >= second ? axis : axis + Math.PI / 2d;
                        if (Math.Max(first, second) >= 0.6d * total)
                        {
                            angle = chosen;
                            (RoadPoint A, RoadPoint B, double Inside) main = segments.Where(x => Off(x.A, x.B, chosen) < 5d * Math.PI / 180d).OrderByDescending(x => x.Inside).FirstOrDefault();
                            if (main.Inside > 0d) anchor = -Math.Sin(chosen) * (main.A.X + main.B.X) / 2d + Math.Cos(chosen) * (main.A.Z + main.B.Z) / 2d;
                        }
                    }
                }

                // Drawn aisles over the ground no aisle serves.
                int beforeFill = lot.Pieces.Count;
                foreach (ParkingAisle row in ParkingLots.GridAisles(ring, spec, angle, anchor).SelectMany(r => r))
                {
                    RoadPoint a = row.A, b = row.B;
                    double length = Distance(a, b);
                    if (length < MinimumPiece) continue;
                    double ux = (b.X - a.X) / length, uz = (b.Z - a.Z) / length;
                    // Along the aisle: where it is free, and the junctions that cut it.
                    int n = (int)Math.Ceiling(length / 2d);
                    var free = new bool[n + 1];
                    for (int i = 0; i <= n; i++)
                    {
                        RoadPoint p = Along(a, b, i / (double)n);
                        // Ground within reach of a road of any direction is served by it: an aisle drawn there would only cut its rows up.
                        free[i] = !net.RunsBeside(p, served, ux, uz, 0d) && !lot.RunsBeside(p, served, ux, uz, 0d);
                    }
                    var cuts = new List<(double S, bool Join)>();
                    foreach ((double s, bool steep, bool joinable) in net.Crossings(a, b, SteepCos))
                    {
                        if (!steep) continue;
                        cuts.Add((s * length, joinable));
                        // Nothing runs across a road it cannot join.
                        if (!joinable) for (int i = 0; i <= n; i++) if (Math.Abs(i * length / n - s * length) < MinimumPiece) free[i] = false;
                    }
                    foreach (double s in lot.Crossings(a, b, SteepCos)) cuts.Add((s * length, true));
                    cuts.Sort((x, y) => x.S.CompareTo(y.S));

                    int End((double S, bool Cut) stop)
                    {
                        var p = new RoadPoint(a.X + ux * stop.S, a.Z + uz * stop.S);
                        if (!stop.Cut) return lot.Corner(p);
                        int own = lot.JoinAt(p, 1.5d, MinimumHalf);
                        if (own >= 0) return own;
                        (string Id, RoadPoint At)? joint = net.JoinAt(p, 1.5d, MinimumHalf);
                        return joint != null ? lot.Joint(joint.Value.Id, joint.Value.At) : lot.Corner(p);
                    }

                    // Free stretches, cut at the junctions.
                    int from = -1;
                    for (int i = 0; i <= n + 1; i++)
                    {
                        if (i <= n && free[i]) { if (from < 0) from = i; continue; }
                        if (from < 0) continue;
                        double s0 = from * length / n, s1 = (i - 1) * length / n;
                        from = -1;
                        // A stretch that ends just short of a junction reaches it.
                        var stops = new List<(double S, bool Cut)> { (s0, false) };
                        foreach ((double S, bool Join) cut in cuts) if (cut.Join && cut.S <= s0 + 0.5d && cut.S >= s0 - served - 2d) stops[0] = (cut.S, true);
                        foreach ((double S, bool Join) cut in cuts) if (cut.Join && cut.S > s0 + 0.5d && cut.S < s1 - 0.5d) stops.Add((cut.S, true));
                        (double S, bool Cut) last = (s1, false);
                        foreach ((double S, bool Join) cut in cuts) if (cut.Join && cut.S >= s1 - 0.5d && cut.S <= s1 + served + 2d) { last = (cut.S, true); break; }
                        stops.Add(last);
                        for (int k = 1; k < stops.Count; k++)
                        {
                            if (stops[k].S - stops[k - 1].S < MinimumPiece) continue;
                            int c0 = End(stops[k - 1]), c1 = End(stops[k]);
                            if (c0 != c1 && Distance(lot.At[c0], lot.At[c1]) >= MinimumPiece) lot.Add(c0, c1);
                        }
                    }
                }
                int fillOwn = lot.Pieces.Count - beforeFill;

                // Every group of the lot's new pieces that touches no planned road is joined to the nearest other aisle or street.
                int joins = 0;
                bool lost = false;
                for (int guard = 0; guard < 200; guard++)
                {
                    int[] group = lot.Groups();
                    int open = -1;
                    foreach (int g in Enumerable.Range(0, lot.At.Count).Where(c => lot.Degree(c) > 0).Select(c => group[c]).Distinct().OrderBy(g => g))
                        if (!Enumerable.Range(0, lot.At.Count).Any(c => group[c] == g && lot.IsJoint(c))) { open = g; break; }
                    if (open < 0) break;
                    int bestCorner = -1; double best = double.MaxValue; Net.Hit? street = null; (int Piece, double F)? own = null;
                    foreach (bool endsOnly in new[] { true, false })
                    {
                        for (int c = 0; c < lot.At.Count; c++)
                        {
                            if (group[c] != open || lot.Degree(c) == 0 || endsOnly != (lot.Degree(c) == 1)) continue;
                            Net.Hit? hit = net.Nearest(lot.At[c], Math.Min(EntranceReach, best));
                            if (hit != null && hit.Value.Distance < best) { best = hit.Value.Distance; bestCorner = c; street = hit; own = null; }
                            (int Piece, double F, double Distance)? other = lot.Nearest(lot.At[c], Math.Min(EntranceReach, best), p => group[lot.Pieces[p].A] != open);
                            if (other != null && other.Value.Distance < best) { best = other.Value.Distance; bestCorner = c; own = (other.Value.Piece, other.Value.F); street = null; }
                        }
                        if (bestCorner >= 0) break;
                    }
                    if (bestCorner < 0)
                    {
                        // No aisle or street within reach: the group is not built.
                        lot.Pieces.RemoveAll(p => group[p.A] == open);
                        lost = true;
                        continue;
                    }
                    int target;
                    if (own != null) target = lot.Split(own.Value.Piece, own.Value.F, MinimumHalf);
                    else
                    {
                        (string joinId, RoadPoint joinAt) = net.Join(street!.Value, MinimumHalf);
                        target = lot.Joint(joinId, joinAt);
                    }
                    if (target == bestCorner) continue;
                    if (Distance(lot.At[bestCorner], lot.At[target]) < 4d && lot.Degree(bestCorner) == 1) lot.Merge(bestCorner, target);
                    else if (lot.Add(bestCorner, target)) joins++;
                }

                // The lot's aisles: the alleys planned inside it where the roads put them (service drives are mapped without the
                // aisle tag), joined back into lines past the junctions the roads split them at; the mapped aisles no planned alley
                // or new piece follows (where the roads built them as another type); and the new pieces.
                List<RoadPoint[]> drawnLines = lot.Lines().ToList();
                var lines = new List<IReadOnlyList<RoadPoint>>(Chain(built));
                foreach (IReadOnlyList<RoadPoint> line in area.MappedAisles)
                    if (line.Any(p => ParkingLots.Inside(ring, p)) && !Follows(line, built, AlongMetres) && !Follows(line, drawnLines, AlongMetres)) lines.Add(line);

                if (lot.Pieces.Count == 0)
                {
                    if (lost) noStreet++;
                    // Use a fresh layout when an aisle was straightened, even if no extra road was drawn.
                    if (built.Any(b => !Follows(b, area.MappedAisles, AlongMetres)) || built.Any(net.IsRefreshed))
                    {
                        area.UseAisles(lines, true);
                        if (!hasMapped && area.Layout.Skipped.Length == 0) alleyLots++;
                        if (hasMapped) alleyMapped++;
                    }
                    continue;
                }

                string featureName = "parking aisles in lot " + area.SourceId;
                int made = 0;
                foreach ((int a, int b) in lot.Pieces)
                {
                    RoadPoint from = lot.At[a], to = lot.At[b];
                    if (Distance(from, to) < 1d) continue;
                    var piece = new RoadSubmission(featureName, area.SourceId, "parking-aisle:" + area.WayId.ToString(CultureInfo.InvariantCulture) + ":" + made.ToString(CultureInfo.InvariantCulture),
                        aisle.PrefabId, lot.Id[a], lot.Id[b], from, Along(from, to, 1d / 3d), Along(from, to, 2d / 3d), to);
                    added.Add(piece);
                    net.Add(piece);
                    made++;
                }
                lines.AddRange(Chain(drawnLines));
                lots++; fillPieces += fillOwn; mappedPieces += mappedOwn; joinPieces += joins;
                if (!hasMapped) unmappedLots++;
                area.UseAisles(lines, true);
                report.Add(new ReportEntry(Outcome.Approximated, featureName,
                    (hasMapped ? "the mapped aisles do not reach all of this lot" : "no aisle is mapped inside this lot") + ", and a stall needs a road beside it: the mod built " + made + " alley pieces ("
                    + fillOwn + " drawn a stall module apart over the ground no aisle serves, " + mappedOwn + " along mapped aisles the roads had left out, " + joins + " joining them to the nearest aisle or street)", made));
            }

            if (added.Count != 0 || net.Splits != 0)
            {
                // The roads as split, in their places; the aisles after the last ground-level piece (raised and lowered pieces stay last).
                var result = new List<RoadSubmission>();
                foreach (RoadSubmission s in roads.Submissions) net.Parts(s, result);
                var aisles = new List<RoadSubmission>();
                foreach (RoadSubmission s in added) net.Parts(s, aisles);
                int raised = result.FindIndex(s => s.Level != 0);
                result.InsertRange(raised < 0 ? result.Count : raised, aisles);
                roads.Submissions = result;
            }
            string N(int v) => v.ToString("N0", CultureInfo.InvariantCulture);
            return "Parking aisles drawn by the mod: " + N(lots) + " lots got aisle roads (" + N(unmappedLots) + " of them have no mapped aisle): " + N(fillPieces)
                + " alley pieces drawn a stall module apart over ground no aisle serves, " + N(mappedPieces) + " along mapped aisles the roads had left out, " + N(joinPieces)
                + " joining them to the nearest aisle or street (at most " + EntranceReach.ToString("0", CultureInfo.InvariantCulture) + " m); " + N(net.Splits) + " planned roads split for a junction; "
                + N(alleyLots) + " more lots without a mapped aisle are laid out on the alleys planned inside them, " + N(alleyMapped)
                + " lots with mapped aisles also on the other alleys planned inside them; " + N(noStreet) + " lots have no aisle or street that near and stay without stalls";
        }

        private static RoadPoint[] Ring(IReadOnlyList<RoadPoint> outline)
        {
            var ring = new List<RoadPoint>();
            foreach (RoadPoint p in outline)
                if (ring.Count == 0 || Distance(ring[ring.Count - 1], p) > 1e-6) ring.Add(p);
            if (ring.Count > 1 && Distance(ring[0], ring[ring.Count - 1]) <= 1e-6) ring.RemoveAt(ring.Count - 1);
            return ring.ToArray();
        }

        /// <summary>
        /// Road pieces joined back into lines where one ends where another starts and runs on within a few degrees of it,
        /// so a row of stalls runs on past a junction the roads split it at.
        /// </summary>
        private static List<RoadPoint[]> Chain(List<RoadPoint[]> pieces)
        {
            var lines = pieces.Where(p => p.Length >= 2).Select(p => p.ToList()).ToList();
            double straight = Math.Cos(10d * Math.PI / 180d);
            double Cos(RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d)
            {
                double l1 = Distance(a, b), l2 = Distance(c, d);
                return l1 < 1e-6 || l2 < 1e-6 ? -1d : ((b.X - a.X) * (d.X - c.X) + (b.Z - a.Z) * (d.Z - c.Z)) / (l1 * l2);
            }
            for (bool joined = true; joined;)
            {
                joined = false;
                for (int i = 0; i < lines.Count && !joined; i++)
                    for (int j = 0; j < lines.Count && !joined; j++)
                    {
                        if (i == j) continue;
                        // Either piece turned round, so they meet end to start.
                        foreach (bool flipA in new[] { false, true })
                            foreach (bool flipB in new[] { false, true })
                            {
                                if (joined) break;
                                List<RoadPoint> a = flipA ? Enumerable.Reverse(lines[i]).ToList() : lines[i], c = flipB ? Enumerable.Reverse(lines[j]).ToList() : lines[j];
                                if (Distance(a[a.Count - 1], c[0]) > 0.05d || Cos(a[a.Count - 2], a[a.Count - 1], c[0], c[1]) < straight) continue;
                                lines[i] = a.Concat(c.Skip(1)).ToList();
                                lines.RemoveAt(j);
                                joined = true;
                            }
                    }
            }
            return lines.Select(l => l.ToArray()).ToList();
        }

        /// <summary>True when at least half of the line lies within the given distance of one of the others.</summary>
        private static bool Follows(IReadOnlyList<RoadPoint> line, IEnumerable<IReadOnlyList<RoadPoint>> others, double within)
        {
            int on = 0, all = 0;
            for (int i = 1; i < line.Count; i++)
            {
                double length = Distance(line[i - 1], line[i]);
                if (length < 0.5d) continue;
                int n = Math.Max(1, (int)Math.Ceiling(length / 4d));
                for (int k = 0; k < n; k++)
                {
                    all++;
                    RoadPoint p = Along(line[i - 1], line[i], (k + 0.5d) / n);
                    if (others.Any(o => Enumerable.Range(1, Math.Max(0, o.Count - 1)).Any(j => ToSegment(p, o[j - 1], o[j]).Distance <= within))) on++;
                }
            }
            return all != 0 && on * 2 >= all;
        }

        /// <summary>
        /// True when a built road carries one of a lot's mapped aisles: at least <paramref name="length"/> metres of it run
        /// within <paramref name="within"/> of an aisle and along it (within 15°). A road that joins the lot to a street
        /// leaves the lot, so its middle can lie outside the lot, past the end of the aisle it carries (Isla Mujeres,
        /// 2026-12-07: taken for a street, it made the lot's aisle 8 m wide and the lot held 224 stalls of 254).
        /// </summary>
        public static bool CarriesAisle(IReadOnlyList<RoadPoint> road, IEnumerable<ParkingAisle> aisles, double within, double length = 2d)
        {
            ParkingAisle[] mapped = aisles.Where(a => a.Mapped && Distance(a.A, a.B) >= 0.5d).ToArray();
            double cos = Math.Cos(15d * Math.PI / 180d), on = 0d;
            for (int i = 1; i < road.Count; i++)
            {
                double piece = Distance(road[i - 1], road[i]);
                if (piece < 1e-6) continue;
                double ux = (road[i].X - road[i - 1].X) / piece, uz = (road[i].Z - road[i - 1].Z) / piece;
                int n = Math.Max(1, (int)Math.Ceiling(piece));
                for (int k = 0; k < n; k++)
                {
                    RoadPoint p = Along(road[i - 1], road[i], (k + 0.5d) / n);
                    if (mapped.Any(a =>
                    {
                        double ax = a.B.X - a.A.X, az = a.B.Z - a.A.Z, al = Math.Sqrt(ax * ax + az * az);
                        return Math.Abs((ux * ax + uz * az) / al) >= cos && ToSegment(p, a.A, a.B).Distance <= within;
                    }))
                        on += piece / n;
                }
                if (on >= length) return true;
            }
            return false;
        }

        private static RoadPoint Along(RoadPoint a, RoadPoint b, double t) => new RoadPoint(a.X + (b.X - a.X) * t, a.Z + (b.Z - a.Z) * t);

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        private static double Turn(double angle, double period)
        {
            double d = angle - Math.Floor(angle / period) * period;
            return d > period / 2d ? d - period : d;
        }

        private static (double F, double Distance) ToSegment(RoadPoint p, RoadPoint a, RoadPoint b)
        {
            double dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
            double f = l2 > 0 ? Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2)) : 0;
            return (f, Distance(p, new RoadPoint(a.X + dx * f, a.Z + dz * f)));
        }

        /// <summary>Where segment a-b crosses segment c-d, as the share along a-b; NaN when they do not cross.</summary>
        private static double Cross(RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d)
        {
            double rx = b.X - a.X, rz = b.Z - a.Z, sx = d.X - c.X, sz = d.Z - c.Z, den = rx * sz - rz * sx;
            if (Math.Abs(den) < 1e-9) return double.NaN;
            double t = ((c.X - a.X) * sz - (c.Z - a.Z) * sx) / den, u = ((c.X - a.X) * rz - (c.Z - a.Z) * rx) / den;
            return t >= 0d && t <= 1d && u >= 0d && u <= 1d ? t : double.NaN;
        }

        /// <summary>The new aisle pieces of one lot while they are worked out: corners, straight pieces between them.</summary>
        private sealed class Lot
        {
            private readonly long _way;
            private readonly Dictionary<(long, long), int> _index = new Dictionary<(long, long), int>();
            private readonly HashSet<int> _joints = new HashSet<int>();
            public readonly List<RoadPoint> At = new List<RoadPoint>();
            public readonly List<string> Id = new List<string>();
            public readonly List<(int A, int B)> Pieces = new List<(int, int)>();

            public Lot(long way) { _way = way; }

            private static (long, long) Key(RoadPoint p) => ((long)Math.Round(p.X * 100d), (long)Math.Round(p.Z * 100d));

            /// <summary>The corner at a point; one corner per place.</summary>
            public int Corner(RoadPoint p)
            {
                if (_index.TryGetValue(Key(p), out int known)) return known;
                _index.Add(Key(p), At.Count);
                Id.Add("parking-aisle:" + _way.ToString(CultureInfo.InvariantCulture) + ":" + At.Count.ToString(CultureInfo.InvariantCulture));
                At.Add(p);
                return At.Count - 1;
            }

            /// <summary>The corner that is a joint of the planned roads.</summary>
            public int Joint(string id, RoadPoint at)
            {
                int known = Id.IndexOf(id);
                if (known < 0)
                {
                    known = At.Count;
                    Id.Add(id); At.Add(at);
                    _index[Key(at)] = known;
                }
                _joints.Add(known);
                return known;
            }

            public bool IsJoint(int corner) => _joints.Contains(corner);

            public int Degree(int corner) => Pieces.Count(p => p.A == corner || p.B == corner);

            public bool Add(int a, int b)
            {
                if (a == b || Pieces.Contains((a, b)) || Pieces.Contains((b, a))) return false;
                Pieces.Add((a, b));
                return true;
            }

            /// <summary>Corner a becomes corner b.</summary>
            public void Merge(int a, int b)
            {
                for (int i = Pieces.Count - 1; i >= 0; i--)
                {
                    (int x, int y) = Pieces[i];
                    if (x != a && y != a) continue;
                    (int, int) moved = (x == a ? b : x, y == a ? b : y);
                    Pieces.RemoveAt(i);
                    if (moved.Item1 != moved.Item2 && !Pieces.Contains(moved) && !Pieces.Contains((moved.Item2, moved.Item1))) Pieces.Insert(i, moved);
                }
            }

            public IEnumerable<RoadPoint[]> Lines() => Pieces.Select(p => new[] { At[p.A], At[p.B] });

            /// <summary>The group of joined pieces each corner belongs to.</summary>
            public int[] Groups()
            {
                int[] group = Enumerable.Range(0, At.Count).ToArray();
                int Find(int i) { while (group[i] != i) i = group[i] = group[group[i]]; return i; }
                foreach ((int a, int b) in Pieces) group[Find(a)] = Find(b);
                for (int i = 0; i < group.Length; i++) group[i] = Find(i);
                return group;
            }

            public (int Piece, double F, double Distance)? Nearest(RoadPoint p, double radius, Func<int, bool>? eligible = null)
            {
                (int, double, double)? best = null;
                for (int i = 0; i < Pieces.Count; i++)
                {
                    if (eligible != null && !eligible(i)) continue;
                    (double f, double d) = ToSegment(p, At[Pieces[i].A], At[Pieces[i].B]);
                    if (d <= radius && (best == null || d < best.Value.Item3)) best = (i, f, d);
                }
                return best;
            }

            /// <summary>A corner on the piece at the share given: its nearer end when that is close, else a new corner that splits it.</summary>
            public int Split(int piece, double f, double minimumHalf)
            {
                (int a, int b) = Pieces[piece];
                double length = Distance(At[a], At[b]);
                if (f * length < minimumHalf || (1d - f) * length < minimumHalf) return f < 0.5d ? a : b;
                int middle = Corner(Along(At[a], At[b], f));
                if (middle == a || middle == b) return middle;
                Pieces[piece] = (a, middle);
                Pieces.Add((middle, b));
                return middle;
            }

            /// <summary>The corner on one of the lot's pieces at the point, or -1 when none is that close.</summary>
            public int JoinAt(RoadPoint p, double radius, double minimumHalf)
            {
                (int Piece, double F, double Distance)? hit = Nearest(p, radius);
                return hit == null ? -1 : Split(hit.Value.Piece, hit.Value.F, minimumHalf);
            }

            public bool RunsBeside(RoadPoint p, double radius, double ux, double uz, double cos)
            {
                foreach ((int a, int b) in Pieces)
                {
                    double length = Distance(At[a], At[b]);
                    if (length < 1e-6 || Math.Abs(((At[b].X - At[a].X) * ux + (At[b].Z - At[a].Z) * uz) / length) < cos) continue;
                    if (ToSegment(p, At[a], At[b]).Distance <= radius) return true;
                }
                return false;
            }

            /// <summary>Where the lot's pieces cross a-b at a steep angle, as shares along it.</summary>
            public List<double> Crossings(RoadPoint a, RoadPoint b, double cos)
            {
                var found = new List<double>();
                double length = Distance(a, b), ux = (b.X - a.X) / length, uz = (b.Z - a.Z) / length;
                foreach ((int c, int d) in Pieces)
                {
                    double other = Distance(At[c], At[d]);
                    if (other < 1e-6 || Math.Abs(((At[d].X - At[c].X) * ux + (At[d].Z - At[c].Z) * uz) / other) >= cos) continue;
                    double s = Cross(a, b, At[c], At[d]);
                    if (!double.IsNaN(s)) found.Add(s);
                }
                return found;
            }
        }

        /// <summary>The planned road pieces, findable by place, with the splits made for junctions.</summary>
        private sealed class Net
        {
            private const double Cell = 64d;
            private readonly List<RoadSubmission> _pieces = new List<RoadSubmission>();
            private readonly HashSet<RoadPoint[]> _refreshed = new HashSet<RoadPoint[]>();
            private readonly Dictionary<RoadSubmission, int> _indices = new Dictionary<RoadSubmission, int>();
            private readonly List<bool> _live = new List<bool>();
            private readonly List<bool> _joinable = new List<bool>();
            private readonly List<RoadPoint[]> _chords = new List<RoadPoint[]>();
            private readonly Dictionary<(int, int), List<int>> _grid = new Dictionary<(int, int), List<int>>();
            private readonly Dictionary<RoadSubmission, RoadSubmission[]> _parts = new Dictionary<RoadSubmission, RoadSubmission[]>();
            private readonly Func<RoadSubmission, bool> _mayJoin;

            public Net(IEnumerable<RoadSubmission> pieces, Func<RoadSubmission, bool> mayJoin)
            {
                _mayJoin = mayJoin;
                foreach (RoadSubmission s in pieces) Add(s);
            }

            public int Splits { get; private set; }

            public readonly struct Hit
            {
                public Hit(int piece, double t, RoadPoint at, double distance) { Piece = piece; T = t; At = at; Distance = distance; }
                public int Piece { get; }
                public double T { get; }
                public RoadPoint At { get; }
                public double Distance { get; }
            }

            public void Add(RoadSubmission s)
            {
                int k = _pieces.Count;
                _indices[s] = k;
                _pieces.Add(s); _live.Add(true); _joinable.Add(_mayJoin(s)); _chords.Add(Array.Empty<RoadPoint>());
                Index(s, k);
            }

            public void Refresh(RoadSubmission s)
            {
                int k = _indices[s];
                Index(s, k);
                _refreshed.Add(_chords[k]);
            }

            private void Index(RoadSubmission s, int k)
            {
                int n = Math.Max(4, (int)Math.Ceiling(RoadsFinish.LengthOf(s) / 4d));
                var chord = new RoadPoint[n + 1];
                for (int i = 0; i <= n; i++) chord[i] = i == 0 ? s.Start : i == n ? s.End : RoadsFinish.PointAt(s, i / (double)n);
                _chords[k] = chord;
                double minX = chord.Min(p => p.X), maxX = chord.Max(p => p.X), minZ = chord.Min(p => p.Z), maxZ = chord.Max(p => p.Z);
                for (int x = CellOf(minX); x <= CellOf(maxX); x++)
                    for (int z = CellOf(minZ); z <= CellOf(maxZ); z++)
                    {
                        if (!_grid.TryGetValue((x, z), out List<int>? list)) _grid[(x, z)] = list = new List<int>();
                        list.Add(k);
                    }
            }

            public RoadPoint[] Chord(RoadSubmission road) => _chords[_indices[road]];

            public bool IsRefreshed(RoadPoint[] chord) => _refreshed.Contains(chord);

            private static int CellOf(double v) => (int)Math.Floor(v / Cell);

            private List<int> Near(double minX, double minZ, double maxX, double maxZ)
            {
                var seen = new HashSet<int>();
                var near = new List<int>();
                for (int x = CellOf(minX); x <= CellOf(maxX); x++)
                    for (int z = CellOf(minZ); z <= CellOf(maxZ); z++)
                    {
                        if (!_grid.TryGetValue((x, z), out List<int>? list)) continue;
                        foreach (int k in list) if (_live[k] && seen.Add(k)) near.Add(k);
                    }
                return near;
            }

            /// <summary>The closest point of a piece within the radius: of a piece an aisle may join, or of any piece.</summary>
            public Hit? Nearest(RoadPoint p, double radius, bool any = false)
            {
                Hit? best = null;
                foreach (int k in Near(p.X - radius, p.Z - radius, p.X + radius, p.Z + radius))
                {
                    if (!any && !_joinable[k]) continue;
                    RoadPoint[] chord = _chords[k];
                    for (int i = 1; i < chord.Length; i++)
                    {
                        (double f, double d) = ToSegment(p, chord[i - 1], chord[i]);
                        if (d > radius || best != null && d >= best.Value.Distance) continue;
                        double t = (i - 1 + f) / (chord.Length - 1);
                        best = new Hit(k, t, RoadsFinish.PointAt(_pieces[k], t), d);
                    }
                }
                return best;
            }

            /// <summary>True when a ground-level piece runs within the radius of the point, along the direction given.</summary>
            public bool RunsBeside(RoadPoint p, double radius, double ux, double uz, double cos)
            {
                foreach (int k in Near(p.X - radius, p.Z - radius, p.X + radius, p.Z + radius))
                {
                    if (_pieces[k].Level != 0) continue;
                    RoadPoint[] chord = _chords[k];
                    for (int i = 1; i < chord.Length; i++)
                    {
                        double length = Distance(chord[i - 1], chord[i]);
                        if (length < 1e-6 || Math.Abs(((chord[i].X - chord[i - 1].X) * ux + (chord[i].Z - chord[i - 1].Z) * uz) / length) < cos) continue;
                        if (ToSegment(p, chord[i - 1], chord[i]).Distance <= radius) return true;
                    }
                }
                return false;
            }

            /// <summary>Where ground-level pieces cross a-b: the share along it, whether the crossing is steep, and whether an aisle may join the piece.</summary>
            public List<(double S, bool Steep, bool Joinable)> Crossings(RoadPoint a, RoadPoint b, double cos)
            {
                var found = new List<(double, bool, bool)>();
                double length = Distance(a, b), ux = (b.X - a.X) / length, uz = (b.Z - a.Z) / length;
                foreach (int k in Near(Math.Min(a.X, b.X), Math.Min(a.Z, b.Z), Math.Max(a.X, b.X), Math.Max(a.Z, b.Z)))
                {
                    if (_pieces[k].Level != 0) continue;
                    RoadPoint[] chord = _chords[k];
                    for (int i = 1; i < chord.Length; i++)
                    {
                        double s = Cross(a, b, chord[i - 1], chord[i]);
                        if (double.IsNaN(s)) continue;
                        double other = Distance(chord[i - 1], chord[i]);
                        found.Add((s, Math.Abs(((chord[i].X - chord[i - 1].X) * ux + (chord[i].Z - chord[i - 1].Z) * uz) / other) < cos, _joinable[k]));
                    }
                }
                return found;
            }

            /// <summary>The pieces with a point inside the outline, as lines of points.</summary>
            public List<RoadPoint[]> Inside(RoadPoint[] ring, Func<RoadSubmission, bool> which) =>
                InsidePieces(ring, which).Select(x => x.Chord).ToList();

            public IEnumerable<(RoadSubmission Road, RoadPoint[] Chord)> InsidePieces(RoadPoint[] ring, Func<RoadSubmission, bool> which)
            {
                foreach (int k in Near(ring.Min(p => p.X), ring.Min(p => p.Z), ring.Max(p => p.X), ring.Max(p => p.Z)).OrderBy(k => k))
                    if (which(_pieces[k]) && _chords[k].Any(p => ParkingLots.Inside(ring, p))) yield return (_pieces[k], _chords[k]);
            }

            public IEnumerable<RoadSubmission> NearRoads(RoadPoint[] points, double reach) =>
                Near(points.Min(p => p.X) - reach, points.Min(p => p.Z) - reach, points.Max(p => p.X) + reach, points.Max(p => p.Z) + reach)
                    .Select(k => _pieces[k]);

            /// <summary>True when ground-level planned roads run along at least half of the line.</summary>
            public bool RunsAlong(IReadOnlyList<RoadPoint> line, double within)
            {
                int on = 0, all = 0;
                for (int i = 1; i < line.Count; i++)
                {
                    double length = Distance(line[i - 1], line[i]);
                    if (length < 0.5d) continue;
                    int n = Math.Max(1, (int)Math.Ceiling(length / 4d));
                    for (int k = 0; k < n; k++)
                    {
                        all++;
                        if (RunsBeside(Along(line[i - 1], line[i], (k + 0.5d) / n), within, (line[i].X - line[i - 1].X) / length, (line[i].Z - line[i - 1].Z) / length, SteepCos)) on++;
                    }
                }
                return all == 0 || on * 2 >= all;
            }

            /// <summary>The joint on a joinable piece at the point, or null when none is that close.</summary>
            public (string Id, RoadPoint At)? JoinAt(RoadPoint p, double radius, double minimumHalf)
            {
                Hit? hit = Nearest(p, radius);
                if (hit == null) return null;
                return Join(hit.Value, minimumHalf);
            }

            /// <summary>The joint for an aisle at the hit: the piece's nearer end when that is close, else a new joint that splits the piece.</summary>
            public (string Id, RoadPoint At) Join(Hit hit, double minimumHalf)
            {
                RoadSubmission s = _pieces[hit.Piece];
                double length = RoadsFinish.LengthOf(s);
                if (hit.T * length < minimumHalf || (1d - hit.T) * length < minimumHalf)
                    return hit.T < 0.5d ? (s.StartEndpoint, s.Start) : (s.EndEndpoint, s.End);
                string joint = "parking-join:" + Splits.ToString(CultureInfo.InvariantCulture);
                Splits++;
                RoadSubmission first = RoadsFinish.Segment(s, 0d, hit.T, s.StartEndpoint, joint), second = RoadsFinish.Segment(s, hit.T, 1d, joint, s.EndEndpoint);
                _live[hit.Piece] = false;
                _parts[s] = new[] { first, second };
                Add(first); Add(second);
                return (joint, first.End);
            }

            /// <summary>The piece as it now is: itself, or the parts it was split into, in order.</summary>
            public void Parts(RoadSubmission s, List<RoadSubmission> into)
            {
                if (!_parts.TryGetValue(s, out RoadSubmission[]? parts)) { into.Add(s); return; }
                foreach (RoadSubmission part in parts) Parts(part, into);
            }
        }
    }
}
