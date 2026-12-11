using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Panel
{
    /// <summary>
    /// One step of a running Import as the player sees it (ticket #85), in the order they run:
    /// working out the plan, then each Layer in <see cref="ImportPlan.ApplyOrder"/>, then the water
    /// check and the check of built roads. The Layer steps carry their Layer's name.
    /// </summary>
    public enum ImportStep
    {
        /// <summary>Downloading and planning (with the Road Builder preparation before it).</summary>
        Planning,
        Terrain,
        Water,
        Ground,
        Roads,
        Roundabouts,
        CulDeSacs,
        Rail,
        Paths,
        TrafficControl,
        OutsideConnections,
        RoadUpgrades,
        RoadNames,
        TransitStops,
        Fences,
        Trees,
        NaturalResources,
        Climate,
        /// <summary>The opt-in parking lot trial.</summary>
        Parking,
        /// <summary>The lakes and rivers placed again and checked to hold water.</summary>
        WaterCheck,
        /// <summary>The road warnings and the re-check of built roads under the rules of a city.</summary>
        RoadCheck,
    }

    /// <summary>A selected Layer that could not be planned, or failed while it was applied; the rest of the Import carries on.</summary>
    public sealed class LayerProblem
    {
        public LayerProblem(Layer layer, string reason, bool whilePlanning, bool partial = false)
        {
            Layer = layer; Reason = reason ?? string.Empty; WhilePlanning = whilePlanning; Partial = partial;
        }

        public Layer Layer { get; }
        public string Reason { get; }

        /// <summary>True: the Layer could not be planned (often a failed download); false: it failed on the map.</summary>
        public bool WhilePlanning { get; }
        public bool Partial { get; }
    }

    /// <summary>The fixed list of steps derived from the Layers selected, and the Layers that planned nothing.</summary>
    public static class ImportSteps
    {
        /// <summary>The Layers that work on the roads: without the Roads Layer they plan nothing (ImportPlanner).</summary>
        private static readonly Layer[] NeedRoads = { Layer.RoadNames, Layer.TrafficControl, Layer.CulDeSacs, Layer.Roundabouts, Layer.RoadUpgrades };

        /// <summary>Layers whose plan is null when they simply have nothing to apply (ImportPlan); named only when their planning threw.</summary>
        private static readonly Layer[] MayHaveNothing = { Layer.TrafficControl, Layer.CulDeSacs, Layer.Roundabouts };

        /// <summary>
        /// The steps an Import of these Layers runs, in order. Known before the plan: a Layer that then
        /// plans nothing keeps its step, which passes at once, so the count does not change. The check
        /// of built roads is a step only while its Developer switch is on.
        /// </summary>
        public static IReadOnlyList<ImportStep> For(IEnumerable<Layer> layers, bool recheckBuiltRoads, bool parkingLots = false)
        {
            var selected = new HashSet<Layer>(layers.Where(ImportPlan.ApplyOrder.Contains));
            bool roads = selected.Contains(Layer.Roads);
            return ((ImportStep[])Enum.GetValues(typeof(ImportStep))).Where(step => step switch
            {
                ImportStep.Planning => true,
                ImportStep.Parking => roads && parkingLots,
                ImportStep.WaterCheck => selected.Contains(Layer.Water),
                ImportStep.RoadCheck => roads && recheckBuiltRoads,
                _ => selected.Contains(LayerOf(step)) && (roads || !NeedRoads.Contains(LayerOf(step))),
            }).ToArray();
        }

        /// <summary>The step that applies a Layer.</summary>
        public static ImportStep Of(Layer layer) => (ImportStep)Enum.Parse(typeof(ImportStep), layer.ToString());

        /// <summary>
        /// The Layers selected that have a step but planned nothing for a reason the report gives (a
        /// failed download, or planning that threw), in step order. A Layer that needs Roads is not
        /// named when Roads planned nothing: the Roads line says it.
        /// </summary>
        public static IReadOnlyList<LayerProblem> NotPlanned(IEnumerable<Layer> selected, ImportPlan plan, ImportReport report) =>
            NotPlanned(selected, layer => Planned(plan, layer), report);

        internal static IReadOnlyList<LayerProblem> NotPlanned(IEnumerable<Layer> selected, Func<Layer, bool> planned, ImportReport report)
        {
            var layers = selected.ToArray();
            var problems = new List<LayerProblem>();
            foreach (ImportStep step in For(layers, recheckBuiltRoads: false))
            {
                if (step == ImportStep.Planning || step == ImportStep.WaterCheck || step == ImportStep.RoadCheck) continue;
                Layer layer = LayerOf(step);
                LayerReport? entries = report.Layers.FirstOrDefault(l => l.Layer == layer);
                if (layer == Layer.Fences && entries != null
                    && entries.Notes.Any(note => note.StartsWith(FencesLayer.MissingTileNote, StringComparison.Ordinal)))
                {
                    problems.Add(new LayerProblem(layer, "the map servers did not return all the data", whilePlanning: true, partial: planned(layer)));
                    continue;
                }
                if (planned(layer) || (NeedRoads.Contains(layer) && !planned(Layer.Roads))) continue;
                if (entries == null || entries.Entries.Count == 0 || entries.Entries.Any(e => e.Outcome != Outcome.Skipped)) continue;
                if (MayHaveNothing.Contains(layer) && !entries.Entries.Any(e => e.Reason.StartsWith("could not be planned: ", StringComparison.Ordinal))) continue;
                problems.Add(new LayerProblem(layer, entries.Entries[0].Reason, whilePlanning: true));
            }
            return problems;
        }

        internal static Layer LayerOf(ImportStep step) => (Layer)Enum.Parse(typeof(Layer), step.ToString());

        private static bool Planned(ImportPlan plan, Layer layer) => layer switch
        {
            Layer.Terrain => plan.Terrain != null,
            Layer.Water => plan.Water != null,
            Layer.Ground => plan.Ground != null,
            Layer.Roads => plan.Roads != null,
            Layer.Roundabouts => plan.Roundabouts != null,
            Layer.CulDeSacs => plan.CulDeSacs != null,
            Layer.Rail => plan.Rail != null,
            Layer.Paths => plan.Paths != null,
            Layer.Fences => plan.Fences != null,
            Layer.TrafficControl => plan.TrafficControl != null,
            Layer.OutsideConnections => plan.OutsideConnections != null,
            Layer.RoadUpgrades => plan.RoadUpgrades != null,
            Layer.RoadNames => plan.RoadNames != null,
            Layer.TransitStops => plan.TransitStops != null,
            Layer.Trees => plan.Trees != null,
            Layer.NaturalResources => plan.NaturalResources != null,
            Layer.Climate => plan.Climate != null,
            _ => true,
        };
    }
}
