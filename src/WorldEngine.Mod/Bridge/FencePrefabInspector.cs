using System;
using Game.Net;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using WorldEngine.Core.Import;

namespace WorldEngine.Mod.Bridge
{
    internal static class FencePrefabInspector
    {
        internal static (FencePrefabCapability? Fence, FencePrefabCapability? Hedge) Describe(World world)
        {
            FencePrefabCapability? fence = null, hedge = null;
            EntityManager manager = world.EntityManager;
            PrefabSystem prefabs = world.GetOrCreateSystemManaged<PrefabSystem>();
            using EntityQuery query = Query(manager);
            using NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
            {
                if (!prefabs.TryGetPrefab(entity, out NetFencePrefab prefab) || prefab == null || !RoadPrefabOriginInspector.Observe(prefab).DefaultEligible) continue;
                string name = prefab.GetPrefabID().GetName();
                if (name != "FenceIndustrialLow01" && name != "HedgeLow01") continue;
                NetGeometryData geometry = manager.GetComponentData<NetGeometryData>(entity);
                if ((geometry.m_Flags & GeometryFlags.Marker) != 0 || !(geometry.m_DefaultWidth >= 0) || float.IsInfinity(geometry.m_DefaultWidth)
                    || !(geometry.m_EdgeLengthRange.min > 0) || float.IsInfinity(geometry.m_EdgeLengthRange.min)) continue;
                var capability = new FencePrefabCapability(prefab.GetPrefabID().ToString(), geometry.m_EdgeLengthRange.min, geometry.m_DefaultWidth / 2d);
                if (name == "FenceIndustrialLow01") fence = capability;
                else hedge = capability;
            }
            return (fence, hedge);
        }

        internal static Entity Resolve(World world, string prefabId)
        {
            PrefabSystem prefabs = world.GetOrCreateSystemManaged<PrefabSystem>();
            using EntityQuery query = Query(world.EntityManager);
            using NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
                if (prefabs.TryGetPrefab(entity, out NetFencePrefab prefab) && prefab != null
                    && StringComparer.Ordinal.Equals(prefab.GetPrefabID().ToString(), prefabId))
                    return entity;
            return Entity.Null;
        }

        private static EntityQuery Query(EntityManager manager) => manager.CreateEntityQuery(
            ComponentType.ReadOnly<NetFenceData>(), ComponentType.ReadOnly<NetGeometryData>(), ComponentType.ReadOnly<PlaceableNetData>());
    }
}
