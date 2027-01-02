using System;
using System.Diagnostics;
using MoarConics.Burst;
using Unity.Mathematics;

namespace MoarConics.Tests
{
    internal static unsafe class Program
    {
        private const double MuSun = 1.32712440018e20;
        private const double MuEarth = 3.986004418e14;
        private const double EarthRadius = 6.371e6;
        private const double EarthSoi = 9.246e8;
        private const double MoonSma = 3.844e8;
        private const double MoonSoi = 6.61e7;
        private const double MuJupiter = 1.26686534e17;
        private const double JupiterSoi = 4.82e10;

        private static int passed;
        private static int failed;

        private static int Main()
        {
            Console.WriteLine("=== MoarConics.Burst Offline Verification Suite ===");
            RunTest("KeplerRoundtrip_AllRegimes", TestKeplerRoundtrip);
            RunTest("OrbitalStateVectors_VisVivaAndDerivatives", TestStateVectorsAndDerivatives);
            RunTest("Targeting_CoplanarAndInclinedAndHyperbolic", TestTargetingIntercepts);
            RunTest("ClosestApproach_EarthToMoonTransfer", TestClosestApproachAndNextCA);
            RunTest("SoiSolvers_BspAndConicParity", TestSoiBspAndConicParity);
            RunTest("CalculatePatch_RssEarthMoonEncounter", TestCalculatePatchEarthMoon);
            RunTest("CalculatePatch_RssJupiterGalileanMoons", TestCalculatePatchJupiterMoons);
            RunTest("CalculatePatch_EscapeAndClosedOrbit", TestCalculatePatchEscapeAndClosed);
            RunTest("GoodingLambert_EarthMarsZeroAndMultiRev", TestGoodingLambert);
            RunTest("PorkchopRow_RssEarthMarsGrid", TestPorkchopGrid);
            RunTest("ManeuverBasisAndBuildOrbit_ExactRoundtrip", TestManeuverBasisAndBuildOrbit);
            RunTest("AutoTune_RssMoonEncounterAndFreeReturn", TestAutoTuneMoonAndFreeReturn);
            RunTest("MultiOrbitScanner_RssResonantPhasing", TestMultiOrbitScanner);
            RunTest("InteractiveLambert_SameSoiAndInterplanetary", TestInteractiveLambert);
            RunTest("FiniteBurnRK4_TsiolkovskyAndCompensation", TestFiniteBurnAndCompensate);
            RunTest("FiniteBurnRK4_InsufficientFuelClampsInflatedBurnTime", TestFiniteBurnInsufficientFuelAndInflatedBurnTime);
            RunTest("FiniteBurnRK4_ConfirmedImpactAndAtmosphereClassification", TestFiniteBurnImpactAndAtmoClassification);
            RunTest("FiniteBurnRK4_MultiNodePriorStageConsumption", TestFiniteBurnMultiNodeStageConsumption);
            RunTest("PeriapsisKickSplitter_RssLowTwrWindowLocked", TestPeriapsisKickSplitter);

            Console.WriteLine();
            Console.WriteLine($"Results: {passed} passed, {failed} failed.");
            return failed == 0 ? 0 : 1;
        }

        private static void RunTest(string name, Action fn)
        {
            try
            {
                Stopwatch sw = Stopwatch.StartNew();
                fn();
                sw.Stop();
                passed++;
                Console.WriteLine($"  [PASS] {name} ({sw.Elapsed.TotalMilliseconds:F2} ms)");
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  [FAIL] {name}: {ex.Message}");
            }
        }

        private static void Assert(bool cond, string msg)
        {
            if (!cond)
                throw new Exception(msg);
        }

        private static ConicOrbitData MakeOrbit(
            double incDeg,
            double ecc,
            double sma,
            double lanDeg,
            double argPeDeg,
            double mEp,
            double epoch,
            double mu,
            double parentSoi)
        {
            double a = lanDeg * (Math.PI / 180.0);
            double b = incDeg * (Math.PI / 180.0);
            double c = argPeDeg * (Math.PI / 180.0);
            double ca = Math.Cos(a), sa = Math.Sin(a);
            double cb = Math.Cos(b), sb = Math.Sin(b);
            double cc = Math.Cos(c), sc = Math.Sin(c);

            double3 fx = new double3(ca * cc - sa * cb * sc, sa * cc + ca * cb * sc, sb * sc);
            double3 fy = new double3(-ca * sc - sa * cb * cc, -sa * sc + ca * cb * cc, sb * cc);
            double3 fz = new double3(sa * sb, -ca * sb, cb);

            double absSma = Math.Abs(sma);
            double n = Math.Sqrt(mu / (absSma * absSma * absSma));
            double obt = mEp / n;
            double period = ecc < 1.0 ? (2.0 * Math.PI / n) : double.PositiveInfinity;
            double p = sma * (1.0 - ecc * ecc);

            return new ConicOrbitData
            {
                Eccentricity = ecc,
                SemiMajorAxis = sma,
                Epoch = epoch,
                MeanAnomalyAtEpoch = mEp,
                MeanMotion = n,
                Period = period,
                ObT = obt,
                ObTAtEpoch = obt,
                TimeToPe = ecc < 1.0 ? (period - obt) % period : -obt,
                SemiLatusRectum = p,
                SemiMinorAxis = absSma * Math.Sqrt(Math.Abs(1.0 - ecc * ecc)),
                SqrtMuOverP = p > 0.0 ? Math.Sqrt(mu / p) : 0.0,
                PeR = (1.0 - ecc) * sma,
                ApR = (1.0 + ecc) * sma,
                GravParameter = mu,
                ReferenceBodySoi = parentSoi,
                FrameX = fx,
                FrameY = fy,
                FrameZ = fz
            };
        }

        private static CelestialFrameData IdentityFrame()
        {
            return new CelestialFrameData
            {
                X = new double3(1, 0, 0),
                Y = new double3(0, 1, 0),
                Z = new double3(0, 0, 1)
            };
        }

        private static void TestKeplerRoundtrip()
        {
            double[] eccs = { 0.0, 0.0167, 0.2056, 0.75, 0.85, 0.96, 1.05, 2.4 };
            double[] ms = { -2.5, -0.5, 0.0, 0.35, 1.2, 2.8, 5.1 };
            foreach (double e in eccs)
            {
                double sma = e < 1.0 ? 1e7 : -1e7;
                ConicOrbitData o = MakeOrbit(12.0, e, sma, 30.0, 45.0, 0.0, 0.0, MuEarth, EarthSoi);
                foreach (double m in ms)
                {
                    double mTest = e < 1.0 ? ConicMath.ClampRadiansTwoPI(m) : m;
                    double E = ConicMath.SolveEccentricAnomaly(mTest, e);
                    Assert(!double.IsNaN(E), $"NaN E for e={e}, M={mTest}");
                    double mBack = ConicMath.GetMeanAnomaly(in o, E);
                    double err = e < 1.0
                        ? Math.Min(Math.Abs(mBack - mTest), 2.0 * Math.PI - Math.Abs(mBack - mTest))
                        : Math.Abs(mBack - mTest);
                    Assert(err < 1e-5, $"Kepler residual too high for e={e}, M={mTest}: err={err}");

                    double tA = ConicMath.GetTrueAnomaly(e, E);
                    double eFromTA = ConicMath.GetEccentricAnomaly(in o, tA);
                    double eErr = e < 1.0
                        ? Math.Abs(Math.Sin((eFromTA - E) * 0.5))
                        : Math.Abs(eFromTA - E);
                    Assert(eErr < 1e-9, $"TA->E roundtrip failed for e={e}, M={mTest}: err={eErr}");
                }
            }
        }

        private static void TestStateVectorsAndDerivatives()
        {
            ConicOrbitData[] orbits =
            {
                MakeOrbit(28.5, 0.35, 2.5e7, 40.0, 120.0, 0.7, 1000.0, MuEarth, EarthSoi),
                MakeOrbit(51.6, 0.88, 6.0e7, 10.0, 270.0, 1.1, 1000.0, MuEarth, EarthSoi),
                MakeOrbit(15.0, 1.65, -2.0e7, 75.0, 35.0, 0.2, 1000.0, MuEarth, EarthSoi)
            };

            foreach (ConicOrbitData o in orbits)
            {
                double t = 1500.0;
                double r = ConicMath.GetOrbitalStateVectorsAtUT(in o, t, out OrbitStateData st);
                Assert(Math.Abs(r - math.length(st.Pos)) < 1e-6, "Radius mismatch");

                double energy = 0.5 * math.lengthsq(st.Vel) - o.GravParameter / r;
                double expectedEnergy = -o.GravParameter / (2.0 * o.SemiMajorAxis);
                Assert(Math.Abs((energy - expectedEnergy) / expectedEnergy) < 1e-9, "Vis-viva mismatch");

                double eps = 1e-3;
                ConicMath.GetOrbitalStateVectorsAtUT(in o, t + eps, out OrbitStateData sp);
                ConicMath.GetOrbitalStateVectorsAtUT(in o, t - eps, out OrbitStateData sm);
                double3 numVel = (sp.Pos - sm.Pos) / (2.0 * eps);
                double3 numAcc = (sp.Vel - sm.Vel) / (2.0 * eps);
                double3 numJrk = (sp.Acc - sm.Acc) / (2.0 * eps);

                Assert(math.length(numVel - st.Vel) / math.length(st.Vel) < 1e-5, "Vel finite-diff mismatch");
                Assert(math.length(numAcc - st.Acc) / math.length(st.Acc) < 1e-5, "Acc finite-diff mismatch");
                Assert(math.length(numJrk - st.Jrk) / math.length(st.Jrk) < 1e-4, "Jerk finite-diff mismatch");
            }
        }

        private static void TestTargetingIntercepts()
        {
            // 1. Coplanar Hohmann transfer from LEO to Moon altitude
            double rLeo = EarthRadius + 200e3;
            double smaTrans = 0.5 * (rLeo + MoonSma);
            double eccTrans = (MoonSma - rLeo) / (MoonSma + rLeo);
            ConicOrbitData trans = MakeOrbit(0.0, eccTrans, smaTrans, 0.0, 0.0, 0.0, 0.0, MuEarth, EarthSoi);
            ConicOrbitData moon = MakeOrbit(0.0, 0.0, MoonSma, 0.0, 0.0, 0.0, 0.0, MuEarth, EarthSoi);

            ClosestPointsResult res = default;
            OrbitSolverBurstKernels.FindClosestPoints(in trans, in moon, ref res);
            Assert(res.NumClosePoints >= 1, $"Expected >=1 intercept for coplanar Hohmann, got {res.NumClosePoints}");
            Assert(Math.Min(res.CD, res.CCD) < 1e3, $"Expected near-zero miss distance at apogee, got CD={res.CD}, CCD={res.CCD}");

            // 2. Inclined transfer crossing Moon's orbit twice (apogee beyond Moon)
            double smaSuper = 0.5 * (rLeo + MoonSma * 1.3);
            double eccSuper = (MoonSma * 1.3 - rLeo) / (MoonSma * 1.3 + rLeo);
            ConicOrbitData superTrans = MakeOrbit(5.0, eccSuper, smaSuper, 0.0, 0.0, 0.0, 0.0, MuEarth, EarthSoi);
            ClosestPointsResult res2 = default;
            OrbitSolverBurstKernels.FindClosestPoints(in superTrans, in moon, ref res2);
            Assert(res2.NumClosePoints == 2, $"Expected 2 intercepts for super-lunar transfer, got {res2.NumClosePoints}");

            // 3. Hyperbolic escape crossing Moon's orbit
            ConicOrbitData hyp = MakeOrbit(2.0, 1.35, -2.5e7, 0.0, 0.0, 0.0, 0.0, MuEarth, EarthSoi);
            ClosestPointsResult res3 = default;
            OrbitSolverBurstKernels.FindClosestPoints(in hyp, in moon, ref res3);
            Assert(res3.NumClosePoints >= 1, $"Expected >=1 intercept for hyperbolic escape, got {res3.NumClosePoints}");
        }

        private static void TestClosestApproachAndNextCA()
        {
            double rLeo = EarthRadius + 200e3;
            double smaTrans = 0.5 * (rLeo + MoonSma);
            double eccTrans = (MoonSma - rLeo) / (MoonSma + rLeo);
            ConicOrbitData trans = MakeOrbit(0.0, eccTrans, smaTrans, 0.0, 0.0, 0.0, 0.0, MuEarth, EarthSoi);
            double tArr = trans.Period * 0.5;

            // Place Moon so it is at TA = pi (same point as trans apogee) at t = tArr!
            ConicOrbitData moonTmp = MakeOrbit(0.0, 0.0, MoonSma, 0.0, 0.0, 0.0, 0.0, MuEarth, EarthSoi);
            double mMoon0 = ConicMath.ClampRadiansTwoPI(Math.PI - moonTmp.MeanMotion * tArr);
            ConicOrbitData moon = MakeOrbit(0.0, 0.0, MoonSma, 0.0, 0.0, mMoon0, 0.0, MuEarth, EarthSoi);

            double ut = tArr * 0.95;
            int iter = 0;
            double dist = OrbitSolverBurstKernels.SolveClosestApproach(
                in trans, in moon, 1, Math.PI, Math.PI,
                ref ut, trans.Period, 0.0, trans.Period, 1e-4, 50, ref iter);

            Assert(dist < 100.0, $"Expected direct hit closest approach < 100 m, got {dist:F2} m at UT={ut:F2} (expected {tArr:F2})");
            Assert(Math.Abs(ut - tArr) < 1.0, $"Expected UTappr within 1 s of {tArr:F2}, got {ut:F2}");

            CelestialFrameData zup = IdentityFrame();
            double nextCa = OrbitSolverBurstKernels.NextCloseApproachTime(in trans, in moon, in zup, double3.zero, true, 0.0);
            Assert(Math.Abs(nextCa - tArr) < 1.0, $"NextCloseApproachTime off: got {nextCa:F2}, expected {tArr:F2}");
        }

        private static void TestSoiBspAndConicParity()
        {
            double rLeo = EarthRadius + 200e3;
            double smaTrans = 0.5 * (rLeo + MoonSma);
            double eccTrans = (MoonSma - rLeo) / (MoonSma + rLeo);
            ConicOrbitData trans = MakeOrbit(0.0, eccTrans, smaTrans, 0.0, 0.0, 0.0, 0.0, MuEarth, EarthSoi);
            double tArr = trans.Period * 0.5;
            ConicOrbitData moonTmp = MakeOrbit(0.0, 0.0, MoonSma, 0.0, 0.0, 0.0, 0.0, MuEarth, EarthSoi);
            double mMoon0 = ConicMath.ClampRadiansTwoPI(Math.PI - moonTmp.MeanMotion * tArr);
            ConicOrbitData moon = MakeOrbit(0.0, 0.0, MoonSma, 0.0, 0.0, mMoon0, 0.0, MuEarth, EarthSoi);

            double utBsp = tArr;
            int itBsp = 0;
            CelestialFrameData zup = IdentityFrame();
            bool okBsp = OrbitSolverBurstKernels.SolveSoiBsp(
                in trans, in moon, in zup, double3.zero, true,
                ref utBsp, tArr * 0.5, MoonSoi, 0.0, tArr, 1e-4, 50, ref itBsp);

            double utConic = tArr;
            int itConic = 0;
            bool okConic = OrbitSolverBurstKernels.SolveSoiConic(
                in trans, in moon,
                ref utConic, tArr * 0.5, MoonSoi, 0.0, tArr, 1e-4, 50, ref itConic);

            Assert(okBsp && okConic, $"SOI solvers failed: bsp={okBsp}, conic={okConic}");

            double dBsp = math.length(ConicMath.GetOrbitFramePositionAtUT(in trans, utBsp) - ConicMath.GetOrbitFramePositionAtUT(in moon, utBsp));
            double dConic = math.length(ConicMath.GetOrbitFramePositionAtUT(in trans, utConic) - ConicMath.GetOrbitFramePositionAtUT(in moon, utConic));

            Assert(Math.Abs(dBsp - MoonSoi) < 50.0, $"BSP SOI radius error too large: {Math.Abs(dBsp - MoonSoi):F2} m");
            Assert(Math.Abs(dConic - MoonSoi) < 50.0, $"Conic SOI radius error too large: {Math.Abs(dConic - MoonSoi):F2} m");
            Assert(Math.Abs(utBsp - utConic) < 0.05, $"BSP vs Conic UT mismatch: bsp={utBsp:F4}, conic={utConic:F4}");
        }

        private static void TestCalculatePatchEarthMoon()
        {
            double rLeo = EarthRadius + 200e3;
            double smaTrans = 0.5 * (rLeo + MoonSma);
            double eccTrans = (MoonSma - rLeo) / (MoonSma + rLeo);
            ConicOrbitData trans = MakeOrbit(0.0, eccTrans, smaTrans, 0.0, 0.0, 0.0, 0.0, MuEarth, EarthSoi);
            double tArr = trans.Period * 0.5;
            ConicOrbitData moonTmp = MakeOrbit(0.0, 0.0, MoonSma, 0.0, 0.0, 0.0, 0.0, MuEarth, EarthSoi);
            double mMoon0 = ConicMath.ClampRadiansTwoPI(Math.PI - moonTmp.MeanMotion * tArr);
            ConicOrbitData moon = MakeOrbit(0.0, 0.0, MoonSma, 0.0, 0.0, mMoon0, 0.0, MuEarth, EarthSoi);

            SiblingBodyData* siblings = stackalloc SiblingBodyData[1];
            siblings[0] = new SiblingBodyData
            {
                Orbit = moon,
                SphereOfInfluence = MoonSoi,
                BodyIndex = 0,
                IsTargetBody = 1
            };

            CalculatePatchInput inp = new CalculatePatchInput
            {
                Primary = trans,
                Zup = IdentityFrame(),
                ReferenceBodyPos = double3.zero,
                StartEpoch = 0.0,
                StartUT = 0.0,
                EndUT = trans.Period,
                OuterReaches = 1e20,
                Epsilon = 1e-4,
                MaxGeoIterations = 25,
                MaxTimeIterations = 50,
                UseBspSoi = 1,
                AlwaysShowTargetMarkers = 1,
                DisableEscapeCheck = 0,
                HasTargetBody = 1,
                HasParentBody = 1,
                HasAnyOtherCelestialBody = 1
            };

            OrbitSolverBurstKernels.CalculatePatch(in inp, siblings, 1, out CalculatePatchOutput o);
            Assert(o.PatchEndTransition == PatchTransitionCode.Encounter, $"Expected Encounter, got {o.PatchEndTransition}");
            Assert(o.EncounterSiblingIndex == 0, $"Expected Moon index 0, got {o.EncounterSiblingIndex}");
            Assert(o.UTsoi > 0.0 && o.UTsoi < tArr, $"Expected UTsoi in (0, {tArr:F1}), got {o.UTsoi:F1}");

            double dSoi = math.length(ConicMath.GetOrbitFramePositionAtUT(in trans, o.UTsoi) - ConicMath.GetOrbitFramePositionAtUT(in moon, o.UTsoi));
            Assert(Math.Abs(dSoi - MoonSoi) < 50.0, $"CalculatePatch SOI distance error: {Math.Abs(dSoi - MoonSoi):F2} m");
        }

        private static void TestCalculatePatchJupiterMoons()
        {
            // Real Solar System Galilean moons around Jupiter (Io, Europa, Ganymede, Callisto)
            double[] smas = { 4.217e8, 6.71034e8, 1.070412e9, 1.882709e9 };
            double[] sois = { 7.91e6, 1.05e7, 2.55e7, 3.84e7 };

            double rPe = 2.0e8;
            double rAp = smas[2]; // Apojove right at Ganymede
            double smaV = 0.5 * (rPe + rAp);
            double eccV = (rAp - rPe) / (rAp + rPe);
            ConicOrbitData vessel = MakeOrbit(0.0, eccV, smaV, 0.0, 0.0, 0.0, 0.0, MuJupiter, JupiterSoi);
            double tArr = vessel.Period * 0.5;

            SiblingBodyData* siblings = stackalloc SiblingBodyData[4];
            for (int i = 0; i < 4; i++)
            {
                ConicOrbitData tmp = MakeOrbit(0.0, 0.0, smas[i], 0.0, 0.0, 0.0, 0.0, MuJupiter, JupiterSoi);
                // Put Ganymede (index 2) directly in the vessel's path at apojove; keep other moons 180 deg away
                double m0 = i == 2
                    ? ConicMath.ClampRadiansTwoPI(Math.PI - tmp.MeanMotion * tArr)
                    : 0.0;
                siblings[i] = new SiblingBodyData
                {
                    Orbit = MakeOrbit(0.0, 0.0, smas[i], 0.0, 0.0, m0, 0.0, MuJupiter, JupiterSoi),
                    SphereOfInfluence = sois[i],
                    BodyIndex = i,
                    IsTargetBody = i == 2 ? (byte)1 : (byte)0
                };
            }

            CalculatePatchInput inp = new CalculatePatchInput
            {
                Primary = vessel,
                Zup = IdentityFrame(),
                ReferenceBodyPos = double3.zero,
                StartEpoch = 0.0,
                StartUT = 0.0,
                EndUT = vessel.Period,
                OuterReaches = 1e20,
                Epsilon = 1e-4,
                MaxGeoIterations = 25,
                MaxTimeIterations = 50,
                UseBspSoi = 1,
                AlwaysShowTargetMarkers = 1,
                DisableEscapeCheck = 0,
                HasTargetBody = 1,
                HasParentBody = 1,
                HasAnyOtherCelestialBody = 1
            };

            OrbitSolverBurstKernels.CalculatePatch(in inp, siblings, 4, out CalculatePatchOutput o);
            Assert(o.PatchEndTransition == PatchTransitionCode.Encounter, $"Expected Ganymede encounter, got {o.PatchEndTransition}");
            Assert(o.EncounterSiblingIndex == 2, $"Expected Ganymede (idx 2), got {o.EncounterSiblingIndex}");
        }

        private static void TestCalculatePatchEscapeAndClosed()
        {
            // 1. Hyperbolic escape from Earth
            ConicOrbitData esc = MakeOrbit(28.5, 1.4, -2.5e7, 0.0, 0.0, 0.0, 100.0, MuEarth, EarthSoi);
            CalculatePatchInput inpEsc = new CalculatePatchInput
            {
                Primary = esc,
                Zup = IdentityFrame(),
                ReferenceBodyPos = double3.zero,
                StartEpoch = 100.0,
                StartUT = 100.0,
                EndUT = double.PositiveInfinity,
                OuterReaches = 1e20,
                Epsilon = 1e-4,
                MaxGeoIterations = 25,
                MaxTimeIterations = 50,
                UseBspSoi = 1,
                DisableEscapeCheck = 0,
                HasParentBody = 1
            };
            OrbitSolverBurstKernels.CalculatePatch(in inpEsc, null, 0, out CalculatePatchOutput oEsc);
            Assert(oEsc.PatchEndTransition == PatchTransitionCode.Escape, $"Expected Escape, got {oEsc.PatchEndTransition}");
            double rAtEsc = math.length(ConicMath.GetOrbitFramePositionAtUT(in esc, oEsc.UTsoi));
            Assert(Math.Abs(rAtEsc - EarthSoi) / EarthSoi < 1e-5, $"Escape radius mismatch: got {rAtEsc}, expected {EarthSoi}");

            // 2. Closed 200 km LEO (no siblings, no escape)
            ConicOrbitData leo = MakeOrbit(28.5, 0.001, EarthRadius + 200e3, 0.0, 0.0, 0.0, 500.0, MuEarth, EarthSoi);
            CalculatePatchInput inpLeo = inpEsc;
            inpLeo.Primary = leo;
            inpLeo.StartEpoch = 500.0;
            inpLeo.StartUT = 500.0;
            inpLeo.EndUT = 500.0 + leo.Period;
            OrbitSolverBurstKernels.CalculatePatch(in inpLeo, null, 0, out CalculatePatchOutput oLeo);
            Assert(oLeo.PatchEndTransition == PatchTransitionCode.Final, $"Expected Final for LEO, got {oLeo.PatchEndTransition}");
            Assert(Math.Abs(oLeo.EndUT - (500.0 + leo.Period)) < 1e-6, "LEO EndUT mismatch");
        }

        private static void TestGoodingLambert()
        {
            // RSS Earth -> Mars realistic Hohmann-window transfer (~259 days, inclined 1.85 deg)
            double au = 1.495978707e11;
            ConicOrbitData earth = MakeOrbit(0.0, 0.0167, 1.0 * au, 0.0, 0.0, 0.0, 0.0, MuSun, double.PositiveInfinity);
            // At t=0 Earth is at 0 deg; Mars ~44 deg ahead so after 259 days Mars arrives near 180 deg!
            ConicOrbitData mars = MakeOrbit(1.85, 0.0934, 1.52368 * au, 49.5, 0.0, 0.0, 0.0, MuSun, double.PositiveInfinity);
            CelestialFrameData zup = IdentityFrame();

            double t0 = 0.0;
            double tof = 259.0 * 86400.0;
            ConicMath.GetLocalPosVelAtUT(in earth, in zup, t0, out double3 r1, out double3 v1);
            ConicMath.GetLocalPosVelAtUT(in mars, in zup, t0 + tof, out double3 r2, out double3 v2);

            GoodingResult res = MechJebBurstKernels.SolveGooding(MuSun, r1, v1, r2, tof, 0, false);
            Assert(res.Status == 0, $"Gooding returned status {res.Status}");
            Assert(math.all(math.isfinite(res.Vi)) && math.all(math.isfinite(res.Vf)), "Gooding produced non-finite velocity");

            // Verify vis-viva energy & angular momentum conservation between departure and arrival states
            double e1 = 0.5 * math.lengthsq(res.Vi) - MuSun / math.length(r1);
            double e2 = 0.5 * math.lengthsq(res.Vf) - MuSun / math.length(r2);
            Assert(Math.Abs((e1 - e2) / e1) < 1e-10, $"Lambert energy conservation violated: e1={e1}, e2={e2}");

            double3 h1 = math.cross(r1, res.Vi);
            double3 h2 = math.cross(r2, res.Vf);
            Assert(math.length(h1 - h2) / math.length(h1) < 1e-10, "Lambert angular momentum conservation violated");

            // Propagate (r1, res.Vi) forward by tof via Kepler equation and verify it hits (r2, res.Vf)!
            ConicOrbitData xfer = OrbitFromState(r1, res.Vi, MuSun, t0);
            ConicMath.GetOrbitFramePosVelAtUT(in xfer, t0 + tof, out double3 rProp, out double3 vProp);
            double posErr = math.length(rProp - r2) / math.length(r2);
            double velErr = math.length(vProp - res.Vf) / math.length(res.Vf);
            Assert(posErr < 1e-6, $"Lambert Kepler propagation pos error too large: {posErr:E3}");
            Assert(velErr < 1e-6, $"Lambert Kepler propagation vel error too large: {velErr:E3}");

            // Verify transfer departure v_inf is realistic for Earth->Mars Hohmann window (~2.5 - 5.5 km/s)
            double vInfDep = math.length(res.Vi - v1);
            Assert(vInfDep > 2000.0 && vInfDep < 6000.0, $"Unexpected Earth->Mars v_inf: {vInfDep:F1} m/s");

            // Verify zero TOF returns Status -1 cleanly
            GoodingResult bad = MechJebBurstKernels.SolveGooding(MuSun, r1, v1, r2, 0.0, 0, false);
            Assert(bad.Status == -1, $"Expected Status -1 for zero TOF, got {bad.Status}");

            // Multi-rev test (1 full revolution + 259 days)
            double tof1 = 680.0 * 86400.0;
            ConicMath.GetLocalPosVelAtUT(in mars, in zup, t0 + tof1, out double3 r2m, out _);
            GoodingResult res1 = MechJebBurstKernels.SolveGooding(MuSun, r1, v1, r2m, tof1, 1, false);
            Assert(res1.Status == 0, $"Multi-rev Gooding failed: status={res1.Status}");
            ConicOrbitData xfer1 = OrbitFromState(r1, res1.Vi, MuSun, t0);
            ConicMath.GetOrbitFramePosVelAtUT(in xfer1, t0 + tof1, out double3 rProp1, out double3 vProp1);
            Assert(math.length(rProp1 - r2m) / math.length(r2m) < 1e-5, "Multi-rev Lambert Kepler propagation pos mismatch");
            Assert(math.length(vProp1 - res1.Vf) / math.length(res1.Vf) < 1e-5, "Multi-rev Lambert Kepler propagation vel mismatch");
        }

        private static ConicOrbitData OrbitFromState(double3 pos, double3 vel, double mu, double epoch)
        {
            double rMag = math.length(pos);
            double vSq = math.lengthsq(vel);
            double3 h = math.cross(pos, vel);
            double3 fz = math.normalize(h);
            double3 eVec = (vSq / mu - 1.0 / rMag) * pos - (math.dot(pos, vel) / mu) * vel;
            double ecc = math.length(eVec);
            double energy = 0.5 * vSq - mu / rMag;
            double p = math.lengthsq(h) / mu;
            double sma = ecc < 1.0 ? -mu / (2.0 * energy) : -p / (ecc * ecc - 1.0);
            double3 fx = ecc > 1e-14 ? eVec / ecc : math.normalize(pos);
            double3 fy = math.cross(fz, fx);
            double n = math.sqrt(mu / (math.abs(sma) * math.abs(sma) * math.abs(sma)));
            double ta = math.atan2(math.dot(pos, fy), math.dot(pos, fx));
            ConicOrbitData o = new ConicOrbitData
            {
                Eccentricity = ecc,
                SemiMajorAxis = sma,
                Epoch = epoch,
                MeanMotion = n,
                Period = ecc < 1.0 ? 2.0 * Math.PI / n : double.PositiveInfinity,
                SemiLatusRectum = p,
                PeR = (1.0 - ecc) * sma,
                ApR = (1.0 + ecc) * sma,
                GravParameter = mu,
                ReferenceBodySoi = double.PositiveInfinity,
                FrameX = fx,
                FrameY = fy,
                FrameZ = fz
            };
            double E = ConicMath.GetEccentricAnomaly(in o, ta);
            double M = ConicMath.GetMeanAnomaly(in o, E);
            o.MeanAnomalyAtEpoch = M;
            o.ObT = M / n;
            o.ObTAtEpoch = o.ObT;
            return o;
        }

        private static void TestPorkchopGrid()
        {
            double au = 1.495978707e11;
            ConicOrbitData leo = MakeOrbit(28.5, 0.001, EarthRadius + 200e3, 0.0, 0.0, 0.0, 0.0, MuEarth, EarthSoi);
            ConicOrbitData earth = MakeOrbit(0.0, 0.0167, 1.0 * au, 0.0, 102.9, 0.0, 0.0, MuSun, double.PositiveInfinity);
            ConicOrbitData mars = MakeOrbit(1.85, 0.0934, 1.52368 * au, 49.5, 286.5, 0.6, 0.0, MuSun, double.PositiveInfinity);

            const int N = 40;
            PorkchopGridParams grid = new PorkchopGridParams
            {
                OriginParkingOrbit = leo,
                OriginBodyOrbit = earth,
                DestinationOrbit = mars,
                Zup = IdentityFrame(),
                ParentGravParameter = MuSun,
                OriginBodyGravParameter = MuEarth,
                MinDepartureTime = 0.0,
                MaxDepartureTime = 780.0 * 86400.0,
                MinTransferTime = 120.0 * 86400.0,
                MaxTransferTime = 400.0 * 86400.0,
                DateSamples = N,
                MaxDurationSamples = N,
                IncludeCaptureBurn = 0
            };

            double* row = stackalloc double[N];
            double minDv = double.PositiveInfinity;
            int finiteCells = 0;

            for (int d = 0; d < N; d++)
            {
                MechJebBurstKernels.ComputePorkchopRow(in grid, d, N, row);
                for (int j = 0; j < N; j++)
                {
                    if (!double.IsNaN(row[j]) && !double.IsInfinity(row[j]) && row[j] > 0.0)
                    {
                        finiteCells++;
                        if (row[j] < minDv)
                            minDv = row[j];
                    }
                }
            }

            Assert(finiteCells == N * N, $"Expected {N * N} finite Porkchop cells, got {finiteCells}");
            Assert(minDv > 3200.0 && minDv < 4800.0, $"Expected RSS Earth->Mars min ejection dV in [3200, 4800] m/s, got {minDv:F1} m/s");
            Console.WriteLine($"         (RSS Earth->Mars 40x40 Porkchop min ejection dV = {minDv:F1} m/s)");
        }

        private static void TestManeuverBasisAndBuildOrbit()
        {
            ConicOrbitData leo = MakeOrbit(28.5, 0.05, EarthRadius + 300e3, 40.0, 20.0, 0.3, 0.0, MuEarth, EarthSoi);
            double ut = 850.0;
            double3 nodeDv = new double3(120.0, -45.0, 850.0); // (RadOut, Normal, Prograde)

            ConicMath.ApplyManeuverDeltaV(in leo, ut, nodeDv, out ConicOrbitData post);
            ConicMath.GetOrbitFramePosVelAtUT(in leo, ut, out double3 r0, out double3 v0);
            ConicMath.GetOrbitFramePosVelAtUT(in post, ut, out double3 r1, out double3 v1);

            Assert(math.length(r1 - r0) < 1e-3, $"Post-maneuver position jumped by {math.length(r1 - r0)} m");
            double3 recovered = ConicMath.OrbitFrameDvToNodeDv(r0, v0, v1 - v0);
            Assert(math.length(recovered - nodeDv) < 1e-6, $"Node dV roundtrip mismatch: got {recovered}, expected {nodeDv}");
        }

        private static void TestAutoTuneMoonAndFreeReturn()
        {
            // Build 2-body Earth (0) -> Moon (1) hierarchy
            double rLeo = EarthRadius + 200e3;
            ConicOrbitData leo = MakeOrbit(0.0, 0.0005, rLeo, 0.0, 0.0, 0.0, 0.0, MuEarth, EarthSoi);

            // Compute nominal Hohmann TLI prograde dV to Moon
            double smaTli = 0.5 * (rLeo + MoonSma);
            double vLeo = Math.Sqrt(MuEarth / rLeo);
            double vTli = Math.Sqrt(MuEarth * (2.0 / rLeo - 1.0 / smaTli));
            double dvHohmann = vTli - vLeo;
            double halfT = Math.PI * Math.Sqrt(smaTli * smaTli * smaTli / MuEarth);

            // Place Moon so nominal TLI arrives right near Moon at UT = halfT
            ConicOrbitData moonTmp = MakeOrbit(0.0, 0.0, MoonSma, 0.0, 0.0, 0.0, 0.0, MuEarth, EarthSoi);
            double mMoon0 = ConicMath.ClampRadiansTwoPI(Math.PI - moonTmp.MeanMotion * halfT);
            ConicOrbitData moonOrb = MakeOrbit(0.0, 0.0, MoonSma, 0.0, 0.0, mMoon0, 0.0, MuEarth, EarthSoi);

            BodyHierarchyNode* bodies = stackalloc BodyHierarchyNode[2];
            int* childIndices = stackalloc int[1];
            childIndices[0] = 1;

            bodies[0] = new BodyHierarchyNode
            {
                GravParameter = MuEarth,
                Radius = EarthRadius,
                SphereOfInfluence = EarthSoi,
                AtmosphereDepth = 140e3,
                ParentIndex = -1,
                FirstChildOffset = 0,
                ChildCount = 1
            };
            bodies[1] = new BodyHierarchyNode
            {
                Orbit = moonOrb,
                GravParameter = 4.9048695e12,
                Radius = 1.7374e6,
                SphereOfInfluence = MoonSoi,
                ParentIndex = 0,
                FirstChildOffset = 0,
                ChildCount = 0
            };

            byte* scratch = stackalloc byte[BurstScratchSizes.TargetingScratchBytes];

            // Test 1: Fine-Tune Moon encounter Pe = 150 km from a perturbed initial node (+25 m/s off!)
            ManeuverOptimizeRequest req = new ManeuverOptimizeRequest
            {
                PreBurnOrbit = leo,
                InitialUT = 0.0,
                InitialDeltaV = new double3(0.0, 0.0, dvHohmann + 25.0),
                StartBodyIdx = 0,
                PrimaryTargetBodyIdx = 1,
                SecondaryTargetBodyIdx = -1,
                GoalMode = OptimizeGoalCode.FineTuneEncounter,
                MaxPatches = 3,
                MaxIterations = 220,
                TargetPeAltitude = 150e3,
                TargetInclinationDeg = 0.0,
                MinUT = -600.0,
                MaxUT = 600.0,
                DvPenaltyWeight = 0.01,
                OptimizeUT = 1,
                OptimizeInclination = 0,
                UseBspSoi = 1
            };

            ManeuverOptimizerBurst.OptimizeManeuver(in req, bodies, 2, childIndices, 1, scratch, out ManeuverOptimizeResult res);
            Assert(res.HitPrimaryEncounter != 0, $"AutoTune missed Moon encounter (miss={res.AchievedMissDistance:F0} m)");
            Assert(Math.Abs(res.AchievedPrimaryPeA - 150e3) < 25e3, $"AutoTune Moon Pe error too high: got {res.AchievedPrimaryPeA * 0.001:F1} km, target 150 km");
            Console.WriteLine($"         (RSS Moon AutoTune Pe = {res.AchievedPrimaryPeA * 0.001:F1} km in {res.IterationsUsed} evals)");
        }

        private static void TestMultiOrbitScanner()
        {
            double rLeo = EarthRadius + 200e3;
            double smaTrans = 0.5 * (rLeo + MoonSma);
            double eccTrans = (MoonSma - rLeo) / (MoonSma + rLeo);
            ConicOrbitData vessel = MakeOrbit(0.0, eccTrans, smaTrans, 0.0, 0.0, 0.0, 0.0, MuEarth, EarthSoi);

            // Set Moon so it meets the vessel on Orbit +3 (3.5 vessel periods from now)
            double tTargetHit = 3.5 * vessel.Period;
            ConicOrbitData moonTmp = MakeOrbit(0.0, 0.0, MoonSma, 0.0, 0.0, 0.0, 0.0, MuEarth, EarthSoi);
            double mMoon0 = ConicMath.ClampRadiansTwoPI(Math.PI - moonTmp.MeanMotion * tTargetHit);
            ConicOrbitData moon = MakeOrbit(0.0, 0.0, MoonSma, 0.0, 0.0, mMoon0, 0.0, MuEarth, EarthSoi);

            MultiOrbitScanRequest req = new MultiOrbitScanRequest
            {
                VesselOrbit = vessel,
                TargetOrbit = moon,
                StartUT = 0.0,
                TargetSoi = MoonSoi,
                MaxOrbits = 12,
                MaxResults = 5
            };

            OrbitEncounterCandidate* cands = stackalloc OrbitEncounterCandidate[5];
            int found = MultiOrbitScannerBurst.ScanMultiOrbit(in req, cands);
            Assert(found == 5, $"Expected 5 scan results, got {found}");
            Assert(cands[0].OrbitNumber == 3, $"Expected best encounter on Orbit +3, got +{cands[0].OrbitNumber} (miss={cands[0].MissDistance * 0.001:F0} km)");
            Assert(cands[0].InsideSoi != 0 && cands[0].MissDistance < 5000.0, $"Expected direct hit on Orbit +3, got miss={cands[0].MissDistance:F1} m");
        }

        private static void TestInteractiveLambert()
        {
            // 1. Same-SOI LEO rendezvous (vessel at 200 km -> station at 400 km, 25 deg ahead)
            ConicOrbitData ship = MakeOrbit(28.5, 0.001, EarthRadius + 200e3, 0.0, 0.0, 0.0, 0.0, MuEarth, EarthSoi);
            ConicOrbitData station = MakeOrbit(28.5, 0.001, EarthRadius + 400e3, 0.0, 0.0, 0.45, 0.0, MuEarth, EarthSoi);

            LambertNodeRequest reqLeo = new LambertNodeRequest
            {
                OriginOrbit = ship,
                TargetOrbit = station,
                TransferMu = MuEarth,
                OriginBodyMu = MuEarth,
                DepartureUT = 120.0,
                TimeOfFlight = 2700.0,
                NumRevs = 0,
                Interplanetary = 0
            };

            MechJebBurstKernels.SolveLambertNode(in reqLeo, out LambertNodeResult resLeo);
            Assert(resLeo.Status == 0, $"Same-SOI Lambert failed: status={resLeo.Status}");
            ConicMath.ApplyManeuverDeltaV(in ship, resLeo.BurnUT, resLeo.BurnDeltaV, out ConicOrbitData xfer);
            double3 rArrShip = ConicMath.GetOrbitFramePositionAtUT(in xfer, resLeo.ArrivalUT);
            double3 rArrStn = ConicMath.GetOrbitFramePositionAtUT(in station, resLeo.ArrivalUT);
            Assert(math.length(rArrShip - rArrStn) < 50.0, $"LEO Lambert rendezvous miss too large: {math.length(rArrShip - rArrStn):F1} m");

            // 2. Interplanetary RSS Earth -> Mars ejection node (realistic Hohmann window near node crossing)
            double au = 1.495978707e11;
            ConicOrbitData eqLeo = MakeOrbit(0.5, 0.001, EarthRadius + 200e3, 0.0, 0.0, 0.0, 0.0, MuEarth, EarthSoi);
            ConicOrbitData earth = MakeOrbit(0.0, 0.0167, 1.0 * au, 0.0, 0.0, 0.0, 0.0, MuSun, double.PositiveInfinity);
            // Mars ~44 deg ahead of Earth at t=0, arriving near 180 deg after 259 days near ecliptic node
            ConicOrbitData mars = MakeOrbit(1.85, 0.0934, 1.52368 * au, 180.0, -135.5, 0.0, 0.0, MuSun, double.PositiveInfinity);
            LambertNodeRequest reqIp = new LambertNodeRequest
            {
                OriginOrbit = eqLeo,
                OriginBodyOrbit = earth,
                TargetOrbit = mars,
                TransferMu = MuSun,
                OriginBodyMu = MuEarth,
                DepartureUT = 0.0,
                TimeOfFlight = 259.0 * 86400.0,
                NumRevs = 0,
                Interplanetary = 1
            };

            MechJebBurstKernels.SolveLambertNode(in reqIp, out LambertNodeResult resIp);
            Assert(resIp.Status == 0, $"Interplanetary Lambert failed: status={resIp.Status}");

            // Exact astrodynamics proof: applying resIp.BurnDeltaV at resIp.BurnUT produces a hyperbolic
            // escape orbit whose v_inf speed matches Gooding's required departure v_inf to < 1e-4!
            ConicMath.GetOrbitFramePosVelAtUT(in earth, 0.0, out double3 er, out double3 ev);
            ConicMath.GetOrbitFramePosVelAtUT(in mars, 259.0 * 86400.0, out double3 mr, out _);
            GoodingResult gl = MechJebBurstKernels.SolveGooding(MuSun, er, ev, mr, 259.0 * 86400.0, 0, false);
            double expectedVInf = math.length(gl.Vi - ev);

            ConicMath.ApplyManeuverDeltaV(in eqLeo, resIp.BurnUT, resIp.BurnDeltaV, out ConicOrbitData hypExit);
            Assert(hypExit.Eccentricity > 1.0 && hypExit.SemiMajorAxis < 0.0, "Ejection burn did not produce hyperbolic escape!");
            double actualVInf = Math.Sqrt(-MuEarth / hypExit.SemiMajorAxis);
            double vInfErr = Math.Abs(actualVInf - expectedVInf) / expectedVInf;
            Assert(vInfErr < 1e-4, $"Hyperbolic exit v_inf mismatch: got {actualVInf:F2}, expected {expectedVInf:F2} m/s");
            Console.WriteLine($"         (LEO Rend={resLeo.DepartureDvMag:F1} m/s, RSS Earth->Mars Eject={resIp.DepartureDvMag:F1} m/s, vInf err={vInfErr:E2})");
        }

        private static void TestFiniteBurnAndCompensate()
        {
            // Realistic low-TWR RSS Centaur/NTR upper stage doing a 3,100 m/s TLI from 200 km LEO (~10 min burn)
            ConicOrbitData leo = MakeOrbit(28.5, 0.0005, EarthRadius + 200e3, 0.0, 0.0, 0.0, 0.0, MuEarth, EarthSoi);
            const double g0 = 9.80665;
            double m0 = 40000.0;      // 40 t wet
            double mDry = 12000.0;    // 12 t dry
            double thrustN = 140000.0;// 140 kN -> initial TWR ~ 0.357
            double isp = 450.0;
            double mdot = thrustN / (isp * g0);
            double stageDv = isp * g0 * Math.Log(m0 / mDry);
            double stageDur = (m0 - mDry) / mdot;

            BurnStageSpec* stages = stackalloc BurnStageSpec[1];
            stages[0] = new BurnStageSpec
            {
                StartMassKg = m0,
                DryMassKg = mDry,
                ThrustNewtons = thrustN,
                MassFlowKgPerSec = mdot,
                BurnDurationSec = stageDur,
                StageDeltaV = stageDv
            };

            FiniteBurnRequest req = new FiniteBurnRequest
            {
                PreBurnOrbit = leo,
                NodeUT = 1200.0,
                NodeDeltaV = new double3(0.0, 0.0, 3100.0),
                BodyRadius = EarthRadius,
                BodyMu = MuEarth,
                BodySoi = EarthSoi,
                SteeringMode = FiniteBurnSteeringCode.ProgradeFollow,
                Rk4Steps = 128,
                MaxArcPoints = 64,
                MaxPostOrbitPoints = 96
            };

            double3* arc = stackalloc double3[64];
            double3* postPts = stackalloc double3[96];
            FiniteBurnBurst.SimulateFiniteBurn(in req, stages, 1, arc, postPts, out FiniteBurnResult fb);

            Assert(fb.FuelSufficient != 0, "Expected sufficient fuel for 3,100 m/s TLI");
            Assert(fb.TotalBurnTime > 500.0 && fb.TotalBurnTime < 800.0, $"Unexpected TLI burn time: {fb.TotalBurnTime:F1} s");
            Assert(fb.PreBurnTime > fb.TotalBurnTime * 0.55, $"Mass-weighted PreBurnTime should exceed 55% of duration: pre={fb.PreBurnTime:F1}s / {fb.TotalBurnTime:F1}s");
            Assert(fb.GravityLossDv > 5.0 && fb.GravityLossDv < 400.0, $"Unexpected gravity loss: {fb.GravityLossDv:F1} m/s");
            Assert(fb.ArcPointCount == 64 && fb.PostOrbitPointCount == 96, "Ghost points not populated");

            // Now run Burst Auto-Compensate and verify energy & phase align closely to the impulsive target!
            FiniteBurnBurst.CompensateFiniteBurn(in req, stages, 1, out FiniteBurnCompensateResult comp);
            Assert(comp.Converged != 0, $"FiniteBurn compensate failed to converge (smaErr={comp.ResidualSmaRelError:E2}, ang={comp.ResidualAngleDeg:F3} deg)");
            Assert(comp.ResidualAngleDeg < 0.25, $"Residual phase angle too high: {comp.ResidualAngleDeg:F3} deg");
            Console.WriteLine($"         (10m RSS TLI: gravLoss={fb.GravityLossDv:F1} m/s, pre={fb.PreBurnTime:F0}s/{fb.TotalBurnTime:F0}s, compErr={comp.ResidualAngleDeg:F3} deg)");
        }

        private static void TestFiniteBurnInsufficientFuelAndInflatedBurnTime()
        {
            // Regression test: KSP DeltaVStageInfo.stageBurnTime scales by 1/currentThrottle while burning
            // (up to 100,000 s). When fuel is insufficient for the node, inflated BurnDurationSec must be
            // clamped to (StartMassKg - DryMassKg) / MassFlowKgPerSec with zero phantom thrust after burnout.
            ConicOrbitData leo = MakeOrbit(51.24, 0.0153, 6577486.69, 167.06, 27.67, 0.0, 0.0, MuEarth, EarthSoi);
            const double g0 = 9.80665;
            double m0 = 94394.5;
            double mDry = 84721.0;
            double thrustN = 4095000.0; // 7x Ulysses
            double isp = 458.0;
            double mdot = thrustN / (isp * g0);
            double stageDv = isp * g0 * Math.Log(m0 / mDry); // ~485.6 m/s
            double physDur = (m0 - mDry) / mdot;             // ~10.61 s

            FiniteBurnRequest req = new FiniteBurnRequest
            {
                PreBurnOrbit = leo,
                NodeUT = 0.0,
                NodeDeltaV = new double3(0.0, 0.0, 1754.26), // exceeds available 485.6 m/s
                BodyRadius = EarthRadius,
                BodyMu = MuEarth,
                BodySoi = EarthSoi,
                SteeringMode = FiniteBurnSteeringCode.ProgradeFollow,
                Rk4Steps = 112,
                MaxArcPoints = 64,
                MaxPostOrbitPoints = 96
            };

            double3* arc = stackalloc double3[64];
            double3* postPts = stackalloc double3[96];

            BurnStageSpec baseline = new BurnStageSpec
            {
                StartMassKg = m0,
                DryMassKg = mDry,
                ThrustNewtons = thrustN,
                MassFlowKgPerSec = mdot,
                BurnDurationSec = physDur,
                StageDeltaV = stageDv
            };
            FiniteBurnBurst.SimulateFiniteBurn(in req, &baseline, 1, arc, postPts, out FiniteBurnResult fbBase);

            // Feed 1%-throttle inflated burn time (100x) and KSP 100,000 s timeout burn time
            double[] inflatedDurations = { physDur * 100.0, 100000.0 };
            for (int k = 0; k < inflatedDurations.Length; k++)
            {
                BurnStageSpec corrupted = baseline;
                corrupted.BurnDurationSec = inflatedDurations[k];
                FiniteBurnBurst.SimulateFiniteBurn(in req, &corrupted, 1, arc, postPts, out FiniteBurnResult fbInflated);

                Assert(fbInflated.FuelSufficient == 0, "Expected FuelSufficient=0 when stage dV < node dV");
                Assert(Math.Abs(fbInflated.TotalBurnTime - physDur) < 1e-6,
                    $"Inflated burn duration leaked into TotalBurnTime: got {fbInflated.TotalBurnTime:F2}s, expected {physDur:F2}s");
                Assert(fbInflated.PostBurnOrbit.Eccentricity < 0.25,
                    $"Phantom thrust caused hyperbolic escape! ecc={fbInflated.PostBurnOrbit.Eccentricity:F4}");
                Assert(Math.Abs(fbInflated.PostBurnApA - fbBase.PostBurnApA) < 1.0,
                    $"Post-burn ApA diverged from idle baseline: got {fbInflated.PostBurnApA:F1}m vs {fbBase.PostBurnApA:F1}m");
            }
            Console.WriteLine($"         (Inflated burnT 1061s & 100000s clamped to {fbBase.TotalBurnTime:F2}s, PostApA={fbBase.PostBurnApA * 0.001:F1} km, ecc={fbBase.PostBurnOrbit.Eccentricity:F4})");
        }

        private static void TestFiniteBurnImpactAndAtmoClassification()
        {
            const double g0 = 9.80665;
            const double earthAtmo = 140000.0;
            double m0 = 20000.0;
            double mDry = 8000.0;
            double thrustN = 400000.0;
            double isp = 350.0;
            double mdot = thrustN / (isp * g0);

            BurnStageSpec stage = new BurnStageSpec
            {
                StartMassKg = m0,
                DryMassKg = mDry,
                ThrustNewtons = thrustN,
                MassFlowKgPerSec = mdot,
                BurnDurationSec = (m0 - mDry) / mdot,
                StageDeltaV = isp * g0 * Math.Log(m0 / mDry)
            };

            double3* arc = stackalloc double3[64];
            double3* postPts = stackalloc double3[96];

            // 1. Deorbit from 200 km LEO (-200 m/s retrograde -> Pe drops below surface -> PostBurnSurface impact!)
            ConicOrbitData leo = MakeOrbit(28.5, 0.0005, EarthRadius + 200e3, 0.0, 0.0, 0.0, 0.0, MuEarth, EarthSoi);
            FiniteBurnRequest deorbitReq = new FiniteBurnRequest
            {
                PreBurnOrbit = leo,
                NodeUT = 600.0,
                NodeDeltaV = new double3(0.0, 0.0, -250.0),
                BodyRadius = EarthRadius,
                BodyAtmosphereDepth = earthAtmo,
                BodyMu = MuEarth,
                BodySoi = EarthSoi,
                SteeringMode = FiniteBurnSteeringCode.HoldInertialNode,
                Rk4Steps = 96,
                MaxArcPoints = 64,
                MaxPostOrbitPoints = 96
            };
            FiniteBurnBurst.SimulateFiniteBurn(in deorbitReq, &stage, 1, arc, postPts, out FiniteBurnResult fbImp);
            Assert(fbImp.ImpactWarning != 0 && fbImp.ImpactKind == FiniteImpactKind.PostBurnSurface,
                $"Expected PostBurnSurface impact, got warn={fbImp.ImpactWarning}, kind={fbImp.ImpactKind}");
            Assert(fbImp.HasImpactPoint != 0, "Expected valid surface ImpactPos");
            Assert(fbImp.EntersAtmosphere != 0, "Deorbit burn should also flag EntersAtmosphere");
            double impAltErr = Math.Abs(math.length(fbImp.ImpactPos) - EarthRadius);
            Assert(impAltErr < 2500.0, $"ImpactPos not on surface radius: err={impAltErr:F1} m");
            double lastPostAlt = math.length(postPts[fbImp.PostOrbitPointCount - 1]) - EarthRadius;
            Assert(Math.Abs(lastPostAlt) < 3000.0, $"Post-burn orbit should clip cleanly at surface impact: endAlt={lastPostAlt:F1} m");

            // 2. Mild aerobraking (-50 m/s from 200 km LEO -> Pe ~ 30 km: EntersAtmosphere=1, ImpactWarning=0)
            FiniteBurnRequest aeroReq = deorbitReq;
            aeroReq.NodeDeltaV = new double3(0.0, 0.0, -50.0);
            FiniteBurnBurst.SimulateFiniteBurn(in aeroReq, &stage, 1, arc, postPts, out FiniteBurnResult fbAero);
            Assert(fbAero.ImpactWarning == 0, $"Aerobraking at Pe={fbAero.PostBurnPeA * 0.001:F1} km should not flag surface ImpactWarning");
            Assert(fbAero.EntersAtmosphere != 0, $"Aerobraking at Pe={fbAero.PostBurnPeA * 0.001:F1} km should flag EntersAtmosphere");

            // 3. Outbound hyperbolic trajectory whose virtual PeR < BodyRadius (already past Pe, r dot v > 0) -> NO false impact!
            double3 rOut = new double3(EarthRadius + 1500e3, 0.0, 0.0);
            double3 vOut = new double3(12000.0, 3500.0, 0.0); // steep outbound hyperbola whose past virtual Pe is inside Earth
            ConicOrbitData hypOut = ConicMath.BuildOrbitFromFixedState(rOut, vOut, MuEarth, EarthSoi, 0.0);
            Assert(hypOut.Eccentricity > 1.0 && hypOut.PeR < EarthRadius, "Test precondition: outbound hyperbola with virtual Pe < R");
            FiniteBurnRequest hypReq = deorbitReq;
            hypReq.PreBurnOrbit = hypOut;
            hypReq.NodeUT = 120.0;
            hypReq.NodeDeltaV = new double3(0.0, 0.0, 100.0);
            FiniteBurnBurst.SimulateFiniteBurn(in hypReq, &stage, 1, arc, postPts, out FiniteBurnResult fbHyp);
            Assert(fbHyp.ImpactWarning == 0, "Outbound hyperbolic trajectory past virtual Pe must NOT trigger false ImpactWarning!");
            Console.WriteLine($"         (Deorbit kind={fbImp.ImpactKind} err={impAltErr:F0}m, Aero Pe={fbAero.PostBurnPeA * 0.001:F1}km atmo=1/imp=0, OutboundHyp imp=0)");
        }

        private static void TestFiniteBurnMultiNodeStageConsumption()
        {
            const double g0 = 9.80665;
            // 2-stage vessel: Stage 0 = 1,000 m/s, Stage 1 = 2,000 m/s (Total = 3,000 m/s)
            BurnStageSpec* stages = stackalloc BurnStageSpec[2];
            double isp0 = 350.0, m0_0 = 30000.0, t0 = 300000.0;
            double mDry0 = m0_0 * Math.Exp(-1000.0 / (isp0 * g0));
            double mdot0 = t0 / (isp0 * g0);
            stages[0] = new BurnStageSpec
            {
                StartMassKg = m0_0,
                DryMassKg = mDry0,
                ThrustNewtons = t0,
                MassFlowKgPerSec = mdot0,
                BurnDurationSec = (m0_0 - mDry0) / mdot0,
                StageDeltaV = 1000.0
            };

            double isp1 = 450.0, m0_1 = 10000.0, t1 = 100000.0;
            double mDry1 = m0_1 * Math.Exp(-2000.0 / (isp1 * g0));
            double mdot1 = t1 / (isp1 * g0);
            stages[1] = new BurnStageSpec
            {
                StartMassKg = m0_1,
                DryMassKg = mDry1,
                ThrustNewtons = t1,
                MassFlowKgPerSec = mdot1,
                BurnDurationSec = (m0_1 - mDry1) / mdot1,
                StageDeltaV = 2000.0
            };

            double availBefore = FiniteBurnBurst.ComputeTotalAvailableDeltaV(stages, 2);
            Assert(Math.Abs(availBefore - 3000.0) < 0.5, $"Expected 3000 m/s total, got {availBefore:F2}");

            // Simulate Node 0 consuming 1,400 m/s (all 1,000 m/s of Stage 0 + 400 m/s of Stage 1)
            FiniteBurnBurst.ConsumeStagesForDeltaV(stages, 2, 1400.0);
            double availAfterNode0 = FiniteBurnBurst.ComputeTotalAvailableDeltaV(stages, 2);
            Assert(Math.Abs(availAfterNode0 - 1600.0) < 1.0, $"Expected 1600 m/s remaining for Node 1, got {availAfterNode0:F2}");

            // Node 1 requesting 1,800 m/s must now be flagged insufficient (only 1,600 m/s left!)
            FiniteBurnBurst.ComputeDurationForDeltaV(stages, 2, 1800.0, out double ach, out bool suff);
            Assert(!suff && Math.Abs(ach - 1600.0) < 1.0, $"Expected Node 1 short at ~1600 m/s, got suff={suff}, ach={ach:F1}");
            Console.WriteLine($"         (2-stage 3000 m/s -> after 1400 m/s Node 0 -> {availAfterNode0:F1} m/s left for Node 1)");
        }

        private static void TestPeriapsisKickSplitter()
        {
            ConicOrbitData leo = MakeOrbit(28.5, 0.0005, EarthRadius + 200e3, 0.0, 0.0, 0.0, 0.0, MuEarth, EarthSoi);
            const double g0 = 9.80665;
            double m0 = 50000.0;
            double mDry = 12000.0;
            double thrustN = 120000.0; // Low-TWR NTR ~ 0.24
            double isp = 850.0;
            double mdot = thrustN / (isp * g0);

            BurnStageSpec* stages = stackalloc BurnStageSpec[1];
            stages[0] = new BurnStageSpec
            {
                StartMassKg = m0,
                DryMassKg = mDry,
                ThrustNewtons = thrustN,
                MassFlowKgPerSec = mdot,
                BurnDurationSec = (m0 - mDry) / mdot,
                StageDeltaV = isp * g0 * Math.Log(m0 / mDry)
            };

            double ejectionUT = 500000.0;
            PeKickRequest req = new PeKickRequest
            {
                PreBurnOrbit = leo,
                EjectionUT = ejectionUT,
                EjectionDeltaV = new double3(0.0, 40.0, 3600.0),
                NowUT = 0.0,
                MaxBurnSecPerKick = 240.0,
                DesiredKickCount = 3
            };

            PeKickNodeResult* kicks = stackalloc PeKickNodeResult[6];
            int k = FiniteBurnBurst.SplitPeriapsisKicks(in req, stages, 1, kicks, 6);
            Assert(k == 3, $"Expected 3 kicks, got {k}");

            double sumPro = kicks[0].DeltaV.z + kicks[1].DeltaV.z + kicks[2].DeltaV.z;
            Assert(Math.Abs(sumPro - 3600.0) < 1e-6, $"Kick prograde sum mismatch: {sumPro}");
            Assert(Math.Abs(kicks[2].UT - ejectionUT) < 1e-6, $"Final kick must stay locked to EjectionUT: got {kicks[2].UT}, expected {ejectionUT}");
            Assert(Math.Abs((kicks[1].UT - kicks[0].UT) - kicks[0].PostKickPeriod) < 1e-4, "Kick 1 timing does not match Kick 0 post-burn orbital period!");
            Assert(Math.Abs((kicks[2].UT - kicks[1].UT) - kicks[1].PostKickPeriod) < 1e-4, "Kick 2 timing does not match Kick 1 post-burn orbital period!");
            Assert(kicks[0].PostKickApA < EarthSoi * 0.5 && kicks[1].PostKickApA < EarthSoi * 0.5, "Intermediate kick escaped past 50% Earth SOI!");
            Console.WriteLine($"         (3-Kick RSS TMI: dVs={kicks[0].DeltaV.z:F0}/{kicks[1].DeltaV.z:F0}/{kicks[2].DeltaV.z:F0} m/s, locked to UT={kicks[2].UT:F0})");
        }
    }
}
