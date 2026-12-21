using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Colossal.Mathematics;
using Game;
using Game.Common;
using Game.Net;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using WorldEngine.Core.Import;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// The way roads, paths and tracks are built since 2026-12-01 (roads=tool, paths=tool and rail=tool in experiments.txt go back to the road tool): builds the
    /// planned road pieces as permanent course definitions (CreationDefinition with
    /// CreationFlags.Permanent, NetCourse, Updated), which the game's own node and edge generation
    /// turn into roads in the Modification phase of the same frame. No tool, no preview, no
    /// validation: nothing is refused, and nothing tells a bad shape from a good one.
    /// <para>
    /// The question it answers: how long the roads take this way, how many edges come out, and how
    /// the built-roads re-check and a drive on the map compare with <see cref="RoadSubmissionSystem"/>.
    /// It keeps none of that system's records, so the Layers that need them (road names, traffic
    /// lights, paths joining roads, upgrades) must be switched off for a run.
    /// </para>
    /// <para>
    /// Technique as cs2-osm-importer documents it (the flag and components are the game's own,
    /// Game.dll 1.6.4f1); pieces meeting at an endpoint get one bit-identical position, which the
    /// game's node generation joins.
    /// </para>
    /// </summary>
    public sealed partial class PermanentRoadSystem : GameSystemBase
    {
        private readonly List<RoadSubmission> _queue = new List<RoadSubmission>();
        private readonly Dictionary<string, float3> _endpoints = new Dictionary<string, float3>(StringComparer.Ordinal);
        private readonly Dictionary<string, Entity> _prefabs = new Dictionary<string, Entity>(StringComparer.Ordinal);
        private readonly List<(int Frame, NativeArray<Entity> Definitions)> _live = new List<(int, NativeArray<Entity>)>();
        private EntityArchetype _archetype;
        private EntityQuery _edges;
        private EntityQuery _trainEdges;
        private Stopwatch _clock = new Stopwatch();
        private (Bezier4x3 Curve, float2 Elevation)[]? _curves;
        private int _cursor, _perFrame, _frame, _settle, _noPrefab, _edgesBefore, _emitted;
        private double _ownSeconds;
        private bool _busy;

        internal const string Fences = "fences and hedges";

        internal void StopFences()
        {
            if (_what == Fences) _cursor = _queue.Count;
        }

        public bool IsBusy => _busy;
        public string Progress { get; private set; } = string.Empty;
        public double Share => _queue.Count == 0 ? 1d : (double)_cursor / _queue.Count;
        /// <summary>One line on what was done, once the run is over.</summary>
        public string Result { get; private set; } = string.Empty;

        protected override void OnCreate()
        {
            base.OnCreate();
            _edges = GetEntityQuery(ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Road>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            _allEdges = GetEntityQuery(ComponentType.ReadOnly<Edge>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            _trainEdges = GetEntityQuery(ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<TrainTrack>(),
                ComponentType.ReadOnly<Curve>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
        }

        private string _what = "roads";
        private EntityQuery _allEdges;
        /// <summary>Positions handed over earlier in this Import, by place (to 1 cm): a path or track ending where a road ends gets that road's exact position.</summary>
        private readonly Dictionary<(long, long, long), float3> _places = new Dictionary<(long, long, long), float3>();

        // The other networks handed over in the same frame as the roads, by name: where each begins in the queue and how many pieces.
        // A path or track created in a later frame that joins a road's node got its geometry at height 0, and the game dug
        // the terrain 550 m down to it: 205 path pieces in Davis, the holes across the campus (2026-12-02). Created in one
        // frame with the roads, every node is new and the joins come out as they do between roads.
        private readonly Dictionary<string, (int First, int Count)> _along = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        private int _roadCount;

        /// <summary>True when the named network (rail, paths) was built together with this Import's roads; the note says so for the report.</summary>
        public bool BuiltAlong(string what, out string note)
        {
            note = string.Empty;
            if (!_along.TryGetValue(what, out (int First, int Count) part)) return false;
            note = "Built together with the roads, in the same step and frame: " + part.Count + " planned " + what + " pieces handed to the game without its road tool. "
                + "(Built after the roads, a piece joining a road's end came out at height 0 and the game dug the ground away under it.)";
            return true;
        }

        public void Begin(IReadOnlyList<RoadSubmission> pieces, int perFrame, string what = "roads", Func<RoadSubmission, RoadSubmission?>? narrower = null,
            IReadOnlyList<(string What, IReadOnlyList<RoadSubmission> Pieces)>? along = null)
        {
            if (_busy) throw new InvalidOperationException("Roads are already being built.");
            _what = what;
            _narrower = narrower;
            _queue.Clear(); _queue.AddRange(pieces);
            if (what == "roads") _along.Clear();
            _roadCount = pieces.Count;
            // (The experiments that reshape the road queue know nothing of other networks: with one of them on, the others are built after.)
            if (what == "roads" && along != null && SpreadCapMetres <= 0f && SnapMetres <= 0f && ForkLengthMetres <= 0f)
                foreach ((string name, IReadOnlyList<RoadSubmission> more) in along)
                {
                    if (more.Count == 0) continue;
                    _along[name] = (_queue.Count, more.Count);
                    _queue.AddRange(more);
                }
            if (what == "roads") _places.Clear();
            _endpoints.Clear(); _prefabs.Clear(); _curves = null;
            _cursor = 0; _frame = 0; _settle = 0; _noPrefab = 0; _emitted = 0; _ownSeconds = 0d;
            _perFrame = Math.Max(1, perFrame);
            _edgesBefore = _allEdges.CalculateEntityCount();
            _clock = Stopwatch.StartNew();
            Result = string.Empty;
            _busy = true;
            Import.ImportLog.Write("permanent " + _what + " start: " + _queue.Count + " pieces" + AlongText() + ", " + _perFrame + " a frame; network edges before " + _edgesBefore);
        }

        // The terrain as it was before this Import's first road, kept for the paths and tracks built after the roads.
        // Read again once roads exist, the game's heights are in the middle of being reshaped under them: paths built
        // from that reading ended metres under the ground and the game dug trenches down to them (Davis, 2026-12-02).
        private NativeArray<ushort> _before, _beforeDownscaled;
        private int3 _beforeResolution;
        private float3 _beforeScale, _beforeOffset;
        private bool _beforeBackdrop;

        /// <summary>Forgets the terrain kept from an earlier Import; called when an Import starts building.</summary>
        public void ForgetTerrain()
        {
            if (_before.IsCreated) _before.Dispose();
            if (_beforeDownscaled.IsCreated) _beforeDownscaled.Dispose();
            _before = default; _beforeDownscaled = default;
        }

        private void KeepTerrain(TerrainHeightData heights)
        {
            ForgetTerrain();
            _before = new NativeArray<ushort>(heights.heights, Allocator.Persistent);
            if (heights.downscaledHeights.IsCreated) _beforeDownscaled = new NativeArray<ushort>(heights.downscaledHeights, Allocator.Persistent);
            _beforeResolution = heights.resolution; _beforeScale = heights.scale; _beforeOffset = heights.offset; _beforeBackdrop = heights.hasBackdrop;
        }

        private bool KeptTerrain(out TerrainHeightData heights)
        {
            heights = _before.IsCreated ? new TerrainHeightData(_before, _beforeDownscaled, _beforeResolution, _beforeScale, _beforeOffset, _beforeBackdrop) : default;
            return _before.IsCreated;
        }

        private string AlongText() => _what != "roads" || _along.Count == 0 ? string.Empty
            : " (" + _roadCount + " roads" + string.Concat(_along.Select(a => ", " + a.Value.Count + " " + a.Key)) + ")";

        // The key of an end in _endpoints: each network numbers its own ends.
        private string _network = string.Empty;

        public void Abandon()
        {
            foreach (var batch in _live) Release(batch.Definitions);
            _live.Clear();
            _busy = false;
        }

        protected override void OnDestroy()
        {
            foreach (var batch in _live) if (batch.Definitions.IsCreated) batch.Definitions.Dispose();
            _live.Clear();
            ForgetTerrain();
            base.OnDestroy();
        }

        protected override void OnUpdate()
        {
            try { Step(); }
            catch (Exception ex) when (_what == Fences)
            {
                Abandon();
                Result = "Fence and hedge placement ended early: " + ex.Message;
                Import.ImportLog.Write(Result);
            }
        }

        private void Step()
        {
            if (!_busy && _diagnose > 0 && --_diagnose == 0) Diagnose();
            if (!_busy && _groundCheck > 0 && --_groundCheck == 0) GroundCheck();
            if (!_busy) return;
            long began = Stopwatch.GetTimestamp();
            _frame++;
            // The game has turned a frame's definitions into roads by the next frame; they are ours to remove.
            while (_live.Count > 0 && _live[0].Frame < _frame) { Release(_live[0].Definitions); _live.RemoveAt(0); }
            if (_curves == null)
            {
                // Every height is read now, before the first road exists. Read frame by frame, a few pieces came out
                // at height 0 (530 m under Davis) while the game was reshaping the ground under the roads just built,
                // and the game dug the terrain down to them (first run, 2026-12-01).
                TerrainHeightData heights = World.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData(true);
                if (!heights.isCreated) throw new InvalidOperationException("the terrain heights are not available");
                if (_what == "roads") KeepTerrain(heights);
                else if (_what != Fences && KeptTerrain(out TerrainHeightData before))
                {
                    CompareTerrain(ref before, ref heights);
                    heights = before;
                }
                _shift.Clear();
                _alias.Clear();
                if (_what == "roads") MovedPlaces.Clear();
                if (_what == "roads" && SpreadCapMetres > 0f) Spread();
                if (_what == "roads" && SnapMetres > 0f) SnapDeadEnds();
                _curves = new (Bezier4x3 Curve, float2 Elevation)[_queue.Count];
                for (int i = 0; i < _queue.Count; i++)
                {
                    _network = string.Empty;
                    if (i >= _roadCount) foreach (var a in _along) if (i >= a.Value.First && i < a.Value.First + a.Value.Count) _network = a.Key + "|";
                    _curves[i] = Shape(_queue[i], ref heights);
                }
                _network = string.Empty;
                _dead.Clear();
                if (_what == "roads" && ForkLengthMetres > 0f) LengthenForks(ref heights);
            }
            if (_cursor < _queue.Count)
            {
                if (!_archetype.Valid)
                    _archetype = EntityManager.CreateArchetype(ComponentType.ReadWrite<CreationDefinition>(), ComponentType.ReadWrite<NetCourse>(), ComponentType.ReadWrite<Updated>());
                int count = Math.Min(_perFrame, _queue.Count - _cursor);
                var usable = new List<(int Index, Entity Prefab)>(count);
                for (int i = 0; i < count; i++)
                {
                    if (_dead.Contains(_cursor + i)) continue;
                    Entity prefab = Prefab(_queue[_cursor + i].PrefabId);
                    if (prefab == Entity.Null) _noPrefab++; else usable.Add((_cursor + i, prefab));
                }
                _cursor += count;
                if (usable.Count > 0)
                {
                    NativeArray<Entity> created = EntityManager.CreateEntity(_archetype, usable.Count, Allocator.Persistent);
                    _live.Add((_frame, created));
                    for (int i = 0; i < usable.Count; i++) Write(created[i], _queue[usable[i].Index], usable[i].Prefab, _curves[usable[i].Index].Curve, _curves[usable[i].Index].Elevation);
                    _emitted += usable.Count;
                }
                Progress = "Building " + _what + " (permanent definitions): " + _cursor.ToString(CultureInfo.InvariantCulture) + " of " + _queue.Count.ToString(CultureInfo.InvariantCulture);
            }
            else if (_live.Count == 0 && ++_settle >= 8)
            {
                int edges = _allEdges.CalculateEntityCount();
                Result = _what == Fences
                    ? "Handed " + _emitted + " of " + _queue.Count + " planned fence and hedge pieces to the game"
                        + (_noPrefab > 0 ? " (" + _noPrefab + " missing a drawable prefab)." : ".")
                    : "Built in one step, without the game's road tool: " + _emitted + " of " + _queue.Count + " planned " + _what + " pieces" + AlongText() + " handed to the game"
                    + (_noPrefab > 0 ? " (" + _noPrefab + " left out: the game has no such type)" : string.Empty) + "; the game made " + (edges - _edgesBefore) + " edges of them in "
                    + _clock.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s (" + _frame + " frames, " + _ownSeconds.ToString("0.00", CultureInfo.InvariantCulture)
                    + " s own code). No piece is previewed or checked by the game this way; the re-check of built roads says how many it would refuse in a city.";
                Import.ImportLog.Write(Result);
                _diagnose = _what == "roads" ? 40 : 0;
                _groundCheck = _what == Fences ? 0 : 40;
                _busy = false;
            }
            _ownSeconds += (Stopwatch.GetTimestamp() - began) / (double)Stopwatch.Frequency;
        }

        private int _diagnose, _groundCheck;

        /// <summary>
        /// Before paths or tracks are shaped: how far the game's heights, read now that roads exist, are from the
        /// terrain kept from before the roads, at the ends of the pieces about to be built. One log line.
        /// </summary>
        private void CompareTerrain(ref TerrainHeightData before, ref TerrainHeightData now)
        {
            try
            {
                int ends = 0, off = 0; float worst = 0f; RoadPoint where = default;
                foreach (RoadSubmission s in _queue)
                    foreach (RoadPoint p in new[] { s.Start, s.End })
                    {
                        var at = new float3((float)p.X, 0f, (float)p.Z);
                        float difference = TerrainUtils.SampleHeight(ref now, at) - TerrainUtils.SampleHeight(ref before, at);
                        ends++;
                        if (math.abs(difference) > 1f) off++;
                        if (math.abs(difference) > math.abs(worst)) { worst = difference; where = p; }
                    }
                Import.ImportLog.Write("permanent " + _what + " terrain: built on the terrain kept from before the roads; read now, the game's heights differ by more than 1 m at " + off + " of " + ends
                    + " piece ends (largest " + worst.ToString("0.0", CultureInfo.InvariantCulture) + " m at (" + where.X.ToString("0", CultureInfo.InvariantCulture) + ", " + where.Z.ToString("0", CultureInfo.InvariantCulture) + "))");
            }
            catch (Exception ex) { Import.ImportLog.Write("permanent " + _what + " terrain comparison failed: " + ex.Message); }
        }

        /// <summary>
        /// Some frames after a network is built: the ground-level pieces under which the terrain now lies more than
        /// 3 m from where it was before the roads (a hole dug under a piece, or a mound). Counts and the worst examples.
        /// </summary>
        private void GroundCheck()
        {
            try
            {
                if (_curves == null || !KeptTerrain(out TerrainHeightData before)) return;
                TerrainHeightData now = World.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData(true);
                if (!now.isCreated) return;
                int ground = 0, holes = 0;
                var worst = new List<(float Change, string Text)>();
                for (int i = 0; i < _queue.Count && i < _curves.Length; i++)
                {
                    RoadSubmission s = _queue[i];
                    if (s.Level != 0 || _dead.Contains(i)) continue;
                    ground++;
                    float change = 0f; float3 where = default;
                    foreach (float t in new[] { 0f, 0.25f, 0.5f, 0.75f, 1f })
                    {
                        float3 p = MathUtils.Position(_curves[i].Curve, t);
                        float difference = TerrainUtils.SampleHeight(ref now, p) - TerrainUtils.SampleHeight(ref before, p);
                        if (math.abs(difference) > math.abs(change)) { change = difference; where = p; }
                    }
                    if (math.abs(change) <= 3f) continue;
                    holes++;
                    worst.Add((change, change.ToString("0.0", CultureInfo.InvariantCulture) + " m at (" + where.x.ToString("0", CultureInfo.InvariantCulture) + ", " + where.z.ToString("0", CultureInfo.InvariantCulture)
                        + ") under " + s.Feature + " [" + s.PrefabId + "], handed over at height " + _curves[i].Curve.a.y.ToString("0.0", CultureInfo.InvariantCulture) + " to " + _curves[i].Curve.d.y.ToString("0.0", CultureInfo.InvariantCulture)));
                }
                Import.ImportLog.Write("permanent " + _what + " ground check: the terrain moved more than 3 m under " + holes + " of " + ground + " ground-level pieces");
                foreach (var w in worst.OrderByDescending(w => math.abs(w.Change)).Take(20)) Import.ImportLog.Write("permanent " + _what + " ground check example: " + w.Text);
            }
            catch (Exception ex) { Import.ImportLog.Write("permanent " + _what + " ground check failed: " + ex.Message); }
        }

        /// <summary>
        /// Diagnostic, some frames after the roads are built (the game has shaped the terrain by then): the edges
        /// under which the terrain now lies far below the road, and the edges whose own geometry is far off.
        /// </summary>
        private void Diagnose()
        {
            try
            {
                TerrainHeightData heights = World.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData(true);
                var prefabs = World.GetOrCreateSystemManaged<Game.Prefabs.PrefabSystem>();
                using NativeArray<Entity> built = _edges.ToEntityArray(Allocator.Temp);
                int pits = 0, odd = 0, shortEdges = 0;
                foreach (Entity e in built)
                {
                    Bezier4x3 c = EntityManager.GetComponentData<Curve>(e).m_Bezier;
                    float length = MathUtils.Length(c);
                    if (length < 4f) shortEdges++;
                    float3 mid = MathUtils.Position(c, 0.5f);
                    float deepest = 0f; float3 where = mid;
                    foreach (float t in new[] { 0f, 0.25f, 0.5f, 0.75f, 1f })
                    {
                        float3 p = MathUtils.Position(c, t);
                        float under = p.y - TerrainUtils.SampleHeight(ref heights, p);
                        if (under > deepest) { deepest = under; where = p; }
                    }
                    bool hasGeometry = EntityManager.HasComponent<EdgeGeometry>(e);
                    Bounds3 bounds = hasGeometry ? EntityManager.GetComponentData<EdgeGeometry>(e).m_Bounds : default;
                    bool oddGeometry = hasGeometry && (math.any(math.isnan(bounds.min)) || math.any(math.isnan(bounds.max)) || bounds.min.y < math.min(c.a.y, c.d.y) - 30f || bounds.max.y > math.max(c.a.y, c.d.y) + 30f);
                    bool raised = EntityManager.HasComponent<Elevation>(e) && math.any(EntityManager.GetComponentData<Elevation>(e).m_Elevation != 0f);
                    if ((deepest > 30f && !raised && pits++ < 25) || (oddGeometry && odd++ < 25))
                    {
                        Entity prefab = EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(e).m_Prefab;
                        Edge edge = EntityManager.GetComponentData<Edge>(e);
                        int Arms(Entity node) => EntityManager.HasBuffer<ConnectedEdge>(node) ? EntityManager.GetBuffer<ConnectedEdge>(node, true).Length : -1;
                        Import.ImportLog.Write("permanent roads diag edge: " + (oddGeometry ? "ODD GEOMETRY " : "") + "terrain " + deepest.ToString("0.0") + " m under it at (" + where.x.ToString("0") + ", " + where.z.ToString("0")
                            + "); length " + length.ToString("0.00") + " m; " + prefabs.GetPrefabName(prefab) + "; a " + c.a + " d " + c.d + "; arms " + Arms(edge.m_Start) + "/" + Arms(edge.m_End)
                            + "; bounds y " + (hasGeometry ? bounds.min.y.ToString("0.0") + ".." + bounds.max.y.ToString("0.0") : "none")
                            + "; composition " + (EntityManager.HasComponent<Composition>(e) ? "yes" : "no"));
                    }
                }
                JoinDiagnostic(built);
                if (_along.ContainsKey("rail")) TrainDiagnostic();
                Import.ImportLog.Write("permanent roads diag: " + built.Length + " edges; terrain more than 30 m under " + pits + " ground edges; odd geometry " + odd + "; shorter than 4 m " + shortEdges);
            }
            catch (Exception ex) { Import.ImportLog.Write("permanent roads diagnostic failed: " + ex); }
        }

        /// <summary>
        /// Diagnostic of joins (2026-12-02): for every planned endpoint where two or more pieces meet, whether the
        /// game made one node there carrying that many road edges; and every built dead end that lies on another
        /// road's surface without a junction. Writes counts by the road classes involved and the worst examples.
        /// </summary>
        private void JoinDiagnostic(NativeArray<Entity> built)
        {
            // Planned arms at each endpoint.
            var arms = new Dictionary<string, List<RoadSubmission>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in _queue.Take(_roadCount))
            {
                foreach (string id in new[] { s.StartEndpoint, s.EndEndpoint })
                {
                    if (!arms.TryGetValue(id, out var list)) arms.Add(id, list = new List<RoadSubmission>());
                    list.Add(s);
                }
            }
            // Built nodes by place (1 m cells), with their road edge counts.
            var nodes = new Dictionary<(int, int), List<(float3 At, int Edges)>>();
            var seen = new HashSet<Entity>();
            var cells = new Dictionary<(int, int), List<int>>();
            var curves = new List<(Bezier4x3 Curve, Entity Start, Entity End, float Width, Entity Edge)>(built.Length);
            foreach (Entity e in built)
            {
                Edge edge = EntityManager.GetComponentData<Edge>(e);
                Bezier4x3 c = EntityManager.GetComponentData<Curve>(e).m_Bezier;
                Entity prefab = EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(e).m_Prefab;
                float width = EntityManager.HasComponent<Game.Prefabs.NetGeometryData>(prefab) ? EntityManager.GetComponentData<Game.Prefabs.NetGeometryData>(prefab).m_DefaultWidth : 8f;
                int index = curves.Count;
                curves.Add((c, edge.m_Start, edge.m_End, width, e));
                float2 min = math.min(math.min(c.a.xz, c.b.xz), math.min(c.c.xz, c.d.xz)) - width, max = math.max(math.max(c.a.xz, c.b.xz), math.max(c.c.xz, c.d.xz)) + width;
                for (int x = (int)math.floor(min.x / 32f); x <= (int)math.floor(max.x / 32f); x++)
                    for (int z = (int)math.floor(min.y / 32f); z <= (int)math.floor(max.y / 32f); z++)
                    {
                        if (!cells.TryGetValue((x, z), out var list)) cells.Add((x, z), list = new List<int>());
                        list.Add(index);
                    }
                foreach (Entity n in new[] { edge.m_Start, edge.m_End })
                {
                    if (!seen.Add(n)) continue;
                    float3 at = EntityManager.GetComponentData<Game.Net.Node>(n).m_Position;
                    int count = 0;
                    foreach (ConnectedEdge ce in EntityManager.GetBuffer<ConnectedEdge>(n, true))
                        if (EntityManager.HasComponent<Road>(ce.m_Edge) && !EntityManager.HasComponent<Deleted>(ce.m_Edge)) count++;
                    var key = ((int)math.floor(at.x), (int)math.floor(at.z));
                    if (!nodes.TryGetValue(key, out var here)) nodes.Add(key, here = new List<(float3, int)>());
                    here.Add((at, count));
                }
            }
            int joins = 0, ok = 0, noNode = 0, fewer = 0, more = 0;
            var examples = new List<string>();
            var byClass = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var j in arms)
            {
                if (j.Value.Count < 2 || !_endpoints.TryGetValue(j.Key, out float3 at)) continue;
                joins++;
                int best = -1;
                for (int dx = -1; dx <= 1; dx++)
                    for (int dz = -1; dz <= 1; dz++)
                        if (nodes.TryGetValue(((int)math.floor(at.x) + dx, (int)math.floor(at.z) + dz), out var here))
                            foreach (var n in here)
                                if (math.distance(n.At.xz, at.xz) < 0.3f && math.abs(n.At.y - at.y) < 3f) best = math.max(best, n.Edges);
                if (best == j.Value.Count) { ok++; continue; }
                string kind = best < 0 ? "no node" : best < j.Value.Count ? "fewer edges" : "more edges";
                if (best < 0) noNode++; else if (best < j.Value.Count) fewer++; else more++;
                string classes = string.Join("+", j.Value.Select(s => ClassOf(s.Feature)).OrderBy(c => c, StringComparer.Ordinal));
                string group = kind + " " + classes;
                byClass[group] = byClass.TryGetValue(group, out int n0) ? n0 + 1 : 1;
                if (examples.Count < 20 && best < j.Value.Count)
                    examples.Add(kind + " (" + best + " of " + j.Value.Count + ") at (" + at.x.ToString("0") + ", " + at.z.ToString("0") + "): " + string.Join(" | ", j.Value.Select(s => s.PieceId + " L" + s.Level)));
            }
            Import.ImportLog.Write("permanent roads joins: " + joins + " planned joins; " + ok + " one node with every arm; " + noNode + " with no node there; " + fewer + " with fewer road edges than arms; " + more + " with more");
            foreach (var g in byClass.OrderByDescending(g => g.Value).Take(14)) Import.ImportLog.Write("permanent roads joins by class: " + g.Value + " " + g.Key);
            foreach (string example in examples) Import.ImportLog.Write("permanent roads join example: " + example);

            // Built dead ends on another road's surface.
            int ends = 0, onRoad = 0;
            var endExamples = new List<string>();
            var prefabs = World.GetOrCreateSystemManaged<Game.Prefabs.PrefabSystem>();
            for (int i = 0; i < curves.Count; i++)
            {
                foreach ((Entity node, float3 at) in new[] { (curves[i].Start, curves[i].Curve.a), (curves[i].End, curves[i].Curve.d) })
                {
                    int degree = 0;
                    foreach (ConnectedEdge ce in EntityManager.GetBuffer<ConnectedEdge>(node, true))
                        if (!EntityManager.HasComponent<Deleted>(ce.m_Edge)) degree++;
                    if (degree != 1) continue;
                    ends++;
                    if (!cells.TryGetValue(((int)math.floor(at.x / 32f), (int)math.floor(at.z / 32f)), out var near)) continue;
                    foreach (int k in near)
                    {
                        if (k == i) continue;
                        float distance = MathUtils.Distance(curves[k].Curve.xz, at.xz, out float t);
                        if (distance > curves[k].Width / 2f || math.abs(MathUtils.Position(curves[k].Curve, t).y - at.y) > 4f) continue;
                        onRoad++;
                        if (endExamples.Count < 15)
                            endExamples.Add("(" + at.x.ToString("0") + ", " + at.z.ToString("0") + "): end of " + prefabs.GetPrefabName(EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(curves[i].Edge).m_Prefab)
                                + " lies " + distance.ToString("0.0") + " m from the centre of " + prefabs.GetPrefabName(EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(curves[k].Edge).m_Prefab) + " at t " + t.ToString("0.00"));
                        break;
                    }
                }
            }
            try
            {
                // The built roads as a table, for working out offline what each refused road overlaps.
                var text = new System.Text.StringBuilder("prefab\twidth\tstart\tend\tselev\teelev\tax\tay\taz\tbx\tbz\tcx\tcz\tdx\tdy\tdz\n");
                var inv = CultureInfo.InvariantCulture;
                foreach (var c in curves)
                {
                    float2 elevation = EntityManager.HasComponent<Elevation>(c.Edge) ? EntityManager.GetComponentData<Elevation>(c.Edge).m_Elevation : default;
                    text.Append(prefabs.GetPrefabName(EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(c.Edge).m_Prefab)).Append('\t').Append(c.Width.ToString("0.#", inv)).Append('\t')
                        .Append(c.Start.Index).Append('\t').Append(c.End.Index).Append('\t').Append(elevation.x.ToString("0.#", inv)).Append('\t').Append(elevation.y.ToString("0.#", inv));
                    foreach (float v in new[] { c.Curve.a.x, c.Curve.a.y, c.Curve.a.z, c.Curve.b.x, c.Curve.b.z, c.Curve.c.x, c.Curve.c.z, c.Curve.d.x, c.Curve.d.y, c.Curve.d.z }) text.Append('\t').Append(v.ToString("0.##", inv));
                    text.Append('\n');
                }
                System.IO.File.WriteAllText(System.IO.Path.Combine(UnityEngine.Application.persistentDataPath, "WorldEngine", "built-roads.tsv"), text.ToString());
            }
            catch (Exception ex) { Import.ImportLog.Write("built roads table failed: " + ex.Message); }
            Import.ImportLog.Write("permanent roads dead ends: " + ends + " built ends with one edge; " + onRoad + " of them lie on another road's surface without a junction");
            foreach (string example in endExamples) Import.ImportLog.Write("permanent roads dead end example: " + example);
        }

        // Count only train edges at each actual node. A road at a level crossing cannot close
        // a rail gap. Like built-roads.tsv this is a snapshot, never an instruction to snap ends.
        private void TrainDiagnostic()
        {
            using NativeArray<Entity> built = _trainEdges.ToEntityArray(Allocator.Temp);
            var degrees = new Dictionary<Entity, int>();
            var text = new System.Text.StringBuilder("start\tend\tax\tay\taz\tdx\tdy\tdz\n");
            foreach (Entity e in built)
            {
                Edge edge = EntityManager.GetComponentData<Edge>(e);
                Bezier4x3 c = EntityManager.GetComponentData<Curve>(e).m_Bezier;
                Count(edge.m_Start);
                Count(edge.m_End);
                text.Append(FormattableString.Invariant($"{edge.m_Start.Index}\t{edge.m_End.Index}\t{c.a.x:0.##}\t{c.a.y:0.##}\t{c.a.z:0.##}\t{c.d.x:0.##}\t{c.d.y:0.##}\t{c.d.z:0.##}\n"));
            }
            Import.ImportLog.Write("permanent rail: " + built.Length + " train edges on the map, " + degrees.Values.Count(d => d == 1)
                + " ends including terminals and map edges, " + degrees.Values.Count(d => d >= 3) + " junctions");
            System.IO.File.WriteAllText(System.IO.Path.Combine(UnityEngine.Application.persistentDataPath, "WorldEngine", "built-trains.tsv"), text.ToString());

            void Count(Entity node) => degrees[node] = degrees.TryGetValue(node, out int n) ? n + 1 : 1;
        }

        private static string ClassOf(string feature)
        {
            int open = feature.LastIndexOf('(');
            return open >= 0 && feature.EndsWith(")", StringComparison.Ordinal) ? feature.Substring(open + 1, feature.Length - open - 2) : "?";
        }

        /// <summary>How far an end may be moved aside to part overlapping roads, in metres; 0 switches it off (spread=N in experiments.txt).</summary>
        // The planner parts overlapping roads now (WorldEngine.Core RoadSpread); this copy stays off.
        public static float SpreadCapMetres = 0f;
        private readonly Dictionary<string, float2> _shift = new Dictionary<string, float2>(StringComparer.Ordinal);

        /// <summary>
        /// Parts road surfaces that overlap without a junction between them (2026-12-02): in San Francisco the two
        /// carriageways of a motorway are mapped 12 to 17 m apart and the game's 4-lane highway is 20 m wide, so one
        /// in six motorway pieces lay on its twin. Pieces running alongside each other (within 25 degrees) on one level,
        /// sharing no end, are moved apart by half the overlap each, the ends of each piece together, a few rounds,
        /// no end further than <see cref="SpreadCapMetres"/>. Ends are shared, so the roads joining there move too.
        /// </summary>
        private void Spread()
        {
            int n = _queue.Count;
            float[] width = Widths();
            float2 P(RoadSubmission s, bool start) => (start ? new float2((float)s.Start.X, (float)s.Start.Z) : new float2((float)s.End.X, (float)s.End.Z))
                + (_shift.TryGetValue(start ? s.StartEndpoint : s.EndEndpoint, out float2 d) ? d : float2.zero);

            // Every piece whose middle lies on the surface of another piece alongside it: the pair, how far apart, which way to part.
            List<(int I, int J, float Deficit, float2 Away)> Overlaps()
            {
                var found = new List<(int, int, float, float2)>();
                var cells = new Dictionary<(int, int), List<int>>();
                for (int i = 0; i < n; i++)
                {
                    float2 m = (P(_queue[i], true) + P(_queue[i], false)) / 2f;
                    var key = ((int)math.floor(m.x / 48f), (int)math.floor(m.y / 48f));
                    if (!cells.TryGetValue(key, out var list)) cells.Add(key, list = new List<int>());
                    list.Add(i);
                }
                for (int i = 0; i < n; i++)
                {
                    RoadSubmission s = _queue[i];
                    float2 a = P(s, true), b = P(s, false), m = (a + b) / 2f;
                    float length = math.distance(a, b);
                    if (length < 1f) continue;
                    float2 dir = (b - a) / length;
                    var cell = ((int)math.floor(m.x / 48f), (int)math.floor(m.y / 48f));
                    for (int dx = -1; dx <= 1; dx++)
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            if (!cells.TryGetValue((cell.Item1 + dx, cell.Item2 + dz), out var near)) continue;
                            foreach (int j in near)
                            {
                                if (j == i) continue;
                                RoadSubmission o = _queue[j];
                                if (o.StartEndpoint == s.StartEndpoint || o.StartEndpoint == s.EndEndpoint || o.EndEndpoint == s.StartEndpoint || o.EndEndpoint == s.EndEndpoint) continue;
                                float2 oa = P(o, true), ob = P(o, false);
                                float ol = math.distance(oa, ob);
                                if (ol < 1f) continue;
                                float2 od = (ob - oa) / ol;
                                if (math.abs(math.dot(dir, od)) < 0.906f) continue;
                                float t = math.dot(m - oa, od) / ol;
                                if (t <= 0.02f || t >= 0.98f) continue;
                                float2 foot = oa + od * (t * ol);
                                float distance = math.distance(m, foot);
                                // The same height there, whatever the levels say: a ramp down to an underpass starts beside the street it left.
                                double here = s.Level == 0 ? 0d : (s.StartElevationMetres + s.EndElevationMetres) / 2d, there = o.Level == 0 ? 0d : o.StartElevationMetres + (o.EndElevationMetres - o.StartElevationMetres) * t;
                                // Two raised roads one above the other (a double-deck viaduct) cannot be built so: the game's pillars go through the lower deck. They are parted like roads side by side.
                                if (Math.Abs(here - there) > (s.Level > 0 && o.Level > 0 ? StackMetres : 5d)) continue;
                                float deficit = (width[i] + width[j]) / 2f + 0.5f - distance;
                                if (deficit <= 0.25f || distance < 0.5f) continue;
                                found.Add((i, j, deficit, (m - foot) / distance));
                            }
                        }
                }
                return found;
            }

            // A road keeps a smooth line: along it (ends where just two pieces meet), each end's move is evened out with
            // its neighbours' after every round but the last, so a push at one spot becomes a gentle bend, not a kink.
            var joints = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            void Link(string id, string to) { if (!joints.TryGetValue(id, out var list)) joints.Add(id, list = new List<string>()); list.Add(to); }
            foreach (RoadSubmission s in _queue) { Link(s.StartEndpoint, s.EndEndpoint); Link(s.EndEndpoint, s.StartEndpoint); }
            void Even()
            {
                var next = new Dictionary<string, float2>(StringComparer.Ordinal);
                foreach (var j in joints)
                {
                    _shift.TryGetValue(j.Key, out float2 own);
                    if (j.Key.StartsWith("map-edge", StringComparison.Ordinal)) continue;
                    if (j.Value.Count != 2) { if (math.lengthsq(own) > 0f) next[j.Key] = own; continue; }
                    _shift.TryGetValue(j.Value[0], out float2 one);
                    _shift.TryGetValue(j.Value[1], out float2 two);
                    float2 even = own * 0.5f + (one + two) * 0.25f;
                    if (math.lengthsq(even) > 0.0001f) next[j.Key] = even;
                }
                _shift.Clear();
                foreach (var e in next) _shift[e.Key] = e.Value;
            }

            int before = -1, after = 0;
            for (int round = 0; round < SpreadRounds; round++)
            {
                var overlaps = Overlaps();
                if (before < 0) before = overlaps.Count;
                after = overlaps.Count;
                if (overlaps.Count == 0) break;
                var push = new Dictionary<string, (float2 Sum, int Count)>(StringComparer.Ordinal);
                // An end on the map's edge stays there: moved, one left the map (exceeds city limits) and lost its outside connection.
                void Add(string id, float2 v) { if (id.StartsWith("map-edge", StringComparison.Ordinal)) return; push[id] = push.TryGetValue(id, out var p) ? (p.Sum + v, p.Count + 1) : (v, 1); }
                foreach (var o in overlaps)
                {
                    float2 away = o.Away * (o.Deficit / 2f);
                    Add(_queue[o.I].StartEndpoint, away); Add(_queue[o.I].EndEndpoint, away);
                    Add(_queue[o.J].StartEndpoint, -away); Add(_queue[o.J].EndEndpoint, -away);
                }
                foreach (var p in push)
                {
                    float2 total = (_shift.TryGetValue(p.Key, out float2 was) ? was : float2.zero) + p.Value.Sum / p.Value.Count;
                    float size = math.length(total);
                    if (size > SpreadCapMetres) total *= SpreadCapMetres / size;
                    _shift[p.Key] = total;
                }
                if (round < SpreadRounds - 1) Even();
            }
            var left = Overlaps();
            int narrowed = 0;
            if (_narrower != null)
            {
                // What moving aside could not part gets a narrower road type where the planner has one (never a highway).
                foreach (var o in left.OrderByDescending(o => o.Deficit))
                {
                    float deficit = o.Deficit - (width[o.I] + width[o.J]) / 2f;
                    foreach (int k in width[o.I] >= width[o.J] ? new[] { o.I, o.J } : new[] { o.J, o.I })
                    {
                        if (deficit + (width[o.I] + width[o.J]) / 2f <= 0.25f) break;
                        RoadSubmission? narrow = _narrower(_queue[k]);
                        if (narrow == null) continue;
                        Entity prefab = Prefab(narrow.PrefabId);
                        if (prefab == Entity.Null || !EntityManager.HasComponent<Game.Prefabs.NetGeometryData>(prefab)) continue;
                        float w = EntityManager.GetComponentData<Game.Prefabs.NetGeometryData>(prefab).m_DefaultWidth;
                        if (w >= width[k] - 0.1f) continue;
                        _queue[k] = narrow; width[k] = w; narrowed++;
                    }
                }
                left = Overlaps();
            }
            Import.ImportLog.Write("permanent roads spread: " + before + " pieces lay on a piece alongside before, " + after + " in the last of " + SpreadRounds + " rounds, " + left.Count + " at the end; "
                + _shift.Count + " ends moved, the furthest " + (_shift.Count == 0 ? 0f : _shift.Values.Max(v => math.length(v))).ToString("0.0") + " m (cap " + SpreadCapMetres.ToString("0.#") + " m); "
                + narrowed + " pieces given a narrower road type");
        }

        /// <summary>Rounds of moving aside (rounds=N in experiments.txt).</summary>
        public static int SpreadRounds = 12;
        /// <summary>Raised roads within this height of each other count as lying on each other (stack=N in experiments.txt).</summary>
        public static double StackMetres = 5d;
        private Func<RoadSubmission, RoadSubmission?>? _narrower;

        /// <summary>The reach of a dead end towards another road's end, in metres; 0 switches it off (snap=N in experiments.txt).</summary>
        public static float SnapMetres = 0f;
        /// <summary>Dead ends given another end's place: the end they are built at, and its planned point.</summary>
        private readonly Dictionary<string, (string Id, RoadPoint At)> _alias = new Dictionary<string, (string, RoadPoint)>(StringComparer.Ordinal);

        private (string Id, RoadPoint At, float2 Shift) Moved(string id, RoadPoint at)
        {
            if (_alias.TryGetValue(id, out var alias))
            {
                _shift.TryGetValue(alias.Id, out float2 there);
                var all = new float2((float)(alias.At.X - at.X), (float)(alias.At.Z - at.Z)) + there;
                MovedPlaces[((long)Math.Round(at.X * 100d), (long)Math.Round(at.Z * 100d))] = all;
                return (alias.Id, alias.At, all);
            }
            _shift.TryGetValue(id, out float2 shift);
            if (math.lengthsq(shift) > 0.0001f) MovedPlaces[((long)Math.Round(at.X * 100d), (long)Math.Round(at.Z * 100d))] = shift;
            return (id, at, shift);
        }

        /// <summary>Where the roads' ends were built when not at their planned place (to 1 cm): planned place to the move.</summary>
        private static readonly Dictionary<(long, long), float2> MovedPlaces = new Dictionary<(long, long), float2>();

        /// <summary>The place a planned road end was built at: the Layers after the roads look their junctions up by it.</summary>
        public static RoadPoint Built(RoadPoint planned) =>
            MovedPlaces.TryGetValue(((long)Math.Round(planned.X * 100d), (long)Math.Round(planned.Z * 100d)), out float2 move)
                ? new RoadPoint(planned.X + move.x, planned.Z + move.y) : planned;

        /// <summary>
        /// Joins dead ends that stop just short of another road's end (2026-12-02). In San Francisco 33 built dead
        /// ends lay on another road's surface without a junction: two ends 3 m apart facing each other where the
        /// piece between them was too short to plan, or one carriageway stopping beside the end of the divided road it
        /// should run into. A dead end within <see cref="SnapMetres"/> of another end (or on the surface of a road
        /// ending there, up to 14 m), at the same height, is built at that end instead; its road keeps its direction.
        /// </summary>
        private void SnapDeadEnds()
        {
            int n = _queue.Count;
            float[] width = Widths();
            var arms = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            var at = new Dictionary<string, RoadPoint>(StringComparer.Ordinal);
            var height = new Dictionary<string, double>(StringComparer.Ordinal);
            for (int i = 0; i < n; i++)
            {
                RoadSubmission s = _queue[i];
                foreach (bool start in new[] { true, false })
                {
                    string id = start ? s.StartEndpoint : s.EndEndpoint;
                    if (!arms.TryGetValue(id, out var list)) arms.Add(id, list = new List<int>());
                    list.Add(i);
                    at[id] = start ? s.Start : s.End;
                    height[id] = s.Level == 0 ? 0d : start ? s.StartElevationMetres : s.EndElevationMetres;
                }
            }
            float2 Place(string id) => new float2((float)at[id].X, (float)at[id].Z) + (_shift.TryGetValue(id, out float2 d) ? d : float2.zero);
            var cells = new Dictionary<(int, int), List<string>>();
            foreach (string id in arms.Keys)
            {
                float2 p = Place(id);
                var key = ((int)math.floor(p.x / 16f), (int)math.floor(p.y / 16f));
                if (!cells.TryGetValue(key, out var list)) cells.Add(key, list = new List<string>());
                list.Add(id);
            }
            var targets = new HashSet<string>(StringComparer.Ordinal);
            int joined = 0;
            float furthest = 0f;
            foreach (var end in arms)
            {
                if (end.Value.Count != 1 || targets.Contains(end.Key) || end.Key.StartsWith("map-edge", StringComparison.Ordinal)) continue;
                int i = end.Value[0];
                RoadSubmission s = _queue[i];
                string other = s.StartEndpoint == end.Key ? s.EndEndpoint : s.StartEndpoint;
                if (other == end.Key) continue;
                float2 here = Place(end.Key), back = Place(other);
                string? best = null;
                float bestDistance = float.MaxValue;
                var cell = ((int)math.floor(here.x / 16f), (int)math.floor(here.y / 16f));
                for (int dx = -1; dx <= 1; dx++)
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        if (!cells.TryGetValue((cell.Item1 + dx, cell.Item2 + dz), out var near)) continue;
                        foreach (string t in near)
                        {
                            if (t == end.Key || t == other || _alias.ContainsKey(t) || Math.Abs(height[t] - height[end.Key]) > 2d) continue;
                            float2 there = Place(t);
                            float distance = math.distance(here, there);
                            float reach = SnapMetres;
                            foreach (int j in arms[t]) reach = math.max(reach, math.min(14f, width[j] / 2f + 1f));
                            if (distance > reach || distance >= bestDistance) continue;
                            // Its road keeps its direction and a length the game takes.
                            if (math.distance(back, there) < 8f || math.dot(math.normalizesafe(there - back), math.normalizesafe(here - back)) < 0.87f) continue;
                            best = t; bestDistance = distance;
                        }
                    }
                if (best == null) continue;
                _alias[end.Key] = (best, at[best]);
                targets.Add(best);
                joined++;
                furthest = math.max(furthest, bestDistance);
            }
            Import.ImportLog.Write("permanent roads snap: " + joined + " dead ends built at another road's end (reach " + SnapMetres.ToString("0.#") + " m, on a road's surface up to 14 m); the furthest moved "
                + furthest.ToString("0.0") + " m");
        }

        private float[] Widths()
        {
            var width = new float[_queue.Count];
            for (int i = 0; i < width.Length; i++)
            {
                Entity prefab = Prefab(_queue[i].PrefabId);
                width[i] = prefab != Entity.Null && EntityManager.HasComponent<Game.Prefabs.NetGeometryData>(prefab) ? EntityManager.GetComponentData<Game.Prefabs.NetGeometryData>(prefab).m_DefaultWidth : 8f;
            }
            return width;
        }

        /// <summary>The longest piece a fork may be given, in metres; 0 switches it off (forks=N in experiments.txt).</summary>
        // Off unless asked for (forks=200): with it a San Francisco Import with every Layer on ended with the game closing
        // without a word after traffic control, three times of three (2026-12-02); roads alone and Davis with every Layer ran.
        public static float ForkLengthMetres = 0f;
        /// <summary>Road joints the other Layers of this Import go to, by endpoint and by place (to 1 cm); set before the roads are built.</summary>
        public static readonly HashSet<string> KeptJoints = new HashSet<string>(StringComparer.Ordinal);
        public static readonly HashSet<(long, long)> KeptPlaces = new HashSet<(long, long)>();
        /// <summary>How far the joined piece may leave the course of the two it replaces, in metres (forkmove=N).</summary>
        public static float ForkMoveMetres = 2.5f;
        /// <summary>Pieces not handed over: each was taken into the piece before it (LengthenForks).</summary>
        private readonly HashSet<int> _dead = new HashSet<int>();

        /// <summary>
        /// Gives the two roads of a shallow fork room to part (2026-12-02). Where a ramp leaves a road at a few
        /// degrees, the surfaces lie on each other for tens of metres; the game shapes that inside the junction, but only
        /// as far as the first piece of each road reaches. With pieces of 20 to 40 m the next piece still lay on the
        /// other road: a third of San Francisco's overlap refusals. So the first piece of each arm is joined with the
        /// pieces after it (same road type and level, nothing else joining between, the course kept within 1 m) until
        /// its far end is clear of the other arm.
        /// </summary>
        private void LengthenForks(ref TerrainHeightData heights)
        {
            int n = _queue.Count;
            float[] width = Widths();
            var startId = new string[n];
            var endId = new string[n];
            var arms = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            void Arm(string id, int i) { if (!arms.TryGetValue(id, out var list)) arms.Add(id, list = new List<int>()); list.Add(i); }
            var planned = new Dictionary<string, RoadPoint>(StringComparer.Ordinal);
            for (int i = 0; i < n; i++)
            {
                startId[i] = _queue[i].StartEndpoint; endId[i] = _queue[i].EndEndpoint; Arm(startId[i], i); Arm(endId[i], i);
                planned[startId[i]] = _queue[i].Start; planned[endId[i]] = _queue[i].End;
            }
            Bezier4x3 Turned(Bezier4x3 c) => new Bezier4x3(c.d, c.c, c.b, c.a);
            Bezier4x3 From(int i, string node) => startId[i] == node ? _curves![i].Curve : Turned(_curves![i].Curve);
            int merged = 0, forks = 0;
            TerrainHeightData ground = heights;

            var why = new Dictionary<string, int>(StringComparer.Ordinal);
            void Why(string reason) { why[reason] = why.TryGetValue(reason, out int c) ? c + 1 : 1; }
            int shallow = 0;

            bool Extend(int i, string node)
            {
                string far = startId[i] == node ? endId[i] : startId[i];
                // A joint another Layer goes to stays: a path or track ending there, a crossing or a junction control planned
                // on it. Without it the game closed without a word at the end of traffic control (San Francisco, 2026-12-02).
                if (KeptJoints.Contains(far) || (planned.TryGetValue(far, out RoadPoint where) && KeptPlaces.Contains(((long)Math.Round(where.X * 100d), (long)Math.Round(where.Z * 100d)))))
                {
                    Why("another layer uses the joint"); return false;
                }
                if (far == node || !arms.TryGetValue(far, out var at) || at.Count != 2) { Why("far end is no plain joint"); return false; }
                int k = at[0] == i ? at[1] : at[0];
                if (k == i || _dead.Contains(k)) { Why("next piece gone"); return false; }
                RoadSubmission s = _queue[i], o = _queue[k];
                if (o.PrefabId != s.PrefabId || o.Level != s.Level || o.TramTracks != s.TramTracks) { Why("next piece another type or level"); return false; }
                string beyond = startId[k] == far ? endId[k] : startId[k];
                if (beyond == far || beyond == node) { Why("loop"); return false; }
                // Never a second road between the same two junctions (the two sides of a small traffic island, each joined into one piece).
                foreach (int other in arms[beyond])
                    if (other != k && other != i && !_dead.Contains(other) && ((startId[other] == node && endId[other] == beyond) || (startId[other] == beyond && endId[other] == node)))
                    {
                        Why("it would double a road between two junctions"); return false;
                    }
                Bezier4x3 p = From(i, node), q = From(k, far);
                float lp = MathUtils.Length(p), lq = MathUtils.Length(q), total = lp + lq;
                if (total > ForkLengthMetres) { Why("too long"); return false; }
                float2 t0 = p.b.xz - p.a.xz, t1 = q.d.xz - q.c.xz;
                if (math.lengthsq(t0) < 0.01f || math.lengthsq(t1) < 0.01f) { Why("no direction"); return false; }
                var m = new Bezier4x3(p.a, p.a, q.d, q.d);
                m.b.xz = p.a.xz + math.normalize(t0) * (total / 3f);
                m.c.xz = q.d.xz - math.normalize(t1) * (total / 3f);
                if (s.Level != 0)
                {
                    m.b.y = math.lerp(m.a.y, m.d.y, 1f / 3f);
                    m.c.y = math.lerp(m.a.y, m.d.y, 2f / 3f);
                    if (math.abs(p.d.y - math.lerp(m.a.y, m.d.y, lp / total)) > 1.5f) { Why("height off the line"); return false; }
                }
                else
                {
                    m.b.y = TerrainUtils.SampleHeight(ref ground, m.b);
                    m.c.y = TerrainUtils.SampleHeight(ref ground, m.c);
                }
                for (int sample = 1; sample <= 6; sample++)
                {
                    if (MathUtils.Distance(m.xz, MathUtils.Position(p, sample / 6f).xz, out _) > ForkMoveMetres) { Why("course moves too far"); return false; }
                    if (MathUtils.Distance(m.xz, MathUtils.Position(q, sample / 7f).xz, out _) > ForkMoveMetres) { Why("course moves too far"); return false; }
                }
                bool forward = startId[i] == node;
                float2 ei = _curves![i].Elevation, ek = _curves[k].Elevation;
                float atNode = forward ? ei.x : ei.y, atBeyond = startId[k] == far ? ek.y : ek.x;
                _curves[i] = forward ? (m, new float2(atNode, atBeyond)) : (Turned(m), new float2(atBeyond, atNode));
                if (forward) endId[i] = beyond; else startId[i] = beyond;
                _dead.Add(k);
                var list = arms[beyond];
                list[list.IndexOf(k)] = i;
                arms.Remove(far);
                _endpoints.Remove(far);
                merged++;
                return true;
            }

            foreach (string node in arms.Keys.ToList())
            {
                if (!arms.TryGetValue(node, out var here) || here.Count < 3) continue;
                for (int x = 0; x < here.Count; x++)
                    for (int y = x + 1; y < here.Count; y++)
                    {
                        int i = here[x], j = here[y];
                        if (_queue[i].Level != _queue[j].Level || _dead.Contains(i) || _dead.Contains(j)) continue;
                        bool any = false;
                        for (int round = 0; round < 8; round++)
                        {
                            Bezier4x3 p = From(i, node), q = From(j, node);
                            float2 dp = p.b.xz - p.a.xz, dq = q.b.xz - q.a.xz;
                            if (math.lengthsq(dp) < 0.01f || math.lengthsq(dq) < 0.01f) break;
                            if (round == 0 && math.dot(math.normalize(dp), math.normalize(dq)) < 0.82f) break; if (round == 0) shallow++;
                            // Room for the junction the game shapes there: at exactly the two half widths it dug a 56 m hole beside a fork in Manhattan.
                            float need = (width[i] + width[j]) / 2f + 6f;
                            float di = MathUtils.Distance(q.xz, p.d.xz, out float tj);
                            float dj = MathUtils.Distance(p.xz, q.d.xz, out float ti);
                            bool grew = false;
                            if (di < need) grew = tj < 0.98f ? Extend(i, node) : Extend(j, node);
                            if (!grew && dj < need) grew = ti < 0.98f ? Extend(j, node) : Extend(i, node);
                            if (!grew) break;
                            any = true;
                        }
                        if (any) forks++;
                    }
            }
            Import.ImportLog.Write("permanent roads forks: " + forks + " shallow forks given longer first pieces; " + merged + " pieces taken into the piece before them (longest allowed "
                + ForkLengthMetres.ToString("0") + " m); " + shallow + " shallow forks in all; a piece could not grow: " + string.Join(", ", why.OrderByDescending(w => w.Value).Select(w => w.Value + " " + w.Key)));
        }

        private void Release(NativeArray<Entity> definitions)
        {
            if (!definitions.IsCreated) return;
            for (int i = 0; i < definitions.Length; i++)
                if (EntityManager.Exists(definitions[i])) EntityManager.DestroyEntity(definitions[i]);
            definitions.Dispose();
        }

        private (Bezier4x3 Curve, float2 Elevation) Shape(RoadSubmission s, ref TerrainHeightData heights)
        {
            var elevation = new float2((float)s.StartElevationMetres, (float)s.EndElevationMetres);
            if (s.Level == 0) elevation = float2.zero;
            (string startId, RoadPoint startAt, float2 atStart) = Moved(s.StartEndpoint, s.Start);
            (string endId, RoadPoint endAt, float2 atEnd) = Moved(s.EndEndpoint, s.End);
            float3 a = End(startId, startAt, elevation.x, ref heights), d = End(endId, endAt, elevation.y, ref heights);
            float3 b = Ground(ref heights, new RoadPoint(s.Control1.X + atStart.x, s.Control1.Z + atStart.y)), c = Ground(ref heights, new RoadPoint(s.Control2.X + atEnd.x, s.Control2.Z + atEnd.y));
            if (s.Level != 0)
            {
                b.y = math.lerp(a.y, d.y, 1f / 3f);
                c.y = math.lerp(a.y, d.y, 2f / 3f);
            }
            return (new Bezier4x3(a, b, c, d), elevation);
        }

        private void Write(Entity definition, RoadSubmission s, Entity prefab, Bezier4x3 curve, float2 elevation)
        {
            float3 a = curve.a, d = curve.d;
            EntityManager.SetComponentData(definition, new CreationDefinition
            {
                m_Prefab = prefab,
                m_Flags = CreationFlags.Permanent,
                m_RandomSeed = s.PieceId.GetHashCode()
            });
            EntityManager.SetComponentData(definition, new NetCourse
            {
                m_Curve = curve,
                m_Length = MathUtils.Length(curve),
                m_FixedIndex = -1,
                m_Elevation = elevation,
                m_StartPosition = new CoursePos
                {
                    m_Entity = Entity.Null,
                    m_Position = a,
                    m_Rotation = NetUtils.GetNodeRotation(MathUtils.Tangent(curve, 0f)),
                    m_CourseDelta = 0f,
                    m_SplitPosition = 0f,
                    m_Elevation = new float2(elevation.x, elevation.x),
                    m_Flags = CoursePosFlags.IsFirst,
                    m_ParentMesh = -1
                },
                m_EndPosition = new CoursePos
                {
                    m_Entity = Entity.Null,
                    m_Position = d,
                    m_Rotation = NetUtils.GetNodeRotation(MathUtils.Tangent(curve, 1f)),
                    m_CourseDelta = 1f,
                    m_SplitPosition = 1f,
                    m_Elevation = new float2(elevation.y, elevation.y),
                    m_Flags = CoursePosFlags.IsLast,
                    m_ParentMesh = -1
                }
            });
            if (s.TramTracks != RoadTramTracks.None)
                EntityManager.AddComponentData(definition, new Upgraded { m_Flags = RoadSubmissionSystem.TramUpgradeFlags(s.TramTracks) });
        }

        // One position for every piece meeting at an endpoint: the game joins equal positions into one node.
        private float3 End(string endpoint, RoadPoint p, float elevation, ref TerrainHeightData heights)
        {
            if (_what == Fences) return Ground(ref heights, p);
            string key = _network + endpoint;
            if (_endpoints.TryGetValue(key, out float3 known)) return known;
            // One position for a place at one height: a street ending exactly under a bridge's joint keeps its own height.
            var place = ((long)Math.Round(p.X * 100d), (long)Math.Round(p.Z * 100d), (long)Math.Round(elevation / 2f));
            if (!_places.TryGetValue(place, out float3 position))
            {
                // Its place is the planned one (a path ending there finds it); the position may be moved aside (Spread).
                if (_shift.TryGetValue(endpoint, out float2 shift)) p = new RoadPoint(p.X + shift.x, p.Z + shift.y);
                position = Ground(ref heights, p);
                position.y += elevation;
                _places.Add(place, position);
            }
            _endpoints.Add(key, position);
            return position;
        }

        private static float3 Ground(ref TerrainHeightData heights, RoadPoint p)
        {
            var position = new float3((float)p.X, 0f, (float)p.Z);
            position.y = TerrainUtils.SampleHeight(ref heights, position);
            return position;
        }

        private Entity Prefab(string prefabId)
        {
            if (_prefabs.TryGetValue(prefabId, out Entity entity)) return entity;
            var inspector = new RoadPrefabCapabilityInspector(World);
            if (_what == Fences) entity = FencePrefabInspector.Resolve(World, prefabId);
            else if (inspector.TryResolveStablePrefab(prefabId, out RoadPrefabSelection selection)) entity = selection.Entity;
            else if (!inspector.TryResolveTrackPrefab(prefabId, out entity)
                && !new PathPrefabCapabilityInspector(World).TryResolveStablePrefab(prefabId, out entity)) entity = Entity.Null;
            _prefabs.Add(prefabId, entity);
            return entity;
        }
    }
}
