using System;
using Game.Prefabs;
using Game.Prefabs.Water;
using Game.Rendering;
using Unity.Entities;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// Picks one of the game's water looks the way the Map Editor's Environment panel does
    /// (<c>Game.UI.Editor.EnvironmentPanelSystem.currentWaterRenderSettings</c>:
    /// <c>WaterRenderSystem.currentWaterRenderSettings = PrefabSystem.GetEntity(prefab)</c>). The game saves the
    /// choice with the map (<c>PrefabSystem</c> writes the current water settings' prefab reference).
    /// </summary>
    internal static class WaterLookWriter
    {
        /// <summary>A note for the report: the look set, or why the map keeps its own.</summary>
        public static string TryWrite(World world, string prefabName)
        {
            try
            {
                var prefabs = world.GetExistingSystemManaged<PrefabSystem>();
                var water = world.GetExistingSystemManaged<WaterRenderSystem>();
                if (prefabs == null || water == null) return "Water look left as it was: the game's water rendering is not available";
                if (!prefabs.TryGetPrefab(new PrefabID(nameof(WaterRenderSettingsPrefab), prefabName), out PrefabBase prefab) || !(prefab is WaterRenderSettingsPrefab)
                    || !prefabs.TryGetEntity(prefab, out Entity entity) || entity == Entity.Null)
                    return "Water look left as it was: the game has no water look '" + prefabName + "'";
                (float R, float G, float B)? colour = WorldEngine.Core.Import.WaterLook.ColourFor(prefabName);
                if (colour.HasValue)
                {
                    float r = colour.Value.R, g = colour.Value.G, b = colour.Value.B;
                    // A map-local copy with its own water colour, registered as ClimateWriter registers its climate copy.
                    var clone = (WaterRenderSettingsPrefab)prefab.Clone("WorldEngine Water " + Guid.NewGuid().ToString("N"));
                    if (clone == null || ReferenceEquals(clone, prefab) || clone.asset != null)
                        return "Water look left as it was: the game did not make an editable copy of '" + prefabName + "'";
                    clone.m_WaterColor = new UnityEngine.Color(r, g, b, clone.m_WaterColor.a);
                    if (!prefabs.AddPrefab(clone) || !prefabs.TryGetEntity(clone, out Entity registered) || registered == Entity.Null)
                        return "Water look left as it was: the game could not register a copy of '" + prefabName + "'";
                    water.currentWaterRenderSettings = registered;
                    return "Water look: a copy of '" + prefabName + "' with a brighter water colour (set for this place's climate)";
                }
                if (water.currentWaterRenderSettings == entity) return "Water look: '" + prefabName + "' (already set)";
                water.currentWaterRenderSettings = entity;
                return "Water look: '" + prefabName + "' (set for this place's climate)";
            }
            catch (Exception ex)
            {
                Mod.Log.Error("WorldEngine water look failed: " + ex);
                return "Water look left as it was: " + ex.Message;
            }
        }

        /// <summary>Puts a look on trial on the map: a map-local copy of its base with the trial's colours and clarity.</summary>
        public static string TryWriteTrial(World world, string name, WorldEngine.Core.Import.WaterLookValues values)
        {
            try
            {
                var prefabs = world.GetExistingSystemManaged<PrefabSystem>();
                var water = world.GetExistingSystemManaged<WaterRenderSystem>();
                if (prefabs == null || water == null) return "Water look left as it was: the game's water rendering is not available";
                if (!prefabs.TryGetPrefab(new PrefabID(nameof(WaterRenderSettingsPrefab), values.BasePrefab), out PrefabBase prefab) || !(prefab is WaterRenderSettingsPrefab))
                    return "Water look left as it was: the game has no water look '" + values.BasePrefab + "'";
                var clone = (WaterRenderSettingsPrefab)prefab.Clone("WorldEngine Water " + Guid.NewGuid().ToString("N"));
                if (clone == null || ReferenceEquals(clone, prefab) || clone.asset != null)
                    return "Water look left as it was: the game did not make an editable copy of '" + values.BasePrefab + "'";
                clone.m_WaterColor = new UnityEngine.Color(values.Water.R / 255f, values.Water.G / 255f, values.Water.B / 255f, clone.m_WaterColor.a);
                clone.m_WaterScatteringColor = new UnityEngine.Color(values.Scattering.R / 255f, values.Scattering.G / 255f, values.Scattering.B / 255f, clone.m_WaterScatteringColor.a);
                clone.m_AbsorptionDistance = values.AbsorptionDistance;
                clone.m_AmbientScattering = values.AmbientScattering;
                if (!prefabs.AddPrefab(clone) || !prefabs.TryGetEntity(clone, out Entity registered) || registered == Entity.Null)
                    return "Water look left as it was: the game could not register a copy of '" + values.BasePrefab + "'";
                water.currentWaterRenderSettings = registered;
                return "Water look: '" + name + "', a copy of '" + values.BasePrefab + "' with its own colours and clarity";
            }
            catch (Exception ex)
            {
                Mod.Log.Error("WorldEngine water look trial failed: " + ex);
                return "Water look left as it was: " + ex.Message;
            }
        }
    }
}
