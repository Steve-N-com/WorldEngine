using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>A kind of map content an Import builds and the player can switch on or off.</summary>
    public enum Layer
    {
        Terrain,
        Water,
        Roads,

        /// <summary>Real street names on the imported roads; needs the Roads Layer.</summary>
        RoadNames,

        /// <summary>Traffic lights, all-way stops and stop or give-way signs where OpenStreetMap maps them; needs the Roads Layer.</summary>
        TrafficControl,

        /// <summary>The game's turning circles on road ends OpenStreetMap marks as turning circles or loops; needs the Roads Layer.</summary>
        CulDeSacs,

        /// <summary>Trees in the real tree cover, parks and orchards; applied after every network Layer.</summary>
        Trees,

        /// <summary>Ground paint: fields on cropland, sand, bare rock, dry grass and forest floor from land cover and OpenStreetMap.</summary>
        Ground,

        /// <summary>
        /// The game's roundabouts on small OpenStreetMap roundabout rings (collapsed to one junction)
        /// and on mini-roundabouts; larger rings stay one-way roads. Needs the Roads Layer.
        /// </summary>
        Roundabouts,

        /// <summary>Surface railway tracks and tram tracks (on the street where a tram runs along one); no stations, stops or subway.</summary>
        Rail,

        /// <summary>Fertile land, forest, ore, oil and groundwater as approximations of the real ones; applied after trees.</summary>
        NaturalResources,

        /// <summary>
        /// Footpaths, cycle paths, shared paths, pedestrian streets and steps from OpenStreetMap,
        /// planned after the roads and joined to them where they meet. Sidewalks and crossings
        /// drawn as their own lines are left out: the roads carry them.
        /// </summary>
        Paths,

        /// <summary>
        /// Outside connections where a motorway, trunk or primary road or a main railway line leaves
        /// the map (the game's own: the road or track ends on the border). Other roads end at the edge.
        /// </summary>
        OutsideConnections,

        /// <summary>
        /// The game's road upgrades on the built roads: bike lanes, wide sidewalks, street trees,
        /// medians and lighting from OpenStreetMap tags, trees mapped along the roads and merged divided roads. Needs the Roads Layer.
        /// </summary>
        RoadUpgrades,

        /// <summary>Map coordinates and regional climate normals at the Import centre.</summary>
        Climate,

        /// <summary>Mapped fences and hedges outside built-up blocks.</summary>
        Fences,

        /// <summary>Mapped passenger stops and stations, held for #122.</summary>
        TransitStops,
    }

    /// <summary>How closely trees stand, and so how many an Import may place at most.</summary>
    public enum TreeDensity
    {
        Low,
        Medium,
        High
    }

    /// <summary>
    /// The road classes an Import builds, on top of the Detail level (a player's request: lay out the
    /// freeways and fill in the rest by hand). A road is built when the Detail level includes it and its
    /// class is chosen here.
    /// </summary>
    [Flags]
    public enum RoadClasses
    {
        None = 0,

        /// <summary>Motorways and trunk roads and their links.</summary>
        Highways = 1,

        /// <summary>Primary and secondary roads and their links.</summary>
        Arterials = 2,

        /// <summary>Tertiary roads and their links.</summary>
        Collectors = 4,

        /// <summary>Every other road the Detail level includes: streets, service roads, tracks.</summary>
        Local = 8,

        All = Highways | Arterials | Collectors | Local
    }

    /// <summary>The panel's choice of road classes: All, or any combination of the four.</summary>
    public static class RoadClassChoice
    {
        /// <summary>The four classes, in the order the panel shows them.</summary>
        public static readonly IReadOnlyList<RoadClasses> Each = new[] { RoadClasses.Highways, RoadClasses.Arterials, RoadClasses.Collectors, RoadClasses.Local };

        /// <summary>"All", or the chosen classes' names joined by commas; the settings file and the reports use it.</summary>
        public static string Text(RoadClasses classes) =>
            Normal(classes) == RoadClasses.All ? "All" : string.Join(", ", Each.Where(c => (classes & c) != 0));

        /// <summary>Reads <see cref="Text"/> back; false for anything else.</summary>
        public static bool TryParse(string? text, out RoadClasses classes)
        {
            classes = RoadClasses.None;
            if (text == null) return false;
            if (text.Trim() == "All") { classes = RoadClasses.All; return true; }
            foreach (string part in text.Split(','))
            {
                RoadClasses one = Each.FirstOrDefault(c => c.ToString() == part.Trim());
                if (one == RoadClasses.None) { classes = RoadClasses.None; return false; }
                classes |= one;
            }
            return classes != RoadClasses.None;
        }

        /// <summary>
        /// The choice after the player presses a chip: "All" chooses everything; a class pressed while
        /// All is chosen starts a combination with that class alone; otherwise it is added or taken out,
        /// and taking out the last one goes back to All.
        /// </summary>
        public static RoadClasses Toggle(RoadClasses current, string chip)
        {
            current = Normal(current);
            RoadClasses one = Each.FirstOrDefault(c => c.ToString() == chip);
            if (chip == "All") return RoadClasses.All;
            if (one == RoadClasses.None) return current;
            if (current == RoadClasses.All) return one;
            return Normal(current ^ one);
        }

        private static RoadClasses Normal(RoadClasses classes)
        {
            classes &= RoadClasses.All;
            return classes == RoadClasses.None ? RoadClasses.All : classes;
        }
    }

    /// <summary>How much of the real road network an Import includes.</summary>
    public enum DetailLevel
    {
        /// <summary>Motorways, trunk, primary, secondary and tertiary roads and their links.</summary>
        MainRoads,

        /// <summary>Main roads plus residential, unclassified and living streets, and service roads
        /// that connect two streets. No driveways, parking aisles, dead-end service roads or private roads.</summary>
        Streets,

        /// <summary>Every driveable road, including driveways, parking aisles, dead-end service roads and tracks.</summary>
        Everything
    }

    /// <summary>How much the playable heights are smoothed to tame noisy elevation data.</summary>
    public enum Smoothing
    {
        Off,
        Light,
        Strong
    }

    /// <summary>What the player asked for: where, at what scale, and which Layers.</summary>
    public sealed class ImportRequest
    {
        /// <summary>Smallest supported scale: 25%, the map shows four times the real-world width.</summary>
        public const double MinimumScale = 0.25d;

        /// <summary>Largest supported scale: 400%, the map shows a quarter of the real-world width.</summary>
        public const double MaximumScale = 4d;

        /// <param name="mapSizeMetres">Width of the playable area in CS2 metres, read from the game.</param>
        /// <param name="scale">CS2 metres per real-world metre; 1 is 1:1. Heights are never scaled by it.</param>
        /// <param name="surroundingsSizeMetres">Width of the game's world heightmap in CS2 metres, read from the game; 0 plans no surroundings.</param>
        /// <param name="smoothing">Smoothing applied to the playable heights.</param>
        public ImportRequest(double latitude, double longitude, IEnumerable<Layer> layers, double mapSizeMetres, double scale = 1d,
            double surroundingsSizeMetres = 0d, Smoothing smoothing = Smoothing.Off)
        {
            Centre = new Wgs84Coordinate(latitude, longitude);
            Layers = (layers ?? throw new ArgumentNullException(nameof(layers))).Where(ImportPlan.ApplyOrder.Contains).Distinct().OrderBy(l => l).ToArray();
            if (double.IsNaN(mapSizeMetres) || double.IsInfinity(mapSizeMetres) || mapSizeMetres <= 0)
                throw new ArgumentOutOfRangeException(nameof(mapSizeMetres), "The map size must be a positive number of metres.");
            if (double.IsNaN(scale) || scale < MinimumScale || scale > MaximumScale)
                throw new ArgumentOutOfRangeException(nameof(scale), scale, "The scale must be between 25% and 400% (1:1 is 100%).");
            MapSizeMetres = mapSizeMetres;
            Scale = scale;
            if (double.IsNaN(surroundingsSizeMetres) || double.IsInfinity(surroundingsSizeMetres) || surroundingsSizeMetres < 0)
                throw new ArgumentOutOfRangeException(nameof(surroundingsSizeMetres), "The surroundings size must be a non-negative number of metres.");
            SurroundingsSizeMetres = surroundingsSizeMetres;
            Smoothing = smoothing;
        }

        public Wgs84Coordinate Centre { get; }

        /// <summary>Width of the playable area in CS2 metres.</summary>
        public double MapSizeMetres { get; }

        /// <summary>
        /// CS2 metres per real-world metre; 1 is 1:1. Above 1 the place is enlarged (the map shows a
        /// smaller real-world area), below 1 it is shrunk (the map shows a larger one). Terrain grid
        /// spacing stays in CS2 metres and heights are not scaled.
        /// </summary>
        public double Scale { get; }

        /// <summary>Width of the real-world square the playable area shows: map size divided by scale.</summary>
        public double RealWorldWidthMetres => MapSizeMetres / Scale;

        public IReadOnlyList<Layer> Layers { get; }

        /// <summary>
        /// Width in CS2 metres of the game's world heightmap, the terrain shown around the playable
        /// area. 0 means none were asked for; no larger than <see cref="MapSizeMetres"/> means the map has none.
        /// </summary>
        public double SurroundingsSizeMetres { get; }

        /// <summary>Smoothing applied to the playable heights.</summary>
        public Smoothing Smoothing { get; }

        /// <summary>
        /// Null uses the regional defaults (Japan and the Netherlands). True also tries preview providers.
        /// False skips national lidar.
        /// </summary>
        public bool? PreferNationalLidar { get; set; }

        public bool Includes(Layer layer) => Layers.Contains(layer);

        /// <summary>The road types that ship with the game; the Roads Layer is skipped without it.</summary>
        public RoadCatalogue? RoadCatalogue { get; set; }

        public FencePrefabCapability? FencePrefab { get; set; }
        public FencePrefabCapability? HedgePrefab { get; set; }

        public DetailLevel DetailLevel { get; set; } = DetailLevel.Streets;

        /// <summary>Which road classes are built, of the roads the Detail level includes.</summary>
        public RoadClasses RoadClasses { get; set; } = RoadClasses.All;

        /// <summary>The map's driving side. One-way streets retain their mapped direction.</summary>
        public bool LeftHandTraffic { get; set; }

        /// <summary>
        /// Whether roads the game refuses as an invalid shape (its outline folds back on itself seen
        /// from above) are built anyway in the Mod's second pass and reported forced. On by default;
        /// the player can turn it off if the forced roads look bad (docs/adr/0003-force-invalid-shape.md).
        /// </summary>
        public bool ForceInvalidShape { get; set; } = true;

        /// <summary>
        /// Ticket #93: ground road ends that the game would refuse as an invalid shape at a sharp
        /// junction are turned a little away from the road they meet (<see cref="ShapeRepair"/>).
        /// On by default; off plans the mapped course unchanged (for comparisons).
        /// </summary>
        public bool TurnSharpEnds { get; set; } = false;

        /// <summary>
        /// Ticket-124: a ground road leaving another at a shallow angle (an exit ramp off a motorway)
        /// shares it for a short stem and leaves where their outlines part, so the game can shape the
        /// junction (<see cref="DivergeStems"/>). On by default; off plans the mapped junction (for comparisons).
        /// </summary>
        public bool CommonStems { get; set; } = true;

        /// <summary>
        /// Ticket-125: a road piece the game would fold at a junction (too short for the cut its junction
        /// needs) is lengthened through the plain node at its other end, or given a narrower type its road
        /// allows (<see cref="FoldRepair"/>). On by default; off plans the pieces as cleaned up (for comparisons).
        /// </summary>
        public bool RepairFolds { get; set; } = true;

        /// <summary>
        /// Ticket-126: before two junctions become one, a service road that would leave the merged junction
        /// within a few degrees of another arm, and whose connection other roads already make, is left out
        /// (the game folds such a junction). On by default; off merges as before (for comparisons).
        /// </summary>
        public bool LeaveOutServiceAlongside { get; set; } = true;

        /// <summary>
        /// Whether the Mod's second passes also switch the game's not-enough-clearance error off.
        /// The game raises it only where the upper road's structure stays above the lower road's
        /// surface (Game.Net.ValidationHelpers.CheckOverlap); roads that really intersect are a
        /// different error. The plan reports every such pair it knows of (RoadsPlan.ClearanceConflicts).
        /// </summary>
        public bool ForceNotEnoughClearance { get; set; } = true;

        /// <summary>
        /// Ticket #98: whether a road part the game still refuses "in water" in the Mod's second pass
        /// (and for nothing else) is tried once more with that error switched off, and reported forced.
        /// The plan already leaves out stretches running over planned water (RoadsFinish); what the
        /// game refuses beyond that is a road edge or end in water spread past the plan (a creek bank,
        /// a quay), where a forced road keeps the network whole. Roads only, not paths or tracks.
        /// </summary>
        public bool ForceInWater { get; set; } = true;

        /// <summary>
        /// Ticket #99: whether a road not tagged as a bridge that crosses a planned creek, river or canal
        /// (often a culvert in reality) gets a short bridge over it (<see cref="WaterCrossings"/>), so it
        /// stays connected, instead of leaving the stretch out. On by default; off for comparisons.
        /// </summary>
        public bool BridgeUnmappedCrossings { get; set; } = true;

        /// <summary>
        /// Null (the default): roads from OpenStreetMap, falling back to the map tiles when it does not
        /// answer. A value uses that road source alone, with no fallback (tests).
        /// </summary>
        public RoadSource? ForceRoadSource { get; set; }

        /// <summary>
        /// How long an OpenStreetMap road server that was busy (at capacity, no answer in time) is left
        /// alone before it is asked again, doubling after each further failure (5, 10, 20, 40 s) while
        /// the other servers are asked; zero asks again without waiting. Ticket #115.
        /// </summary>
        public TimeSpan RoadRetryPause { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// The total time to get an answer from the OpenStreetMap road servers, over every server, retry
        /// and pause (at most 8 tries, one at a time); then the roads come from the map tiles (reported
        /// approximated). An answer that has started arriving may take a while longer to finish as long
        /// as it keeps coming (<see cref="Providers.Networking.DownloadBudget.ForBusyServers"/>). A
        /// cancel ends the wait at once. Four minutes: the owner prefers waiting for the full data to tiles.
        /// </summary>
        public TimeSpan RoadDownloadBudget { get; set; } = TimeSpan.FromMinutes(4);

        /// <summary>
        /// Receives timing lines of the plan (each download, each Layer's planning steps), or null.
        /// The Mod writes them to the Import progress log.
        /// </summary>
        public Action<string>? Log { get; set; }

        /// <summary>Early count of road pieces for the time estimate, after the first road clean-up.</summary>
        public Action<int>? PlanningRoadCount { get; set; }

        /// <summary>Tree spacing and the cap on the number of trees; Medium caps at about 500 thousand.</summary>
        public TreeDensity TreeDensity { get; set; } = TreeDensity.Medium;

        /// <summary>
        /// The game's tree species as the Mod will plant them (same list, same order), for the
        /// report's species mix. Null: the base game's 16 species (<see cref="Trees.TreeSpeciesInfo.BaseGame"/>).
        /// </summary>
        public IReadOnlyList<Trees.TreeSpeciesInfo>? TreeSpecies { get; set; }

        /// <summary>
        /// Null (the default): the trees follow the Köppen-Geiger zone of the map. A code from 1 (Af)
        /// to 30 (EF) uses that zone instead, with the region still from the coordinates (tests).
        /// </summary>
        public int? ForceClimateZone { get; set; }

        /// <summary>Preview mapped bare rock, scree and tidal flats using the existing gravel and sand slots.</summary>
        public bool PreviewMappedGroundPaint { get; set; }

        /// <summary>Use regional sea-floor data outside the playable square when available.</summary>
        public bool PreviewBathymetry { get; set; }

        /// <summary>
        /// The map's sea level in game metres (WaterSystem.SeaLevel), read from the game; a new map
        /// has <see cref="Terrain.GameHeightRange.DefaultSeaLevelMetres"/>. The terrain is planned so
        /// the game's height offset stays 0 at this sea level.
        /// </summary>
        public double SeaLevelMetres { get; set; } = Terrain.GameHeightRange.DefaultSeaLevelMetres;

        /// <summary>
        /// Cells per side of the game's natural-resource map over the playable area, read from the
        /// game by the Mod; 256 is the base game's (NaturalResourceSystem.kTextureSize).
        /// </summary>
        public int ResourceCellsPerSide
        {
            get => _resourceCells;
            set => _resourceCells = value >= 1 && value <= 4096 ? value : throw new ArgumentOutOfRangeException(nameof(value), "The resource map needs 1 to 4096 cells per side.");
        }

        private int _resourceCells = 256;
    }
}
