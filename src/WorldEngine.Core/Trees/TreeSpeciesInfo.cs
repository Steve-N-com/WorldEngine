using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Trees
{
    /// <summary>
    /// One tree species the game offers, as the Mod lists it: the prefab's name, its height and the
    /// <see cref="TreeClass"/> and <see cref="TreeGenus"/> read from them by <see cref="SpeciesNames"/>.
    /// </summary>
    public sealed class TreeSpeciesInfo
    {
        /// <param name="name">The prefab's name, for example "EU_AlderTree01".</param>
        /// <param name="heightMetres">The prefab's ObjectGeometryData height, or NaN when it has none.</param>
        public TreeSpeciesInfo(string name, float heightMetres)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            HeightMetres = heightMetres;
            Class = SpeciesNames.Classify(name, heightMetres);
            Genus = SpeciesNames.GenusOf(name, Class);
            Region = SpeciesNames.RegionOf(name);
        }

        public string Name { get; }
        public float HeightMetres { get; }
        public TreeClass Class { get; }
        public TreeGenus Genus { get; }

        /// <summary>The region the species is modelled on (its EU_ or NA_ prefix), or <see cref="TreeRegion.Other"/>.</summary>
        public TreeRegion Region { get; }

        /// <summary>
        /// The 16 species the base game offered in the Innsbruck and Davis runs (WorldEngine.log
        /// 2026-11-12), in the Mod's (name) order. Used for the report when the request carries no list.
        /// </summary>
        public static IReadOnlyList<TreeSpeciesInfo> BaseGame { get; } = new[]
        {
            "AppleTree01", "BirchTree01", "EU_AlderTree01", "EU_ChestnutTree01", "EU_PoplarTree01", "EuropeanSpruce01",
            "FlowerBushWild01", "FlowerBushWild02", "GreenBushWild01", "GreenBushWild02", "NA_HickoryTree01", "NA_LindenTree01",
            "NA_LondonPlaneTree01", "OakTree01", "PineTree01", "SpruceTree01"
        }.Select(n => new TreeSpeciesInfo(n, float.NaN)).ToArray();

        public override string ToString() => Name;
    }

    /// <summary>What kind of tree a species is, as far as the climate weights care.</summary>
    public enum TreeGenus : byte
    {
        Other,
        Oak,
        Birch,
        Alder,
        Chestnut,
        Poplar,
        Hickory,
        Linden,
        Plane,
        Spruce,
        Pine,
        FlowerBush,
        Bush,
        // The game's update of 2 December 2026 (Alpine, Arid, Mediterranean and Tropical plants).
        Palm,
        Cactus,
        Succulent,
        Bamboo,
        Eucalyptus,
        Fig,
        CabbageTree,
        Olive,
        Cherry,
        Cypress,
        StonePine,
        Maple
    }

    /// <summary>A part of the world the game's species and the Import's places are sorted into.</summary>
    public enum TreeRegion : byte
    {
        Other,
        Europe,
        NorthAmerica
    }

    /// <summary>
    /// The one name table for the game's tree prefabs. The prefab data says only how big a plant is
    /// (ObjectGeometryData.m_Size, metres): anything lower than <see cref="BushHeightMetres"/> is a
    /// bush. The game has no field for needle, broadleaf, fruit or palm (TreeData holds only
    /// m_WoodAmount), so those, the genus and the region come from the prefab name; a name the
    /// tables do not know is a broadleaf tree of genus <see cref="TreeGenus.Other"/> from no region.
    /// </summary>
    public static class SpeciesNames
    {
        /// <summary>Plants lower than this are bushes.</summary>
        public const float BushHeightMetres = 4f;

        /// <summary>Name parts per class, checked in order; the first match wins.</summary>
        private static readonly (string Part, TreeClass Class)[] Classes =
        {
            ("Bush", TreeClass.Bush), ("Shrub", TreeClass.Bush), ("Hedge", TreeClass.Bush),
            // An ornamental cherry is a park and street tree, not an orchard's.
            ("CherryBlossom", TreeClass.Broadleaf),
            ("Palm", TreeClass.Palm),
            ("Spruce", TreeClass.Conifer), ("Pine", TreeClass.Conifer), ("Fir", TreeClass.Conifer), ("Larch", TreeClass.Conifer),
            ("Cedar", TreeClass.Conifer), ("Cypress", TreeClass.Conifer), ("Juniper", TreeClass.Conifer), ("Hemlock", TreeClass.Conifer),
            ("Sequoia", TreeClass.Conifer), ("Redwood", TreeClass.Conifer), ("Thuja", TreeClass.Conifer), ("Conifer", TreeClass.Conifer),
            ("Apple", TreeClass.Fruit), ("Cherry", TreeClass.Fruit), ("Pear", TreeClass.Fruit), ("Plum", TreeClass.Fruit),
            ("Peach", TreeClass.Fruit), ("Apricot", TreeClass.Fruit), ("Orange", TreeClass.Fruit), ("Lemon", TreeClass.Fruit),
            ("Olive", TreeClass.Fruit), ("Fruit", TreeClass.Fruit), ("Orchard", TreeClass.Fruit),
        };

        /// <summary>Name parts per genus, checked in order; the first match wins. Bushes are told apart only as flowering or green.</summary>
        private static readonly (string Part, TreeGenus Genus)[] Genera =
        {
            ("Palm", TreeGenus.Palm), ("Cactus", TreeGenus.Cactus), ("Saguaro", TreeGenus.Cactus), ("PricklyPear", TreeGenus.Cactus),
            ("Agave", TreeGenus.Succulent), ("Yucca", TreeGenus.Succulent), ("Joshua", TreeGenus.Succulent), ("Bamboo", TreeGenus.Bamboo),
            ("Gum", TreeGenus.Eucalyptus), ("Eucalyptus", TreeGenus.Eucalyptus), ("Fig", TreeGenus.Fig), ("Cabbage", TreeGenus.CabbageTree),
            ("Olive", TreeGenus.Olive), ("Cherry", TreeGenus.Cherry), ("Cypress", TreeGenus.Cypress), ("StonePine", TreeGenus.StonePine),
            ("Maple", TreeGenus.Maple),
            ("Oak", TreeGenus.Oak), ("Birch", TreeGenus.Birch), ("Alder", TreeGenus.Alder), ("Chestnut", TreeGenus.Chestnut),
            ("Poplar", TreeGenus.Poplar), ("Aspen", TreeGenus.Poplar), ("Hickory", TreeGenus.Hickory), ("Linden", TreeGenus.Linden),
            ("Lime", TreeGenus.Linden), ("Plane", TreeGenus.Plane), ("Sycamore", TreeGenus.Plane),
            ("Spruce", TreeGenus.Spruce), ("Fir", TreeGenus.Spruce), ("Pine", TreeGenus.Pine),
        };

        /// <param name="name">The prefab's name.</param>
        /// <param name="heightMetres">The prefab's ObjectGeometryData height, or NaN when it has none.</param>
        public static TreeClass Classify(string name, float heightMetres)
        {
            if (heightMetres < BushHeightMetres) return TreeClass.Bush;
            foreach ((string part, TreeClass kind) in Classes)
                if (Has(name, part)) return kind;
            return TreeClass.Broadleaf;
        }

        public static TreeGenus GenusOf(string name, TreeClass kind)
        {
            // Desert bushes (agave, barrel cactus, prickly pear) are told from the green and flowering ones: they belong to dry places only.
            if (kind == TreeClass.Bush)
                return Has(name, "Cactus") || Has(name, "Saguaro") || Has(name, "PricklyPear") ? TreeGenus.Cactus : Has(name, "Agave") || Has(name, "Yucca") || Has(name, "Joshua") ? TreeGenus.Succulent
                    : Has(name, "Flower") ? TreeGenus.FlowerBush : TreeGenus.Bush;
            foreach ((string part, TreeGenus genus) in Genera)
                if (Has(name, part)) return genus;
            return TreeGenus.Other;
        }

        /// <summary>EU_ or "European" names are modelled on Europe, NA_ or "American" names on North America.</summary>
        public static TreeRegion RegionOf(string name)
        {
            // The plants of game 1.7.0 carry no prefix: those of the Mediterranean basin count as Europe's, the desert plants as North America's.
            foreach (string part in new[] { "Cypress", "StonePine", "Olive", "Fig" }) if (Has(name, part)) return TreeRegion.Europe;
            foreach (string part in new[] { "Saguaro", "Cactus", "PricklyPear", "Agave", "Yucca" }) if (Has(name, part)) return TreeRegion.NorthAmerica;
            if (name.StartsWith("EU_", StringComparison.OrdinalIgnoreCase) || Has(name, "European")) return TreeRegion.Europe;
            if (name.StartsWith("NA_", StringComparison.OrdinalIgnoreCase) || Has(name, "American")) return TreeRegion.NorthAmerica;
            return TreeRegion.Other;
        }

        /// <summary>True for the needle trees among the genera.</summary>
        public static bool IsConifer(TreeGenus genus) =>
            genus == TreeGenus.Spruce || genus == TreeGenus.Pine || genus == TreeGenus.Cypress || genus == TreeGenus.StonePine;

        private static bool Has(string name, string part) => name.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
