using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;
using SubObject = Game.Objects.SubObject;

namespace WorldEngine.Mod.Bridge
{
    internal struct WorldEngineTransitStopDefinition : IComponentData { }

    /// <summary>Feeds the editor's object and edge-alignment definitions and verifies their attachment.</summary>
    public sealed partial class TransitStopSystem : ToolBaseSystem
    {
        private const int BatchSize = 12;
        private enum Stage { Idle, Matching, Emit, Preview, Verify }

        private ToolOutputBarrier _barrier = null!;
        private PrefabSystem _prefabs = null!;
        private ToolBaseSystem? _previousTool;
        private EntityQuery _edges, _prefabQuery, _definitions, _previews, _errors;
        private readonly HashSet<Entity> _existingEdges = new HashSet<Entity>();
        private readonly List<Surface> _surfaces = new List<Surface>();
        private readonly LinkedList<Item> _queued = new LinkedList<Item>();
        private readonly LinkedList<Item> _retry = new LinkedList<Item>();
        private readonly List<Item> _batch = new List<Item>();
        private readonly Dictionary<string, ReportEntry> _outcomes = new Dictionary<string, ReportEntry>(StringComparer.Ordinal);
        private Dictionary<TransitMode, Entity> _stopPrefabs = new Dictionary<TransitMode, Entity>();
        private Task<IReadOnlyList<TransitStopMatch>>? _matching;
        private Stage _stage;
        private int _frames;
        private bool _stop;
        private int _count;

        public override string toolID => "WorldEngine.TransitStops";
        public override PrefabBase GetPrefab() => null!;
        public override bool TrySetPrefab(PrefabBase prefab) => false;
        public bool IsBusy => _stage != Stage.Idle;
        public string? Failure { get; private set; }
        public IReadOnlyDictionary<string, ReportEntry> Outcomes => _outcomes;
        public string Progress => _matching != null ? "Matching transit stops to built streets and tracks"
            : "Transit stops: " + _outcomes.Count + " of " + _count + " checked";

        protected override void OnCreate()
        {
            base.OnCreate();
            _barrier = World.GetOrCreateSystemManaged<ToolOutputBarrier>();
            _prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            _edges = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>(), ComponentType.ReadOnly<EdgeGeometry>(), ComponentType.ReadOnly<Composition>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Owner>() }
            });
            _prefabQuery = GetEntityQuery(ComponentType.ReadOnly<PrefabData>(), ComponentType.ReadOnly<TransportStopData>(),
                ComponentType.ReadOnly<NetObjectData>(), ComponentType.ReadOnly<PlaceableObjectData>());
            _definitions = GetEntityQuery(ComponentType.ReadOnly<WorldEngineTransitStopDefinition>());
            _previews = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Routes.TransportStop>(), ComponentType.ReadOnly<Attached>(), ComponentType.ReadOnly<PrefabRef>(),
                    ComponentType.ReadOnly<Game.Objects.Transform>(), ComponentType.ReadOnly<Temp>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() }
            });
            _errors = GetEntityQuery(ComponentType.ReadOnly<Error>(), ComponentType.ReadOnly<Temp>());
        }

        public void RememberExistingEdges()
        {
            _existingEdges.Clear();
            using (NativeArray<Entity> edges = _edges.ToEntityArray(Allocator.Temp))
                foreach (Entity edge in edges) _existingEdges.Add(edge);
        }

        public void Begin(TransitStopsPlan plan, CancellationToken token)
        {
            _outcomes.Clear();
            Failure = null;
            _stop = false;
            _count = 0;
            _frames = 0;
            _stopPrefabs = ReadPrefabs();
            TransitMode modes = _stopPrefabs.Keys.Aggregate(TransitMode.None, (all, mode) => all | mode);
            var geometry = modes == TransitMode.None || plan.Count == 0 ? Array.Empty<TransitStopSurface>() : ReadSurfaces(modes);
            _matching = Task.Run(() => plan.Match(geometry, modes, token), token);
            _previousTool = m_ToolSystem.activeTool;
            m_ToolSystem.activeTool = this;
            _stage = Stage.Matching;
        }

        public void RequestStop() => _stop = true;

        public void KeepActiveTool()
        {
            if (IsBusy && m_ToolSystem.activeTool != this) m_ToolSystem.activeTool = this;
        }

        public void Abandon()
        {
            if (IsBusy)
            {
                ClearDefinitions();
                Finish();
            }
            _existingEdges.Clear();
        }

        protected override JobHandle OnUpdate(JobHandle inputDeps)
        {
            if (!IsBusy) return inputDeps;
            inputDeps.Complete();
            try
            {
                switch (_stage)
                {
                    case Stage.Matching: FinishMatching(); break;
                    case Stage.Emit: Emit(); break;
                    case Stage.Preview: Preview(); break;
                    case Stage.Verify: Verify(); break;
                }
            }
            catch (Exception ex)
            {
                Failure = ex is OperationCanceledException ? "the Import was cancelled before transit placement" : ex.Message;
                if (ex is not OperationCanceledException) Mod.Log.Error("WorldEngine transit stops failed: " + ex);
                Abandon();
            }
            return inputDeps;
        }

        private Dictionary<TransitMode, Entity> ReadPrefabs()
        {
            var available = new Dictionary<string, Entity>(StringComparer.Ordinal);
            using (NativeArray<Entity> entities = _prefabQuery.ToEntityArray(Allocator.Temp))
                foreach (Entity entity in entities)
                {
                    if (!_prefabs.TryGetPrefab(entity, out PrefabBase prefab) || prefab == null) continue;
                    TransportStopData stop = EntityManager.GetComponentData<TransportStopData>(entity);
                    if (!stop.m_PassengerTransport || stop.m_CargoTransport) continue;
                    bool bus = stop.m_TransportType == TransportType.Bus && (prefab.name == "EU_BusStop01" || prefab.name == "NA_BusStop01");
                    bool tram = stop.m_TransportType == TransportType.Tram && (prefab.name == "EU_TramStop01" || prefab.name == "NA_TramStop01");
                    if (bus || tram) available[prefab.name] = entity;
                }
            var result = new Dictionary<TransitMode, Entity>();
            Add(TransitMode.Bus, "EU_BusStop01", "NA_BusStop01");
            Add(TransitMode.Tram, "EU_TramStop01", "NA_TramStop01");
            return result;

            void Add(TransitMode mode, string first, string second)
            {
                if (available.TryGetValue(first, out Entity entity) || available.TryGetValue(second, out entity))
                    result.Add(mode, entity);
            }
        }

        private TransitStopSurface[] ReadSurfaces(TransitMode wanted)
        {
            var geometry = new List<TransitStopSurface>();
            using NativeArray<Entity> edges = _edges.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < edges.Length; i++)
            {
                Entity edge = edges[i];
                if (_existingEdges.Contains(edge)) continue;
                Entity composition = EntityManager.GetComponentData<Composition>(edge).m_Edge;
                if (!EntityManager.HasComponent<NetCompositionData>(composition)
                    || !EntityManager.HasBuffer<NetCompositionArea>(composition)
                    || !EntityManager.HasBuffer<NetCompositionLane>(composition)) continue;
                NetCompositionData data = EntityManager.GetComponentData<NetCompositionData>(composition);
                if (!(data.m_Width > 0) || (data.m_Flags.m_General & (CompositionFlags.General.Elevated | CompositionFlags.General.Tunnel)) != 0) continue;

                TransitMode modes = TransitMode.None;
                foreach (NetCompositionLane lane in EntityManager.GetBuffer<NetCompositionLane>(composition, true))
                {
                    if (EntityManager.HasComponent<Road>(edge) && EntityManager.HasComponent<CarLaneData>(lane.m_Lane)
                        && !EntityManager.HasComponent<ParkingLaneData>(lane.m_Lane)
                        && (EntityManager.GetComponentData<CarLaneData>(lane.m_Lane).m_RoadTypes & RoadTypes.Car) != 0) modes |= TransitMode.Bus;
                    if (EntityManager.HasComponent<TrackLaneData>(lane.m_Lane)
                        && (EntityManager.GetComponentData<TrackLaneData>(lane.m_Lane).m_TrackTypes & TrackTypes.Tram) != 0) modes |= TransitMode.Tram;
                }
                modes &= wanted;
                if (modes == TransitMode.None) continue;

                EdgeGeometry built = EntityManager.GetComponentData<EdgeGeometry>(edge);
                DynamicBuffer<NetCompositionArea> areas = EntityManager.GetBuffer<NetCompositionArea>(composition, true);
                for (int areaIndex = 0; areaIndex < areas.Length; areaIndex++)
                {
                    NetCompositionArea area = areas[areaIndex];
                    if ((area.m_Flags & NetAreaFlags.Buildable) == 0 || area.m_Width <= 0) continue;
                    // The vanilla snap chooses the composition's buildable strip. Median stops need a facing hint.
                    if ((area.m_Flags & NetAreaFlags.Median) != 0) continue;
                    float across = area.m_Position.x / data.m_Width + 0.5f;
                    SurfaceFor(built.m_Start);
                    SurfaceFor(built.m_End);

                    void SurfaceFor(Segment part)
                    {
                        if (part.middleLength <= 0.1f) return;
                        Bezier4x3 curve = MathUtils.Lerp(part.m_Left, part.m_Right, across);
                        int count = math.clamp((int)math.ceil(part.middleLength / 3f), 4, 128);
                        var points = new RoadPoint[count + 1];
                        for (int p = 0; p <= count; p++)
                        {
                            float3 position = MathUtils.Position(curve, p / (float)count);
                            points[p] = new RoadPoint(position.x, position.z);
                        }
                        geometry.Add(new TransitStopSurface(_surfaces.Count, i, areaIndex, modes, points));
                        _surfaces.Add(new Surface(edge, curve, area.m_Position.y, (area.m_Flags & NetAreaFlags.Invert) != 0));
                    }
                }
            }
            return geometry.ToArray();
        }

        private void FinishMatching()
        {
            if (!_matching!.IsCompleted) return;
            IReadOnlyList<TransitStopMatch> matches = _matching.GetAwaiter().GetResult();
            _matching = null;
            _count = matches.Count;
            foreach (TransitStopMatch match in matches)
            {
                if (!match.Matched) _outcomes.Add(match.Feature, match.OutcomeForPlacement(null));
                else
                {
                    Surface surface = _surfaces[match.SurfaceId];
                    _queued.AddLast(new Item(match, surface, _stopPrefabs[match.Mode]));
                }
            }
            _surfaces.Clear();
            _stage = Stage.Emit;
        }

        private void Emit()
        {
            applyMode = ApplyMode.None;
            if (_frames > 0) { _frames--; return; }
            if (_stop)
            {
                foreach (Item item in _queued.Concat(_retry))
                    Record(item, "the Import was cancelled before the stop was placed");
                Finish();
                return;
            }
            if (_retry.Count != 0) _batch.Add(TakeFirst(_retry));
            else
            {
                var edges = new HashSet<Entity>();
                for (int remaining = _queued.Count; remaining > 0 && _batch.Count < BatchSize; remaining--)
                {
                    Item next = TakeFirst(_queued);
                    if (edges.Add(next.Edge)) _batch.Add(next);
                    else _queued.AddLast(next);
                }
            }
            if (_batch.Count == 0) { Finish(); return; }
            for (int i = _batch.Count - 1; i >= 0; i--)
            {
                Item item = _batch[i];
                if (Live(item.Edge) && EntityManager.HasComponent<Edge>(item.Edge)) continue;
                Record(item, "the matched road or track was replaced before placement");
                _batch.RemoveAt(i);
            }
            if (_batch.Count == 0) return;
            EntityCommandBuffer commands = _barrier.CreateCommandBuffer();
            foreach (Item item in _batch) EmitStop(commands, item);
            _stage = Stage.Preview;
        }

        // The game toolchain references two definitions of Queue<T>.
        private static Item TakeFirst(LinkedList<Item> items)
        {
            Item first = items.First!.Value;
            items.RemoveFirst();
            return first;
        }

        // ObjectToolSystem's buildable-area snap and ObjectToolBaseSystem.UpdateAttachedParent's edge Align.
        private void EmitStop(EntityCommandBuffer commands, Item item)
        {
            var direction = math.normalizesafe(MathUtils.Tangent(item.Surface.Curve, (float)item.Match.CurvePosition).xz);
            quaternion rotation = ToolUtils.CalculateRotation(item.Surface.Invert ? MathUtils.Right(direction) : MathUtils.Left(direction));
            Entity stop = Definition(commands, new CreationDefinition
            {
                m_Prefab = item.Prefab, m_Attached = item.Edge, m_Flags = CreationFlags.Attach
            });
            commands.AddComponent(stop, new ObjectDefinition
            {
                m_Position = item.Position, m_LocalPosition = item.Position,
                m_Rotation = rotation, m_LocalRotation = rotation, m_Scale = new float3(1f),
                m_Intensity = 1f, m_Probability = 100, m_PrefabSubIndex = -1, m_ParentMesh = -1
            });
            Bezier4x3 curve = EntityManager.GetComponentData<Curve>(item.Edge).m_Bezier;
            Edge edge = EntityManager.GetComponentData<Edge>(item.Edge);
            Entity parent = Definition(commands, new CreationDefinition { m_Original = item.Edge, m_Flags = CreationFlags.Align });
            commands.AddComponent(parent, new NetCourse
            {
                m_Curve = curve, m_Length = MathUtils.Length(curve), m_FixedIndex = -1,
                m_StartPosition = new CoursePos { m_Entity = edge.m_Start, m_Position = curve.a, m_Rotation = NetUtils.GetNodeRotation(MathUtils.StartTangent(curve)), m_CourseDelta = 0f },
                m_EndPosition = new CoursePos { m_Entity = edge.m_End, m_Position = curve.d, m_Rotation = NetUtils.GetNodeRotation(MathUtils.EndTangent(curve)), m_CourseDelta = 1f }
            });
        }

        private static Entity Definition(EntityCommandBuffer commands, CreationDefinition data)
        {
            Entity entity = commands.CreateEntity();
            commands.AddComponent(entity, data);
            commands.AddComponent(entity, default(Updated));
            commands.AddComponent(entity, default(WorldEngineTransitStopDefinition));
            return entity;
        }

        private void Preview()
        {
            if (++_frames < 3) return;
            using NativeArray<Entity> previews = _previews.ToEntityArray(Allocator.Temp);
            bool refused = !_errors.IsEmptyIgnoreFilter;
            bool allAttached = _batch.All(item => previews.Any(stop => Matches(item, stop, preview: true)));
            if (!refused && !allAttached && _frames < 30) return;
            ClearDefinitions();
            if (!refused && allAttached)
            {
                applyMode = ApplyMode.Apply;
                _stage = Stage.Verify;
                _frames = 0;
                return;
            }
            if (_batch.Count == 1)
                Record(_batch[0], refused ? "the game refused the stop preview" : "the game did not preview the stop on the matched road or track");
            else
                foreach (Item item in _batch) _retry.AddLast(item);
            _batch.Clear();
            applyMode = ApplyMode.Clear;
            _stage = Stage.Emit;
            _frames = 2;
        }

        private void Verify()
        {
            applyMode = ApplyMode.None;
            if (++_frames < 5) return;
            foreach (Item item in _batch)
            {
                bool attached = false;
                if (Live(item.Edge) && EntityManager.HasBuffer<SubObject>(item.Edge))
                    foreach (SubObject child in EntityManager.GetBuffer<SubObject>(item.Edge, true))
                        if (Matches(item, child.m_SubObject, preview: false)) { attached = true; break; }
                Record(item, attached ? null : "the game did not keep the stop attached to the matched road or track");
            }
            _batch.Clear();
            _stage = Stage.Emit;
            _frames = 0;
        }

        private bool Matches(Item item, Entity stop, bool preview)
        {
            if (!Live(stop) || !EntityManager.HasComponent<Game.Routes.TransportStop>(stop)
                || !EntityManager.HasComponent<PrefabRef>(stop) || EntityManager.GetComponentData<PrefabRef>(stop).m_Prefab != item.Prefab
                || !EntityManager.HasComponent<Attached>(stop) || !EntityManager.HasComponent<Game.Objects.Transform>(stop)) return false;
            Entity parent = EntityManager.GetComponentData<Attached>(stop).m_Parent;
            if (preview && EntityManager.HasComponent<Temp>(parent)) parent = EntityManager.GetComponentData<Temp>(parent).m_Original;
            return parent == item.Edge
                && (preview || !EntityManager.HasComponent<Temp>(stop))
                && math.distancesq(EntityManager.GetComponentData<Game.Objects.Transform>(stop).m_Position.xz, item.Position.xz) <= 0.75f * 0.75f;
        }

        private bool Live(Entity entity) => EntityManager.Exists(entity) && !EntityManager.HasComponent<Deleted>(entity);

        private void Record(Item item, string? refusal)
        {
            _outcomes[item.Match.Feature] = item.Match.OutcomeForPlacement(refusal);
            if (refusal == null)
                Import.ImportLog.Write(FormattableString.Invariant($"transit stop applied: {item.Match.Feature} {item.Match.Mode} at ({item.Position.x:0.0}, {item.Position.z:0.0}) on edge {item.Edge.Index}"));
        }

        private void ClearDefinitions()
        {
            if (_definitions.IsEmptyIgnoreFilter) return;
            EntityCommandBuffer commands = _barrier.CreateCommandBuffer();
            using NativeArray<Entity> definitions = _definitions.ToEntityArray(Allocator.Temp);
            foreach (Entity definition in definitions) commands.DestroyEntity(definition);
        }

        private void Finish()
        {
            _matching = null;
            _queued.Clear();
            _retry.Clear();
            _batch.Clear();
            _surfaces.Clear();
            applyMode = ApplyMode.None;
            _stage = Stage.Idle;
            if (m_ToolSystem != null && m_ToolSystem.activeTool == this)
                m_ToolSystem.activeTool = _previousTool == null || _previousTool == this ? m_DefaultToolSystem : _previousTool;
            _previousTool = null;
        }

        private sealed class Surface
        {
            public Surface(Entity edge, Bezier4x3 curve, float height, bool invert)
            {
                Edge = edge; Curve = curve; Height = height; Invert = invert;
            }
            public Entity Edge { get; }
            public Bezier4x3 Curve { get; }
            public float Height { get; }
            public bool Invert { get; }
        }

        private sealed class Item
        {
            public Item(TransitStopMatch match, Surface surface, Entity prefab)
            {
                Match = match; Surface = surface; Prefab = prefab;
                Position = MathUtils.Position(surface.Curve, (float)match.CurvePosition) + new float3(0f, surface.Height, 0f);
            }
            public TransitStopMatch Match { get; }
            public Surface Surface { get; }
            public Entity Prefab { get; }
            public Entity Edge => Surface.Edge;
            public float3 Position { get; }
        }
    }
}
