using System.Runtime.CompilerServices;
using Unity.Mathematics;

namespace MoarConics.Burst
{
    /// <summary>
    /// High-performance unmanaged orbital mechanics math matching KSP 1.12.5 <c>Orbit</c> &amp; <c>UtilMath</c>.
    /// Optimized for Burst LLVM-12 AVX2:
    /// - Uses <c>math.sincos</c> to halve trig work.
    /// - Computes position, velocity, acceleration, and jerk directly from Eccentric/Hyperbolic Anomaly
    ///   (eliminating <c>atan2</c> + extra <c>sin/cos</c> + half-angle <c>sqrt</c> in hot inner loops).
    /// - Uses precomputed <c>SemiMinorAxis</c> and <c>SqrtMuOverP</c>.
    /// </summary>
    public static class ConicMath
    {
        public const double PI = 3.14159265358979323846;
        public const double TwoPI = 6.28318530717958647692;
        public const double HalfPI = 1.57079632679489661923;
        public const double Rad2Deg = 57.2957795130823208768;
        public const double Deg2Rad = 0.01745329251994329577;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double SafeAcos(double c)
        {
            if (c > 1.0)
                c = 1.0;
            else if (c < -1.0)
                c = -1.0;
            return math.acos(c);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double ClampRadiansTwoPI(double angle)
        {
            angle %= TwoPI;
            if (angle < 0.0)
                return angle + TwoPI;
            return angle;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double SignDouble(double x)
        {
            return x > 0.0 ? 1.0 : (x < 0.0 ? -1.0 : 0.0);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double3 SwizzleXzy(double3 v)
        {
            return new double3(v.x, v.z, v.y);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double3 SafeNormalize(double3 v)
        {
            double sq = math.lengthsq(v);
            if (sq > 0.0)
                return v * math.rsqrt(sq);
            return double3.zero;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double AngleBetween(double3 v, double3 w)
        {
            double3 vw = v * math.length(w);
            double3 wv = w * math.length(v);
            return 2.0 * math.atan2(math.length(vw - wv), math.length(vw + wv));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool PeApIntersects(in ConicOrbitData primary, in ConicOrbitData secondary, double threshold)
        {
            if (primary.Eccentricity >= 1.0)
                return primary.PeR < secondary.ApR + threshold;
            if (secondary.Eccentricity >= 1.0)
                return secondary.PeR < primary.ApR + threshold;
            return math.max(primary.PeR, secondary.PeR) - math.min(primary.ApR, secondary.ApR) <= threshold;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double SynodicPeriod(in ConicOrbitData o1, in ConicOrbitData o2)
        {
            if (o1.Eccentricity < 1.0 && o2.Eccentricity < 1.0)
                return o2.Period * o1.Period / (o2.Period - o1.Period);
            if (o1.Eccentricity < 1.0)
                return o1.Period;
            if (o2.Eccentricity < 1.0)
                return -o2.Period;
            return double.NaN;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double GetEccentricAnomaly(in ConicOrbitData o, double tA)
        {
            math.sincos(tA * 0.5, out double s, out double c);
            double e = o.Eccentricity;
            if (e < 1.0)
            {
                return 2.0 * math.atan2(math.sqrt(1.0 - e) * s, math.sqrt(1.0 + e) * c);
            }

            double ratio = math.sqrt((e - 1.0) / (e + 1.0)) * s / c;
            if (ratio >= 1.0)
                return double.PositiveInfinity;
            if (ratio <= -1.0)
                return double.NegativeInfinity;
            return math.log((1.0 + ratio) / (1.0 - ratio));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double GetMeanAnomaly(in ConicOrbitData o, double E)
        {
            double e = o.Eccentricity;
            if (e < 1.0)
                return ClampRadiansTwoPI(E - e * math.sin(E));
            if (math.isinf(E))
                return E;
            return e * math.sinh(E) - E;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double SolveEccentricAnomaly(double M, double ecc, double maxError = 1e-7, int maxIterations = 8)
        {
            if (ecc < 1.0)
            {
                if (ecc < 0.8)
                    return SolveEccentricAnomalyStd(M, ecc, maxError);
                return SolveEccentricAnomalyExtremeEcc(M, ecc, maxIterations);
            }
            return SolveEccentricAnomalyHyp(M, ecc, maxError);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double SolveEccentricAnomalyStd(double M, double ecc, double maxError)
        {
            math.sincos(M, out double sinM, out double cosM);
            double sin2M = 2.0 * sinM * cosM;
            double E = M + ecc * sinM + 0.5 * ecc * ecc * sin2M;
            double dE = 1.0;
            int iter = 0;
            while (math.abs(dE) > maxError && iter < 64)
            {
                math.sincos(E, out double sinE, out double cosE);
                double y = E - ecc * sinE;
                dE = (M - y) / (1.0 - ecc * cosE);
                E += dE;
                iter++;
            }
            return E;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double SolveEccentricAnomalyExtremeEcc(double M, double ecc, int iterations)
        {
            double E = M + 0.85 * ecc * SignDouble(math.sin(M));
            for (int i = 0; i < iterations; i++)
            {
                math.sincos(E, out double sinE, out double cosE);
                double f2 = ecc * sinE;
                double f3 = ecc * cosE;
                double f = E - f2 - M;
                double f1 = 1.0 - f3;
                double denom = f1 + SignDouble(f1) * math.sqrt(math.abs(16.0 * f1 * f1 - 20.0 * f * f2));
                if (denom == 0.0)
                    return double.NaN;
                E += -5.0 * f / denom;
            }
            return E;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double SolveEccentricAnomalyHyp(double M, double ecc, double maxError)
        {
            if (math.isinf(M))
                return M;

            double dH = 1.0;
            double x = 2.0 * M / ecc;
            double H = math.log(math.sqrt(x * x + 1.0) + x);
            int iter = 0;
            while (math.abs(dH) > maxError && iter < 64)
            {
                double eH = math.exp(H);
                double invEH = 1.0 / eH;
                double sinhH = 0.5 * (eH - invEH);
                double coshH = 0.5 * (eH + invEH);
                dH = (ecc * sinhH - H - M) / (ecc * coshH - 1.0);
                H -= dH;
                iter++;
            }
            return H;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double GetTrueAnomaly(double ecc, double E)
        {
            if (ecc < 1.0)
            {
                math.sincos(E * 0.5, out double s, out double c);
                return 2.0 * math.atan2(math.sqrt(1.0 + ecc) * s, math.sqrt(1.0 - ecc) * c);
            }
            if (math.isinf(E))
            {
                double asym = SafeAcos(-1.0 / ecc);
                return E > 0.0 ? asym : -asym;
            }
            double sh = math.sinh(E * 0.5);
            double ch = math.cosh(E * 0.5);
            return 2.0 * math.atan2(math.sqrt(ecc + 1.0) * sh, math.sqrt(ecc - 1.0) * ch);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double GetObTAtUT(in ConicOrbitData o, double UT)
        {
            if (o.Eccentricity < 1.0)
            {
                if (math.isinf(UT))
                    return double.NaN;
                double obt = (UT - o.Epoch + o.ObTAtEpoch) % o.Period;
                if (obt > o.Period * 0.5)
                    obt -= o.Period;
                return obt;
            }
            if (math.isinf(UT))
                return UT;
            return o.ObTAtEpoch + (UT - o.Epoch);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double GetObTAtTrueAnomaly(in ConicOrbitData o, double tA)
        {
            double E = GetEccentricAnomaly(in o, tA);
            return GetMeanAnomaly(in o, E) / o.MeanMotion;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double TrueAnomalyAtT(in ConicOrbitData o, double T)
        {
            double M = T * o.MeanMotion;
            double E = SolveEccentricAnomaly(M, o.Eccentricity);
            if (math.isnan(E))
                return double.NaN;
            return GetTrueAnomaly(o.Eccentricity, E);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double TrueAnomalyAtUT(in ConicOrbitData o, double UT)
        {
            return TrueAnomalyAtT(in o, GetObTAtUT(in o, UT));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double GetDTforTrueAnomalyAtUT(in ConicOrbitData o, double tA, double UT)
        {
            double obtAtTA = GetObTAtTrueAnomaly(in o, tA);
            double obtAtUT = GetObTAtUT(in o, UT);
            bool infTA = math.isinf(obtAtTA);
            bool infUT = math.isinf(obtAtUT);
            if (infTA && infUT)
                return double.NaN;
            if (infTA)
                return obtAtTA;
            if (infUT)
                return -obtAtUT;

            double dt = obtAtTA - obtAtUT;
            if (o.Eccentricity < 1.0)
                dt -= o.Period * math.floor(dt / o.Period + 0.5);
            return dt;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double GetDTforTrueAnomaly(in ConicOrbitData o, double tA, double wrapAfterSeconds)
        {
            double E = GetEccentricAnomaly(in o, tA);
            double M = GetMeanAnomaly(in o, E);
            double T = M / o.MeanMotion;
            double dt = T - o.ObT;
            if (o.Eccentricity < 1.0 && dt < -math.abs(wrapAfterSeconds))
                dt += o.Period;
            return dt;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double GetUTforTrueAnomaly(in ConicOrbitData o, double tA, double wrapAfterSeconds)
        {
            return o.Epoch + (o.ObT - o.ObTAtEpoch) + GetDTforTrueAnomaly(in o, tA, wrapAfterSeconds);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double TrueAnomalyAtRadius(in ConicOrbitData o, double R)
        {
            double e = o.Eccentricity;
            if (e < 1.0)
                R = math.min(math.max(o.PeR, R), o.ApR);
            else
                R = math.max(o.PeR, R);
            return SafeAcos(o.SemiLatusRectum / (e * R) - 1.0 / e);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double GetSemiMinor(in ConicOrbitData o)
        {
            if (o.SemiMinorAxis > 0.0)
                return o.SemiMinorAxis;
            double e = o.Eccentricity;
            return math.abs(o.SemiMajorAxis) * math.sqrt(math.abs(1.0 - e * e));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double GetSqrtMuOverP(in ConicOrbitData o)
        {
            if (o.SqrtMuOverP > 0.0)
                return o.SqrtMuOverP;
            double p = o.SemiMajorAxis * (1.0 - o.Eccentricity * o.Eccentricity);
            return math.sqrt(o.GravParameter / p);
        }

        /// <summary>
        /// Position in celestial (OrbitFrame) space at true anomaly <paramref name="tA"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double3 GetOrbitFramePositionFromTrueAnomaly(in ConicOrbitData o, double tA)
        {
            math.sincos(tA, out double s, out double c);
            double r = o.SemiLatusRectum / (1.0 + o.Eccentricity * c);
            return r * (o.FrameX * c + o.FrameY * s);
        }

        /// <summary>
        /// Evaluates OrbitFrame position directly from Eccentric Anomaly (e &lt; 1) or Hyperbolic Anomaly (e &gt; 1).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double3 GetOrbitFramePositionFromAnomaly(in ConicOrbitData o, double anomaly)
        {
            double e = o.Eccentricity;
            double b = GetSemiMinor(in o);

            double rx;
            double ry;
            if (e < 1.0)
            {
                math.sincos(anomaly, out double sinE, out double cosE);
                rx = o.SemiMajorAxis * (cosE - e);
                ry = b * sinE;
            }
            else if (e > 1.0)
            {
                double eH = math.exp(anomaly);
                double invEH = 1.0 / eH;
                double sinhH = 0.5 * (eH - invEH);
                double coshH = 0.5 * (eH + invEH);
                rx = (-o.SemiMajorAxis) * (e - coshH);
                ry = b * sinhH;
            }
            else
            {
                rx = 0.0;
                ry = 0.0;
            }

            return o.FrameX * rx + o.FrameY * ry;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double EccToBalancedParam(double E, double eSoft)
        {
            if (eSoft <= 1e-4)
                return E;
            double k = math.floor((E + PI) / TwoPI);
            double eWrap = E - k * TwoPI;
            math.sincos(eWrap * 0.5, out double s, out double c);
            double aWrap = 2.0 * math.atan2(math.sqrt(1.0 + eSoft) * s, math.sqrt(1.0 - eSoft) * c);
            return aWrap + k * TwoPI;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double BalancedParamToEcc(double alpha, double eSoft)
        {
            if (eSoft <= 1e-4)
                return alpha;
            double k = math.floor((alpha + PI) / TwoPI);
            double aWrap = alpha - k * TwoPI;
            math.sincos(aWrap * 0.5, out double s, out double c);
            double eWrap = 2.0 * math.atan2(math.sqrt(1.0 - eSoft) * s, math.sqrt(1.0 + eSoft) * c);
            return eWrap + k * TwoPI;
        }

        /// <summary>
        /// Samples an orbital arc [startUT..endUT] with curvature-balanced anomaly spacing:
        /// - Ellipses (e &lt; 1): softened-eccentricity anomaly transform balancing periapsis curvature and
        ///   apoapsis spacing so high-eccentricity transfers (e &gt; 0.96) remain silky smooth near Pe.
        /// - Hyperbolas (e &gt;= 1): uniform Hyperbolic Anomaly spacing.
        /// Zero allocations, Burst LLVM-12 compatible.
        /// </summary>
        public static unsafe int SampleOrbitArc(
            in ConicOrbitData o,
            double startUT,
            double endUT,
            double3* outPts,
            int maxPts)
        {
            if (outPts == null || maxPts < 2)
                return 0;

            double span = math.max(1.0, endUT - startUT);
            double e = o.Eccentricity;

            if (e < 1.0 && !math.isinf(o.Period) && o.Period > 1e-3)
            {
                double t0 = GetObTAtUT(in o, startUT);
                double E0 = SolveEccentricAnomaly(t0 * o.MeanMotion, e);
                if (!math.isnan(E0) && !math.isinf(E0))
                {
                    bool fullOrbit = span >= o.Period * 0.998;
                    double E1;
                    if (fullOrbit)
                    {
                        E1 = E0 + TwoPI;
                    }
                    else
                    {
                        double t1 = GetObTAtUT(in o, endUT);
                        double E1Raw = SolveEccentricAnomaly(t1 * o.MeanMotion, e);
                        if (math.isnan(E1Raw) || math.isinf(E1Raw))
                        {
                            E1 = E0 + TwoPI * math.clamp(span / o.Period, 1e-4, 1.0);
                        }
                        else
                        {
                            double dE = (E1Raw - E0) % TwoPI;
                            if (dE <= 1e-9)
                                dE += TwoPI;
                            E1 = E0 + dE;
                        }
                    }

                    // Softened eccentricity (0.65 * e) smoothly blends uniform Eccentric Anomaly with
                    // True Anomaly refinement near periapsis while keeping uniform apoapsis resolution.
                    double eSoft = math.clamp(e * 0.65, 0.0, 0.88);
                    double a0 = EccToBalancedParam(E0, eSoft);
                    double a1 = fullOrbit ? (a0 + TwoPI) : EccToBalancedParam(E1, eSoft);
                    double invDenom = 1.0 / (double)(maxPts - 1);

                    int written = 0;
                    for (int i = 0; i < maxPts; i++)
                    {
                        double frac = (double)i * invDenom;
                        double E = BalancedParamToEcc(a0 + frac * (a1 - a0), eSoft);
                        double3 pt = GetOrbitFramePositionFromAnomaly(in o, E);
                        if (!math.all(math.isfinite(pt)))
                            break;
                        outPts[written++] = pt;
                    }
                    return written;
                }
            }
            else if (e > 1.0)
            {
                double t0 = GetObTAtUT(in o, startUT);
                double t1 = GetObTAtUT(in o, endUT);
                double H0 = SolveEccentricAnomaly(t0 * o.MeanMotion, e);
                double H1 = SolveEccentricAnomaly(t1 * o.MeanMotion, e);
                if (!math.isnan(H0) && !math.isnan(H1) && !math.isinf(H0) && !math.isinf(H1) && H1 > H0 + 1e-9)
                {
                    double invDenom = 1.0 / (double)(maxPts - 1);
                    int written = 0;
                    for (int i = 0; i < maxPts; i++)
                    {
                        double frac = (double)i * invDenom;
                        double H = H0 + frac * (H1 - H0);
                        double3 pt = GetOrbitFramePositionFromAnomaly(in o, H);
                        if (!math.all(math.isfinite(pt)))
                            break;
                        outPts[written++] = pt;
                    }
                    return written;
                }
            }

            // Safe fallback (parabolic edge case or degenerate inputs)
            double dt = span / (double)(maxPts - 1);
            int fbWritten = 0;
            for (int i = 0; i < maxPts; i++)
            {
                double3 pt = GetOrbitFramePositionAtUT(in o, startUT + i * dt);
                if (!math.all(math.isfinite(pt)))
                    break;
                outPts[fbWritten++] = pt;
            }
            return fbWritten;
        }

        /// <summary>
        /// Direct-from-Eccentric-Anomaly position in celestial (OrbitFrame) space at <paramref name="UT"/>.
        /// Eliminates <c>atan2</c>, half-angle <c>sqrt</c>, and extra <c>sin/cos</c> on every call!
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double3 GetOrbitFramePositionAtUT(in ConicOrbitData o, double UT)
        {
            double T = GetObTAtUT(in o, UT);
            double e = o.Eccentricity;
            double E = SolveEccentricAnomaly(T * o.MeanMotion, e);
            double b = GetSemiMinor(in o);

            double rx;
            double ry;
            if (e < 1.0)
            {
                math.sincos(E, out double sinE, out double cosE);
                rx = o.SemiMajorAxis * (cosE - e);
                ry = b * sinE;
            }
            else if (e > 1.0)
            {
                double eH = math.exp(E);
                double invEH = 1.0 / eH;
                double sinhH = 0.5 * (eH - invEH);
                double coshH = 0.5 * (eH + invEH);
                rx = (-o.SemiMajorAxis) * (e - coshH);
                ry = b * sinhH;
            }
            else
            {
                rx = 0.0;
                ry = 0.0;
            }

            return o.FrameX * rx + o.FrameY * ry;
        }

        /// <summary>
        /// Direct-from-Eccentric-Anomaly position and velocity in celestial (OrbitFrame) space at <paramref name="UT"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void GetOrbitFramePosVelAtUT(in ConicOrbitData o, double UT, out double3 pos, out double3 vel)
        {
            double T = GetObTAtUT(in o, UT);
            double e = o.Eccentricity;
            double E = SolveEccentricAnomaly(T * o.MeanMotion, e);
            double b = GetSemiMinor(in o);
            double vScale = GetSqrtMuOverP(in o);

            double rx;
            double ry;
            double c;
            double s;
            if (e < 1.0)
            {
                math.sincos(E, out double sinE, out double cosE);
                double denom = 1.0 - e * cosE;
                double invDenom = 1.0 / denom;
                rx = o.SemiMajorAxis * (cosE - e);
                ry = b * sinE;
                c = (cosE - e) * invDenom;
                s = (b / o.SemiMajorAxis) * sinE * invDenom;
            }
            else
            {
                double eH = math.exp(E);
                double invEH = 1.0 / eH;
                double sinhH = 0.5 * (eH - invEH);
                double coshH = 0.5 * (eH + invEH);
                double absA = -o.SemiMajorAxis;
                double denom = e * coshH - 1.0;
                double invDenom = 1.0 / denom;
                rx = absA * (e - coshH);
                ry = b * sinhH;
                c = (e - coshH) * invDenom;
                s = (b / absA) * sinhH * invDenom;
            }

            double vx = -s * vScale;
            double vy = (c + e) * vScale;
            pos = o.FrameX * rx + o.FrameY * ry;
            vel = o.FrameX * vx + o.FrameY * vy;
        }

        /// <summary>
        /// Relative position and velocity in Zup-local orbital coordinates (matching
        /// <c>Orbit.getRelativePositionAtUT</c> and <c>Orbit.getOrbitalVelocityAtUT</c>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void GetLocalPosVelAtUT(in ConicOrbitData o, in CelestialFrameData zup, double UT, out double3 pos, out double3 vel)
        {
            GetOrbitFramePosVelAtUT(in o, UT, out double3 pWorld, out double3 vWorld);
            pos = zup.WorldToLocal(pWorld);
            vel = zup.WorldToLocal(vWorld);
        }

        /// <summary>
        /// Direct-from-Eccentric-Anomaly exact port of <c>Orbit.GetOrbitalStateVectorsAtUT(UT, out State)</c>.
        /// Eliminates <c>atan2</c> and extra trig calls in the 50-iteration Halley closest-approach loop.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double GetOrbitalStateVectorsAtUT(in ConicOrbitData o, double UT, out OrbitStateData state)
        {
            double T = GetObTAtUT(in o, UT);
            double e = o.Eccentricity;
            double E = SolveEccentricAnomaly(T * o.MeanMotion, e);
            if (math.isnan(E))
            {
                state = default;
                return double.NaN;
            }

            double mu = o.GravParameter;
            double a = o.SemiMajorAxis;
            double p = a * (1.0 - e * e);
            double b = GetSemiMinor(in o);
            double vScale = GetSqrtMuOverP(in o);

            double r;
            double rx;
            double ry;
            double c;
            double s;
            double onePlusEC;

            if (e < 1.0)
            {
                math.sincos(E, out double sinE, out double cosE);
                double denom = 1.0 - e * cosE;
                double invDenom = 1.0 / denom;
                r = a * denom;
                rx = a * (cosE - e);
                ry = b * sinE;
                c = (cosE - e) * invDenom;
                s = (b / a) * sinE * invDenom;
                onePlusEC = (1.0 - e * e) * invDenom;
            }
            else if (math.isinf(E))
            {
                state = default;
                return double.PositiveInfinity;
            }
            else
            {
                double eH = math.exp(E);
                double invEH = 1.0 / eH;
                double sinhH = 0.5 * (eH - invEH);
                double coshH = 0.5 * (eH + invEH);
                double absA = -a;
                double denom = e * coshH - 1.0;
                double invDenom = 1.0 / denom;
                r = absA * denom;
                rx = absA * (e - coshH);
                ry = b * sinhH;
                c = (e - coshH) * invDenom;
                s = (b / absA) * sinhH * invDenom;
                onePlusEC = (e * e - 1.0) * invDenom;
            }

            double vx = -s * vScale;
            double vy = (c + e) * vScale;
            double invR = 1.0 / r;
            double invR2 = invR * invR;
            double aScale = -mu * invR2;
            double ax = c * aScale;
            double ay = s * aScale;
            double jScale = mu * vScale * invR2 * invR;
            double k = 3.0 * onePlusEC - 2.0;
            double jx = jScale * (k * s);
            double jy = jScale * (2.0 * e - k * c);

            state.Pos = o.FrameX * rx + o.FrameY * ry;
            state.Vel = o.FrameX * vx + o.FrameY * vy;
            state.Acc = o.FrameX * ax + o.FrameY * ay;
            state.Jrk = o.FrameX * jx + o.FrameY * jy;
            state.W = -aScale / vScale;
            return r;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double RelativeStateAtUT(
            in ConicOrbitData p,
            in ConicOrbitData s,
            double UT,
            out OrbitStateData pstate,
            out OrbitStateData sstate,
            out OrbitStateData rstate)
        {
            GetOrbitalStateVectorsAtUT(in p, UT, out pstate);
            GetOrbitalStateVectorsAtUT(in s, UT, out sstate);
            rstate.Pos = pstate.Pos - sstate.Pos;
            rstate.Vel = pstate.Vel - sstate.Vel;
            rstate.Acc = pstate.Acc - sstate.Acc;
            rstate.Jrk = pstate.Jrk - sstate.Jrk;
            rstate.W = pstate.W - sstate.W;
            return math.dot(rstate.Vel, rstate.Pos);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool SphereIntersection(double radius, double3 position, double3 velocity, out double time, bool later)
        {
            double b = math.dot(position, velocity);
            double a = math.dot(velocity, velocity);
            double c = math.dot(position, position);
            double disc = b * b - a * (c - radius * radius);
            if (disc >= 0.0 && a > 0.0)
            {
                double root = math.sqrt(disc);
                time = later ? (-b + root) / a : (-b - root) / a;
                return true;
            }
            time = 0.0;
            return false;
        }

        /// <summary>
        /// Pure unmanaged port of KSP's <c>Orbit.UpdateFromFixedVectors(pos, vel, refBody, UT)</c>
        /// in celestial (OrbitFrame) coordinates.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ConicOrbitData BuildOrbitFromFixedState(
            double3 pos,
            double3 vel,
            double mu,
            double parentSoi,
            double UT)
        {
            ConicOrbitData o = default;
            o.GravParameter = mu;
            o.ReferenceBodySoi = parentSoi;
            o.Epoch = UT;

            double rMag = math.length(pos);
            double vSq = math.lengthsq(vel);
            double3 h = math.cross(pos, vel);
            double hSq = math.lengthsq(h);

            double3 fwd = new double3(0.0, 0.0, 1.0);
            double3 right = new double3(1.0, 0.0, 0.0);
            double3 an;
            if (hSq == 0.0)
            {
                an = math.cross(pos, fwd);
            }
            else
            {
                an = math.cross(fwd, h);
                o.FrameZ = h * math.rsqrt(hSq);
            }

            if (math.lengthsq(an) == 0.0)
                an = right;

            double3 eccVec = (vSq / mu - 1.0 / rMag) * pos - (math.dot(pos, vel) / mu) * vel;
            double ecc = math.length(eccVec);
            double energy = 0.5 * vSq - mu / rMag;
            double p = hSq / mu;

            double sma = ecc < 1.0
                ? -mu / (2.0 * energy)
                : -p / (math.lengthsq(eccVec) - 1.0);

            if (ecc == 0.0)
                o.FrameX = SafeNormalize(an);
            else
                o.FrameX = eccVec / ecc;

            if (hSq == 0.0)
            {
                o.FrameY = SafeNormalize(an);
                o.FrameZ = math.cross(o.FrameX, o.FrameY);
            }
            else
            {
                o.FrameY = math.cross(o.FrameZ, o.FrameX);
            }

            double absSma = math.abs(sma);
            double n = math.sqrt(mu / (absSma * absSma * absSma));

            o.Eccentricity = ecc;
            o.SemiMajorAxis = sma;
            o.SemiLatusRectum = p;
            o.SemiMinorAxis = absSma * math.sqrt(math.abs(1.0 - ecc * ecc));
            o.SqrtMuOverP = p > 0.0 ? math.sqrt(mu / p) : 0.0;
            o.PeR = (1.0 - ecc) * sma;
            o.ApR = (1.0 + ecc) * sma;
            o.MeanMotion = n;

            double ta = math.atan2(math.dot(pos, o.FrameY), math.dot(pos, o.FrameX));
            double E = GetEccentricAnomaly(in o, ta);
            double M = GetMeanAnomaly(in o, E);
            o.MeanAnomalyAtEpoch = M;
            o.ObT = M / n;
            o.ObTAtEpoch = o.ObT;

            if (ecc < 1.0)
            {
                o.Period = TwoPI / n;
                o.TimeToPe = (o.Period - o.ObT) % o.Period;
                if (o.TimeToPe < 0.0)
                    o.TimeToPe += o.Period;
            }
            else
            {
                o.Period = double.PositiveInfinity;
                o.TimeToPe = -o.ObT;
            }

            return o;
        }

        /// <summary>
        /// Computes KSP maneuver basis vectors in celestial (OrbitFrame) space matching
        /// <c>PatchedConicSolver.CheckNextManeuver</c>:
        /// <c>DeltaV.x</c> = RadialOut, <c>DeltaV.y</c> = Normal, <c>DeltaV.z</c> = Prograde.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void GetManeuverBasis(double3 pos, double3 vel, out double3 radOut, out double3 normal, out double3 prograde)
        {
            prograde = SafeNormalize(vel);
            normal = SafeNormalize(math.cross(pos, vel));
            radOut = SafeNormalize(math.cross(prograde, normal));
        }

        /// <summary>
        /// Converts a KSP <c>ManeuverNode.DeltaV = (RadialOut, Normal, Prograde)</c> vector into
        /// an OrbitFrame velocity impulse and builds the resulting post-burn conic orbit.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ApplyManeuverDeltaV(
            in ConicOrbitData preOrbit,
            double ut,
            double3 nodeDeltaV,
            out ConicOrbitData postOrbit)
        {
            GetOrbitFramePosVelAtUT(in preOrbit, ut, out double3 pos, out double3 vel);
            GetManeuverBasis(pos, vel, out double3 radOut, out double3 normal, out double3 prograde);
            double3 dvWorld = radOut * nodeDeltaV.x + normal * nodeDeltaV.y + prograde * nodeDeltaV.z;
            postOrbit = BuildOrbitFromFixedState(pos, vel + dvWorld, preOrbit.GravParameter, preOrbit.ReferenceBodySoi, ut);
        }

        /// <summary>
        /// Converts an OrbitFrame velocity impulse vector <paramref name="dvOrbitFrame"/> at (<paramref name="pos"/>, <paramref name="vel"/>)
        /// into KSP <c>ManeuverNode.DeltaV = (RadialOut, Normal, Prograde)</c>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double3 OrbitFrameDvToNodeDv(double3 pos, double3 vel, double3 dvOrbitFrame)
        {
            GetManeuverBasis(pos, vel, out double3 radOut, out double3 normal, out double3 prograde);
            return new double3(
                math.dot(dvOrbitFrame, radOut),
                math.dot(dvOrbitFrame, normal),
                math.dot(dvOrbitFrame, prograde));
        }

        /// <summary>
        /// Returns inclination in degrees [0..180] of <paramref name="o"/> relative to the celestial equator (+Z).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double GetInclinationDeg(in ConicOrbitData o)
        {
            return SafeAcos(o.FrameZ.z) * Rad2Deg;
        }
    }
}
