using System;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Ground
{
    /// <summary>
    /// The game's sets of terrain textures ("biomes", from game 1.7.0 of 2 December 2026): the ground's own
    /// grass, dirt and rock and the four paint slots. Read from the game on 1.7.0f1 (the Mod lists them in its log):
    /// <list type="bullet">
    /// <item>Temperate (DefaultTerrainRenderSettings): slots dry grass, forest floor, light dirt, sand.</item>
    /// <item>Alpine: ground of temperate grass, rocky ground and alpine rock; slots dry grass, forest floor, gravel, sand.</item>
    /// <item>Arid: ground of dry grass, rocky ground and arid rock; slots grass, fertile grass, dirt, sand.</item>
    /// <item>Mediterranean: slots dry grass, fertile grass, dirt, sand.</item>
    /// <item>Tropical: slots dry grass, forest floor, dirt, sand.</item>
    /// </list>
    /// </summary>
    public enum TerrainSet : byte
    {
        Temperate,
        Alpine,
        Arid,
        Mediterranean,
        Tropical
    }

    public static class TerrainSets
    {
        /// <summary>
        /// The set for a climate: its main climate group; boreal, alpine and polar places get the alpine set.
        /// Mediterranean climates keep the temperate set: with the Mediterranean one Davis came out golden-brown from edge
        /// to edge, town included, and the owner judged that it does not fit the place (2026-12-02).
        /// </summary>
        public static TerrainSet For(TreeClimate zone)
        {
            if (zone == null) throw new ArgumentNullException(nameof(zone));
            if (zone.Desert) return TerrainSet.Arid;
            switch (zone.Group)
            {
                case ClimateGroup.Tropical: return TerrainSet.Tropical;
                case ClimateGroup.BorealAlpine:
                case ClimateGroup.Polar: return TerrainSet.Alpine;
                default: return TerrainSet.Temperate;
            }
        }

        /// <summary>Median height above sea level from which a continental mountain place gets the alpine set.</summary>
        public const double MountainMedianMetres = 800d;
        /// <summary>Height between the lowest and highest twentieth of the map that such a place must also span.</summary>
        public const double MountainReliefMetres = 600d;

        /// <summary>
        /// The set for a climate and the map's heights. A place in a temperate continental climate that lies high and
        /// spans a mountain's relief gets the alpine set: Yosemite Valley (Köppen Dsb, floor at 1200 m under 2200 m
        /// rims) looked better with it than with the temperate one (the owner, 2026-12-03). A high plain keeps the temperate set.
        /// </summary>
        public static TerrainSet For(TreeClimate zone, double medianHeightMetres, double reliefMetres)
        {
            TerrainSet set = For(zone);
            // An inland height fit can put a deep valley close to game sea level.
            // A full mountain wall either side of the valley still reads as Alpine.
            bool mountain = reliefMetres >= MountainReliefMetres &&
                (medianHeightMetres >= MountainMedianMetres || reliefMetres >= 2 * MountainReliefMetres);
            return set == TerrainSet.Temperate && zone.Group == ClimateGroup.TemperateContinental && mountain
                ? TerrainSet.Alpine : set;
        }

        /// <summary>
        /// The lands around the Mediterranean Sea (Iberia and Morocco to the Levant, the north African coast to
        /// southern France, northern Italy and the Turkish coasts), as a box of latitude and longitude.
        /// </summary>
        public static bool AroundTheMediterranean(double latitudeDegrees, double longitudeDegrees) =>
            latitudeDegrees >= 27d && latitudeDegrees <= 46d && longitudeDegrees >= -10d && longitudeDegrees <= 37d;

        /// <summary>
        /// The set for a place: as by its climate and heights, and the Mediterranean set for a Mediterranean climate in the
        /// lands around the Mediterranean Sea only (the owner, 2026-12-03). Davis and San Francisco have the climate but
        /// lie in California and keep the temperate set, which is what he judged right for them.
        /// </summary>
        public static TerrainSet For(TreeClimate zone, double latitudeDegrees, double longitudeDegrees, double medianHeightMetres, double reliefMetres)
        {
            if (zone == null) throw new ArgumentNullException(nameof(zone));
            if (zone.Desert) return TerrainSet.Arid;
            if (zone.ColdWinterInterior || zone.MildDryCoast || (zone.Code >= 4 && zone.Code <= 6)) return TerrainSet.Temperate;
            if (zone.Group == ClimateGroup.Mediterranean && AroundTheMediterranean(latitudeDegrees, longitudeDegrees)) return TerrainSet.Mediterranean;
            return For(zone, medianHeightMetres, reliefMetres);
        }

        /// <summary>The game's prefab (a TerrainRenderSettingsPrefab) of the set.</summary>
        public static string PrefabName(TerrainSet set) =>
            set == TerrainSet.Alpine ? "DefaultAlpineTerrainRenderSettings" : set == TerrainSet.Arid ? "DefaultAridTerrainRenderSettings"
            : set == TerrainSet.Mediterranean ? "DefaultMediterraneanTerrainRenderSettings" : set == TerrainSet.Tropical ? "DefaultTropicTerrainRenderSettings"
            : "DefaultTerrainRenderSettings";

        public static string Name(TerrainSet set) =>
            set == TerrainSet.Alpine ? "alpine" : set == TerrainSet.Arid ? "arid" : set == TerrainSet.Mediterranean ? "Mediterranean" : set == TerrainSet.Tropical ? "tropical" : "temperate";

        /// <summary>What a paint slot shows in the set, for the report.</summary>
        public static string Look(TerrainSet set, int slot)
        {
            switch (slot)
            {
                case GroundPaintTable.DryGrassSlot: return set == TerrainSet.Arid ? "grass" : "dry grass";
                case GroundPaintTable.ForestFloorSlot: return set == TerrainSet.Arid || set == TerrainSet.Mediterranean ? "fertile grass" : "forest floor";
                case GroundPaintTable.DirtSlot: return set == TerrainSet.Alpine ? "gravel" : set == TerrainSet.Temperate ? "light dirt" : "dirt";
                case GroundPaintTable.SandSlot: return "sand";
                default: return "?";
            }
        }
    }
}
