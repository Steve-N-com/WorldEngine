using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WorldEngine.Core.Roads
{
    /// <summary>
    /// How many travel lanes a road has in each direction, from its class and its OpenStreetMap
    /// lane tags. The defaults for untagged roads are the one table below; <c>lanes</c>,
    /// <c>lanes:forward</c>/<c>lanes:backward</c>, <c>lanes:both_ways</c> and <c>turn:lanes</c>
    /// override them.
    /// </summary>
    public static class RoadLanes
    {
        // Untagged roads: travel lanes in each direction of a two-way road, and of a one-way road.
        // Ordinary streets and service roads are the game's small two-lane road; a secondary road
        // is two lanes unless tagged (its one-way carriageways are mostly tagged with two lanes,
        // so that is their default); primary and trunk roads are four lanes, motorway carriageways
        // two, and every link road (ramp or slip road) one.
        private static readonly Dictionary<RoadClass, (int TwoWay, int OneWay)> Defaults = new Dictionary<RoadClass, (int, int)>
        {
            { RoadClass.Motorway, (2, 2) },
            { RoadClass.MotorwayLink, (1, 1) },
            { RoadClass.Trunk, (2, 2) },
            { RoadClass.Primary, (2, 2) },
            { RoadClass.Secondary, (1, 2) },
            { RoadClass.Tertiary, (1, 1) },
            { RoadClass.Unclassified, (1, 1) },
            { RoadClass.Residential, (1, 1) },
            { RoadClass.LivingStreet, (1, 1) },
            { RoadClass.Service, (1, 1) },
            { RoadClass.Track, (1, 1) },
        };

        /// <summary>Travel lanes in each direction of an untagged road (the one direction of a one-way road).</summary>
        public static int Default(RoadClass roadClass, bool link, bool oneWay)
        {
            if (link) return 1;
            (int twoWay, int one) = Defaults.TryGetValue(roadClass, out var d) ? d : (1, 1);
            return oneWay ? one : twoWay;
        }

        /// <summary>
        /// Travel lanes in each direction (the one direction of a one-way road), at least one.
        /// A two-way road's odd lane is a shared centre turn lane unless <c>lanes:both_ways</c>
        /// says otherwise, and lanes that only turn or end (<c>turn:lanes</c> with one value per
        /// lane) are not travel lanes, so a road keeps one type up to its junctions.
        /// </summary>
        public static int PerDirection(RoadClass roadClass, bool link, bool oneWay, IReadOnlyDictionary<string, string> tags)
            => MappedPerDirection(roadClass, oneWay, tags) ?? Default(roadClass, link, oneWay);

        internal static int? MappedPerDirection(RoadClass roadClass, bool oneWay, IReadOnlyDictionary<string, string> tags)
        {
            if (tags == null) throw new ArgumentNullException(nameof(tags));
            int? lanes = Count(tags, "lanes");
            // Motorways keep their exit-only lanes up to the ramp that takes them.
            if (roadClass == RoadClass.Motorway || roadClass == RoadClass.MotorwayLink) tags = WithoutTurnLanes(tags);
            if (oneWay)
                return lanes.HasValue ? Travel(lanes.Value, tags, "turn:lanes") : null;

            int? forward = Count(tags, "lanes:forward"), backward = Count(tags, "lanes:backward");
            if (forward.HasValue && backward.HasValue)
                return Math.Max(Travel(forward.Value, tags, "turn:lanes:forward"), Travel(backward.Value, tags, "turn:lanes:backward"));
            if (!lanes.HasValue) return null;
            int shared = Count(tags, "lanes:both_ways", allowZero: true) ?? (lanes.Value >= 3 && lanes.Value % 2 == 1 ? 1 : 0);
            int each = Math.Max(1, (lanes.Value - shared) / 2);
            // Turn lanes tagged per direction come off that direction.
            int? f = TurnOnly(each, tags, "turn:lanes:forward"), b = TurnOnly(each, tags, "turn:lanes:backward");
            if (f.HasValue || b.HasValue) each = Math.Max(each - (f ?? 0), each - (b ?? 0));
            return Math.Max(1, each);
        }

        private static IReadOnlyDictionary<string, string> WithoutTurnLanes(IReadOnlyDictionary<string, string> tags) =>
            tags.Where(t => !t.Key.StartsWith("turn:lanes", StringComparison.Ordinal)).ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal);

        // Lanes minus the lanes that only turn or end; all of them when every lane turns.
        internal static int Travel(int lanes, IReadOnlyDictionary<string, string> tags, string turnKey)
        {
            int? turnOnly = TurnOnly(lanes, tags, turnKey);
            if (!turnOnly.HasValue || turnOnly.Value >= lanes) return Math.Max(1, lanes);
            return lanes - turnOnly.Value;
        }

        // How many lanes of turn:lanes only turn or end, or null when the tag is absent or does
        // not have one value per lane.
        private static int? TurnOnly(int lanes, IReadOnlyDictionary<string, string> tags, string key)
        {
            if (!tags.TryGetValue(key, out string? value) || value == null) return null;
            string[] perLane = value.Split('|');
            if (perLane.Length != lanes) return null;
            return perLane.Count(lane => !IsTravelLane(lane));
        }

        private static bool IsTravelLane(string lane)
        {
            string[] directions = lane.Split(';').Select(x => x.Trim()).Where(x => x.Length != 0).ToArray();
            return directions.Length == 0 || directions.Any(x => x == "through" || x == "none");
        }

        private static int? Count(IReadOnlyDictionary<string, string> tags, string key, bool allowZero = false)
        {
            if (!tags.TryGetValue(key, out string? value) || value == null) return null;
            if (!int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)) return null;
            return n > 0 || (allowZero && n == 0) ? n : (int?)null;
        }
    }
}
