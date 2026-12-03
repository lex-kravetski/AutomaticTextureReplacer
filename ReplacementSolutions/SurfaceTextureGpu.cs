using System;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace AutomaticTextureReplacer
{
    internal static class SurfaceTextureGpu
    {
        private const string ShaderName = "Hidden/ReplacementSolutions/SurfaceTextureTransforms";
        private static readonly int s_DestinationTexture = Shader.PropertyToID("_DestinationTex");
        private static readonly int s_Operation = Shader.PropertyToID("_Operation");
        private static Material s_TransformMaterial;
        private static AssetBundle s_TransformShaderBundle;
        private static bool s_ShaderUnavailableLogged;

        internal static bool HasIncorrectNormalAtCenter(Texture source, out Color32 center)
        {
            center = default;
            if (source == null || source.width <= 0 || source.height <= 0)
                return false;

            RenderTexture previous = RenderTexture.active;
            RenderTexture target = null;
            Texture2D readback = null;
            try
            {
                target = RenderTexture.GetTemporary(1, 1, 0, RenderTextureFormat.ARGB32,
                    RenderTextureReadWrite.Linear);
                Graphics.Blit(source, target);
                RenderTexture.active = target;
                readback = new Texture2D(1, 1, TextureFormat.RGBA32, false, true);
                readback.ReadPixels(new Rect(0, 0, 1, 1), 0, 0, false);
                readback.Apply(false, false);
                center = readback.GetPixel(0, 0);
                return center.r < 254;
            }
            finally
            {
                if (readback != null) UnityEngine.Object.Destroy(readback);
                RenderTexture.active = previous;
                if (target != null) RenderTexture.ReleaseTemporary(target);
            }
        }

        internal static Texture2D TransformIncorrectNormal(Texture source)
        {
            if (source == null || source.width <= 0 || source.height <= 0)
                return null;

            Material material = GetTransformMaterial();
            if (material == null)
                return null;

            RenderTexture previous = RenderTexture.active;
            RenderTexture target = null;
            Texture2D result = null;
            try
            {
                target = RenderTexture.GetTemporary(source.width, source.height, 0,
                    RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                target.filterMode = source.filterMode;
                target.wrapModeU = source.wrapModeU;
                target.wrapModeV = source.wrapModeV;
                material.SetFloat(s_Operation, 0f);
                Graphics.Blit(source, target, material);
                RenderTexture.active = target;
                result = new Texture2D(source.width, source.height, TextureFormat.RGBA32,
                    false, true)
                {
                    name = source.name + " - Fixed Normal",
                    filterMode = source.filterMode,
                    wrapModeU = source.wrapModeU,
                    wrapModeV = source.wrapModeV,
                    anisoLevel = source.anisoLevel,
                };
                result.ReadPixels(new Rect(0, 0, source.width, source.height), 0, 0, false);
                result.Apply(false, false);
                return result;
            }
            catch
            {
                if (result != null) UnityEngine.Object.Destroy(result);
                return null;
            }
            finally
            {
                RenderTexture.active = previous;
                if (target != null) RenderTexture.ReleaseTemporary(target);
            }
        }

        internal static bool ComposeMaskAlphaOnly(Texture destination, Texture composed,
            RenderTexture output, bool isSrgb)
        {
            if (destination == null || composed == null || output == null)
                return false;

            Material material = GetTransformMaterial();
            if (material == null)
                return false;

            RenderTexture previous = RenderTexture.active;
            bool previousSrgbWrite = GL.sRGBWrite;
            try
            {
                material.SetFloat(s_Operation, 1f);
                material.SetTexture(s_DestinationTexture, destination);
                GL.sRGBWrite = isSrgb;
                Graphics.Blit(composed, output, material);
                return true;
            }
            finally
            {
                GL.sRGBWrite = previousSrgbWrite;
                RenderTexture.active = previous;
                material.SetTexture(s_DestinationTexture, null);
            }
        }

        private static Material GetTransformMaterial()
        {
            if (s_TransformMaterial != null)
                return s_TransformMaterial;

            Shader shader = Shader.Find(ShaderName);
            if (shader == null)
            {
                string assemblyPath = typeof(SurfaceTextureGpu).GetTypeInfo().Assembly.Location;
                string assemblyDirectory = string.IsNullOrWhiteSpace(assemblyPath)
                    ? null
                    : Path.GetDirectoryName(assemblyPath);
                string[] bundlePaths = new[]
                {
                    string.IsNullOrWhiteSpace(assemblyDirectory)
                        ? null
                        : Path.Combine(assemblyDirectory, "SurfaceTextureTransforms.bundle"),
                    string.IsNullOrWhiteSpace(assemblyDirectory)
                        ? null
                        : Path.Combine(assemblyDirectory, "Shaders", "SurfaceTextureTransforms.bundle"),
                    Path.Combine(Application.persistentDataPath, "Mods", "ReplacementSolutions",
                        "SurfaceTextureTransforms.bundle"),
                    Path.Combine(Application.dataPath, "..", "Mods", "ReplacementSolutions",
                        "SurfaceTextureTransforms.bundle"),
                };
                string bundlePath = bundlePaths.FirstOrDefault(File.Exists);
                if (!string.IsNullOrWhiteSpace(bundlePath))
                {
                    s_TransformShaderBundle = AssetBundle.LoadFromFile(bundlePath);
                    shader = s_TransformShaderBundle?.LoadAsset<Shader>("SurfaceTextureTransforms") ??
                        s_TransformShaderBundle?.LoadAsset<Shader>("assets/surfacetexturetransforms.shader");
                }
            }
            if (shader == null)
            {
                if (!s_ShaderUnavailableLogged)
                {
                    s_ShaderUnavailableLogged = true;
                    /* Mod.Log.Warn("GPU surface texture transform shader and its asset bundle are unavailable; normal-map fixes and GPU mask channel composition are skipped"); */;
                }
                return null;
            }

            s_TransformMaterial = new Material(shader)
            {
                hideFlags = HideFlags.HideAndDontSave,
            };
            return s_TransformMaterial;
        }
    }
}
