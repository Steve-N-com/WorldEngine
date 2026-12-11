using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Net;
using Game.Tools;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// Parking lot trial, in a played city: says in the log whether the stalls an Import built came through
    /// the save and the load, and whether cars use them. Some frames after a city has loaded it counts the
    /// parking lanes that belong to an object owned (through a carrier) by an area, the way
    /// <see cref="ParkingLotWriter"/> builds stalls, and how many are still linked to a driving and a
    /// walking lane; then, while there are any, it logs the number of cars parked on them whenever that
    /// number has changed, at most twice a minute. A city without such stalls costs one query at load.
    /// </summary>
    public sealed partial class ParkingLotCheckSystem : GameSystemBase
    {
        private const int SettleFrames = 300;
        private const float SecondsBetweenCounts = 30f;

        private readonly HashSet<Entity> _lanes = new HashSet<Entity>();
        private EntityQuery _parkingLanes, _parkedCars;
        private int _frames, _lastParked = -1, _mostParked;
        private float _nextCount;

        protected override void OnCreate()
        {
            base.OnCreate();
            _parkingLanes = GetEntityQuery(ComponentType.ReadOnly<Game.Net.ParkingLane>(), ComponentType.ReadOnly<Owner>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            _parkedCars = GetEntityQuery(ComponentType.ReadOnly<ParkedCar>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            Enabled = false;
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            _lanes.Clear();
            _frames = 0; _lastParked = -1; _mostParked = 0;
            Enabled = mode == GameMode.Game;
        }

        protected override void OnUpdate()
        {
            try
            {
                if (_frames < SettleFrames) { _frames++; return; }
                if (_frames == SettleFrames)
                {
                    _frames++;
                    Find();
                    if (_lanes.Count == 0) { Enabled = false; return; }
                    _nextCount = UnityEngine.Time.realtimeSinceStartup;
                }
                if (UnityEngine.Time.realtimeSinceStartup < _nextCount) return;
                _nextCount = UnityEngine.Time.realtimeSinceStartup + SecondsBetweenCounts;
                int parked = 0;
                using (NativeArray<ParkedCar> cars = _parkedCars.ToComponentDataArray<ParkedCar>(Allocator.Temp))
                    for (int i = 0; i < cars.Length; i++)
                        if (_lanes.Contains(cars[i].m_Lane)) parked++;
                if (parked == _lastParked) return;
                _lastParked = parked;
                _mostParked = Math.Max(_mostParked, parked);
                Mod.Log.Info("Parking lots in this city: " + parked + " cars parked in the imported stalls now (most so far " + _mostParked + "), of "
                    + _parkedCars.CalculateEntityCount() + " parked cars in the city");
            }
            catch (Exception ex)
            {
                Mod.Log.Error("Parking lot check failed: " + ex);
                Enabled = false;
            }
        }

        /// <summary>The imported stalls' parking lanes: lane, owned by an object, owned by a carrier, owned by an area.</summary>
        private void Find()
        {
            int objectLanes = 0, driving = 0, walking = 0, brokenChain = 0;
            var lots = new HashSet<Entity>();
            using (NativeArray<Entity> lanes = _parkingLanes.ToEntityArray(Allocator.Temp))
                foreach (Entity lane in lanes)
                {
                    Entity stall = EntityManager.GetComponentData<Owner>(lane).m_Owner;
                    if (!EntityManager.Exists(stall) || !EntityManager.HasComponent<Game.Objects.Transform>(stall) || EntityManager.HasComponent<Game.Buildings.Building>(stall)) continue;
                    if (!EntityManager.HasComponent<Owner>(stall)) continue;
                    Entity carrier = EntityManager.GetComponentData<Owner>(stall).m_Owner;
                    if (!EntityManager.Exists(carrier) || EntityManager.HasComponent<Game.Objects.Transform>(carrier) || EntityManager.HasComponent<Game.Buildings.Building>(carrier)) continue; // a building's or another object's own parking
                    objectLanes++;
                    Entity lot = EntityManager.HasComponent<Owner>(carrier) ? EntityManager.GetComponentData<Owner>(carrier).m_Owner : Entity.Null;
                    if (lot == Entity.Null || !EntityManager.Exists(lot) || !EntityManager.HasComponent<Game.Areas.Area>(lot)) { brokenChain++; continue; }
                    lots.Add(lot);
                    _lanes.Add(lane);
                    if (!EntityManager.HasComponent<LaneConnection>(lane)) continue;
                    LaneConnection link = EntityManager.GetComponentData<LaneConnection>(lane);
                    if (link.m_StartLane != Entity.Null && EntityManager.Exists(link.m_StartLane)) driving++;
                    if (link.m_EndLane != Entity.Null && EntityManager.Exists(link.m_EndLane)) walking++;
                }
            if (objectLanes == 0) return;
            Mod.Log.Info("Parking lots in this city: " + _lanes.Count + " imported stalls with a parking lane in " + lots.Count + " lots after the load; "
                + driving + " linked to a driving lane, " + walking + " to a walking lane; " + brokenChain + " stalls whose lot did not come through the load");
        }
    }
}
