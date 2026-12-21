using System;
using System.IO;
using System.IO.Compression;

namespace WorldEngine.Core.Panel
{
    /// <summary>Local driving conventions by 0.01 degree cell. See tools/traffic/make_grid.py.</summary>
    internal static class TrafficSide
    {
        private static readonly Lazy<(ushort Start, ushort End, bool Left)[][]> Rows =
            new Lazy<(ushort, ushort, bool)[][]>(ReadGrid);

        internal static bool? LeftAt(double latitude, double longitude)
        {
            int row = (int)Math.Floor((latitude + 90) * 100);
            int column = (int)Math.Floor((longitude + 180) * 100);
            if (row < 0 || row >= Rows.Value.Length) return null;
            bool? side = null;
            foreach (var span in Rows.Value[row])
            {
                if (span.Start > column) break;
                if (column >= span.End) continue;
                if (side.HasValue && side != span.Left) return null;
                side = span.Left;
            }
            return side;
        }

        private static (ushort, ushort, bool)[][] ReadGrid()
        {
            using var stream = typeof(TrafficSide).Assembly.GetManifestResourceStream("WorldEngine.Core.Panel.traffic-side.gz");
            if (stream == null) return Array.Empty<(ushort, ushort, bool)[]>();
            using var reader = new BinaryReader(new GZipStream(stream, CompressionMode.Decompress));
            var rows = new (ushort, ushort, bool)[18000][];
            for (int i = 0; i < rows.Length; i++)
            {
                var row = rows[i] = new (ushort, ushort, bool)[reader.ReadUInt16()];
                for (int j = 0; j < row.Length; j++)
                    row[j] = (reader.ReadUInt16(), reader.ReadUInt16(), reader.ReadBoolean());
            }
            return rows;
        }
    }
}
