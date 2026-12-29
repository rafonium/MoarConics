using System;
using System.Collections.Generic;
using MoarConics.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace MoarConics
{
    /// <summary>
    /// High-speed unmanaged cache of celestial body orbits:
    /// 1) Per-parent flat <see cref="SiblingBodyData"/> arrays validated at most ONCE per Unity frame (O(1) for patches 2..20!).
    /// 2) Single reusable 64 KB aligned <see cref="NativeArray{Byte}"/> scratch slab for <see cref="TargetingBurst"/> (0 stack zeroing).
    /// 3) Lazy flat <see cref="BodyHierarchyNode"/> solar-system table built on demand for the multi-SOI Auto-Tune optimizer.
    /// </summary>
    internal sealed unsafe class CelestialBodyOrbitCache : IDisposable
    {
        internal sealed class ParentGroup : IDisposable
        {
            public CelestialBody[] Bodies;
            public OrbitDriver[] Drivers;
            public NativeArray<SiblingBodyData> NativeSiblings;
            public int Count;
            public int LastValidatedFrame = -1;
            public CelestialBody LastTargetBody;

            public void Dispose()
            {
                if (NativeSiblings.IsCreated)
                    NativeSiblings.Dispose();
                Bodies = null;
                Drivers = null;
                Count = 0;
            }
        }

        private readonly Dictionary<CelestialBody, ParentGroup> groups = new Dictionary<CelestialBody, ParentGroup>(16);
        private Planetarium cachedPlanetarium;
        private int cachedOrbitCount = -1;
        private int totalCelestialBodyOrbits;
        private bool disposed;

        // Single reusable 64 KB aligned scratch slab for TargetingBurst (allocated once per session).
        private NativeArray<byte> targetingScratch;

        // Lazy solar-system hierarchy table for ManeuverOptimizerBurst.
        private NativeArray<BodyHierarchyNode> hierarchyNodes;
        private NativeArray<int> hierarchyChildIndices;
        private readonly Dictionary<CelestialBody, int> bodyToHierarchyIdx = new Dictionary<CelestialBody, int>(48);
        private int hierarchyBuiltBodyCount = -1;
        private Planetarium hierarchyBuiltPlanetarium;

        public int CachedParentCount => groups.Count;
        public int TotalCelestialBodyOrbits => totalCelestialBodyOrbits;

        public byte* GetTargetingScratchPtr()
        {
            if (disposed)
                return null;
            if (!targetingScratch.IsCreated)
                targetingScratch = new NativeArray<byte>(BurstScratchSizes.TargetingScratchBytes, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            return (byte*)NativeArrayUnsafeUtility.GetUnsafePtr(targetingScratch);
        }

        public bool TryGetSiblings(
            CelestialBody parentBody,
            Orbit primaryOrbit,
            CelestialBody targetBody,
            out SiblingBodyData* siblingsPtr,
            out int siblingCount,
            out ParentGroup group,
            out bool hasAnyOtherCelestialBody)
        {
            siblingsPtr = null;
            siblingCount = 0;
            group = null;
            hasAnyOtherCelestialBody = false;

            if (disposed || parentBody == null || Planetarium.fetch == null || Planetarium.Orbits == null)
                return false;

            List<OrbitDriver> allOrbits = Planetarium.Orbits;
            if (!ReferenceEquals(cachedPlanetarium, Planetarium.fetch) || cachedOrbitCount != allOrbits.Count)
                Rebuild(allOrbits);

            hasAnyOtherCelestialBody = totalCelestialBodyOrbits > 0;

            if (!groups.TryGetValue(parentBody, out group) || group.Count == 0)
            {
                siblingCount = 0;
                siblingsPtr = null;
                return true;
            }

            int count = group.Count;
            SiblingBodyData* ptr = (SiblingBodyData*)NativeArrayUnsafeUtility.GetUnsafePtr(group.NativeSiblings);
            int curFrame = Time.frameCount;

            // Fast O(1) path: if this parent group was already validated this frame with the same targetBody,
            // skip all per-sibling managed checks (huge win for 8-20 patch lookahead!).
            if (group.LastValidatedFrame == curFrame && ReferenceEquals(group.LastTargetBody, targetBody))
            {
                for (int i = 0; i < count; i++)
                {
                    if (ReferenceEquals(group.Drivers[i].orbit, primaryOrbit))
                        return false;
                }
                siblingsPtr = ptr;
                siblingCount = count;
                return true;
            }

            for (int i = 0; i < count; i++)
            {
                OrbitDriver drv = group.Drivers[i];
                CelestialBody cb = group.Bodies[i];
                if (drv == null || cb == null || drv.orbit == null)
                {
                    Rebuild(allOrbits);
                    return false;
                }
                if (ReferenceEquals(drv.orbit, primaryOrbit))
                    return false;

                Orbit so = drv.orbit;
                ref SiblingBodyData entry = ref ptr[i];
                entry.IsTargetBody = ReferenceEquals(cb, targetBody) ? (byte)1 : (byte)0;

                if (group.LastValidatedFrame != curFrame &&
                    (entry.Orbit.Epoch != so.epoch ||
                     entry.Orbit.SemiMajorAxis != so.semiMajorAxis ||
                     entry.Orbit.Eccentricity != so.eccentricity ||
                     entry.SphereOfInfluence != cb.sphereOfInfluence))
                {
                    entry.Orbit = OrbitMarshal.PackOrbit(so);
                    entry.SphereOfInfluence = cb.sphereOfInfluence;
                }
            }

            group.LastValidatedFrame = curFrame;
            group.LastTargetBody = targetBody;
            siblingsPtr = ptr;
            siblingCount = count;
            return true;
        }

        /// <summary>
        /// Returns flat unmanaged solar-system hierarchy arrays for multi-SOI Burst optimization.
        /// Built lazily on demand (zero cost during normal flight).
        /// </summary>
        public bool TryGetBodyHierarchy(
            out BodyHierarchyNode* nodesPtr,
            out int nodeCount,
            out int* childIndicesPtr,
            out int childIndexCount)
        {
            nodesPtr = null;
            nodeCount = 0;
            childIndicesPtr = null;
            childIndexCount = 0;

            if (disposed || Planetarium.fetch == null || FlightGlobals.Bodies == null || FlightGlobals.Bodies.Count == 0)
                return false;

            List<CelestialBody> bodies = FlightGlobals.Bodies;
            if (!hierarchyNodes.IsCreated ||
                !ReferenceEquals(hierarchyBuiltPlanetarium, Planetarium.fetch) ||
                hierarchyBuiltBodyCount != bodies.Count)
            {
                RebuildHierarchy(bodies);
            }

            if (!hierarchyNodes.IsCreated || hierarchyNodes.Length == 0)
                return false;

            nodesPtr = (BodyHierarchyNode*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(hierarchyNodes);
            nodeCount = hierarchyNodes.Length;
            childIndicesPtr = hierarchyChildIndices.IsCreated && hierarchyChildIndices.Length > 0
                ? (int*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(hierarchyChildIndices)
                : null;
            childIndexCount = hierarchyChildIndices.IsCreated ? hierarchyChildIndices.Length : 0;
            return true;
        }

        public int GetHierarchyIndex(CelestialBody body)
        {
            if (body == null)
                return -1;
            return bodyToHierarchyIdx.TryGetValue(body, out int idx) ? idx : -1;
        }

        public void Invalidate()
        {
            ClearGroups();
            DisposeHierarchy();
            cachedPlanetarium = null;
            cachedOrbitCount = -1;
            totalCelestialBodyOrbits = 0;
        }

        private void Rebuild(List<OrbitDriver> allOrbits)
        {
            ClearGroups();
            cachedPlanetarium = Planetarium.fetch;
            cachedOrbitCount = allOrbits.Count;
            totalCelestialBodyOrbits = 0;

            Dictionary<CelestialBody, List<OrbitDriver>> temp = new Dictionary<CelestialBody, List<OrbitDriver>>(16);
            int n = allOrbits.Count;
            for (int i = 0; i < n; i++)
            {
                OrbitDriver drv = allOrbits[i];
                if (drv == null || drv.celestialBody == null || drv.orbit == null)
                    continue;

                totalCelestialBodyOrbits++;

                CelestialBody parent = drv.referenceBody;
                if (parent == null)
                    continue;

                if (!temp.TryGetValue(parent, out List<OrbitDriver> list))
                {
                    list = new List<OrbitDriver>(8);
                    temp[parent] = list;
                }
                list.Add(drv);
            }

            foreach (KeyValuePair<CelestialBody, List<OrbitDriver>> kv in temp)
            {
                List<OrbitDriver> list = kv.Value;
                int count = list.Count;
                ParentGroup pg = new ParentGroup
                {
                    Bodies = new CelestialBody[count],
                    Drivers = new OrbitDriver[count],
                    NativeSiblings = new NativeArray<SiblingBodyData>(count, Allocator.Persistent, NativeArrayOptions.UninitializedMemory),
                    Count = count
                };

                for (int i = 0; i < count; i++)
                {
                    OrbitDriver drv = list[i];
                    CelestialBody cb = drv.celestialBody;
                    pg.Drivers[i] = drv;
                    pg.Bodies[i] = cb;
                    pg.NativeSiblings[i] = new SiblingBodyData
                    {
                        Orbit = OrbitMarshal.PackOrbit(drv.orbit),
                        SphereOfInfluence = cb.sphereOfInfluence,
                        BodyIndex = i,
                        IsTargetBody = 0
                    };
                }

                groups[kv.Key] = pg;
            }
        }

        private void RebuildHierarchy(List<CelestialBody> bodies)
        {
            DisposeHierarchy();
            hierarchyBuiltPlanetarium = Planetarium.fetch;
            hierarchyBuiltBodyCount = bodies.Count;
            bodyToHierarchyIdx.Clear();

            int n = bodies.Count;
            for (int i = 0; i < n; i++)
            {
                if (bodies[i] != null)
                    bodyToHierarchyIdx[bodies[i]] = i;
            }

            List<int> flatChildren = new List<int>(n);
            hierarchyNodes = new NativeArray<BodyHierarchyNode>(n, Allocator.Persistent, NativeArrayOptions.ClearMemory);

            for (int i = 0; i < n; i++)
            {
                CelestialBody cb = bodies[i];
                if (cb == null)
                    continue;

                int parentIdx = -1;
                if (cb.referenceBody != null && !ReferenceEquals(cb.referenceBody, cb))
                    bodyToHierarchyIdx.TryGetValue(cb.referenceBody, out parentIdx);

                int firstChildOffset = flatChildren.Count;
                int childCount = 0;
                if (cb.orbitingBodies != null)
                {
                    for (int c = 0; c < cb.orbitingBodies.Count; c++)
                    {
                        CelestialBody child = cb.orbitingBodies[c];
                        if (child != null && child.orbit != null && bodyToHierarchyIdx.TryGetValue(child, out int cIdx))
                        {
                            flatChildren.Add(cIdx);
                            childCount++;
                        }
                    }
                }

                hierarchyNodes[i] = new BodyHierarchyNode
                {
                    Orbit = cb.orbit != null ? OrbitMarshal.PackOrbit(cb.orbit) : default,
                    GravParameter = cb.gravParameter,
                    Radius = cb.Radius,
                    SphereOfInfluence = cb.sphereOfInfluence,
                    AtmosphereDepth = cb.atmosphere ? cb.atmosphereDepth : 0.0,
                    ParentIndex = parentIdx,
                    FirstChildOffset = firstChildOffset,
                    ChildCount = childCount,
                    FlightGlobalsIndex = cb.flightGlobalsIndex
                };
            }

            if (flatChildren.Count > 0)
            {
                hierarchyChildIndices = new NativeArray<int>(flatChildren.Count, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                for (int i = 0; i < flatChildren.Count; i++)
                    hierarchyChildIndices[i] = flatChildren[i];
            }
        }

        private void ClearGroups()
        {
            foreach (ParentGroup pg in groups.Values)
                pg.Dispose();
            groups.Clear();
        }

        private void DisposeHierarchy()
        {
            if (hierarchyNodes.IsCreated)
                hierarchyNodes.Dispose();
            if (hierarchyChildIndices.IsCreated)
                hierarchyChildIndices.Dispose();
            bodyToHierarchyIdx.Clear();
            hierarchyBuiltBodyCount = -1;
            hierarchyBuiltPlanetarium = null;
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            ClearGroups();
            DisposeHierarchy();
            if (targetingScratch.IsCreated)
                targetingScratch.Dispose();
        }
    }
}
