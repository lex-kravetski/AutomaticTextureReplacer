using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.IO.AssetDatabase;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;

namespace AutomaticTextureReplacer
{
    public sealed partial class ReplacementSolutionsUISystem
    {
        private sealed class RoadGrassMaterialDefaults
        {
            public readonly Dictionary<string, float> Floats = new Dictionary<string, float>(StringComparer.Ordinal);
            public readonly Dictionary<string, Vector4> Vectors = new Dictionary<string, Vector4>(StringComparer.Ordinal);
            public readonly Dictionary<string, Color> Colors = new Dictionary<string, Color>(StringComparer.Ordinal);
        }

        private void TryNormalizeDefaultRoadGrassMaterials(PrefabSystem prefabSystem = null)
        {
            if (!m_DefaultRoadGrassNormalizationPending)
                return;

            prefabSystem ??= World.GetExistingSystemManaged<PrefabSystem>();
            if (prefabSystem == null || m_SurfaceQuery.IsEmptyIgnoreFilter || m_RoadPrefabQuery.IsEmptyIgnoreFilter)
                return;

            if (!TryFindBuiltInGrassSurface(prefabSystem, out RenderedArea grassRendered))
                return;

            RoadGrassMaterialDefaults defaults = CreateRoadGrassMaterialDefaults(grassRendered);
            var grassMaterials = new HashSet<SurfaceAsset>();
            using (NativeArray<Entity> entities = m_RoadPrefabQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity entity in entities)
                {
                    if (!prefabSystem.TryGetPrefab<NetGeometryPrefab>(entity, out NetGeometryPrefab road) ||
                        road == null || !road.isBuiltin || !(road is RoadPrefab || road is PathwayPrefab))
                    {
                        continue;
                    }

                    CollectRoadGrassMaterials(road, grassMaterials,
                        new HashSet<NetSectionPrefab>(), new HashSet<string>(StringComparer.Ordinal));
                }
            }

            // The road query can become non-empty before its section and piece
            // prefabs are fully available. Keep the pass pending in that case
            // instead of permanently consuming the preload attempt.
            if (grassMaterials.Count == 0)
                return;

            int changed = 0;
            foreach (SurfaceAsset material in grassMaterials)
            {
                if (NormalizeRoadGrassMaterial(material, defaults))
                    changed++;
            }

            m_DefaultRoadGrassNormalizationPending = false;
        }

        private bool TryFindBuiltInGrassSurface(PrefabSystem prefabSystem, out RenderedArea grassRendered)
        {
            grassRendered = null;
            using (NativeArray<Entity> entities = m_SurfaceQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity entity in entities)
                {
                    if (!EntityManager.HasComponent<SurfaceData>(entity) ||
                        !prefabSystem.TryGetPrefab<SurfacePrefab>(entity, out SurfacePrefab candidate) ||
                        candidate == null || !candidate.isBuiltin ||
                        !candidate.TryGet<RenderedArea>(out RenderedArea rendered) || rendered == null ||
                        !IsBuiltInGrassSurface(candidate, rendered))
                    {
                        continue;
                    }

                    grassRendered = rendered;
                    return true;
                }
            }

            return false;
        }

        private static bool IsBuiltInGrassSurface(SurfacePrefab prefab, RenderedArea rendered)
        {
            Material material = rendered?.m_Material;
            if (IsGrassTextureName(ResolveTextureAsset(rendered.m_BaseColorMap)?.name) ||
                IsGrassTextureName(ResolveTextureAsset(rendered.m_NormalMap)?.name) ||
                IsGrassTextureName(GetMaterialTextureName(material, "_BaseColorMap")) ||
                IsGrassTextureName(GetMaterialTextureName(material, "_WorldspaceAlbedo")))
            {
                return true;
            }

            return IsGrassNamedForCatalog(prefab.name);
        }

        private static string GetMaterialTextureName(Material material, string property)
        {
            return material != null && material.HasProperty(property)
                ? material.GetTexture(property)?.name
                : null;
        }

        private static RoadGrassMaterialDefaults CreateRoadGrassMaterialDefaults(RenderedArea rendered)
        {
            Material sourceMaterial = rendered.m_Material;
            var defaults = new RoadGrassMaterialDefaults();

            defaults.Colors["_BaseColor"] = GetMaterialColor(sourceMaterial, "_BaseColor", rendered.m_BaseColor);
            defaults.Floats["_Metallic"] = GetMaterialFloat(sourceMaterial, "_Metallic", rendered.m_Metallic);
            defaults.Floats["_Smoothness"] = GetMaterialFloat(sourceMaterial, "_Smoothness", rendered.m_Smoothness);
            defaults.Floats["_NormalOpacity"] = GetMaterialFloat(sourceMaterial, "_NormalOpacity", rendered.m_NormalOpacity);
            defaults.Floats["_MetallicOpacity"] = GetMaterialFloat(sourceMaterial, "_MetallicOpacity", rendered.m_MetallicOpacity);
            defaults.Floats["_NormalAlphaSource"] = GetMaterialFloat(sourceMaterial, "_NormalAlphaSource", rendered.m_NormalAlphaSource);
            defaults.Floats["_MetallicAlphaSource"] = GetMaterialFloat(sourceMaterial, "_MetallicAlphaSource", rendered.m_MetallicAlphaSource);
            defaults.Floats["_WorldspaceUVScale"] = GetMaterialFloat(sourceMaterial, "_WorldspaceUVScale", rendered.m_UVScale);
            defaults.Floats["colossal_EdgeNormal"] = GetMaterialFloat(sourceMaterial, "colossal_EdgeNormal", rendered.m_EdgeNormal);
            defaults.Vectors["colossal_EdgeFadeRange"] = GetMaterialVector(sourceMaterial, "colossal_EdgeFadeRange",
                new Vector4(rendered.m_EdgeFadeRange.x, rendered.m_EdgeFadeRange.y, 0f, 0f));
            defaults.Vectors["colossal_EdgeNormalRange"] = GetMaterialVector(sourceMaterial, "colossal_EdgeNormalRange",
                new Vector4(rendered.m_EdgeNormalRange.x, rendered.m_EdgeNormalRange.y, 0f, 0f));
            defaults.Vectors["colossal_EdgeNoise"] = GetMaterialVector(sourceMaterial, "colossal_EdgeNoise",
                new Vector4(rendered.m_EdgeNoise.x, rendered.m_EdgeNoise.y, 0f, 0f));
            return defaults;
        }

        private static void CollectRoadGrassMaterials(NetGeometryPrefab road, HashSet<SurfaceAsset> materials,
            HashSet<NetSectionPrefab> visitedSections, HashSet<string> visitedPieces)
        {
            foreach (NetSectionInfo sectionInfo in road.m_Sections ?? Array.Empty<NetSectionInfo>())
            {
                if (sectionInfo?.m_Section != null)
                    CollectRoadGrassMaterials(sectionInfo.m_Section, materials, visitedSections, visitedPieces);
            }
        }

        private static void CollectRoadGrassMaterials(NetSectionPrefab section, HashSet<SurfaceAsset> materials,
            HashSet<NetSectionPrefab> visitedSections, HashSet<string> visitedPieces)
        {
            if (section == null || !visitedSections.Add(section))
                return;

            foreach (NetSubSectionInfo subSection in section.m_SubSections ?? Array.Empty<NetSubSectionInfo>())
            {
                if (subSection?.m_Section != null)
                    CollectRoadGrassMaterials(subSection.m_Section, materials, visitedSections, visitedPieces);
            }

            foreach (NetPieceInfo pieceInfo in section.m_Pieces ?? Array.Empty<NetPieceInfo>())
            {
                NetPiecePrefab piece = pieceInfo?.m_Piece;
                if (piece == null || !visitedPieces.Add(piece.GetPrefabID().ToString()))
                    continue;

                foreach (SurfaceAsset material in piece.surfaceAssets ?? Array.Empty<SurfaceAsset>())
                {
                    if (material != null && IsRoadGrassMaterial(material))
                        materials.Add(material);
                }
            }
        }

        private static bool IsRoadGrassMaterial(SurfaceAsset material)
        {
            bool loaded = false;
            try
            {
                material.LoadProperties(false);
                loaded = true;
                Material template = material.GetTemplateMaterial();
                string materialName = template?.name ?? string.Empty;
                if (materialName.StartsWith("Batch (", StringComparison.Ordinal) && materialName.EndsWith(")", StringComparison.Ordinal))
                    materialName = materialName.Substring(7, materialName.Length - 8);
                if (material.name.StartsWith("RoadGrass", StringComparison.OrdinalIgnoreCase) ||
                    materialName.StartsWith("RoadGrass", StringComparison.OrdinalIgnoreCase))
                    return true;

                return material.textures != null &&
                    material.textures.TryGetValue("_WorldspaceAlbedo", out TextureAsset color) &&
                    IsGrassTextureName(color?.name);
            }
            finally
            {
                if (loaded)
                    material.UnloadProperties();
            }
        }

        private static bool NormalizeRoadGrassMaterial(SurfaceAsset material, RoadGrassMaterialDefaults defaults)
        {
            bool loaded = false;
            bool keepLoaded = false;
            try
            {
                material.LoadProperties(false);
                loaded = true;
                Material template = material.GetTemplateMaterial();
                if (template == null)
                    return false;

                var floats = material.floats.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
                var vectors = material.vectors.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
                var colors = material.colors.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
                bool changed = false;
                if (template.HasProperty("_BaseColor") &&
                    (!colors.TryGetValue("_BaseColor", out Color currentBaseColor) ||
                     !ApproximatelyEqual(currentBaseColor, defaults.Colors["_BaseColor"])))
                {
                    colors["_BaseColor"] = defaults.Colors["_BaseColor"];
                    changed = true;
                }

                foreach (KeyValuePair<string, float> value in defaults.Floats)
                {
                    if (!template.HasProperty(value.Key))
                        continue;
                    if (floats.TryGetValue(value.Key, out float current) && Mathf.Approximately(current, value.Value))
                        continue;
                    floats[value.Key] = value.Value;
                    changed = true;
                }
                foreach (KeyValuePair<string, Vector4> value in defaults.Vectors)
                {
                    if (!template.HasProperty(value.Key))
                        continue;
                    if (vectors.TryGetValue(value.Key, out Vector4 current) && ApproximatelyEqual(current, value.Value))
                        continue;
                    vectors[value.Key] = value.Value;
                    changed = true;
                }

                if (!changed)
                    return false;
                material.UpdateFloats(floats);
                material.UpdateVectors(vectors);
                material.UpdateColors(colors);
                keepLoaded = true;
                return true;
            }
            finally
            {
                if (loaded && !keepLoaded)
                    material.UnloadProperties();
            }
        }

        private static Color GetMaterialColor(Material material, string property, Color fallback)
        {
            return material != null && material.HasProperty(property) ? material.GetColor(property) : fallback;
        }

        private static float GetMaterialFloat(Material material, string property, float fallback)
        {
            return material != null && material.HasProperty(property) ? material.GetFloat(property) : fallback;
        }

        private static Vector4 GetMaterialVector(Material material, string property, Vector4 fallback)
        {
            return material != null && material.HasProperty(property) ? material.GetVector(property) : fallback;
        }

        private static bool IsGrassTextureName(string name)
        {
            return !string.IsNullOrWhiteSpace(name) &&
                (name.StartsWith("Grass01_", StringComparison.OrdinalIgnoreCase) ||
                 name.IndexOf("grass", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static bool ApproximatelyEqual(Color first, Color second)
        {
            return Mathf.Abs(first.r - second.r) < 0.0001f &&
                Mathf.Abs(first.g - second.g) < 0.0001f &&
                Mathf.Abs(first.b - second.b) < 0.0001f &&
                Mathf.Abs(first.a - second.a) < 0.0001f;
        }

        private static bool ApproximatelyEqual(Vector4 first, Vector4 second)
        {
            return Mathf.Abs(first.x - second.x) < 0.0001f &&
                Mathf.Abs(first.y - second.y) < 0.0001f &&
                Mathf.Abs(first.z - second.z) < 0.0001f &&
                Mathf.Abs(first.w - second.w) < 0.0001f;
        }

    }
}
