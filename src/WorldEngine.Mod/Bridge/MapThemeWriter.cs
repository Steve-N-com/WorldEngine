using System;
using Game.City;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using WorldEngine.Core.Import;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// Sets the map's theme the way the Map Editor's theme buttons do
    /// (<c>Game.UI.Editor.MapPanelSystem.FetchThemes</c>: <c>CityConfigurationSystem.defaultTheme = theme</c>).
    /// </summary>
    internal static class MapThemeWriter
    {
        /// <summary>A note for the report: the theme set, or why none was.</summary>
        public static string TryWrite(World world, double latitudeDegrees, double longitudeDegrees)
        {
            try
            {
                string wanted = MapTheme.For(latitudeDegrees, longitudeDegrees);
                var city = world.GetExistingSystemManaged<CityConfigurationSystem>();
                var prefabs = world.GetExistingSystemManaged<PrefabSystem>();
                if (city == null || prefabs == null) return "Map theme left as it was: the game's city settings are not available";
                EntityQuery query = world.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<ThemeData>());
                using (NativeArray<Entity> themes = query.ToEntityArray(Allocator.Temp))
                {
                    foreach (Entity theme in themes)
                    {
                        if (!prefabs.TryGetPrefab(theme, out ThemePrefab prefab) || !string.Equals(prefab.assetPrefix, wanted, StringComparison.OrdinalIgnoreCase)) continue;
                        bool changed = city.defaultTheme != theme;
                        city.defaultTheme = theme;
                        return "Map theme: " + prefab.name + (changed ? " (set for this place)" : " (already set)");
                    }
                }
                return "Map theme left as it was: the game has no theme with the asset prefix " + wanted;
            }
            catch (Exception ex)
            {
                Mod.Log.Error("WorldEngine map theme failed: " + ex);
                return "Map theme left as it was: " + ex.Message;
            }
        }
    }
}
