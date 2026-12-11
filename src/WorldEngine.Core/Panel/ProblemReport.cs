using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace WorldEngine.Core.Panel
{
    /// <summary>Where Report a problem is on the finished screen (ticket #87).</summary>
    public enum ProblemReportStep
    {
        /// <summary>Not pressed yet: the button is shown.</summary>
        None,
        /// <summary>The zip's files are being read and cleaned on a background task, before they are listed.</summary>
        Preparing,
        /// <summary>The zip's contents are listed, with Create report and Cancel.</summary>
        Confirming,
        /// <summary>The zip is being written on a background task.</summary>
        Creating,
        /// <summary>The zip was written; its folder and the new issue were opened.</summary>
        Created,
        /// <summary>The zip could not be written; the detail says why.</summary>
        Failed,
    }

    /// <summary>What Report a problem is made from. The Mod gathers it; nothing here touches the game.</summary>
    public sealed class ProblemReportInput
    {
        /// <summary>The panel's settings, which on the finished screen are the settings the Import used, and how it ended.</summary>
        public PanelInput Settings { get; set; } = new PanelInput();

        /// <summary>The place's name, when known; empty means the name picked in the panel (<see cref="PanelInput.PlaceName"/>), else the coordinates name it.</summary>
        public string Place { get; set; } = string.Empty;

        /// <summary>The saved Import report as text and as JSON; empty when there is none.</summary>
        public string ReportText { get; set; } = string.Empty;
        public string ReportJson { get; set; } = string.Empty;

        /// <summary>The whole WorldEngine progress log; only the last Import of it is kept.</summary>
        public string LogText { get; set; } = string.Empty;

        public string GameVersion { get; set; } = string.Empty;

        /// <summary>The enabled mods by name and version; null when the game did not say.</summary>
        public IReadOnlyList<string>? EnabledMods { get; set; }

        /// <summary>The Windows user names to take out of every path (the account and its profile folder's name).</summary>
        public IReadOnlyList<string> UserNames { get; set; } = new string[0];

        /// <summary>When the report is made; names the zip.</summary>
        public DateTime Created { get; set; }
    }

    /// <summary>One file of the problem report: its name in the zip, what it is in the player's words, and its text.</summary>
    public sealed class ProblemReportEntry
    {
        public ProblemReportEntry(string name, string description, string content) { Name = name; Description = description; Content = content; }

        public string Name { get; }
        public string Description { get; }
        public string Content { get; }
    }

    /// <summary>
    /// Report a problem (ticket #87): the zip's files, with the Windows user name taken out of every
    /// path in them, and the address of a new GitHub issue with the details filled in. The Mod writes
    /// the zip, opens its folder and opens the address; it uploads nothing.
    /// </summary>
    public sealed class ProblemReport
    {
        /// <summary>The GitHub owner and repository issues go to; the public repository does not exist yet.</summary>
        public const string Repository = "Aelerity/WorldEngine";

        /// <summary>Browsers and GitHub handle addresses up to about this long.</summary>
        public const int MaxAddressLength = 2000;

        /// <summary>A log without an "Import start" keeps this many of its last lines.</summary>
        public const int LogLinesWithoutStart = 2000;

        /// <summary>What replaces the user's profile folder in every path.</summary>
        public const string ProfileToken = "%USERPROFILE%";

        private const string ImportStart = "Import start:";

        private ProblemReport(IReadOnlyList<ProblemReportEntry> entries, string zipName, string issueAddress)
        {
            Entries = entries; ZipName = zipName; IssueAddress = issueAddress;
        }

        /// <summary>The zip's files in order: the Import report (text, JSON), the log of the last Import, the settings and versions.</summary>
        public IReadOnlyList<ProblemReportEntry> Entries { get; }

        /// <summary>"worldengine-problem-yyyyMMdd-HHmmss.zip".</summary>
        public string ZipName { get; }

        /// <summary>A new issue in <see cref="Repository"/> with the title and body filled in; at most <see cref="MaxAddressLength"/> characters.</summary>
        public string IssueAddress { get; }

        public static ProblemReport Create(ProblemReportInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            IReadOnlyList<string> names = input.UserNames ?? new string[0];
            var entries = new List<ProblemReportEntry>();
            void Add(string name, string description, string content) =>
                entries.Add(new ProblemReportEntry(name, description, RemoveUserName(content, names)));
            if (input.ReportText.Length > 0) Add("import-report.txt", "the report", input.ReportText);
            if (input.ReportJson.Length > 0) Add("import-report.json", "the report as data", input.ReportJson);
            Add("worldengine-log.txt", "the World Engine log of the last run", LastImport(input.LogText));
            Add("settings-and-versions.txt", "the settings used, the mod and game versions and the enabled mods", Settings(input));
            string zipName = "worldengine-problem-" + input.Created.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".zip";
            return new ProblemReport(entries, zipName, RemoveUserName(Address(input), names));
        }

        /// <summary>Writes the entries as one zip, UTF-8 without a byte order mark; the stream stays open.</summary>
        public void WriteZip(Stream stream)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            var utf8 = new UTF8Encoding(false);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
            foreach (ProblemReportEntry entry in Entries)
            {
                ZipArchiveEntry file = zip.CreateEntry(entry.Name, CompressionLevel.Optimal);
                using Stream content = file.Open();
                byte[] bytes = utf8.GetBytes(entry.Content);
                content.Write(bytes, 0, bytes.Length);
            }
        }

        /// <summary>
        /// The text with the user's profile folder replaced by <see cref="ProfileToken"/> in every
        /// form a path takes: "C:\Users\name", "C:/Users/name", JSON's "C:\\Users\\name", URL-encoded
        /// ("C%3A%5CUsers%5Cname", the name's spaces as %20) and the bare "\Users\name" segment.
        /// A longer folder name that starts with the user name is left alone.
        /// </summary>
        public static string RemoveUserName(string text, IEnumerable<string> userNames)
        {
            if (string.IsNullOrEmpty(text) || userNames == null) return text ?? string.Empty;
            var forms = new List<string>();
            foreach (string name in userNames)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                forms.Add(Regex.Escape(name));
                string encoded = Uri.EscapeDataString(name);
                if (encoded != name) forms.Add(Regex.Escape(encoded));
            }
            if (forms.Count == 0) return text;
            const string separator = @"(?:\\\\|\\|/|%5C|%2F)";
            var profile = new Regex(@"(?:\b[A-Z](?::|%3A))?" + separator + "Users" + separator + "(?:" + string.Join("|", forms) + @")(?![\w.~-])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return profile.Replace(text, ProfileToken);
        }

        /// <summary>The log's lines from the last "Import start" on; without one, its last <see cref="LogLinesWithoutStart"/> lines.</summary>
        public static string LastImport(string log)
        {
            if (string.IsNullOrEmpty(log)) return string.Empty;
            int at = log.LastIndexOf(ImportStart, StringComparison.Ordinal);
            if (at >= 0) return log.Substring(log.LastIndexOf('\n', at) + 1);
            // Walk back over the last lines; a final newline ends the last line rather than starting one.
            int position = log.EndsWith("\n", StringComparison.Ordinal) ? log.Length - 1 : log.Length;
            for (int i = 0; i < LogLinesWithoutStart; i++)
            {
                int newline = position > 0 ? log.LastIndexOf('\n', position - 1) : -1;
                if (newline < 0) return log;
                position = newline;
            }
            return log.Substring(position + 1);
        }

        private static string Settings(ProblemReportInput input)
        {
            PanelInput s = input.Settings;
            var text = new StringBuilder()
                .Append("World Engine problem report, ").Append(input.Created.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append('\n')
                .Append("Ended: ").Append(PanelTexts.ReportEndLine(s.End, s.EndDetail)).Append('\n');
            if (PlaceName(input).Length > 0) text.Append("Place: ").Append(PlaceName(input)).Append('\n');
            text.Append("Latitude: ").Append(s.Latitude.Trim()).Append('\n')
                .Append("Longitude: ").Append(s.Longitude.Trim()).Append('\n')
                .Append("Scale: ").Append(PanelTexts.ScaleLabel(s.ScalePercent)).Append('\n')
                .Append("Detail level (Road Detail): ").Append(PanelTexts.DetailLevelLabel(s.DetailLevel)).Append('\n')
                .Append("Layers: ").Append(string.Join(", ", s.Layers)).Append('\n')
                .Append("Force invalid shapes: ").Append(s.ForceInvalidShape ? "on" : "off").Append('\n')
                .Append("Check the built roads: ").Append(s.RecheckBuiltRoads ? "on" : "off").Append('\n')
                .Append("Write the diagnostic tables: ").Append(s.DiagnosticTables ? "on" : "off").Append('\n')
                .Append("Parking lots (trial): ").Append(s.ParkingLots ? "on" : "off").Append('\n');
            // Without Road Builder nothing is said about it (spec #82, ticket #88).
            if (s.RoadBuilderPresent)
            {
                text.Append("Road Builder roads wanted: ").Append(s.WantRoadBuilder ? "yes" : "no").Append('\n')
                    .Append("Road Builder present: yes\n")
                    .Append("Road Builder roads used: ").Append(PanelModel.UsesRoadBuilder(s) ? "yes" : "no").Append('\n');
                if (s.RoadBuilderReason.Trim().Length > 0) text.Append("Road Builder note: ").Append(s.RoadBuilderReason.Trim()).Append('\n');
            }
            text.Append("Tree density: ").Append(s.TreeDensity).Append('\n')
                .Append("Smoothing: ").Append(s.Smoothing).Append('\n')
                .Append("Road classes: ").Append(Import.RoadClassChoice.Text(s.RoadClasses)).Append('\n')
                .Append("World Engine version: ").Append(Known(s.ModVersion)).Append('\n')
                .Append("Game version: ").Append(Known(input.GameVersion)).Append('\n');
            if (input.EnabledMods == null) text.Append("Enabled mods: unknown\n");
            else
            {
                text.Append("Enabled mods (").Append(input.EnabledMods.Count.ToString(CultureInfo.InvariantCulture)).Append("):\n");
                foreach (string mod in input.EnabledMods) text.Append("  ").Append(mod).Append('\n');
            }
            return text.ToString();
        }

        /// <summary>The place's name: the one given, else the one picked in the panel; empty for typed coordinates.</summary>
        private static string PlaceName(ProblemReportInput input) =>
            input.Place.Trim().Length > 0 ? input.Place.Trim() : (input.Settings.PlaceName ?? string.Empty).Trim();

        private static string Known(string value) => string.IsNullOrWhiteSpace(value) ? "unknown" : value.Trim();

        /// <summary>The new issue's address; long values are cut shorter until it fits.</summary>
        private static string Address(ProblemReportInput input)
        {
            for (int room = 200; ; room /= 2)
            {
                string address = Address(input, room);
                if (address.Length <= MaxAddressLength || room == 0) return address;
            }
        }

        private static string Address(ProblemReportInput input, int room)
        {
            PanelInput s = input.Settings;
            string coordinates = Clip(s.Latitude.Trim(), room) + ", " + Clip(s.Longitude.Trim(), room);
            string name = PlaceName(input);
            string place = name.Length > 0 ? Clip(name, room) : coordinates;
            string body = string.Join("\n", new[]
            {
                "### What I expected", "", "", "",
                "### What happened", "", "", "",
                "### Place and settings", "",
                "- Place: " + (name.Length > 0 ? place + " (" + coordinates + ")" : coordinates),
                "- Scale: " + PanelTexts.ScaleLabel(s.ScalePercent),
                "- Road Detail: " + PanelTexts.DetailLevelLabel(s.DetailLevel), "",
                "### Versions", "",
                "- World Engine: " + Clip(Known(s.ModVersion), room),
                "- Game: " + Clip(Known(input.GameVersion), room), "",
                "Attach the report zip from the folder that just opened.",
            });
            return "https://github.com/" + Repository + "/issues/new?title=" + Uri.EscapeDataString("Problem generating " + place)
                + "&body=" + Uri.EscapeDataString(body);
        }

        private static string Clip(string value, int room) => value.Length <= room ? value : value.Substring(0, room) + "...";
    }
}
