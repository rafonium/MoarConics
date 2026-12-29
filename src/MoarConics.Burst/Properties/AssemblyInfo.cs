using System.Reflection;
using System.Runtime.InteropServices;

[assembly: AssemblyTitle("MoarConics.Burst")]
[assembly: AssemblyDescription("KSPBurst LLVM-12 AVX2 orbital mechanics, Patched Conics, Targeting, SOI, Lambert, and Porkchop math kernels for MoarConics.")]
[assembly: AssemblyCompany("rafonium")]
[assembly: AssemblyProduct("MoarConics")]
[assembly: ComVisible(false)]

[assembly: AssemblyVersion("0.5.0.0")]
[assembly: AssemblyFileVersion("0.5.0.0")]

[assembly: KSPAssembly("MoarConics.Burst", 0, 5, 0)]
[assembly: KSPAssemblyDependency("KSPBurst", 1, 7, 4)]
