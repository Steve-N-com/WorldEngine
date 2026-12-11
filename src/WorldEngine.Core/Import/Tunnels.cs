using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Transport;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Tunnels in the Roads Layer: every run of tunnel pieces (OpenStreetMap tunnel=* other than a
    /// building passage, a road on a negative layer, or location=underground) is planned by the
    /// bridges' machinery mirrored downward (<see cref="Bridges"/>): its road surface follows the
    /// straight line between its portals, lowered where it must stay under the ground, water or roads
    /// above it, and its portals ramp down the approach roads (open cuts) within the same grade limits,
    /// approach roads shared by several tunnels carrying the lower envelope. Tunnels are planned after
    /// the bridges, shallowest level first, so a layer -2 tunnel passes under a layer -1 tunnel.
    /// </summary>
    /// <remarks>
    /// What the game does with it (CS2 1.6.4f1 Game.dll, read-only; see the overhaul notes, roads.md):
    /// NetCompositionHelpers.GetElevationFlags gives an edge the Tunnel composition when at its start,
    /// middle and end the lower edge side is at least 2 x m_ElevationLimit (8 m for roads) below the
    /// terrain and at one of them both sides are 3 x m_ElevationLimit (12 m) below; between 4 m and that
    /// it is Lowered (an open cut with retaining walls). ValidationHelpers.CheckSurface skips the
    /// InWater check for Tunnel compositions, so a tunnel may pass under a river or the sea; an open
    /// cut may not. CourseSplitSystem keeps a course whose end elevation is 4 m or more below the
    /// terrain at or under the straight line between its end heights (and at the shallower end's
    /// depth under any dip in the terrain), ignoring water.
    /// </remarks>
    public static class Tunnels
    {
        /// <summary>
        /// The tunnel's road surface below the ground (the lowest point across its width), below the
        /// bed of water above it and below the road surface of a road above it: 0.5 m more than the
        /// 12 m at which the game builds a road as a tunnel (3 x NetGeometryData.m_ElevationLimit).
        /// Portal ramps on the approach roads descend to it within the bridges' grade limits.
        /// </summary>
        public const double DepthMetres = 12.5d;

        /// <summary>
        /// How far a tunnel may stand above the ground at its centreline where nothing is above it
        /// (ticket #75): less than the 4 m (NetGeometryData.m_ElevationLimit) within which the game
        /// builds a road as a ground road and shapes the terrain up or down to it, as its own road tool
        /// does. Without it, a dip in the ground inside the tunnel (a 30 m elevation model under a
        /// cliff) lowered the approach roads into trenches to stay under it.
        /// </summary>
        public const double AboveGroundMetres = 3.5d;

        /// <summary>Start of the reason for a tunnel that cannot descend deep enough in time.</summary>
        public const string TooSteepReason = "the tunnel was not built: too steep";

        /// <summary>The report note on an approach road lowered on the ramp down to a tunnel portal.</summary>
        public const string RampReason = "lowered on the ramp down to a tunnel";

        /// <summary>
        /// A way mapped as a tunnel on a positive layer and not as underground (ticket #129): a covered way inside
        /// a building above the ground, such as the Port Authority Bus Terminal's upper-floor bus roads (tunnel=yes,
        /// layer=3). It is built raised at its layer; planned as a tunnel it was sunk 12.5 m and pulled the
        /// streets and bus ramps joining it down into cuts.
        /// </summary>
        internal static bool IsCoveredAbove(TransportWay way) => way.Semantics.IsTunnel && (way.Semantics.Layer ?? 0) > 0
            && !string.Equals(way.Semantics.Tunnel, "building_passage", StringComparison.OrdinalIgnoreCase)
            && !way.Tags.Any(t => t.Key == "location" && string.Equals(t.Value, "underground", StringComparison.OrdinalIgnoreCase));

        /// <summary>The report note on a way <see cref="IsCoveredAbove"/>.</summary>
        internal const string CoveredAboveNote = "mapped as a tunnel on a positive layer (a covered way in a building above the ground): built raised at its layer, not as a tunnel";

        /// <summary>Road tunnels and underground roads. A building passage at ground level is a surface road; a covered way on a positive layer is raised.</summary>
        internal static bool IsMapped(TransportWay way) => !way.Semantics.IsBridge && !IsCoveredAbove(way)
            && ((way.Semantics.IsTunnel && !string.Equals(way.Semantics.Tunnel, "building_passage", StringComparison.OrdinalIgnoreCase))
                || way.Semantics.Layer < 0
                || way.Tags.Any(t => t.Key == "location" && string.Equals(t.Value, "underground", StringComparison.OrdinalIgnoreCase)));

        private const string MappedEnds = ". The tunnel's mapped ends are at ";

        /// <summary>The cover from which the game builds a road as a tunnel, and from which as an open cut (3 x and 1 x NetGeometryData.m_ElevationLimit).</summary>
        internal const double GameTunnelMetres = 12d, GameCutMetres = 4d;

        internal const string OpenCutNote = "built as an open cut, not a tunnel: ";
        internal const string GroundNote = "built at ground level, not as a tunnel: nothing passes over it and the ground above is too shallow for the game to cover it";

        /// <summary>
        /// Says so when a mapped tunnel does not come out as a tunnel (review of 2026-12-01): a tunnel
        /// with nothing above it may be planned at the ground or in a cut too shallow for the game's
        /// tunnel, and was reported Built without a word. A piece counts as a tunnel when both its ends
        /// are 8 m or more down and one is 12 m or more (the game's rule at an edge's ends).
        /// </summary>
        private static void ReportCover(RoadsPlan plan, IList<ReportEntry> entries, Dictionary<string, TransportWay> mapped)
        {
            ILookup<string, RoadSubmission> pieces = plan.Submissions.ToLookup(s => s.Feature, StringComparer.Ordinal);
            for (int i = 0; i < entries.Count; i++)
            {
                ReportEntry e = entries[i];
                if (e.Outcome == Outcome.Skipped || !mapped.ContainsKey(e.Feature) || !pieces.Contains(e.Feature)
                    || e.Reason.Contains(OpenCutNote) || e.Reason.Contains(GroundNote)) continue;
                double deepest = 0d;
                bool tunnel = false;
                foreach (RoadSubmission s in pieces[e.Feature])
                {
                    double a = -s.StartElevationMetres, b = -s.EndElevationMetres;
                    deepest = Math.Max(deepest, Math.Max(a, b));
                    if (Math.Min(a, b) >= 2d * GameCutMetres - 1e-6 && Math.Max(a, b) >= GameTunnelMetres - 1e-6) tunnel = true;
                }
                if (tunnel) continue;
                string note = deepest >= GameCutMetres
                    ? OpenCutNote + "it reaches " + deepest.ToString("0.#", CultureInfo.InvariantCulture) + " m under the ground at its deepest end, and the game covers a piece only when both its ends are 8 m down and one is "
                        + GameTunnelMetres.ToString("0", CultureInfo.InvariantCulture) + " m"
                    : GroundNote;
                entries[i] = new ReportEntry(e.Outcome == Outcome.Built ? Outcome.Approximated : e.Outcome, e.Feature,
                    e.Reason.Length > 0 ? e.Reason + "; " + note : note, e.Count);
            }
        }

        internal static void ReportOmissions(RoadsPlan plan, IList<ReportEntry> entries)
        {
            TransportDataset? source = plan.SourceDataset ?? plan.TilesDataset;
            if (source == null) return;
            var mapped = source.Ways.Where(w => w.Semantics.Highway.Length != 0 && IsMapped(w))
                .ToDictionary(RoadsLayer.FeatureName, StringComparer.Ordinal);
            // A short tunnel can share a submission with its neighbour. If that neighbour is
            // omitted or refused outright, the original tunnel needs its own skipped outcome.
            if (plan.TunnelCarriers.Count > 0)
            {
                var carriers = plan.TunnelCarriers.ToLookup(p => p.Tunnel, p => p.Carrier, StringComparer.Ordinal);
                var outcomes = entries.GroupBy(e => e.Feature, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                var withPieces = new HashSet<string>(plan.Submissions.Select(s => s.Feature), StringComparer.Ordinal);
                var visiting = new HashSet<string>(StringComparer.Ordinal);
                string? WhyMissing(string feature)
                {
                    if (!outcomes.TryGetValue(feature, out ReportEntry? outcome)) return null;
                    if (outcome.Outcome == Outcome.Skipped) return outcome.Reason.Split(new[] { MappedEnds }, 2, StringSplitOptions.None)[0];
                    if (withPieces.Contains(feature) || !carriers.Contains(feature) || !visiting.Add(feature)) return null;
                    string?[] reasons = carriers[feature].Distinct(StringComparer.Ordinal).Select(WhyMissing).ToArray();
                    visiting.Remove(feature);
                    return reasons.All(r => r != null) ? string.Join("; ", reasons.Distinct(StringComparer.Ordinal)) : null;
                }

                for (int i = 0; i < entries.Count; i++)
                {
                    ReportEntry e = entries[i];
                    if (e.Outcome == Outcome.Skipped || !mapped.ContainsKey(e.Feature)) continue;
                    string? why = WhyMissing(e.Feature);
                    if (why != null)
                        entries[i] = new ReportEntry(Outcome.Skipped, e.Feature,
                            "the road carrying its tunnel piece was left out: " + why + "; " + e.Reason, e.Count);
                }
            }
            for (int i = 0; i < entries.Count; i++)
            {
                ReportEntry e = entries[i];
                if (e.Outcome != Outcome.Skipped || e.Reason.Contains(MappedEnds) || !mapped.TryGetValue(e.Feature, out TransportWay? way)) continue;
                var ids = way.OrderedNodeIds;
                if (ids.Count == 0) continue;
                entries[i] = new ReportEntry(e.Outcome, e.Feature,
                    e.Reason.TrimEnd('.') + MappedEnds + At(ids[0]) + " and " + At(ids[ids.Count - 1]), e.Count);
            }

            ReportCover(plan, entries, mapped);

            var covered = new HashSet<string>(source.Ways.Where(w => w.Semantics.Highway.Length != 0 && IsCoveredAbove(w)).Select(RoadsLayer.FeatureName), StringComparer.Ordinal);
            for (int i = 0; i < entries.Count && covered.Count > 0; i++)
            {
                ReportEntry e = entries[i];
                if (e.Outcome == Outcome.Skipped || !covered.Contains(e.Feature) || e.Reason.Contains(CoveredAboveNote)) continue;
                entries[i] = new ReportEntry(e.Outcome == Outcome.Built ? Outcome.Approximated : e.Outcome, e.Feature,
                    e.Reason.Length > 0 ? e.Reason + "; " + CoveredAboveNote : CoveredAboveNote, e.Count);
            }

            string At(long id)
            {
                Wgs84Coordinate p = source.GetNode(id).Coordinate;
                return string.Format(CultureInfo.InvariantCulture, "{0:F6}, {1:F6}", p.LatitudeDegrees, p.LongitudeDegrees);
            }
        }
    }
}
