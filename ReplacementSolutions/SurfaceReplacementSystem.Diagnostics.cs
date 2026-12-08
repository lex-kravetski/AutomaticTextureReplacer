using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Colossal.Json;
using Colossal.Serialization.Entities;
using Game;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Objects;
using Game.Prefabs;
using Game.Rendering;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using PrefabSubArea = Game.Prefabs.SubArea;
using PrefabSubAreaNode = Game.Prefabs.SubAreaNode;


namespace AutomaticTextureReplacer
{
    public sealed partial class SurfaceReplacementSystem
    {
        // Per-area batch diagnostics are now observation-only. The game's
        // AreaBatchSystem re-derives each area's batch index from its current
        // PrefabRef every frame (see LogPendingBatchDiagnostics), so a global
        // rebuild is never performed. The diagnostics remain to log any case
        // where the game would still have needed one, which would indicate a
        // real self-heal failure worth investigating.
        private void QueueBatchDiagnostic(Entity areaEntity, Entity sourcePrefab, Entity targetPrefab, string sourceName, string targetName)
        {
            // Temporary areas are frequently replaced by placement tools and
            // preset generators. Their batch membership is transient; resetting
            // the global area batch cache for them can race their deletion.
            if (!IsReplacementAreaUsable(areaEntity) || EntityManager.HasComponent<Temp>(areaEntity))
            {
                return;
            }

            int expectedBatchIndex = EntityManager.HasComponent<RenderedAreaData>(targetPrefab)
                ? EntityManager.GetComponentData<RenderedAreaData>(targetPrefab).m_BatchIndex
                : -1;
            int previousBatchIndex = EntityManager.HasComponent<Batch>(areaEntity)
                ? EntityManager.GetComponentData<Batch>(areaEntity).m_BatchIndex
                : -1;
            int sourceBatchIndex = EntityManager.HasComponent<RenderedAreaData>(sourcePrefab)
                ? EntityManager.GetComponentData<RenderedAreaData>(sourcePrefab).m_BatchIndex
                : -1;
            float sourceExpandAmount = EntityManager.HasComponent<RenderedAreaData>(sourcePrefab)
                ? EntityManager.GetComponentData<RenderedAreaData>(sourcePrefab).m_ExpandAmount
                : -1f;
            float targetExpandAmount = EntityManager.HasComponent<RenderedAreaData>(targetPrefab)
                ? EntityManager.GetComponentData<RenderedAreaData>(targetPrefab).m_ExpandAmount
                : -1f;
            int expandCount = EntityManager.HasBuffer<Game.Areas.Expand>(areaEntity)
                ? EntityManager.GetBuffer<Game.Areas.Expand>(areaEntity, true).Length
                : 0;
            if (m_PendingBatchDiagnostics.Any(diagnostic =>
                    diagnostic.Area == areaEntity &&
                    diagnostic.ExpectedPrefab == targetPrefab &&
                    diagnostic.SourceBatchIndex == sourceBatchIndex))
            {
                return;
            }

            // A new replacement/revert supersedes any still-pending check for
            // this same area. Keep the diagnostic aligned with its latest
            // PrefabRef instead of rebuilding a stale target batch.
            m_PendingBatchDiagnostics.RemoveAll(diagnostic => diagnostic.Area == areaEntity);

            m_PendingBatchDiagnostics.Add(new PendingBatchDiagnostic
            {
                Area = areaEntity,
                ExpectedPrefab = targetPrefab,
                ExpectedBatchIndex = expectedBatchIndex,
                SourceBatchIndex = sourceBatchIndex,
                PreviousBatchIndex = previousBatchIndex,
                SourceName = sourceName,
                TargetName = targetName,
            });
            /* Mod.Log.InfoFormat(
                "Area batch diagnostic queued: area={0}, source='{1}', sourcePrefabBatch={2}, sourceExpand={3}, target='{4}', targetPrefabBatch={5}, targetExpand={6}, previousAreaBatch={7}, expandCount={8}",
                areaEntity,
                sourceName,
                sourceBatchIndex,
                sourceExpandAmount,
                targetName,
                expectedBatchIndex,
                targetExpandAmount,
                previousBatchIndex,
                expandCount); */
        }

        private void LogPendingBatchDiagnostics()
        {
            bool rebuildAreaBatchCaches = false;
            for (int i = m_PendingBatchDiagnostics.Count - 1; i >= 0; i--)
            {
                PendingBatchDiagnostic diagnostic = m_PendingBatchDiagnostics[i];
                diagnostic.FramesChecked++;
                if (!EntityManager.Exists(diagnostic.Area) || EntityManager.HasComponent<Deleted>(diagnostic.Area))
                {
                    /* Mod.Log.WarnFormat(
                        "Area batch diagnostic stopped: area no longer exists or is deleted; area={0}, target='{1}'",
                        diagnostic.Area,
                        diagnostic.TargetName); */
                    m_PendingBatchDiagnostics.RemoveAt(i);
                    continue;
                }

                if (EntityManager.HasComponent<Temp>(diagnostic.Area))
                {
                    /* Mod.Log.InfoFormat(
                        "Area batch diagnostic stopped for transient area: area={0}, target='{1}'",
                        diagnostic.Area,
                        diagnostic.TargetName); */
                    m_PendingBatchDiagnostics.RemoveAt(i);
                    continue;
                }

                Entity currentPrefab = EntityManager.HasComponent<PrefabRef>(diagnostic.Area)
                    ? EntityManager.GetComponentData<PrefabRef>(diagnostic.Area).m_Prefab
                    : Entity.Null;
                int currentPrefabBatch = currentPrefab != Entity.Null && EntityManager.HasComponent<RenderedAreaData>(currentPrefab)
                    ? EntityManager.GetComponentData<RenderedAreaData>(currentPrefab).m_BatchIndex
                    : -1;
                bool hasSpecialIndustryMarker = EntityManager.HasComponent<SpecialIndustryLotReplacement>(diagnostic.Area);
                bool currentPrefabIsSurface = currentPrefab != Entity.Null && EntityManager.HasComponent<SurfaceData>(currentPrefab);
                // A cloned extractor root keeps its Lot/Extractor components, so
                // the older guard excluded it even though its PrefabRef now
                // points at a new render batch. Farm replacements happened to
                // rebuild the global cache later, making the stone lot update.
                bool currentPrefabIsOurTransparentClone = currentPrefab != Entity.Null &&
                    m_PrefabSystem.TryGetPrefab<PrefabBase>(currentPrefab, out PrefabBase currentClone) &&
                    m_TransparentIndustryPrefabClones.Values.Contains(currentClone);
                bool canRebuildAreaBatch = !hasSpecialIndustryMarker || currentPrefabIsSurface ||
                    currentPrefabIsOurTransparentClone;
                bool hasBatch = EntityManager.HasComponent<Batch>(diagnostic.Area);
                Batch batch = hasBatch ? EntityManager.GetComponentData<Batch>(diagnostic.Area) : default(Batch);
                bool prefabMatches = currentPrefab == diagnostic.ExpectedPrefab;
                if (!prefabMatches && hasSpecialIndustryMarker && currentPrefab != Entity.Null)
                {
                    // A new internal industry clone can share the target prefab's
                    // display name while being a different entity.
                    prefabMatches = string.Equals(m_PrefabSystem.GetPrefabName(currentPrefab),
                        diagnostic.TargetName, StringComparison.Ordinal);
                }
                // PrefabSystem assigns a batch to newly registered visual variants
                // asynchronously. The value captured when queuing can be stale (often 0).
                if (prefabMatches && currentPrefabBatch >= 0)
                {
                    diagnostic.ExpectedPrefab = currentPrefab;
                    diagnostic.ExpectedBatchIndex = currentPrefabBatch;
                }
                if (currentPrefabIsOurTransparentClone && prefabMatches && hasBatch &&
                    batch.m_BatchIndex >= 0 && TryBatchContainsArea(batch.m_BatchIndex, diagnostic.Area, out _))
                {
                    string runtimeBatchMaterial = GetAreaBatchMaterialName(batch.m_BatchIndex);
                    string expectedRuntimeMaterial = "Area batch (" + m_PrefabSystem.GetPrefabName(currentPrefab) + ")";
                    if (string.Equals(runtimeBatchMaterial, expectedRuntimeMaterial, StringComparison.Ordinal))
                    {
                        // A registered runtime clone can have prefab BatchIndex 0 while
                        // AreaBatchSystem has already assigned its valid runtime batch.
                        // Trust the runtime membership/material instead of globally
                        // rebuilding every area batch for this expected index mismatch.
                        diagnostic.ExpectedBatchIndex = batch.m_BatchIndex;
                    }
                }
                bool batchMatches = hasBatch && batch.m_BatchIndex == diagnostic.ExpectedBatchIndex;

                if (prefabMatches && !batchMatches && diagnostic.ExpectedBatchIndex >= 0)
                {
                    // A new internal industry clone often has no prefab batch index
                    // for a few frames even after AreaBatchSystem has assigned a
                    // valid runtime batch to its area. Let that registration settle
                    // before requesting a global cache rebuild.
                    bool cloneRegistrationStillSettling = currentPrefabIsOurTransparentClone &&
                        diagnostic.FramesChecked < 8;
                    if (canRebuildAreaBatch && !diagnostic.RebuildAttempted && !cloneRegistrationStillSettling)
                    {
                        diagnostic.RebuildAttempted = true;
                        diagnostic.FramesChecked = 0;
                        rebuildAreaBatchCaches = true;
                        /* Mod.Log.WarnFormat(
                            "Area batch index is stale after surface replacement; scheduling AreaBatchSystem rebuild: area={0}, expectedBatch={1}, actualBatch={2}",
                            diagnostic.Area,
                            diagnostic.ExpectedBatchIndex,
                            hasBatch ? batch.m_BatchIndex : -1); */
                        continue;
                    }

                    if (diagnostic.FramesChecked < 8)
                    {
                        continue;
                    }

                    /* Mod.Log.WarnFormat(
                        "Area batch index did not converge to its registered prefab batch: area={0}, expectedBatch={1}, actualBatch={2}; leaving AreaBatchSystem state intact",
                        diagnostic.Area,
                        diagnostic.ExpectedBatchIndex,
                        hasBatch ? batch.m_BatchIndex : -1); */
                    m_PendingBatchDiagnostics.RemoveAt(i);
                    continue;
                }

                if (prefabMatches && batchMatches)
                {
                    bool sourceContainsArea = TryBatchContainsArea(diagnostic.SourceBatchIndex, diagnostic.Area, out _);
                    bool targetContainsArea = TryBatchContainsArea(diagnostic.ExpectedBatchIndex, diagnostic.Area, out _);
                    bool sourceAndTargetAreSameBatch = diagnostic.SourceBatchIndex >= 0 &&
                        diagnostic.SourceBatchIndex == diagnostic.ExpectedBatchIndex;
                    if ((!sourceAndTargetAreSameBatch && sourceContainsArea) || !targetContainsArea)
                    {
                        if (canRebuildAreaBatch && !diagnostic.RebuildAttempted)
                        {
                            diagnostic.RebuildAttempted = true;
                            diagnostic.FramesChecked = 0;
                            rebuildAreaBatchCaches = true;
                            /* Mod.Log.WarnFormat(
                                "Area batch membership is stale after surface replacement; scheduling AreaBatchSystem rebuild: area={0}, sourceBatch={1}, targetBatch={2}, sourceContainsArea={3}, targetContainsArea={4}",
                                diagnostic.Area,
                                diagnostic.SourceBatchIndex,
                                diagnostic.ExpectedBatchIndex,
                                sourceContainsArea,
                                targetContainsArea); */
                            continue;
                        }

                        if (diagnostic.FramesChecked < 8)
                        {
                            continue;
                        }

                        /* Mod.Log.WarnFormat(
                            "Area batch membership did not settle: area={0}, sourceBatch={1}, targetBatch={2}, sourceContainsArea={3}, targetContainsArea={4}; leaving AreaBatchSystem state intact",
                            diagnostic.Area,
                            diagnostic.SourceBatchIndex,
                            diagnostic.ExpectedBatchIndex,
                            sourceContainsArea,
                            targetContainsArea); */
                        m_PendingBatchDiagnostics.RemoveAt(i);
                        continue;
                    }

                    /* Mod.Log.InfoFormat(
                        "Area batch membership successfully transferred: area={0}, sourceBatch={1}, target='{2}', batch={3}",
                        diagnostic.Area,
                        diagnostic.SourceBatchIndex,
                        diagnostic.TargetName,
                        diagnostic.ExpectedBatchIndex); */
                    m_PendingBatchDiagnostics.RemoveAt(i);
                }
                else if (diagnostic.FramesChecked >= 8)
                {
                    /* Mod.Log.WarnFormat(
                        "Area batch diagnostic timed out: area={0}, source='{1}', target='{2}', expectedBatch={3}, previousBatch={4}",
                        diagnostic.Area,
                        diagnostic.SourceName,
                        diagnostic.TargetName,
                        diagnostic.ExpectedBatchIndex,
                        diagnostic.PreviousBatchIndex); */
                    m_PendingBatchDiagnostics.RemoveAt(i);
                }
            }

            // The game's AreaBatchSystem already re-derives every area's batch
            // index from its current PrefabRef each frame: QueryCullingJob
            // releases the old allocation for areas flagged Updated, and
            // CullingActionJob re-reads the batch index from the new prefab's
            // RenderedAreaData and re-allocates the area in the correct batch.
            // A global rebuild that resets every area's Batch component is
            // therefore unnecessary and costs ~1-2s. We never rebuild; we only
            // log when a diagnostic still wanted one, to confirm the game
            // self-heals without it.
            if (rebuildAreaBatchCaches)
            {
                /* Mod.Log.InfoFormat(
                    "AreaBatchSystem global rebuild suppressed (game self-heals via Updated areas); pendingDiagnostics={0}",
                    m_PendingBatchDiagnostics.Count); */
            }
        }

        private string GetAreaBatchMaterialName(int batchIndex)
        {
            if (batchIndex < 0 || batchIndex >= m_AreaBatchSystem.GetBatchCount())
            {
                return "<invalid batch>";
            }

            if (m_AreaBatchSystem.GetAreaBatch(
                batchIndex,
                out _,
                out _,
                out _,
                out UnityEngine.Material material,
                out _,
                out _,
                out _))
            {
                return material != null ? material.name : "<no material>";
            }

            return "<batch unavailable>";
        }

        private bool TryBatchContainsArea(int batchIndex, Entity area, out int areaCount)
        {
            areaCount = 0;
            if (s_NativeBatchDataField == null || batchIndex < 0 || batchIndex >= m_AreaBatchSystem.GetBatchCount())
            {
                return false;
            }

            object nativeBatchData = s_NativeBatchDataField.GetValue(m_AreaBatchSystem);
            object batch = GetIndexedValueCached(nativeBatchData, batchIndex);
            FieldInfo areaMetaDataField = GetFieldCached(batch.GetType(), "m_AreaMetaData");
            object areaMetaData = areaMetaDataField?.GetValue(batch);
            if (areaMetaData == null)
            {
                return false;
            }

            int length = GetCollectionLength(areaMetaData);
            bool containsArea = false;
            for (int i = 0; i < length; i++)
            {
                object item = GetIndexedValueCached(areaMetaData, i);
                if (item == null)
                {
                    continue;
                }
                FieldInfo entityField = GetFieldCached(item.GetType(), "m_Entity");
                if (entityField?.GetValue(item) is Entity indexedArea && indexedArea == area)
                {
                    containsArea = true;
                    break;
                }
            }

            areaCount = length;
            return containsArea;
        }

        private static readonly Dictionary<Type, FieldInfo> s_FieldInfoCache = new Dictionary<Type, FieldInfo>();
        private static readonly Dictionary<Type, object> s_IndexAccessorCache = new Dictionary<Type, object>();
        private static readonly Dictionary<Type, PropertyInfo> s_LengthPropertyCache = new Dictionary<Type, PropertyInfo>();

        private static FieldInfo GetFieldCached(Type type, string name)
        {
            if (!s_FieldInfoCache.TryGetValue(type, out FieldInfo field))
            {
                field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                s_FieldInfoCache[type] = field;
            }
            return field;
        }

        private static object GetIndexedValueCached(object collection, int index)
        {
            Type type = collection.GetType();
            if (!s_IndexAccessorCache.TryGetValue(type, out object accessor))
            {
                PropertyInfo itemProperty = type.GetProperty("Item", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                accessor = itemProperty != null
                    ? (object)itemProperty
                    : type.GetMethod("ElementAt", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
                s_IndexAccessorCache[type] = accessor;
            }
            switch (accessor)
            {
                case PropertyInfo property:
                    return property.GetValue(collection, new object[] { index });
                case MethodInfo method:
                    return method.Invoke(collection, new object[] { index });
                default:
                    throw new InvalidOperationException("Indexed collection accessor was not found for " + type.FullName);
            }
        }

        private static int GetCollectionLength(object collection)
        {
            Type type = collection.GetType();
            if (!s_LengthPropertyCache.TryGetValue(type, out PropertyInfo lengthProperty))
            {
                lengthProperty = type.GetProperty("Length", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    ?? type.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                s_LengthPropertyCache[type] = lengthProperty;
            }
            return lengthProperty != null ? (int)lengthProperty.GetValue(collection) : 0;
        }

        private string GetSurfaceDisplayName(string id, Dictionary<string, Entity> surfaceEntitiesById)
        {
            return !string.IsNullOrEmpty(id) && surfaceEntitiesById.TryGetValue(id, out Entity entity)
                ? m_PrefabSystem.GetPrefabName(entity) + " [" + id + "]"
                : id ?? "<null>";
        }

        private static bool TryGetParenthesizedContent(string value, out string content)
        {
            content = null;
            if (string.IsNullOrEmpty(value))
            {
                return false;
            }

            int openParenthesis = value.IndexOf('(');
            int closeParenthesis = value.LastIndexOf(')');
            if (openParenthesis < 0 || closeParenthesis <= openParenthesis + 1)
            {
                return false;
            }

            content = value.Substring(openParenthesis + 1, closeParenthesis - openParenthesis - 1);
            return true;
        }

        private static bool IsExcludedSurfaceName(string name)
        {
            return string.IsNullOrEmpty(name) || name.EndsWith("Placeholder", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "Surface Area", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "Missing Area", StringComparison.OrdinalIgnoreCase);
        }
    }
}
