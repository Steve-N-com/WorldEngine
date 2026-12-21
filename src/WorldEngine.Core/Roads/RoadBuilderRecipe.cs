using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Roads
{
    /// <summary>Versioned cross sections for the optional Road Builder provider.</summary>
    public sealed class RoadBuilderRecipe
    {
        private static readonly (string Name, double Width) Sidewalk = ("Sidewalk 2", 2);
        private static readonly (string Name, double Width) Shoulder = ("Alley Shoulder 1", 1);
        private static readonly (string Name, double Width) Parking = ("RB Parking Section Parallel NoMarking", 2);
        private static readonly (string Name, double Width) ParkingSidewalk = ("Sidewalk With Parking 5", 5);
        private static readonly (string Name, double Width) BikeSidewalk = ("Sidewalk With Bikelane 3.5", 3.5);
        private static readonly (string Name, double Width) Median = ("RB Median 2", 2);
        private static readonly (string Name, double Width) Drive = ("Car Drive Section 3", 3);
        // Road Builder 0.8's car lane with the "Tram" transport option (CarGroupPrefab): the game's own
        // section, a 3 m car lane whose tram piece carries a tram track in the same lane. Road Builder
        // gives a road with a tram track lane the TramTrack and OppositeTramTrack edge states, so every
        // edge of the type has its tram tracks without an upgrade.
        private static readonly (string Name, double Width) TramDrive = ("Car Drive Section 3 - Transport Tram Option", 3);

        // Only registered for the divided crossing trial.
        public static RoadBuilderRecipe WideMedian { get; } =
            new RoadBuilderRecipe("arterial-3-plus-3-median", "Arterial 3+3 Median", 3, 3, Sidewalk, Sidewalk, median: true);

        public static IReadOnlyList<RoadBuilderRecipe> All { get; } = Array.AsReadOnly(new[]
        {
            new RoadBuilderRecipe("local-1-plus-1", "Local 1+1", 1, 1, Sidewalk, Sidewalk),
            new RoadBuilderRecipe("oneway-1", "Oneway 1", 1, 0, Sidewalk, Sidewalk),
            new RoadBuilderRecipe("alley-oneway-1", "Oneway Alley 1", 1, 0, Shoulder, Shoulder),
            new RoadBuilderRecipe("alley-1-plus-1", "Alley 1+1", 1, 1, Shoulder, Shoulder),
            new RoadBuilderRecipe("local-single-sidewalk", "Local Single Sidewalk", 1, 1, Shoulder, Sidewalk),
            new RoadBuilderRecipe("oneway-1-parking", "Oneway 1 Parking", 1, 0, Sidewalk, Sidewalk, parking: true),
            new RoadBuilderRecipe("local-single-parking", "Local Single Parking", 1, 1, Sidewalk, Sidewalk, parking: true),
            new RoadBuilderRecipe("local-double-parking", "Local Double Parking", 1, 1, ParkingSidewalk, ParkingSidewalk),
            new RoadBuilderRecipe("local-bike", "Local Bike", 1, 1, BikeSidewalk, BikeSidewalk),
            new RoadBuilderRecipe("oneway-2", "Oneway 2", 2, 0, Sidewalk, Sidewalk),
            new RoadBuilderRecipe("oneway-3", "Oneway 3", 3, 0, Sidewalk, Sidewalk),
            new RoadBuilderRecipe("collector-2-plus-1", "Collector 2+1", 2, 1, Sidewalk, Sidewalk),
            new RoadBuilderRecipe("arterial-2-plus-2", "Arterial 2+2", 2, 2, Sidewalk, Sidewalk),
            new RoadBuilderRecipe("arterial-2-plus-2-median", "Arterial 2+2 Median", 2, 2, Sidewalk, Sidewalk, median: true)
        });

        /// <summary>
        /// Each recipe with tram tracks in its innermost car lane of each direction that carries them
        /// (ticket 178): the same sections and width, one drive section swapped for the tram option.
        /// A one-way recipe has one variant, tram in its direction of travel; a two-way recipe has
        /// both directions, forward only and backward only.
        /// </summary>
        public static IReadOnlyList<RoadBuilderRecipe> TramVariants { get; } = Array.AsReadOnly(All.SelectMany(r => r.BackwardLanes == 0
            ? new[] { r.WithTram(true, false, "-tram", " Tram") }
            : new[] { r.WithTram(true, true, "-tram", " Tram"), r.WithTram(true, false, "-tram-forward", " Tram Forward"),
                r.WithTram(false, true, "-tram-backward", " Tram Backward") }).ToArray());

        private readonly (string Name, double Width) _left, _right;
        private readonly bool _parking;

        private RoadBuilderRecipe(string id, string name, int forward, int backward,
            (string Name, double Width) left, (string Name, double Width) right, bool parking = false, bool median = false,
            bool tramForward = false, bool tramBackward = false, string? tramOf = null)
        {
            Key = id;
            // v2 (ticket 184): the types carry zoning, water pipes, power cables and traffic lights like the game's own streets.
            // Road Builder keeps a type by its id, so the v1 types made without them are left alone.
            Id = "WorldEngine." + id + ".v2";
            Name = "WE " + name;
            ForwardLanes = forward;
            BackwardLanes = backward;
            TramForward = tramForward;
            TramBackward = tramBackward;
            TramOf = tramOf;
            _left = left; _right = right; _parking = parking;
            Sidewalks = (left == Shoulder ? 0 : 1) + (right == Shoulder ? 0 : 1);
            ParkingLanes = (left == ParkingSidewalk ? 1 : 0) + (right == ParkingSidewalk || parking ? 1 : 0);
            BikeLanes = (left == BikeSidewalk ? 1 : 0) + (right == BikeSidewalk ? 1 : 0);
            HasMedian = median;
            var sections = new List<(string Name, double Width, bool Invert)>();
            Add(left, true);
            // The innermost lane of a direction sits next to the other direction (or the left kerb of a one-way road).
            for (int i = 0; i < backward; i++) Add(tramBackward && i == backward - 1 ? TramDrive : Drive, true);
            if (median) Add(Median, false);
            for (int i = 0; i < forward; i++) Add(tramForward && i == 0 ? TramDrive : Drive, false);
            if (parking) Add(Parking, false);
            Add(right, false);
            Sections = sections.AsReadOnly();

            void Add((string Name, double Width) section, bool invert) => sections.Add((section.Name, section.Width, invert));
        }

        private string Key { get; }

        private RoadBuilderRecipe WithTram(bool forward, bool backward, string suffix, string label) =>
            new RoadBuilderRecipe(Key + suffix, Name.Substring("WE ".Length) + label, ForwardLanes, BackwardLanes, _left, _right, _parking, HasMedian,
                forward, backward, Id);

        public string Id { get; }
        public string Name { get; }
        public int ForwardLanes { get; }
        public int BackwardLanes { get; }
        public int Sidewalks { get; }
        public int ParkingLanes { get; }
        public int BikeLanes { get; }
        public bool HasMedian { get; }
        /// <summary>
        /// The innermost forward car lane is the tram-option section: it carries a tram track where the edge
        /// has the right side's primary track upgrade, as the stock roads' tram-option lanes do (Road Builder
        /// sets no tram edge state for a road whose only tram lanes are conditional).
        /// </summary>
        public bool TramForward { get; }
        /// <summary>As <see cref="TramForward"/>, the innermost backward car lane (the left side's primary track upgrade).</summary>
        public bool TramBackward { get; }
        /// <summary>The <see cref="Id"/> of the recipe this tram variant was made from; null for a recipe without tram tracks.</summary>
        public string? TramOf { get; }
        public double TargetWidthMeters => Sections.Sum(s => s.Width);
        public IReadOnlyList<(string Name, double Width, bool Invert)> Sections { get; }

        public bool Matches(RoadType road) => road.BuildsOnGround && !road.UpgradeOnly && !road.Highway
            && road.ForwardLanes == ForwardLanes && road.BackwardLanes == BackwardLanes && road.OneWay == (BackwardLanes == 0)
            && road.BikeLanes == BikeLanes && road.ParkingLanes == ParkingLanes
            && Math.Abs(road.WidthMeters - TargetWidthMeters) <= 0.25;

        /// <summary>
        /// A tram variant measured in the composition an edge gets with the import's tram upgrade:
        /// one tram track per tram direction, the same car lanes and the same width as the recipe.
        /// </summary>
        public bool MatchesTramComposition(int carForward, int carBackward, int tramForward, int tramBackward, double widthMeters) =>
            TramOf != null && carForward == ForwardLanes && carBackward == BackwardLanes
            && tramForward == (TramForward ? 1 : 0) && tramBackward == (TramBackward ? 1 : 0)
            && Math.Abs(widthMeters - TargetWidthMeters) <= 0.25;
    }
}
