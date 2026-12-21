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
            // Only repair crossings already collapsed by clean-up. A single street runs between
            // two forks, leaving every outside junction and the cross street connected as before.
            public void FitMedianCrossings()
            {
                var medians = _catalogue.RoadBuilderTypes.Where(t => t.HasMedian && t.BuildsOnGround && !t.UpgradeOnly
                    && !t.Highway && !t.OneWay && t.ForwardLanes == t.BackwardLanes).ToArray();
                if (medians.Length == 0) return;
                var nets = GameShape.Nets(_catalogue, FoldRepair.DefaultNodeOffsetMetres);
                foreach (Node a in _nodes.Values.Where(n => n.Degree == 5 || n.Degree == 6).ToArray())
                {
                    if (a.Degree == 6)
                    {
                        var arms = a.Pieces.Where(p => p.Type.OneWay).ToArray();
                        if (arms.Length == 4 && arms.All(p => p.Road.Name == arms[0].Road.Name))
                            TryMedian(a, a, null, arms);
                    }
                    else if (a.Degree == 5)
                    {
                        // When the cross street is divided too, a narrow two-way link may
                        // have replaced the two overlapping paths between its two halves.
                        Piece? link = a.Pieces.FirstOrDefault(p => !p.Type.OneWay && p.StartId == a.Id && p.Length < 26);
                        if (link == null) continue;
                        Node b = _nodes[link.EndId];
                        if (b == a || b.Degree != 5) continue;
                        var arms = a.Pieces.Concat(b.Pieces).Where(p => p.Type.OneWay && p.Road.Name == link.Road.Name).ToArray();
                        if (arms.Length == 4) TryMedian(a, b, link, arms);
                    }
                }

                void TryMedian(Node a, Node b, Piece? link, Piece[] arms)
                {
                    var local = a.Pieces.Union(b.Pieces).ToArray();
                    if (!arms.Any(p => _catalogue.MedianTrialWays.Contains(p.Road.SourceId))) return;
                    if (a.OnBoundary || b.OnBoundary || a.PreviousPositions.Count == 0 || b.PreviousPositions.Count == 0
                        || _restrictedJunctions?.Contains(a.Id) == true || _restrictedJunctions?.Contains(b.Id) == true
                        || local.Any(p => p.Interchange || p.StartId == p.EndId || _viaWays?.Contains(p.Road.SourceId) == true
                            || Facts(p) is not { Grade: false, Link: false, Highway: false, Level: 0 } || Facts(p)!.Class <= RoadClass.Trunk)) return;
                    int lanes = arms[0].Type.ForwardLanes ?? 0;
                    RoadType? median = medians.FirstOrDefault(t => t.ForwardLanes == lanes);
                    if (median == null || lanes < 2 || arms[0].Road.Name.Length == 0
                        || arms.Any(p => p.Type.ForwardLanes != lanes || IsMinor(p))) return;
                    string Near(Piece p) => p.StartId == a.Id || p.StartId == b.Id ? p.StartId : p.EndId;
                    string Far(Piece p) => Near(p) == p.StartId ? p.EndId : p.StartId;
                    if (arms.Select(Far).Distinct().Count() != 4 || arms.Any(p => Far(p) == a.Id || Far(p) == b.Id)) return;
                    RoadPoint axis = link == null ? Leaving(arms[0], a.Id) : Direction(a.Position, b.Position, b.Position, b.Position);
                    var cross = local.Where(p => p != link && !arms.Contains(p)).ToArray();
                    if (cross.Any(p => Math.Abs(AngleDegrees(axis, Leaving(p, Near(p))) - 90) > 25)) return;
                    if (link == null)
                    {
                        var u = arms.Select(p => Leaving(p, a.Id)).Select(t => AngleDegrees(axis, t) < 90 ? t : new RoadPoint(-t.X, -t.Z)).ToArray();
                        var avg = new RoadPoint(u.Sum(t => t.X), u.Sum(t => t.Z));
                        axis = Direction(default, avg, avg, avg);
                    }
                    var left = arms.Where(p => AngleDegrees(axis, Leaving(p, Near(p))) > 160).ToArray();
                    var right = arms.Where(p => AngleDegrees(axis, Leaving(p, Near(p))) < 20).ToArray();
                    if (left.Length != 2 || right.Length != 2 || left.Any(p => Near(p) != a.Id) || right.Any(p => Near(p) != b.Id)
                        || left.Count(p => p.StartId == a.Id) != 1 || right.Count(p => p.StartId == b.Id) != 1) return;

                    double length = ConnectedMinimumMeters(median) + 1;
                    double shift = link == null ? 0 : Math.Max(0, length - Distance(a.Position, b.Position)) / 2;
                    RoadPoint pa = Along(a.Position, axis, -shift), pb = Along(b.Position, axis, shift);
                    if (!WithinStreetMove(a, pa) || !WithinStreetMove(b, pb)) return;
                    var branchType = _catalogue.RoadBuilderTypes.FirstOrDefault(t => t.OneWay && t.BuildsOnGround && !t.UpgradeOnly
                        && !t.Highway && t.ForwardLanes == lanes && t.Sidewalks == 2 && t.WidthMeters == 4 + lanes * 3);
                    if (branchType == null || arms.Any(p => p.Type.BikeLanes > 0 || p.Type.HasBuiltInTram)) return;
                    var choice = new RoadTypeChoice(median, Array.Empty<RoadType>());
                    var built = new List<Piece>();
                    foreach (var p in cross)
                    {
                        var copy = new Piece(p.Order, Submission(p), p.Choice, p.Type);
                        copy.MoveEnd(Near(p), Near(p) == a.Id ? pa : pb);
                        built.Add(copy);
                    }
                    if (link != null) AddMedian(link, link.Road.PieceId, a.Id, b.Id, pa, pb);
                    if (!Fork(a, pa, left, -1) || !Fork(b, pb, right, 1)) return;
                    if (built.Any(p => p.Length < ConnectedMinimumMeters(p.Type)
                        || RoadCurveFit.MinimumRadius(p.A, p.B, p.C, p.D) < p.Type.WidthMeters / 2)) return;
                    var adjacent = local.SelectMany(p => _nodes[Far(p)].Pieces).Except(local).ToArray();
                    var folds = GameShape.Predict(built.Concat(adjacent).Select(Submission).ToArray(), nets);
                    if (folds.Any(f => f.Node == a.Id || f.Node == b.Id || f.Node.Contains(":median:"))) return;
                    if (folds.Count > 0)
                    {
                        var previous = GameShape.Predict(local.Concat(adjacent).Select(Submission).ToArray(), nets);
                        // GameShape reports only the first fold on a piece. Do not flag an
                        // already failing arm twice, or allow a previously clear arm to fold.
                        if (folds.Count >= previous.Count || folds.Any(f => !previous.Any(old => old.Piece.PieceId == f.Piece.PieceId))) return;
                    }
                    foreach (Piece p in local)
                    {
                        Remove(p);
                        if (shift > 0 || !cross.Contains(p)) Note(p, "the pinched crossing uses one divided street with a Road Builder median");
                    }
                    a.Position = pa;
                    b.Position = pb;
                    foreach (Piece p in built)
                    {
                        _pieces.Add(p);
                        NodeAt(p.StartId, p.A).Pieces.Add(p);
                        NodeAt(p.EndId, p.D).Pieces.Add(p);
                    }

                    void AddMedian(Piece source, string id, string start, string end, RoadPoint from, RoadPoint to)
                    {
                        double step = Distance(from, to) / 3;
                        var road = new RoadSubmission(source.Road.Feature, source.Road.SourceId, id, median.PrefabId,
                            start, end, from, Along(from, axis, step), Along(to, axis, -step), to, source.Road.Name);
                        // Append the new pieces. Renumbering earlier submissions changes the
                        // order of unrelated junction repairs elsewhere on the map.
                        int order = source == link ? source.Order : _pieces.Count + built.Count;
                        built.Add(new Piece(order, road, choice, median));
                    }

                    bool Fork(Node node, RoadPoint at, Piece[] pair, int sign)
                    {
                        var fork = Along(at, axis, sign * length);
                        string id = pair[0].Road.PieceId + ":median:fork";
                        if (sign < 0) AddMedian(pair[0], id, id, node.Id, fork, at);
                        else AddMedian(pair[0], id, node.Id, id, at, fork);
                        int start = built.Count;
                        // Try shallow forks first. The adjacent one-way roads must land
                        // on opposite sides of the centre line without a folded outline.
                        foreach (int dz in new[] { 2, 4, 6, 8, 10, 12, 14, 16 })
                        foreach (int dx in new[] { 12, 9, 6, 15, 4, 18 })
                        {
                            built.RemoveRange(start, built.Count - start);
                            int side = 0;
                            foreach (Piece p in pair)
                            {
                                bool outgoing = p.StartId == node.Id;
                                RoadPoint far = outgoing ? p.D : p.A;
                                double run = sign * ((far.X - fork.X) * axis.X + (far.Z - fork.Z) * axis.Z);
                                double offset = (far.Z - fork.Z) * axis.X - (far.X - fork.X) * axis.Z;
                                if (run < 17 || Math.Abs(offset) < 3 || Math.Abs(offset) > 16) return false;
                                if (Math.Sign(offset) == side) return false;
                                side = Math.Sign(offset);
                                var first = Along(Along(fork, axis, sign * dx), new RoadPoint(-axis.Z, axis.X), Math.Sign(offset) * dz);
                                var type = branchType;
                                var last = Along(far, Leaving(p, Far(p)), run / 3);
                                var r = p.Road;
                                var branch = outgoing
                                    ? new RoadSubmission(r.Feature, r.SourceId, r.PieceId, type.PrefabId, id, p.EndId, fork, first, last, far, r.Name)
                                    : new RoadSubmission(r.Feature, r.SourceId, r.PieceId, type.PrefabId, p.StartId, id, far, last, first, fork, r.Name);
                                built.Add(new Piece(p.Order, branch, new RoadTypeChoice(type, Array.Empty<RoadType>()), type));
                            }
                            var ends = built.Skip(start - 1).ToArray();
                            if (ends.Any(p => RoadCurveFit.MinimumRadius(p.A, p.B, p.C, p.D) < p.Type.WidthMeters / 2)) continue;
                            if (GameShape.Predict(ends.Select(Submission).ToArray(), nets).Count == 0) return true;
                        }
                        return false;
                    }
                }
            }
        }
    }
}
