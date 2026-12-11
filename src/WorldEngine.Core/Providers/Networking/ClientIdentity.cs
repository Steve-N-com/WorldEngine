namespace WorldEngine.Core.Providers.Networking
{
    /// <summary>
    /// How the mod names itself to the services it downloads from. The public Overpass servers ask
    /// for a User-Agent that identifies the application (overpass-api.de answers HTTP 406 without
    /// one); Nominatim asks the same. Generic on purpose: no user name, email, link or machine detail.
    /// </summary>
    public static class ClientIdentity
    {
        /// <summary>The mod's version, as in WorldEngine.Mod.csproj, ui/WorldEngine.UI/mod.json and the Mod's PublishConfiguration.xml.</summary>
        public const string Version = "0.9.0-beta.7";

        public const string UserAgent = "WorldEngine-CS2-mod/" + Version + " (Cities: Skylines II map importer)";
    }
}
