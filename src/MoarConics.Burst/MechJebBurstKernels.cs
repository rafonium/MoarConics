using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AOT;
using Unity.Burst;
using Unity.Mathematics;

namespace MoarConics.Burst
{
    /// <summary>
    /// Burst LLVM-12 AVX2 kernels for Gooding's Lambert solver and MechJeb2's Porkchop
    /// transfer grid (<c>TransferCalculator</c> / <c>AllGraphTransferCalculator</c>).
    /// Zero hard dependency on MechJeb2; gracefully falls back to managed C# when Burst is unavailable.
    /// </summary>
    [BurstCompile]
    public static unsafe class MechJebBurstKernels
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void SolveGoodingDelegate(
            double mu,
            double3* r1,
            double3* v1,
            double3* r2,
            double tof,
            int nrev,
            byte bypass,
            GoodingResult* result);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ComputePorkchopRowDelegate(
            PorkchopGridParams* grid,
            int dateIndex,
            int durationCount,
            double* outRow);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void SolveLambertNodeDelegate(
            LambertNodeRequest* req,
            LambertNodeResult* result);

        private static bool initialized;
        private static readonly object initLock = new object();
        private static bool burstActive;

        private static FunctionPointer<SolveGoodingDelegate> solveGoodingFn;
        private static FunctionPointer<ComputePorkchopRowDelegate> computePorkchopRowFn;
        private static FunctionPointer<SolveLambertNodeDelegate> solveLambertNodeFn;

        public static bool IsBurstActive
        {
            get
            {
                EnsureInitialized();
                return burstActive;
            }
        }

        public static void ForceReinitialize()
        {
            lock (initLock)
            {
                initialized = false;
                burstActive = false;
            }
            EnsureInitialized();
        }

        private static void EnsureInitialized()
        {
            if (initialized)
                return;
            lock (initLock)
            {
                if (initialized)
                    return;
                try
                {
                    if (BurstCompiler.IsEnabled)
                    {
                        solveGoodingFn = BurstCompiler.CompileFunctionPointer<SolveGoodingDelegate>(SolveGoodingImpl);
                        computePorkchopRowFn = BurstCompiler.CompileFunctionPointer<ComputePorkchopRowDelegate>(ComputePorkchopRowImpl);
                        solveLambertNodeFn = BurstCompiler.CompileFunctionPointer<SolveLambertNodeDelegate>(SolveLambertNodeImpl);
                        burstActive = solveGoodingFn.IsCreated && computePorkchopRowFn.IsCreated && solveLambertNodeFn.IsCreated;
                    }
                }
                catch
                {
                    burstActive = false;
                }
                initialized = true;
            }
        }

        public static GoodingResult SolveGooding(double mu, double3 r1, double3 v1, double3 r2, double tof, int nrev, bool bypass)
        {
            EnsureInitialized();
            GoodingResult res = default;
            byte bp = bypass ? (byte)1 : (byte)0;
            if (burstActive)
                solveGoodingFn.Invoke(mu, &r1, &v1, &r2, tof, nrev, bp, &res);
            else
                SolveGoodingImpl(mu, &r1, &v1, &r2, tof, nrev, bp, &res);
            return res;
        }

        public static void ComputePorkchopRow(in PorkchopGridParams grid, int dateIndex, int durationCount, double* outRow)
        {
            EnsureInitialized();
            PorkchopGridParams lg = grid;
            if (burstActive)
                computePorkchopRowFn.Invoke(&lg, dateIndex, durationCount, outRow);
            else
                ComputePorkchopRowImpl(&lg, dateIndex, durationCount, outRow);
        }

        public static void SolveLambertNode(in LambertNodeRequest req, out LambertNodeResult result)
        {
            EnsureInitialized();
            LambertNodeRequest lr = req;
            LambertNodeResult lo = default;
            if (burstActive)
                solveLambertNodeFn.Invoke(&lr, &lo);
            else
                SolveLambertNodeImpl(&lr, &lo);
            result = lo;
        }

        // ==================== BURST ENTRY POINTS ====================

        [BurstCompile]
        [MonoPInvokeCallback(typeof(SolveGoodingDelegate))]
        private static void SolveGoodingImpl(
            double mu,
            double3* r1,
            double3* v1,
            double3* r2,
            double tof,
            int nrev,
            byte bypass,
            GoodingResult* result)
        {
            *result = SolveGoodingCore(mu, *r1, *v1, *r2, tof, nrev, bypass != 0);
        }

        [BurstCompile]
        [MonoPInvokeCallback(typeof(ComputePorkchopRowDelegate))]
        private static void ComputePorkchopRowImpl(
            PorkchopGridParams* grid,
            int dateIndex,
            int durationCount,
            double* outRow)
        {
            ComputePorkchopRowCore(in *grid, dateIndex, durationCount, outRow);
        }

        [BurstCompile]
        [MonoPInvokeCallback(typeof(SolveLambertNodeDelegate))]
        private static void SolveLambertNodeImpl(
            LambertNodeRequest* req,
            LambertNodeResult* result)
        {
            SolveLambertNodeCore(in *req, out *result);
        }

        // ==================== GOODING LAMBERT SOLVER ====================

        private static GoodingResult SolveGoodingCore(
            double mu,
            double3 r1,
            double3 v1,
            double3 r2,
            double tof,
            int nrev,
            bool bypass)
        {
            GoodingResult res = default;
            if (tof == 0.0)
            {
                res.Status = -1;
                return res;
            }

            double3 hHat = ConicMath.SafeNormalize(math.cross(r1, v1));
            double3 r1Hat = ConicMath.SafeNormalize(r1);
            double3 r2Hat = ConicMath.SafeNormalize(r2);
            double3 planeNorm = ConicMath.SafeNormalize(math.cross(r1Hat, r2Hat));
            double theta = ConicMath.SafeAcos(math.dot(r1Hat, r2Hat));

            if (!bypass)
            {
                double ang = ConicMath.SafeAcos(math.dot(hHat, planeNorm));
                if (ang > ConicMath.HalfPI && tof > 0.0)
                {
                    theta = ConicMath.TwoPI - theta;
                    planeNorm = -planeNorm;
                }
                if (ang < ConicMath.HalfPI && tof < 0.0)
                {
                    theta = ConicMath.TwoPI - theta;
                    planeNorm = -planeNorm;
                }
            }

            double3 t1Hat = ConicMath.SafeNormalize(math.cross(planeNorm, r1Hat));
            double3 t2Hat = ConicMath.SafeNormalize(math.cross(planeNorm, r2Hat));
            theta += ConicMath.TwoPI * (double)math.abs(nrev);

            VLamb(
                mu, math.length(r1), math.length(r2), theta, tof,
                out int n,
                out double vr11, out double vt11, out double vr12, out double vt12,
                out double vr21, out double vt21, out double vr22, out double vt22);

            if (nrev > 0)
            {
                if (n == -1)
                {
                    res.Status = -2;
                    return res;
                }
                if (n == 0)
                {
                    res.Status = -3;
                    return res;
                }
            }

            if (nrev > 0 && n > 1)
            {
                res.Vi = vr21 * r1Hat + vt21 * t1Hat;
                res.Vf = vr22 * r2Hat + vt22 * t2Hat;
            }
            else
            {
                res.Vi = vr11 * r1Hat + vt11 * t1Hat;
                res.Vf = vr12 * r2Hat + vt12 * t2Hat;
            }
            res.Status = 0;
            return res;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void VLamb(
            double gm,
            double r1,
            double r2,
            double th,
            double tdelt,
            out int n,
            out double vr11,
            out double vt11,
            out double vr12,
            out double vt12,
            out double vr21,
            out double vt21,
            out double vr22,
            out double vt22)
        {
            vr11 = vt11 = vr12 = vt12 = 0.0;
            vr21 = vt21 = vr22 = vt22 = 0.0;

            int m = (int)math.floor(th / ConicMath.TwoPI);
            double thr2 = th * 0.5 - (double)m * ConicMath.PI;
            double dr = r1 - r2;
            double r1r2 = r1 * r2;
            double sinThr2 = math.sin(thr2);
            double r1r2th = 4.0 * r1r2 * (sinThr2 * sinThr2);
            double csq = dr * dr + r1r2th;
            double c = math.sqrt(csq);
            double s = (r1 + r2 + c) * 0.5;
            double gms = math.sqrt(gm * s * 0.5);
            double qsqfm1 = c / s;
            double q = math.sqrt(r1r2) * math.cos(thr2) / s;

            double rho;
            double sig;
            if (c != 0.0)
            {
                rho = dr / c;
                sig = r1r2th / csq;
            }
            else
            {
                rho = 0.0;
                sig = 1.0;
            }

            double t = 4.0 * gms * tdelt / (s * s);
            XLamb(m, q, qsqfm1, t, out n, out double x1, out double x2);

            double sqrtSig = math.sqrt(sig);
            for (int i = 1; i <= n; i++)
            {
                double x = i == 1 ? x1 : x2;
                TLamb(m, q, qsqfm1, x, -1, out _, out double qzminx, out double qzplx, out double zplqx);
                double vt2 = gms * zplqx * sqrtSig;
                double vr1 = gms * (qzminx - qzplx * rho) / r1;
                double vt1 = vt2 / r1;
                double vr2 = -gms * (qzminx + qzplx * rho) / r2;
                vt2 /= r2;

                if (i == 1)
                {
                    vr11 = vr1;
                    vt11 = vt1;
                    vr12 = vr2;
                    vt12 = vt2;
                }
                else
                {
                    vr21 = vr1;
                    vt21 = vt1;
                    vr22 = vr2;
                    vt22 = vt2;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void XLamb(int m, double q, double qsqfm1, double tin, out int n, out double x, out double xpl)
        {
            double thr2 = math.atan2(qsqfm1, 2.0 * q) / ConicMath.PI;
            double d2t = 0.0;
            double tmin = 0.0;
            double tdiffm = 0.0;
            double xm = 0.0;
            x = 0.0;
            xpl = 0.0;

            if (m == 0)
            {
                n = 1;
                TLamb(m, q, qsqfm1, 0.0, 0, out double t0, out _, out _, out _);
                double tdiff = tin - t0;
                if (tdiff <= 0.0)
                {
                    x = t0 * tdiff / (-4.0 * tin);
                }
                else
                {
                    x = -tdiff / (tdiff + 4.0);
                    double w = x + 1.7 * math.sqrt(2.0 * (1.0 - thr2));
                    if (w < 0.0)
                        x -= math.sqrt(math.pow(-w, 0.125)) * (x + math.sqrt(tdiff / (tdiff + 1.5 * t0)));
                    w = 4.0 / (4.0 + tdiff);
                    x *= 1.0 + x * (0.5 * w - 0.03 * x * math.sqrt(w));
                }

                RefineX(m, q, qsqfm1, tin, ref x);
                return;
            }

            xm = 1.0 / (1.5 * ((double)m + 0.5) * ConicMath.PI);
            if (thr2 < 0.5)
                xm = math.pow(2.0 * thr2, 0.125) * xm;
            if (thr2 > 0.5)
                xm = (2.0 - math.pow(2.0 - 2.0 * thr2, 0.125)) * xm;

            double d2 = 0.0;
            for (int iter = 1; ; iter++)
            {
                if (iter > 12)
                {
                    n = -1;
                    return;
                }
                TLamb(m, q, qsqfm1, xm, 3, out tmin, out double dt, out d2, out double d3);
                if (d2 == 0.0)
                    break;
                double xmOld = xm;
                xm -= dt * d2 / (d2 * d2 - dt * d3 * 0.5);
                if (math.abs(xmOld / xm - 1.0) <= 3e-7)
                    break;
            }

            tdiffm = tin - tmin;
            if (tdiffm < 0.0)
            {
                n = 0;
                return;
            }
            if (tdiffm == 0.0)
            {
                x = xm;
                n = 1;
                return;
            }

            n = 3;
            if (d2 == 0.0)
                d2 = 6.0 * (double)m * ConicMath.PI;

            double oneMinusXm = 1.0 - xm;
            x = math.sqrt(tdiffm / (d2 * 0.5 + tdiffm / (oneMinusXm * oneMinusXm)));
            double w1 = xm + x;
            double oneMinusW1 = 1.0 - w1;
            w1 = w1 * 4.0 / (4.0 + tdiffm) + oneMinusW1 * oneMinusW1;
            x = x * (1.0 - (1.0 + (double)m + (thr2 - 0.5)) / (1.0 + 0.15 * (double)m) * x * (0.5 * w1 + 0.03 * x * math.sqrt(w1))) + xm;
            d2t = d2 * 0.5;

            if (x >= 1.0)
            {
                n = 1;
            }
            else
            {
                RefineX(m, q, qsqfm1, tin, ref x);
                n = 2;
                xpl = x;
            }

            // Second branch
            TLamb(m, q, qsqfm1, 0.0, 0, out double t0b, out _, out _, out _);
            double t0m = t0b - tmin;
            double tdiffb = tin - t0b;
            if (tdiffb <= 0.0)
            {
                x = xm - math.sqrt(tdiffm / (d2t - tdiffm * (d2t / t0m - 1.0 / (xm * xm))));
            }
            else
            {
                x = -tdiffb / (tdiffb + 4.0);
                double w2 = x + 1.7 * math.sqrt(2.0 * (1.0 - thr2));
                if (w2 < 0.0)
                    x -= math.sqrt(math.pow(-w2, 0.125)) * (x + math.sqrt(tdiffb / (tdiffb + 1.5 * t0b)));
                w2 = 4.0 / (4.0 + tdiffb);
                x *= 1.0 + (1.0 + (double)m + 0.24 * (thr2 - 0.5)) / (1.0 + 0.15 * (double)m) * x * (0.5 * w2 + 0.03 * x * math.sqrt(w2));
                if (x <= -1.0)
                {
                    n--;
                    if (n == 1)
                        x = xpl;
                }
            }

            RefineX(m, q, qsqfm1, tin, ref x);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void RefineX(int m, double q, double qsqfm1, double tin, ref double x)
        {
            for (int i = 0; i < 3; i++)
            {
                TLamb(m, q, qsqfm1, x, 2, out double t, out double dt, out double d2t, out _);
                t = tin - t;
                if (dt != 0.0)
                    x += t * dt / (dt * dt + t * d2t * 0.5);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void TLamb(
            int m,
            double q,
            double qsqfm1,
            double x,
            int n,
            out double t,
            out double dt,
            out double d2t,
            out double d3t)
        {
            bool lm1 = n == -1;
            bool l1 = n >= 1;
            bool l2 = n >= 2;
            bool l3 = n == 3;

            double qsq = q * q;
            double xsq = x * x;
            double u = (1.0 - x) * (1.0 + x);
            t = 0.0;
            dt = 0.0;
            d2t = 0.0;
            d3t = 0.0;

            if (lm1 || m > 0 || x < 0.0 || math.abs(u) > 0.4)
            {
                double y = math.sqrt(math.abs(u));
                double z = math.sqrt(qsqfm1 + qsq * xsq);
                double qx = q * x;
                double a = 0.0;
                double b = 0.0;
                double aa = 0.0;
                double bb = 0.0;

                if (qx <= 0.0)
                {
                    a = z - qx;
                    b = q * z - x;
                }
                if (qx < 0.0 && lm1)
                {
                    aa = qsqfm1 / a;
                    bb = qsqfm1 * (qsq * u - xsq) / b;
                }
                if ((qx == 0.0 && lm1) || qx > 0.0)
                {
                    aa = z + qx;
                    bb = q * z + x;
                }
                if (qx > 0.0)
                {
                    a = qsqfm1 / aa;
                    b = qsqfm1 * (qsq * u - xsq) / bb;
                }

                if (!lm1)
                {
                    double g = qx * u >= 0.0
                        ? x * z + q * u
                        : (xsq - qsq * u) / (x * z - q * u);
                    double f = a * y;
                    if (x <= 1.0)
                    {
                        t = (double)m * ConicMath.PI + math.atan2(f, g);
                    }
                    else if (f > 0.4)
                    {
                        t = math.log(f + g);
                    }
                    else
                    {
                        double fg1 = f / (g + 1.0);
                        double term = 2.0 * fg1;
                        double fg1sq = fg1 * fg1;
                        t = term;
                        double twoi1 = 1.0;
                        double told;
                        int guard = 0;
                        do
                        {
                            twoi1 += 2.0;
                            term *= fg1sq;
                            told = t;
                            t += term / twoi1;
                            guard++;
                        }
                        while (t != told && guard < 256);
                    }

                    t = 2.0 * (t / y + b) / u;
                    if (l1 && z != 0.0)
                    {
                        double qz = q / z;
                        double qz2 = qz * qz;
                        qz *= qz2;
                        dt = (3.0 * x * t - 4.0 * (a + qx * qsqfm1) / z) / u;
                        if (l2)
                            d2t = (3.0 * t + 5.0 * x * dt + 4.0 * qz * qsqfm1) / u;
                        if (l3)
                            d3t = (8.0 * dt + 7.0 * x * d2t - 12.0 * qz * qz2 * x * qsqfm1) / u;
                    }
                }
                else
                {
                    dt = b;
                    d2t = bb;
                    d3t = aa;
                }
            }
            else
            {
                double u0i = 1.0;
                double u1i = l1 ? 1.0 : 0.0;
                double u2i = l2 ? 1.0 : 0.0;
                double u3i = l3 ? 1.0 : 0.0;
                double term = 4.0;
                double tq = q * qsqfm1;
                int i = 0;
                double tqsum = q < 0.5 ? (1.0 - q * qsq) : ((1.0 / (1.0 + q) + q) * qsqfm1);
                double ttmold = term / 3.0;
                t = ttmold * tqsum;
                double told;
                int guard = 0;
                do
                {
                    i++;
                    int p = i;
                    u0i *= u;
                    if (l1 && i > 1)
                        u1i *= u;
                    if (l2 && i > 2)
                        u2i *= u;
                    if (l3 && i > 3)
                        u3i *= u;
                    term = term * ((double)p - 0.5) / (double)p;
                    tq *= qsq;
                    tqsum += tq;
                    told = t;
                    double tterm = term / (2.0 * (double)p + 3.0);
                    double tqterm = tterm * tqsum;
                    t -= u0i * ((1.5 * (double)p + 0.25) * tqterm / ((double)(p * p) - 0.25) - ttmold * tq);
                    ttmold = tterm;
                    tqterm *= (double)p;
                    if (l1)
                        dt += tqterm * u1i;
                    if (l2)
                        d2t += tqterm * u2i * ((double)p - 1.0);
                    if (l3)
                        d3t += tqterm * u3i * ((double)p - 1.0) * ((double)p - 2.0);
                    guard++;
                }
                while ((i < n || t != told) && guard < 256);

                if (l3)
                    d3t = 8.0 * x * (1.5 * d2t - xsq * d3t);
                if (l2)
                    d2t = 2.0 * (2.0 * xsq * d2t - dt);
                if (l1)
                    dt = -2.0 * x * dt;
                t /= xsq;
            }
        }

        // ==================== PORKCHOP BATCH ROW SOLVER ====================

        private struct ParkingOrbitPrecomp
        {
            public double Mu;
            public double E0;
            public double P0;
            public double3 H0;
            public double3 H0Hat;
            public double3 Rp0Hat;
            public double3 Q0Hat;
            public byte Valid;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double3 RotateAngleAxis(double angleRad, double3 axis, double3 v)
        {
            double3 u = ConicMath.SafeNormalize(axis);
            double half = angleRad * 0.5;
            double s = math.sin(half);
            double qx = u.x * s;
            double qy = u.y * s;
            double qz = u.z * s;
            double qw = math.cos(half);

            double x2 = qx * 2.0;
            double y2 = qy * 2.0;
            double z2 = qz * 2.0;
            double xx = qx * x2;
            double yy = qy * y2;
            double zz = qz * z2;
            double xy = qx * y2;
            double xz = qx * z2;
            double yz = qy * z2;
            double wx = qw * x2;
            double wy = qw * y2;
            double wz = qw * z2;

            return new double3(
                (1.0 - (yy + zz)) * v.x + (xy - wz) * v.y + (xz + wy) * v.z,
                (xy + wz) * v.x + (1.0 - (xx + zz)) * v.y + (yz - wx) * v.z,
                (xz - wy) * v.x + (yz + wx) * v.y + (1.0 - (xx + yy)) * v.z);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double EvalSingleImpulseBurnDeltaV(
            in ParkingOrbitPrecomp pk,
            double3 vInfHat,
            double aHyp,
            double3 baseV6,
            double hDotVInf,
            double rot)
        {
            double3 v6 = baseV6;
            double3 rHat;
            if (math.abs(hDotVInf) > 2.22044604925031e-16)
            {
                v6 = RotateAngleAxis(-rot, vInfHat, v6);
                rHat = ConicMath.SignDouble(hDotVInf) * ConicMath.SafeNormalize(math.cross(pk.H0Hat, v6));
            }
            else
            {
                rHat = ConicMath.SafeNormalize(math.cross(vInfHat, v6));
                rHat = RotateAngleAxis(-rot, pk.H0Hat, rHat);
            }

            double nu0 = ConicMath.SignDouble(math.dot(pk.H0Hat, math.cross(pk.Rp0Hat, rHat)))
                       * ConicMath.SafeAcos(math.dot(pk.Rp0Hat, rHat));
            double rMag = pk.P0 / (1.0 + pk.E0 * math.cos(nu0));

            double c1 = -aHyp / rMag;
            double eta = ConicMath.SafeAcos(math.dot(rHat, vInfHat));
            double sinEta = math.sin(eta);
            double sin2Eta = sinEta * sinEta;
            double cosEta = math.cos(eta);

            double inner = math.max(0.0, sin2Eta + 4.0 * c1 * (1.0 - cosEta));
            double outer = math.max(0.0, sin2Eta + 2.0 * c1 * c1 + 2.0 * c1 * (1.0 - cosEta) + sinEta * math.sqrt(inner));
            double eHyp = math.max(math.sqrt(outer) / (1.4142135623730951 * c1), 1.0000000000000002);
            double pHyp = aHyp * (1.0 - eHyp * eHyp);

            double nuHyp = ConicMath.SafeAcos(-1.0 / eHyp * cosEta + math.sqrt(eHyp * eHyp - 1.0) / eHyp * sinEta);
            double turn = 2.0 * math.asin(1.0 / eHyp);

            double3 v9 = math.cos(turn) * vInfHat + math.sin(turn) * math.cross(vInfHat, v6);
            double3 v10 = ConicMath.SafeNormalize(v9 - vInfHat);
            double3 v11 = ConicMath.SafeNormalize(v9 + vInfHat);

            double3 vPos = math.sqrt(pk.Mu / pHyp) * (-math.sin(nuHyp) * v10 + (eHyp + math.cos(nuHyp)) * v11);
            double3 vNeg = math.sqrt(pk.Mu / pk.P0) * (-math.sin(nu0) * pk.Rp0Hat + (pk.E0 + math.cos(nu0)) * pk.Q0Hat);

            return math.length(vPos - vNeg);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double FindOptimalBurnRotation(
            in ParkingOrbitPrecomp pk,
            double3 vInfHat,
            double aHyp,
            double3 baseV6,
            double hDotVInf,
            out double bestDv)
        {
            // Global 16-sample coarse bracket over [-pi, +pi] guarantees we NEVER fall into
            // a wrong-branch / retrograde local minimum (rot is strictly 2*pi periodic).
            const int coarseSamples = 16;
            const double step = ConicMath.TwoPI / coarseSamples;
            double bestRot = 0.0;
            bestDv = double.PositiveInfinity;

            for (int i = 0; i < coarseSamples; i++)
            {
                double r = -ConicMath.PI + (i + 0.5) * step;
                double dv = EvalSingleImpulseBurnDeltaV(in pk, vInfHat, aHyp, baseV6, hDotVInf, r);
                if (dv < bestDv)
                {
                    bestDv = dv;
                    bestRot = r;
                }
            }

            // Brent refinement inside [bestRot - step, bestRot + step]
            const double cGolden = 0.38196601125010515;
            const double sqrtEps = 1.4901006677402705e-8;
            const double rtol = 1e-7;
            const int maxIter = 35;

            double a = bestRot - step;
            double b = bestRot + step;
            double x = bestRot;
            double w = x;
            double v = x;
            double fx = bestDv;
            double fw = fx;
            double fv = fx;
            double d = 0.0;
            double e = 0.0;

            for (int iter = 0; iter < maxIter; iter++)
            {
                double xm = 0.5 * (a + b);
                double tol1 = sqrtEps * math.abs(x) + rtol;
                double tol2 = 2.0 * tol1;
                if (math.abs(x - xm) <= tol2 - 0.5 * (b - a))
                    break;

                double p = 0.0;
                double q = 0.0;
                double r = 0.0;
                if (tol1 < math.abs(e))
                {
                    r = (x - w) * (fx - fv);
                    q = (x - v) * (fx - fw);
                    p = (x - v) * q - (x - w) * r;
                    q = 2.0 * (q - r);
                    if (q > 0.0)
                        p = -p;
                    q = math.abs(q);
                    r = e;
                    e = d;
                }

                double u;
                if (math.abs(p) < math.abs(0.5 * q * r) && q * (a - x) < p && p < q * (b - x))
                {
                    d = p / q;
                    u = x + d;
                    if (u - a < tol2 || b - u < tol2)
                        d = x < xm ? tol1 : -tol1;
                }
                else
                {
                    e = x < xm ? (b - x) : (a - x);
                    d = cGolden * e;
                }

                u = tol1 <= math.abs(d) ? (x + d) : (d > 0.0 ? (x + tol1) : (x - tol1));
                double fu = EvalSingleImpulseBurnDeltaV(in pk, vInfHat, aHyp, baseV6, hDotVInf, u);

                if (fu <= fx)
                {
                    if (u < x) b = x; else a = x;
                    v = w; fv = fw;
                    w = x; fw = fx;
                    x = u; fx = fu;
                }
                else
                {
                    if (u < x) a = u; else b = u;
                    if (fu <= fw || w == x)
                    {
                        v = w; fv = fw;
                        w = u; fw = fu;
                    }
                    else if (fu <= fv || v == x || v == w)
                    {
                        v = u; fv = fu;
                    }
                }
            }

            bestDv = fx;
            return x;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double SolveSingleImpulseHyperbolicBurnMinDv(in ParkingOrbitPrecomp pk, double3 vInf)
        {
            double vInfSq = math.lengthsq(vInf);
            if (pk.Valid == 0 || vInfSq <= 0.0 || !math.isfinite(vInfSq))
                return double.PositiveInfinity;

            double aHyp = -pk.Mu / vInfSq;
            double3 vInfHat = vInf * math.rsqrt(vInfSq);
            double hDotVInf = math.dot(pk.H0Hat, vInfHat);

            double3 baseV6 = math.abs(hDotVInf) != 1.0
                ? ConicMath.SafeNormalize(math.cross(vInfHat, math.cross(pk.H0Hat, vInfHat)))
                : ConicMath.SafeNormalize(math.cross(pk.Rp0Hat, vInfHat));

            FindOptimalBurnRotation(in pk, vInfHat, aHyp, baseV6, hDotVInf, out double bestDv);
            return bestDv;
        }

        private static void ComputePorkchopRowCore(
            in PorkchopGridParams g,
            int dateIndex,
            int durationCount,
            double* outRow)
        {
            double t0 = g.MinDepartureTime + (double)dateIndex * (g.MaxDepartureTime - g.MinDepartureTime) / (double)g.DateSamples;
            if (math.isinf(t0) || durationCount <= 0)
                return;

            // Hoist all t0-dependent state vectors & parking orbit geometry ONCE per date row!
            ConicMath.GetLocalPosVelAtUT(in g.OriginBodyOrbit, in g.Zup, t0, out double3 r1, out double3 v1);
            ConicMath.GetLocalPosVelAtUT(in g.OriginParkingOrbit, in g.Zup, t0, out double3 r0, out double3 v0);

            ParkingOrbitPrecomp pk = default;
            pk.Mu = g.OriginBodyGravParameter;
            double r0Mag = math.length(r0);
            double v0Sq = math.lengthsq(v0);
            pk.H0 = math.cross(r0, v0);
            double h0Mag = math.length(pk.H0);
            if (r0Mag > 0.0 && h0Mag > 0.0)
            {
                double a0 = 1.0 / (2.0 / r0Mag - v0Sq / pk.Mu);
                pk.H0Hat = pk.H0 / h0Mag;
                double3 eVec = math.cross(v0, pk.H0) / pk.Mu - r0 / r0Mag;
                pk.E0 = math.length(eVec);
                if (pk.E0 < 1.0)
                {
                    pk.P0 = a0 * (1.0 - pk.E0 * pk.E0);
                    pk.Rp0Hat = math.abs(pk.E0) > 1e-14 ? (eVec / pk.E0) : (r0 / r0Mag);
                    pk.Q0Hat = ConicMath.SafeNormalize(math.cross(pk.H0, pk.Rp0Hat));
                    pk.Valid = 1;
                }
            }

            double dtScale = (g.MaxTransferTime - g.MinTransferTime) / (double)g.MaxDurationSamples;
            bool includeCapture = g.IncludeCaptureBurn != 0;

            for (int i = 0; i < durationCount; i++)
            {
                double dt = g.MinTransferTime + (double)i * dtScale;
                double tArr = t0 + dt;
                ConicMath.GetLocalPosVelAtUT(in g.DestinationOrbit, in g.Zup, tArr, out double3 r2, out double3 v2);

                GoodingResult lam = SolveGoodingCore(g.ParentGravParameter, r1, v1, r2, dt, 0, false);
                double3 vDep = lam.Status == 0 ? lam.Vi : v1;
                double3 vArr = lam.Status == 0 ? lam.Vf : v2;

                double3 exitDV = vDep - v1;
                double3 captureDV = v2 - vArr;

                double burnDv = SolveSingleImpulseHyperbolicBurnMinDv(in pk, exitDV);
                if (includeCapture)
                    burnDv += math.length(captureDV);

                outRow[i] = burnDv;
            }
        }

        // ==================== REAL-TIME INTERACTIVE LAMBERT NODE ====================

        private static bool EvalSingleImpulseBurnFull(
            in ParkingOrbitPrecomp pk,
            double3 r0,
            double a0,
            double3 vInf,
            double rot,
            out double3 vNeg,
            out double3 vPos,
            out double3 rBurn,
            out double dtBurn)
        {
            vNeg = vPos = rBurn = double3.zero;
            dtBurn = 0.0;

            double vInfSq = math.lengthsq(vInf);
            if (pk.Valid == 0 || vInfSq <= 0.0)
                return false;

            double aHyp = -pk.Mu / vInfSq;
            double3 vInfHat = vInf * math.rsqrt(vInfSq);
            double hDotVInf = math.dot(pk.H0Hat, vInfHat);

            double3 v6 = math.abs(hDotVInf) != 1.0
                ? ConicMath.SafeNormalize(math.cross(vInfHat, math.cross(pk.H0Hat, vInfHat)))
                : ConicMath.SafeNormalize(math.cross(pk.Rp0Hat, vInfHat));

            double3 rHat;
            if (math.abs(hDotVInf) > 2.22044604925031e-16)
            {
                v6 = RotateAngleAxis(-rot, vInfHat, v6);
                rHat = ConicMath.SignDouble(hDotVInf) * ConicMath.SafeNormalize(math.cross(pk.H0Hat, v6));
            }
            else
            {
                rHat = ConicMath.SafeNormalize(math.cross(vInfHat, v6));
                rHat = RotateAngleAxis(-rot, pk.H0Hat, rHat);
            }

            double nuBurn = ConicMath.SignDouble(math.dot(pk.H0Hat, math.cross(pk.Rp0Hat, rHat)))
                          * ConicMath.SafeAcos(math.dot(pk.Rp0Hat, rHat));
            double rMag = pk.P0 / (1.0 + pk.E0 * math.cos(nuBurn));
            rBurn = rMag * rHat;

            double c1 = -aHyp / rMag;
            double eta = ConicMath.SafeAcos(math.dot(rHat, vInfHat));
            double sinEta = math.sin(eta);
            double sin2Eta = sinEta * sinEta;
            double cosEta = math.cos(eta);

            double inner = math.max(0.0, sin2Eta + 4.0 * c1 * (1.0 - cosEta));
            double outer = math.max(0.0, sin2Eta + 2.0 * c1 * c1 + 2.0 * c1 * (1.0 - cosEta) + sinEta * math.sqrt(inner));
            double eHyp = math.max(math.sqrt(outer) / (1.4142135623730951 * c1), 1.0000000000000002);
            double pHyp = aHyp * (1.0 - eHyp * eHyp);

            double nuHyp = ConicMath.SafeAcos(-1.0 / eHyp * cosEta + math.sqrt(eHyp * eHyp - 1.0) / eHyp * sinEta);
            double turn = 2.0 * math.asin(1.0 / eHyp);

            double3 v9 = math.cos(turn) * vInfHat + math.sin(turn) * math.cross(vInfHat, v6);
            double3 v10 = ConicMath.SafeNormalize(v9 - vInfHat);
            double3 v11 = ConicMath.SafeNormalize(v9 + vInfHat);

            vPos = math.sqrt(pk.Mu / pHyp) * (-math.sin(nuHyp) * v10 + (eHyp + math.cos(nuHyp)) * v11);
            vNeg = math.sqrt(pk.Mu / pk.P0) * (-math.sin(nuBurn) * pk.Rp0Hat + (pk.E0 + math.cos(nuBurn)) * pk.Q0Hat);

            double3 r0Hat = ConicMath.SafeNormalize(r0);
            double nu0 = ConicMath.SignDouble(math.dot(pk.H0Hat, math.cross(pk.Rp0Hat, r0Hat)))
                       * ConicMath.SafeAcos(math.dot(pk.Rp0Hat, r0Hat));
            double n0 = 1.0 / math.sqrt(a0 * a0 * a0 / pk.Mu);
            double s1MinusE2 = math.sqrt(1.0 - pk.E0 * pk.E0);
            double E0 = math.atan2(s1MinusE2 * math.sin(nu0), pk.E0 + math.cos(nu0));
            double Eburn = math.atan2(s1MinusE2 * math.sin(nuBurn), pk.E0 + math.cos(nuBurn));
            double M0 = E0 - pk.E0 * math.sin(E0);
            double Mburn = Eburn - pk.E0 * math.sin(Eburn);
            dtBurn = (Mburn - M0) / n0;
            if (dtBurn < 0.0)
                dtBurn += ConicMath.TwoPI / n0;

            return math.all(math.isfinite(vPos)) && math.all(math.isfinite(vNeg)) && math.isfinite(dtBurn);
        }

        private static void SolveLambertNodeCore(in LambertNodeRequest req, out LambertNodeResult res)
        {
            res = default;
            if (req.TimeOfFlight <= 1.0)
            {
                res.Status = -1;
                return;
            }

            double tDep = req.DepartureUT;
            double tArr = tDep + req.TimeOfFlight;

            if (req.Interplanetary == 0)
            {
                // Same-SOI direct rendezvous / intercept (e.g. LEO station, Moon transfer)
                ConicMath.GetOrbitFramePosVelAtUT(in req.OriginOrbit, tDep, out double3 r1, out double3 v1);
                ConicMath.GetOrbitFramePosVelAtUT(in req.TargetOrbit, tArr, out double3 r2, out double3 v2);

                GoodingResult lam = SolveGoodingCore(req.TransferMu, r1, v1, r2, req.TimeOfFlight, req.NumRevs, false);
                if (lam.Status != 0)
                {
                    res.Status = lam.Status;
                    return;
                }

                double3 dvWorld = lam.Vi - v1;
                double3 arrDv = v2 - lam.Vf;
                res.BurnDeltaV = ConicMath.OrbitFrameDvToNodeDv(r1, v1, dvWorld);
                res.ArrivalDeltaV = arrDv;
                res.BurnUT = tDep;
                res.ArrivalUT = tArr;
                res.DepartureDvMag = math.length(dvWorld);
                res.ArrivalDvMag = math.length(arrDv);
                res.Status = 0;
                return;
            }

            // Interplanetary transfer from parking orbit around OriginBody
            ConicMath.GetOrbitFramePosVelAtUT(in req.OriginBodyOrbit, tDep, out double3 rBody, out double3 vBody);
            ConicMath.GetOrbitFramePosVelAtUT(in req.TargetOrbit, tArr, out double3 rTgt, out double3 vTgt);

            GoodingResult lamIp = SolveGoodingCore(req.TransferMu, rBody, vBody, rTgt, req.TimeOfFlight, req.NumRevs, false);
            if (lamIp.Status != 0)
            {
                res.Status = lamIp.Status;
                return;
            }

            double3 vInf = lamIp.Vi - vBody;
            double3 capDv = vTgt - lamIp.Vf;

            ConicMath.GetOrbitFramePosVelAtUT(in req.OriginOrbit, tDep, out double3 r0, out double3 v0);
            double r0Mag = math.length(r0);
            double v0Sq = math.lengthsq(v0);
            double3 h0 = math.cross(r0, v0);
            double h0Mag = math.length(h0);
            if (r0Mag <= 0.0 || h0Mag <= 0.0)
            {
                res.Status = -4;
                return;
            }

            double a0 = 1.0 / (2.0 / r0Mag - v0Sq / req.OriginBodyMu);
            double3 h0Hat = h0 / h0Mag;
            double3 eVec = math.cross(v0, h0) / req.OriginBodyMu - r0 / r0Mag;
            double e0 = math.length(eVec);
            if (e0 >= 1.0)
            {
                res.Status = -5;
                return;
            }

            ParkingOrbitPrecomp pk = new ParkingOrbitPrecomp
            {
                Mu = req.OriginBodyMu,
                E0 = e0,
                P0 = a0 * (1.0 - e0 * e0),
                H0 = h0,
                H0Hat = h0Hat,
                Rp0Hat = math.abs(e0) > 1e-14 ? (eVec / e0) : (r0 / r0Mag),
                Q0Hat = ConicMath.SafeNormalize(math.cross(h0, math.abs(e0) > 1e-14 ? (eVec / e0) : (r0 / r0Mag))),
                Valid = 1
            };

            // Find globally optimal ejection rotation via [-pi, pi] coarse bracket + Brent polish
            double vInfSq = math.lengthsq(vInf);
            double aHyp = -pk.Mu / vInfSq;
            double3 vInfHat = vInf * math.rsqrt(vInfSq);
            double hDotVInf = math.dot(pk.H0Hat, vInfHat);
            double3 baseV6 = math.abs(hDotVInf) != 1.0
                ? ConicMath.SafeNormalize(math.cross(vInfHat, math.cross(pk.H0Hat, vInfHat)))
                : ConicMath.SafeNormalize(math.cross(pk.Rp0Hat, vInfHat));

            double bestRot = FindOptimalBurnRotation(in pk, vInfHat, aHyp, baseV6, hDotVInf, out _);

            if (!EvalSingleImpulseBurnFull(in pk, r0, a0, vInf, bestRot, out double3 vNeg, out double3 vPos, out double3 rBurn, out double dtBurn))
            {
                res.Status = -6;
                return;
            }

            double3 dvBurn = vPos - vNeg;
            res.BurnDeltaV = ConicMath.OrbitFrameDvToNodeDv(rBurn, vNeg, dvBurn);
            res.ArrivalDeltaV = capDv;
            res.BurnUT = tDep + dtBurn;
            res.ArrivalUT = tArr;
            res.DepartureDvMag = math.length(dvBurn);
            res.ArrivalDvMag = math.length(capDv);
            res.Status = 0;
        }
    }
}
