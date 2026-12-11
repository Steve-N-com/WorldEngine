using System;
using System.Collections;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using WorldEngine.Mod.Import;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>The single-sign Map Editor survival probe for ticket #109.</summary>
    internal static class SignBuilderSurvival
    {
        private const string Caption = "WORLD ENGINE TEST";

        public static void Place(World world, float2 near)
        {
            try
            {
                var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "SignBuilder");
                if (assembly == null)
                {
                    ImportLog.Write("SignBuilder survival: the optional mod is not loaded");
                    return;
                }
                var manager = world.EntityManager;
                using var query = manager.CreateEntityQuery(new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>(), ComponentType.ReadOnly<PrefabRef>() },
                    None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() }
                });
                using var edges = query.ToEntityArray(Allocator.Temp);
                Entity closest = Entity.Null;
                float parameter = 0, distance = 250f;
                foreach (Entity edge in edges)
                {
                    Entity prefab = manager.GetComponentData<PrefabRef>(edge).m_Prefab;
                    if (!manager.HasComponent<RoadData>(prefab)) continue;
                    Curve curve = manager.GetComponentData<Curve>(edge);
                    if (curve.m_Length < 24f) continue;
                    float candidate = MathUtils.Distance(curve.m_Bezier.xz, near, out float t);
                    if (candidate >= distance) continue;
                    closest = edge;
                    parameter = math.clamp(t, 0.15f, 0.85f);
                    distance = candidate;
                }
                if (closest == Entity.Null)
                {
                    ImportLog.Write("SignBuilder survival: no road edge within 250 m of the requested test point");
                    return;
                }

                var probeType = assembly.GetType("SignBuilder.Tools.RoadProbe", true)!;
                var snapAt = probeType.GetMethod("SnapAt", new[] { typeof(Entity), typeof(float) })!;
                object probe = Activator.CreateInstance(probeType, manager, world.GetExistingSystemManaged<PrefabSystem>())!;
                object snap = snapAt.Invoke(probe, new object[] { closest, parameter })
                    ?? throw new InvalidOperationException("SignBuilder could not snap to the test road.");
                var builderType = assembly.GetType("SignBuilder.Assemblies.AssemblyBuilder", true)!;
                var optionsType = assembly.GetType("SignBuilder.Assemblies.LayoutOptions", true)!;
                object options = Activator.CreateInstance(optionsType)!;
                optionsType.GetField("Type")!.SetValue(options, "ground");
                optionsType.GetMethod("EnsureSigns")!.Invoke(options, new object[] { 1 });
                object context = assembly.GetType("SignBuilder.Assemblies.PlacementContext", true)!
                    .GetMethod("From")!.Invoke(null, new[] { snap, options })!;
                var build = builderType.GetMethod("Build")!;
                var parameters = build.GetParameters();
                var designType = parameters[0].ParameterType.GetGenericArguments()[0];
                object design = designType.GetMethod("Parse", new[] { typeof(string) })!.Invoke(null, new object[]
                {
                    "{\"formatVersion\":2,\"theme\":\"us\",\"name\":\"" + Caption
                    + "\",\"scheme\":\"green\",\"align\":\"center\",\"items\":[{\"type\":\"text\",\"text\":\""
                    + Caption + "\",\"height\":12,\"font\":\"RG2014D\"}]}"
                })!;
                Array designs = Array.CreateInstance(designType, 1);
                designs.SetValue(design, 0);

                // Use the release's own layout and prefabs; the delegate contains its assembly-specific types.
                Type layoutType = parameters[1].ParameterType;
                Type[] layoutArgs = layoutType.GetGenericArguments();
                var sizes = Expression.Parameter(layoutArgs[0]);
                var shapes = Expression.Parameter(layoutArgs[1]);
                var layout = Expression.Lambda(layoutType,
                    Expression.Call(builderType.GetMethod("Layout")!, Expression.Constant(snap, snapAt.ReturnType),
                        sizes, Expression.Constant(options, optionsType), shapes), sizes, shapes).Compile();

                Type doneType = parameters[2].ParameterType;
                Type[] doneArgs = doneType.GetGenericArguments();
                var record = Expression.Parameter(doneArgs[0]);
                var placement = Expression.Parameter(doneArgs[1]);
                Action<string> done = name => ImportLog.Write("SignBuilder survival: built " + name + " with text " + Caption);
                var onDone = Expression.Lambda(doneType,
                    Expression.Invoke(Expression.Constant(done), Expression.Property(record, "PrefabName")), record, placement).Compile();
                Action<string> onError = error => ImportLog.Write("SignBuilder survival: " + error);
                var routine = (IEnumerator)build.Invoke(null, new object[] { designs, layout, onDone, onError, context })!;

                float3 point = MathUtils.Position(manager.GetComponentData<Curve>(closest).m_Bezier, parameter);
                ImportLog.Write(string.Format(CultureInfo.InvariantCulture,
                    "SignBuilder survival: starting at x {0:0.0}, z {1:0.0}, road {2}", point.x, point.z, closest));
                assembly.GetType("SignBuilder.Core.SignBuilderRuntime", true)!.GetMethod("Run")!.Invoke(null, new object[] { routine });
            }
            catch (Exception ex)
            {
                ImportLog.Write("SignBuilder survival probe failed: " + ex.GetBaseException().Message);
            }
        }
    }
}
