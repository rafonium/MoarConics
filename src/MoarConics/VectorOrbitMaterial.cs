using UnityEngine;

namespace MoarConics
{
    /// <summary>
    /// Procedural 2-Band High-Precision Anti-Aliased Texture Atlas using Unity's built-in 1:1
    /// <c>Sprites/Default</c> shader (exact 1.0x vertexColor * texture alpha, Cull Off, ZWrite Off,
    /// ZTest LEqual for native 3D planet depth occlusion &amp; clean 2D overlay on Layer 31).
    ///
    /// Replaces KSP's stock <c>orbitLinesMaterial</c> (<c>Particles/Alpha Blended</c>), whose hardcoded
    /// 2.0x RGB/Alpha multiplier blew out line colors, crushed AA feathering, and destroyed translucency.
    ///
    /// Atlas UV layout (128x64 RGBA32, bilinear clamped):
    /// - Band 0 (Solid AA Ribbon):  V in [0.03, 0.47], U = 0.50 -> silky Gaussian/smoothstep AA edges.
    /// - Band 1 (Rounded Capsule):  V in [0.53, 0.97], U in [0.03, 0.97] -> SDF rounded-cap dashes &amp; circular AA dots.
    /// </summary>
    internal sealed class VectorOrbitMaterial
    {
        public const float SolidU = 0.50f;
        public const float SolidV0 = 0.03f;
        public const float SolidV1 = 0.47f;

        public const float CapU0 = 0.03f;
        public const float CapU1 = 0.97f;
        public const float CapUMid = 0.50f;
        public const float CapV0 = 0.53f;
        public const float CapV1 = 0.97f;

        // Extra half-width room for clean sub-pixel AA feather outside the crisp visual core
        public const float WidthAaScale = 1.65f;

        private Texture2D atlasTexture;
        private Material material;
        private bool loggedShader;

        public Material Material => material;
        public bool IsDoubleIntensityFallback { get; private set; }

        public bool EnsureReady()
        {
            if (material != null && atlasTexture != null)
                return true;

            if (atlasTexture == null)
                atlasTexture = BuildAaAtlasTexture();

            // Prefer Unity's 1:1 premultiplied alpha Sprites/Default (ZWrite Off, ZTest LEqual, Cull Off, exact RGBA!)
            Shader sh = Shader.Find("Sprites/Default");
            IsDoubleIntensityFallback = false;

            if (sh != null)
            {
                material = new Material(sh)
                {
                    name = "MoarConics_VectorOrbitAAMaterial",
                    hideFlags = HideFlags.HideAndDontSave,
                    mainTexture = atlasTexture,
                    renderQueue = 3010
                };
                if (material.HasProperty("_Color"))
                    material.SetColor("_Color", Color.white);
            }
            else
            {
                Material stockMat = MapView.fetch != null ? MapView.fetch.orbitLinesMaterial : null;
                if (stockMat == null)
                    return false;

                material = new Material(stockMat)
                {
                    name = "MoarConics_VectorOrbitAAMaterial_Fallback",
                    hideFlags = HideFlags.HideAndDontSave,
                    mainTexture = atlasTexture,
                    renderQueue = 3010
                };
                if (material.HasProperty("_Color"))
                    material.SetColor("_Color", Color.white);
                IsDoubleIntensityFallback = true;
            }

            if (!loggedShader)
            {
                loggedShader = true;
                Debug.Log($"[MoarConics] VectorOrbitMaterial ready | Shader={material.shader?.name ?? "null"} | DoubleFallback={IsDoubleIntensityFallback}");
            }

            return true;
        }

        public void Dispose()
        {
            if (material != null)
            {
                Object.Destroy(material);
                material = null;
            }
            if (atlasTexture != null)
            {
                Object.Destroy(atlasTexture);
                atlasTexture = null;
            }
        }

        /// <summary>
        /// Generates a 128x64 high-precision dual-band SDF anti-aliased texture calibrated for 1:1 alpha blending:
        /// Band 0 (rows 0..31): crisp core (0.00..0.34) with gentle perceptual smoothstep AA falloff (0.34..0.94).
        /// Band 1 (rows 32..63): symmetric radial SDF for silky rounded-cap dashes and crisp circular AA dots.
        /// </summary>
        private static Texture2D BuildAaAtlasTexture()
        {
            const int w = 128;
            const int h = 64;
            Texture2D tex = new Texture2D(w, h, TextureFormat.RGBA32, false, false)
            {
                name = "MoarConics_OrbitAAAtlas",
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                anisoLevel = 0
            };

            Color32[] pixels = new Color32[w * h];

            // Band 0: continuous AA ribbon
            for (int y = 0; y < 32; y++)
            {
                float vNorm = (y + 0.5f) / 32f;
                float dv = Mathf.Abs(vNorm - 0.5f) * 2f;
                float alpha = 1f - SmoothStep(0.32f, 0.94f, dv);
                byte aByte = (byte)Mathf.RoundToInt(Mathf.Clamp01(alpha) * 255f);
                Color32 c = new Color32(255, 255, 255, aByte);
                int row = y * w;
                for (int x = 0; x < w; x++)
                    pixels[row + x] = c;
            }

            // Band 1: high-resolution circular/capsule SDF
            for (int y = 32; y < 64; y++)
            {
                float vNorm = (y - 32 + 0.5f) / 32f;
                float dy = (vNorm - 0.5f) * 2f;
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    float uNorm = (x + 0.5f) / (float)w;
                    float dx = (uNorm - 0.5f) * 2f;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    float alpha = 1f - SmoothStep(0.32f, 0.94f, dist);
                    byte aByte = (byte)Mathf.RoundToInt(Mathf.Clamp01(alpha) * 255f);
                    pixels[row + x] = new Color32(255, 255, 255, aByte);
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(false, true);
            return tex;
        }

        private static float SmoothStep(float edge0, float edge1, float x)
        {
            float t = Mathf.Clamp01((x - edge0) / (edge1 - edge0));
            return t * t * (3f - 2f * t);
        }
    }
}
