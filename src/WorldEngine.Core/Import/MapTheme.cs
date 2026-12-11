namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The game theme (road signs, markings, vehicles) that fits a place. The game ships a European and a
    /// North American theme, told apart by the prefix of their assets.
    /// </summary>
    public static class MapTheme
    {
        public const string European = "EU";
        public const string NorthAmerican = "NA";

        /// <summary>The Americas, Hawaii included, take the North American theme; everywhere else the European one.</summary>
        public static string For(double latitudeDegrees, double longitudeDegrees) =>
            longitudeDegrees >= -170d && longitudeDegrees <= -30d ? NorthAmerican : European;
    }
}
