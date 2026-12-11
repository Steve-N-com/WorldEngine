using Colossal.Logging;
using Game;
using Game.Modding;
using WorldEngine.Mod.Import;
using WorldEngine.Mod.UI;

namespace WorldEngine.Mod
{
    /// <summary>
    /// Thin CS2 mod entry point. All Import decisions live in WorldEngine.Core; this
    /// assembly only applies them to the game.
    /// </summary>
    public sealed class Mod : IMod
    {
        internal static readonly ILog Log = LogManager
            .GetLogger("WorldEngine")
            .SetShowsErrorsInUI(false);

        public void OnLoad(UpdateSystem updateSystem)
        {
            Log.Info(typeof(Mod).Assembly.FullName + ", build " + Version);
            Bridge.RoadCullPatch.Apply();
            updateSystem.UpdateAt<WorldEnginePanelSystem>(SystemUpdatePhase.UIUpdate);
            updateSystem.UpdateAt<ImportSystem>(SystemUpdatePhase.UIUpdate);
            updateSystem.UpdateAt<Bridge.RoadSubmissionSystem>(SystemUpdatePhase.ToolUpdate);
            updateSystem.UpdateAt<Bridge.PermanentRoadSystem>(SystemUpdatePhase.ToolUpdate);
            updateSystem.UpdateAt<Bridge.TrafficControlSystem>(SystemUpdatePhase.ToolUpdate);
            updateSystem.UpdateAt<Bridge.RoadUpgradeSystem>(SystemUpdatePhase.ToolUpdate);
            updateSystem.UpdateAt<Bridge.RoadRecheckSystem>(SystemUpdatePhase.ToolUpdate);
            updateSystem.UpdateAt<Bridge.NodeObjectSystem>(SystemUpdatePhase.ToolUpdate);
            // Trees are created here, before ModificationSystem, so the game's Modification systems see their Created tags.
            updateSystem.UpdateAt<Bridge.BeforeModificationRunner>(SystemUpdatePhase.ToolUpdate);
            // Street names go through NameSystem, which records into the EndFrameBarrier.
            updateSystem.UpdateAfter<Bridge.RoadNamingSystem, AllowBarrier<EndFrameBarrier>>(SystemUpdatePhase.MainLoop);
            updateSystem.UpdateAt<PlaceSearchSystem>(SystemUpdatePhase.UIUpdate);
            updateSystem.UpdateAt<Bridge.RoadCatalogueExportSystem>(SystemUpdatePhase.MainLoop);
            updateSystem.UpdateAt<Bridge.ParkingLotCheckSystem>(SystemUpdatePhase.MainLoop);
        }

        public void OnDispose()
        {
            Log.Info(nameof(OnDispose));
            Bridge.RoadCullPatch.Remove();
        }

        /// <summary>The mod's version and the commit it was built from ("0.9.0-beta.1+1a2b3c4d"); the panel's version line and the problem report both show it.</summary>
        internal static string Version =>
            typeof(Mod).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                is System.Reflection.AssemblyInformationalVersionAttribute[] { Length: > 0 } a ? a[0].InformationalVersion : "unknown";
    }
}
