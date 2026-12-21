using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Panel
{
    /// <summary>
    /// The panel settings remembered between game sessions (ticket #84): the Road Detail and shared
    /// Advanced options. The place, traffic side and Scale belong to the map. Each new map starts at
    /// 100%. The Mod reads and writes the text in its data folder; a missing, unreadable or partly
    /// unknown file gives the defaults for whatever it does not state.
    /// </summary>
    public sealed class PanelSettings
    {
        private const string Header = "# World Engine panel settings. The place and the Scale are not saved.";
        private IReadOnlyList<Layer> _layers = PanelDefaults.Layers.ToArray();

        public DetailLevel DetailLevel { get; set; } = PanelDefaults.DetailLevel;

        /// <summary>The checked Layers, in Layer order. The file stores differences from the defaults.</summary>
        public IReadOnlyList<Layer> Layers
        {
            get => _layers;
            set => _layers = PanelDefaults.AllLayers.Where(new HashSet<Layer>(value ?? Array.Empty<Layer>()).Contains).ToArray();
        }

        public TreeDensity TreeDensity { get; set; } = PanelDefaults.TreeDensity;
        public RoadClasses RoadClasses { get; set; } = PanelDefaults.RoadClasses;
        public Smoothing Smoothing { get; set; } = PanelDefaults.Smoothing;
        public bool WantRoadBuilder { get; set; } = PanelDefaults.WantRoadBuilder;
        public bool ForceInvalidShape { get; set; } = PanelDefaults.ForceInvalidShape;
        public bool RecheckBuiltRoads { get; set; } = PanelDefaults.RecheckBuiltRoads;
        public bool DiagnosticTables { get; set; } = PanelDefaults.DiagnosticTables;
        public bool ParkingLots { get; set; } = PanelDefaults.ParkingLots;
        public bool MappedGroundPaint { get; set; } = PanelDefaults.MappedGroundPaint;
        public bool RealSeaFloor { get; set; } = PanelDefaults.RealSeaFloor;

        /// <summary>The settings as the file holds them: a comment line, then one "key=value" line each.</summary>
        public string ToText()
        {
            var off = PanelDefaults.Layers.Except(_layers);
            var on = _layers.Except(PanelDefaults.Layers);
            return new StringBuilder()
                .Append(Header).Append('\n')
                .Append("detailLevel=").Append(DetailLevel).Append('\n')
                .Append("layersOn=").Append(string.Join(",", on)).Append('\n')
                .Append("layersOff=").Append(string.Join(",", off)).Append('\n')
                .Append("treeDensity=").Append(TreeDensity).Append('\n')
                .Append("smoothing=").Append(Smoothing).Append('\n')
                .Append("useRoadBuilder=").Append(Bool(WantRoadBuilder)).Append('\n')
                .Append("forceInvalidShape=").Append(Bool(ForceInvalidShape)).Append('\n')
                .Append("recheckBuiltRoads=").Append(Bool(RecheckBuiltRoads)).Append('\n')
                .Append("diagnosticTables=").Append(Bool(DiagnosticTables)).Append('\n')
                .Append("parkingLots=").Append(Bool(ParkingLots)).Append('\n')
                .Append("mappedGroundPaint=").Append(Bool(MappedGroundPaint)).Append('\n')
                .Append("realSeaFloor=").Append(Bool(RealSeaFloor)).Append('\n')
                .Append("roadClasses=").Append(RoadClassChoice.Text(RoadClasses).Replace(" ", string.Empty)).Append('\n')
                .ToString();
        }

        /// <summary>Reads <see cref="ToText"/>'s text; an unknown key or value is ignored and leaves that setting at its default.</summary>
        public static PanelSettings Parse(string? text)
        {
            var settings = new PanelSettings();
            var off = new HashSet<Layer>();
            var on = new HashSet<Layer>();
            foreach (string raw in (text ?? string.Empty).Split('\n'))
            {
                string line = raw.Trim();
                int equals = line.IndexOf('=');
                if (line.Length == 0 || line[0] == '#' || equals <= 0) continue;
                string key = line.Substring(0, equals).Trim(), value = line.Substring(equals + 1).Trim();
                switch (key)
                {
                    case "detailLevel": if (TryName(value, out DetailLevel level)) settings.DetailLevel = level; break;
                    case "layersOff":
                    case "layersOn":
                        var selected = key == "layersOn" ? on : off;
                        selected.Clear();
                        foreach (string name in value.Split(','))
                            if (TryName(name.Trim(), out Layer layer)) selected.Add(layer);
                        break;
                    case "roadClasses": if (RoadClassChoice.TryParse(value, out RoadClasses classes)) settings.RoadClasses = classes; break;
                    case "treeDensity": if (TryName(value, out TreeDensity density)) settings.TreeDensity = density; break;
                    case "smoothing": if (TryName(value, out Smoothing smoothing)) settings.Smoothing = smoothing; break;
                    case "useRoadBuilder": if (bool.TryParse(value, out bool roadBuilder)) settings.WantRoadBuilder = roadBuilder; break;
                    case "forceInvalidShape": if (bool.TryParse(value, out bool force)) settings.ForceInvalidShape = force; break;
                    case "recheckBuiltRoads": if (bool.TryParse(value, out bool recheck)) settings.RecheckBuiltRoads = recheck; break;
                    case "diagnosticTables": if (bool.TryParse(value, out bool tables)) settings.DiagnosticTables = tables; break;
                    case "parkingLots": if (bool.TryParse(value, out bool parking)) settings.ParkingLots = parking; break;
                    case "mappedGroundPaint": if (bool.TryParse(value, out bool ground)) settings.MappedGroundPaint = ground; break;
                    case "realSeaFloor": if (bool.TryParse(value, out bool seaFloor)) settings.RealSeaFloor = seaFloor; break;
                }
            }
            settings.Layers = PanelDefaults.Layers.Union(on).Except(off).ToArray();
            return settings;
        }

        private static string Bool(bool value) => value ? "true" : "false";

        /// <summary>An enum value by its name only: a number is not a name.</summary>
        private static bool TryName<T>(string value, out T result) where T : struct, Enum =>
            Enum.TryParse(value, false, out result) && value.Length > 0 && char.IsLetter(value[0]) && Enum.IsDefined(typeof(T), result);
    }
}
