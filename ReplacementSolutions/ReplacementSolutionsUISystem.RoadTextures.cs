using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Colossal.Json;
using Colossal.IO.AssetDatabase;
using Game.Prefabs;
using Game.Rendering;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;

namespace AutomaticTextureReplacer
{
    public sealed partial class ReplacementSolutionsUISystem
    {
        private int m_RoadTextureFrameCounter;
        private static Texture2D s_NeutralRoadNormalTexture;

        private static Texture2D GetNeutralRoadNormalTexture()
        {
            if (s_NeutralRoadNormalTexture != null) return s_NeutralRoadNormalTexture;

            s_NeutralRoadNormalTexture = new Texture2D(1, 1, TextureFormat.RGBA32, false, true)
            {
                name = "ReplacementSolutions Neutral Road Normal",
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Point,
            };
            s_NeutralRoadNormalTexture.SetPixel(0, 0, new Color32(255, 128, 128, 128));
            s_NeutralRoadNormalTexture.Apply(false, false);
            return s_NeutralRoadNormalTexture;
        }

        private sealed class RoadTextureGenerationState
        {
            public CancellationTokenSource Cancellation { get; set; }
            public CancellationToken Token { get; set; }
            public Task Task { get; set; }
            public TaskCompletionSource<bool> Completion { get; set; }
            public bool CaptureFinished { get; set; }
            public Exception CaptureError { get; set; }
            public RoadTextureRule PendingRule { get; set; }
            public int CaptureAfterFrame { get; set; }
        }

        private void GenerateChangedRoadAreaTextures(string oldJson, string newJson)
        {
            List<RoadTextureRule> oldRules = ParseRoadTextureRules(oldJson);
            List<RoadTextureRule> newRules = ParseRoadTextureRules(newJson);
            var newRuleIds = new HashSet<int>(newRules.Select(item => item.id));
            foreach (RoadTextureRule oldRule in oldRules)
                if (!newRuleIds.Contains(oldRule.id))
                {
                    CancelRoadTextureGeneration(oldRule.id, removeState: true);
                    m_PendingRoadReplacementRules.Remove(oldRule.id);
                    DeleteGeneratedRoadTextures(oldRule.id);
                    RoadReplacementSystem.QueueRemoveRule(oldRule.id);
                }
            foreach (RoadTextureRule rule in newRules)
            {
                RoadTextureRule oldRule = oldRules.FirstOrDefault(item => item.id == rule.id);
                if (RoadAreaMappingsEqual(oldRule?.roadAreaReplacements, rule.roadAreaReplacements))
                    continue;

                RoadTextureGenerationState generation = BeginRoadTextureGeneration(rule.id);
                if (rule.roadAreaReplacements == null || rule.roadAreaReplacements.Count == 0)
                {
                    DeleteGeneratedRoadTextures(rule.id);
                    generation.CaptureFinished = true;
                    CompleteRoadTexturePreparation(generation);
                    continue;
                }
                generation.PendingRule = rule;
                generation.CaptureAfterFrame = m_RoadTextureFrameCounter + 1;
            }
        }

        private void TryScheduleRoadTexturePreGeneration()
        {
            if (m_RoadStartupTexturePreGenerationScheduled || !m_RoadCatalogBuildCompleted || !m_SurfaceCatalogBuildStarted)
                return;
            if (!m_RoadDefiningTextures.TryGetValue("_BaseColorMap", out TextureAsset baseColor) || baseColor == null)
                return;

            m_RoadStartupTexturePreGenerationScheduled = true;
            List<RoadTextureRule> rules = ParseRoadTextureRules(Mod.Settings?.RoadRulesJson ?? "[]");
            RoadTextureRule[] rulesToGenerate = rules
                .Where(rule => rule != null && rule.roadAreaReplacements != null && rule.roadAreaReplacements.Count != 0)
                .ToArray();
            if (rulesToGenerate.Length == 0)
            {
                /* Mod.Log.Info("Road startup texture capture skipped: no saved road rules have area replacements") */;
                return;
            }

            foreach (RoadTextureRule rule in rulesToGenerate)
            {
                RoadTextureGenerationState generation = BeginRoadTextureGeneration(rule.id);
                generation.PendingRule = rule;
                generation.CaptureAfterFrame = m_RoadTextureFrameCounter + 1;
            }

            /* Mod.Log.InfoFormat("Road startup texture source capture scheduled: rules={0}, areaReplacements={1}",
                rulesToGenerate.Length,
                rulesToGenerate.Sum(rule => rule.roadAreaReplacements.Count)) */;
        }

        private void CompleteRoadTexturePreparation(RoadTextureGenerationState generation)
        {
            if (!generation.CaptureFinished) return;

            if (generation.Token.IsCancellationRequested)
            {
                generation.Completion.TrySetCanceled();
                return;
            }
            if (generation.CaptureError != null)
            {
                generation.Completion.TrySetException(generation.CaptureError);
                return;
            }

            generation.Completion.TrySetResult(true);
        }

        private RoadTextureGenerationState BeginRoadTextureGeneration(int ruleId)
        {
            lock (m_RoadTextureGenerationLock)
            {
                if (m_RoadTextureGenerationStates.TryGetValue(ruleId, out RoadTextureGenerationState previous))
                    CancelRoadTextureGenerationState(previous);
                var state = new RoadTextureGenerationState
                {
                    Cancellation = new CancellationTokenSource(),
                    Completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
                };
                state.Token = state.Cancellation.Token;
                state.Task = state.Completion.Task;
                m_RoadTextureGenerationStates[ruleId] = state;
                return state;
            }
        }

        private void CancelRoadTextureGeneration(int ruleId, bool removeState)
        {
            lock (m_RoadTextureGenerationLock)
            {
                if (!m_RoadTextureGenerationStates.TryGetValue(ruleId, out RoadTextureGenerationState state)) return;
                CancelRoadTextureGenerationState(state);
                if (removeState) m_RoadTextureGenerationStates.Remove(ruleId);
            }
        }

        private static void CancelRoadTextureGenerationState(RoadTextureGenerationState state)
        {
            if (state?.Cancellation == null) return;
            state.Cancellation.Cancel();
            state.Completion?.TrySetCanceled();
            if (state.Task == null)
                state.Cancellation.Dispose();
            else
                state.Task.ContinueWith(_ => state.Cancellation.Dispose(), TaskScheduler.Default);
        }

        private void ProcessRoadTextureGenerationTasks()
        {
            m_RoadTextureFrameCounter++;
            foreach (KeyValuePair<int, RoadTextureGenerationState> entry in m_RoadTextureGenerationStates.ToArray())
            {
                RoadTextureGenerationState state = entry.Value;
                if (state.PendingRule != null && m_RoadTextureFrameCounter >= state.CaptureAfterFrame)
                {
                    RoadTextureRule rule = state.PendingRule;
                    state.PendingRule = null;
                    try
                    {
                        GenerateRoadRuleTextures(rule, state);
                    }
                    catch (Exception exception)
                    {
                        state.CaptureError = exception;
                        /* Mod.Log.Error(exception, "Could not prepare road replacement textures for rule " + rule.id); */;
                    }
                    state.CaptureFinished = true;
                    CompleteRoadTexturePreparation(state);
                }
                if (state.Task == null || !state.Task.IsCompleted) continue;

                lock (m_RoadTextureGenerationLock)
                {
                    if (m_RoadTextureGenerationStates.TryGetValue(entry.Key, out RoadTextureGenerationState current) &&
                        ReferenceEquals(current, state))
                        m_RoadTextureGenerationStates.Remove(entry.Key);
                    else
                        continue;
                }

                bool succeeded = state.Task.Status == TaskStatus.RanToCompletion;
                if (state.Task.IsFaulted)
                    /* Mod.Log.Error(state.Task.Exception, "Road texture source capture failed for rule " + entry.Key); */ { }
                else if (succeeded)
                    {
                        /* Mod.Log.InfoFormat("Road texture source capture completed: ruleId='{0}'", entry.Key) */;
                    }

                state.Cancellation.Dispose();
                if (m_PendingRoadReplacementRules.Remove(entry.Key))
                {
                    if (succeeded)
                    {
                        RoadReplacementSystem.QueueReplacement(
                            entry.Key.ToString(), Mod.Settings?.RoadRulesJson ?? "[]");
                        /* Mod.Log.InfoFormat("Road replacement queued after texture preparation: ruleId='{0}'", entry.Key) */;
                    }
                    else
                    {
                        /* Mod.Log.WarnFormat("Road replacement was not started because texture preparation did not complete: ruleId='{0}'", entry.Key) */;
                    }
                }
            }
        }

        private static bool RoadAreaMappingsEqual(Dictionary<string, string> first, Dictionary<string, string> second)
        {
            first = first ?? new Dictionary<string, string>();
            second = second ?? new Dictionary<string, string>();
            if (first.Count != second.Count) return false;
            foreach (KeyValuePair<string, string> entry in first)
                if (!second.TryGetValue(entry.Key, out string other) || !string.Equals(entry.Value, other, StringComparison.Ordinal))
                    return false;
            return true;
        }

        private static List<RoadTextureRule> ParseRoadTextureRules(string json)
        {
            try
            {
                return JSON.MakeInto<List<RoadTextureRule>>(JSON.Load(json ?? "[]")) ?? new List<RoadTextureRule>();
            }
            catch (Exception)
            {
                /* Mod.Log.Warn(exception, "Could not read road texture replacement rules") */;
                return new List<RoadTextureRule>();
            }
        }

        private void GenerateRoadRuleTextures(RoadTextureRule rule, RoadTextureGenerationState generation)
        {
            /* Mod.Log.InfoFormat(
                "Road texture source preparation started: ruleId={0}, mappings={1}, sourceIds=[{2}]",
                rule.id,
                rule.roadAreaReplacements?.Count ?? 0,
                string.Join(",", rule.sourceRoadIds ?? new List<string>())); */;
            RoadTextureSourceRegistry.ClearRule(rule.id);

            var replacementSurfaces = new Dictionary<string, RoadSurfaceInfo>(StringComparer.Ordinal);
            using (NativeArray<Entity> entities = m_SurfaceQuery.ToEntityArray(Allocator.Temp))
            {
                PrefabSystem prefabSystem = World.GetExistingSystemManaged<PrefabSystem>();
                foreach (Entity entity in entities)
                {
                    if (!prefabSystem.TryGetPrefab<SurfacePrefab>(entity, out SurfacePrefab surface) || surface == null ||
                        !surface.TryGet<RenderedArea>(out RenderedArea renderedArea) || renderedArea == null)
                        continue;
                    Material runtimeMaterial = null;
                    if (m_AreaBatchSystem != null && EntityManager.HasComponent<RenderedAreaData>(entity))
                    {
                        int batchIndex = EntityManager.GetComponentData<RenderedAreaData>(entity).m_BatchIndex;
                        if (batchIndex >= 0 && batchIndex < m_AreaBatchSystem.GetBatchCount())
                            m_AreaBatchSystem.GetAreaBatch(batchIndex, out _, out _, out _, out runtimeMaterial, out _, out _, out _);
                    }
                    replacementSurfaces[surface.GetPrefabID().ToString()] = new RoadSurfaceInfo(
                        entity, surface, renderedArea, runtimeMaterial);
                }
            }

            DeleteGeneratedRoadTextures(rule.id);
            foreach (KeyValuePair<string, string> replacement in rule.roadAreaReplacements ?? new Dictionary<string, string>())
            {
                if (string.IsNullOrWhiteSpace(replacement.Value)) continue;
                string sourceRegionId = RoadAtlasRegions.GetReplacementSourceRegionId(replacement.Key);
                RoadAtlasRegion region = RoadAtlasRegions.FindRegion(sourceRegionId);
                if (region == null)
                {
                    /* Mod.Log.WarnFormat("Road texture replacement region is not defined: area='{0}'", replacement.Key) */;
                    continue;
                }
                if (!replacementSurfaces.TryGetValue(replacement.Value, out RoadSurfaceInfo replacementInfo))
                {
                    /* Mod.Log.WarnFormat("Road texture replacement surface was not found: surfaceId='{0}', area='{1}'", replacement.Value, region.Name) */;
                    continue;
                }

                string colorProperty = region.GetDestinationProperty("_BaseColorMap");
                string normalProperty = region.GetDestinationProperty("_NormalMap");
                string maskProperty = region.GetDestinationProperty("_MaskMap");
                Material replacementMaterial = replacementInfo.RenderedArea.m_Material != null
                    ? replacementInfo.RenderedArea.m_Material
                    : replacementInfo.RuntimeMaterial;
                RoadTextureSourceRegistry.RegisterMaterialParameters(rule.id, sourceRegionId,
                    CaptureRoadSurfaceMaterialParameters(replacementInfo, replacementMaterial));
                CaptureRoadSurfaceTexture(rule.id, region, replacementInfo, "_BaseColorMap", colorProperty);
                CaptureRoadSurfaceTexture(rule.id, region, replacementInfo, "_NormalMap", normalProperty);
                CaptureRoadSurfaceTexture(rule.id, region, replacementInfo, "_MaskMap", maskProperty);
                if (sourceRegionId == "ruts")
                {
                    // The updated gravel-road rut layer uses TiremarkConcrete's
                    // ordinary material slots. Keep aliases for an alternate
                    // Dirt world-space representation as well.
                    CaptureRoadSurfaceTexture(rule.id, region, replacementInfo, "_BaseColorMap", "_WorldspaceAlbedo");
                    CaptureRoadSurfaceTexture(rule.id, region, replacementInfo, "_NormalMap", "_WorldspaceNormalMap");
                    CaptureRoadSurfaceTexture(rule.id, region, replacementInfo, "_MaskMap", "_WorldspaceMaskMap");
                }
                if (sourceRegionId == "roadway")
                {
                    // Gravel intersections use the direct GravelLane material
                    // slots for their carriageway. Keep direct aliases in
                    // addition to the normal RoadEU world-space slots.
                    CaptureRoadSurfaceTexture(rule.id, region, replacementInfo, "_BaseColorMap", "_BaseColorMap");
                    CaptureRoadSurfaceTexture(rule.id, region, replacementInfo, "_NormalMap", "_NormalMap");
                    CaptureRoadSurfaceTexture(rule.id, region, replacementInfo, "_MaskMap", "_MaskMap");
                }
                if (sourceRegionId == "bike" || sourceRegionId == "tram")
                {
                    // Bike Path Surface can be represented by either the
                    // world-space slots or the ordinary surface slots,
                    // depending on the road/lane prefab using it.
                    CaptureRoadSurfaceTexture(rule.id, region, replacementInfo, "_BaseColorMap", "_BaseColorMap");
                    CaptureRoadSurfaceTexture(rule.id, region, replacementInfo, "_NormalMap", "_NormalMap");
                    CaptureRoadSurfaceTexture(rule.id, region, replacementInfo, "_MaskMap", "_MaskMap");
                }
                // Tiled materials exist in both world-space and atlas-backed
                // variants. Keep aliases for the atlas slots as well, so a
                // Tiled Median piece is replaced regardless of which shader
                // variant the game selected for that piece.
                if (sourceRegionId == "tiled" || sourceRegionId == "tiled-median" ||
                    sourceRegionId == "tiled-transition-roadway" || sourceRegionId == "tiled-transition-median-end")
                {
                    CaptureRoadSurfaceTexture(rule.id, region, replacementInfo, "_BaseColorMap", "_BaseColorMap");
                    CaptureRoadSurfaceTexture(rule.id, region, replacementInfo, "_NormalMap", "_NormalMap");
                    CaptureRoadSurfaceTexture(rule.id, region, replacementInfo, "_MaskMap", "_MaskMap");
                }
            }

            /* Mod.Log.InfoFormat("Road texture inputs captured without atlas baking: ruleId='{0}', mappedRegions={1}",
                rule.id, (rule.roadAreaReplacements ?? new Dictionary<string, string>()).Count) */;
        }

        private RoadSurfaceMaterialParameters CaptureRoadSurfaceMaterialParameters(RoadSurfaceInfo surfaceInfo,
            Material material)
        {
            RenderedArea renderedArea = surfaceInfo.RenderedArea;
            var parameters = new RoadSurfaceMaterialParameters();
            parameters.Colors["_BaseColor"] = material != null && material.HasProperty(s_BaseColorProperty)
                ? material.GetColor(s_BaseColorProperty) : renderedArea.m_BaseColor;
            parameters.Floats["_Metallic"] = material != null && material.HasProperty(s_MetallicProperty)
                ? material.GetFloat(s_MetallicProperty) : renderedArea.m_Metallic;
            parameters.Floats["_Smoothness"] = material != null && material.HasProperty(s_SmoothnessProperty)
                ? material.GetFloat(s_SmoothnessProperty) : renderedArea.m_Smoothness;
            parameters.Floats["_NormalOpacity"] = material != null && material.HasProperty(s_NormalOpacityProperty)
                ? material.GetFloat(s_NormalOpacityProperty) : renderedArea.m_NormalOpacity;
            parameters.Floats["_NormalAlphaSource"] = material != null && material.HasProperty(s_NormalAlphaSourceProperty)
                ? material.GetFloat(s_NormalAlphaSourceProperty) : renderedArea.m_NormalAlphaSource;
            parameters.Floats["_MetallicOpacity"] = material != null && material.HasProperty(s_MetallicOpacityProperty)
                ? material.GetFloat(s_MetallicOpacityProperty) : renderedArea.m_MetallicOpacity;
            parameters.Floats["_MetallicAlphaSource"] = material != null && material.HasProperty(s_MetallicAlphaSourceProperty)
                ? material.GetFloat(s_MetallicAlphaSourceProperty) : renderedArea.m_MetallicAlphaSource;
            parameters.Floats["colossal_EdgeNormal"] = material != null && material.HasProperty(s_EdgeNormalProperty)
                ? material.GetFloat(s_EdgeNormalProperty) : renderedArea.m_EdgeNormal;

            Vector4 edgeFadeRange = new Vector4(renderedArea.m_EdgeFadeRange.x, renderedArea.m_EdgeFadeRange.y, 0f, 0f);
            if (material != null && material.HasProperty(s_EdgeFadeRangeProperty))
                edgeFadeRange = material.GetVector(s_EdgeFadeRangeProperty);
            parameters.Vectors["colossal_EdgeFadeRange"] = edgeFadeRange;

            Vector4 edgeNormalRange = new Vector4(renderedArea.m_EdgeNormalRange.x, renderedArea.m_EdgeNormalRange.y, 0f, 0f);
            if (material != null && material.HasProperty(s_EdgeNormalRangeProperty))
                edgeNormalRange = material.GetVector(s_EdgeNormalRangeProperty);
            parameters.Vectors["colossal_EdgeNormalRange"] = edgeNormalRange;

            Vector4 edgeNoise = new Vector4(renderedArea.m_EdgeNoise.x, renderedArea.m_EdgeNoise.y, 0f, 0f);
            if (material != null && material.HasProperty(s_EdgeNoiseProperty))
                edgeNoise = material.GetVector(s_EdgeNoiseProperty);
            parameters.Vectors["colossal_EdgeNoise"] = edgeNoise;

            CaptureOptionalMaterialColor(parameters, material, "_SpecColor");
            CaptureOptionalMaterialColor(parameters, material, "_SpecularColor");
            CaptureOptionalMaterialFloat(parameters, material, "_Specular");
            CaptureOptionalMaterialFloat(parameters, material, "_IOR");
            CaptureOptionalMaterialFloat(parameters, material, "_Reflectance");
            CaptureOptionalMaterialTextureScale(parameters, material, "_BaseColorMap");
            CaptureOptionalMaterialTextureScale(parameters, material, "_WorldspaceAlbedo");
            // RoadGrass uses this scalar in the same worldspace material path
            // as the roadway. Preserve it from the selected replacement so a
            // replacement does not inherit the built-in grass scale/tint
            // combination that can make the result appear nearly black.
            /* CaptureOptionalMaterialFloat(parameters, material, "_WorldspaceUVScale"); */
            float textureUvScale = Mathf.Abs(renderedArea.m_UVScale);
            string scaleSource = "RenderedArea.m_UVScale";
            if (TryReadSurfaceUvScale(surfaceInfo.Entity, renderedArea,
                    out float liveUvScale, out string liveScaleSource))
            {
                textureUvScale = Mathf.Abs(liveUvScale);
                scaleSource = liveScaleSource;
            }
            if (textureUvScale <= 0.0001f) textureUvScale = 1f;
            string surfaceId = surfaceInfo.Prefab.GetPrefabID().ToString();
            float defaultUvScale = m_SurfaceScaleBaseValues.TryGetValue(surfaceId, out float capturedDefaultUvScale)
                ? Mathf.Abs(capturedDefaultUvScale)
                : textureUvScale;
            if (defaultUvScale <= 0.0001f) defaultUvScale = textureUvScale;
            parameters.DefaultTextureUvScale = defaultUvScale;
            parameters.TextureUvScale = textureUvScale > 0.0001f ? textureUvScale : 1f;
            // The generated road material and the tiling calculation must use
            // the same scale that controls the visible source surface.
            /* parameters.Floats["_WorldspaceUVScale"] = textureUvScale; */
            /* Mod.Log.InfoFormat(
                "Road source scale captured: surface='{0}', defaultUvScale={1}, uvScale={2}, source='{3}', renderedAreaUvScale={4}",
                surfaceInfo.Prefab.name,
                defaultUvScale,
                textureUvScale,
                scaleSource ?? "<none>",
                renderedArea.m_UVScale); */
            return parameters;
        }

        private static void CaptureOptionalMaterialColor(RoadSurfaceMaterialParameters parameters, Material material,
            string property)
        {
            int propertyId = Shader.PropertyToID(property);
            if (material != null && material.HasProperty(propertyId))
                parameters.Colors[property] = material.GetColor(propertyId);
        }

        private static void CaptureOptionalMaterialFloat(RoadSurfaceMaterialParameters parameters, Material material,
            string property)
        {
            int propertyId = Shader.PropertyToID(property);
            if (material != null && material.HasProperty(propertyId))
                parameters.Floats[property] = material.GetFloat(propertyId);
        }

        private static void CaptureOptionalMaterialTextureScale(RoadSurfaceMaterialParameters parameters,
            Material material, string property)
        {
            int propertyId = Shader.PropertyToID(property);
            if (material != null && material.HasProperty(propertyId))
                parameters.TextureScales[property] = material.GetTextureScale(propertyId);
        }

        private static void CaptureRoadSurfaceTexture(int ruleId, RoadAtlasRegion region, RoadSurfaceInfo replacement,
            string sourceProperty, string destinationProperty)
        {
            string alternateMaterialProperty = destinationProperty == "_WorldspaceAlbedo" ||
                destinationProperty == "_WorldspaceNormalMap" ||
                destinationProperty == "_WorldspaceMaskMap"
                ? destinationProperty
                : null;
            if (!TryGetRenderedAreaTexture(replacement.RenderedArea, replacement.RuntimeMaterial,
                sourceProperty, alternateMaterialProperty, out TextureAsset asset, out Texture materialTexture))
            {
                if (region.Id == "ruts")
                    /* Mod.Log.WarnFormat("Road rut source map missing: ruleId={0}, surface='{1}', sourceProperty='{2}', destinationProperty='{3}'",
                        ruleId, replacement.Prefab?.name ?? "<none>", sourceProperty, destinationProperty); */ { }
                /* if (sourceProperty == "_NormalMap")
                {
                    Material prefabMaterial = replacement.RenderedArea.m_Material;
                    bool prefabHasProperty = prefabMaterial != null && prefabMaterial.HasProperty(s_NormalMapProperty);
                    bool runtimeHasProperty = replacement.RuntimeMaterial != null &&
                        replacement.RuntimeMaterial.HasProperty(s_NormalMapProperty);
                    Texture prefabTexture = prefabHasProperty
                        ? prefabMaterial.GetTexture(s_NormalMapProperty)
                        : null;
                    Texture runtimeTexture = runtimeHasProperty
                        ? replacement.RuntimeMaterial.GetTexture(s_NormalMapProperty)
                        : null;
                    Mod.Log.WarnFormat(
                        "Road replacement normal source was not captured: ruleId={0}, region='{1}', surface='{2}', renderedAreaGuid='{3}', prefabMaterial='{4}', prefabHasNormalProperty={5}, prefabNormalTexture='{6}', runtimeMaterial='{7}', runtimeHasNormalProperty={8}, runtimeNormalTexture='{9}'",
                        ruleId, region.Id, replacement.Prefab.name,
                        replacement.RenderedArea.m_NormalMap?.guid.ToString() ?? "<none>",
                        prefabMaterial?.name ?? "<none>", prefabHasProperty,
                        prefabTexture?.name ?? "<none>", replacement.RuntimeMaterial?.name ?? "<none>",
                        runtimeHasProperty, runtimeTexture?.name ?? "<none>");
                } */
                if (region.Id.StartsWith("tiled-transition-", StringComparison.Ordinal))
                    /* Mod.Log.WarnFormat("Road transition replacement input missing: ruleId={0}, region='{1}', surface='{2}', sourceProperty='{3}', destination='{4}'",
                        ruleId, region.Id, replacement.Prefab.name, sourceProperty, destinationProperty); */
                if (sourceProperty == "_NormalMap" || sourceProperty == "_MaskMap")
                    {
                        /* Mod.Log.InfoFormat("Road replacement optional map is absent: ruleId='{0}', area='{1}', surface='{2}', map='{3}'; keeping the road's original map",
                        ruleId, region.Name, replacement.Prefab.name, sourceProperty) */;
                    }
                else
                {
                    /* Mod.Log.WarnFormat("Road replacement map not found: ruleId='{0}', area='{1}', surface='{2}', map='{3}'",
                        ruleId, region.Name, replacement.Prefab.name, sourceProperty) */;
                }
                if (sourceProperty == "_NormalMap")
                {
                    string[] neutralKeywords = Array.Empty<string>();
                    if (destinationProperty == "_NormalMap")
                        RoadTextureSourceRegistry.Register(ruleId, region.Id, destinationProperty, null,
                            GetNeutralRoadNormalTexture(), neutralKeywords);
                    else if (destinationProperty == "_WorldspaceNormalMap")
                        RoadTextureSourceRegistry.Register(ruleId, region.Id, destinationProperty, null, null, neutralKeywords);
                }
                return;
            }

            Material sourceMaterial = replacement.RenderedArea.m_Material != null
                ? replacement.RenderedArea.m_Material
                : replacement.RuntimeMaterial;
            if (sourceProperty == "_NormalMap")
            {
                /* Mod.Log.InfoFormat(
                    "Road replacement normal source: ruleId={0}, surface='{1}', asset='{2}', materialTexture='{3}', fixedAsset={4}",
                    ruleId,
                    replacement.Prefab.name,
                    asset?.name ?? "<none>",
                    materialTexture?.name ?? "<none>",
                    asset != null && asset.name.IndexOf("NormalFixed", StringComparison.OrdinalIgnoreCase) >= 0); */
            }
            string[] keywords = sourceMaterial != null ? sourceMaterial.shaderKeywords : Array.Empty<string>();
            RoadTextureSourceRegistry.Register(ruleId, region.Id, destinationProperty, asset, materialTexture, keywords);
            if (region.Id == "ruts")
                /* Mod.Log.InfoFormat("Road rut source map captured: ruleId={0}, surface='{1}', sourceProperty='{2}', destinationProperty='{3}', asset='{4}', materialTexture='{5}'",
                    ruleId, replacement.Prefab?.name ?? "<none>", sourceProperty, destinationProperty,
                    asset == null ? "<none>" : asset.name + "#" + asset.id,
                    materialTexture == null ? "<none>" : materialTexture.name + "#" + materialTexture.GetInstanceID() +
                        "(" + materialTexture.width + "x" + materialTexture.height + ")"); */ { }
            /* if (region.Id.StartsWith("tiled-transition-", StringComparison.Ordinal))
                Mod.Log.InfoFormat("Road transition replacement input: ruleId={0}, region='{1}', surface='{2}', destination='{3}', asset='{4}', texture='{5}'",
                    ruleId, region.Id, replacement.Prefab.name, destinationProperty,
                    asset?.name ?? "<material texture>", materialTexture?.name ?? "<asset texture>"); */
            /* Mod.Log.InfoFormat("Road texture input captured: ruleId='{0}', area='{1}', surface='{2}', source='{3}', destination='{4}', asset='{5}', texture='{6}', keywords=[{7}]",
                ruleId, region.Name, replacement.Prefab.name, sourceProperty, destinationProperty,
                asset != null ? asset.name : "<material texture>",
                materialTexture != null ? materialTexture.name + " " + materialTexture.width + "x" + materialTexture.height : "<asset>",
                string.Join(",", keywords.OrderBy(keyword => keyword, StringComparer.Ordinal))) */;
        }

        private static bool TryGetRenderedAreaTexture(RenderedArea renderedArea, Material fallbackMaterial, string property,
            string alternateMaterialProperty, out TextureAsset asset, out Texture materialTexture)
        {
            asset = null;
            if (property == "_BaseColorMap") asset = ResolveTextureAsset(renderedArea.m_BaseColorMap);
            else if (property == "_NormalMap") asset = ResolveTextureAsset(renderedArea.m_NormalMap);
            else if (property == "_MaskMap") asset = ResolveTextureAsset(renderedArea.m_MaskMap);
            materialTexture = null;

            Material material = renderedArea.m_Material;
            if (!string.IsNullOrEmpty(alternateMaterialProperty) &&
                !string.Equals(alternateMaterialProperty, property, StringComparison.Ordinal))
            {
                int alternatePropertyId = Shader.PropertyToID(alternateMaterialProperty);
                if (material != null && material.HasProperty(alternatePropertyId))
                    materialTexture = material.GetTexture(alternatePropertyId);
                if (materialTexture == null && fallbackMaterial != null &&
                    fallbackMaterial.HasProperty(alternatePropertyId))
                    materialTexture = fallbackMaterial.GetTexture(alternatePropertyId);
                if (materialTexture != null)
                    asset = null;
            }
            if (materialTexture == null)
            {
                int propertyId = Shader.PropertyToID(property);
                if (material != null && material.HasProperty(propertyId))
                    materialTexture = material.GetTexture(propertyId);
                if (materialTexture == null && fallbackMaterial != null && fallbackMaterial.HasProperty(propertyId))
                    materialTexture = fallbackMaterial.GetTexture(propertyId);
            }
            // Keep both ordinary prefab representations.  In particular, a
            // corrected normal map is assigned to the prefab material during
            // menu loading, while RenderedArea retains the original asset
            // reference and GUID.  If the asset happens to be temporarily
            // unloaded when an atlas is built, the material still supplies
            // exactly the same corrected prefab texture.
            return asset != null || materialTexture != null;
        }

        private sealed class RoadSurfaceInfo
        {
            public Entity Entity { get; }
            public SurfacePrefab Prefab { get; }
            public RenderedArea RenderedArea { get; }
            public Material RuntimeMaterial { get; }

            public RoadSurfaceInfo(Entity entity, SurfacePrefab prefab, RenderedArea renderedArea,
                Material runtimeMaterial)
            {
                Entity = entity;
                Prefab = prefab;
                RenderedArea = renderedArea;
                RuntimeMaterial = runtimeMaterial;
            }
        }

        private static TextureAsset ResolveTextureAsset(AssetReference<TextureAsset> reference)
        {
            return reference != null && reference.guid.isValid
                ? AssetDatabase.global.GetAsset<TextureAsset>(reference.guid)
                : null;
        }

        private static void DeleteGeneratedRoadTextures(int ruleId)
        {
            string directory = Path.Combine(GetModsDataRoot(), "Replacement Solutions", "textures");
            if (!Directory.Exists(directory)) return;
            string prefix = "RoadEU_Rule_" + ruleId + "_";
            foreach (string file in Directory.GetFiles(directory, prefix + "*.png", SearchOption.TopDirectoryOnly))
            {
                try { File.Delete(file); }
                catch (Exception) { /* Mod.Log.Warn(exception, "Could not remove an obsolete temporary road texture: " + file) */; }
            }
        }


    }
}
