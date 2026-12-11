namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Which of the game's water looks (a WaterRenderSettingsPrefab, one per map the game ships; 20 in game 1.7.0f1,
    /// listed in the editor's Environment panel 2026-12-04) fits a place. Most are dark navy, as the default; on the
    /// same view of Hanalei Bay "SunshinePeninsula", "BarrierIsland" and "DriftwoodReach" showed clear turquoise shallows.
    /// </summary>
    public static class WaterLook
    {
        /// <summary>On for every Import (the owner, 2026-12-04, after Hanalei and Mürren); experiments.txt "waterlook=off" goes back.</summary>
        public static bool Enabled = true;

        /// <summary>
        /// The tropical look is the game's "Archipelago" with the water colour the owner set by hand on his Hanalei map
        /// (#42adb7, read from the editor's swatch 2026-12-04; every other value of his copy equals the stock look).
        /// </summary>
        public const string Tropical = "ArchipelagoWaterRenderSettings";

        /// <summary>The water colour (red, green, blue, 0 to 1) put on a copy of the look, or null to use the look as the game ships it.</summary>
        public static (float R, float G, float B)? ColourFor(string prefabName) =>
            prefabName == Tropical ? (0x42 / 255f, 0xad / 255f, 0xb7 / 255f) : ((float, float, float)?)null;

        /// <summary>
        /// A look forced for a trial: experiments.txt "waterlook=blue", "waterlook=river" or "waterlook=glacial" puts it
        /// on the next Import whatever the place. Null outside a trial, when <see cref="Choose"/> decides.
        /// </summary>
        public static string? Trial;

        /// <summary>
        /// The values of a look on trial, or null for an unknown name. None of the game's 20 looks is brown or milky
        /// (they differ in water colour and absorption distance, 5 to 16), so each is a copy of the nearest one with its
        /// own colours; the numbers are starting points for the owner to adjust by eye.
        /// </summary>
        public static WaterLookValues? TrialValues(string? name) => name switch
        {
            // Clear deep blue for Mediterranean coasts (Monaco, Navagio): clear water, blue rather than teal.
            // First try (#2e7fc4, scattering #1b558f, absorption 16, ambient 0.4) gave saturated royal-blue shallows at
            // Monaco 2026-12-04 (the owner: tone it down, keep it realistic): darker, greyer blue and less glow.
            "blue" => new WaterLookValues("CoastWaterRenderSettings", (0x3d, 0x7a, 0x9e), (0x1f, 0x4f, 0x6e), 12f, 0.25f),
            // Murky brown-green for big silty rivers (Chongqing, the Sacramento delta): short sight into the water.
            // First try (#8c8a5c, scattering #6e6a40, absorption 2, ambient 0.5) came out near black-brown at Chongqing
            // 2026-12-04: lighter colours, and more ambient scattering so the water carries its own colour.
            "river" => new WaterLookValues("DeltaWaterRenderSettings", (0xc2, 0xb0, 0x7a), (0xb0, 0x9a, 0x5e), 4f, 0.9f),
            // Milky turquoise for glacial lakes and streams (Mürren, Zermatt).
            "glacial" => new WaterLookValues("MountainVillageWaterRenderSettings", (0x8f, 0xd0, 0xcc), (0x6a, 0xb8, 0xb6), 3f, 0.8f),
            _ => null
        };

        public const string Cold = "FjordsWaterRenderSettings";

        /// <summary>
        /// The look for a Köppen class, or null to leave the map's own: tropical climates (A) take the turquoise look,
        /// polar and alpine ones (E) the fjord look; everywhere else keeps the default.
        /// </summary>
        public static string? For(string koppenClass)
        {
            if (string.IsNullOrEmpty(koppenClass)) return null;
            return koppenClass[0] == 'A' ? Tropical : koppenClass[0] == 'E' ? Cold : null;
        }

        /// <summary>Rivers count as the map's main water from this share of the map's area (Chongqing is far above, a creek far below).</summary>
        public const double LargeRiverShare = 0.015d;

        /// <summary>
        /// The look for a place (the owner's rule, 2026-12-04), by climate and by what the water mostly is:
        /// "tropical" (tropical climate with sea), "blue" (hot-summer Mediterranean climate, Csa, with sea: Monaco,
        /// Navagio; the cool-summer kind, San Francisco, keeps the default), "fjord" (polar or alpine with sea),
        /// "glacial" (polar or alpine without sea), "river" (no sea, and rivers cover at least
        /// <see cref="LargeRiverShare"/> of the map and more than lakes do), or null for the map's own look.
        /// The shares are fractions of the map's area.
        /// </summary>
        public static string? Choose(string koppenClass, bool hasSea, double riverShare, double lakeShare)
        {
            if (string.IsNullOrEmpty(koppenClass)) return null;
            if (koppenClass[0] == 'E') return hasSea ? "fjord" : "glacial";
            if (hasSea) return koppenClass[0] == 'A' ? "tropical" : koppenClass == "Csa" ? "blue" : null;
            return riverShare >= LargeRiverShare && riverShare > lakeShare ? "river" : null;
        }

        /// <summary>The share of the map's area a water plan gives to rivers and canals, and to lakes.</summary>
        public static (double River, double Lake) Shares(WaterPlan? water)
        {
            if (water == null) return (0d, 0d);
            double cells = (double)water.Resolution * water.Resolution, river = 0d, lake = 0d;
            foreach (WaterBody body in water.Bodies)
                if (body.Kind == WaterBodyKind.River || body.Kind == WaterBodyKind.Canal) river += body.PlannedCells;
                else if (body.Kind == WaterBodyKind.Lake) lake += body.PlannedCells;
            return (river / cells, lake / cells);
        }
    }

    /// <summary>A water look made as a copy of one of the game's: its base, water and scattering colours (0 to 255), absorption distance and ambient scattering.</summary>
    public sealed class WaterLookValues
    {
        public WaterLookValues(string basePrefab, (int R, int G, int B) water, (int R, int G, int B) scattering, float absorptionDistance, float ambientScattering)
        {
            BasePrefab = basePrefab; Water = water; Scattering = scattering; AbsorptionDistance = absorptionDistance; AmbientScattering = ambientScattering;
        }

        public string BasePrefab { get; }
        public (int R, int G, int B) Water { get; }
        public (int R, int G, int B) Scattering { get; }
        public float AbsorptionDistance { get; }
        public float AmbientScattering { get; }
    }
}
