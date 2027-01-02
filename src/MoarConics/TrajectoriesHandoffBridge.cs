using System;
using System.Reflection;
using UnityEngine;

namespace MoarConics
{
    internal struct TrajectoriesHandoffState
    {
        public bool Active;
        public int BodyIndex;
        public bool HasAtmoEntry;
        public double AtmoEntryUT;
        public bool HasImpact;
        public bool BodyFixedMode;
        public bool DisplayComplete;
        public int SolveSeq;
    }

    /// <summary>
    /// Zero-GC soft compiled-delegate bridge to <c>VectorTrajectories.TrajectoriesAPI</c>.
    /// Enables seamless vacuum-to-atmosphere conic clipping at <c>entryUT</c>, Body-Fixed auto-dimming,
    /// and shared ribbon width sync with zero hard assembly dependency.
    /// </summary>
    internal sealed class TrajectoriesHandoffBridge
    {
        private delegate bool HandoffInfoInvoker(
            out bool active,
            out int bodyIndex,
            out bool hasAtmoEntry,
            out double atmoEntryUT,
            out bool hasImpact,
            out bool bodyFixed,
            out bool displayComplete,
            out int solveSeq);

        private delegate bool LegacyEntryUtInvoker(out double entryUT);

        private bool resolved;
        private bool available;

        private HandoffInfoInvoker tryGetHandoffInfo;
        private LegacyEntryUtInvoker legacyEntryUt;
        private Func<bool> getIsActive;
        private Func<bool> getDisplayTrajectories;
        private Func<bool> getBodyFixedMode;
        private Func<bool> getDisplayComplete;
        private Action<float> setSharedWidthScale;
        private float lastPushedWidthScale = -1f;

        public bool IsAvailable
        {
            get
            {
                if (!resolved) ResolveOnce();
                return available;
            }
        }

        private void ResolveOnce()
        {
            resolved = true;
            try
            {
                Assembly vtAsm = null;
                foreach (AssemblyLoader.LoadedAssembly la in AssemblyLoader.loadedAssemblies)
                {
                    if (la?.assembly == null) continue;
                    if (string.Equals(la.assembly.GetName().Name, "VectorTrajectories", StringComparison.Ordinal))
                    {
                        vtAsm = la.assembly;
                        break;
                    }
                }

                if (vtAsm == null)
                    return;

                Type apiType = vtAsm.GetType("VectorTrajectories.TrajectoriesAPI", throwOnError: false);
                if (apiType == null)
                    return;

                const BindingFlags ps = BindingFlags.Public | BindingFlags.Static;
                MethodInfo mHandoff = apiType.GetMethod("TryGetHandoffInfo", ps);
                if (mHandoff != null)
                    tryGetHandoffInfo = (HandoffInfoInvoker)Delegate.CreateDelegate(typeof(HandoffInfoInvoker), mHandoff);

                MethodInfo mLegacyEntry = apiType.GetMethod("TryGetAtmoEntryUT", ps);
                if (mLegacyEntry != null)
                    legacyEntryUt = (LegacyEntryUtInvoker)Delegate.CreateDelegate(typeof(LegacyEntryUtInvoker), mLegacyEntry);

                getIsActive = BindGet<bool>(apiType, "IsActive");
                getDisplayTrajectories = BindGet<bool>(apiType, "DisplayTrajectories");
                getBodyFixedMode = BindGet<bool>(apiType, "BodyFixedMode");
                getDisplayComplete = BindGet<bool>(apiType, "DisplayComplete");

                MethodInfo mSetWidth = apiType.GetMethod("SetSharedRibbonWidthScale", ps);
                if (mSetWidth != null)
                    setSharedWidthScale = (Action<float>)Delegate.CreateDelegate(typeof(Action<float>), mSetWidth);

                available = tryGetHandoffInfo != null || (getIsActive != null && legacyEntryUt != null);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MoarConics] VectorTrajectories handoff bridge skipped: " + ex.Message);
                available = false;
            }
        }

        private static Func<T> BindGet<T>(Type t, string propName)
        {
            MethodInfo m = t.GetProperty(propName, BindingFlags.Public | BindingFlags.Static)?.GetGetMethod();
            return m != null ? (Func<T>)Delegate.CreateDelegate(typeof(Func<T>), m) : null;
        }

        public void SyncSharedWidthScale(float widthScale)
        {
            if (!resolved) ResolveOnce();
            if (!available || setSharedWidthScale == null) return;
            if (Mathf.Abs(widthScale - lastPushedWidthScale) < 0.005f) return;
            lastPushedWidthScale = widthScale;
            try { setSharedWidthScale(widthScale); } catch { }
        }

        public bool TryGetHandoff(out TrajectoriesHandoffState state)
        {
            state = default;
            if (!resolved) ResolveOnce();
            if (!available) return false;

            try
            {
                if (tryGetHandoffInfo != null)
                {
                    if (!tryGetHandoffInfo(
                        out state.Active,
                        out state.BodyIndex,
                        out state.HasAtmoEntry,
                        out state.AtmoEntryUT,
                        out state.HasImpact,
                        out state.BodyFixedMode,
                        out state.DisplayComplete,
                        out state.SolveSeq))
                        return false;
                    return state.Active;
                }

                // Fallback for older VectorTrajectories DLL without TryGetHandoffInfo
                bool active = getIsActive != null && getIsActive() &&
                              getDisplayTrajectories != null && getDisplayTrajectories();
                if (!active) return false;

                Vessel v = FlightGlobals.ActiveVessel;
                state.Active = true;
                state.BodyIndex = (v != null && v.mainBody != null) ? v.mainBody.flightGlobalsIndex : -1;
                state.HasAtmoEntry = legacyEntryUt != null && legacyEntryUt(out state.AtmoEntryUT);
                state.BodyFixedMode = getBodyFixedMode != null && getBodyFixedMode();
                state.DisplayComplete = getDisplayComplete != null && getDisplayComplete();
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
