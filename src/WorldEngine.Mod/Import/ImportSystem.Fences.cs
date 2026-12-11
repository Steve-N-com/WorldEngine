using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using WorldEngine.Core.Import;
using WorldEngine.Mod.Bridge;

namespace WorldEngine.Mod.Import
{
    public sealed partial class ImportSystem
    {
        private bool _fencesStarted;
        private HashSet<Entity>? _edgesBeforeFences;

        private bool ApplyFences(RoadsPlan plan)
        {
            if (plan.Submissions.Count == 0) return true;
            _permanentRoads ??= World.GetOrCreateSystemManaged<PermanentRoadSystem>();
            if (!_fencesStarted)
            {
                if (_permanentRoads.IsBusy) return false;
                _edgesBeforeFences = new HashSet<Entity>(ReadFenceEdges().Select(edge => edge.Entity));
                _permanentRoads.Begin(plan.Submissions, ImportExperiments.PermanentPerFrame, PermanentRoadSystem.Fences);
                _fencesStarted = true;
            }
            ShowProgress(_permanentRoads.Progress);
            ShowStepShare(_permanentRoads.Share);
            if (_permanentRoads.IsBusy) return false;
            try
            {
                _report = _report!.WithFenceReadback(plan, ReadFenceEdges()
                    .Where(edge => !_edgesBeforeFences!.Contains(edge.Entity))
                    .Select(edge => (edge.PrefabId, Sample(edge.Curve))));
                if (_permanentRoads.Result.Length > 0) _report = _report.WithNote(WorldEngine.Core.Import.Layer.Fences, _permanentRoads.Result);
                return true;
            }
            finally
            {
                _fencesStarted = false;
                _edgesBeforeFences = null;
            }
        }

        private bool StopFences()
        {
            if (!_fencesStarted) return false;
            _permanentRoads!.StopFences();
            return true;
        }

        private List<(Entity Entity, string PrefabId, Bezier4x3 Curve)> ReadFenceEdges()
        {
            PrefabSystem prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            using EntityQuery query = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            using NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp);
            var edges = new List<(Entity, string, Bezier4x3)>();
            foreach (Entity entity in entities)
            {
                Entity prefabEntity = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                if (!EntityManager.HasComponent<NetFenceData>(prefabEntity) || !prefabs.TryGetPrefab(prefabEntity, out NetFencePrefab prefab) || prefab == null) continue;
                edges.Add((entity, prefab.GetPrefabID().ToString(), EntityManager.GetComponentData<Curve>(entity).m_Bezier));
            }
            return edges;
        }

        private static IReadOnlyList<RoadPoint> Sample(Bezier4x3 curve)
        {
            int steps = Math.Max(2, (int)Math.Ceiling(MathUtils.Length(curve) / 2));
            var points = new RoadPoint[steps + 1];
            for (int i = 0; i <= steps; i++)
            {
                var point = MathUtils.Position(curve, i / (float)steps);
                points[i] = new RoadPoint(point.x, point.z);
            }
            return points;
        }
    }
}
