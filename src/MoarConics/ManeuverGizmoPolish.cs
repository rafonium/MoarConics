using System.Collections.Generic;
using UnityEngine;

namespace MoarConics
{
    /// <summary>
    /// Zero-GC visual refinement for KSP's active 3D <see cref="ManeuverGizmo"/>:
    /// 1. Works seamlessly with our Layer 31 orbit mesh (Gizmo stays on Layer 24 depth 88, so it can NEVER
    ///    punch a depth-buffer hole in the orbit line!) and clears <c>_ZWrite</c> if present.
    /// 2. Optional Auto-Calm Gizmo: smoothly shrinks (<c>82 px</c>) and dims (~44% opacity) while observing
    ///    the map, expanding immediately (<c>112 px</c>, full brightness) when the cursor approaches, hovers,
    ///    drags a handle, or opens +/- orbit button mode, while preserving 100% of native collapse-on-click-away
    ///    (<c>screenSize &lt;= 1f</c>), scroll-wheel boost, and drag-off <c>willDelete</c> feedback.
    /// 3. Cleanly restores stock 128 px size &amp; original colors when disabled.
    /// </summary>
    internal sealed class ManeuverGizmoPolish
    {
        private const float StockScreenSize = 128f;
        private const float CalmScreenSize = 82f;
        private const float ActiveScreenSize = 112f;
        private const float HoverWakeRadiusPx = 96f;

        private sealed class GizmoState
        {
            public ManeuverGizmo Gizmo;
            public Material GrabMat;
            public Color OrigGrabColor;
            public readonly ManeuverGizmoHandle[] Handles = new ManeuverGizmoHandle[6];
            public readonly Material[] HandleFlagMats = new Material[6];
            public readonly Material[] HandleAxisMats = new Material[6];
            public readonly Color[] OrigFlagColors = new Color[6];
            public readonly Color[] OrigAxisColors = new Color[6];
            public float CurrentAlpha = 1f;
            public bool Initialized;
            public bool Restored;
        }

        private readonly Dictionary<int, GizmoState> tracked = new Dictionary<int, GizmoState>(8);
        private readonly List<int> deadKeys = new List<int>(8);
        private int lastPruneFrame;

        public void UpdateGizmos(Vessel activeVessel, Camera cam, MoarConicsSettings settings, bool vectorOrbitsActive)
        {
            if (activeVessel == null || activeVessel.patchedConicSolver == null || cam == null || settings == null)
                return;

            List<ManeuverNode> nodes = activeVessel.patchedConicSolver.maneuverNodes;
            if (nodes == null || nodes.Count == 0)
            {
                if (tracked.Count > 0)
                    PruneDead();
                return;
            }

            bool polishOn = vectorOrbitsActive && settings.OrbitCalmGizmo;
            Vector3 mousePos = Input.mousePosition;

            for (int i = 0; i < nodes.Count; i++)
            {
                ManeuverNode mn = nodes[i];
                if (mn == null || mn.attachedGizmo == null)
                    continue;

                ManeuverGizmo gizmo = mn.attachedGizmo;
                int id = gizmo.GetInstanceID();
                if (!tracked.TryGetValue(id, out GizmoState st) || st.Gizmo != gizmo)
                {
                    st = CaptureGizmo(gizmo);
                    tracked[id] = st;
                }

                if (!st.Initialized)
                    continue;

                if (!vectorOrbitsActive)
                {
                    if (!st.Restored)
                        RestoreGizmo(st);
                    continue;
                }

                st.Restored = false;
                FixGizmoRenderQueue(st);

                // CRITICAL: Respect KSP's native collapse-on-click-away (ManeuverGizmo.LateUpdate sets screenSize = 0f)!
                bool isClosing = gizmo.screenSize <= 1f;

                if (!polishOn)
                {
                    if (!isClosing)
                        gizmo.screenSize = StockScreenSize;
                    ApplyGizmoVisualAlpha(st, 1.0f, settings.OrbitTheme == OrbitLineTheme.Tactical, draggingCenterRing: false);
                    continue;
                }

                bool anyHandleHover = false;
                bool anyHandleDrag = false;
                for (int h = 0; h < 6; h++)
                {
                    ManeuverGizmoHandle mh = st.Handles[h];
                    if (mh == null) continue;
                    if (mh.Hover) anyHandleHover = true;
                    if (mh.Drag) anyHandleDrag = true;
                }

                bool inButtonMode = gizmo.buttonRoot != null && gizmo.buttonRoot.gameObject.activeInHierarchy;

                // When dragging the center grabArea ring (sliding UT or dragging off to delete), preserve KSP's native grabMat color!
                bool draggingCenterRing = Input.GetMouseButton(0) && gizmo.MouseOverGizmo && !anyHandleDrag && !inButtonMode;

                bool engaged = gizmo.MouseOverGizmo || inButtonMode || anyHandleHover || anyHandleDrag || ManeuverGizmoBase.HasMouseFocus;
                if (!engaged)
                {
                    Vector3 sc = cam.WorldToScreenPoint(gizmo.transform.position);
                    if (sc.z > 0.05f)
                    {
                        float dx = sc.x - mousePos.x;
                        float dy = sc.y - mousePos.y;
                        engaged = (dx * dx + dy * dy) <= HoverWakeRadiusPx * HoverWakeRadiusPx;
                    }
                }

                if (!isClosing)
                    gizmo.screenSize = engaged ? ActiveScreenSize : CalmScreenSize;

                float targetAlpha = engaged ? 0.94f : 0.42f;
                st.CurrentAlpha = Mathf.MoveTowards(st.CurrentAlpha, targetAlpha, Time.unscaledDeltaTime * 5.5f);
                ApplyGizmoVisualAlpha(st, st.CurrentAlpha, settings.OrbitTheme == OrbitLineTheme.Tactical, draggingCenterRing);
            }

            if (Time.frameCount - lastPruneFrame > 180 && tracked.Count > 0)
            {
                lastPruneFrame = Time.frameCount;
                PruneDead();
            }
        }

        public void RestoreAll()
        {
            foreach (KeyValuePair<int, GizmoState> kv in tracked)
            {
                if (kv.Value.Gizmo != null)
                    RestoreGizmo(kv.Value);
            }
            tracked.Clear();
        }

        private static GizmoState CaptureGizmo(ManeuverGizmo gizmo)
        {
            GizmoState st = new GizmoState { Gizmo = gizmo };
            if (gizmo.grabArea != null)
            {
                Renderer r = gizmo.grabArea.GetComponent<Renderer>();
                if (r != null && r.material != null)
                {
                    st.GrabMat = r.material;
                    st.OrigGrabColor = st.GrabMat.HasProperty("_Color") ? st.GrabMat.color : Color.white;
                }
            }

            st.Handles[0] = gizmo.handlePrograde;
            st.Handles[1] = gizmo.handleRetrograde;
            st.Handles[2] = gizmo.handleNormal;
            st.Handles[3] = gizmo.handleAntiNormal;
            st.Handles[4] = gizmo.handleRadialIn;
            st.Handles[5] = gizmo.handleRadialOut;

            for (int i = 0; i < 6; i++)
            {
                ManeuverGizmoHandle h = st.Handles[i];
                if (h == null) continue;
                if (h.flag != null)
                {
                    Renderer fr = h.flag.GetComponent<Renderer>();
                    if (fr != null && fr.material != null)
                    {
                        st.HandleFlagMats[i] = fr.material;
                        st.OrigFlagColors[i] = fr.material.HasProperty("_Color") ? fr.material.color : Color.white;
                    }
                }
                if (h.axis != null)
                {
                    Renderer ar = h.axis.GetComponent<Renderer>();
                    if (ar != null && ar.material != null)
                    {
                        st.HandleAxisMats[i] = ar.material;
                        st.OrigAxisColors[i] = ar.material.HasProperty("_Color") ? ar.material.color : Color.white;
                    }
                }
            }

            st.Initialized = true;
            return st;
        }

        private static void FixGizmoRenderQueue(GizmoState st)
        {
            if (st.GrabMat != null)
            {
                if (st.GrabMat.renderQueue < 3018)
                    st.GrabMat.renderQueue = 3018;
                if (st.GrabMat.HasProperty("_ZWrite"))
                    st.GrabMat.SetInt("_ZWrite", 0);
            }

            for (int i = 0; i < 6; i++)
            {
                Material fm = st.HandleFlagMats[i];
                if (fm != null && fm.renderQueue < 3022)
                    fm.renderQueue = 3022;
                Material am = st.HandleAxisMats[i];
                if (am != null && am.renderQueue < 3020)
                    am.renderQueue = 3020;
            }
        }

        private static void ApplyGizmoVisualAlpha(GizmoState st, float alpha, bool tacticalPalette, bool draggingCenterRing)
        {
            if (!draggingCenterRing && st.GrabMat != null && st.GrabMat.HasProperty("_Color"))
            {
                Color baseG = tacticalPalette ? new Color(0.58f, 0.72f, 0.88f, 1f) : st.OrigGrabColor;
                st.GrabMat.color = new Color(baseG.r, baseG.g, baseG.b, Mathf.Clamp01(alpha * 0.52f));
            }

            for (int i = 0; i < 6; i++)
            {
                ManeuverGizmoHandle mh = st.Handles[i];
                bool hDrag = mh != null && mh.Drag;
                bool hHover = mh != null && mh.Hover;
                float boost = hDrag ? 1.35f : (hHover ? 1.15f : 1.0f);
                float hAlpha = (hDrag || hHover) ? 1.0f : alpha;

                Color tint = tacticalPalette ? GetTacticalHandleColor(i) : st.OrigFlagColors[i];
                Color boosted = new Color(
                    Mathf.Clamp01(tint.r * boost),
                    Mathf.Clamp01(tint.g * boost),
                    Mathf.Clamp01(tint.b * boost),
                    hAlpha);

                Material fm = st.HandleFlagMats[i];
                if (fm != null && fm.HasProperty("_Color"))
                    fm.color = boosted;

                Material am = st.HandleAxisMats[i];
                if (am != null && am.HasProperty("_Color"))
                    am.color = new Color(boosted.r, boosted.g, boosted.b, hAlpha * 0.70f);
            }
        }

        private static Color GetTacticalHandleColor(int idx)
        {
            switch (idx)
            {
                case 0: // Prograde
                case 1: // Retrograde
                    return new Color(0.32f, 0.88f, 0.52f, 1f); // Calm Tactical Emerald
                case 2: // Normal
                case 3: // Anti-Normal
                    return new Color(0.76f, 0.54f, 0.98f, 1f); // Calm Tactical Violet
                default: // Radial In / Out
                    return new Color(0.28f, 0.80f, 0.98f, 1f); // Calm Tactical Sky Cyan
            }
        }

        private static void RestoreGizmo(GizmoState st)
        {
            if (st.Gizmo != null && st.Gizmo.screenSize > 1f)
                st.Gizmo.screenSize = StockScreenSize;
            if (st.GrabMat != null && st.GrabMat.HasProperty("_Color"))
                st.GrabMat.color = st.OrigGrabColor;
            for (int i = 0; i < 6; i++)
            {
                if (st.HandleFlagMats[i] != null && st.HandleFlagMats[i].HasProperty("_Color"))
                    st.HandleFlagMats[i].color = st.OrigFlagColors[i];
                if (st.HandleAxisMats[i] != null && st.HandleAxisMats[i].HasProperty("_Color"))
                    st.HandleAxisMats[i].color = st.OrigAxisColors[i];
            }
            st.Restored = true;
        }

        private void PruneDead()
        {
            deadKeys.Clear();
            foreach (KeyValuePair<int, GizmoState> kv in tracked)
            {
                if (kv.Value.Gizmo == null)
                    deadKeys.Add(kv.Key);
            }
            for (int i = 0; i < deadKeys.Count; i++)
                tracked.Remove(deadKeys[i]);
        }
    }
}
