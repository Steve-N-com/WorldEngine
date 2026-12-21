using System;
using Game.Rendering;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// Moves the editor camera to look at a map position.
    /// <para>
    /// Verified in the installed game (CS2 1.6.4f1, Game.dll, read with ilspycmd on 2026-11-11): the
    /// game itself restores a saved view this way (Game.City.CityConfigurationSystem): it sets
    /// <c>CameraUpdateSystem.gamePlayController</c>'s <c>pivot</c>, <c>rotation</c> (x tilt, y
    /// heading) and <c>zoom</c> (distance from the pivot) and makes it the
    /// <c>activeCameraController</c>. <c>Game.CameraController.UpdateCamera</c> then puts the
    /// camera at pivot + zoom along the view direction, lifts the pivot onto the ground or water
    /// under it and keeps it inside <c>TerrainUtils.GetEditorCameraBounds</c> in the editor (which
    /// always uses the legacy camera settings, tilt -90 to 90 degrees). Its default view is heading
    /// 0, tilt 45, zoom 250.
    /// </para>
    /// </summary>
    public static class CameraGoTo
    {
        /// <summary>Looking down at 45 degrees from about 300 m above the ground.</summary>
        public const float Tilt = 45f, Distance = 425f;

        /// <summary>Points the camera at (x, z) in CS2 metres; returns the ground height there, or throws when there is no camera.</summary>
        public static float LookAt(World world, float x, float z, float tilt = Tilt, float distance = Distance)
        {
            if (world == null) throw new ArgumentNullException(nameof(world));
            CameraUpdateSystem cameras = world.GetOrCreateSystemManaged<CameraUpdateSystem>();
            Game.CameraController camera = cameras.gamePlayController
                ?? throw new InvalidOperationException("the game has no camera to move (CameraUpdateSystem.gamePlayController is not set)");
            TerrainHeightData heights = world.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData();
            float ground = heights.isCreated ? TerrainUtils.SampleHeight(ref heights, new float3(x, 0f, z)) : 0f;
            camera.pivot = new Vector3(x, ground, z);
            camera.rotation = new Vector3(tilt, 0f, 0f); // heading 0: the camera south of the point, looking north
            camera.zoom = distance;
            cameras.activeCameraController = camera;
            return ground;
        }
    }
}
