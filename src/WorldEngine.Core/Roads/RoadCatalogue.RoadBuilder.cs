using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WorldEngine.Core.Roads
{
    public sealed partial class RoadCatalogue
    {
        internal RoadTypeChoice? FindStreet(RoadClass roadClass, RoadDirection direction, int lanes, bool bikeLanes,
            IReadOnlyDictionary<string, string> tags, int level)
        {
            RoadTypeChoice? vanilla = Find(roadClass, direction, lanes, bikeLanes);
            if (vanilla == null || RoadBuilderTypes.Count == 0 || roadClass <= RoadClass.Trunk
                || Tag("highway").EndsWith("_link", StringComparison.Ordinal)) return vanilla;

            bool oneWay = direction == RoadDirection.OneWay;
            bool reversed = Tag("oneway") == "-1";
            int forward = lanes, backward = oneWay ? 0 : lanes;
            int? mappedForward = Count("lanes:forward"), mappedBackward = Count("lanes:backward"), total = Count("lanes");
            if (!oneWay && mappedForward is int f && mappedBackward is int b
                && (!total.HasValue || (long)f + b + (Count("lanes:both_ways") ?? 0) == total.Value))
            {
                forward = RoadLanes.Travel(f, tags, "turn:lanes:forward");
                backward = RoadLanes.Travel(b, tags, "turn:lanes:backward");
            }
            else if (oneWay && !total.HasValue && (reversed ? mappedBackward : mappedForward) is int oneWayLanes)
                forward = RoadLanes.Travel(oneWayLanes, tags, "turn:lanes");

            double? mappedWidth = Width(Tag("width"));
            bool accessStreet = roadClass is RoadClass.Service or RoadClass.LivingStreet or RoadClass.Track;
            bool narrowByWidth = forward == 1 && backward == (oneWay ? 0 : 1) && mappedWidth <= (oneWay ? 6 : 9);
            bool allowAlley = accessStreet || narrowByWidth;
            double laneWidth = 3d * (forward + (double)backward);
            double minimumWidth = !accessStreet && !mappedWidth.HasValue ? laneWidth + 4 : 0;
            string sidewalk = Tag("sidewalk");
            string right = reversed ? "left" : "right", left = reversed ? "right" : "left";
            bool sidewalkLeft = HasSidewalk(left), sidewalkRight = HasSidewalk(right);
            int sidewalks = (sidewalkLeft ? 1 : 0) + (sidewalkRight ? 1 : 0);
            bool parkingLeft = HasParking(left), parkingRight = HasParking(right);
            int parking = (parkingLeft ? 1 : 0) + (parkingRight ? 1 : 0);
            bool median = Tag("divider") == "median" || Tag("median") == "yes";
            // Separately mapped sidewalks still leave an ordinary street with a full kerb profile.
            double width = mappedWidth ?? (laneWidth + (accessStreet ? sidewalks + 2 : 4) + 2 * parking
                + (bikeLanes ? 3 : 0) + (median ? 2 : 0));

            // A recipe must have the right direction and a usable composition at this level.
            // The fixed one-sided recipes have their facilities on the right of the course.
            var baseline = Score(vanilla.Best);
            RoadType? best = null;
            foreach (RoadType type in RoadBuilderTypes)
            {
                // The experimental six-lane section is reserved for the selected crossings.
                if (type.HasMedian && type.ForwardLanes == 3 && type.PrefabId.EndsWith(RoadBuilderRecipe.WideMedian.Id, StringComparison.Ordinal)) continue;
                if (!type.BuildsOnGround || type.UpgradeOnly || type.Highway || type.OneWay != oneWay
                    || !type.ForwardLanes.HasValue || !type.BackwardLanes.HasValue
                    || level > 0 && !type.SupportsElevated || level < 0 && !type.SupportsTunnel
                    || type.WidthMeters < minimumWidth || type.IsRoadBuilderAlley && !allowAlley
                    || allowAlley && type.Sidewalks != sidewalks || type.Sidewalks == 1 && (sidewalks != 1 || !sidewalkRight)
                    || type.ParkingLanes > parking || type.ParkingLanes == 1 && !parkingRight
                    || !bikeLanes && type.BikeLanes > 0 || !median && type.HasMedian) continue;
                var score = Score(type);
                if (score.CompareTo(baseline) >= 0) continue;
                best = type;
                baseline = score;
            }
            return best == null ? vanilla : new RoadTypeChoice(best, Array.Empty<RoadType>(), vanilla.Best);

            (long Lanes, double Width, int Parking, int Bike, int Median) Score(RoadType type) =>
                (Math.Abs((long)(type.ForwardLanes ?? 0) - forward) + Math.Abs((long)(type.BackwardLanes ?? 0) - backward),
                    Math.Abs(type.WidthMeters - width), Math.Abs((type.ParkingLanes ?? 0) - parking),
                    (type.BikeLanes > 0) == bikeLanes ? 0 : 1, type.HasMedian == median ? 0 : 1);

            string Tag(string name) => tags.TryGetValue(name, out string? value) ? value : string.Empty;
            int? Count(string name) => int.TryParse(Tag(name), NumberStyles.None, CultureInfo.InvariantCulture, out int count) && count > 0 ? count : null;

            bool HasSidewalk(string side)
            {
                string value = Tag("sidewalk:" + side);
                if (value.Length == 0) value = Tag("sidewalk:both");
                return value.Length != 0 ? value == "yes" : sidewalk.Length != 0
                    ? sidewalk == "both" || sidewalk == "yes" || sidewalk == side
                    : !narrowByWidth && roadClass is not (RoadClass.Service or RoadClass.Track);
            }

            bool HasParking(string side)
            {
                string value = Tag("parking:" + side);
                if (value.Length == 0) value = Tag("parking:lane:" + side);
                if (value.Length == 0) value = Tag("parking:both");
                if (value.Length == 0) value = Tag("parking:lane:both");
                if (value.Length == 0) value = Tag("parking:lane");
                return value == "lane" || value == "parallel";
            }
        }

        private static double? Width(string tag)
        {
            string value = tag.Trim();
            if (value.EndsWith("m", StringComparison.Ordinal)) value = value.Substring(0, value.Length - 1).TrimEnd();
            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double width)
                && width > 0 && !double.IsInfinity(width) ? width : (double?)null;
        }
    }
}
