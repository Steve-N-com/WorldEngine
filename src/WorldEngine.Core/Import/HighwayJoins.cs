using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    internal static partial class RoadsCleanup
    {
        private sealed partial class Network
        {
            private const double RampCourseMetres = 400;
            private const int MaximumApproachNodes = 12;
            private sealed class RampJoin
            {
                public RampJoin(Node node, Piece before, Piece after, Piece ramp)
                {
                    Node = node; Before = before; After = after; Ramp = ramp;
                    var curve = Oriented(ramp, node.Id);
                    Original = Samples(curve.A, curve.B, curve.C, curve.D, 48);
                }
                public Node Node { get; }
                public Piece Before { get; set; }
                public Piece After { get; set; }
                public Piece Ramp { get; set; }
                public RoadPoint[] Original { get; set; }
                public bool Trimmed { get; set; }
            }

            private bool IsHighway(Piece p) => Facts(p)?.Highway == true;
            private bool IsRamp(Piece p) => Facts(p)?.Link == true;

            private bool CanShareHighwayCourse(Piece a, Piece b) =>
                !IsHighway(a) && !IsHighway(b)
                || IsHighway(a) && IsHighway(b) && Facts(a)!.Level == Facts(b)!.Level
                && (a.Type == b.Type || Highways.AllowsType(Facts(a)!, b.Type) && Highways.AllowsType(Facts(b)!, a.Type));

            private bool CanFitBridgeApproach(Piece deck, Piece approach, string joint)
            {
                if (!IsHighway(deck) || !IsHighway(approach) || deck.Length > StreetScores.MaximumEndMove
                    || !deck.Type.OneWay || !approach.Type.OneWay || IsRamp(deck) != IsRamp(approach)
                    || Facts(deck)!.Level <= 0 || Facts(approach)!.Level != 0
                    || !Highways.AllowsType(Facts(deck)!, approach.Type)) return false;
                // The approach takes over the last few metres of an existing deck. The
                // bridge still reaches this fork, so the grade solver fits the approach
                // from the same elevated join and keeps the mapped direction and branch.
                string far = deck.StartId == joint ? deck.EndId : deck.StartId;
                return _nodes[far].Pieces.Any(p => p != deck && IsHighway(p) && Facts(p)!.Level == Facts(deck)!.Level
                    && (p.StartId == far) != (deck.StartId == far));
            }

            private bool CanAbsorbRampLanding(Piece landing, Piece deck, string joint)
            {
                if (!IsHighway(landing) || !IsHighway(deck) || !IsRamp(landing) || !IsRamp(deck)
                    || !landing.Type.OneWay || landing.Length > StreetScores.MaximumEndMove
                    || Facts(landing)!.Level != 0 || Facts(deck)!.Level == 0
                    || !Highways.AllowsType(Facts(landing)!, deck.Type)) return false;
                string far = landing.StartId == joint ? landing.EndId : landing.StartId;
                Node end = _nodes[far];
                if (end.OnBoundary) return false;
                int level = Facts(deck)!.Level;
                // A short untagged break between tunnel sections belongs to their profile.
                // At a bridge landing, end the deck at the mapped street junction.
                return level > 0
                    ? end.Degree >= 3 && end.Pieces.All(p => Facts(p)?.Grade != true
                        || IsHighway(p) && IsRamp(p) && Facts(p)!.Level == level)
                    : end.Degree == 2 && end.Pieces.Any(p => p != landing && IsHighway(p) && IsRamp(p)
                        && p.Type.OneWay && Facts(p)!.Level == level && (p.StartId == far) != (landing.StartId == far));
            }

            private bool CanCollapseHighway(Piece road, Node a, Node b)
            {
                // A short piece of one carriageway can become a node when its connections are
                // already reachable in that direction, and every affected end stays near its source.
                if (!road.Type.OneWay || IsRamp(road) || a.OnBoundary || b.OnBoundary
                    || _restrictedJunctions?.Contains(a.Id) == true || _restrictedJunctions?.Contains(b.Id) == true) return false;
                Piece[] before = a.Pieces.Where(p => p != road).ToArray();
                Piece[] after = b.Pieces.Where(p => p != road).ToArray();
                var incoming = before.Where(p => IsHighway(p) && !IsRamp(p)).ToArray();
                var outgoing = after.Where(p => IsHighway(p) && !IsRamp(p)).ToArray();
                if (incoming.Length != 1 || outgoing.Length != 1 || incoming[0].EndId != a.Id || outgoing[0].StartId != b.Id) return false;
                if (AngleDegrees(Leaving(incoming[0], a.Id), Leaving(road, a.Id)) < 135 ||
                    AngleDegrees(Leaving(outgoing[0], b.Id), Leaving(road, b.Id)) < 135) return false;
                if (before.Concat(after).Any(p => _viaWays?.Contains(p.Road.SourceId) == true)) return false;
                if (before.Concat(after).Any(p => Facts(p)?.Grade == true) &&
                    (Facts(road)?.Grade == true || a.Degree > 2 && b.Degree > 2
                    || before.Concat(after).Any(p => p != incoming[0] && p != outgoing[0] && Facts(p)?.Grade == true)
                    || Facts(incoming[0])!.Level * Facts(outgoing[0])!.Level < 0)) return false;
                var exits = before.Where(p => !p.Type.OneWay || p.StartId == a.Id).ToArray();
                var entries = after.Where(p => !p.Type.OneWay || p.EndId == b.Id).ToArray();
                if (exits.Length != 0 && entries.Length != 0
                    && exits.Concat(entries).Any(p => Facts(p)?.Class != RoadClass.Service)) return false;
                var (_, _, point) = MergePosition(road);
                return WithinStreetMove(a, point) && WithinStreetMove(b, point);
            }

            private bool CanShareApproachJunction(Piece road, Node a, Node b)
            {
                if (a.OnBoundary || b.OnBoundary || _restrictedJunctions?.Contains(a.Id) == true
                    || _restrictedJunctions?.Contains(b.Id) == true || road.Length >= Minimum(road, Narrowest(road))
                    || a.Pieces.Concat(b.Pieces).Any(p => IsHighway(p) && !IsRamp(p)
                        || Facts(p)?.Grade == true || _viaWays?.Contains(p.Road.SourceId) == true)) return false;
                if (!road.Type.OneWay) return true;
                if (!a.Pieces.Any(p => p != road && (!p.Type.OneWay || p.StartId == a.Id))
                    || !b.Pieces.Any(p => p != road && (!p.Type.OneWay || p.EndId == b.Id))) return true;

                // A compact traffic island can have a mapped route in the reverse direction,
                // around its other sides. Sharing the junction preserves the same turns there.
                var pending = new Stack<(Node Node, double Length, int Hops)>();
                pending.Push((b, 0, 0));
                while (pending.Count > 0)
                {
                    var (node, length, hops) = pending.Pop();
                    if (node == a) return true;
                    if (hops == 3 || _restrictedJunctions?.Contains(node.Id) == true) continue;
                    foreach (Piece p in node.Pieces)
                    {
                        if (p == road || p.Length + length > 40 || IsHighway(p) && !IsRamp(p) || Facts(p)?.Grade == true
                            || _viaWays?.Contains(p.Road.SourceId) == true || (p.Type.OneWay && p.StartId != node.Id)) continue;
                        pending.Push((_nodes[p.StartId == node.Id ? p.EndId : p.StartId], length + p.Length, hops + 1));
                    }
                }
                return false;
            }

            private bool LengthenHighwayApproach(Piece piece, out Node? moved, bool preserveVia = false)
            {
                moved = null;
                Node a = _nodes[piece.StartId], b = _nodes[piece.EndId];
                if (a == b || !a.Pieces.Concat(b.Pieces).Any(IsHighway)) return false;
                foreach (Node node in new[] { a, b })
                {
                    if (node.OnBoundary || !node.Pieces.Any(IsRamp) || _restrictedJunctions?.Contains(node.Id) == true
                        || node.Pieces.Any(p => IsHighway(p) && !IsRamp(p) || Facts(p)?.Grade == true
                            || (!preserveVia || p != piece) && _viaWays?.Contains(p.Road.SourceId) == true)) continue;
                    // Keep both endpoint identities. A short one-way link can connect two
                    // junctions whose arms would allow an unmapped turn if they shared a node.
                    var direction = Leaving(piece, node.Id);
                    double need = Minimum(piece, piece.Type) - piece.Length;
                    for (double shift = Math.Max(0.5, need); shift <= StreetScores.MaximumEndMove; shift += 0.5)
                    {
                        RoadPoint point = Along(node.Position, new RoadPoint(-direction.X, -direction.Z), shift);
                        if (!WithinStreetMove(node, point)) continue;
                        if (!node.Pieces.All(p => FitsMovedApproach(p, node, point, p == piece))) continue;
                        node.PreviousPositions.Add(node.Position);
                        node.Position = point;
                        foreach (Piece p in node.Pieces)
                        {
                            p.MoveEnd(node.Id, point);
                            if (p != piece) Note(p, "its end moved " + Metres(shift) + " to keep the short approach connected");
                        }
                        LargestEndMove = Math.Max(LargestEndMove, shift);
                        moved = node;
                        return true;
                    }
                }
                return false;
            }

            private bool FitsMovedApproach(Piece piece, Node node, RoadPoint point, bool lengthened)
            {
                var old = Oriented(piece, node.Id);
                var handle = new RoadPoint(old.B.X + point.X - old.A.X, old.B.Z + point.Z - old.A.Z);
                double originalFloor = lengthened ? Minimum(piece, piece.Type) : Math.Min(piece.Length, Minimum(piece, piece.Type));
                return CurveLength(point, handle, old.C, old.D) >= originalFloor
                    && RoadCurveFit.MinimumRadius(point, handle, old.C, old.D) >= piece.Type.WidthMeters / 2;
            }

            private bool FitAtRampLanding(Piece piece, Node a, Node b, bool preserveVia)
            {
                if (LengthenHighwayApproach(piece, out _, preserveVia)) return true;
                return a.Pieces.Concat(b.Pieces).Any(p => IsHighway(p) && IsRamp(p)) && FitShortConnector(piece, a, b, preserveVia);
            }

            // A side street ending across the median can have another short block
            // before its first alley. Fit all three junctions together or move none.
            private Node? AdjacentAlley(Piece link, Node junction, RoadPoint end, out RoadPoint shifted)
            {
                shifted = default;
                Piece? block = junction.Pieces.FirstOrDefault(p => p != link && p.Road.SourceId == link.Road.SourceId
                    && !p.Type.OneWay && p.Length < Minimum(p, p.Type));
                if (block == null) return null;
                Node next = _nodes[block.StartId == junction.Id ? block.EndId : block.StartId];
                if (next.Degree != 3 || next.OnBoundary || _restrictedJunctions?.Contains(next.Id) == true
                    || !next.Pieces.Any(IsMinor) || !next.Pieces.Any(p => p != block && p.Road.SourceId == link.Road.SourceId)
                    || next.Pieces.Any(p => p.Interchange || Graded(p) || Facts(p) is { Class: <= RoadClass.Trunk } or { Link: true }
                        || _viaWays?.Contains(p.Road.SourceId) == true)) return null;

                double distance = Distance(end, next.Position);
                double target = Minimum(block, block.Type) + 0.2;
                if (distance < 1 || distance >= target) return null;
                shifted = new RoadPoint(end.X + (next.Position.X - end.X) * target / distance,
                    end.Z + (next.Position.Z - end.Z) * target / distance);
                return Distance(shifted, next.Position) <= 2.25 && WithinStreetMove(next, shifted)
                    && FitsMovedArms(block, next, shifted, includeSourceEnd: true) ? next : null;
            }

            private bool FitShortConnector(Piece piece, Node a, Node b, bool preserveVia = false, bool keepLaneCapacity = false, bool balance = false)
            {
                bool directional = CrowdedSurfaceConnector(piece, a, b);
                // Keep a restriction's via way only when both original junctions
                // survive a balanced fit. Never transfer it to another road.
                bool viaMedian = keepLaneCapacity && _viaWays?.Contains(piece.Road.SourceId) == true;
                if (a.OnBoundary || b.OnBoundary
                    || (preserveVia || keepLaneCapacity) && (_restrictedJunctions?.Contains(a.Id) == true || _restrictedJunctions?.Contains(b.Id) == true)
                    || viaMedian && (!balance || piece.Type.OneWay || a.Degree != 4 || b.Degree != 4 || IsMinor(piece)
                        || piece.StartId != piece.Road.StartEndpoint || piece.EndId != piece.Road.EndEndpoint)) return false;
                var arms = a.Pieces.Concat(b.Pieces).Distinct().ToArray();
                if (arms.Any(p => Facts(p)?.Grade == true || IsHighway(p) && !IsRamp(p)
                    || p != piece && _viaWays?.Contains(p.Road.SourceId) == true)) return false;

                double chord = Distance(a.Position, b.Position);
                if (chord <= 0.01) return false;
                double need = Minimum(piece, piece.Type) + 0.2 - chord;
                if (need <= 0 || need > 2 * StreetScores.MaximumEndMove) return false;
                if (balance && (need > 4 || viaMedian))
                {
                    // Limit via ways to 2 m per end. Larger shifts on restricted crossings can
                    // narrow an approach later during curve repair. Leave two minimum lengths
                    // on each approach, or one and a half to retain a via way or avoid overlap.
                    if (need > (viaMedian ? 4 : 4.5) || a.Degree > 4 || b.Degree > 4) return false;
                    double clearance = viaMedian || arms.Count(p => p != piece && p.Type.OneWay && p.Type.WidthMeters > chord) >= 4 ? 1.5 : 2;
                    foreach (Piece arm in arms)
                    {
                        if (arm == piece) continue;
                        Node far = _nodes[arm.StartId == a.Id || arm.StartId == b.Id ? arm.EndId : arm.StartId];
                        if (viaMedian && IsMinor(arm) || arm.Length < clearance * Minimum(arm, arm.Type) || far.Degree > 4
                            || far.Pieces.Any(p => p.Interchange || Facts(p) is { Class: <= RoadClass.Trunk } or { Link: true })) return false;
                    }
                }
                var axis = new RoadPoint((b.Position.X - a.Position.X) / chord, (b.Position.Z - a.Position.Z) / chord);
                var normal = new RoadPoint(-axis.Z, axis.X);
                Node? nearby = null;
                RoadPoint shifted = default;
                if (balance && a.Degree + b.Degree == 7 && !piece.Type.OneWay && !IsMinor(piece))
                {
                    Node junction = a.Degree == 4 ? a : b;
                    RoadPoint end = Along(junction.Position, axis, (junction == a ? -1 : 1) * need / 2);
                    nearby = AdjacentAlley(piece, junction, end, out shifted);
                    if (nearby != null) arms = arms.Concat(nearby.Pieces).Distinct().ToArray();
                }
                // A divided crossing needs enough room for both directional carriageways.
                var nets = directional || keepLaneCapacity ? GameShape.Nets(_catalogue, FoldRepair.DefaultNodeOffsetMetres) : null;
                Dictionary<Piece, (RoadCurveFit.Cubic Curve, RoadType Type)>? best = null;
                RoadPoint bestA = default, bestB = default;
                int bestFolds = int.MaxValue;
                foreach (double extra in directional && !balance ? new[] { 0d, 2d, 4d, 6d, 8d, 10d } : new[] { 0d })
                foreach (double share in balance ? new[] { 0.5 } : preserveVia ? new[] { 0.5, 0.6, 0.7, 0.8, 0.4, 0.25, 0.9, 0.1 }
                    : directional ? new[] { 1d, 0d, 0.5, 0.25, 0.75 } : new[] { 1d, 0d })
                foreach (double side in balance ? new[] { 0d } : preserveVia ? new[] { 0d, -3d, 3d, -6d, 6d, -8d, 8d }
                    : new[] { 0d, -1d, 1d, -2d, 2d, -3d, 3d, -4d, 4d, -6d, 6d, -8d, 8d })
                {
                    RoadPoint pa = Along(Along(a.Position, axis, -(need + extra) * share), normal, share == 1 ? side : 0);
                    RoadPoint pb = Along(Along(b.Position, axis, (need + extra) * (1 - share)), normal, share == 1 ? 0 : side);
                    if (!pa.Equals(a.Position) && !WithinStreetMove(a, pa) || !pb.Equals(b.Position) && !WithinStreetMove(b, pb)) continue;
                    if (keepLaneCapacity && (!FitsMovedArms(piece, a, pa, includeSourceEnd: true)
                        || !FitsMovedArms(piece, b, pb, includeSourceEnd: true))) continue;
                    var fitted = new Dictionary<Piece, (RoadCurveFit.Cubic Curve, RoadType Type)>();
                    foreach (Piece p in arms)
                    {
                        RoadPoint from = Point(p.StartId, p.A), to = Point(p.EndId, p.D);
                        var first = new RoadPoint(p.B.X + from.X - p.A.X, p.B.Z + from.Z - p.A.Z);
                        var last = new RoadPoint(p.C.X + to.X - p.D.X, p.C.Z + to.Z - p.D.Z);
                        double radius = RoadCurveFit.MinimumRadius(from, first, last, to);
                        double length = CurveLength(from, first, last, to);
                        double originalRadius = RoadCurveFit.MinimumRadius(p.A, p.B, p.C, p.D);
                        bool continues = preserveVia && p != piece && p.Type.OneWay && (p.StartId == piece.EndId || p.EndId == piece.StartId);
                        double originalLength = p.Length;
                        if (!directional && !preserveVia && p != piece && !IsHighway(p) && p.Length < Minimum(p, Narrowest(p))
                            && originalRadius < Narrowest(p).WidthMeters / 2)
                        {
                            double chordLength = Distance(from, to);
                            if (chordLength >= Distance(p.A, p.D) && Samples(p.A, p.B, p.C, p.D, 16)
                                .All(at => DistanceToPolyline(at, new[] { from, to }) <= p.Type.WidthMeters / 2))
                            {
                                first = new RoadPoint((2 * from.X + to.X) / 3, (2 * from.Z + to.Z) / 3);
                                last = new RoadPoint((from.X + 2 * to.X) / 3, (from.Z + 2 * to.Z) / 3);
                                originalLength = Distance(p.A, p.D);
                                length = chordLength;
                                radius = double.PositiveInfinity;
                            }
                        }
                        bool Fits(RoadType type) => length >= (p == piece || continues ? Minimum(p, type) : Math.Min(originalLength, Minimum(p, type)))
                            && radius + 1e-6 >= (keepLaneCapacity && p == piece ? type.WidthMeters / 2 : Math.Min(type.WidthMeters / 2, originalRadius));
                        RoadType? type = Fits(p.Type) ? p.Type : keepLaneCapacity || IsHighway(p) || directional && SurfaceStreets.IsBlock(p.Road)
                            ? null : p.Choice.NarrowerAlternatives.FirstOrDefault(Fits);
                        if (type == null) break;
                        fitted.Add(p, (new RoadCurveFit.Cubic(from, first, last, to), type));
                    }
                    if (fitted.Count != arms.Length) continue;
                    if (nets != null)
                    {
                        var courses = fitted.Select(entry => new RoadSubmission(entry.Key.Road.Feature, entry.Key.Road.SourceId,
                            entry.Key.Road.PieceId, entry.Value.Type.PrefabId, entry.Key.StartId, entry.Key.EndId,
                            entry.Value.Curve.A, entry.Value.Curve.B, entry.Value.Curve.C, entry.Value.Curve.D)).ToArray();
                        int folds = GameShape.Predict(courses, nets).Count(f => f.Node == a.Id || f.Node == b.Id || nearby != null && f.Node == nearby.Id);
                        if (folds >= bestFolds) continue;
                        if (folds > 0)
                        {
                            if (keepLaneCapacity) continue;
                            best = fitted;
                            bestA = pa;
                            bestB = pb;
                            bestFolds = folds;
                            continue;
                        }
                    }
                    return Apply(pa, pb, fitted);

                    RoadPoint Point(string id, RoadPoint old) => id == a.Id ? pa : id == b.Id ? pb : nearby != null && id == nearby.Id ? shifted : old;
                }
                return best != null && Apply(bestA, bestB, best);

                bool Apply(RoadPoint pa, RoadPoint pb, Dictionary<Piece, (RoadCurveFit.Cubic Curve, RoadType Type)> fitted)
                {
                    a.PreviousPositions.Add(a.Position); b.PreviousPositions.Add(b.Position);
                    a.Position = pa; b.Position = pb;
                    if (nearby != null)
                    {
                        nearby.PreviousPositions.Add(nearby.Position);
                        nearby.Position = shifted;
                    }
                    foreach (var entry in fitted)
                    {
                        double move = Math.Max(Distance(entry.Key.A, entry.Value.Curve.A), Distance(entry.Key.D, entry.Value.Curve.D));
                        WriteRamp(entry.Key, entry.Key.StartId, entry.Value.Curve);
                        if (entry.Key != piece && move > MovedToleranceMeters)
                        {
                            if (nearby != null && nearby.Pieces.Contains(entry.Key))
                                Note(entry.Key, "its end moved " + Metres(move) + " to keep the alley separate from the median crossing");
                            else if (keepLaneCapacity) Note(entry.Key, "its end moved " + Metres(move) + " to keep the short connector at its mapped lane count");
                            else if (directional) Note(entry.Key, "its end moved " + Metres(move) + " to keep the directional junctions separate");
                        }
                        if (entry.Key.Type != entry.Value.Type)
                            Note(entry.Key, "its approach uses the narrower " + Name(entry.Value.Type) + " to keep the short connector buildable");
                        entry.Key.Type = entry.Value.Type;
                    }
                    return true;
                }
            }

            internal void SpaceShortApproachGroups()
            {
                foreach (Piece link in ShortestFirst().Where(p => !p.Removed && IsHighway(p) && IsRamp(p)))
                {
                    if (link.Length >= Minimum(link, link.Type)) continue;
                    var nodes = new HashSet<Node>();
                    var shortPieces = new HashSet<Piece>();
                    Visit(link);
                    if (shortPieces.Count < 2 || nodes.Count > MaximumApproachNodes || nodes.Any(n => n.OnBoundary || n.Pieces.Any(p =>
                        IsHighway(p) && !IsRamp(p) || Facts(p)?.Grade == true))) continue;
                    Node start = _nodes[link.StartId], end = _nodes[link.EndId];
                    if (link.Type.OneWay && (RestoresRampFlow(start, end) || RestoresRampFlow(end, start))
                        && FitAtRampLanding(link, start, end, preserveVia: false))
                    {
                        Note(link, "its short approach was fitted within 10 m to keep the ramp connected");
                        continue;
                    }
                    bool crowded = shortPieces.Any(p => CrowdedSurfaceConnector(p, _nodes[p.StartId], _nodes[p.EndId]));
                    if (!crowded && !nodes.Any(n => _restrictedJunctions?.Contains(n.Id) == true)
                        && !shortPieces.Any(p => _viaWays?.Contains(p.Road.SourceId) == true)) continue;
                    var positions = nodes.ToDictionary(n => n.Id, n => n.Position, StringComparer.Ordinal);
                    bool differs = false;
                    for (int pass = 0; pass < 64; pass++)
                    {
                        differs = false;
                        foreach (Piece p in shortPieces)
                        {
                            RoadPoint a = positions[p.StartId], b = positions[p.EndId];
                            double length = Distance(a, b);
                            double need = Minimum(p, IsHighway(p) ? p.Type : Narrowest(p)) + 0.25 - length;
                            if (need <= 0.01 || length < 0.01) continue;
                            var dir = new RoadPoint((b.X - a.X) / length, (b.Z - a.Z) / length);
                            RoadPoint movedA = LimitMove(_nodes[p.StartId], Along(a, dir, -need / 2));
                            RoadPoint movedB = LimitMove(_nodes[p.EndId], Along(b, dir, need - Distance(a, movedA)));
                            positions[p.StartId] = LimitMove(_nodes[p.StartId], Along(a, dir, Distance(b, movedB) - need));
                            positions[p.EndId] = movedB;
                            differs = true;
                        }
                        if (!differs) break;
                    }
                    if (differs || nodes.Any(n => !WithinStreetMove(n, positions[n.Id]))) continue;
                    Piece[] affected = nodes.SelectMany(n => n.Pieces).Distinct().ToArray();
                    var changes = new Dictionary<Piece, (RoadCurveFit.Cubic Curve, RoadType Type)>();
                    foreach (Piece p in affected)
                    {
                        RoadPoint a = positions.TryGetValue(p.StartId, out var movedA) ? movedA : p.A;
                        RoadPoint d = positions.TryGetValue(p.EndId, out var movedD) ? movedD : p.D;
                        double length = Distance(a, d);
                        var b = Along(a, Direction(p.A, p.B, p.C, p.D), Math.Min(Distance(p.A, p.B), length / 3));
                        var c = Along(d, Direction(p.D, p.C, p.B, p.A), Math.Min(Distance(p.D, p.C), length / 3));
                        if (shortPieces.Contains(p) && RoadCurveFit.MinimumRadius(a, b, c, d) < p.Type.WidthMeters / 2)
                        {
                            var axis = new RoadPoint((d.X - a.X) / length, (d.Z - a.Z) / length);
                            b = Along(a, axis, length / 3);
                            c = Along(a, axis, 2 * length / 3);
                        }
                        double radius = RoadCurveFit.MinimumRadius(a, b, c, d), fittedLength = CurveLength(a, b, c, d);
                        double previousRadius = crowded ? RoadCurveFit.MinimumRadius(p.A, p.B, p.C, p.D) : double.PositiveInfinity;
                        bool Fits(RoadType type) => radius >= Math.Min(type.WidthMeters / 2, previousRadius) && fittedLength >= Minimum(p, type);
                        RoadType? selected = Fits(p.Type) ? p.Type : IsHighway(p) || !shortPieces.Contains(p) || SurfaceStreets.IsBlock(p.Road) ? null
                            : p.Choice.NarrowerAlternatives.FirstOrDefault(Fits);
                        if (selected == null) break;
                        var original = Samples(p.A, p.B, p.C, p.D, 16);
                        if (Samples(a, b, c, d, 16).Any(point => DistanceToPolyline(point, original) > StreetScores.MaximumEndMove + 1e-6)) break;
                        changes.Add(p, (new RoadCurveFit.Cubic(a, b, c, d), selected));
                    }
                    if (changes.Count != affected.Length) continue;
                    foreach (Node n in nodes)
                    {
                        n.PreviousPositions.Add(n.Position);
                        n.Position = positions[n.Id];
                    }
                    foreach (var p in changes)
                    {
                        WriteRamp(p.Key, p.Key.StartId, p.Value.Curve);
                        if (p.Key.Type != p.Value.Type)
                            Note(p.Key, "its short approach uses the narrower " + Name(p.Value.Type) + " to keep the junction connected");
                        p.Key.Type = p.Value.Type;
                        Note(p.Key, "its short approach junctions were spaced within 10 m so the original road and its turns remain");
                    }

                    void Visit(Piece p)
                    {
                        if (p.Removed || p.StartId == p.EndId || p.Length >= Minimum(p, p.Type)
                            || nodes.Count > MaximumApproachNodes || !shortPieces.Add(p)) return;
                        foreach (string id in new[] { p.StartId, p.EndId })
                        {
                            Node n = _nodes[id];
                            if (!nodes.Add(n)) continue;
                            foreach (Piece next in n.Pieces) Visit(next);
                        }
                    }

                    bool RestoresRampFlow(Node near, Node far)
                    {
                        bool startsHere = link.StartId == near.Id;
                        Piece[] upstream = OtherArms(near, startsHere).ToArray();
                        return upstream.Any(p => IsHighway(p) && IsRamp(p) && FitsLength(p))
                            && !OtherArms(near, !startsHere).Any(FitsLength)
                            && OtherArms(far, !startsHere).Any(FitsLength);

                        IEnumerable<Piece> OtherArms(Node node, bool incoming) =>
                            node.Pieces.Where(p => p != link && (!p.Type.OneWay || (p.EndId == node.Id) == incoming));
                        bool FitsLength(Piece p) => p.Length >= Minimum(p, Narrowest(p));
                    }
                }

                static RoadPoint LimitMove(Node node, RoadPoint at)
                {
                    foreach (RoadPoint origin in node.PreviousPositions.Prepend(node.Position))
                    {
                        double distance = Distance(origin, at);
                        if (distance <= StreetScores.MaximumEndMove) continue;
                        double scale = (StreetScores.MaximumEndMove - 1e-6) / distance;
                        at = new RoadPoint(origin.X + (at.X - origin.X) * scale, origin.Z + (at.Z - origin.Z) * scale);
                    }
                    return at;
                }
            }

            private sealed class RampTrim
            {
                public List<Piece> Stem { get; } = new List<Piece>();
                public List<RoadPoint> Course { get; } = new List<RoadPoint>();
                public Piece Tail { get; set; } = null!;
                public string TailStart { get; set; } = "";
                public double Cut { get; set; }
            }

            internal int ShapeHighwayJoins(HashSet<string>? restricted, HashSet<string>? viaWays)
            {
                var joins = new Dictionary<string, RampJoin>(StringComparer.Ordinal);
                foreach (Node node in _nodes.Values)
                {
                    if (node.OnBoundary || node.Degree != 3 || restricted?.Contains(node.Id) == true ||
                        node.Pieces.Any(p => !p.Type.OneWay || !IsHighway(p) || viaWays?.Contains(p.Road.SourceId) == true)) continue;
                    Piece[] ramps = node.Pieces.Where(IsRamp).ToArray();
                    if (ramps.Length != 1) continue;
                    Piece? before = node.Pieces.Find(p => !IsRamp(p) && p.EndId == node.Id);
                    Piece? after = node.Pieces.Find(p => !IsRamp(p) && p.StartId == node.Id);
                    if (before == null || after == null || before == after ||
                        AngleDegrees(Leaving(before, node.Id), Leaving(after, node.Id)) < 135) continue;
                    Piece beside = ramps[0].StartId == node.Id ? after : before;
                    if (Facts(before)!.Level != Facts(after)!.Level && Facts(beside)!.Level != Facts(ramps[0])!.Level) continue;
                    joins.Add(node.Id, new RampJoin(node, before, after, ramps[0]));
                }

                foreach (RampJoin join in joins.Values.ToArray())
                {
                    var main = Mainline(join);
                    if (Overlap(join, Oriented(join.Ramp, join.Node.Id)) < 8) continue;
                    // The first part of the ramp beside the main line belongs to the main line.
                    // Put the join opposite the point where the outlines part.
                    RampTrim? trim = FindDeparture(join, main, restricted, viaWays);
                    bool trimmed = false;
                    if (trim != null)
                    {
                        RoadPoint clear = RoadCurveFit.Evaluate(Oriented(trim.Tail, trim.TailStart), trim.Cut);
                        double desired = Project(main, clear).Along;
                        foreach (double offset in new[] { 0d, -4d, 4d, -8d, 8d, -12d, 12d })
                        {
                            if (!TrySlide(join, desired + offset, joins, trim)) continue;
                            trimmed = true;
                            break;
                        }
                        if (!trimmed)
                        {
                            Piece span = desired < 0 ? join.Before : join.After;
                            trimmed = TryTrimInsideSpan(join, span, trim, main, clear, joins);
                        }
                    }
                    if (!trimmed) TryTrimAtPlainJoin(join, joins, restricted, viaWays);
                }

                int merges = 0;
                foreach (Piece between in ShortestFirst())
                {
                    if (between.Removed || !IsHighway(between) || IsRamp(between)) continue;
                    joins.TryGetValue(between.StartId, out RampJoin? a);
                    joins.TryGetValue(between.EndId, out RampJoin? b);
                    if (a?.After != between) a = null;
                    if (b?.Before != between) b = null;
                    if (a == null && b == null) continue;
                    double gap = ConnectedMinimumMeters(between.Type) + 0.1;
                    double need = gap - between.Length;
                    if (need <= 0) continue;
                    // Move away from each other in source order. Prefer sharing the move.
                    foreach ((double left, double right) in new[] { (need / 2, need / 2), (need, 0d), (0d, need) })
                    {
                        bool CanSlide(RampJoin? join, double shift) => Math.Abs(shift) < 0.1
                            || join != null && TrySlide(join, shift, joins, commit: false);
                        if (!CanSlide(a, -left) || !CanSlide(b, right)) continue;
                        if (a != null) TrySlide(a, -left, joins);
                        if (b != null) TrySlide(b, right, joins);
                        break;
                    }
                    if (between.Length + 0.05 >= gap || a == null || b == null) continue;
                    RampJoin keep = a.Ramp.Length >= b.Ramp.Length ? a : b;
                    RampJoin drop = keep == a ? b : a;
                    // A shared node must not add a turn from a downstream entrance to an upstream exit.
                    if (a.Ramp.StartId == a.Node.Id && b.Ramp.EndId == b.Node.Id) continue;
                    var line = Mainline(drop);
                    var oldRamp = Oriented(drop.Ramp, drop.Node.Id);
                    double width = (drop.Ramp.Type.WidthMeters + Math.Max(drop.Before.Type.WidthMeters, drop.After.Type.WidthMeters)) / 2;
                    double cut = Departure(line, oldRamp, width);
                    if (!FitRamp(drop, keep.Node.Position, line, out var ramp, cut: Math.Max(0, cut))) continue;
                    if (drop.Trimmed && !LeavesOutline(ramp, line, drop, drop.Ramp.Type)) continue;
                    Piece receiver = keep == a ? b.After : a.Before;
                    double gained = TryMoveJointOnce(receiver, between, drop.Node, between.Length, 0.5, commit: false);
                    if (gained < ConnectedMinimumMeters(receiver.Type)) continue;
                    TryMoveJointOnce(receiver, between, drop.Node, between.Length, 0.5, commit: true);
                    MergeNodes(between, "the highway piece between two ramp joins was absorbed into their shared join", keep.Node);
                    _builtByNeighbour.Add(between.Road.Feature);
                    WriteRamp(drop.Ramp, keep.Node.Id, ramp);
                    Note(drop.Ramp, "its shorter ramp shares the neighbouring join on its mapped carriageway because the joins could not be spaced far enough apart");
                    joins.Remove(drop.Node.Id);
                    joins.Remove(keep.Node.Id);
                    merges++;
                }
                var nets = GameShape.Nets(_catalogue, FoldRepair.DefaultNodeOffsetMetres);
                foreach (RampJoin join in joins.Values.Where(j => j.Trimmed))
                    SmoothRampTangent(join, nets);
                return merges;
            }

            private void SmoothRampTangent(RampJoin join, Func<RoadSubmission, GameShape.Net> nets)
            {
                Piece ramp = join.Ramp;
                string node = join.Node.Id;
                if (ramp.Removed || ramp.StartId != node && ramp.EndId != node) return;
                var old = Oriented(ramp, node);
                Piece beside = ramp.StartId == node ? join.After : join.Before;
                if (beside.Removed || Facts(ramp)!.Level != Facts(beside)!.Level) return;
                var tangent = Leaving(beside, node);
                var direction = Leaving(ramp, node);
                double angle = AngleDegrees(tangent, direction);
                if (angle <= 15) return;
                double side = Math.Sign(tangent.X * direction.Z - tangent.Z * direction.X);
                var original = Samples(old.A, old.B, old.C, old.D, 32);
                var main = Mainline(join);
                double rampSide = Math.Sign(Project(main, old.D).Side);
                RoadSubmission before = Submission(join.Before), after = Submission(join.After), branch = Submission(ramp);
                var local = new[] { before, after, branch };
                int folds = GameShape.Predict(local, nets).Count;
                foreach (double degrees in new[] { 0d, 10d, 15d, 25d, 35d, 45d })
                {
                    if (degrees >= angle) break;
                    double turn = side * degrees * Math.PI / 180;
                    var aim = new RoadPoint(tangent.X * Math.Cos(turn) - tangent.Z * Math.Sin(turn),
                        tangent.Z * Math.Cos(turn) + tangent.X * Math.Sin(turn));
                    foreach (double length in new[] { Distance(old.A, old.B) / 2, Distance(old.A, old.B) })
                    {
                        RoadPoint handle = Along(old.A, aim, length);
                        var curve = new RoadCurveFit.Cubic(old.A, handle, old.C, old.D);
                        RoadPoint[] line = Samples(curve.A, curve.B, curve.C, curve.D, 32);
                        if (RoadCurveFit.Length(curve) < ConnectedMinimumMeters(ramp.Type)
                            || RoadCurveFit.MinimumRadius(curve.A, curve.B, curve.C, curve.D) < ramp.Type.WidthMeters / 2
                            || line.Skip(1).Any(p => Project(main, p).Side * rampSide < -0.5)
                            || line.Any(p => DistanceToPolyline(p, original) > StreetScores.MaximumEndMove)
                            || line.Any(p => DistanceToPolyline(p, join.Original) > StreetScores.MaximumEndMove)
                            || original.Any(p => DistanceToPolyline(p, line) > StreetScores.MaximumEndMove)) continue;
                        WriteRamp(ramp, node, curve);
                        local[2] = Submission(ramp);
                        if (GameShape.Predict(local, nets).Count <= folds)
                        {
                            Note(ramp, "the ramp's tangent was eased into its carriageway at their shared junction");
                            return;
                        }
                        WriteRamp(ramp, node, old);
                    }
                }
            }

            private bool TryTrimAtPlainJoin(RampJoin join, Dictionary<string, RampJoin> joins,
                HashSet<string>? restricted, HashSet<string>? viaWays)
            {
                // A stem can run past a curve-fit split or a way boundary. Along the same
                // directed mainline, an ordinary node has no other junction to skip.
                bool exit = join.Ramp.StartId == join.Node.Id;
                Piece span = exit ? join.After : join.Before;
                var mainline = new List<Piece> { exit ? join.Before : join.After, span };
                var course = new List<RoadPoint>(Mainline(join));
                double walked = 0;
                while (walked + span.Length <= RampCourseMetres)
                {
                    walked += span.Length;
                    string id = exit ? span.EndId : span.StartId;
                    Node node = _nodes[id];
                    if (node.Degree != 2 || node.OnBoundary || restricted?.Contains(id) == true) return false;
                    Piece next = node.Pieces.First(p => p != span);
                    if (!IsHighway(next) || IsRamp(next) || !next.Type.OneWay || (next.StartId == id) != exit
                        || next.Road.Name != span.Road.Name || Facts(next)!.Level != Facts(span)!.Level
                        || viaWays?.Contains(next.Road.SourceId) == true || mainline.Contains(next)) return false;
                    var c = Oriented(next, id);
                    var points = Samples(c.A, c.B, c.C, c.D, 24);
                    if (exit) course.AddRange(points.Skip(1));
                    else course.InsertRange(0, points.Reverse().Take(points.Length - 1));
                    mainline.Add(next);

                    RoadPoint[] main = course.ToArray();
                    RampTrim? trim = FindDeparture(join, main, restricted, viaWays);
                    if (trim != null)
                    {
                        var target = new RampJoin(node, exit ? span : next, exit ? next : span, join.Ramp);
                        RoadPoint clear = RoadCurveFit.Evaluate(Oriented(trim.Tail, trim.TailStart), trim.Cut);
                        double desired = Project(Mainline(target), clear).Along;
                        // Reuse a plain node or split its neighbouring span where the ramp clears
                        // the outline. Neither operation skips another mapped junction.
                        foreach (double shift in new[] { desired, desired - 4, desired + 4, 0 })
                        {
                            if (!TrySlide(target, shift, joins, trim, fullMainline: main)) continue;
                            joins.Remove(join.Node.Id);
                            joins.Add(id, target);
                            Note(next, "its plain node became a ramp join where the ramp and carriageway outlines part");
                            Note(span, "its plain node became a ramp join where the ramp and carriageway outlines part");
                            return true;
                        }
                        if (TryTrimInsideSpan(join, span, trim, main, clear, joins)
                            || TryTrimInsideSpan(join, next, trim, main, clear, joins)) return true;
                    }
                    span = next;
                }
                return false;
            }

            private bool TryTrimInsideSpan(RampJoin join, Piece span, RampTrim trim, RoadPoint[] main, RoadPoint clear,
                Dictionary<string, RampJoin> joins)
            {
                const int steps = 64;
                if (Facts(join.Before)!.Level != Facts(join.After)!.Level && Facts(span)!.Level != Facts(join.Ramp)!.Level) return false;
                double minimum = ConnectedMinimumMeters(span.Type);
                var curve = Oriented(span, span.StartId);
                int near = Enumerable.Range(1, steps - 1).OrderBy(i => Distance(RoadCurveFit.Evaluate(curve, i / (double)steps), clear)).First();
                var road = Submission(span);
                var source = trim.Course.ToArray();
                string id = "highway:trim:" + join.Node.Id;
                foreach (int index in Enumerable.Range(1, steps - 1).OrderBy(i => Math.Abs(i - near)))
                {
                    double t = index / (double)steps;
                    if (DistanceToPolyline(RoadCurveFit.Evaluate(curve, t), source) > StreetScores.MaximumEndMove) continue;
                    RoadSubmission head = RoadsFinish.Segment(road, 0, t, span.StartId, id);
                    // Reuse the split's point exactly so all three pieces share the same node.
                    if (!FitRamp(join, head.End, main, out var ramp, trim)) continue;
                    RoadSubmission tail = RoadsFinish.Segment(road, t, 1, id, span.EndId);
                    if (RoadsFinish.LengthOf(head) < minimum || RoadsFinish.LengthOf(tail) < minimum) continue;
                    var after = new Piece(span.Order, tail, span.Choice, span.Type) { Interchange = span.Interchange };
                    _pieces.Add(after);
                    Node far = _nodes[span.EndId];
                    far.Pieces.Remove(span);
                    far.Pieces.Add(after);
                    if (joins.TryGetValue(far.Id, out var existing) && existing.Before == span) existing.Before = after;
                    span.EndId = id;
                    WriteRamp(span, span.StartId, new RoadCurveFit.Cubic(head.Start, head.Control1, head.Control2, head.End));
                    Node node = NodeAt(id, head.End);
                    node.Pieces.Add(span);
                    node.Pieces.Add(after);
                    AttachTrimmedRamp(join, node, trim, ramp);
                    joins.Remove(join.Node.Id);
                    joins.Add(id, new RampJoin(node, span, after, trim.Tail) { Original = trim.Course.ToArray(), Trimmed = true });
                    Note(span, "it was split on its mapped curve where the ramp leaves its outline");
                    return true;
                }
                return false;
            }

            private RampTrim? FindDeparture(RampJoin join, RoadPoint[] main, HashSet<string>? restricted, HashSet<string>? viaWays)
            {
                var trim = new RampTrim();
                Piece part = join.Ramp;
                string at = join.Node.Id;
                bool forward = part.StartId == at;
                double walked = 0;
                while (walked < RampCourseMetres && !trim.Stem.Contains(part))
                {
                    var ramp = Oriented(part, at);
                    double width = (part.Type.WidthMeters + Math.Max(join.Before.Type.WidthMeters, join.After.Type.WidthMeters)) / 2;
                    trim.Course.AddRange(Samples(ramp.A, ramp.B, ramp.C, ramp.D, 48));
                    double cut = Departure(main, ramp, width);
                    if (cut >= 0)
                    {
                        trim.Tail = part; trim.TailStart = at; trim.Cut = cut;
                        return trim;
                    }
                    walked += part.Length;
                    at = forward ? part.EndId : part.StartId;
                    Node node = _nodes[at];
                    if (node.Degree != 2 || node.OnBoundary || restricted?.Contains(at) == true) break;
                    Piece next = node.Pieces.First(p => p != part);
                    if (!next.Type.OneWay || !IsRamp(next) || !CanShareHighwayCourse(part, next)
                        || (next.StartId == at) != forward || viaWays?.Contains(next.Road.SourceId) == true) break;
                    trim.Stem.Add(part);
                    part = next;
                }
                return null;
            }

            private bool TrySlide(RampJoin join, double shift, IReadOnlyDictionary<string, RampJoin> joins, RampTrim? trim = null, bool commit = true,
                RoadPoint[]? fullMainline = null)
            {
                if (Math.Abs(shift) < 0.1 && trim == null) return true;
                if (Facts(join.Before)!.Level != Facts(join.After)!.Level) return false;
                Piece donor = shift < 0 ? join.Before : join.After;
                Piece recipient = shift < 0 ? join.After : join.Before;
                double move = Math.Abs(shift);
                if (donor.Length - move < ConnectedMinimumMeters(donor.Type)) return false;
                var main = fullMainline ?? Mainline(join);
                var original = Oriented(join.Ramp, join.Node.Id);
                RoadCurveFit.Cubic ramp = default;
                bool Adjust(RoadPoint newJoin)
                {
                    if (!FitRamp(join, newJoin, main, out ramp, trim)) return false;
                    if (join.Trimmed && trim == null && !LeavesOutline(ramp, main, join, join.Ramp.Type)) return false;
                    double overlap = Overlap(join, ramp, trim?.Tail.Type);
                    return trim != null || overlap <= Overlap(join, original) + 0.1;
                }
                if (move < 0.1 ? !Adjust(join.Node.Position) : TryMoveJointOnce(recipient, donor, join.Node, move, 0.5, commit, Adjust, splitLong: true) < 0) return false;
                if (!commit) return true;
                if (recipient.Length > RoadCurveFit.MaximumLengthMetres) SplitForJoin(recipient, join.Node.Id, joins);
                string note = trim != null
                    ? "its parallel stem was trimmed back where the ramp and its mapped carriageway part"
                    : "its join slid along its mapped carriageway to leave room between ramp joins";
                if (trim != null) AttachTrimmedRamp(join, join.Node, trim, ramp);
                else { WriteRamp(join.Ramp, join.Node.Id, ramp); Note(join.Ramp, note); }
                if (move >= 0.1)
                {
                    string mainlineNote = trim != null
                        ? "a ramp join moved along this carriageway to where the ramp and carriageway outlines part"
                        : "a ramp join moved along this carriageway to leave room between joins";
                    Note(donor, mainlineNote);
                    Note(recipient, mainlineNote);
                }
                return true;
            }

            private static bool LeavesOutline(RoadCurveFit.Cubic ramp, RoadPoint[] main, RampJoin join, RoadType type)
            {
                double mainHalfWidth = Math.Max(join.Before.Type.WidthMeters, join.After.Type.WidthMeters) / 2;
                double limit = ConnectedMinimumMeters(type), distance = 0;
                RoadPoint previous = ramp.A;
                bool outside = false;
                foreach (RoadPoint point in Samples(ramp.A, ramp.B, ramp.C, ramp.D, 64).Skip(1))
                {
                    double step = Distance(previous, point);
                    var projection = Project(main, point);
                    double parallel = step <= 1e-9 ? 1 : Math.Abs((point.X - previous.X) * projection.Dx + (point.Z - previous.Z) * projection.Dz) / step;
                    outside = Math.Abs(projection.Side) >= mainHalfWidth + type.WidthMeters * parallel / 2 - 0.05;
                    distance += step;
                    if (distance > limit && !outside) return false;
                    previous = point;
                }
                return distance >= limit && outside;
            }

            private void AttachTrimmedRamp(RampJoin join, Node at, RampTrim trim, RoadCurveFit.Cubic ramp)
            {
                const string note = "its parallel stem was trimmed back where the ramp and its mapped carriageway part";
                foreach (Piece part in trim.Stem)
                {
                    Note(part, note);
                    Remove(part);
                    _builtByNeighbour.Add(part.Road.Feature);
                }
                if (trim.TailStart != at.Id)
                {
                    _nodes[trim.TailStart].Pieces.Remove(trim.Tail);
                    if (trim.Tail.StartId == trim.TailStart) trim.Tail.StartId = at.Id;
                    else trim.Tail.EndId = at.Id;
                    at.Pieces.Add(trim.Tail);
                }
                join.Ramp = trim.Tail;
                join.Original = trim.Course.ToArray();
                join.Trimmed = true;
                WriteRamp(join.Ramp, at.Id, ramp);
                Note(join.Ramp, note);
            }

            private void SplitForJoin(Piece piece, string near, IReadOnlyDictionary<string, RampJoin> joins)
            {
                bool atStart = piece.StartId == near;
                string far = atStart ? piece.EndId : piece.StartId;
                var course = new RoadCurveFit.Cubic(piece.A, piece.B, piece.C, piece.D);
                var parts = RoadCurveFit.SplitLong(course).ToArray();
                if (parts.Length != 2) return;
                string id = "highway:join:" + piece.StartId + ":" + piece.EndId;
                var kept = atStart ? parts[0] : parts[1];
                var other = atStart ? parts[1] : parts[0];
                var road = piece.Road;
                var created = new Piece(piece.Order, new RoadSubmission(road.Feature, road.SourceId, road.PieceId, piece.Type.PrefabId,
                    atStart ? id : far, atStart ? far : id, other.A, other.B, other.C, other.D, road.Name), piece.Choice, piece.Type)
                { Interchange = piece.Interchange };
                _pieces.Add(created);
                _nodes[far].Pieces.Remove(piece);
                _nodes[far].Pieces.Add(created);
                if (atStart) piece.EndId = id;
                else piece.StartId = id;
                WriteRamp(piece, piece.StartId, kept);
                Node node = NodeAt(id, atStart ? kept.D : kept.A);
                node.Pieces.Add(piece);
                node.Pieces.Add(created);
                if (joins.TryGetValue(far, out RampJoin? next))
                {
                    if (next.Before == piece) next.Before = created;
                    if (next.After == piece) next.After = created;
                }
            }

            private static RoadCurveFit.Cubic Oriented(Piece p, string start) => p.StartId == start
                ? new RoadCurveFit.Cubic(p.A, p.B, p.C, p.D) : new RoadCurveFit.Cubic(p.D, p.C, p.B, p.A);

            private static RoadPoint[] Mainline(RampJoin join)
            {
                var before = Oriented(join.Before, join.Node.Id);
                var after = Oriented(join.After, join.Node.Id);
                return Enumerable.Range(-24, 49).Select(i => RoadCurveFit.Evaluate(i < 0 ? before : after, Math.Abs(i) / 24d)).ToArray();
            }

            private static (double Along, double Side, double Distance, double Dx, double Dz) Project(RoadPoint[] main, RoadPoint p)
            {
                double along = -Enumerable.Range(0, 24).Sum(i => Distance(main[i], main[i + 1]));
                (double Along, double Side, double Distance, double Dx, double Dz) best = (0, 0, double.PositiveInfinity, 0, 0);
                for (int i = 1; i < main.Length; i++)
                {
                    RoadPoint a = main[i - 1], b = main[i];
                    double length = Distance(a, b);
                    if (length < 1e-6) continue;
                    double x = (b.X - a.X) / length, z = (b.Z - a.Z) / length;
                    double t = Math.Max(0, Math.Min(length, x * (p.X - a.X) + z * (p.Z - a.Z)));
                    double d = Distance(p, new RoadPoint(a.X + t * x, a.Z + t * z));
                    if (d < best.Distance) best = (along + t, x * (p.Z - a.Z) - z * (p.X - a.X), d, x, z);
                    along += length;
                }
                return best;
            }

            private static double Departure(RoadPoint[] main, RoadCurveFit.Cubic ramp, double width)
            {
                for (int i = 1; i <= 48; i++)
                {
                    double t = i / 48d;
                    if (Math.Abs(Project(main, RoadCurveFit.Evaluate(ramp, t)).Side) >= width) return t;
                }
                return -1;
            }

            private static bool FitRamp(RampJoin join, RoadPoint at, RoadPoint[] main, out RoadCurveFit.Cubic result, RampTrim? trim = null, double cut = 0)
            {
                Piece piece = trim?.Tail ?? join.Ramp;
                var old = Oriented(piece, trim?.TailStart ?? join.Node.Id);
                RoadPoint[] original = trim != null ? trim.Course.ToArray() : join.Original;
                cut = trim?.Cut ?? cut;
                var aim = RoadCurveFit.Evaluate(old, cut > 0 ? cut : 0.25);
                double side = Project(main, aim).Side;
                double length = Distance(at, old.D);
                var startDirection = Direction(at, aim, old.D, old.D);
                var endDirection = Direction(old.D, old.C, old.B, old.A);
                double near = Math.Min(Distance(at, aim) / 2, length / 3);
                double far = Math.Min(Distance(cut == 0 ? old.A : aim, old.D) / 3, length / 3);
                var tail = Samples(old.A, old.B, old.C, old.D, 32).Skip((int)Math.Ceiling(cut * 32)).ToArray();
                var line = Project(main, at);
                var outward = new RoadPoint(-line.Dz * Math.Sign(side), line.Dx * Math.Sign(side));
                var normalAim = Along(at, outward, (piece.Type.WidthMeters + Math.Max(join.Before.Type.WidthMeters, join.After.Type.WidthMeters)) / 2);
                foreach ((RoadPoint start, double endScale) in trim == null
                    ? new[] { (Along(at, startDirection, near), 1d) }
                    : new[] { (Along(at, startDirection, near), 1d), (Along(at, startDirection, Math.Min(2 * near, length / 2)), 0.75),
                        (normalAim, 0.75), (normalAim, 1d) })
                {
                    var b = start;
                    var c = Along(old.D, endDirection, far * endScale);
                    var curve = new RoadCurveFit.Cubic(at, b, c, old.D);
                    if (trim != null && !LeavesOutline(curve, main, join, piece.Type)) continue;
                    var changed = Samples(at, b, c, old.D, 32);
                    if (Math.Abs(side) > 0.5 && changed.Skip(1).Any(p => Project(main, p).Side * Math.Sign(side) < -0.5)) continue;
                    if (!changed.All(p => DistanceToPolyline(p, original) <= StreetScores.MaximumEndMove + 1e-6)
                        || DistanceToPolyline(aim, changed) > (cut > 0 ? 5 : StreetScores.MaximumEndMove)
                        || !tail.All(p => DistanceToPolyline(p, changed) <= StreetScores.MaximumEndMove)
                        || RoadCurveFit.MinimumRadius(at, b, c, old.D) < piece.Type.WidthMeters / 2) continue;
                    double fitted = RoadCurveFit.Length(curve);
                    if (fitted < ConnectedMinimumMeters(piece.Type) || fitted > RoadCurveFit.MaximumLengthMetres) continue;
                    result = curve;
                    return true;
                }
                result = default;
                return false;
            }

            private static double Overlap(RampJoin join, RoadCurveFit.Cubic ramp, RoadType? type = null) =>
                StreetScores.ParallelOverlapMetres(AsRoad(ramp), Submission(join.Before), (type ?? join.Ramp.Type).WidthMeters, join.Before.Type.WidthMeters)
                + StreetScores.ParallelOverlapMetres(AsRoad(ramp), Submission(join.After), (type ?? join.Ramp.Type).WidthMeters, join.After.Type.WidthMeters);

            private static RoadSubmission AsRoad(RoadCurveFit.Cubic c) =>
                new RoadSubmission("", "", "", "", "", "", c.A, c.B, c.C, c.D);

            private static void WriteRamp(Piece ramp, string join, RoadCurveFit.Cubic c)
            {
                if (ramp.StartId == join) { ramp.A = c.A; ramp.B = c.B; ramp.C = c.C; ramp.D = c.D; }
                else { ramp.A = c.D; ramp.B = c.C; ramp.C = c.B; ramp.D = c.A; }
                ramp.Measure();
            }
        }
    }
}
