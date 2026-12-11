using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Notifications;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>Marks the re-check definitions this system emitted, so it destroys only its own.</summary>
    public struct WorldEngineRoadRecheckDefinition : IComponentData
    {
    }

    /// <summary>
    /// Once an Import is over, previews every built road edge unchanged through the game's own
    /// tool pipeline and records the ones the game would refuse now. Nothing is applied: every
    /// preview is cleared. It answers how many built pieces a player cannot attach a road or pipe
    /// to, because the game re-checks an edge (and the edges meeting it) whenever something joins it.
    /// </summary>
    /// <remarks>
    /// <para>The definition is the one <see cref="RoadUpgradeSystem"/> emits for an edge upgrade
    /// (NetToolSystem.CreateUpgrade, 1.6.4f1) with the edge's Upgraded flags unchanged. The game
    /// generates a temporary copy of the edge and ValidationSystem checks it whatever its Temp
    /// flags are, except Delete, Select and Duplicate (ValidationSystem.ValidationJob, verified in
    /// the installed Game.dll).</para>
    /// <para>Play-mode rules. In the editor the game drops every error whose prefab carries
    /// ToolErrorFlags.DisableInEditor (see <see cref="PlacementErrorSwitch"/>). While the re-check
    /// runs, that flag is cleared on every error prefab a city would show (no DisableInGame) and
    /// put back afterwards, so the errors raised are the ones a player meets. The editor's wider
    /// collision mask for marker nets (ValidateEdge's editorMode argument) cannot be changed from
    /// here.</para>
    /// <para>An error is recorded against the built entity the erroring temporary entity copies
    /// (Temp.m_Original): the edge itself, one of its nodes, or a neighbouring edge.</para>
    /// </remarks>
    public sealed partial class RoadRecheckSystem : ToolBaseSystem
    {
        private const int BatchSize = 128;
        private const int PreviewTimeoutFrames = 120;

        private enum Stage { Idle, Emit, WaitPreview }

        /// <summary>A built edge or node the game would refuse now.</summary>
        public sealed class Refusal
        {
            public Refusal(bool isEdge, bool isRoad, float x, float z, float length, string prefab, string reasons)
            {
                IsEdge = isEdge; IsRoad = isRoad; X = x; Z = z; Length = length; Prefab = prefab; Reasons = reasons;
            }
            public bool IsEdge { get; }
            /// <summary>A road edge (counted in Checked), not a path or track that meets one.</summary>
            public bool IsRoad { get; }
            public float X { get; }
            public float Z { get; }
            public float Length { get; }
            public string Prefab { get; }
            public string Reasons { get; set; }
        }

        private ToolOutputBarrier _barrier = null!;
        private EntityQuery _definitions;
        private EntityQuery _edges;
        private EntityQuery _tempEdges;
        private EntityQuery _tempErrors;
        private EntityQuery _icons;
        private EntityQuery _errorPrefabs;
        private ToolBaseSystem? _previousTool;
        private readonly Dictionary<Entity, ToolErrorFlags> _editorFlags = new Dictionary<Entity, ToolErrorFlags>();

        private Stage _stage = Stage.Idle;
        private readonly List<Entity> _queue = new List<Entity>();
        private readonly List<Entity> _batch = new List<Entity>();
        private readonly Dictionary<Entity, Refusal> _refused = new Dictionary<Entity, Refusal>();
        private int _total;
        private int _checked;
        private int _noPreview;
        private int _frames;
        private int _previewFrames;
        private int _settleFrames;
        private bool _stopRequested;

        public override string toolID => "WorldEngine.RoadRecheck";

        public bool IsBusy => _stage != Stage.Idle;

        /// <summary>Built road edges previewed.</summary>
        public int Checked => _checked;

        /// <summary>Built road edges at the start.</summary>
        public int Total => _total;

        /// <summary>Edges whose preview the game never produced.</summary>
        public int NoPreview => _noPreview;

        /// <summary>The built edges and nodes the game would refuse now.</summary>
        public IReadOnlyCollection<Refusal> Refused => _refused.Values;

        /// <summary>Road edges the game would refuse now, not counting the paths and tracks meeting them or the nodes.</summary>
        public int RefusedRoads => _refused.Values.Count(r => r.IsRoad);

        protected override void OnCreate()
        {
            base.OnCreate();
            _barrier = World.GetOrCreateSystemManaged<ToolOutputBarrier>();
            _definitions = GetEntityQuery(ComponentType.ReadOnly<WorldEngineRoadRecheckDefinition>());
            _edges = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>(), ComponentType.ReadOnly<Road>(), ComponentType.ReadOnly<PrefabRef>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() }
            });
            _tempEdges = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Temp>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() }
            });
            _tempErrors = GetEntityQuery(ComponentType.ReadOnly<Error>(), ComponentType.ReadOnly<Temp>());
            _icons = GetEntityQuery(ComponentType.ReadOnly<Icon>(), ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<PrefabRef>());
            _errorPrefabs = GetEntityQuery(PlacementErrorSwitch.Query);
        }

        protected override void OnDestroy()
        {
            try { Abandon(); }
            catch (Exception ex) { Mod.Log.Error("WorldEngine could not restore the placement errors and the active tool after the road re-check: " + ex); }
            base.OnDestroy();
        }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            Abandon();
        }

        /// <summary>Starts re-checking every built road edge; main thread only.</summary>
        public void Begin()
        {
            if (_stage != Stage.Idle) throw new InvalidOperationException("Built roads are already being re-checked.");
            _queue.Clear(); _batch.Clear(); _refused.Clear(); _editorOnly.Clear();
            _checked = 0; _noPreview = 0; _frames = 0; _settleFrames = 0; _stopRequested = false;
            using (NativeArray<Entity> entities = _edges.ToEntityArray(Allocator.Temp))
                _queue.AddRange(entities);
            _total = _queue.Count;
            Import.ImportLog.Write("road re-check start: " + _total + " built road edges");
            if (_total == 0) return;
            UsePlayModeErrors();
            _previousTool = m_ToolSystem.activeTool;
            m_ToolSystem.activeTool = this;
            applyMode = ApplyMode.None;
            _stage = Stage.Emit;
        }

        /// <summary>Stops between batches.</summary>
        public void RequestStop() => _stopRequested = true;

        /// <summary>Stops at once and puts the error prefabs and the active tool back.</summary>
        public void Abandon()
        {
            if (_stage == Stage.Idle) { RestoreErrors(); return; }
            try { DestroyDefinitions(); }
            catch (Exception ex) { Mod.Log.Error("WorldEngine could not remove its road re-check definitions: " + ex); }
            applyMode = ApplyMode.Clear;
            Finish();
        }

        public override PrefabBase GetPrefab() => null!;

        public override bool TrySetPrefab(PrefabBase prefab) => false;

        /// <summary>
        /// Makes this the game's active tool again while it has work. The game runs OnUpdate only for the
        /// active tool, so once Photo Mode or another editor tool takes over, the line in OnUpdate that
        /// takes it back never runs and the Import stalls for good; the Import calls this every frame.
        /// </summary>
        public void KeepActiveTool()
        {
            if (_stage != Stage.Idle && m_ToolSystem != null && m_ToolSystem.activeTool != this) m_ToolSystem.activeTool = this;
        }

        protected override JobHandle OnUpdate(JobHandle inputDeps)
        {
            if (_stage == Stage.Idle) return inputDeps;
            if (m_ToolSystem.activeTool != this) m_ToolSystem.activeTool = this;
            try
            {
                if (_stage == Stage.Emit) Emit();
                else WaitPreview();
            }
            catch (Exception ex)
            {
                Mod.Log.Error("WorldEngine road re-check failed: " + ex);
                Abandon();
            }
            return inputDeps;
        }

        private void Emit()
        {
            applyMode = ApplyMode.None;
            if (_settleFrames > 0) { _settleFrames--; return; }
            if (_stopRequested || _queue.Count == 0) { Finish(); return; }
            TakeBatch();
            EntityCommandBuffer buffer = _barrier.CreateCommandBuffer();
            int emitted = 0;
            foreach (Entity edge in _batch)
            {
                if (!EntityManager.Exists(edge) || !EntityManager.HasComponent<Edge>(edge) || EntityManager.HasComponent<Deleted>(edge)) continue;
                EmitUnchanged(buffer, edge);
                emitted++;
            }
            if (emitted == 0) { _checked += _batch.Count; _batch.Clear(); return; }
            _stage = Stage.WaitPreview;
            _frames = 0; _previewFrames = 0;
        }

        // Up to BatchSize edges in queue order that share no node.
        private void TakeBatch()
        {
            _batch.Clear();
            var used = new HashSet<Entity>();
            for (int i = 0; i < _queue.Count && _batch.Count < BatchSize; i++)
            {
                Entity edge = _queue[i];
                if (EntityManager.Exists(edge) && EntityManager.HasComponent<Edge>(edge))
                {
                    Edge e = EntityManager.GetComponentData<Edge>(edge);
                    if (used.Contains(e.m_Start) || used.Contains(e.m_End)) continue;
                    used.Add(e.m_Start); used.Add(e.m_End);
                }
                _batch.Add(edge);
                _queue.RemoveAt(i--);
            }
        }

        // RoadUpgradeSystem.EmitEdgeUpgrade with the edge's Upgraded flags as they are.
        private void EmitUnchanged(EntityCommandBuffer buffer, Entity edge)
        {
            Entity definition = buffer.CreateEntity();
            buffer.AddComponent(definition, new CreationDefinition
            {
                m_Original = edge,
                m_Prefab = EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab,
                // The game exempts an aisle from its own lot's stall markings.
                m_Owner = EntityManager.HasComponent<Owner>(edge) ? EntityManager.GetComponentData<Owner>(edge).m_Owner : Entity.Null,
                m_Flags = CreationFlags.Align | CreationFlags.SubElevation | CreationFlags.Upgrade | CreationFlags.Parent
            });
            buffer.AddComponent(definition, EntityManager.HasComponent<Upgraded>(edge) ? EntityManager.GetComponentData<Upgraded>(edge) : default);
            DynamicBuffer<SubReplacement> replacements = buffer.AddBuffer<SubReplacement>(definition);
            if (EntityManager.HasBuffer<SubReplacement>(edge))
            {
                DynamicBuffer<SubReplacement> existing = EntityManager.GetBuffer<SubReplacement>(edge, true);
                for (int i = 0; i < existing.Length; i++) replacements.Add(existing[i]);
            }
            buffer.AddComponent(definition, default(Updated));
            buffer.AddComponent(definition, default(WorldEngineRoadRecheckDefinition));
            Edge e = EntityManager.GetComponentData<Edge>(edge);
            Bezier4x3 curve = EntityManager.GetComponentData<Curve>(edge).m_Bezier;
            var course = new NetCourse
            {
                m_Curve = curve,
                m_Length = MathUtils.Length(curve),
                m_FixedIndex = EntityManager.HasComponent<Fixed>(edge) ? EntityManager.GetComponentData<Fixed>(edge).m_Index : -1
            };
            course.m_StartPosition.m_Entity = e.m_Start;
            course.m_StartPosition.m_Position = curve.a;
            course.m_StartPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.StartTangent(curve));
            course.m_StartPosition.m_CourseDelta = 0f;
            course.m_StartPosition.m_Flags = CoursePosFlags.IsFirst;
            course.m_EndPosition.m_Entity = e.m_End;
            course.m_EndPosition.m_Position = curve.d;
            course.m_EndPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.EndTangent(curve));
            course.m_EndPosition.m_CourseDelta = 1f;
            course.m_EndPosition.m_Flags = CoursePosFlags.IsLast;
            buffer.AddComponent(definition, course);
        }

        private void WaitPreview()
        {
            _frames++;
            if (_tempEdges.CalculateEntityCount() == 0)
            {
                if (_frames < PreviewTimeoutFrames) return;
                _noPreview += _batch.Count;
                Discard();
                return;
            }
            // The Error components and the icons land a frame after the temporary edges (see RoadUpgradeSystem).
            if (++_previewFrames < 2) return;
            if (!_tempErrors.IsEmptyIgnoreFilter) Record();
            Discard();
        }

        private void Record()
        {
            Dictionary<Entity, string> reasons = ErrorReasons();
            using (NativeArray<Entity> entities = _tempErrors.ToEntityArray(Allocator.Temp))
            using (NativeArray<Temp> temps = _tempErrors.ToComponentDataArray<Temp>(Allocator.Temp))
            {
                for (int i = 0; i < entities.Length; i++)
                {
                    Entity original = temps[i].m_Original;
                    if (original == Entity.Null || !EntityManager.Exists(original)) continue;
                    string reason = reasons.TryGetValue(entities[i], out string? r) ? r : "an error without a type";
                    if (reason.Contains(EditorOnly))
                    {
                        reason = string.Join(", ", reason.Split(new[] { ", " }, StringSplitOptions.None).Where(part => !part.Contains(EditorOnly)));
                        if (reason.Length == 0) { if (!_refused.ContainsKey(original)) _editorOnly.Add(original); continue; }
                    }
                    _editorOnly.Remove(original);
                    if (_refused.TryGetValue(original, out Refusal? known))
                    {
                        foreach (string part in reason.Split(new[] { ", " }, StringSplitOptions.None))
                            if (!known.Reasons.Split(new[] { ", " }, StringSplitOptions.None).Contains(part)) known.Reasons += ", " + part;
                        continue;
                    }
                    Refusal? refusal = Describe(original, reason);
                    if (refusal == null) continue;
                    _refused.Add(original, refusal);
                    Import.ImportLog.Write("road re-check: " + (refusal.IsEdge ? "edge" : "node") + " at (" + refusal.X.ToString("F0") + ", " + refusal.Z.ToString("F0") + ")"
                        + (refusal.IsEdge ? ", " + refusal.Length.ToString("F1") + " m, " + refusal.Prefab : string.Empty) + ": " + refusal.Reasons);
                }
            }
        }

        private Refusal? Describe(Entity original, string reason)
        {
            if (EntityManager.HasComponent<Edge>(original) && EntityManager.HasComponent<Curve>(original))
            {
                Curve curve = EntityManager.GetComponentData<Curve>(original);
                float3 mid = MathUtils.Position(curve.m_Bezier, 0.5f);
                string prefab = EntityManager.HasComponent<PrefabRef>(original) ? PrefabName(EntityManager.GetComponentData<PrefabRef>(original).m_Prefab) : "unknown";
                return new Refusal(true, EntityManager.HasComponent<Road>(original), mid.x, mid.z, curve.m_Length, prefab, reason);
            }
            if (EntityManager.HasComponent<Node>(original))
            {
                float3 p = EntityManager.GetComponentData<Node>(original).m_Position;
                return new Refusal(false, false, p.x, p.z, 0f, string.Empty, reason);
            }
            return null;
        }

        private string PrefabName(Entity prefab)
        {
            try
            {
                PrefabSystem prefabs = World.GetExistingSystemManaged<PrefabSystem>();
                if (prefabs != null && prefabs.TryGetPrefab(prefab, out PrefabBase p) && p != null) return p.name;
            }
            catch (Exception) { }
            return "unknown";
        }

        private void Discard()
        {
            _checked += _batch.Count;
            _batch.Clear();
            DestroyDefinitions();
            applyMode = ApplyMode.Clear;
            _stage = Stage.Emit;
            _settleFrames = 2;
        }

        private void Finish()
        {
            applyMode = ApplyMode.None;
            _stage = Stage.Idle;
            RestoreErrors();
            if (m_ToolSystem != null && m_ToolSystem.activeTool == this)
                m_ToolSystem.activeTool = _previousTool == null || _previousTool == this ? m_DefaultToolSystem : _previousTool;
            _previousTool = null;
            Import.ImportLog.Write("road re-check: " + _checked + " of " + _total + " edges previewed, " + _refused.Values.Count(r => r.IsEdge) + " edges and "
                + _refused.Values.Count(r => !r.IsEdge) + " nodes in error, " + _noPreview + " without a preview");
        }

        private void DestroyDefinitions()
        {
            if (_definitions.IsEmptyIgnoreFilter) return;
            EntityCommandBuffer buffer = _barrier.CreateCommandBuffer();
            using (NativeArray<Entity> entities = _definitions.ToEntityArray(Allocator.Temp))
                for (int i = 0; i < entities.Length; i++) buffer.DestroyEntity(entities[i]);
        }

        // Every error a city would show is also shown in the editor while the re-check runs.
        private void UsePlayModeErrors()
        {
            if (_editorFlags.Count > 0) return;
            using (NativeArray<Entity> prefabs = _errorPrefabs.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity prefab in prefabs)
                {
                    ToolErrorData data = EntityManager.GetComponentData<ToolErrorData>(prefab);
                    if ((data.m_Flags & ToolErrorFlags.DisableInGame) != 0 || (data.m_Flags & ToolErrorFlags.DisableInEditor) == 0) continue;
                    _editorFlags[prefab] = data.m_Flags;
                    Import.ImportLog.Write("road re-check: " + data.m_Error + " is off in the editor and on in a city; switched on for the re-check");
                    data.m_Flags &= ~ToolErrorFlags.DisableInEditor;
                    EntityManager.SetComponentData(prefab, data);
                }
            }
        }

        private void RestoreErrors()
        {
            foreach (KeyValuePair<Entity, ToolErrorFlags> pair in _editorFlags)
            {
                if (!EntityManager.Exists(pair.Key) || !EntityManager.HasComponent<ToolErrorData>(pair.Key)) continue;
                ToolErrorData data = EntityManager.GetComponentData<ToolErrorData>(pair.Key);
                data.m_Flags = pair.Value;
                EntityManager.SetComponentData(pair.Key, data);
            }
            _editorFlags.Clear();
        }

        // Error icons are owned by the temporary entity in error (see RoadSubmissionSystem.ErrorReasons).
        private Dictionary<Entity, string> ErrorReasons()
        {
            var result = new Dictionary<Entity, string>();
            using (NativeArray<Entity> icons = _icons.ToEntityArray(Allocator.Temp))
            using (NativeArray<Owner> owners = _icons.ToComponentDataArray<Owner>(Allocator.Temp))
            using (NativeArray<PrefabRef> prefabs = _icons.ToComponentDataArray<PrefabRef>(Allocator.Temp))
            {
                for (int i = 0; i < owners.Length; i++)
                {
                    if (!EntityManager.HasComponent<ToolErrorData>(prefabs[i].m_Prefab)) continue;
                    string name = Words(EntityManager.GetComponentData<ToolErrorData>(prefabs[i].m_Prefab).m_Error.ToString());
                    // What the piece is in the way of, where the game names it (the icon's target): told apart for the parking lot trial.
                    if (EntityManager.HasComponent<Target>(icons[i]))
                    {
                        Entity other = EntityManager.GetComponentData<Target>(icons[i]).m_Target;
                        if (other != Entity.Null && EntityManager.Exists(other))
                            name += EntityManager.HasComponent<Edge>(other) ? (EntityManager.HasComponent<Owner>(other) ? " with a parking lot's road" : " with a road or path or track")
                                : EntityManager.HasComponent<Game.Areas.Area>(other) ? (EditorOnlyArea(other) ? EditorOnly : " with an area")
                                : EntityManager.HasComponent<Game.Objects.Object>(other) ? (EntityManager.HasComponent<Owner>(other) ? " with an owned object (a stall marking)" : " with an object")
                                : " with something else";
                    }
                    if (!result.TryGetValue(owners[i].m_Owner, out string? previous)) result[owners[i].m_Owner] = name;
                    else if (!previous.Split(new[] { ", " }, StringSplitOptions.None).Contains(name)) result[owners[i].m_Owner] = previous + ", " + name;
                }
            }
            return result;
        }

        /// <summary>Marks an error only the editor raises, so it is left out of what a city would refuse.</summary>
        private const string EditorOnly = " with a surface only the editor treats as solid";

        /// <summary>
        /// True for a surface or space area that stops a road only in the editor. The game adds the solid flag to such an area
        /// that has no owner when it validates in the editor, and not in a city (Game.Areas.AreaUtils.SetCollisionFlags, called
        /// from Game.Net.ValidationHelpers' area check with "!m_EditorMode || the area has an owner"; Game.dll 1.7.0f1, read on
        /// 2026-12-05). The re-check cannot switch that editor flag off, so the pavement of the imported parking lots made it
        /// refuse 1,400 road pieces in Davis that a city would not.
        /// </summary>
        private bool EditorOnlyArea(Entity area)
        {
            if (EntityManager.HasComponent<Owner>(area) || !EntityManager.HasComponent<PrefabRef>(area)) return false;
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(area).m_Prefab;
            if (!EntityManager.HasComponent<AreaGeometryData>(prefab)) return false;
            AreaGeometryData data = EntityManager.GetComponentData<AreaGeometryData>(prefab);
            return (data.m_Type == Game.Areas.AreaType.Space || data.m_Type == Game.Areas.AreaType.Surface)
                && (data.m_Flags & (Game.Areas.GeometryFlags.PhysicalGeometry | Game.Areas.GeometryFlags.ProtectedArea)) == 0;
        }

        /// <summary>Road pieces whose only error was one the editor alone raises; not among the refused.</summary>
        public int EditorOnlyPieces => _editorOnly.Count;
        private readonly HashSet<Entity> _editorOnly = new HashSet<Entity>();

        private static string Words(string name)
        {
            var b = new StringBuilder(name.Length + 8);
            for (int i = 0; i < name.Length; i++)
            {
                if (i > 0 && char.IsUpper(name[i])) b.Append(' ');
                b.Append(char.ToLowerInvariant(name[i]));
            }
            return b.ToString();
        }
    }
}
