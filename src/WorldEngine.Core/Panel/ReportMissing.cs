using System;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Panel
{
    /// <summary>
    /// Which Skipped entries of an Import report the finished screen calls missing (in-game finding 1
    /// of build afe44201): only what was wanted and not built. The report marks that in its reasons:
    /// the game refused it or did not keep it (the Mod's read-back: "the game refused", "not placed: ",
    /// "not applied: ", ...), it failed ("could not be planned: ", "could not be applied to the map: ",
    /// a failed download), or planning found it could not be built in the game (a piece shorter than
    /// the game can build). Everything else Skipped is left out by design and stays in the report only:
    /// outside the map, left out by the Detail level, merged into a junction, belonging to another
    /// Layer, too small for the game's water, kept clear of roads, the game's own default kept.
    /// </summary>
    public static class ReportMissing
    {
        /// <summary>Reason parts that say the feature was wanted and not built; matched anywhere in the reason (joined reasons hold several).</summary>
        private static readonly string[] Markers =
        {
            // The game refused it, or did not do what was asked (the Mod's read-back after building).
            "the game refused",
            "the game produced no",
            "the game built no",
            "the game did not",
            "placed no outside connection",
            "the game holds water in only",
            "not placed: ",
            "not applied: ",
            "not found in the game's streets",
            // It failed.
            "could not be applied to the map: ",
            "could not be planned: ",
            "could not be prepared",
            "catalogue was not available",
            "download failed",
            "left unchanged",
            // Planning found it could not be built in the game.
            "shorter than CS2 can build",
            "shorter than the game's minimum",
            "shorter than the game's shortest path",
            "no road type in the game fits",
            "no piece of it could be planned",
            "the tunnel was not built",
            "no compatible built road curb",
            "no compatible built tram platform",
            "no compatible vanilla passenger stop prefab",
            "ambiguous match between built curbs or platforms",
        };

        /// <summary>
        /// False for the Layers whose entries count spots, areas or cells rather than features (Trees,
        /// Ground, Natural resources): a failed download is one entry for many trees, so no number of
        /// them can be said to be missing. The summary says only built and rough for them.
        /// </summary>
        public static bool Counts(Layer layer) => layer != Layer.Trees && layer != Layer.Ground && layer != Layer.NaturalResources;

        /// <summary>The entry is Skipped and its reason says it was wanted and not built.</summary>
        public static bool IsMissing(ReportEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            return entry.Outcome == Outcome.Skipped && Markers.Any(m => entry.Reason.IndexOf(m, StringComparison.Ordinal) >= 0);
        }

        /// <summary>The Layer has a Skipped entry that was wanted and not built.</summary>
        public static bool Any(LayerReport layer) => layer.Entries.Any(IsMissing);

        /// <summary>How many features of the Layer were wanted and not built.</summary>
        public static int Count(LayerReport layer) => layer.Entries.Where(IsMissing).Sum(e => e.Count);
    }
}
