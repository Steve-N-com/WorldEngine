using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Colossal.Mathematics;
using Game.Areas;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using WorldEngine.Core.Import;
using Transform = Game.Objects.Transform;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// Trial (experiments.txt "parking=build"): builds one mapped parking lot in the game, to look at.
    /// <para>
    /// The pavement is one of the game's surface areas, created the way Game.Tools.GenerateAreasSystem
    /// reads it (Game.dll 1.7.0f1, read with ilspycmd on 2026-12-05): a definition with
    /// CreationDefinition (CreationFlags.Permanent), the outline as a closed Game.Areas.Node ring with
    /// elevation float.MinValue (the game then lays each node on the ground) and Updated.
    /// </para>
    /// <para>
    /// Each stall is the game's parking marking object, created from its ObjectData archetype as the
    /// trees are. Its parking lane only finds a driving lane among the lanes of the object's owner or
    /// of the net it is attached to (Game.Net.LaneConnectionSystem.FindParkingConnection), so a stall
    /// beside a built road (the mapped aisle) gets Game.Objects.Attached to that road. Whether the game
    /// then leaves the stall where it is and links its lane is what <see cref="Check"/> reads back.
    /// </para>
    /// </summary>
    public sealed class ParkingLotWriter
    {
        private static readonly string[] SurfaceNames = { "Asphalt Surface 01", "Pavement Surface 01", "Concrete Surface 01" };
        private const string StallName = "ParkingLotDecal01";

        /// <summary>Metres of a stall's depth at each end that another road may touch before the stall is left off.</summary>
        private const float RoadClearance = 0.3f;
        /// <summary>The strip along each edge of an aisle road that is not a driving lane (the 8 m Alley drives on its middle 6 m): stalls open over it, as wide as real aisles are.</summary>
        private const float AisleEdge = 1f;

        private readonly World _world;
        private readonly EntityManager _manager;
        private readonly List<(Entity Stall, float3 At, bool Attached, Entity Beside)> _stalls = new List<(Entity, float3, bool, Entity)>();
        private Entity _surface, _stall;
        private int _areasBefore;

        public ParkingLotWriter(World world)
        {
            _world = world ?? throw new ArgumentNullException(nameof(world));
            _manager = world.EntityManager;
        }

        /// <summary>The middle of the lot built, for the camera.</summary>
        public float3 Centre { get; private set; }

        /// <summary>
        /// The lot to try: laid out on mapped aisles, of a size that is easy to judge, nearest the middle of the map.
        /// </summary>
        public static ParkingArea? Choose(ParkingAreas areas)
        {
            ParkingArea[] laid = areas.Areas.Where(a => a.Layout.Skipped.Length == 0).ToArray();
            ParkingArea[] good = laid.Where(a => a.Layout.Aisles.Any(x => x.Mapped) && a.Layout.Stalls.Count >= 30 && a.Layout.Stalls.Count <= 200).ToArray();
            return (good.Length != 0 ? good : laid).OrderBy(a => Math.Abs(a.Layout.Outline.Average(p => p.X)) + Math.Abs(a.Layout.Outline.Average(p => p.Z))).FirstOrDefault();
        }

        /// <summary>
        /// Reads the game's prefab sizes on the game thread, then lays out the lot using the road snapshot.
        /// </summary>
        public void Prepare(ParkingArea area, IReadOnlyList<(Entity Edge, Bezier4x3 Curve, float Width, bool Road)> allRoads)
        {
            var text = new System.Text.StringBuilder("Parking lot trial, " + area.SourceId + ": ");
            _surface = FindPrefab<AreaData>(SurfaceNames, out _);
            _stall = FindPrefab<ObjectData>(new[] { StallName }, out _);
            if (_surface == Entity.Null || _stall == Entity.Null)
            {
                _buildNote = text.Append(_surface == Entity.Null ? "no pavement prefab is available" : "no parking marking prefab is available").ToString();
                return;
            }

            // What the game's marking is: its size, whether an attached one is moved onto its road, and the parking lane it carries.
            var spec = new ParkingSpec();
            float slotWidth = 0f, slotDepth = 0f;
            ObjectGeometryData geometry = _manager.HasComponent<ObjectGeometryData>(_stall) ? _manager.GetComponentData<ObjectGeometryData>(_stall) : default;
            text.Append("marking '").Append(StallName).Append("' is ").Append(F(geometry.m_Size.x)).Append(" x ").Append(F(geometry.m_Size.z)).Append(" m");
            bool movedWhenAttached = _manager.HasComponent<PlaceableObjectData>(_stall)
                && (_manager.GetComponentData<PlaceableObjectData>(_stall).m_Flags & Game.Objects.PlacementFlags.CanOverlap) == 0;
            text.Append(movedWhenAttached ? ", placeable without CanOverlap (attached to a road, the game would move it onto the road)" : ", placeable with CanOverlap");
            if (_manager.HasBuffer<Game.Prefabs.SubLane>(_stall))
                foreach (Game.Prefabs.SubLane lane in _manager.GetBuffer<Game.Prefabs.SubLane>(_stall, true))
                {
                    text.Append("; lane nodes ").Append(lane.m_NodeIndex.x).Append('/').Append(lane.m_NodeIndex.y);
                    text.Append(" from (").Append(F(lane.m_Curve.a.x)).Append(", ").Append(F(lane.m_Curve.a.z)).Append(") to (").Append(F(lane.m_Curve.d.x)).Append(", ").Append(F(lane.m_Curve.d.z)).Append(')');
                    if (_manager.HasComponent<ParkingLaneData>(lane.m_Prefab))
                    {
                        ParkingLaneData slot = _manager.GetComponentData<ParkingLaneData>(lane.m_Prefab);
                        // One marking is one slot: the next one starts a slot interval on, so neighbours share a line.
                        if (slot.m_SlotInterval >= 1.5f && slot.m_SlotInterval <= 8f) slotWidth = slot.m_SlotInterval;
                        if (slot.m_SlotSize.y >= 3f && slot.m_SlotSize.y <= 8f) slotDepth = slot.m_SlotSize.y;
                        text.Append(" slot ").Append(F(slot.m_SlotSize.x)).Append(" x ").Append(F(slot.m_SlotSize.y)).Append(" m, angle ").Append(F(slot.m_SlotAngle)).Append(", interval ").Append(F(slot.m_SlotInterval));
                    }
                }
            if (slotWidth > 0f) spec.StallWidth = slotWidth;
            else if (geometry.m_Size.x >= 1.5f && geometry.m_Size.x <= 8f) spec.StallWidth = geometry.m_Size.x;
            if (slotDepth > 0f) spec.StallDepth = slotDepth;
            else if (geometry.m_Size.z >= 3f && geometry.m_Size.z <= 8f) spec.StallDepth = geometry.m_Size.z;
            // A deeper stall was tried on 2026-12-05 to keep the marking off the aisle's road: back-to-back rows then no longer fitted
            // between mapped aisles (3,500 fewer stalls in Davis) and the roads the game refuses in a city stayed as many.
            _depth = (float)spec.StallDepth; _width = (float)spec.StallWidth;

            // Everything below works on snapshots. Only the tool callback may read or change entities.
            _layoutTask = Task.Run(() => CalculateLayout(area, allRoads, spec, text));
        }

        private ParkingLotLayout? CalculateLayout(ParkingArea area,
            IReadOnlyList<(Entity Edge, Bezier4x3 Curve, float Width, bool Road)> allRoads, ParkingSpec spec, System.Text.StringBuilder text)
        {
            // The built roads over the lot: the mapped aisles when the Import built them.
            float2 min = new float2((float)area.Layout.Outline.Min(p => p.X), (float)area.Layout.Outline.Min(p => p.Z)) - 20f;
            float2 max = new float2((float)area.Layout.Outline.Max(p => p.X), (float)area.Layout.Outline.Max(p => p.Z)) + 20f;
            Centre = new float3((min.x + max.x) / 2f, 0f, (min.y + max.y) / 2f);
            var roads = new List<(Entity Edge, Bezier4x3 Curve, float Width, bool Road)>();
            foreach ((Entity Edge, Bezier4x3 Curve, float Width, bool Road) road in allRoads)
            {
                Bezier4x3 c = road.Curve;
                float2 lo = math.min(math.min(c.a.xz, c.b.xz), math.min(c.c.xz, c.d.xz)), hi = math.max(math.max(c.a.xz, c.b.xz), math.max(c.c.xz, c.d.xz));
                if (math.any(hi < min) || math.any(lo > max)) continue;
                // The lot's own aisle: a built road that follows a mapped aisle. Stalls open onto its driving lanes, over its edge strip.
                float2 mid = MathUtils.Position(c, 0.5f).xz;
                bool ownAisle = road.Road && (area.Layout.Aisles.Any(x => x.Mapped && MathUtils.Distance(new Line2.Segment(new float2((float)x.A.X, (float)x.A.Z), new float2((float)x.B.X, (float)x.B.Z)), mid, out _) < 2f)
                    // A road joining the lot to a street has its middle outside the lot: it still carries the aisle it runs along.
                    || ParkingAisles.CarriesAisle(Enumerable.Range(0, 17).Select(i => { float3 p = MathUtils.Position(c, i / 16f); return new RoadPoint(p.x, p.z); }).ToArray(), area.Layout.Aisles, 2d));
                roads.Add(ownAisle ? (road.Edge, road.Curve, Math.Max(2f, road.Width - 2f * AisleEdge), true) : road);
            }
            // Real lots are tighter than the game's marking: the closed end may reach a little past the mapped outline and into the row behind.
            spec.Overhang = 1d; spec.RowOverlap = 0.6d;
            if (!roads.Any(r => r.Road))
            {
                _buildNote = text.Append("; no built road runs through the lot").ToString();
                return null;
            }
            // Measure each mapped segment against the built road snapshot. Core uses
            // that width for this segment's stalls and for clearance from other rows.
            double DriveWidth(RoadPoint a, RoadPoint b)
            {
                var mid = new float2((float)((a.X + b.X) / 2), (float)((a.Z + b.Z) / 2));
                float nearest = 4f, width = 0f;
                foreach (var road in roads)
                {
                    if (!road.Road) continue;
                    float distance = MathUtils.Distance(road.Curve.xz, mid, out _);
                    if (distance > nearest || distance == nearest && width != 0f) continue;
                    nearest = distance;
                    width = road.Width;
                }
                return width;
            }
            text.Append("; ").Append(roads.Count).Append(" built road pieces over the lot, widths measured per aisle");

            ParkingLotLayout layout = ParkingLots.Layout(area.Layout.Outline, area.MappedAisles, spec, DriveWidth);
            if (layout.Skipped.Length != 0)
            {
                _buildNote = text.Append("; with the game's sizes it is not laid out: ").Append(layout.Skipped).ToString();
                return null;
            }
            _roads = roads;
            _buildNote = text.ToString();
            return layout;
        }

        private Task<ParkingLotLayout?>? _layoutTask;
        private string _buildNote = string.Empty;

        public bool LayoutReady => _layoutTask?.IsCompleted != false;
        public int StallCount { get; private set; }
        public int StallsTrimmed { get; private set; }

        /// <summary>Queues the pavement for a prepared lot, before the game's ModificationSystem.</summary>
        public string Build(ParkingArea area, int stallsAvailable)
        {
            ParkingLotLayout? layout;
            try { layout = _layoutTask?.GetAwaiter().GetResult(); }
            catch (Exception ex) { return "Parking lot trial, " + area.SourceId + ": the layout failed: " + ex.Message; }
            finally { _layoutTask = null; }
            if (layout == null) return _buildNote;
            StallCount = Math.Min(stallsAvailable, layout.Stalls.Count);
            StallsTrimmed = layout.Stalls.Count - StallCount;

            // The pavement.
            EntityQuery areas = _manager.CreateEntityQuery(ComponentType.ReadOnly<Area>(), ComponentType.ReadOnly<Game.Areas.Surface>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            try { _areasBefore = areas.CalculateEntityCount(); }
            finally { areas.Dispose(); }
            Entity definition = _manager.CreateEntity(ComponentType.ReadWrite<CreationDefinition>(), ComponentType.ReadWrite<Game.Areas.Node>(), ComponentType.ReadWrite<Updated>());
            _manager.SetComponentData(definition, new CreationDefinition { m_Prefab = _surface, m_Flags = CreationFlags.Permanent, m_RandomSeed = unchecked((int)area.WayId) });
            DynamicBuffer<Game.Areas.Node> nodes = _manager.GetBuffer<Game.Areas.Node>(definition);
            IReadOnlyList<RoadPoint> ring = layout.Outline;
            int count = ring.Count > 1 && ring[0].X == ring[ring.Count - 1].X && ring[0].Z == ring[ring.Count - 1].Z ? ring.Count - 1 : ring.Count;
            for (int i = 0; i <= count; i++)
                nodes.Add(new Game.Areas.Node(new float3((float)ring[i % count].X, 0f, (float)ring[i % count].Z), float.MinValue));
            _definition = definition;
            _layout = layout;
            _corner = new float2((float)ring[0].X, (float)ring[0].Z);
            return _buildNote + "; paved with " + count + " corners";
        }

        /// <summary>Every built road piece on the map, with its width: read once when many lots are built.</summary>
        public static List<(Entity Edge, Bezier4x3 Curve, float Width, bool Road)> Roads(EntityManager manager)
        {
            var roads = new List<(Entity Edge, Bezier4x3 Curve, float Width, bool Road)>();
            EntityQuery edges = manager.CreateEntityQuery(ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            try
            {
                using (NativeArray<Entity> all = edges.ToEntityArray(Allocator.Temp))
                    foreach (Entity edge in all)
                    {
                        // Roads, and the paths and tracks a stall must not lie on.
                        Entity prefab = manager.GetComponentData<PrefabRef>(edge).m_Prefab;
                        if (!manager.HasComponent<NetGeometryData>(prefab)) continue;
                        if (!manager.HasComponent<RoadData>(prefab) && !manager.HasComponent<PathwayData>(prefab) && !manager.HasComponent<TrackData>(prefab)) continue; // not fences, power lines or pipes
                        roads.Add((edge, manager.GetComponentData<Curve>(edge).m_Bezier, manager.GetComponentData<NetGeometryData>(prefab).m_DefaultWidth, manager.HasComponent<Road>(edge)));
                    }
            }
            finally { edges.Dispose(); }
            return roads;
        }

        /// <summary>True once <see cref="Build"/> laid the lot out and asked the game for its pavement.</summary>
        public bool Laid => _layout != null;

        /// <summary>What <see cref="Check"/> counted: markings placed, still there, moved by the game; parking lanes, and those linked to a driving and to a walking lane.</summary>
        public int Placed, Alive, Moved, Parking, Linked, Walking, Loose;

        /// <summary>Stalls left off because another road, a path or a track runs through them.</summary>
        public int Crossed, CrossedRoad;

        /// <summary>Stalls whose parking lane found no walking lane, by the kind of road beside them.</summary>
        public readonly Dictionary<string, int> NoWalkBeside = new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>True when the game made the pavement.</summary>
        public bool Paved => _lot != Entity.Null && _manager.Exists(_lot);

        private ParkingLotLayout? _layout;
        private List<(Entity Edge, Bezier4x3 Curve, float Width, bool Road)> _roads = new List<(Entity, Bezier4x3, float, bool)>();
        private float _depth, _width;
        private float2 _corner;
        private Entity _lot, _carrier;
        private int _nextStall, _ownedAisles;
        private float4[]? _roadBoxes;
        private readonly HashSet<Entity> _aislesWithStalls = new HashSet<Entity>();

        /// <summary>Time spent in <see cref="PlaceStalls"/> itself, over how many calls (one a frame), and the longest call.</summary>
        public double PlaceMilliseconds, LongestPlaceMilliseconds;
        public int PlaceCalls;

        /// <summary>How far a point lies outside a box (min x, min z, max x, max z); 0 inside.</summary>
        private static float BoxDistance(float4 box, float2 p) => math.length(math.max(math.max(box.xy - p, p - box.zw), 0f));

        /// <summary>
        /// Some frames after <see cref="Build"/>, again before the game's ModificationSystem: the stalls, owned by the lot.
        /// <para>
        /// In the editor the game makes an object's lanes only when the object has an owner (Game.Net.LaneSystem:
        /// "m_EditorMode &amp;&amp; !chunk.Has(Owner)" skips it), and a parking lane looks for its driving lane among the
        /// lanes, sub-nets and sub-areas of its topmost owner (Game.Net.LaneConnectionSystem.FindParkingConnection).
        /// So, the arrangement the Parking Lot Tool mod uses (161156, GPL-3.0, read for the technique only): the
        /// pavement area is the lot and gets SubNet and SubObject buffers; a carrier entity (PrefabRef, SubObject,
        /// SubNet, owned by the lot) owns every stall, so the area's own sub-object upkeep never sees them; each
        /// stall is also attached to the carrier; and the built roads beside the stalls (the mapped aisles) become
        /// the lot's sub-nets.
        /// </para>
        /// </summary>
        public bool PlaceStalls(int batchSize, out string note)
        {
            ParkingLotLayout layout = _layout ?? throw new InvalidOperationException("no lot was laid out");
            note = string.Empty;
            if (_lot == Entity.Null && !FindPavement())
            {
                note = "Parking lot trial: the game made no pavement of the outline, so no stalls were placed";
                return true;
            }

            var clock = System.Diagnostics.Stopwatch.StartNew();
            TerrainHeightData heights = _world.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData(true);
            EntityArchetype archetype = _manager.GetComponentData<ObjectData>(_stall).m_Archetype;
            // Each road's box (its control points bound the curve), so most roads are passed over without measuring.
            if (_roadBoxes == null)
            {
                _roadBoxes = new float4[_roads.Count];
                for (int i = 0; i < _roads.Count; i++)
                {
                    Bezier4x3 c = _roads[i].Curve;
                    _roadBoxes[i] = new float4(math.min(math.min(c.a.xz, c.b.xz), math.min(c.c.xz, c.d.xz)), math.max(math.max(c.a.xz, c.b.xz), math.max(c.c.xz, c.d.xz)));
                }
            }
            float corner = math.length(new float2(_depth / 2f, _width / 2f));
            var aisles = new HashSet<Entity>();
            int end = Math.Min(StallCount, _nextStall + batchSize);
            for (; _nextStall < end; _nextStall++)
            {
                ParkingStall stall = layout.Stalls[_nextStall];
                float x = (float)stall.Centre.X, z = (float)stall.Centre.Z;
                var position = new float3(x, TerrainUtils.SampleHeight(ref heights, new float3(x, 0f, z)), z);
                // A stall that another road, a path or a track runs through is left off.
                float2 along = new float2((float)stall.HeadingX, (float)stall.HeadingZ), side = new float2(along.y, -along.x);
                bool crossed = false;
                for (int r = 0; r < _roads.Count && !crossed; r++)
                {
                    (Entity Edge, Bezier4x3 Curve, float Width, bool Road) net = _roads[r];
                    if (BoxDistance(_roadBoxes[r], position.xz) >= corner + net.Width / 2f) continue;
                    for (int a = -1; a <= 1 && !crossed; a++)
                        for (int b = -1; b <= 1 && !crossed; b += 2)
                            crossed = MathUtils.Distance(net.Curve.xz, position.xz + along * (a * (_depth / 2f - RoadClearance)) + side * (b * (_width / 2f - 0.1f)), out _) < net.Width / 2f;
                    if (crossed) { Crossed++; if (net.Road) CrossedRoad++; break; }
                }
                if (crossed) continue;
                quaternion rotation = quaternion.LookRotationSafe(new float3((float)stall.HeadingX, 0f, (float)stall.HeadingZ), math.up()); // looking away from its aisle, the marking's open end is at the aisle (the owner, in the large Davis lots, 2026-12-05: turned the other way, back-to-back rows open onto each other)
                Entity entity = _manager.CreateEntity(archetype);
                _manager.SetComponentData(entity, new Transform(position, rotation));
                _manager.SetComponentData(entity, new PrefabRef { m_Prefab = _stall });
                if (_manager.HasComponent<PseudoRandomSeed>(entity))
                    _manager.SetComponentData(entity, new PseudoRandomSeed((ushort)(_stalls.Count * 7919)));
                if (_manager.HasComponent<Owner>(entity)) _manager.SetComponentData(entity, new Owner(_carrier));
                else _manager.AddComponentData(entity, new Owner(_carrier));
                if (_manager.HasComponent<Attached>(entity)) _manager.SetComponentData(entity, new Attached(_carrier, Entity.Null, 0f));
                else _manager.AddComponentData(entity, new Attached(_carrier, Entity.Null, 0f));

                Entity beside = Entity.Null;
                float best = (float)stall.Reach + 1.5f;
                for (int r = 0; r < _roads.Count; r++)
                {
                    (Entity Edge, Bezier4x3 Curve, float Width, bool Road) road = _roads[r];
                    if (!road.Road || BoxDistance(_roadBoxes[r], position.xz) >= best) continue;
                    float d = MathUtils.Distance(road.Curve.xz, position.xz, out _);
                    if (d < best) { best = d; beside = road.Edge; }
                }
                if (beside != Entity.Null) aisles.Add(beside);
                _stalls.Add((entity, position, beside != Entity.Null, beside));
            }

            // Link the aisle roads before the game processes the stalls created in this frame.
            foreach (Entity edge in aisles)
            {
                if (!_aislesWithStalls.Add(edge) || !_manager.Exists(edge) || _manager.HasComponent<Owner>(edge)) continue;
                _manager.AddComponentData(edge, new Owner(_lot));
                _manager.GetBuffer<Game.Net.SubNet>(_lot).Add(new Game.Net.SubNet(edge));
                _ownedAisles++;
            }
            double spent = clock.Elapsed.TotalMilliseconds;
            PlaceMilliseconds += spent;
            PlaceCalls++;
            LongestPlaceMilliseconds = Math.Max(LongestPlaceMilliseconds, spent);
            if (_nextStall < StallCount) return false;
            note = "Parking lot trial, stalls: " + Crossed + " left off because a road, path or track runs through them; "
                + _stalls.Count + " markings placed, " + _stalls.Count(s => s.Attached) + " with a built road beside them; "
                + _ownedAisles + " of " + _aislesWithStalls.Count + " road pieces beside stalls made the lot's own";
            return true;
        }

        private bool FindPavement()
        {
            if (_definition != Entity.Null && _manager.Exists(_definition)) _manager.DestroyEntity(_definition);
            _definition = Entity.Null;
            EntityQuery areas = _manager.CreateEntityQuery(ComponentType.ReadOnly<Area>(), ComponentType.ReadOnly<Game.Areas.Surface>(),
                ComponentType.ReadOnly<Game.Areas.Node>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            try
            {
                using (NativeArray<Entity> all = areas.ToEntityArray(Allocator.Temp))
                    foreach (Entity area in all)
                    {
                        if (_manager.GetComponentData<PrefabRef>(area).m_Prefab != _surface) continue;
                        DynamicBuffer<Game.Areas.Node> nodes = _manager.GetBuffer<Game.Areas.Node>(area, true);
                        for (int i = 0; i < nodes.Length; i++)
                            if (math.distance(nodes[i].m_Position.xz, _corner) < 0.05f) { _lot = area; break; }
                        if (_lot != Entity.Null) break;
                    }
            }
            finally { areas.Dispose(); }
            if (_lot == Entity.Null) return false;

            if (!_manager.HasBuffer<Game.Net.SubNet>(_lot)) _manager.AddBuffer<Game.Net.SubNet>(_lot);
            if (!_manager.HasBuffer<Game.Objects.SubObject>(_lot)) _manager.AddBuffer<Game.Objects.SubObject>(_lot);
            _carrier = _manager.CreateEntity(ComponentType.ReadWrite<PrefabRef>(), ComponentType.ReadWrite<Game.Objects.SubObject>(),
                ComponentType.ReadWrite<Game.Net.SubNet>(), ComponentType.ReadWrite<Owner>());
            _manager.SetComponentData(_carrier, new PrefabRef { m_Prefab = _surface });
            _manager.SetComponentData(_carrier, new Owner(_lot));
            return true;
        }

        private Entity _definition;

        /// <summary>
        /// Some frames after <see cref="Build"/>: whether the pavement exists, whether the markings stayed where they were
        /// put, and how many of their parking lanes the game linked to a driving lane.
        /// </summary>
        public string Check()
        {
            int areasNow;
            EntityQuery areas = _manager.CreateEntityQuery(ComponentType.ReadOnly<Area>(), ComponentType.ReadOnly<Game.Areas.Surface>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            try { areasNow = areas.CalculateEntityCount(); }
            finally { areas.Dispose(); }

            int alive = 0, moved = 0, lanes = 0, parking = 0, linked = 0, walk = 0, walkAll = 0, linkedLoose = 0, parkingLoose = 0;
            foreach ((Entity Stall, float3 At, bool Attached, Entity Beside) stall in _stalls)
            {
                if (!_manager.Exists(stall.Stall) || _manager.HasComponent<Deleted>(stall.Stall)) continue;
                alive++;
                if (math.distance(_manager.GetComponentData<Transform>(stall.Stall).m_Position, stall.At) > 0.1f) moved++;
                if (!_manager.HasBuffer<Game.Net.SubLane>(stall.Stall)) continue;
                foreach (Game.Net.SubLane lane in _manager.GetBuffer<Game.Net.SubLane>(stall.Stall, true))
                {
                    lanes++;
                    if (!_manager.HasComponent<Game.Net.ParkingLane>(lane.m_SubLane)) continue;
                    bool hasRoad = _manager.HasComponent<LaneConnection>(lane.m_SubLane) && _manager.GetComponentData<LaneConnection>(lane.m_SubLane).m_StartLane != Entity.Null;
                    bool hasWalk = _manager.HasComponent<LaneConnection>(lane.m_SubLane) && _manager.GetComponentData<LaneConnection>(lane.m_SubLane).m_EndLane != Entity.Null;
                    if (hasWalk) walkAll++;
                    else if (!stall.Attached) NoWalkBeside["no road"] = NoWalkBeside.TryGetValue("no road", out int none) ? none + 1 : 1;
                    if (stall.Attached)
                    {
                        parking++;
                        if (hasRoad) linked++;
                        if (hasWalk) walk++;
                        else if (_manager.Exists(stall.Beside))
                        {
                            // Which kind of road has no walking lane for the stall: named for the report.
                            string kind = _world.GetOrCreateSystemManaged<PrefabSystem>().TryGetPrefab(_manager.GetComponentData<PrefabRef>(stall.Beside).m_Prefab, out PrefabBase road) ? road.name : "?";
                            NoWalkBeside[kind] = NoWalkBeside.TryGetValue(kind, out int n) ? n + 1 : 1;
                        }
                    }
                    else
                    {
                        parkingLoose++;
                        if (hasRoad) linkedLoose++;
                    }
                }
            }
            Placed = _stalls.Count; Alive = alive; Moved = moved; Parking = parking + parkingLoose; Linked = linked + linkedLoose; Walking = walkAll; Loose = parkingLoose;
            return "Parking lot trial, read back: surface areas on the map " + _areasBefore + " before, " + areasNow + " now; "
                + alive + " of " + _stalls.Count + " markings exist, " + moved + " were moved by the game; " + lanes + " lanes under them; markings with a road beside them: "
                + linked + " of " + parking + " parking lanes linked to a driving lane, " + walk + " to a walking lane; markings without one: "
                + linkedLoose + " of " + parkingLoose + " linked; the lot " + (_lot != Entity.Null && _manager.Exists(_lot) ? "has " + _manager.GetBuffer<Game.Net.SubNet>(_lot, true).Length + " sub-nets and " + _manager.GetBuffer<Game.Objects.SubObject>(_lot, true).Length + " sub-objects" : "is gone")
                + ", the carrier " + (_carrier != Entity.Null && _manager.Exists(_carrier) ? "has " + _manager.GetBuffer<Game.Objects.SubObject>(_carrier, true).Length + " sub-objects" : "is gone");
        }

        /// <summary>The first enabled prefab with one of the names that has the component.</summary>
        private Entity FindPrefab<T>(string[] names, out string found)
            where T : unmanaged, IComponentData
        {
            PrefabSystem prefabs = _world.GetOrCreateSystemManaged<PrefabSystem>();
            var byName = new Dictionary<string, Entity>(StringComparer.Ordinal);
            EntityQuery query = _manager.CreateEntityQuery(ComponentType.ReadOnly<T>(), ComponentType.ReadOnly<PrefabData>());
            try
            {
                using (NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp))
                    foreach (Entity entity in entities)
                        if (_manager.IsComponentEnabled<PrefabData>(entity) && prefabs.TryGetPrefab(entity, out PrefabBase prefab) && Array.IndexOf(names, prefab.name) >= 0)
                            byName[prefab.name] = entity;
            }
            finally { query.Dispose(); }
            foreach (string name in names)
                if (byName.TryGetValue(name, out Entity entity)) { found = name; return entity; }
            found = string.Empty;
            return Entity.Null;
        }

        private static string F(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);
    }
}
