using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The walking and cycling paths of an Import, handed to the game after the roads through the
    /// same submission path. A path end on a road shares the road's endpoint id and position; a path
    /// end in the middle of a road piece is an <see cref="PathAttachment"/>: the Mod splits the built
    /// road there and joins the path to the new node.
    /// </summary>
    public sealed class PathsPlan
    {
        public PathsPlan(RoadsPlan network, IEnumerable<PathAttachment> attachments)
        {
            Network = network ?? throw new ArgumentNullException(nameof(network));
            Attachments = (attachments ?? throw new ArgumentNullException(nameof(attachments))).ToArray();
        }

        /// <summary>The path pieces in submission order, with retry parts like roads. Prefabs are path types or, for pedestrian streets, road types.</summary>
        public RoadsPlan Network { get; }

        // The topology compiler includes nearby roads for path connections; these are only the selected paths.
        internal (Transport.Topology.CanonicalTransportGraph Graph, Geometry.MapCoordinateContext Context,
            IReadOnlyList<Transport.Topology.TransportGraphEdge> Edges)? SourceTruth { get; set; }

        /// <summary>Path ends that join a road piece between its ends, one per endpoint id.</summary>
        public IReadOnlyList<PathAttachment> Attachments { get; }
    }

    /// <summary>A path endpoint that lies on a road piece between its ends.</summary>
    public sealed class PathAttachment
    {
        public PathAttachment(string endpoint, RoadPoint position, string roadFeature, RoadSubmission road, double roadT)
        {
            Endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
            Position = position;
            RoadFeature = roadFeature ?? string.Empty;
            Road = road ?? throw new ArgumentNullException(nameof(road));
            RoadT = roadT;
        }

        /// <summary>The endpoint id the path pieces use.</summary>
        public string Endpoint { get; }

        /// <summary>The point on the road's curve, exactly where the path pieces end.</summary>
        public RoadPoint Position { get; }

        /// <summary>The road's report feature, for the log and the report.</summary>
        public string RoadFeature { get; }

        /// <summary>The planned road piece the path joins.</summary>
        public RoadSubmission Road { get; }

        /// <summary>The parameter along the road piece's curve.</summary>
        public double RoadT { get; }

        public override string ToString() => Endpoint + " at " + Position + " on " + RoadFeature;
    }
}
