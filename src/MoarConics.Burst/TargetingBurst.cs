using System.Runtime.CompilerServices;
using Unity.Mathematics;

namespace MoarConics.Burst
{
    /// <summary>
    /// Zero-allocation Burst port of KSP's <c>Targeting.Intercepts</c> and <c>Orbit._FindClosestPoints</c>.
    /// Uses a reusable 64 KB aligned scratch slab when supplied (zero per-call stack zero-init overhead,
    /// L1/L2 cache hot), with automatic stack fallback when <c>scratch64KB == null</c>.
    /// </summary>
    public static unsafe class TargetingBurst
    {
        private const double RootEpsilon = 1e-8;
        private const double Golden = 0.6180339887498949;
        private const int DefaultSamples = 24;
        private const int MaxSamples = 256;
        private const int MaxIntervalsPerChannel = 256;
        private const int MaxSubdivideStack = 64;
        private const int MaxSubdivideDepth = 36;
        private const int MaxRootStack = 16;

        private struct Conic
        {
            public double L;
            public double E;
            public double A;
            public double B;
            public double3 X;
            public double3 Y;
            public double3 N;
            public double3 Center;
            public double MinV;
            public double MaxV;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Conic FromOrbit(in ConicOrbitData o)
            {
                Conic c = default;
                c.L = o.SemiLatusRectum;
                c.E = o.Eccentricity;
                c.X = o.FrameX;
                c.Y = o.FrameY;
                c.N = o.FrameZ;

                if (c.E != 1.0)
                {
                    double oneMinusE2 = 1.0 - c.E * c.E;
                    c.A = c.L / oneMinusE2;
                    c.B = c.L / math.sqrt(math.abs(oneMinusE2));
                    c.Center = -c.X * (c.L * c.E / oneMinusE2);
                }
                else
                {
                    c.Center = c.X * (c.L * 0.5);
                    c.A = double.PositiveInfinity;
                    c.B = double.PositiveInfinity;
                }

                c.MaxV = c.E < 1.0 ? ConicMath.PI : ConicMath.SafeAcos(-1.0 / c.E);
                c.MinV = -c.MaxV;
                return c;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public readonly double3 Point(double v)
            {
                math.sincos(v, out double sn, out double cs);
                double r = L / (1.0 + E * cs);
                return r * (cs * X + sn * Y);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public readonly double TrueAnomaly(double3 p)
            {
                double3 norm = ConicMath.SafeNormalize(p);
                return math.atan2(math.dot(norm, Y), math.dot(norm, X));
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public readonly void TangentXY(double3 p, out double vx, out double vy)
            {
                double3 norm = ConicMath.SafeNormalize(p);
                if (E > 1.0 && math.dot(p - Center, X) > 0.0)
                {
                    vx = math.dot(norm, Y);
                    vy = -math.dot(norm, X) + E;
                    return;
                }
                vx = -math.dot(norm, Y);
                vy = math.dot(norm, X) + E;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public readonly void GetFrame(double3 p, out double3 t, out double3 n)
            {
                TangentXY(p, out double vx, out double vy);
                t = vx * X + vy * Y;
                n = vy * X - vx * Y;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public readonly bool PointIsReal(double3 p)
            {
                if (E <= 1.0)
                    return true;
                return math.dot(p - Center, X) < 0.0;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public readonly bool PointInside(double3 p)
            {
                double3 rel = p - Center;
                double px = math.dot(rel, X);
                double py = math.dot(rel, Y);
                if (E < 1.0)
                    return (px * px) / (A * A) + (py * py) / (B * B) <= 1.0;
                if (E > 1.0)
                    return px < 0.0 && (px * px) / (A * A) - (py * py) / (B * B) >= 1.0;
                return py * py + 2.0 * L * px < 0.0;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public readonly int LineIntercepts(double3 rayP, double3 rayV, out double3 i1, out double3 i2)
            {
                double nSq = math.lengthsq(N);
                if (nSq > 0.0)
                {
                    double invNSq = 1.0 / nSq;
                    rayP -= N * (math.dot(rayP, N) * invNSq);
                    rayV -= N * (math.dot(rayV, N) * invNSq);
                }

                double3 rel = rayP - Center;
                double x0 = math.dot(rel, X);
                double y0 = math.dot(rel, Y);
                double vx = math.dot(rayV, X);
                double vy = math.dot(rayV, Y);

                double tMid;
                double disc;
                if (E == 1.0)
                {
                    if (vy == 0.0)
                    {
                        tMid = -(y0 * y0 + 2.0 * L * x0) / (2.0 * L * vx);
                        disc = 0.0;
                    }
                    else
                    {
                        double vy2 = vy * vy;
                        tMid = -(L * vx + y0 * vy) / vy2;
                        disc = (L * L * vx * vx + 2.0 * L * (y0 * vx * vy - x0 * vy2)) / (vy2 * vy2);
                    }
                }
                else
                {
                    double a2 = A * A;
                    double b2 = B * B;
                    double qA;
                    double qB;
                    double qC;
                    if (E < 1.0)
                    {
                        qA = b2 * vx * vx + a2 * vy * vy;
                        qB = b2 * x0 * vx + a2 * y0 * vy;
                        qC = b2 * x0 * x0 + a2 * y0 * y0 - a2 * b2;
                    }
                    else
                    {
                        qA = b2 * vx * vx - a2 * vy * vy;
                        qB = b2 * x0 * vx - a2 * y0 * vy;
                        qC = b2 * x0 * x0 - a2 * y0 * y0 - a2 * b2;
                    }

                    if (qA == 0.0)
                    {
                        disc = 0.0;
                        tMid = -qC / (2.0 * qB);
                    }
                    else
                    {
                        double invQA = 1.0 / qA;
                        double qbOverQa = qB * invQA;
                        disc = qbOverQa * qbOverQa - qC * invQA;
                        tMid = -qbOverQa;
                    }
                }

                if (disc < 0.0)
                {
                    i1 = double3.zero;
                    i2 = double3.zero;
                    return 0;
                }
                if (disc > 0.0)
                {
                    double root = math.sqrt(disc);
                    i1 = rayP + (tMid + root) * rayV;
                    i2 = rayP + (tMid - root) * rayV;
                    return 2;
                }
                i1 = rayP + tMid * rayV;
                i2 = double3.zero;
                return 1;
            }
        }

        private struct SampleData
        {
            public double V;
            public double3 SrcP;
            public double3 Tgt1P;
            public double3 Tgt2P;
            public double Dot1_0;
            public double TanDot_0;
            public double Dot1_1;
            public double TanDot_1;
            public byte Valid;
            public byte RegionEdge;
        }

        private struct IntervalData
        {
            public int S1;
            public int S2;
            public byte HasRoot;
            public byte Minimum;
            public byte Maximum;
            public byte VoidRegion;
        }

        private struct RootTask
        {
            public SampleData S1;
            public SampleData S2;
            public byte Minimum;
        }

        private struct SubdivideTask
        {
            public IntervalData Ival;
            public byte Depth;
        }

        private struct InterceptCandidate
        {
            public double Vp;
            public double3 SrcP;
            public double3 TgtP;
            public byte Minimum;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static SampleData EvaluateSample(in Conic o1, in Conic o2, double v)
        {
            SampleData s = default;
            s.V = v;
            if (o1.E >= 1.0 && (v <= o1.MinV || v >= o1.MaxV))
            {
                s.Valid = 0;
                return s;
            }

            double3 p1 = o1.Point(v);
            s.SrcP = p1;
            o1.GetFrame(p1, out double3 t1, out double3 n1);

            double denom = math.dot(n1, o2.N);
            double3 rayP = denom == 0.0 ? p1 : p1 + n1 * (math.dot(-p1, o2.N) / denom);
            double3 rayV = math.cross(t1, o2.N);
            if (math.lengthsq(rayV) == 0.0)
            {
                rayP = p1;
                rayV = n1;
            }

            int count = o2.LineIntercepts(rayP, rayV, out double3 i1, out double3 i2);
            if (count == 0)
            {
                s.Valid = 0;
                return s;
            }

            double3 t2a;
            double3 t2b;
            double3 p2a;
            double3 p2b;

            if (count == 1)
            {
                if (!o2.PointIsReal(i1))
                {
                    s.Valid = 0;
                    return s;
                }
                p2a = i1;
                o2.GetFrame(i1, out t2a, out _);
                p2b = p2a;
                t2b = t2a;
            }
            else
            {
                bool r1 = o2.PointIsReal(i1);
                bool r2 = o2.PointIsReal(i2);
                if (!r1 && !r2)
                {
                    s.Valid = 0;
                    return s;
                }
                if (r1 && r2)
                {
                    p2a = i1;
                    p2b = i2;
                    o2.GetFrame(i1, out t2a, out _);
                    o2.GetFrame(i2, out t2b, out _);
                }
                else
                {
                    double3 realPt = r1 ? i1 : i2;
                    p2a = realPt;
                    p2b = realPt;
                    o2.GetFrame(realPt, out t2a, out _);
                    t2b = t2a;
                }
            }

            s.Valid = 1;
            s.Tgt1P = p2a;
            s.Tgt2P = p2b;

            double3 d1 = p2a - p1;
            double3 d2 = p2b - p1;
            s.Dot1_0 = math.dot(ConicMath.SafeNormalize(t2a), d1);
            s.TanDot_0 = math.dot(t1, t2a);
            s.Dot1_1 = math.dot(ConicMath.SafeNormalize(t2b), d2);
            s.TanDot_1 = math.dot(t1, t2b);
            return s;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static SampleData FindRegionEdge(in Conic o1, in Conic o2, double v1, double v2)
        {
            if (v2 < v1)
                v2 += ConicMath.TwoPI;

            SampleData s1 = EvaluateSample(in o1, in o2, v1);
            SampleData s2 = EvaluateSample(in o1, in o2, v2);
            int guard = 0;
            while (v2 - v1 >= RootEpsilon && guard < 64)
            {
                double mid = (v1 + v2) * 0.5;
                if (mid == v1 || mid == v2)
                    break;
                SampleData sm = EvaluateSample(in o1, in o2, mid);
                if (s1.Valid == 0)
                {
                    if (sm.Valid != 0) { v2 = mid; s2 = sm; }
                    else { v1 = mid; s1 = sm; }
                }
                else
                {
                    if (sm.Valid != 0) { v1 = mid; s1 = sm; }
                    else { v2 = mid; s2 = sm; }
                }
                guard++;
            }

            SampleData res = s2.Valid != 0 ? s2 : s1;
            res.RegionEdge = 1;
            return res;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static IntervalData MakeInterval(SampleData* samples, int s1Idx, int s2Idx, int channel)
        {
            SampleData s1 = samples[s1Idx];
            SampleData s2 = samples[s2Idx];
            IntervalData iv = default;
            iv.S1 = s1Idx;
            iv.S2 = s2Idx;
            iv.VoidRegion = (byte)((s1.RegionEdge != 0 && s2.RegionEdge != 0) ? 1 : 0);

            if (iv.VoidRegion == 0)
            {
                double d1 = channel == 0 ? s1.Dot1_0 : s1.Dot1_1;
                double d2 = channel == 0 ? s2.Dot1_0 : s2.Dot1_1;
                if (d1 * d2 <= 0.0)
                {
                    iv.HasRoot = 1;
                    double f1 = d1 * (channel == 0 ? s1.TanDot_0 : s1.TanDot_1);
                    double f2 = d2 * (channel == 0 ? s2.TanDot_0 : s2.TanDot_1);
                    iv.Maximum = (byte)((f1 >= 0.0 && f2 <= 0.0) ? 1 : 0);
                    iv.Minimum = (byte)((f1 <= 0.0 && f2 >= 0.0) ? 1 : 0);
                }
            }
            return iv;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HasRootBetween(in SampleData s1, in SampleData s2, int channel, out byte isMin)
        {
            isMin = 0;
            if (s1.RegionEdge != 0 && s2.RegionEdge != 0)
                return false;
            double d1 = channel == 0 ? s1.Dot1_0 : s1.Dot1_1;
            double d2 = channel == 0 ? s2.Dot1_0 : s2.Dot1_1;
            if (d1 * d2 > 0.0)
                return false;
            double f1 = d1 * (channel == 0 ? s1.TanDot_0 : s1.TanDot_1);
            double f2 = d2 * (channel == 0 ? s2.TanDot_0 : s2.TanDot_1);
            isMin = (byte)((f1 <= 0.0 && f2 >= 0.0) ? 1 : 0);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int AppendSample(SampleData* samples, ref int sampleCount, in SampleData sample)
        {
            if (sampleCount >= MaxSamples)
                return sampleCount - 1;
            int idx = sampleCount++;
            samples[idx] = sample;
            return idx;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void AppendIntervalPair(
            SampleData* samples,
            IntervalData* iv0,
            ref int count0,
            IntervalData* iv1,
            ref int count1,
            int startIdx,
            int endIdx)
        {
            if (count0 < MaxIntervalsPerChannel)
                iv0[count0++] = MakeInterval(samples, startIdx, endIdx, 0);
            if (count1 < MaxIntervalsPerChannel)
                iv1[count1++] = MakeInterval(samples, startIdx, endIdx, 1);
        }

        private static void AddCrossingSubdivisions(
            in Conic o1,
            in Conic o2,
            SampleData* samples,
            ref int sampleCount,
            IntervalData* dst,
            ref int dstCount,
            IntervalData initialIval,
            int channel,
            bool reversed)
        {
            SubdivideTask* stack = stackalloc SubdivideTask[MaxSubdivideStack];
            int sp = 0;
            stack[sp++] = new SubdivideTask { Ival = initialIval, Depth = 0 };

            while (sp > 0)
            {
                SubdivideTask task = stack[--sp];
                IntervalData iv = task.Ival;
                SampleData s1 = samples[iv.S1];
                SampleData s2 = samples[iv.S2];

                bool inside1 = o2.PointInside(s1.SrcP);
                bool inside2 = o2.PointInside(s2.SrcP);
                if (inside1 == inside2 || task.Depth >= MaxSubdivideDepth || sampleCount + 4 >= MaxSamples)
                {
                    if (dstCount < MaxIntervalsPerChannel)
                        dst[dstCount++] = iv;
                    continue;
                }

                double dv = s2.V - s1.V;
                if (dv < 0.0)
                    dv += ConicMath.TwoPI;
                if (dv < 1e-12)
                {
                    if (dstCount < MaxIntervalsPerChannel)
                        dst[dstCount++] = iv;
                    continue;
                }

                double va = s1.V + dv * Golden * Golden;
                double vb = s1.V + dv * Golden;
                if (va >= ConicMath.PI)
                    va -= ConicMath.PI;
                if (vb >= ConicMath.PI)
                    vb -= ConicMath.PI;

                SampleData sa = EvaluateSample(in o1, in o2, va);
                SampleData sb = EvaluateSample(in o1, in o2, vb);

                IntervalData* sub = stackalloc IntervalData[4];
                int subCount = 0;

                if (sa.Valid == 0 && sb.Valid == 0)
                {
                    int ia = AppendSample(samples, ref sampleCount, FindRegionEdge(in o1, in o2, s1.V, va));
                    int ib = AppendSample(samples, ref sampleCount, FindRegionEdge(in o1, in o2, vb, s2.V));
                    sub[subCount++] = MakeInterval(samples, iv.S1, ia, channel);
                    sub[subCount++] = MakeInterval(samples, ia, ib, channel);
                    sub[subCount++] = MakeInterval(samples, ib, iv.S2, channel);
                }
                else if (sa.Valid == 0 && sb.Valid != 0)
                {
                    int ie1 = AppendSample(samples, ref sampleCount, FindRegionEdge(in o1, in o2, s1.V, va));
                    int ie2 = AppendSample(samples, ref sampleCount, FindRegionEdge(in o1, in o2, va, vb));
                    int ib = AppendSample(samples, ref sampleCount, sb);
                    sub[subCount++] = MakeInterval(samples, iv.S1, ie1, channel);
                    sub[subCount++] = MakeInterval(samples, ie1, ie2, channel);
                    sub[subCount++] = MakeInterval(samples, ie2, ib, channel);
                    sub[subCount++] = MakeInterval(samples, ib, iv.S2, channel);
                }
                else if (sa.Valid != 0 && sb.Valid == 0)
                {
                    int ia = AppendSample(samples, ref sampleCount, sa);
                    int ie1 = AppendSample(samples, ref sampleCount, FindRegionEdge(in o1, in o2, va, vb));
                    int ie2 = AppendSample(samples, ref sampleCount, FindRegionEdge(in o1, in o2, vb, s2.V));
                    sub[subCount++] = MakeInterval(samples, iv.S1, ia, channel);
                    sub[subCount++] = MakeInterval(samples, ia, ie1, channel);
                    sub[subCount++] = MakeInterval(samples, ie1, ie2, channel);
                    sub[subCount++] = MakeInterval(samples, ie2, iv.S2, channel);
                }
                else
                {
                    int ia = AppendSample(samples, ref sampleCount, sa);
                    int ib = AppendSample(samples, ref sampleCount, sb);
                    sub[subCount++] = MakeInterval(samples, iv.S1, ia, channel);
                    sub[subCount++] = MakeInterval(samples, ia, ib, channel);
                    sub[subCount++] = MakeInterval(samples, ib, iv.S2, channel);
                }

                if (reversed)
                {
                    for (int k = 0; k < subCount - 1; k++)
                    {
                        if (dstCount < MaxIntervalsPerChannel)
                            dst[dstCount++] = sub[k];
                    }
                    if (sp < MaxSubdivideStack)
                        stack[sp++] = new SubdivideTask { Ival = sub[subCount - 1], Depth = (byte)(task.Depth + 1) };
                    else if (dstCount < MaxIntervalsPerChannel)
                        dst[dstCount++] = sub[subCount - 1];
                }
                else
                {
                    if (sp + subCount <= MaxSubdivideStack)
                    {
                        for (int k = subCount - 1; k >= 1; k--)
                            stack[sp++] = new SubdivideTask { Ival = sub[k], Depth = MaxSubdivideDepth };
                        stack[sp++] = new SubdivideTask { Ival = sub[0], Depth = (byte)(task.Depth + 1) };
                    }
                    else
                    {
                        for (int k = 0; k < subCount; k++)
                        {
                            if (dstCount < MaxIntervalsPerChannel)
                                dst[dstCount++] = sub[k];
                        }
                    }
                }
            }
        }

        private static bool FindRoot(
            in Conic o1,
            in Conic o2,
            in SampleData initS1,
            in SampleData initS2,
            int channel,
            byte initMinimum,
            out InterceptCandidate candidate)
        {
            RootTask* stack = stackalloc RootTask[MaxRootStack];
            int sp = 0;
            stack[sp++] = new RootTask { S1 = initS1, S2 = initS2, Minimum = initMinimum };

            while (sp > 0)
            {
                RootTask task = stack[--sp];
                SampleData s1 = task.S1;
                SampleData s2 = task.S2;
                double v1 = s1.V;
                double v2 = s2.V;
                if (v2 < v1)
                    v2 += ConicMath.TwoPI;

                int guard = 0;
                bool branched = false;
                SampleData sm = default;
                while (guard < 64)
                {
                    double vm = (v1 + v2) * 0.5;
                    sm = EvaluateSample(in o1, in o2, vm);
                    if (sm.Valid == 0)
                    {
                        SampleData edge1 = FindRegionEdge(in o1, in o2, v1, vm);
                        SampleData edge2 = FindRegionEdge(in o1, in o2, vm, v2);
                        bool r2 = HasRootBetween(in edge2, in s2, channel, out byte min2);
                        bool r1 = HasRootBetween(in s1, in edge1, channel, out byte min1);
                        if (r2 && sp < MaxRootStack)
                            stack[sp++] = new RootTask { S1 = edge2, S2 = s2, Minimum = min2 };
                        if (r1 && sp < MaxRootStack)
                            stack[sp++] = new RootTask { S1 = s1, S2 = edge1, Minimum = min1 };
                        branched = true;
                        break;
                    }

                    double dot1 = channel == 0 ? sm.Dot1_0 : sm.Dot1_1;
                    double tanDot = channel == 0 ? sm.TanDot_0 : sm.TanDot_1;
                    double f = dot1 * tanDot;

                    if (v2 - v1 < RootEpsilon || f == 0.0 || vm == v1 || vm == v2)
                        break;

                    if (f < 0.0)
                    {
                        if (task.Minimum != 0) { s1 = sm; v1 = vm; }
                        else { s2 = sm; v2 = vm; }
                    }
                    else if (f > 0.0)
                    {
                        if (task.Minimum != 0) { s2 = sm; v2 = vm; }
                        else { s1 = sm; v1 = vm; }
                    }
                    guard++;
                }

                if (!branched)
                {
                    candidate.Vp = sm.V;
                    candidate.SrcP = sm.SrcP;
                    candidate.TgtP = channel == 0 ? sm.Tgt1P : sm.Tgt2P;
                    candidate.Minimum = task.Minimum;
                    return true;
                }
            }

            candidate = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Align16(int offset) => (offset + 15) & ~15;

        /// <summary>
        /// Exact unmanaged port of <c>Orbit._FindClosestPoints</c>.
        /// Pass a reusable 64 KB <paramref name="scratch64KB"/> buffer to avoid per-call stack zeroing.
        /// </summary>
        public static void FindClosestPoints(
            in ConicOrbitData p,
            in ConicOrbitData s,
            ref ClosestPointsResult res,
            byte* scratch64KB = null)
        {
            if (scratch64KB != null)
            {
                FindClosestPointsWithSlab(in p, in s, ref res, scratch64KB);
                return;
            }
            byte* localSlab = stackalloc byte[BurstScratchSizes.TargetingScratchBytes];
            FindClosestPointsWithSlab(in p, in s, ref res, localSlab);
        }

        private static void FindClosestPointsWithSlab(
            in ConicOrbitData p,
            in ConicOrbitData s,
            ref ClosestPointsResult res,
            byte* slab)
        {
            int off = 0;
            SampleData* samples = (SampleData*)(slab + off);
            off = Align16(off + sizeof(SampleData) * MaxSamples);

            IntervalData* raw0 = (IntervalData*)(slab + off);
            off = Align16(off + sizeof(IntervalData) * MaxIntervalsPerChannel);

            IntervalData* raw1 = (IntervalData*)(slab + off);
            off = Align16(off + sizeof(IntervalData) * MaxIntervalsPerChannel);

            IntervalData* sub0 = (IntervalData*)(slab + off);
            off = Align16(off + sizeof(IntervalData) * MaxIntervalsPerChannel);

            IntervalData* sub1 = (IntervalData*)(slab + off);
            off = Align16(off + sizeof(IntervalData) * MaxIntervalsPerChannel);

            InterceptCandidate* candidates = (InterceptCandidate*)(slab + off);

            Conic o1 = Conic.FromOrbit(in p);
            Conic o2 = Conic.FromOrbit(in s);

            int sampleCount = 0;
            int rawCount0 = 0;
            int rawCount1 = 0;

            int baseCount = DefaultSamples;
            int loopCount = o1.E >= 1.0 ? baseCount + 1 : baseCount;

            int ivalStartIdx = -1;
            int firstValidIdx = -1;
            int firstSampleIdx = -1;
            int prevSampleIdx = -1;

            for (int i = 0; i < loopCount; i++)
            {
                double v = (double)(2 * i - baseCount) * o1.MaxV / (double)baseCount;
                int curIdx = AppendSample(samples, ref sampleCount, EvaluateSample(in o1, in o2, v));
                bool curValid = samples[curIdx].Valid != 0;
                int ivalEndIdx = -1;

                if (curValid)
                {
                    if (firstValidIdx < 0)
                        firstValidIdx = curIdx;

                    if (prevSampleIdx >= 0 && (samples[prevSampleIdx].Valid != 0) != curValid)
                    {
                        int edgeIdx = AppendSample(samples, ref sampleCount, FindRegionEdge(in o1, in o2, samples[prevSampleIdx].V, v));
                        if (ivalStartIdx >= 0)
                            AppendIntervalPair(samples, raw0, ref rawCount0, raw1, ref rawCount1, ivalStartIdx, edgeIdx);
                        ivalStartIdx = edgeIdx;
                    }
                    ivalEndIdx = curIdx;
                }
                else
                {
                    if (prevSampleIdx >= 0 && (samples[prevSampleIdx].Valid != 0) != curValid)
                    {
                        int edgeIdx = AppendSample(samples, ref sampleCount, FindRegionEdge(in o1, in o2, samples[prevSampleIdx].V, v));
                        if (ivalStartIdx >= 0)
                            AppendIntervalPair(samples, raw0, ref rawCount0, raw1, ref rawCount1, ivalStartIdx, edgeIdx);
                        ivalStartIdx = edgeIdx;
                    }
                }

                if (ivalStartIdx >= 0 && ivalEndIdx >= 0)
                    AppendIntervalPair(samples, raw0, ref rawCount0, raw1, ref rawCount1, ivalStartIdx, ivalEndIdx);

                if (ivalEndIdx >= 0)
                    ivalStartIdx = ivalEndIdx;

                prevSampleIdx = curIdx;
                if (i == 0)
                    firstSampleIdx = curIdx;
            }

            if (o1.E < 1.0 && prevSampleIdx >= 0 && firstSampleIdx >= 0)
            {
                bool prevV = samples[prevSampleIdx].Valid != 0;
                bool firstV = samples[firstSampleIdx].Valid != 0;
                if (prevV != firstV)
                {
                    int edgeIdx = AppendSample(samples, ref sampleCount, FindRegionEdge(in o1, in o2, samples[prevSampleIdx].V, samples[firstSampleIdx].V));
                    if (ivalStartIdx >= 0)
                        AppendIntervalPair(samples, raw0, ref rawCount0, raw1, ref rawCount1, ivalStartIdx, edgeIdx);
                    ivalStartIdx = edgeIdx;
                }
                if (ivalStartIdx >= 0 && firstValidIdx >= 0)
                    AppendIntervalPair(samples, raw0, ref rawCount0, raw1, ref rawCount1, ivalStartIdx, firstValidIdx);
            }

            if (rawCount0 == 0)
            {
                res.NumClosePoints = 0;
                return;
            }

            int subCount0 = 0;
            int subCount1 = 0;
            int first = 0;
            int last = rawCount0 - 1;
            int mid1 = rawCount0 / 2 - 1;
            int mid2 = mid1 + 1;

            if (rawCount0 < 4)
            {
                for (int i = 0; i < rawCount0; i++)
                {
                    sub0[subCount0++] = raw0[i];
                    sub1[subCount1++] = raw1[i];
                }
            }
            else
            {
                for (int ch = 0; ch < 2; ch++)
                {
                    IntervalData* srcCh = ch == 0 ? raw0 : raw1;
                    IntervalData* dstCh = ch == 0 ? sub0 : sub1;
                    int dstCount = 0;

                    AddCrossingSubdivisions(in o1, in o2, samples, ref sampleCount, dstCh, ref dstCount, srcCh[first], ch, false);
                    for (int i = first + 1; i < mid1; i++)
                    {
                        if (dstCount < MaxIntervalsPerChannel)
                            dstCh[dstCount++] = srcCh[i];
                    }
                    AddCrossingSubdivisions(in o1, in o2, samples, ref sampleCount, dstCh, ref dstCount, srcCh[mid1], ch, false);
                    AddCrossingSubdivisions(in o1, in o2, samples, ref sampleCount, dstCh, ref dstCount, srcCh[mid2], ch, true);
                    for (int i = mid2 + 1; i < last; i++)
                    {
                        if (dstCount < MaxIntervalsPerChannel)
                            dstCh[dstCount++] = srcCh[i];
                    }
                    AddCrossingSubdivisions(in o1, in o2, samples, ref sampleCount, dstCh, ref dstCount, srcCh[last], ch, true);

                    if (ch == 0)
                        subCount0 = dstCount;
                    else
                        subCount1 = dstCount;
                }
            }

            int candCount = 0;
            for (int ch = 0; ch < 2; ch++)
            {
                IntervalData* chArr = ch == 0 ? sub0 : sub1;
                int chCount = ch == 0 ? subCount0 : subCount1;
                for (int i = chCount - 1; i >= 0; i--)
                {
                    IntervalData iv = chArr[i];
                    if (iv.HasRoot == 0)
                        continue;

                    if (FindRoot(in o1, in o2, in samples[iv.S1], in samples[iv.S2], ch, iv.Minimum, out InterceptCandidate cand))
                    {
                        if (candCount < 64)
                            candidates[candCount++] = cand;
                    }
                }
            }

            int found = 0;
            int firstFoundIdx = -1;
            for (int i = candCount - 1; i >= 0; i--)
            {
                InterceptCandidate c = candidates[i];
                if (math.dot(c.TgtP, c.SrcP) <= 0.0)
                    continue;
                if (c.Minimum == 0)
                    continue;

                double vp = c.Vp;
                double vs = o2.TrueAnomaly(c.TgtP);
                double d = math.length(c.TgtP - c.SrcP);

                if (found == 0)
                {
                    found = 1;
                    res.FFp = vp;
                    res.FFs = vs;
                    res.CD = d;
                    firstFoundIdx = i;
                }
                else
                {
                    found = 2;
                    res.SFp = vp;
                    res.SFs = vs;
                    res.CCD = d;
                    break;
                }
            }

            if (found == 1 && firstFoundIdx >= 0)
            {
                res.SFp = res.FFp;
                res.SFs = res.FFs;
                res.CCD = res.CD;
            }

            res.NumClosePoints = found;
        }
    }
}
