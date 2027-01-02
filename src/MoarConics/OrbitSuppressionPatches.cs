using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Vectrosity;

namespace MoarConics
{
    internal struct OrbitConnectorSegment
    {
        public Vector3d PointA;
        public Vector3d PointB;
        public Color Color;
    }

    /// <summary>
    /// Strict zero-GC Harmony suppression hooks for stock KSP Vectrosity orbit rendering:
    /// - Uses compiled expression getters &amp; open instance delegates (0 B/frame GC, zero boxing!).
    /// - Suppresses ONLY GPU visual drawing &amp; per-frame Vectrosity mesh rebuilds on
    ///   <see cref="OrbitRendererBase"/>, <see cref="PatchRendering"/>, and <see cref="OrbitTargeter.Marker"/>.
    /// - Preserves <c>orbitLine.active</c>, <c>lineOpacity</c>, <c>vectorLine != null</c>,
    ///   analytical <c>OrbitCast</c>/<c>ScreenCast</c>, all <see cref="KSP.UI.Screens.Mapview.MapNode"/> markers,
    ///   and Maneuver Gizmos 100% intact.
    /// - Includes strict fail-safe gating (<see cref="IsSuppressionActive"/>) and 1-frame live restore back to Stock.
    /// </summary>
    internal static class OrbitSuppressionPatches
    {
        private struct SuppressedLineEntry
        {
            public VectorLine Line;
            public MeshRenderer MeshRend;
            public Behaviour Vec2D;
            public OrbitRendererBase OwnerOrbit;
            public PatchRendering OwnerPatch;
        }

        private static MoarConicsSettings activeSettings;

        // Zero-GC compiled accessors (built once at Install -> 0 boxing, 0 reflection per frame!)
        private static Func<OrbitRendererBase, VectorLine> getOrbitLine;
        private static Func<OrbitRendererBase, float> getLineOpacity;
        private static Func<OrbitRendererBase, Color> getOrbitColour;
        private static Action<OrbitRendererBase> invokeOrbitUpdateSpline;
        private static Func<PatchRendering, VectorLine> getPatchVectorLine;
        private static Action<PatchRendering> invokePatchUpdateSpline;

        // Preallocated per-frame registration lists (0 B/frame GC)
        internal static readonly List<OrbitRendererBase> FrameOrbits = new List<OrbitRendererBase>(128);
        internal static readonly List<PatchRendering> FramePatches = new List<PatchRendering>(32);
        internal static readonly List<OrbitConnectorSegment> FrameConnectors = new List<OrbitConnectorSegment>(16);
        internal static int RegisteredFrame = -1;

        // Tracked suppressed VectorLines so toggling back to Stock restores immediately without restart
        private static readonly Dictionary<int, SuppressedLineEntry> SuppressedLines = new Dictionary<int, SuppressedLineEntry>(128);

        // Set by VectorOrbitRenderer once its Material & Mesh are ready on PlanetariumCamera
        internal static bool RendererReady;

        public static bool PatchesInstalled { get; private set; }

        public static bool IsSuppressionActive =>
            PatchesInstalled &&
            RendererReady &&
            activeSettings != null &&
            activeSettings.Enabled &&
            activeSettings.EnableVectorOrbitLines;

        public static void Install(Harmony harmony, MoarConicsSettings settings)
        {
            activeSettings = settings;
            if (PatchesInstalled || harmony == null)
                return;

            try
            {
                const BindingFlags instAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                FieldInfo fOrbitLine = typeof(OrbitRendererBase).GetField("orbitLine", instAny);
                FieldInfo fLineOpacity = typeof(OrbitRendererBase).GetField("lineOpacity", instAny);
                MethodInfo mGetOrbitColour = typeof(OrbitRendererBase).GetMethod("GetOrbitColour", instAny);
                MethodInfo mOrbitUpdateSpline = typeof(OrbitRendererBase).GetMethod("UpdateSpline", instAny);
                MethodInfo mOrbitDrawSpline = typeof(OrbitRendererBase).GetMethod("DrawSpline", instAny);

                FieldInfo fPatchVectorLine = typeof(PatchRendering).GetField("vectorLine", instAny);
                MethodInfo mPatchUpdateSpline = typeof(PatchRendering).GetMethod("UpdateSpline", instAny);
                MethodInfo mPatchDrawSplines = typeof(PatchRendering).GetMethod("DrawSplines", instAny);

                if (fOrbitLine == null || fLineOpacity == null || mOrbitUpdateSpline == null || mOrbitDrawSpline == null ||
                    fPatchVectorLine == null || mPatchUpdateSpline == null || mPatchDrawSplines == null)
                {
                    Debug.LogWarning("[MoarConics] OrbitSuppressionPatches: expected KSP methods not found; leaving stock orbit lines active.");
                    return;
                }

                getOrbitLine = CompileFieldGetter<OrbitRendererBase, VectorLine>(fOrbitLine);
                getLineOpacity = CompileFieldGetter<OrbitRendererBase, float>(fLineOpacity);
                getPatchVectorLine = CompileFieldGetter<PatchRendering, VectorLine>(fPatchVectorLine);

                if (mGetOrbitColour != null)
                    getOrbitColour = (Func<OrbitRendererBase, Color>)Delegate.CreateDelegate(typeof(Func<OrbitRendererBase, Color>), mGetOrbitColour);
                invokeOrbitUpdateSpline = (Action<OrbitRendererBase>)Delegate.CreateDelegate(typeof(Action<OrbitRendererBase>), mOrbitUpdateSpline);
                invokePatchUpdateSpline = (Action<PatchRendering>)Delegate.CreateDelegate(typeof(Action<PatchRendering>), mPatchUpdateSpline);

                harmony.Patch(
                    mOrbitUpdateSpline,
                    prefix: new HarmonyMethod(typeof(OrbitSuppressionPatches), nameof(OrbitRendererBase_UpdateSpline_Prefix)));

                harmony.Patch(
                    mOrbitDrawSpline,
                    prefix: new HarmonyMethod(typeof(OrbitSuppressionPatches), nameof(OrbitRendererBase_DrawSpline_Prefix)));

                harmony.Patch(
                    mPatchUpdateSpline,
                    prefix: new HarmonyMethod(typeof(OrbitSuppressionPatches), nameof(PatchRendering_UpdateSpline_Prefix)));

                harmony.Patch(
                    mPatchDrawSplines,
                    prefix: new HarmonyMethod(typeof(OrbitSuppressionPatches), nameof(PatchRendering_DrawSplines_Prefix)));

                // Upgrade OrbitTargeter AN/DN & Intersect dotted connector lines too
                MethodInfo mDotted = typeof(OrbitTargeter.Marker).GetMethod("DottedLineUpdate", instAny);
                if (mDotted != null)
                {
                    harmony.Patch(
                        mDotted,
                        prefix: new HarmonyMethod(typeof(OrbitSuppressionPatches), nameof(OrbitTargeter_DottedLineUpdate_Prefix)));
                }

                PatchesInstalled = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MoarConics] OrbitSuppressionPatches install failed (stock lines remain active): " + ex.Message);
                PatchesInstalled = false;
            }
        }

        private static Func<TInst, TField> CompileFieldGetter<TInst, TField>(FieldInfo fi)
        {
            ParameterExpression p = Expression.Parameter(typeof(TInst), "inst");
            MemberExpression access = Expression.Field(p, fi);
            return Expression.Lambda<Func<TInst, TField>>(access, p).Compile();
        }

        public static float ReadLineOpacity(OrbitRendererBase orb)
        {
            if (orb == null || getLineOpacity == null)
                return 1f;
            return getLineOpacity(orb);
        }

        public static Color ReadOrbitColour(OrbitRendererBase orb)
        {
            if (orb == null)
                return Color.gray;
            return getOrbitColour != null ? getOrbitColour(orb) : orb.orbitColor;
        }

        public static void ClearFrameData()
        {
            FrameOrbits.Clear();
            FramePatches.Clear();
            FrameConnectors.Clear();
            RegisteredFrame = -1;
        }

        public static void RestoreAllSuppressed(bool rebuildStockSplines = true)
        {
            if (SuppressedLines.Count == 0)
            {
                ClearFrameData();
                return;
            }

            bool prevReady = RendererReady;
            RendererReady = false;
            try
            {
                if (rebuildStockSplines)
                {
                    foreach (KeyValuePair<int, SuppressedLineEntry> kv in SuppressedLines)
                    {
                        SuppressedLineEntry e = kv.Value;
                        if (e.Line == null)
                            continue;

                        bool vis = e.Line.active;
                        if (e.MeshRend != null)
                            e.MeshRend.enabled = vis;
                        if (e.Vec2D != null)
                            e.Vec2D.enabled = vis;

                        try
                        {
                            if (e.OwnerOrbit != null && invokeOrbitUpdateSpline != null && e.OwnerOrbit.driver != null && e.OwnerOrbit.driver.orbit != null)
                                invokeOrbitUpdateSpline(e.OwnerOrbit);
                        }
                        catch { }

                        try
                        {
                            if (e.OwnerPatch != null && invokePatchUpdateSpline != null && e.OwnerPatch.patch != null && e.OwnerPatch.patch.activePatch)
                                invokePatchUpdateSpline(e.OwnerPatch);
                        }
                        catch { }
                    }
                }
            }
            finally
            {
                SuppressedLines.Clear();
                ClearFrameData();
                RendererReady = prevReady;
            }
        }

        private static void EnsureFrameBucket()
        {
            int f = Time.frameCount;
            if (RegisteredFrame != f)
            {
                FrameOrbits.Clear();
                FramePatches.Clear();
                FrameConnectors.Clear();
                RegisteredFrame = f;
            }
        }

        private static void SuppressVectorLineVisual(VectorLine line, OrbitRendererBase ownerOrbit, PatchRendering ownerPatch)
        {
            if (line == null)
                return;

            RectTransform rt = line.rectTransform;
            if (rt == null)
                return;

            GameObject go = rt.gameObject;
            if (go == null)
                return;

            int id = go.GetInstanceID();
            if (!SuppressedLines.TryGetValue(id, out SuppressedLineEntry entry) || entry.Line != line)
            {
                entry = new SuppressedLineEntry
                {
                    Line = line,
                    MeshRend = go.GetComponent<MeshRenderer>(),
                    Vec2D = go.GetComponent("VectorObject2D") as Behaviour,
                    OwnerOrbit = ownerOrbit,
                    OwnerPatch = ownerPatch
                };
                SuppressedLines[id] = entry;
            }
            else if (entry.MeshRend == null && entry.Vec2D == null)
            {
                entry.MeshRend = go.GetComponent<MeshRenderer>();
                entry.Vec2D = go.GetComponent("VectorObject2D") as Behaviour;
                SuppressedLines[id] = entry;
            }

            if (entry.MeshRend != null && entry.MeshRend.enabled)
                entry.MeshRend.enabled = false;
            if (entry.Vec2D != null && entry.Vec2D.enabled)
                entry.Vec2D.enabled = false;
        }

        private static bool ShouldSuppressOrbit(OrbitRendererBase orb)
        {
            if (!IsSuppressionActive || orb == null)
                return false;
            if (orb is OrbitTargetRenderer && !activeSettings.OrbitContractAnimated)
                return false;
            return true;
        }

        private static bool OrbitRendererBase_UpdateSpline_Prefix(OrbitRendererBase __instance)
        {
            if (!ShouldSuppressOrbit(__instance))
                return true;
            return false;
        }

        private static bool OrbitRendererBase_DrawSpline_Prefix(OrbitRendererBase __instance)
        {
            if (!ShouldSuppressOrbit(__instance))
                return true;

            VectorLine line = getOrbitLine != null ? getOrbitLine(__instance) : null;
            SuppressVectorLineVisual(line, __instance, null);

            EnsureFrameBucket();
            FrameOrbits.Add(__instance);
            return false;
        }

        private static bool PatchRendering_UpdateSpline_Prefix(PatchRendering __instance)
        {
            if (!IsSuppressionActive || __instance == null)
                return true;
            return false;
        }

        private static bool PatchRendering_DrawSplines_Prefix(PatchRendering __instance)
        {
            if (!IsSuppressionActive || __instance == null)
                return true;

            VectorLine line = getPatchVectorLine != null ? getPatchVectorLine(__instance) : null;
            SuppressVectorLineVisual(line, null, __instance);

            if (__instance.visible && __instance.patch != null && __instance.patch.activePatch)
            {
                EnsureFrameBucket();
                FramePatches.Add(__instance);
            }
            return false;
        }

        private static bool OrbitTargeter_DottedLineUpdate_Prefix(
            ref VectorLine line,
            Vector3d N,
            Vector3d N2,
            Color color)
        {
            if (!IsSuppressionActive)
                return true;

            if (line != null)
                SuppressVectorLineVisual(line, null, null);

            EnsureFrameBucket();
            FrameConnectors.Add(new OrbitConnectorSegment
            {
                PointA = N,
                PointB = N2,
                Color = color
            });
            return false;
        }
    }
}
