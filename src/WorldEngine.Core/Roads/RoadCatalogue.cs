using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace WorldEngine.Core.Roads
{
    /// <summary>
    /// The road types Core plans with. The Mod exports them from the running game.
    /// Tests load a captured copy.
    /// </summary>
    /// <remarks>
    /// File format (UTF-8 text, one record per line, fields separated by tabs, '#' starts a
    /// comment line, '?' marks an unknown value):
    /// <code>
    /// format      worldengine-road-catalogue/1
    /// game        &lt;game version&gt;
    /// provisional &lt;why this file is not a real export&gt;   (optional)
    /// road        prefab=..  width=..  forward=..  backward=..  oneway=0|1  highway=0|1
    ///             ground=0|1  upgrade=0|1  bus=..  tram=..  bike=..  parking=..  minEdge=..
    ///             height=min..max  elevatedHeight=min..max   (optional: older exports lack them)
    ///             tramTracks=0|1|?   (optional: whether the game lets tram tracks be added to the road)
    ///             upgrades=bikeLane,trees,..|none|?   (optional: the road upgrades the type takes, RoadUpgrades)
    ///             nodeOffset=..   (optional: the default composition's node offset, ticket #93)
    ///             slope=..        (optional: the prefab's maximum slope)
    ///             roadBuilder=1  sidewalks=..  median=0|1  elevated=0|1  tunnel=0|1  (optional Road Builder fields)
    ///             builtInTram=forward|backward|both  tramOf=..  (optional: a Road Builder tram variant of the type tramOf)
    /// track       prefab=..  width=..  kind=train|tram|subway  tracks=..  oneway=0|1  ground=0|1
    ///             upgrade=0|1  minEdge=..  height=min..max   (optional: older exports list no tracks)
    /// path        prefab=..  width=..  pedestrian=..  bikeForward=..  bikeBackward=..  ground=0|1  minEdge=..  slope=.. (optional)
    ///             (the game's walking and cycling paths, PathwayPrefab; optional)
    /// pathsProvisional &lt;why the path records are not a real export&gt;   (optional)
    /// </code>
    /// </remarks>
    public sealed partial class RoadCatalogue
    {
        public const string Format = "worldengine-road-catalogue/1";

        public RoadCatalogue(string gameVersion, IEnumerable<RoadType> types, string provisionalNote = "", IEnumerable<TrackType>? tracks = null, IEnumerable<PathType>? paths = null, string pathsProvisionalNote = "")
        {
            PathType[] pathList = (paths ?? Enumerable.Empty<PathType>()).OrderBy(x => x.PrefabId, StringComparer.Ordinal).ToArray();
            for (int i = 1; i < pathList.Length; i++)
                if (pathList[i - 1].PrefabId == pathList[i].PrefabId) throw new ArgumentException("Path type listed twice: " + pathList[i].PrefabId, nameof(paths));
            Paths = Array.AsReadOnly(pathList);
            PathsProvisionalNote = OneLine(pathsProvisionalNote ?? string.Empty);
            if (string.IsNullOrWhiteSpace(gameVersion)) throw new ArgumentException("The game version is required.", nameof(gameVersion));
            GameVersion = OneLine(gameVersion);
            ProvisionalNote = OneLine(provisionalNote ?? string.Empty);
            RoadType[] list = (types ?? throw new ArgumentNullException(nameof(types))).OrderBy(x => x.PrefabId, StringComparer.Ordinal).ToArray();
            for (int i = 1; i < list.Length; i++)
                if (list[i - 1].PrefabId == list[i].PrefabId) throw new ArgumentException("Road type listed twice: " + list[i].PrefabId, nameof(types));
            Types = Array.AsReadOnly(list);
            // Tram variants are never chosen by a street's shape, only given to a street with tram tracks.
            RoadBuilderTypes = Array.AsReadOnly(list.Where(t => t.IsRoadBuilder && !t.HasBuiltInTram).ToArray());
            RoadBuilderTramTypes = Array.AsReadOnly(list.Where(t => t.HasBuiltInTram).ToArray());
            VanillaTypes = RoadBuilderTypes.Count == 0 ? Types : Array.AsReadOnly(list.Where(t => !t.IsRoadBuilder).ToArray());
            TrackType[] trackList = (tracks ?? Enumerable.Empty<TrackType>()).OrderBy(x => x.PrefabId, StringComparer.Ordinal).ToArray();
            for (int i = 1; i < trackList.Length; i++)
                if (trackList[i - 1].PrefabId == trackList[i].PrefabId) throw new ArgumentException("Track type listed twice: " + trackList[i].PrefabId, nameof(tracks));
            Tracks = Array.AsReadOnly(trackList);
        }

        /// <summary>The track types (train, tram, subway) that ship with the game; empty in older exports.</summary>
        public IReadOnlyList<TrackType> Tracks { get; }

        public string GameVersion { get; }

        /// <summary>Empty for a real export; otherwise says why the data is provisional.</summary>
        public string ProvisionalNote { get; }

        public bool IsProvisional => ProvisionalNote.Length != 0;

        public IReadOnlyList<RoadType> Types { get; }
        internal IReadOnlyList<RoadType> VanillaTypes { get; }
        internal IReadOnlyList<RoadType> RoadBuilderTypes { get; }
        internal IReadOnlyList<RoadType> RoadBuilderTramTypes { get; }

        /// <summary>The Road Builder tram variant of <paramref name="type"/> with tram tracks in exactly these directions, if measured.</summary>
        internal RoadType? TramVariant(RoadType type, bool forward, bool backward) => RoadBuilderTramTypes.FirstOrDefault(t =>
            t.TramVariantOf == type.PrefabId && t.BuiltInTramForward == forward && t.BuiltInTramBackward == backward);

        internal IReadOnlyCollection<string> MedianTrialWays { get; private set; } = Array.Empty<string>();

        public RoadCatalogue WithRoadBuilderTypes(IEnumerable<RoadType> types, IEnumerable<string>? medianTrialWays = null)
        {
            RoadType[] custom = types.ToArray();
            if (custom.Any(t => !t.IsRoadBuilder)) throw new ArgumentException("Expected Road Builder types.", nameof(types));
            return custom.Length == 0 && RoadBuilderTypes.Count == 0 && RoadBuilderTramTypes.Count == 0 ? this
                : new RoadCatalogue(GameVersion, VanillaTypes.Concat(custom), ProvisionalNote, Tracks, Paths, PathsProvisionalNote)
                { MedianTrialWays = medianTrialWays?.ToArray() ?? Array.Empty<string>() };
        }

        /// <summary>The game's walking and cycling paths (PathwayPrefab), empty when the export lists none.</summary>
        public IReadOnlyList<PathType> Paths { get; }

        /// <summary>Empty when the path records come from a real export; otherwise says where they come from.</summary>
        public string PathsProvisionalNote { get; }

        /// <summary>
        /// The road type that best fits a road of this class, direction and lane count, with the
        /// narrower types that could replace it, widest first. Null when no type fits.
        /// </summary>
        /// <param name="lanesPerDirection">Car lanes in each direction of travel (the one direction
        /// of a one-way road); null uses the class's default from <see cref="RoadLanes"/>.</param>
        /// <param name="bikeLanes">The road has a painted cycle lane or a cycle track: among types that
        /// fit its lanes equally well, one with bike lanes is preferred (the game ships none in 1.6.4f1;
        /// its bike lanes are an upgrade).</param>
        public RoadTypeChoice? Find(RoadClass roadClass, RoadDirection direction, int? lanesPerDirection = null, bool bikeLanes = false)
        {
            int lanes = lanesPerDirection ?? RoadLanes.Default(roadClass, roadClass == RoadClass.MotorwayLink, direction == RoadDirection.OneWay);
            if (lanes <= 0) return null;
            bool oneWay = direction == RoadDirection.OneWay;
            bool highway = roadClass == RoadClass.Motorway || roadClass == RoadClass.MotorwayLink;
            var candidates = VanillaTypes
                .Where(t => !t.UpgradeOnly && t.BuildsOnGround && t.OneWay == oneWay && t.Highway == highway)
                .Select(t => new { Type = t, Lanes = LanesPerDirection(t), Penalty = FamilyPenalty(roadClass, RoadTypeFamilies.Of(t)) })
                .Where(x => x.Lanes.HasValue && x.Penalty.HasValue)
                .ToArray();
            if (candidates.Length == 0) return null;
            var best = candidates
                .OrderBy(x => Math.Abs(x.Lanes!.Value - lanes))
                .ThenBy(x => x.Lanes!.Value < lanes ? 1 : 0)
                .ThenBy(x => bikeLanes && (x.Type.BikeLanes ?? 0) > 0 ? 0 : 1)
                .ThenBy(x => x.Penalty)
                .ThenBy(x => x.Type.WidthMeters)
                .ThenBy(x => x.Type.PrefabId, StringComparer.Ordinal)
                .First();
            RoadType[] narrower = candidates
                .Where(x => x.Type.WidthMeters < best.Type.WidthMeters)
                .OrderByDescending(x => x.Type.WidthMeters)
                .ThenBy(x => Math.Abs(x.Lanes!.Value - lanes))
                .ThenBy(x => x.Penalty)
                .ThenBy(x => x.Type.PrefabId, StringComparer.Ordinal)
                .Select(x => x.Type)
                .ToArray();
            return new RoadTypeChoice(best.Type, narrower);
        }


        internal RoadType? FindAsymmetricStreet(RoadClass roadClass, int forward, int backward, bool bikeLanes) => VanillaTypes
            .Where(t => !t.IsRoadBuilder && !t.OneWay && !t.Highway && t.BuildsOnGround && !t.UpgradeOnly
                && (t.ForwardLanes == forward && t.BackwardLanes == backward
                    || t.ForwardLanes == backward && t.BackwardLanes == forward))
            .Select(t => (Type: t, Penalty: FamilyPenalty(roadClass, RoadTypeFamilies.Of(t))))
            .Where(t => t.Penalty.HasValue)
            .OrderBy(t => bikeLanes && t.Type.BikeLanes > 0 ? 0 : 1)
            .ThenBy(t => t.Penalty)
            .ThenBy(t => t.Type.WidthMeters)
            .ThenBy(t => t.Type.PrefabId, StringComparer.Ordinal)
            .Select(t => t.Type)
            .FirstOrDefault();

        // Symmetric types only: a lane count per direction says nothing about an asymmetric
        // two-way type, so those are left for a later, explicit choice.
        private static int? LanesPerDirection(RoadType t)
        {
            if (!t.ForwardLanes.HasValue || !t.BackwardLanes.HasValue) return null;
            if (t.OneWay) return t.BackwardLanes.Value == 0 ? t.ForwardLanes : t.ForwardLanes.Value == 0 ? t.BackwardLanes : null;
            return t.ForwardLanes.Value == t.BackwardLanes.Value ? t.ForwardLanes : null;
        }

        // Lower is preferred; null means the family is never used for this class.
        private static int? FamilyPenalty(RoadClass roadClass, RoadTypeFamily family)
        {
            switch (family)
            {
                case RoadTypeFamily.Street:
                    return roadClass == RoadClass.Service ? 1 : roadClass == RoadClass.Track ? 2 : 0;
                case RoadTypeFamily.Alley:
                    return roadClass == RoadClass.Service ? 0 : 1;
                case RoadTypeFamily.Gravel:
                    return roadClass == RoadClass.Track ? 0 : (int?)null;
                default:
                    return null;
            }
        }

        public static RoadCatalogue Load(string path)
        {
            string text;
            try { text = File.ReadAllText(path, Encoding.UTF8); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new RoadCatalogueFormatException("Cannot read the road catalogue at " + path + ": " + ex.Message, ex);
            }
            return Parse(text);
        }

        public static RoadCatalogue Parse(string text)
        {
            if (text == null) throw new ArgumentNullException(nameof(text));
            string? format = null, game = null, note = null, pathsNote = null;
            List<RoadType> types = new List<RoadType>();
            List<TrackType> tracks = new List<TrackType>();
            List<PathType> paths = new List<PathType>();
            string[] lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].TrimEnd('\r');
                if (line.Trim().Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                int number = i + 1;
                string[] fields = line.Split('\t');
                string kind = fields[0];
                if (format == null)
                {
                    if (kind != "format" || fields.Length != 2) throw Error(number, "the first record must be 'format', this file does not look like a road catalogue");
                    if (fields[1] != Format) throw Error(number, "unsupported road catalogue format '" + fields[1] + "', expected '" + Format + "'");
                    format = fields[1];
                    continue;
                }
                switch (kind)
                {
                    case "game":
                        if (fields.Length != 2 || fields[1].Trim().Length == 0) throw Error(number, "'game' needs the game version");
                        game = fields[1];
                        break;
                    case "provisional":
                        if (fields.Length != 2) throw Error(number, "'provisional' needs one note");
                        note = fields[1];
                        break;
                    case "road":
                        types.Add(ParseRoad(fields, number));
                        break;
                    case "track":
                        tracks.Add(ParseTrack(fields, number));
                        break;
                    case "path":
                        paths.Add(ParsePath(fields, number));
                        break;
                    case "pathsProvisional":
                        if (fields.Length != 2) throw Error(number, "'pathsProvisional' needs one note");
                        pathsNote = fields[1];
                        break;
                    default:
                        throw Error(number, "unknown record '" + kind + "'");
                }
            }
            if (format == null) throw new RoadCatalogueFormatException("The road catalogue is empty.");
            if (game == null) throw new RoadCatalogueFormatException("The road catalogue does not record the game version.");
            if (types.Count == 0) throw new RoadCatalogueFormatException("The road catalogue lists no road types.");
            try { return new RoadCatalogue(game, types, note ?? string.Empty, tracks, paths, pathsNote ?? string.Empty); }
            catch (ArgumentException ex) { throw new RoadCatalogueFormatException("Invalid road catalogue: " + ex.Message, ex); }
        }

        public string ToText()
        {
            StringBuilder b = new StringBuilder();
            b.Append(RoadBuilderTypes.Count == 0 ? "# WorldEngine road catalogue: the road types that ship with the game.\n"
                : "# WorldEngine road catalogue: vanilla and usable Road Builder road types.\n");
            b.Append("format\t").Append(Format).Append('\n');
            b.Append("game\t").Append(GameVersion).Append('\n');
            if (IsProvisional) b.Append("provisional\t").Append(ProvisionalNote).Append('\n');
            foreach (RoadType t in Types)
            {
                b.Append("road\tprefab=").Append(t.PrefabId)
                    .Append("\twidth=").Append(Number(t.WidthMeters))
                    .Append("\tforward=").Append(Count(t.ForwardLanes))
                    .Append("\tbackward=").Append(Count(t.BackwardLanes))
                    .Append("\toneway=").Append(t.OneWay ? '1' : '0')
                    .Append("\thighway=").Append(t.Highway ? '1' : '0')
                    .Append("\tground=").Append(t.BuildsOnGround ? '1' : '0')
                    .Append("\tupgrade=").Append(t.UpgradeOnly ? '1' : '0')
                    .Append("\tbus=").Append(Count(t.BusLanes))
                    .Append("\ttram=").Append(Count(t.TramLanes))
                    .Append("\tbike=").Append(Count(t.BikeLanes))
                    .Append("\tparking=").Append(Count(t.ParkingLanes))
                    .Append("\tminEdge=").Append(t.MinimumEdgeLengthMeters.HasValue ? Number(t.MinimumEdgeLengthMeters.Value) : "?")
                    .Append("\theight=").Append(Range(t.GroundHeight))
                    .Append("\televatedHeight=").Append(Range(t.ElevatedHeight))
                    .Append("\ttramTracks=").Append(t.TramTracks.HasValue ? (t.TramTracks.Value ? '1' : '0') : '?')
                    .Append("\tupgrades=").Append(UpgradesText(t.Upgrades))
                    .Append(t.NodeOffsetMeters.HasValue ? "\tnodeOffset=" + Number(t.NodeOffsetMeters.Value) : string.Empty)
                    .Append(t.MaxSlope.HasValue ? "\tslope=" + Number(t.MaxSlope.Value) : string.Empty)
                    .Append(t.IsRoadBuilder ? "\troadBuilder=1\tsidewalks=" + Count(t.Sidewalks)
                        + "\tmedian=" + (t.HasMedian ? '1' : '0') + "\televated=" + (t.SupportsElevated ? '1' : '0')
                        + "\ttunnel=" + (t.SupportsTunnel ? '1' : '0') : string.Empty)
                    .Append(t.HasBuiltInTram ? "\tbuiltInTram=" + (t.BuiltInTramForward ? t.BuiltInTramBackward ? "both" : "forward" : "backward")
                        + "\ttramOf=" + t.TramVariantOf : string.Empty)
                    .Append('\n');
            }
            foreach (TrackType t in Tracks)
            {
                b.Append("track\tprefab=").Append(t.PrefabId)
                    .Append("\twidth=").Append(Number(t.WidthMeters))
                    .Append("\tkind=").Append(t.Kind.ToString().ToLowerInvariant())
                    .Append("\ttracks=").Append(Count(t.Tracks))
                    .Append("\toneway=").Append(t.OneWay ? '1' : '0')
                    .Append("\tground=").Append(t.BuildsOnGround ? '1' : '0')
                    .Append("\tupgrade=").Append(t.UpgradeOnly ? '1' : '0')
                    .Append("\tminEdge=").Append(t.MinimumEdgeLengthMeters.HasValue ? Number(t.MinimumEdgeLengthMeters.Value) : "?")
                    .Append("\theight=").Append(Range(t.Height))
                    .Append('\n');
            }
            if (PathsProvisionalNote.Length != 0) b.Append("pathsProvisional\t").Append(PathsProvisionalNote).Append('\n');
            foreach (PathType p in Paths)
            {
                b.Append("path\tprefab=").Append(p.PrefabId)
                    .Append("\twidth=").Append(Number(p.WidthMeters))
                    .Append("\tpedestrian=").Append(Count(p.PedestrianLanes))
                    .Append("\tbikeForward=").Append(Count(p.BikeForwardLanes))
                    .Append("\tbikeBackward=").Append(Count(p.BikeBackwardLanes))
                    .Append("\tground=").Append(p.BuildsOnGround ? '1' : '0')
                    .Append("\tminEdge=").Append(p.MinimumEdgeLengthMeters.HasValue ? Number(p.MinimumEdgeLengthMeters.Value) : "?");
                if (p.MaxSlope.HasValue) b.Append("\tslope=").Append(Number(p.MaxSlope.Value));
                b.Append('\n');
            }
            return b.ToString();
        }

        private static PathType ParsePath(string[] fields, int number)
        {
            Dictionary<string, string> values = Fields(fields, number, "path");
            string Required(string name) => values.TryGetValue(name, out string? v) ? v : throw Error(number, "path is missing '" + name + "'");
            int? Lanes(string name)
            {
                string v = Required(name);
                if (v == "?") return null;
                if (!int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out int n)) throw Error(number, "path " + name + " '" + v + "' is not a lane count");
                return n;
            }
            string w = Required("width");
            if (!double.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out double width) || !(width > 0) || double.IsInfinity(width)) throw Error(number, "path width '" + w + "' is not a positive number");
            string g = Required("ground");
            if (g != "0" && g != "1") throw Error(number, "path ground '" + g + "' must be 0 or 1");
            string m = Required("minEdge");
            double? minEdge = null;
            if (m != "?")
            {
                if (!double.TryParse(m, NumberStyles.Float, CultureInfo.InvariantCulture, out double e) || e < 0 || double.IsInfinity(e) || double.IsNaN(e)) throw Error(number, "path minEdge '" + m + "' is not a length");
                minEdge = e;
            }
            double? slope = null;
            if (values.TryGetValue("slope", out string? sl))
            {
                if (!double.TryParse(sl, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || v < 0 || double.IsInfinity(v) || double.IsNaN(v)) throw Error(number, "path slope '" + sl + "' is not a slope");
                slope = v;
            }
            string prefab = Required("prefab");
            if (prefab.Trim().Length == 0) throw Error(number, "path prefab is empty");
            return new PathType(prefab, width, Lanes("pedestrian"), Lanes("bikeForward"), Lanes("bikeBackward"), g == "1", minEdge, slope);
        }

        private static TrackType ParseTrack(string[] fields, int number)
        {
            Dictionary<string, string> values = Fields(fields, number, "track");
            string Required(string name) => values.TryGetValue(name, out string? v) ? v : throw Error(number, "track is missing '" + name + "'");
            bool Flag(string name)
            {
                string v = Required(name);
                if (v == "1") return true;
                if (v == "0") return false;
                throw Error(number, "track " + name + " '" + v + "' must be 0 or 1");
            }
            string prefab = Required("prefab");
            if (prefab.Trim().Length == 0) throw Error(number, "track prefab is empty");
            string w = Required("width");
            if (!double.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out double width) || !(width > 0) || double.IsInfinity(width)) throw Error(number, "track width '" + w + "' is not a positive number");
            string k = Required("kind");
            TrackKind kind = k == "train" ? TrackKind.Train : k == "tram" ? TrackKind.Tram : k == "subway" ? TrackKind.Subway : throw Error(number, "track kind '" + k + "' is not train, tram or subway");
            string n = Required("tracks");
            int? count = null;
            if (n != "?")
            {
                if (!int.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out int c)) throw Error(number, "track tracks '" + n + "' is not a count");
                count = c;
            }
            string m = Required("minEdge");
            double? minEdge = null;
            if (m != "?")
            {
                if (!double.TryParse(m, NumberStyles.Float, CultureInfo.InvariantCulture, out double e) || e < 0 || double.IsInfinity(e)) throw Error(number, "track minEdge '" + m + "' is not a length");
                minEdge = e;
            }
            return new TrackType(prefab, width, kind, count, Flag("oneway"), Flag("ground"), Flag("upgrade"), minEdge, HeightField(values, "height", number, "track"));
        }

        private static Dictionary<string, string> Fields(string[] fields, int number, string kind)
        {
            Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 1; i < fields.Length; i++)
            {
                int eq = fields[i].IndexOf('=');
                if (eq <= 0) throw Error(number, kind + " field '" + fields[i] + "' is not name=value");
                string name = fields[i].Substring(0, eq);
                if (values.ContainsKey(name)) throw Error(number, kind + " field '" + name + "' appears twice");
                values.Add(name, fields[i].Substring(eq + 1));
            }
            return values;
        }

        private static HeightRange? HeightField(Dictionary<string, string> values, string name, int number, string kind)
        {
            if (!values.TryGetValue(name, out string? v) || v == "?") return null;
            int dots = v.IndexOf("..", 1, StringComparison.Ordinal);
            if (dots <= 0
                || !double.TryParse(v.Substring(0, dots), NumberStyles.Float, CultureInfo.InvariantCulture, out double lo)
                || !double.TryParse(v.Substring(dots + 2), NumberStyles.Float, CultureInfo.InvariantCulture, out double hi)
                || double.IsNaN(lo) || double.IsNaN(hi) || double.IsInfinity(lo) || double.IsInfinity(hi) || lo > hi)
                throw Error(number, kind + " " + name + " '" + v + "' is not a height range min..max");
            return new HeightRange(lo, hi);
        }

        private static RoadType ParseRoad(string[] fields, int number)
        {
            Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 1; i < fields.Length; i++)
            {
                int eq = fields[i].IndexOf('=');
                if (eq <= 0) throw Error(number, "road field '" + fields[i] + "' is not name=value");
                string name = fields[i].Substring(0, eq);
                if (values.ContainsKey(name)) throw Error(number, "road field '" + name + "' appears twice");
                values.Add(name, fields[i].Substring(eq + 1));
            }
            string Required(string name) => values.TryGetValue(name, out string? v) ? v : throw Error(number, "road is missing '" + name + "'");
            double Width()
            {
                string v = Required("width");
                if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double w) || !(w > 0) || double.IsInfinity(w)) throw Error(number, "road width '" + v + "' is not a positive number");
                return w;
            }
            int? Lanes(string name)
            {
                string v = Required(name);
                if (v == "?") return null;
                if (!int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out int n)) throw Error(number, "road " + name + " '" + v + "' is not a lane count");
                return n;
            }
            bool Flag(string name)
            {
                string v = Required(name);
                if (v == "1") return true;
                if (v == "0") return false;
                throw Error(number, "road " + name + " '" + v + "' must be 0 or 1");
            }
            double? MinEdge()
            {
                string v = Required("minEdge");
                if (v == "?") return null;
                if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double m) || m < 0 || double.IsInfinity(m) || double.IsNaN(m)) throw Error(number, "road minEdge '" + v + "' is not a length");
                return m;
            }
            HeightRange? Height(string name)
            {
                if (!values.TryGetValue(name, out string? v) || v == "?") return null;
                int dots = v.IndexOf("..", 1, StringComparison.Ordinal);
                if (dots <= 0
                    || !double.TryParse(v.Substring(0, dots), NumberStyles.Float, CultureInfo.InvariantCulture, out double lo)
                    || !double.TryParse(v.Substring(dots + 2), NumberStyles.Float, CultureInfo.InvariantCulture, out double hi)
                    || double.IsNaN(lo) || double.IsNaN(hi) || double.IsInfinity(lo) || double.IsInfinity(hi) || lo > hi)
                    throw Error(number, "road " + name + " '" + v + "' is not a height range min..max");
                return new HeightRange(lo, hi);
            }
            bool? TramTracks()
            {
                if (!values.TryGetValue("tramTracks", out string? v) || v == "?") return null;
                if (v == "1") return true;
                if (v == "0") return false;
                throw Error(number, "road tramTracks '" + v + "' must be 0, 1 or ?");
            }
            double? OptionalNonnegative(string name)
            {
                if (!values.TryGetValue(name, out string? v) || v == "?") return null;
                if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) || !(n >= 0) || double.IsInfinity(n))
                    throw Error(number, "road " + name + " '" + v + "' is not a nonnegative number");
                return n;
            }
            string prefab = Required("prefab");
            if (prefab.Trim().Length == 0) throw Error(number, "road prefab is empty");
            bool roadBuilder = values.ContainsKey("roadBuilder") && Flag("roadBuilder");
            string builtInTram = values.TryGetValue("builtInTram", out string? tram) ? tram : "none";
            if (builtInTram != "none" && builtInTram != "forward" && builtInTram != "backward" && builtInTram != "both")
                throw Error(number, "road builtInTram '" + builtInTram + "' must be forward, backward or both");
            string? tramOf = builtInTram == "none" ? null : values.TryGetValue("tramOf", out string? of) && of.Trim().Length != 0 && roadBuilder ? of
                : throw Error(number, "a road with builtInTram needs roadBuilder=1 and tramOf");
            return new RoadType(prefab, Width(), Lanes("forward"), Lanes("backward"), Flag("oneway"), Flag("highway"), Flag("ground"), Flag("upgrade"),
                Lanes("bus"), Lanes("tram"), Lanes("bike"), Lanes("parking"), MinEdge(), Height("height"), Height("elevatedHeight"), TramTracks(),
                values.TryGetValue("upgrades", out string? upgrades) ? ParseUpgrades(upgrades, number) : null, OptionalNonnegative("nodeOffset"), OptionalNonnegative("slope"),
                roadBuilder, values.ContainsKey("sidewalks") ? Lanes("sidewalks") : null,
                values.ContainsKey("median") && Flag("median"), values.ContainsKey("elevated") && Flag("elevated"), values.ContainsKey("tunnel") && Flag("tunnel"),
                builtInTram == "forward" || builtInTram == "both", builtInTram == "backward" || builtInTram == "both", tramOf);
        }

        private static RoadCatalogueFormatException Error(int line, string message) =>
            new RoadCatalogueFormatException("Road catalogue line " + line.ToString(CultureInfo.InvariantCulture) + ": " + message + ".");

        private static string UpgradesText(RoadUpgrades? u) => !u.HasValue ? "?" : u.Value == RoadUpgrades.None ? "none" : string.Join(",", RoadUpgradeKinds.Each(u.Value).Select(RoadUpgradeKinds.Token));

        private static RoadUpgrades? ParseUpgrades(string v, int number)
        {
            if (v == "?") return null;
            if (v == "none") return RoadUpgrades.None;
            RoadUpgrades result = RoadUpgrades.None;
            foreach (string token in v.Split(','))
            {
                RoadUpgrades? one = RoadUpgradeKinds.All.Where(u => RoadUpgradeKinds.Token(u) == token).Select(u => (RoadUpgrades?)u).FirstOrDefault();
                if (one == null) throw Error(number, "road upgrade '" + token + "' is not known");
                result |= one.Value;
            }
            return result;
        }

        private static string Number(double v) => v.ToString("R", CultureInfo.InvariantCulture);
        private static string Range(HeightRange? r) => r.HasValue ? Number(r.Value.Min) + ".." + Number(r.Value.Max) : "?";
        private static string Count(int? v) => v.HasValue ? v.Value.ToString(CultureInfo.InvariantCulture) : "?";
        private static string OneLine(string v) => v.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
    }

    /// <summary>One road prefab and its capabilities.</summary>
    public sealed class RoadType
    {
        public RoadType(string prefabId, double widthMeters, int? forwardLanes, int? backwardLanes, bool oneWay, bool highway,
            bool buildsOnGround, bool upgradeOnly, int? busLanes, int? tramLanes, int? bikeLanes, int? parkingLanes, double? minimumEdgeLengthMeters,
            HeightRange? groundHeight = null, HeightRange? elevatedHeight = null, bool? tramTracks = null, RoadUpgrades? upgrades = null, double? nodeOffsetMeters = null,
            double? maxSlope = null, bool isRoadBuilder = false, int? sidewalks = null, bool hasMedian = false,
            bool supportsElevated = false, bool supportsTunnel = false,
            bool builtInTramForward = false, bool builtInTramBackward = false, string? tramVariantOf = null)
        {
            if ((builtInTramForward || builtInTramBackward) != (tramVariantOf != null) || tramVariantOf != null && !isRoadBuilder)
                throw new ArgumentException("A Road Builder tram variant names the type it was made from.", nameof(tramVariantOf));
            BuiltInTramForward = builtInTramForward;
            BuiltInTramBackward = builtInTramBackward;
            TramVariantOf = tramVariantOf?.Trim();
            if (nodeOffsetMeters.HasValue && (!(nodeOffsetMeters.Value >= 0) || double.IsInfinity(nodeOffsetMeters.Value))) throw new ArgumentOutOfRangeException(nameof(nodeOffsetMeters));
            NodeOffsetMeters = nodeOffsetMeters;
            if (maxSlope.HasValue && (!(maxSlope.Value >= 0) || double.IsInfinity(maxSlope.Value))) throw new ArgumentOutOfRangeException(nameof(maxSlope));
            MaxSlope = maxSlope;
            if (string.IsNullOrWhiteSpace(prefabId) || prefabId.IndexOfAny(new[] { '\t', '\r', '\n' }) >= 0) throw new ArgumentException("A one-line prefab identity is required.", nameof(prefabId));
            if (!(widthMeters > 0) || double.IsInfinity(widthMeters)) throw new ArgumentOutOfRangeException(nameof(widthMeters));
            if (minimumEdgeLengthMeters.HasValue && (!(minimumEdgeLengthMeters.Value >= 0) || double.IsInfinity(minimumEdgeLengthMeters.Value))) throw new ArgumentOutOfRangeException(nameof(minimumEdgeLengthMeters));
            foreach (int? n in new[] { forwardLanes, backwardLanes, busLanes, tramLanes, bikeLanes, parkingLanes })
                if (n < 0) throw new ArgumentOutOfRangeException(nameof(forwardLanes));
            PrefabId = prefabId.Trim(); WidthMeters = widthMeters; ForwardLanes = forwardLanes; BackwardLanes = backwardLanes; OneWay = oneWay; Highway = highway;
            BuildsOnGround = buildsOnGround; UpgradeOnly = upgradeOnly; BusLanes = busLanes; TramLanes = tramLanes; BikeLanes = bikeLanes; ParkingLanes = parkingLanes;
            MinimumEdgeLengthMeters = minimumEdgeLengthMeters;
            GroundHeight = groundHeight; ElevatedHeight = elevatedHeight;
            TramTracks = tramTracks;
            Upgrades = upgrades;
            IsRoadBuilder = isRoadBuilder;
            Sidewalks = sidewalks;
            HasMedian = hasMedian;
            SupportsElevated = supportsElevated;
            SupportsTunnel = supportsTunnel;
        }

        public bool IsRoadBuilder { get; }
        internal bool IsRoadBuilderAlley => IsRoadBuilder && Sidewalks == 0;

        /// <summary>
        /// A Road Builder type whose innermost forward car lane takes a tram track with the import's tram
        /// upgrade, measured in the game (ticket 178): chosen only for a street that carries tram tracks,
        /// never by width or lanes.
        /// </summary>
        public bool BuiltInTramForward { get; }
        /// <summary>As <see cref="BuiltInTramForward"/>, the innermost backward car lane.</summary>
        public bool BuiltInTramBackward { get; }
        public bool HasBuiltInTram => BuiltInTramForward || BuiltInTramBackward;
        /// <summary>The prefab of the Road Builder type this tram variant has the cross section of; null otherwise.</summary>
        public string? TramVariantOf { get; }
        public int? Sidewalks { get; }
        public bool HasMedian { get; }
        public bool SupportsElevated { get; }
        public bool SupportsTunnel { get; }
        internal bool HasAsymmetricLanes => !OneWay && ForwardLanes > 0 && BackwardLanes > 0 && ForwardLanes != BackwardLanes;
        internal bool HasAsymmetricLayout => !OneWay && ForwardLanes != BackwardLanes || Sidewalks == 1 || ParkingLanes == 1;

        /// <summary>
        /// The road upgrades the game lets this type take (its NetData flag masks: what the upgrade tool
        /// checks, NetToolSystem.CreatePath); null when the export predates them.
        /// </summary>
        public RoadUpgrades? Upgrades { get; }

        /// <summary>
        /// The node offset of the type's default composition: the largest NetPieceData.m_NodeOffset of
        /// its pieces, how far the game widens the other roads' outlines at a junction when it cuts
        /// this one back (ticket #93). Null when the export predates it.
        /// </summary>
        public double? NodeOffsetMeters { get; }

        /// <summary>The prefab's maximum grade, as rise per metre. Zero means unlimited and null means unknown.</summary>
        public double? MaxSlope { get; }

        /// <summary>
        /// Whether the game lets tram tracks be added to this road (its sections offer the primary
        /// track on a side: NetData.m_SideFlagMask has CompositionFlags.Side.PrimaryTrack); null when unknown.
        /// </summary>
        public bool? TramTracks { get; }

        /// <summary>The game's stable prefab identity (type and name), not a display name.</summary>
        public string PrefabId { get; }
        public double WidthMeters { get; }
        /// <summary>Car lanes in the edge's start-to-end direction, null when unknown.</summary>
        public int? ForwardLanes { get; }
        /// <summary>Car lanes against the edge's direction, null when unknown.</summary>
        public int? BackwardLanes { get; }
        public bool OneWay { get; }
        /// <summary>The game applies highway rules (no zoning, no pedestrians).</summary>
        public bool Highway { get; }
        /// <summary>False for types that must be elevated, such as bridges.</summary>
        public bool BuildsOnGround { get; }
        /// <summary>Only placeable as an upgrade of another road.</summary>
        public bool UpgradeOnly { get; }
        public int? BusLanes { get; }
        public int? TramLanes { get; }
        public int? BikeLanes { get; }
        public int? ParkingLanes { get; }
        /// <summary>The game's minimum edge length for this type (NetGeometryData.m_EdgeLengthRange.min), null when unknown.</summary>
        public double? MinimumEdgeLengthMeters { get; }
        /// <summary>
        /// Height range of the type's ground composition relative to its surface
        /// (NetGeometryData.m_DefaultHeightRange): its maximum is how high the road's things reach
        /// over it. Null when unknown.
        /// </summary>
        public HeightRange? GroundHeight { get; }
        /// <summary>
        /// Height range of the type's elevated composition relative to its surface
        /// (NetGeometryData.m_ElevatedHeightRange): its minimum is the bottom of the deck. Null when unknown.
        /// </summary>
        public HeightRange? ElevatedHeight { get; }

        public override string ToString() => PrefabId;
    }

    public enum TrackKind
    {
        Train,
        Tram,
        Subway
    }

    /// <summary>One track type that ships with the game (a TrackPrefab).</summary>
    public sealed class TrackType
    {
        public TrackType(string prefabId, double widthMeters, TrackKind kind, int? tracks, bool oneWay, bool buildsOnGround, bool upgradeOnly,
            double? minimumEdgeLengthMeters, HeightRange? height = null)
        {
            if (string.IsNullOrWhiteSpace(prefabId) || prefabId.IndexOfAny(new[] { '\t', '\r', '\n' }) >= 0) throw new ArgumentException("A one-line prefab identity is required.", nameof(prefabId));
            if (!(widthMeters > 0) || double.IsInfinity(widthMeters)) throw new ArgumentOutOfRangeException(nameof(widthMeters));
            if (tracks < 0) throw new ArgumentOutOfRangeException(nameof(tracks));
            PrefabId = prefabId.Trim(); WidthMeters = widthMeters; Kind = kind; Tracks = tracks; OneWay = oneWay;
            BuildsOnGround = buildsOnGround; UpgradeOnly = upgradeOnly; MinimumEdgeLengthMeters = minimumEdgeLengthMeters; Height = height;
        }

        /// <summary>The game's stable prefab identity (type and name), not a display name.</summary>
        public string PrefabId { get; }
        public double WidthMeters { get; }
        /// <summary>What runs on it (TrackData.m_TrackType).</summary>
        public TrackKind Kind { get; }
        /// <summary>Track lanes side by side in its default composition (1 single, 2 double), null when unknown.</summary>
        public int? Tracks { get; }
        /// <summary>Every track lane runs one way.</summary>
        public bool OneWay { get; }
        public bool BuildsOnGround { get; }
        /// <summary>Only placeable as an upgrade of a road.</summary>
        public bool UpgradeOnly { get; }
        public double? MinimumEdgeLengthMeters { get; }
        /// <summary>Height range of its default composition (NetGeometryData.m_DefaultHeightRange), null when unknown.</summary>
        public HeightRange? Height { get; }

        public override string ToString() => PrefabId;
    }

    /// <summary>A height range in metres relative to a road's surface.</summary>
    public readonly struct HeightRange
    {
        public HeightRange(double min, double max) { Min = min; Max = max; }
        public double Min { get; }
        public double Max { get; }
    }

    /// <summary>The kind of road a planned road is, independent of any one data source's tags.</summary>
    public enum RoadClass
    {
        Motorway,
        MotorwayLink,
        Trunk,
        Primary,
        Secondary,
        Tertiary,
        Unclassified,
        Residential,
        LivingStreet,
        Service,
        Track
    }

    public enum RoadDirection
    {
        TwoWay,
        OneWay
    }

    /// <summary>What a road type is for. Derived from the game's data, used to keep special
    /// types (bridges, quays, pedestrian streets) out of ordinary street choices.</summary>
    public enum RoadTypeFamily
    {
        Street,
        Alley,
        Gravel,
        PedestrianStreet,
        Quay,
        ElevatedOnly,
        /// <summary>A road that belongs to one of the game's buildings or add-ons (a harbour gate road), never a street.</summary>
        Special
    }

    public static class RoadTypeFamilies
    {
        public static RoadTypeFamily Of(RoadType type)
        {
            if (type == null) throw new ArgumentNullException(nameof(type));
            // Bridges and dams cannot be built on the ground (structural, from the game's data).
            if (!type.BuildsOnGround) return RoadTypeFamily.ElevatedOnly;
            // The game publishes no neutral bit for the following, so the stable prefab
            // identity is the evidence (carried over from the old road-type matcher):
            // quays are waterfront retaining walls, pedestrian streets carry only service
            // traffic, gravel roads are unpaved, alleys have no real sidewalks.
            string id = type.PrefabId;
            if (Has(id, "quay")) return RoadTypeFamily.Quay;
            // Issue 5 (2026-12-04): with the game's ports content the catalogue holds "HarborGateRoad01" and
            // "HarborGateRoadOneway02", two-lane roads by their lanes, and a whole town was built from them. Such a
            // road is named like an asset (one word ending in a number: also "QuayLarge01", "ExtradosedBridge01"),
            // where every street type is named in words ("Small Road", "Highway Oneway - 2 lanes"). A type named
            // that way, or a harbour road, is never a street; Road Builder types have their own names and rules.
            if (!type.IsRoadBuilder && (Has(id, "harbor") || Has(id, "harbour") || AssetStyleName(id))) return RoadTypeFamily.Special;
            if (Has(id, "pedestrian street")) return RoadTypeFamily.PedestrianStreet;
            if (Has(id, "covered bridge")) return RoadTypeFamily.ElevatedOnly;
            if (Has(id, "gravel road")) return RoadTypeFamily.Gravel;
            if (Has(id, "alley")) return RoadTypeFamily.Alley;
            return RoadTypeFamily.Street;
        }

        // The name after "RoadPrefab:" is one word that ends in a digit.
        internal static bool AssetStyleName(string prefabId)
        {
            string name = prefabId.Substring(prefabId.IndexOf(':') + 1).Trim();
            return name.Length > 1 && name.IndexOf(' ') < 0 && char.IsDigit(name[name.Length - 1]);
        }

        private static bool Has(string value, string token) => value.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>The best road type for a road and the narrower types that could replace it, widest first.</summary>
    public sealed class RoadTypeChoice
    {
        public RoadTypeChoice(RoadType best, IEnumerable<RoadType> narrowerAlternatives, RoadType? vanillaFallback = null)
        {
            Best = best ?? throw new ArgumentNullException(nameof(best));
            NarrowerAlternatives = Array.AsReadOnly((narrowerAlternatives ?? throw new ArgumentNullException(nameof(narrowerAlternatives))).ToArray());
            VanillaFallback = vanillaFallback;
        }

        public RoadType Best { get; }
        public IReadOnlyList<RoadType> NarrowerAlternatives { get; }
        public RoadType? VanillaFallback { get; }
    }

    /// <summary>A road catalogue that cannot be read: wrong format, missing data or a malformed line.</summary>
    public sealed class RoadCatalogueFormatException : Exception
    {
        public RoadCatalogueFormatException(string message) : base(message) { }
        public RoadCatalogueFormatException(string message, Exception inner) : base(message, inner) { }
    }
}
