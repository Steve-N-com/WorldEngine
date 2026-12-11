using System;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using WorldEngine.Core.Import;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// Sets the map's wind the way the Map Editor's Climate panel does
    /// (<c>Game.UI.Editor.ClimatePanelSystem.windDirection</c>: <c>WindSimulationSystem.SetWind(direction, 40f)</c>
    /// with a direction of length 1).
    /// </summary>
    internal static class WindWriter
    {
        private const float EditorPressure = 40f;

        /// <summary>A note for the report: the wind set, or why it was left.</summary>
        public static string TryWrite(World world, double fromDegrees)
        {
            try
            {
                var wind = world.GetExistingSystemManaged<WindSimulationSystem>();
                if (wind == null) return "Wind left as it was: the game's wind system is not available";
                (double x, double z) = ClimatePlan.WindTowards(fromDegrees);
                wind.SetWind(new float2((float)x, (float)z), EditorPressure);
                return "Wind: set to come from " + fromDegrees.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "° (clockwise from north)";
            }
            catch (Exception ex)
            {
                Mod.Log.Error("WorldEngine wind failed: " + ex);
                return "Wind left as it was: " + ex.Message;
            }
        }
    }
}
