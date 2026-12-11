using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    [Flags]
    public enum TransitMode { None = 0, Bus = 1, Tram = 2 }

    /// <summary>A boardable curb or platform on one built edge. Points sample equally spaced curve parameters.</summary>
    public sealed class TransitStopSurface
    {
        public TransitStopSurface(int id, int edge, int platform, TransitMode modes, IReadOnlyList<RoadPoint> points)
        {
            Id = id; Edge = edge; Platform = platform; Modes = modes; Points = points;
        }

        public int Id { get; }
        public int Edge { get; }
        public int Platform { get; }
        public TransitMode Modes { get; }
        public IReadOnlyList<RoadPoint> Points { get; }
    }

    public sealed class TransitStopMatch
    {
        internal TransitStopMatch(string feature, TransitMode mode, int surfaceId, double curvePosition, string reason)
        {
            Feature = feature; Mode = mode; SurfaceId = surfaceId; CurvePosition = curvePosition; Reason = reason;
        }

        public string Feature { get; }
        public TransitMode Mode { get; }
        public int SurfaceId { get; }
        public double CurvePosition { get; }
        public string Reason { get; }
        public bool Matched => SurfaceId >= 0;

        public ReportEntry OutcomeForPlacement(string? refusal)
        {
            if (refusal != null) return new ReportEntry(Outcome.Skipped, Feature, refusal);
            return Matched ? new ReportEntry(Outcome.Approximated, Feature, Reason)
                : new ReportEntry(Outcome.Skipped, Feature, Reason);
        }
    }

    /// <summary>Mapped stops, awaiting the game's final roads and tracks.</summary>
    public sealed class TransitStopsPlan
    {
        internal sealed class Source
        {
            public Source(string id, RoadPoint position, TransitMode modes, bool stopPosition)
            {
                Id = id; Position = position; Modes = modes; StopPosition = stopPosition;
            }
            public string Id { get; }
            public RoadPoint Position { get; }
            public TransitMode Modes { get; }
            public bool StopPosition { get; }
        }

        private const double Reach = 12d;
        private const double SimilarDistance = 0.75d;
        private const double CompetingRoadDistance = 2d;
        private const double CellMetres = 32d;
        private const double DuplicateDistance = 2d;
        private readonly IReadOnlyList<Source> _stops;
        private readonly TransitMode _selected;

        internal TransitStopsPlan(IReadOnlyList<Source> stops, TransitMode selected)
        {
            _stops = stops; _selected = selected;
        }

        public int Count => _stops.Count;

        /// <summary>Matches actual buildable surfaces within 12 game metres, preserving the curb and the stop order.</summary>
        public IReadOnlyList<TransitStopMatch> Match(IReadOnlyList<TransitStopSurface> surfaces, TransitMode prefabs, CancellationToken token = default)
        {
            var cells = new Dictionary<(int X, int Z), List<(TransitStopSurface Surface, int Start)>>();
            foreach (TransitStopSurface surface in surfaces)
            {
                token.ThrowIfCancellationRequested();
                for (int i = 0; i + 1 < surface.Points.Count; i++)
                {
                    RoadPoint a = surface.Points[i], b = surface.Points[i + 1];
                    for (int x = Cell(Math.Min(a.X, b.X) - Reach); x <= Cell(Math.Max(a.X, b.X) + Reach); x++)
                        for (int z = Cell(Math.Min(a.Z, b.Z) - Reach); z <= Cell(Math.Max(a.Z, b.Z) + Reach); z++)
                        {
                            if (!cells.TryGetValue((x, z), out var cell))
                                cells.Add((x, z), cell = new List<(TransitStopSurface, int)>());
                            cell.Add((surface, i));
                        }
                }
            }

            var placed = new Dictionary<(int Edge, int Platform, TransitMode Mode), List<RoadPoint>>();
            var result = new List<TransitStopMatch>(_stops.Count);
            // Prefer mapped platforms or poles over the corresponding on-vehicle stop positions.
            foreach (Source stop in _stops.OrderBy(s => s.StopPosition))
            {
                token.ThrowIfCancellationRequested();
                result.Add(MatchStop(stop));
            }
            return result;

            TransitStopMatch MatchStop(Source stop)
            {
                TransitStopMatch Skip(string reason) => new TransitStopMatch(stop.Id, TransitMode.None, -1, 0, reason);
                if (stop.Modes == TransitMode.None) return Skip("no mapped bus or tram mode");
                TransitMode requested = stop.Modes & _selected;
                if (requested == TransitMode.None) return Skip("the matching Roads or Rail layer is off");
                TransitMode usable = requested & prefabs;
                if (usable == TransitMode.None) return Skip("no compatible vanilla passenger stop prefab is available");

                RoadPoint p = stop.Position;
                if (!cells.TryGetValue((Cell(p.X), Cell(p.Z)), out var candidates))
                    return Skip(NoSurface(usable));
                var nearest = new Dictionary<(int Edge, int Platform), (TransitStopSurface Surface, double Distance, double T, RoadPoint Point)>();
                foreach (var (surface, i) in candidates)
                {
                    if ((surface.Modes & usable) == TransitMode.None) continue;
                    RoadPoint a = surface.Points[i], b = surface.Points[i + 1];
                    double dx = b.X - a.X, dz = b.Z - a.Z;
                    double lengthSquared = dx * dx + dz * dz;
                    if (lengthSquared < 0.0001d) continue;
                    double fraction = Math.Max(0d, Math.Min(1d, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / lengthSquared));
                    var point = new RoadPoint(a.X + fraction * dx, a.Z + fraction * dz);
                    double distance = Distance(p, point);
                    if (distance > Reach) continue;
                    var platform = (surface.Edge, surface.Platform);
                    if (!nearest.TryGetValue(platform, out var previous) || distance < previous.Distance)
                        nearest[platform] = (surface, distance, (i + fraction) / (surface.Points.Count - 1), point);
                }
                var ranked = nearest.Values.OrderBy(n => n.Distance).Take(2).ToArray();
                if (ranked.Length == 0) return Skip(NoSurface(usable));
                if (ranked.Length > 1 && ranked[1].Distance - ranked[0].Distance <= SimilarDistance)
                    return Skip("ambiguous match between built curbs or platforms");
                var best = ranked[0];
                if (best.Distance > SimilarDistance && best.T > 0 && best.T < 1 && nearest.Values.Any(other =>
                    other.Surface.Edge != best.Surface.Edge && other.T > 0 && other.T < 1
                    && other.Distance - best.Distance <= CompetingRoadDistance))
                    return Skip("ambiguous match between nearby built roads or tracks");
                TransitMode mode = (best.Surface.Modes & usable & TransitMode.Tram) != 0 ? TransitMode.Tram : TransitMode.Bus;
                var key = (best.Surface.Edge, best.Surface.Platform, mode);
                if (!placed.TryGetValue(key, out List<RoadPoint>? existing)) placed.Add(key, existing = new List<RoadPoint>());
                if (existing.Any(other => Distance(best.Point, other) < DuplicateDistance))
                    return Skip("another mapped stop uses this position on the same curb or platform");
                existing.Add(best.Point);
                return new TransitStopMatch(stop.Id, mode, best.Surface.Id, best.T,
                    mode == TransitMode.Bus ? "represented by a vanilla bus stop on the built curb" : "represented by a vanilla tram stop on the built platform");
            }
        }

        private static string NoSurface(TransitMode mode) =>
            mode == TransitMode.Bus ? "no compatible built road curb within 12 m" :
            mode == TransitMode.Tram ? "no compatible built tram platform within 12 m" :
            "no compatible built road curb or tram platform within 12 m";

        private static int Cell(double value) => (int)Math.Floor(value / CellMetres);

        private static double Distance(RoadPoint a, RoadPoint b)
        {
            double x = a.X - b.X, z = a.Z - b.Z;
            return Math.Sqrt(x * x + z * z);
        }
    }
}
