using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Colossal.IO.AssetDatabase;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Rendering;
using Game.SceneFlow;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace AutomaticTextureReplacer
{
    /// <summary>
    /// Applies road texture rules by assigning mod-owned replacement road prefabs
    /// to existing road instances. The game then builds Composition and batches
    /// through its normal prefab pipeline.
    /// </summary>
    public sealed partial class RoadReplacementSystem : GameSystemBase
    {
        private sealed class Request
        {
            public bool RevertAll;
            public bool RemoveRule;
            public string RuleId;
            public string RulesJson;
            public ReplacementTiming Timing;
            public string Origin;
            public long QueuedAtTimestamp;
        }

        private sealed class ReplacementTiming
        {
            public readonly Stopwatch Total = Stopwatch.StartNew();
            public readonly string Origin;
            public double RequestQueueWaitMilliseconds;
            public double RuleParseMilliseconds;
            public double SourcePrefabResolveMilliseconds;
            public double RoadDiscoveryMilliseconds;
            public double PrefabCreationMilliseconds;
            public double PrefabUpdateWaitMilliseconds;
            public double AssetDatabaseWaitMilliseconds;
            public double PrefabValidationMilliseconds;
            public double DiagnosticExportMilliseconds;
            public double RoadPrefabReplacementMilliseconds;
            public int DeferredPasses;
            public int RoadInstancesScanned;
            public int SourceRoadTypes;
            public int PrefabsCreated;

            public ReplacementTiming(string origin)
            {
                Origin = origin ?? "unknown";
            }
        }

        private struct RoadWearStats
        {
            public int LaneCount;
            public int LanesWithWear;
            public float TotalWear;
            public float MaximumWear;

            public void Add(float wear)
            {
                LaneCount++;
                if (wear > 0f) LanesWithWear++;
                TotalWear += wear;
                MaximumWear = math.max(MaximumWear, wear);
            }
        }

        private sealed class PendingRoadWearRefresh
        {
            public int FramesWaiting;
            public bool HasBeforeSnapshot;
            public RoadWearStats Before;
        }

        private sealed class RulePrefabCache
        {
            public int RuleId;
            public string VariantKey;
            public ILocalAssetDatabase RuntimeAssetDatabase;
            public Task RuntimeAssetDatabaseRegistration;
            public bool RuntimeAssetDatabaseReady;
            public bool RuntimeAssetDatabaseFailed;
            public readonly Dictionary<string, Entity> Pieces = new Dictionary<string, Entity>(StringComparer.Ordinal);
            public readonly Dictionary<string, RenderPrefab> LodPrefabs = new Dictionary<string, RenderPrefab>(StringComparer.Ordinal);
            public readonly Dictionary<string, NetSectionPrefab> Sections = new Dictionary<string, NetSectionPrefab>(StringComparer.Ordinal);
            public readonly Dictionary<string, NetGeometryPrefab> Roads = new Dictionary<string, NetGeometryPrefab>(StringComparer.Ordinal);
            public readonly Dictionary<string, Entity> RoadEntities = new Dictionary<string, Entity>(StringComparer.Ordinal);
            public readonly Dictionary<Entity, Entity> RoadSources = new Dictionary<Entity, Entity>();
            public readonly Dictionary<string, SurfaceAsset> Materials = new Dictionary<string, SurfaceAsset>(StringComparer.Ordinal);
            public readonly Dictionary<string, TextureAsset> CapturedTextures = new Dictionary<string, TextureAsset>(StringComparer.Ordinal);
            public readonly List<PrefabBase> RegisteredPrefabs = new List<PrefabBase>();
            public readonly Dictionary<PrefabBase, Entity> PrefabEntities = new Dictionary<PrefabBase, Entity>();
            public bool CleanupStarted;
            public int CleanupPrefabCount;
            public readonly List<Entity> CleanupPrefabEntities = new List<Entity>();
            public Task RuntimeAssetDatabaseUnregistration;
        }

        private static readonly object s_RequestLock = new object();
        private static readonly Queue<Request> s_Requests = new Queue<Request>();

        private readonly Dictionary<int, RulePrefabCache> m_ReplacementCachesByRule = new Dictionary<int, RulePrefabCache>();
        private readonly List<RulePrefabCache> m_RetiredReplacementCaches = new List<RulePrefabCache>();
        private bool m_SmallRoadReplacementTreeLogged;
        private bool m_RuntimePrefabsPendingUpdate;
        private int m_RoadReplacementWatchFrames;
        private readonly Dictionary<string, string> m_WatchedMaterialStates = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<Entity, string> m_WatchedRoadCompositions = new Dictionary<Entity, string>();
        private readonly Dictionary<Entity, PendingRoadWearRefresh> m_PendingRoadWearBatchRefreshes = new Dictionary<Entity, PendingRoadWearRefresh>();
        private EntityQuery m_RoadPrefabQuery;
        private EntityQuery m_RoadInstanceQuery;
        private EntityQuery m_NewRoadInstanceQuery;
        private EntityQuery m_LaneConditionQuery;
        private EntityQuery m_NetCompositionPieceQuery;
        private const string ReplacementRoadNameMarker = " (replacement) ";
        private const string LegacyReplacementRoadNameMarker = " - Replacement Solutions Rule ";
        private PrefabSystem m_PrefabSystem;
        private BatchDataSystem m_BatchDataSystem;

        public static void QueueReplacement(string ruleId, string rulesJson)
        {
            QueueReplacementInternal(ruleId, rulesJson, "external-trigger");
        }

        private static void QueueReplacementInternal(string ruleId, string rulesJson, string origin, ReplacementTiming timing = null)
        {
            bool isDeferredRequest = timing != null;
            timing ??= new ReplacementTiming(origin);
            if (isDeferredRequest) timing.DeferredPasses++;
            lock (s_RequestLock)
                s_Requests.Enqueue(new Request
                {
                    RuleId = ruleId ?? string.Empty,
                    RulesJson = rulesJson ?? "[]",
                    Timing = timing,
                    Origin = origin ?? "unknown",
                    QueuedAtTimestamp = Stopwatch.GetTimestamp(),
                });
            /* Mod.Log.InfoFormat("Road replacement request queued: ruleId='{0}', origin='{1}'", ruleId ?? string.Empty, origin) */;
        }

        public static void QueueRevertAll()
        {
            lock (s_RequestLock)
                s_Requests.Enqueue(new Request { RevertAll = true });
            /* Mod.Log.Info("Road Revert All request queued") */;
        }

        public static void QueueRemoveRule(int ruleId)
        {
            lock (s_RequestLock)
                s_Requests.Enqueue(new Request { RemoveRule = true, RuleId = ruleId.ToString() });
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            m_PrefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_BatchDataSystem = World.GetOrCreateSystemManaged<BatchDataSystem>();
            m_RoadPrefabQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<PrefabData>(), ComponentType.ReadOnly<NetGeometryData>() },
                Any = new[] { ComponentType.ReadOnly<RoadData>(), ComponentType.ReadOnly<PathwayData>(), ComponentType.ReadOnly<TrackData>() },
            });
            m_RoadInstanceQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadWrite<Composition>() },
                None = new[] { ComponentType.ReadOnly<PrefabData>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            m_NewRoadInstanceQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadWrite<Composition>(), ComponentType.ReadOnly<Created>() },
                None = new[] { ComponentType.ReadOnly<PrefabData>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            m_LaneConditionQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<LaneCondition>(), ComponentType.ReadOnly<Owner>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            m_NetCompositionPieceQuery = GetEntityQuery(ComponentType.ReadOnly<NetCompositionPiece>());
        }

        protected override void OnUpdate()
        {
            // PrefabSystem and systems such as FindIt's prefab indexer must not
            // be updated recursively while the game is still loading.
            if (GameManager.instance != null && GameManager.instance.isGameLoading)
                return;

            // Runtime prefab additions made in the previous PrefabUpdate pass
            // have now been processed by the normal PrefabUpdate phase.
            m_RuntimePrefabsPendingUpdate = false;

            RefreshPendingRoadWearBatches();
            MonitorRoadReplacementInputs();
            Request[] requests;
            lock (s_RequestLock)
            {
                requests = s_Requests.ToArray();
                s_Requests.Clear();
            }

            foreach (Request request in requests)
            {
                RecordRequestQueueDelay(request);
                if (request.RevertAll)
                    RevertAll();
                else if (request.RemoveRule)
                {
                    if (int.TryParse(request.RuleId, out int ruleId)) RetireRuleCache(ruleId);
                }
                else
                    ApplyRequestedRule(request);
            }

            if (Mod.Settings?.AlsoNewRoads == true)
                ApplyRulesToNewRoads(Mod.Settings.RoadRulesJson);

            CollectRetiredReplacementPrefabs();
        }

        private void ApplyRequestedRule(Request request)
        {
            if (!int.TryParse(request.RuleId, out int ruleId))
            {
                /* Mod.Log.WarnFormat("Road replacement ignored invalid rule id '{0}'", request.RuleId) */;
                return;
            }

            Stopwatch ruleParseTimer = Stopwatch.StartNew();
            List<RoadTextureRule> rules = ParseRules(request.RulesJson);
            ruleParseTimer.Stop();
            if (request.Timing != null)
                request.Timing.RuleParseMilliseconds += ruleParseTimer.Elapsed.TotalMilliseconds;
            RoadTextureRule rule = rules.FirstOrDefault(item => item != null && item.id == ruleId);
            if (rule == null)
            {
                /* Mod.Log.WarnFormat("Road replacement rule not found: ruleId='{0}'", ruleId) */;
                return;
            }

            ApplyRule(rule, null, request.Timing);
        }

        private static void RecordRequestQueueDelay(Request request)
        {
            if (request?.Timing == null || request.QueuedAtTimestamp == 0) return;
            double elapsedMilliseconds = (Stopwatch.GetTimestamp() - request.QueuedAtTimestamp) * 1000d / Stopwatch.Frequency;
            request.Timing.RequestQueueWaitMilliseconds += elapsedMilliseconds;
            if (string.Equals(request.Origin, "prefab-update-retry", StringComparison.Ordinal))
                request.Timing.PrefabUpdateWaitMilliseconds += elapsedMilliseconds;
            else if (string.Equals(request.Origin, "runtime-asset-database", StringComparison.Ordinal))
                request.Timing.AssetDatabaseWaitMilliseconds += elapsedMilliseconds;
        }

        private static List<RoadTextureRule> ParseRules(string json)
        {
            try
            {
                return Colossal.Json.JSON.MakeInto<List<RoadTextureRule>>(Colossal.Json.JSON.Load(json ?? "[]")) ?? new List<RoadTextureRule>();
            }
            catch (Exception)
            {
                /* Mod.Log.Warn(exception, "Could not parse road replacement rules") */;
                return new List<RoadTextureRule>();
            }
        }

        private void ApplyRulesToNewRoads(string json)
        {
            List<RoadTextureRule> rules = ParseRules(json);
            if (rules.Count == 0) return;

            using (NativeArray<Entity> roads = m_NewRoadInstanceQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity road in roads)
                {
                    if (!EntityManager.Exists(road) || !EntityManager.HasComponent<PrefabRef>(road)) continue;
                    Entity roadPrefab = EntityManager.GetComponentData<PrefabRef>(road).m_Prefab;
                    RoadTextureRule rule = rules.FirstOrDefault(candidate => candidate != null && candidate.enabled &&
                        ResolveSourceRoadPrefabs(candidate).Contains(roadPrefab));
                    if (rule != null)
                        ApplyRule(rule, new HashSet<Entity> { road });
                }
            }
        }

        private HashSet<Entity> ResolveSourceRoadPrefabs(RoadTextureRule rule)
        {
            var sourceIds = new HashSet<string>(rule.sourceRoadIds ?? new List<string>(), StringComparer.Ordinal);
            var result = new HashSet<Entity>();
            if (sourceIds.Count == 0) return result;
            // Runtime replacement prefabs must never become sources of another clone.
            var replacementPrefabs = new HashSet<NetGeometryPrefab>(
                m_ReplacementCachesByRule.Values.SelectMany(cache => cache.Roads.Values)
                    .Concat(m_RetiredReplacementCaches.SelectMany(cache => cache.Roads.Values)));

            using (NativeArray<Entity> prefabs = m_RoadPrefabQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity entity in prefabs)
                {
                    if (!m_PrefabSystem.TryGetPrefab<NetGeometryPrefab>(entity, out NetGeometryPrefab geometry) || geometry == null) continue;
                    if (replacementPrefabs.Contains(geometry)) continue;
                    string prefabId = geometry.GetPrefabID().ToString();
                    bool matches = sourceIds.Contains(prefabId) ||
                        (sourceIds.Contains(RoadAtlasRegions.RoadEuCatalogId) && GeometryUsesRoadEu(geometry));
                    if (matches) result.Add(entity);
                }
            }
            return result;
        }

        private bool GeometryUsesRoadEu(NetGeometryPrefab geometry)
        {
            var pieces = new HashSet<Entity>();
            var visited = new HashSet<NetSectionPrefab>();
            foreach (NetSectionInfo section in geometry.m_Sections ?? Array.Empty<NetSectionInfo>())
                if (section?.m_Section != null) CollectSectionPieces(section.m_Section, visited, pieces);
            foreach (Entity entity in pieces)
            {
                if (!m_PrefabSystem.TryGetPrefab<NetPiecePrefab>(entity, out NetPiecePrefab piece) || piece == null) continue;
                foreach (SurfaceAsset surface in piece.surfaceAssets ?? Enumerable.Empty<SurfaceAsset>())
                {
                    if (surface == null) continue;
                    bool loaded = false;
                    try
                    {
                        surface.LoadProperties(useVT: false);
                        loaded = true;
                        if (RoadAtlasRegions.RoadEuTextureLayers.Any(layer =>
                            surface.textures.TryGetValue(layer.MaterialProperty, out TextureAsset texture) &&
                            texture != null && string.Equals(texture.name, layer.TextureAssetName, StringComparison.Ordinal))) return true;
                    }
                    finally { if (loaded) surface.UnloadProperties(); }
                }
            }
            return false;
        }

        private void ApplyRule(RoadTextureRule rule, HashSet<Entity> onlyRoads, ReplacementTiming timing = null)
        {
            timing ??= new ReplacementTiming("also-new-roads");
            Stopwatch sourcePrefabResolveTimer = Stopwatch.StartNew();
            HashSet<Entity> sourceRoads = ResolveSourceRoadPrefabs(rule);
            sourcePrefabResolveTimer.Stop();
            timing.SourcePrefabResolveMilliseconds += sourcePrefabResolveTimer.Elapsed.TotalMilliseconds;
            if (sourceRoads.Count == 0)
            {
                /* Mod.Log.WarnFormat("Road rule has no resolved source prefab: ruleId='{0}', sourceIds=[{1}], geometryPrefabEntities={2}; no road prefab clones or instance changes were made",
                    rule.id, string.Join(",", rule.sourceRoadIds ?? new List<string>()), m_RoadPrefabQuery.CalculateEntityCount()) */;
                CompleteReplacementTiming(rule.id, timing, 0);
                return;
            }

            Stopwatch roadDiscoveryTimer = Stopwatch.StartNew();
            var roadsToScan = new List<Entity>();
            if (onlyRoads == null)
            {
                using (NativeArray<Entity> roads = m_RoadInstanceQuery.ToEntityArray(Allocator.Temp))
                    roadsToScan.AddRange(roads);
            }
            else
            {
                roadsToScan.AddRange(onlyRoads);
            }
            timing.RoadInstancesScanned = Math.Max(timing.RoadInstancesScanned, roadsToScan.Count);

            var sourceRoadsInUse = new HashSet<Entity>();
            var sourceRoadByCurrentPrefab = new Dictionary<Entity, Entity>();
            foreach (Entity road in roadsToScan)
            {
                if (!EntityManager.Exists(road) || !EntityManager.HasComponent<PrefabRef>(road) ||
                    !EntityManager.HasComponent<Composition>(road)) continue;
                Entity currentRoadPrefab = EntityManager.GetComponentData<PrefabRef>(road).m_Prefab;
                Entity sourceRoadPrefab = currentRoadPrefab;
                if (!sourceRoads.Contains(sourceRoadPrefab) &&
                    (!TryGetCachedOriginalRoadPrefab(currentRoadPrefab, out sourceRoadPrefab) ||
                     !sourceRoads.Contains(sourceRoadPrefab))) continue;
                sourceRoadByCurrentPrefab[currentRoadPrefab] = sourceRoadPrefab;
                sourceRoadsInUse.Add(sourceRoadPrefab);
            }
            if (sourceRoadsInUse.Count == 0)
            {
                roadDiscoveryTimer.Stop();
                timing.RoadDiscoveryMilliseconds += roadDiscoveryTimer.Elapsed.TotalMilliseconds;
                CompleteReplacementTiming(rule.id, timing, 0);
                return;
            }
            timing.SourceRoadTypes = Math.Max(timing.SourceRoadTypes, sourceRoadsInUse.Count);
            roadDiscoveryTimer.Stop();
            timing.RoadDiscoveryMilliseconds += roadDiscoveryTimer.Elapsed.TotalMilliseconds;

            string variantKey = GetRuleVariantKey(rule);
            RulePrefabCache cache = GetOrCreateRuleCache(rule.id, variantKey);
            if (!EnsureRuleAssetDatabaseReady(cache))
            {
                if (!cache.RuntimeAssetDatabaseFailed)
                    QueueReplacementInternal(rule.id.ToString(), Mod.Settings?.RoadRulesJson ?? "[]", "runtime-asset-database", timing);
                else
                    CompleteReplacementTiming(rule.id, timing, 0);
                return;
            }
            Stopwatch prefabCreationTimer = Stopwatch.StartNew();
            int registeredPrefabsBefore = cache.RegisteredPrefabs.Count;
            Dictionary<Entity, Entity> replacementPieces = BuildReplacementPieces(rule, sourceRoadsInUse, cache);
            if (replacementPieces.Count == 0)
            {
                prefabCreationTimer.Stop();
                timing.PrefabCreationMilliseconds += prefabCreationTimer.Elapsed.TotalMilliseconds;
                timing.PrefabsCreated += cache.RegisteredPrefabs.Count - registeredPrefabsBefore;
                /* Mod.Log.WarnFormat("Road rule produced no replacement piece prefabs: ruleId='{0}'", rule.id) */;
                CompleteReplacementTiming(rule.id, timing, 0);
                return;
            }
            // DumpSmallRoadReplacementTree(replacementPieces);

            Dictionary<Entity, Entity> replacementRoads = BuildReplacementRoadPrefabs(rule, sourceRoadsInUse, cache, replacementPieces);
            prefabCreationTimer.Stop();
            timing.PrefabCreationMilliseconds += prefabCreationTimer.Elapsed.TotalMilliseconds;
            timing.PrefabsCreated += cache.RegisteredPrefabs.Count - registeredPrefabsBefore;
            if (m_RuntimePrefabsPendingUpdate)
            {
                QueueReplacementInternal(rule.id.ToString(), Mod.Settings?.RoadRulesJson ?? "[]", "prefab-update-retry", timing);
                /* Mod.Log.InfoFormat("Road replacement deferred one frame: ruleId='{0}'; runtime prefab additions/updates will be processed by the normal PrefabUpdate phase before PrefabRef changes",
                    rule.id) */;
                return;
            }
            if (replacementRoads.Count == 0)
            {
                /* Mod.Log.WarnFormat("Road rule produced no replacement road prefabs: ruleId='{0}'", rule.id) */;
                CompleteReplacementTiming(rule.id, timing, 0);
                return;
            }

            var replacementRoadsByCurrentPrefab = new Dictionary<Entity, Entity>();
            foreach (KeyValuePair<Entity, Entity> entry in sourceRoadByCurrentPrefab)
                if (replacementRoads.TryGetValue(entry.Value, out Entity replacementRoad))
                    replacementRoadsByCurrentPrefab[entry.Key] = replacementRoad;

            Stopwatch prefabValidationTimer = Stopwatch.StartNew();
            foreach (KeyValuePair<Entity, Entity> pair in replacementRoads)
            {
                if (!EntityManager.HasBuffer<NetGeometrySection>(pair.Value) ||
                    !EntityManager.HasBuffer<NetGeometrySection>(pair.Key) ||
                    EntityManager.GetBuffer<NetGeometrySection>(pair.Value, true).Length !=
                    EntityManager.GetBuffer<NetGeometrySection>(pair.Key, true).Length)
                {
                    int sourceCount = EntityManager.HasBuffer<NetGeometrySection>(pair.Key) ? EntityManager.GetBuffer<NetGeometrySection>(pair.Key, true).Length : -1;
                    int replacementCount = EntityManager.HasBuffer<NetGeometrySection>(pair.Value) ? EntityManager.GetBuffer<NetGeometrySection>(pair.Value, true).Length : -1;
                    /* Mod.Log.WarnFormat("Road replacement aborted: prefab geometry sections not initialized or do not match source; source={0}, sourceSections={1}, replacement={2}, replacementSections={3}, replacementCreated={4}; no road PrefabRefs changed", pair.Key, sourceCount, pair.Value, replacementCount, EntityManager.HasComponent<Created>(pair.Value)) */;
                    prefabValidationTimer.Stop();
                    timing.PrefabValidationMilliseconds += prefabValidationTimer.Elapsed.TotalMilliseconds;
                    CompleteReplacementTiming(rule.id, timing, 0);
                    return;
                }
            }
            prefabValidationTimer.Stop();
            timing.PrefabValidationMilliseconds += prefabValidationTimer.Elapsed.TotalMilliseconds;

            Stopwatch diagnosticExportTimer = Stopwatch.StartNew();
            ExportSidewalkAtlasDiagnostics(rule.id, cache);
            diagnosticExportTimer.Stop();
            timing.DiagnosticExportMilliseconds += diagnosticExportTimer.Elapsed.TotalMilliseconds;

            /* Mod.Log.InfoFormat(
                "Road pipeline stage 1/4: rule data resolved; sourcePrefabs={0}, replacementRoadPrefabs={1}, replacementPieces={2}, replacementLodPrefabs={3}, clonedMaterials={4}, cachedTextures={5}; road instances will receive PrefabRef changes and the game will rebuild Composition and batches",
                sourceRoads.Count, replacementRoads.Count, replacementPieces.Count, m_ReplacementLodPrefabs.Count,
                m_ReplacementMaterials.Count, m_RoadwaySourceTextures.Count) */;

            int roadsChanged = 0;
            Stopwatch roadPrefabReplacementTimer = Stopwatch.StartNew();
            if (onlyRoads == null)
            {
                using NativeArray<Entity> roads = m_RoadInstanceQuery.ToEntityArray(Allocator.Temp);
                Dictionary<Entity, RoadWearStats> wearBefore = CaptureRoadWearStats(roads);
                foreach (Entity road in roads)
                {
                    wearBefore.TryGetValue(road, out RoadWearStats stats);
                    if (TryApplyToMatchingRoad(rule.id, road, replacementRoadsByCurrentPrefab, stats)) roadsChanged++;
                }
            }
            else
            {
                Dictionary<Entity, RoadWearStats> wearBefore = CaptureRoadWearStats(onlyRoads);
                foreach (Entity road in onlyRoads)
                {
                    wearBefore.TryGetValue(road, out RoadWearStats stats);
                    if (TryApplyToMatchingRoad(rule.id, road, replacementRoadsByCurrentPrefab, stats)) roadsChanged++;
                }
            }
            roadPrefabReplacementTimer.Stop();
            timing.RoadPrefabReplacementMilliseconds += roadPrefabReplacementTimer.Elapsed.TotalMilliseconds;

            Mod.Log.InfoFormat("Road replacement applied: roadsChanged={0}", roadsChanged);
            CompleteReplacementTiming(rule.id, timing, roadsChanged);
            StartRoadReplacementInputWatch();
        }

        private static void CompleteReplacementTiming(int ruleId, ReplacementTiming timing, int roadsChanged)
        {
            if (timing == null || !timing.Total.IsRunning) return;
            timing.Total.Stop();
            double totalMilliseconds = timing.Total.Elapsed.TotalMilliseconds;
            double measuredMilliseconds = timing.RequestQueueWaitMilliseconds + timing.RuleParseMilliseconds +
                timing.SourcePrefabResolveMilliseconds + timing.RoadDiscoveryMilliseconds + timing.PrefabCreationMilliseconds +
                timing.PrefabValidationMilliseconds + timing.DiagnosticExportMilliseconds + timing.RoadPrefabReplacementMilliseconds;
            double otherMilliseconds = Math.Max(0d, totalMilliseconds - measuredMilliseconds);
            Mod.Log.InfoFormat(
                "Road replacement timing: ruleId={0}, origin='{1}', roadsChanged={2}, roadInstancesScanned={3}, sourceRoadTypes={4}, prefabsCreated={5}, queueWaitMs={6:F1}, prefabUpdateWaitMs={7:F1}, assetDatabaseWaitMs={8:F1}, ruleParseMs={9:F1}, sourcePrefabResolveMs={10:F1}, roadDiscoveryMs={11:F1}, prefabCreationMs={12:F1}, prefabValidationMs={13:F1}, diagnosticExportMs={14:F1}, roadPrefabReplacementMs={15:F1}, otherMs={16:F1}, totalElapsedMs={17:F1}, deferredPasses={18}",
                ruleId, timing.Origin, roadsChanged, timing.RoadInstancesScanned, timing.SourceRoadTypes,
                timing.PrefabsCreated, timing.RequestQueueWaitMilliseconds, timing.PrefabUpdateWaitMilliseconds,
                timing.AssetDatabaseWaitMilliseconds, timing.RuleParseMilliseconds, timing.SourcePrefabResolveMilliseconds,
                timing.RoadDiscoveryMilliseconds, timing.PrefabCreationMilliseconds, timing.PrefabValidationMilliseconds,
                timing.DiagnosticExportMilliseconds, timing.RoadPrefabReplacementMilliseconds, otherMilliseconds,
                totalMilliseconds, timing.DeferredPasses);
        }

        private RulePrefabCache GetOrCreateRuleCache(int ruleId, string variantKey)
        {
            if (m_ReplacementCachesByRule.TryGetValue(ruleId, out RulePrefabCache cache))
            {
                if (string.Equals(cache.VariantKey, variantKey, StringComparison.Ordinal) && !cache.RuntimeAssetDatabaseFailed)
                    return cache;
                m_ReplacementCachesByRule.Remove(ruleId);
                RetireReplacementCache(cache);
            }

            ILocalAssetDatabase database = AssetDatabase.GetTransient();
            cache = new RulePrefabCache
            {
                RuleId = ruleId,
                VariantKey = variantKey,
                RuntimeAssetDatabase = database,
                RuntimeAssetDatabaseRegistration = AssetDatabase.global.RegisterDatabase(database),
            };
            m_ReplacementCachesByRule.Add(ruleId, cache);
            return cache;
        }

        private static bool EnsureRuleAssetDatabaseReady(RulePrefabCache cache)
        {
            if (cache.RuntimeAssetDatabaseReady) return true;
            if (cache.RuntimeAssetDatabaseRegistration == null || !cache.RuntimeAssetDatabaseRegistration.IsCompleted)
                return false;
            if (cache.RuntimeAssetDatabaseRegistration.Status != TaskStatus.RanToCompletion)
            {
                cache.RuntimeAssetDatabaseFailed = true;
                cache.RuntimeAssetDatabaseRegistration = null;
                return false;
            }

            cache.RuntimeAssetDatabaseReady = true;
            cache.RuntimeAssetDatabaseRegistration = null;
            return true;
        }

        private void RetireRuleCache(int ruleId)
        {
            if (m_ReplacementCachesByRule.TryGetValue(ruleId, out RulePrefabCache cache))
            {
                m_ReplacementCachesByRule.Remove(ruleId);
                RetireReplacementCache(cache);
            }

            RoadTextureSourceRegistry.ClearRule(ruleId);
        }

        private void RetireReplacementCache(RulePrefabCache cache)
        {
            if (cache != null && !m_RetiredReplacementCaches.Contains(cache))
            {
                m_RetiredReplacementCaches.Add(cache);
            }
        }

        private void CollectRetiredReplacementPrefabs()
        {
            for (int i = m_RetiredReplacementCaches.Count - 1; i >= 0; i--)
            {
                RulePrefabCache cache = m_RetiredReplacementCaches[i];
                if (!cache.CleanupStarted)
                {
                    if (cache.RuntimeAssetDatabaseRegistration != null && !cache.RuntimeAssetDatabaseRegistration.IsCompleted)
                        continue;
                    if (HasRoadUsingReplacementCache(cache) || HasCompositionMeshUsingReplacementPieces(cache))
                        continue;

                    // Road instances now point elsewhere and the game's generated
                    // composition meshes no longer contain these render pieces.
                    // Remove registered prefabs in reverse construction order so
                    // parents disappear before their child sections and pieces.
                    bool removalFailed = false;
                    cache.CleanupPrefabCount = cache.RegisteredPrefabs.Count;
                    cache.CleanupPrefabEntities.Clear();
                    cache.CleanupPrefabEntities.AddRange(cache.PrefabEntities.Values.Distinct());
                    for (int prefabIndex = cache.RegisteredPrefabs.Count - 1; prefabIndex >= 0; prefabIndex--)
                    {
                        PrefabBase prefab = cache.RegisteredPrefabs[prefabIndex];
                        if (prefab == null) continue;
                        if (m_PrefabSystem.TryGetEntity(prefab, out Entity prefabEntity))
                        {
                            if (!m_PrefabSystem.RemovePrefab(prefab))
                            {
                                removalFailed = true;
                                break;
                            }
                            Mod.Log.InfoFormat("Road replacement prefab removed: name='{0}', entity={1}, ruleId={2}",
                                prefab.name, prefabEntity, cache.RuleId);
                        }
                        UnityEngine.Object.Destroy(prefab);
                    }
                    if (removalFailed)
                    {
                        /* Mod.Log.WarnFormat("Retired road replacement prefab cleanup will retry: ruleId={0}, variant='{1}'",
                            cache.RuleId, cache.VariantKey) */;
                        continue;
                    }

                    cache.RegisteredPrefabs.Clear();
                    // Let CleanUpSystem destroy the Deleted prefab entities
                    // after MeshSystem has removed their managed batch groups.
                    cache.CleanupStarted = true;
                }

                if (cache.CleanupPrefabEntities.Any(EntityManager.Exists))
                    continue;

                cache.PrefabEntities.Clear();
                cache.RoadEntities.Clear();
                cache.RoadSources.Clear();
                cache.Roads.Clear();
                cache.Sections.Clear();
                cache.Pieces.Clear();
                cache.LodPrefabs.Clear();
                cache.Materials.Clear();
                cache.CapturedTextures.Clear();
                cache.CleanupPrefabEntities.Clear();
                if (cache.RuntimeAssetDatabase != null && cache.RuntimeAssetDatabaseUnregistration == null)
                    cache.RuntimeAssetDatabaseUnregistration = AssetDatabase.global.UnregisterDatabase(cache.RuntimeAssetDatabase);

                if (cache.RuntimeAssetDatabaseUnregistration != null && !cache.RuntimeAssetDatabaseUnregistration.IsCompleted)
                    continue;
                if (cache.RuntimeAssetDatabase != null)
                {
                    try
                    {
                        cache.RuntimeAssetDatabase.Dispose();
                    }
                    catch (Exception)
                    {
                        /* Mod.Log.Warn(exception, "Could not dispose retired road replacement asset database") */;
                    }
                    cache.RuntimeAssetDatabase = null;
                }
                Mod.Log.InfoFormat("Road replacement prefab cache collected: ruleId={0}, prefabsRemoved={1}",
                    cache.RuleId, cache.CleanupPrefabCount);
                m_RetiredReplacementCaches.RemoveAt(i);
            }
        }

        private bool HasRoadUsingReplacementCache(RulePrefabCache cache)
        {
            var replacementRoadEntities = new HashSet<Entity>(cache.RoadEntities.Values);
            if (replacementRoadEntities.Count == 0) return false;
            using (NativeArray<Entity> roads = m_RoadInstanceQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity road in roads)
                    if (EntityManager.Exists(road) && EntityManager.HasComponent<PrefabRef>(road) &&
                        replacementRoadEntities.Contains(EntityManager.GetComponentData<PrefabRef>(road).m_Prefab))
                        return true;
            }
            return false;
        }

        private bool HasCompositionMeshUsingReplacementPieces(RulePrefabCache cache)
        {
            var replacementPieceEntities = new HashSet<Entity>();
            foreach (Entity piece in cache.Pieces.Values)
                if (piece != Entity.Null) replacementPieceEntities.Add(piece);
            if (replacementPieceEntities.Count == 0) return false;

            // Section prefab buffers also refer to cloned pieces. Ignore every
            // entity owned by this cache; only external compositions and the
            // game's generated mesh entities can keep the pieces alive here.
            var ownedPrefabEntities = new HashSet<Entity>(cache.PrefabEntities.Values);
            using (NativeArray<Entity> entities = m_NetCompositionPieceQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity entity in entities)
                {
                    if (ownedPrefabEntities.Contains(entity) || !EntityManager.Exists(entity))
                        continue;
                    DynamicBuffer<NetCompositionPiece> pieces = EntityManager.GetBuffer<NetCompositionPiece>(entity, true);
                    for (int pieceIndex = 0; pieceIndex < pieces.Length; pieceIndex++)
                        if (replacementPieceEntities.Contains(pieces[pieceIndex].m_Piece))
                            return true;
                }
            }
            return false;
        }

        private void ExportSidewalkAtlasDiagnostics(int ruleId, RulePrefabCache cache)
        {
            string userDataPath = Environment.GetEnvironmentVariable("CSII_USERDATAPATH");
            if (string.IsNullOrWhiteSpace(userDataPath))
                userDataPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "AppData", "LocalLow", "Colossal Order", "Cities Skylines II");
            string directory = Path.Combine(userDataPath, "ModsData", "Replacement Solutions", "textures");
            try
            {
                Directory.CreateDirectory(directory);
                foreach (var map in new[]
                {
                    (Property: "_BaseColorMap", Suffix: "BaseColor", Kind: "color"),
                    (Property: "_NormalMap", Suffix: "Normal", Kind: "normal"),
                    (Property: "_MaskMap", Suffix: "Mask", Kind: "mask"),
                })
                {
                    KeyValuePair<string, TextureAsset> generated = cache.CapturedTextures.FirstOrDefault(entry =>
                        entry.Key.StartsWith("sidewalk|" + map.Property + "|", StringComparison.Ordinal));
                    if (generated.Value == null) continue;
                    string path = Path.Combine(directory, "RoadSidewalkAtlas_Rule_" + ruleId + "_" + map.Suffix + ".png");
                    ExportRoadTextureDiagnostic(generated.Value, null, path, map.Kind,
                        "generated sidewalk atlas " + map.Property);
                }
            }
            catch (Exception)
            {
                /* Mod.Log.Error(exception, "Could not export generated sidewalk atlas diagnostics to " + directory) */;
            }
        }

        private static bool ExportRoadTextureDiagnostic(TextureAsset asset, Texture texture, string path, string kind, string description)
        {
            bool loadedAsset = false;
            Texture2D loadedTexture = null;
            RenderTexture target = null;
            Texture2D readback = null;
            RenderTexture previous = RenderTexture.active;
            try
            {
                if (texture == null && asset != null)
                {
                    loadedAsset = true;
                    loadedTexture = asset.Load<Texture2D>(0, TextureAsset.KeepOnCPU.Object);
                    texture = loadedTexture;
                }
                if (texture == null) throw new InvalidOperationException("No texture or TextureAsset was available");

                target = RenderTexture.GetTemporary(texture.width, texture.height, 0,
                    RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                Graphics.Blit(texture, target);
                RenderTexture.active = target;
                readback = new Texture2D(texture.width, texture.height, TextureFormat.RGBA32, false, true);
                readback.ReadPixels(new Rect(0, 0, texture.width, texture.height), 0, 0, false);
                readback.Apply(false, false);
                File.WriteAllBytes(path, ImageConversion.EncodeToPNG(readback));
                /* Mod.Log.InfoFormat("Saved road {0} diagnostic: source='{1}', size={2}x{3}, path='{4}'",
                    kind, description, texture.width, texture.height, path) */;
                return true;
            }
            catch (Exception)
            {
                /* Mod.Log.Error(exception, "Could not save road " + kind + " diagnostic " + description) */;
                return false;
            }
            finally
            {
                RenderTexture.active = previous;
                if (target != null) RenderTexture.ReleaseTemporary(target);
                if (readback != null) UnityEngine.Object.Destroy(readback);
                if (loadedAsset)
                {
                    asset.Unload();
                }
            }
        }

        private void StartRoadReplacementInputWatch()
        {
            m_WatchedMaterialStates.Clear();
            foreach (KeyValuePair<string, SurfaceAsset> entry in m_ReplacementCachesByRule.Values
                         .SelectMany(cache => cache.Materials))
                m_WatchedMaterialStates[entry.Key] = DescribeMaterialState(entry.Value);
            m_WatchedRoadCompositions.Clear();
            using (NativeArray<Entity> roads = m_RoadInstanceQuery.ToEntityArray(Allocator.Temp))
                foreach (Entity road in roads)
                    if (EntityManager.HasComponent<PrefabRef>(road) &&
                        IsReplacementRoadPrefab(EntityManager.GetComponentData<PrefabRef>(road).m_Prefab))
                        m_WatchedRoadCompositions[road] = DescribeRoadPrefab(road);
            m_RoadReplacementWatchFrames = 600;
            /* Mod.Log.InfoFormat("Road replacement input watch started: frames=600, materials={0}, smallRoadInstances={1}",
                m_WatchedMaterialStates.Count, m_WatchedRoadCompositions.Count) */;
        }

        private void MonitorRoadReplacementInputs()
        {
            if (m_RoadReplacementWatchFrames <= 0) return;
            m_RoadReplacementWatchFrames--;
            foreach (KeyValuePair<string, SurfaceAsset> entry in m_ReplacementCachesByRule.Values
                         .SelectMany(cache => cache.Materials).ToArray())
            {
                string current = DescribeMaterialState(entry.Value);
                if (!m_WatchedMaterialStates.TryGetValue(entry.Key, out string previous))
                {
                    m_WatchedMaterialStates[entry.Key] = current;
                    continue;
                }
                if (string.Equals(previous, current, StringComparison.Ordinal)) continue;
                /* Mod.Log.WarnFormat("Road replacement input changed after Apply: kind=material, framesRemaining={0}, key='{1}'\n  before: {2}\n  after:  {3}",
                    m_RoadReplacementWatchFrames, entry.Key, previous, current) */;
                m_WatchedMaterialStates[entry.Key] = current;
            }
            foreach (Entity road in m_WatchedRoadCompositions.Keys.ToArray())
            {
                if (!EntityManager.Exists(road) || !EntityManager.HasComponent<PrefabRef>(road)) continue;
                string current = DescribeRoadPrefab(road);
                string previous = m_WatchedRoadCompositions[road];
                if (string.Equals(previous, current, StringComparison.Ordinal)) continue;
                /* Mod.Log.WarnFormat("Road replacement input changed after Apply: kind=road PrefabRef, framesRemaining={0}, road={1}, before='{2}', after='{3}'",
                    m_RoadReplacementWatchFrames, road, previous, current) */;
                m_WatchedRoadCompositions[road] = current;
            }
            if (m_RoadReplacementWatchFrames == 0)
                {
                    /* Mod.Log.Info("Road replacement input watch completed: no further input-state changes will be recorded") */;
                }
        }

        private static string DescribeMaterialState(SurfaceAsset material)
        {
            if (material == null) return "<null>";
            bool loaded = false;
            try
            {
                material.LoadProperties(false);
                loaded = true;
                return "name=" + material.name + ";template=" + material.materialTemplateHash + ";keywords=" +
                    string.Join(",", material.keywords.OrderBy(value => value, StringComparer.Ordinal)) + ";textures=" +
                    string.Join(",", material.textures.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                        .Select(pair => pair.Key + "=" + (pair.Value?.id.ToString() ?? "<null>")));
            }
            catch (Exception exception) { return "<unavailable: " + exception.Message + ">"; }
            finally { if (loaded) material.UnloadProperties(); }
        }

        private string DescribeRoadPrefab(Entity road)
        {
            if (!EntityManager.HasComponent<PrefabRef>(road)) return "<no PrefabRef>";
            return "prefab=" + EntityManager.GetComponentData<PrefabRef>(road).m_Prefab;
        }

        private Dictionary<Entity, RoadWearStats> CaptureRoadWearStats(IEnumerable<Entity> roads)
        {
            var roadSet = new HashSet<Entity>(roads);
            var statsByRoad = new Dictionary<Entity, RoadWearStats>();
            using (NativeArray<Entity> lanes = m_LaneConditionQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity lane in lanes)
                {
                    Entity owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
                    if (!roadSet.Contains(owner)) continue;

                    statsByRoad.TryGetValue(owner, out RoadWearStats stats);
                    stats.Add(EntityManager.GetComponentData<LaneCondition>(lane).m_Wear);
                    statsByRoad[owner] = stats;
                }
            }
            return statsByRoad;
        }

        private bool TryApplyToMatchingRoad(int ruleId, Entity road, Dictionary<Entity, Entity> replacementRoads,
            RoadWearStats wearBefore)
        {
            if (!EntityManager.Exists(road) || !EntityManager.HasComponent<PrefabRef>(road) ||
                !EntityManager.HasComponent<Composition>(road)) return false;

            PrefabRef currentPrefabRef = EntityManager.GetComponentData<PrefabRef>(road);
            Entity sourceRoadPrefab = currentPrefabRef.m_Prefab;
            if (!replacementRoads.TryGetValue(sourceRoadPrefab, out Entity replacementRoadPrefab))
                return false;

            if (currentPrefabRef.m_Prefab == replacementRoadPrefab) return false;

            EntityManager.SetComponentData(road, new PrefabRef(replacementRoadPrefab));

            // CompositionSelectSystem is the authoritative owner of road
            // Composition. Updated makes it select the composition belonging
            // to the new PrefabRef, after which the normal net and batch
            // systems rebuild their derived data.
            EnsureComponent<Updated>(road);
            QueueRoadWearBatchRefresh(road, wearBefore);
            /* Mod.Log.InfoFormat("Road PrefabRef replaced: ruleId='{0}', road={1}, sourcePrefab={2}, replacementPrefab={3}; Updated added for CompositionSelectSystem",
                ruleId, road, sourceRoadPrefab, replacementRoadPrefab) */;
            return true;
        }

        private string GetRuleVariantKey(RoadTextureRule rule)
        {
            var key = new StringBuilder().Append("rule=").Append(rule.id);
            foreach (string sourceRoadId in (rule.sourceRoadIds ?? new List<string>())
                         .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal))
                key.Append("|road=").Append(sourceRoadId);
            foreach (KeyValuePair<string, string> replacement in (rule.roadAreaReplacements ?? new Dictionary<string, string>())
                         .OrderBy(item => item.Key, StringComparer.Ordinal))
                key.Append('|').Append(replacement.Key).Append('=').Append(replacement.Value);
            return key.ToString();
        }

        private Dictionary<Entity, Entity> BuildReplacementPieces(RoadTextureRule rule, HashSet<Entity> sourceRoads,
            RulePrefabCache cache)
        {
            var sourcePieces = new HashSet<Entity>();
            foreach (Entity roadPrefab in sourceRoads)
            {
                if (!m_PrefabSystem.TryGetPrefab<NetGeometryPrefab>(roadPrefab, out NetGeometryPrefab geometry) || geometry == null) continue;
                var visited = new HashSet<NetSectionPrefab>();
                foreach (NetSectionInfo section in geometry.m_Sections ?? Array.Empty<NetSectionInfo>())
                    if (section?.m_Section != null) CollectSectionPieces(section.m_Section, visited, sourcePieces);
            }

            var replacements = new Dictionary<Entity, Entity>();
            bool addedPrefab = false;
            foreach (Entity pieceEntity in sourcePieces)
            {
                if (!m_PrefabSystem.TryGetPrefab<NetPiecePrefab>(pieceEntity, out NetPiecePrefab sourcePiece) || sourcePiece == null) continue;
                string cacheKey = sourcePiece.GetPrefabID().ToString();
                if (cache.Pieces.TryGetValue(cacheKey, out Entity cached) && EntityManager.Exists(cached))
                {
                    replacements[pieceEntity] = cached;
                    continue;
                }

                SurfaceAsset[] clonedMaterials = ClonePieceMaterials(rule.id, cache, sourcePiece);
                if (clonedMaterials == null) continue;
                var clone = (NetPiecePrefab)sourcePiece.Clone(BuildReplacementPrefabName(
                    sourcePiece.name, rule.id, cache, "NetPiecePrefab", cacheKey));
                CopyRenderGeometry(sourcePiece, clone);
                clone.Remove<UIObject>();
                clone.surfaceAssets = clonedMaterials;
                int lodMeshesChanged = CloneLodMeshes(rule.id, cache, sourcePiece, clone, ref addedPrefab);
                if (!m_PrefabSystem.AddPrefab(clone))
                {
                    /* Mod.Log.WarnFormat("Could not register road piece clone: ruleId='{0}', source='{1}'", rule.id, sourcePiece.name) */;
                    continue;
                }
                cache.RegisteredPrefabs.Add(clone);
                Entity cloneEntity = m_PrefabSystem.GetEntity(clone);
                cache.PrefabEntities[clone] = cloneEntity;
                if (cloneEntity == Entity.Null || !EntityManager.Exists(cloneEntity)) continue;
                m_RuntimePrefabsPendingUpdate = true;
                cache.Pieces[cacheKey] = cloneEntity;
                replacements[pieceEntity] = cloneEntity;
                addedPrefab = true;
                bool hasUvRegions = TryGetPrefabUvRegions(sourcePiece, out HashSet<string> uvRegions);
                string[] areas = sourcePiece.surfaceAssets
                    .SelectMany((surface, index) => surface != null
                        ? GetRoadTextureRegions(sourcePiece, index, surface, hasUvRegions, uvRegions)
                        : new List<string>())
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(area => area, StringComparer.Ordinal)
                    .ToArray();
                Mod.Log.InfoFormat("Road piece prefab created: source='{0}', area='{1}', sourceUV={2}, replacementUV={3}",
                    sourcePiece.name, areas.Length == 0 ? "none" : string.Join("+", areas),
                    DescribePrefabUv(sourcePiece), DescribePrefabUv(clone));
            }

            return replacements;
        }

        private int CloneLodMeshes(int ruleId, RulePrefabCache cache, RenderPrefab source, RenderPrefab clone, ref bool addedPrefab)
        {
            if (!source.TryGet<LodProperties>(out LodProperties sourceLod) || sourceLod?.m_LodMeshes == null ||
                !clone.TryGet<LodProperties>(out LodProperties cloneLod) || cloneLod == null)
                return 0;

            int changed = 0;
            for (int index = 0; index < sourceLod.m_LodMeshes.Length; index++)
            {
                RenderPrefab sourceLodMesh = sourceLod.m_LodMeshes[index];
                if (sourceLodMesh == null) continue;

                RenderPrefab replacement = GetOrCreateReplacementLodPrefab(ruleId, cache, sourceLodMesh, ref addedPrefab);
                if (replacement == null || replacement == sourceLodMesh) continue;
                cloneLod.m_LodMeshes[index] = replacement;
                changed++;
            }
            return changed;
        }

        private static string DescribePrefabUv(RenderPrefab prefab)
        {
            if (prefab?.geometryAsset == null) return "<no geometry>";
            if (!TryGetPrefabUvRange(prefab, out Vector2 min, out Vector2 max)) return "<no UV0>";
            return string.Format(CultureInfo.InvariantCulture, "min=({0:F5},{1:F5}),max=({2:F5},{3:F5})",
                min.x, min.y, max.x, max.y);
        }

        private static bool TryGetPrefabUvRange(RenderPrefab prefab, out Vector2 min, out Vector2 max)
        {
            min = new Vector2(float.PositiveInfinity, float.PositiveInfinity);
            max = new Vector2(float.NegativeInfinity, float.NegativeInfinity);
            GeometryAsset geometry = prefab?.geometryAsset;
            if (geometry == null) return false;

            bool hasUv = false;
            try
            {
                Mesh[] meshes = geometry.ObtainMeshes();
                if (meshes == null) return false;
                var uv = new List<Vector2>();
                foreach (Mesh mesh in meshes)
                {
                    if (mesh == null) continue;
                    uv.Clear();
                    mesh.GetUVs(0, uv);
                    foreach (Vector2 coordinate in uv)
                    {
                        min = Vector2.Min(min, coordinate);
                        max = Vector2.Max(max, coordinate);
                        hasUv = true;
                    }
                }
                return hasUv;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                geometry.ReleaseMeshes();
            }
        }

        private static bool TryGetPrefabUvRegions(RenderPrefab prefab, out HashSet<string> regions)
        {
            regions = new HashSet<string>(StringComparer.Ordinal);
            GeometryAsset geometry = prefab?.geometryAsset;
            if (geometry == null) return false;

            try
            {
                Mesh[] meshes = geometry.ObtainMeshes();
                if (meshes == null) return false;
                var uv = new List<Vector2>();
                foreach (Mesh mesh in meshes)
                {
                    if (mesh == null) continue;
                    uv.Clear();
                    mesh.GetUVs(0, uv);
                    foreach (Vector2 coordinate in uv)
                    {
                        float u = coordinate.x;
                        foreach (RoadAtlasRegion region in RoadAtlasRegions.RoadEu)
                        {
                            if (!HorizontalUvCoordinateIsInRegion(u, region)) continue;
                            if (region.Id == "roadway") regions.Add("roadway");
                            else if (region.Id == "inner-curb" || region.Id == "sidewalk" || region.Id == "outer-curb")
                                regions.Add("sidewalk");
                            else if (region.Id == "median") regions.Add("median");
                        }
                    }
                }
                return regions.Count > 0;
            }
            catch (Exception)
            {
                regions.Clear();
                return false;
            }
            finally
            {
                geometry.ReleaseMeshes();
            }
        }

        private static bool HorizontalUvCoordinateIsInRegion(float u, RoadAtlasRegion region)
        {
            float regionMin = (float)region.AtlasLeft / RoadAtlasRegions.AtlasWidth;
            float regionMax = (float)region.AtlasRight / RoadAtlasRegions.AtlasWidth;
            return u >= regionMin && u < regionMax;
        }

        private const string RoadSurfaceShaderName = "BH/NetCompositionMeshLitShader";

        private RenderPrefab GetOrCreateReplacementLodPrefab(int ruleId, RulePrefabCache cache, RenderPrefab source,
            ref bool addedPrefab)
        {
            string cacheKey = source.GetPrefabID().ToString();
            if (cache.LodPrefabs.TryGetValue(cacheKey, out RenderPrefab cached) && cached != null)
                return cached;

            SurfaceAsset[] clonedMaterials = ClonePieceMaterials(ruleId, cache, source);
            var clone = (RenderPrefab)source.Clone(BuildReplacementPrefabName(
                source.name, ruleId, cache, "RenderPrefab", cacheKey));
            CopyRenderGeometry(source, clone);
            bool changed = clonedMaterials != null;
            if (changed) clone.surfaceAssets = clonedMaterials;

            int nestedChanged = CloneLodMeshes(ruleId, cache, source, clone, ref addedPrefab);
            changed |= nestedChanged != 0;
            if (!changed)
            {
                UnityEngine.Object.Destroy(clone);
                return source;
            }

            clone.Remove<UIObject>();

            if (!m_PrefabSystem.AddPrefab(clone))
            {
                /* Mod.Log.WarnFormat("Could not register road LOD prefab clone: ruleId='{0}', source='{1}'", ruleId, source.name) */;
                UnityEngine.Object.Destroy(clone);
                return source;
            }

            cache.RegisteredPrefabs.Add(clone);
            Entity cloneEntity = m_PrefabSystem.GetEntity(clone);
            cache.PrefabEntities[clone] = cloneEntity;
            cache.LodPrefabs[cacheKey] = clone;
            m_RuntimePrefabsPendingUpdate = true;
            addedPrefab = true;
            /* Mod.Log.InfoFormat("Road LOD prefab clone created: ruleId='{0}', source='{1}', clone='{2}', nestedLodMeshesChanged={3}",
                ruleId, source.name, clone.name, nestedChanged) */;
            return clone;
        }

        private static void CopyRenderGeometry(RenderPrefab source, RenderPrefab clone)
        {
            clone.geometryAsset = source.geometryAsset;
            clone.bounds = source.bounds;
            clone.surfaceArea = source.surfaceArea;
            clone.indexCount = source.indexCount;
            clone.vertexCount = source.vertexCount;
            clone.meshCount = source.meshCount;
            clone.isImpostor = source.isImpostor;
            clone.manualVTRequired = source.manualVTRequired;
        }

        private Dictionary<Entity, Entity> BuildReplacementRoadPrefabs(RoadTextureRule rule,
            HashSet<Entity> sourceRoads, RulePrefabCache cache, Dictionary<Entity, Entity> replacementPieces)
        {
            var result = new Dictionary<Entity, Entity>();
            bool addedPrefab = false;
            foreach (Entity sourceRoadEntity in sourceRoads)
            {
                if (!m_PrefabSystem.TryGetPrefab<NetGeometryPrefab>(sourceRoadEntity, out NetGeometryPrefab sourceRoad) ||
                    sourceRoad == null) continue;

                NetGeometryPrefab replacementRoad = GetOrCreateReplacementRoadPrefab(
                    rule.id, cache, sourceRoad, replacementPieces, ref addedPrefab);
                if (replacementRoad == null || replacementRoad == sourceRoad) continue;

                string roadTypeKey = sourceRoad.GetPrefabID().ToString();
                Entity replacementEntity = cache.RoadEntities.TryGetValue(roadTypeKey, out Entity cachedRoadEntity)
                    ? cachedRoadEntity
                    : Entity.Null;
                if (replacementEntity != Entity.Null && EntityManager.Exists(replacementEntity))
                    result[sourceRoadEntity] = replacementEntity;
            }

            return result;
        }

        private NetGeometryPrefab GetOrCreateReplacementRoadPrefab(int ruleId, RulePrefabCache cache,
            NetGeometryPrefab source, Dictionary<Entity, Entity> replacementPieces, ref bool addedPrefab)
        {
            string cacheKey = source.GetPrefabID().ToString();
            if (cache.Roads.TryGetValue(cacheKey, out NetGeometryPrefab cached) && cached != null)
                return cached;

            var replacementSections = new NetSectionInfo[source.m_Sections?.Length ?? 0];
            bool changed = false;
            for (int index = 0; index < replacementSections.Length; index++)
            {
                NetSectionInfo sourceInfo = source.m_Sections[index];
                if (sourceInfo?.m_Section == null)
                {
                    replacementSections[index] = sourceInfo;
                    continue;
                }

                NetSectionPrefab replacementSection = GetOrCreateReplacementSection(
                    ruleId, cache, sourceInfo.m_Section, replacementPieces, ref addedPrefab);
                replacementSections[index] = new NetSectionInfo
                {
                    m_Section = replacementSection,
                    m_RequireAll = sourceInfo.m_RequireAll,
                    m_RequireAny = sourceInfo.m_RequireAny,
                    m_RequireNone = sourceInfo.m_RequireNone,
                    m_HiddenLayers = sourceInfo.m_HiddenLayers,
                    m_Invert = sourceInfo.m_Invert,
                    m_Flip = sourceInfo.m_Flip,
                    m_Median = sourceInfo.m_Median,
                    m_HalfLength = sourceInfo.m_HalfLength,
                    m_Offset = sourceInfo.m_Offset,
                };
                changed |= replacementSection != sourceInfo.m_Section;
            }

            if (!changed)
                return source;

            string sourceName = source.name;
            if (string.IsNullOrWhiteSpace(sourceName) && m_PrefabSystem.TryGetEntity(source, out Entity sourceEntity))
                sourceName = m_PrefabSystem.GetPrefabName(sourceEntity);
            if (string.IsNullOrWhiteSpace(sourceName))
                sourceName = source.GetPrefabID().ToString();
            var clone = (NetGeometryPrefab)source.Clone(
                sourceName + ReplacementRoadNameMarker + BuildReplacementPrefabHash(cache, "RoadPrefab", cacheKey));
            clone.m_Sections = replacementSections;
            clone.Remove<UIObject>();
            if (!m_PrefabSystem.AddPrefab(clone))
            {
                /* Mod.Log.WarnFormat("Could not register replacement road prefab: ruleId='{0}', source='{1}'", ruleId, source.name) */;
                UnityEngine.Object.Destroy(clone);
                return source;
            }

            Entity cloneEntity = m_PrefabSystem.GetEntity(clone);
            cache.Roads[cacheKey] = clone;
            cache.RoadEntities[cacheKey] = cloneEntity;
            cache.RoadSources[cloneEntity] = m_PrefabSystem.GetEntity(source);
            cache.RegisteredPrefabs.Add(clone);
            cache.PrefabEntities[clone] = cloneEntity;
            m_RuntimePrefabsPendingUpdate = true;
            addedPrefab = true;
            /* Mod.Log.InfoFormat("Road replacement prefab created: ruleId='{0}', source='{1}', sourceId='{2}', clone='{3}', cloneId='{4}', sections={5}",
                ruleId, source.name, source.GetPrefabID(), clone.name, clone.GetPrefabID(), replacementSections.Length) */;
            return clone;
        }

        private NetSectionPrefab GetOrCreateReplacementSection(int ruleId, RulePrefabCache cache,
            NetSectionPrefab source, Dictionary<Entity, Entity> replacementPieces, ref bool addedPrefab)
        {
            if (source == null || !m_PrefabSystem.TryGetEntity(source, out _))
                return source;

            string cacheKey = source.GetPrefabID().ToString();
            if (cache.Sections.TryGetValue(cacheKey, out NetSectionPrefab cached) && cached != null &&
                cache.PrefabEntities.TryGetValue(cached, out Entity cachedEntity) &&
                EntityManager.Exists(cachedEntity))
                return cached;

            NetPieceInfo[] sourcePieces = source.m_Pieces ?? Array.Empty<NetPieceInfo>();
            var replacementPiecesInfo = new NetPieceInfo[sourcePieces.Length];
            bool changed = false;
            for (int index = 0; index < sourcePieces.Length; index++)
            {
                NetPieceInfo sourceInfo = sourcePieces[index];
                if (sourceInfo == null) continue;
                replacementPiecesInfo[index] = new NetPieceInfo
                {
                    m_Piece = sourceInfo.m_Piece,
                    m_RequireAll = sourceInfo.m_RequireAll,
                    m_RequireAny = sourceInfo.m_RequireAny,
                    m_RequireNone = sourceInfo.m_RequireNone,
                    m_Offset = sourceInfo.m_Offset,
                };
                if (sourceInfo.m_Piece == null || !m_PrefabSystem.TryGetEntity(sourceInfo.m_Piece, out Entity pieceEntity) ||
                    !replacementPieces.TryGetValue(pieceEntity, out Entity replacementEntity) ||
                    !m_PrefabSystem.TryGetPrefab<NetPiecePrefab>(replacementEntity, out NetPiecePrefab replacementPiece)) continue;

                replacementPiecesInfo[index].m_Piece = replacementPiece;
                changed = true;
            }

            NetSubSectionInfo[] sourceSubSections = source.m_SubSections ?? Array.Empty<NetSubSectionInfo>();
            var replacementSubSections = new NetSubSectionInfo[sourceSubSections.Length];
            for (int index = 0; index < sourceSubSections.Length; index++)
            {
                NetSubSectionInfo sourceInfo = sourceSubSections[index];
                if (sourceInfo?.m_Section == null)
                {
                    replacementSubSections[index] = sourceInfo;
                    continue;
                }

                NetSectionPrefab replacementSection = GetOrCreateReplacementSection(
                    ruleId, cache, sourceInfo.m_Section, replacementPieces, ref addedPrefab);
                replacementSubSections[index] = new NetSubSectionInfo
                {
                    m_Section = replacementSection,
                    m_RequireAll = sourceInfo.m_RequireAll,
                    m_RequireAny = sourceInfo.m_RequireAny,
                    m_RequireNone = sourceInfo.m_RequireNone,
                };
                changed |= replacementSection != sourceInfo.m_Section;
            }

            if (!changed)
                return source;

            string cloneName = BuildReplacementPrefabName(source.name, ruleId, cache, "NetSectionPrefab", cacheKey);
            var clone = (NetSectionPrefab)source.Clone(cloneName);
            clone.m_Pieces = replacementPiecesInfo;
            clone.m_SubSections = replacementSubSections;
            clone.Remove<UIObject>();
            if (!m_PrefabSystem.AddPrefab(clone))
            {
                /* Mod.Log.WarnFormat("Could not register replacement road section: ruleId='{0}', source='{1}'", ruleId, source.name) */;
                UnityEngine.Object.Destroy(clone);
                return source;
            }

            cache.RegisteredPrefabs.Add(clone);
            Entity cloneEntity = m_PrefabSystem.GetEntity(clone);
            cache.PrefabEntities[clone] = cloneEntity;
            cache.Sections[cacheKey] = clone;
            m_RuntimePrefabsPendingUpdate = true;
            addedPrefab = true;
            /* Mod.Log.InfoFormat("Road replacement section created: ruleId='{0}', source='{1}', clone='{2}', replacedPieces={3}, nestedSections={4}",
                ruleId, source.name, clone.name, replacementPiecesInfo.Count(info => info?.m_Piece != null), replacementSubSections.Length) */;
            return clone;
        }

        private void CollectSectionPieces(NetSectionPrefab section, HashSet<NetSectionPrefab> visited, HashSet<Entity> pieces)
        {
            if (section == null || !visited.Add(section)) return;
            if (section.m_SubSections != null)
                foreach (NetSubSectionInfo subsection in section.m_SubSections)
                    if (subsection?.m_Section != null) CollectSectionPieces(subsection.m_Section, visited, pieces);
            if (section.m_Pieces != null)
                foreach (NetPieceInfo info in section.m_Pieces)
                    if (info?.m_Piece != null && m_PrefabSystem.TryGetEntity(info.m_Piece, out Entity pieceEntity)) pieces.Add(pieceEntity);
        }

        private void DumpSmallRoadReplacementTree(Dictionary<Entity, Entity> replacements)
        {
            if (m_SmallRoadReplacementTreeLogged) return;
            using (NativeArray<Entity> prefabs = m_RoadPrefabQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity entity in prefabs)
                {
                    if (!m_PrefabSystem.TryGetPrefab<NetGeometryPrefab>(entity, out NetGeometryPrefab road) || road == null ||
                        !string.Equals(road.name, "Small Road", StringComparison.OrdinalIgnoreCase)) continue;
                    var lines = new List<string>
                    {
                        "Small Road replacement tree: source prefab='" + road.name + "' [" + road.GetPrefabID() + "]",
                        "Each piece shows source -> cloned replacement and both material slots."
                    };
                    var visited = new HashSet<NetSectionPrefab>();
                    foreach (NetSectionInfo section in road.m_Sections ?? Array.Empty<NetSectionInfo>())
                        if (section?.m_Section != null) AppendSectionTree(lines, section.m_Section, replacements, visited, "", section.m_Offset);
                    /* Mod.Log.Info("\n" + string.Join("\n", lines)) */;
                    m_SmallRoadReplacementTreeLogged = true;
                    return;
                }
            }
        }

        private void AppendSectionTree(List<string> lines, NetSectionPrefab section, Dictionary<Entity, Entity> replacements,
            HashSet<NetSectionPrefab> visited, string indent, Unity.Mathematics.float3 sectionOffset)
        {
            if (!visited.Add(section))
            {
                lines.Add(indent + "└─ Section '" + section.name + "' <already shown>");
                return;
            }
            lines.Add(indent + "└─ Section '" + section.name + "' [" + section.GetPrefabID() + "]; offset=" + sectionOffset);
            string childIndent = indent + "   ";
            foreach (NetPieceInfo info in section.m_Pieces ?? Array.Empty<NetPieceInfo>())
            {
                if (info?.m_Piece == null || !m_PrefabSystem.TryGetEntity(info.m_Piece, out Entity sourceEntity)) continue;
                replacements.TryGetValue(sourceEntity, out Entity cloneEntity);
                NetPiecePrefab clone = cloneEntity != Entity.Null && m_PrefabSystem.TryGetPrefab<NetPiecePrefab>(cloneEntity, out NetPiecePrefab resolved) ? resolved : null;
                lines.Add(childIndent + "├─ Piece '" + info.m_Piece.name + "' [" + info.m_Piece.GetPrefabID() + "]; offset=" + info.m_Offset +
                    (clone == null ? "\n" + childIndent + "│  └─ replacement: <none>" : "\n" + childIndent + "│  └─ replacement: '" + clone.name + "' [" + clone.GetPrefabID() + "]"));
                AppendPieceMaterials(lines, childIndent + "│     ", info.m_Piece, clone);
            }
            foreach (NetSubSectionInfo sub in section.m_SubSections ?? Array.Empty<NetSubSectionInfo>())
                if (sub?.m_Section != null) AppendSectionTree(lines, sub.m_Section, replacements, visited, childIndent, default);
        }

        private static void AppendPieceMaterials(List<string> lines, string indent, NetPiecePrefab source, NetPiecePrefab clone)
        {
            SurfaceAsset[] sourceMaterials = source.surfaceAssets?.ToArray() ?? Array.Empty<SurfaceAsset>();
            SurfaceAsset[] cloneMaterials = clone?.surfaceAssets?.ToArray() ?? Array.Empty<SurfaceAsset>();
            int length = Math.Max(sourceMaterials.Length, cloneMaterials.Length);
            for (int index = 0; index < length; index++)
            {
                SurfaceAsset original = index < sourceMaterials.Length ? sourceMaterials[index] : null;
                SurfaceAsset replacement = index < cloneMaterials.Length ? cloneMaterials[index] : null;
                lines.Add(indent + "├─ Material slot " + index + ": " + DescribeMaterial(original) + " => " + DescribeMaterial(replacement));
            }
        }

        private static string DescribeMaterial(SurfaceAsset material)
        {
            if (material == null) return "<none>";
            bool loaded = false;
            try
            {
                material.LoadProperties(false);
                loaded = true;
                string maps = string.Join(", ", material.textures.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => pair.Key + "=" + (pair.Value?.name ?? "<null>")));
                return "'" + material.name + "'; template=" + material.materialTemplateHash + "; keywords=[" +
                    string.Join(",", material.keywords.OrderBy(value => value, StringComparer.Ordinal)) + "]; maps=[" + maps + "]";
            }
            catch (Exception exception) { return "'" + material.name + "'; <unavailable: " + exception.Message + ">"; }
            finally { if (loaded) material.UnloadProperties(); }
        }

        private SurfaceAsset[] ClonePieceMaterials(int ruleId, RulePrefabCache cache, RenderPrefab sourcePiece)
        {
            SurfaceAsset[] sourceMaterials = sourcePiece.surfaceAssets?.ToArray() ?? Array.Empty<SurfaceAsset>();
            var clones = (SurfaceAsset[])sourceMaterials.Clone();
            bool hasUvRegions = TryGetPrefabUvRegions(sourcePiece, out HashSet<string> uvRegions);
            bool changed = false;
            for (int index = 0; index < sourceMaterials.Length; index++)
            {
                SurfaceAsset source = sourceMaterials[index];
                if (source == null) continue;
                List<string> regionIds = GetRoadTextureRegions(sourcePiece, index, source, hasUvRegions, uvRegions);
                if (regionIds.Count == 0) continue;
                SurfaceAsset replacement = GetOrCreateReplacementMaterial(ruleId, cache, source, regionIds);
                if (replacement == null || replacement == source) continue;
                clones[index] = replacement;
                changed = true;
                /* Mod.Log.InfoFormat("Road texture material assigned to mesh: piecePrefab='{0}' [{1}], geometryAsset='{2}' [{3}], assetInstanceId={4}, materialSlot={5}, region='{6}', sourceSurface='{7}', replacementSurface='{8}'",
                    sourcePiece.name, sourcePiece.GetPrefabID(),
                    sourcePiece.geometryAsset != null ? sourcePiece.geometryAsset.name : "<none>",
                    sourcePiece.geometryAsset != null ? sourcePiece.geometryAsset.id.ToString() : "<none>",
                    sourcePiece.geometryAsset != null ? sourcePiece.geometryAsset.GetInstanceId() : 0,
                    index, string.Join("+", regionIds), source.name, replacement.name) */;
            }
            return changed ? clones : null;
        }

        private static List<string> GetRoadTextureRegions(RenderPrefab piece, int slotIndex, SurfaceAsset surface,
            bool hasUvRegions, IReadOnlyCollection<string> uvRegions)
        {
            var regions = new List<string>(2);
            bool loadedSurface = false;
            try
            {
                surface.LoadProperties(useVT: false);
                loadedSurface = true;
                if (surface.textures == null) return regions;

                Material template = surface.GetTemplateMaterial();
                if (template?.shader == null || template.shader.name != RoadSurfaceShaderName) return regions;

                bool hasRoadEuAtlas = surface.textures.TryGetValue("_BaseColorMap", out TextureAsset baseColor) &&
                    baseColor != null && baseColor.name.StartsWith(RoadAtlasRegions.DefiningTexturePrefix, StringComparison.Ordinal);
                bool hasRoadEuWorldspaceAlbedo = surface.textures.TryGetValue("_WorldspaceAlbedo", out TextureAsset worldspaceAlbedo) &&
                    worldspaceAlbedo != null && worldspaceAlbedo.name.StartsWith("RoadEUWorldspace_BaseColor_", StringComparison.Ordinal);
                bool hasRoadEuWorldspaceNormal = surface.textures.TryGetValue("_WorldspaceNormalMap", out TextureAsset worldspaceNormal) &&
                    worldspaceNormal != null && worldspaceNormal.name.StartsWith("RoadEUWorldspace_Normal_", StringComparison.Ordinal);
                bool isRoadwayMaterial = hasRoadEuWorldspaceAlbedo && hasRoadEuWorldspaceNormal;
                if (!hasRoadEuAtlas && !isRoadwayMaterial) return regions;

                // Match Enhanced Graphics: the road shader plus the original RoadEU worldspace
                // albedo and normal identify roadway materials independently of BaseColorMap.
                if (isRoadwayMaterial)
                    regions.Add("roadway");
                if (hasRoadEuAtlas && hasUvRegions && uvRegions != null && uvRegions.Contains("sidewalk"))
                    regions.Add("sidewalk");
                if (hasRoadEuAtlas && hasUvRegions && uvRegions != null && uvRegions.Contains("median"))
                    regions.Add("median");

                /* Mod.Log.InfoFormat("Road material slot classified by prefab SurfaceAsset maps: piece='{0}' [{1}], slot={2}, classifiedAs='{3}', worldspaceAlbedo='{4}', baseColorMap='{5}'",
                    piece.name, piece.GetPrefabID(), slotIndex, regions.Count == 0 ? "none" : string.Join("+", regions),
                    hasRoadEuWorldspaceAlbedo ? worldspaceAlbedo.name : "<no RoadEU worldspace map>",
                    hasRoadEuAtlas ? baseColor.name : "<no RoadEU atlas>") */;
                return regions;
            }
            catch (Exception)
            {
                /* Mod.Log.Warn(exception, "Could not classify road material slot from prefab SurfaceAsset maps: piece=" + piece.name + ", slot=" + slotIndex) */;
                return regions;
            }
            finally
            {
                if (loadedSurface) surface.UnloadProperties();
            }
        }

        private SurfaceAsset GetOrCreateReplacementMaterial(int ruleId, RulePrefabCache cache, SurfaceAsset source,
            IReadOnlyCollection<string> regionIds)
        {
            string regionId = string.Join("+", regionIds.OrderBy(region => region, StringComparer.Ordinal));
            string materialKey = cache.VariantKey + "|region=" + regionId + "|" + source.id;
            string cacheKey = "region=" + regionId + "|" + source.id;
            cache.Materials.TryGetValue(cacheKey, out SurfaceAsset cachedMaterial);

            bool loaded = false;
            try
            {
                source.LoadProperties(useVT: false);
                loaded = true;
                var textures = source.textures.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
                var floats = source.floats.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
                var vectors = source.vectors.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
                var colors = source.colors.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
                bool hasReplacementKeywords = TryGetReplacementNormalKeywords(ruleId, regionIds,
                    out string[] replacementKeywords, out string keywordSource);
                IEnumerable<string> effectiveKeywords = hasReplacementKeywords
                    ? source.keywords.Concat(replacementKeywords).Distinct(StringComparer.Ordinal).ToArray()
                    : source.keywords;
                int changedMaps = 0;
                bool changedMaterialParameters = ApplyReplacementMaterialParameters(ruleId, regionIds, source,
                    floats, vectors, colors);
                if (regionIds.Contains("roadway"))
                {
                    foreach (RoadAtlasTextureLayer layer in RoadAtlasRegions.RoadEuTextureLayers)
                    {
                        RoadAtlasRegion roadway = RoadAtlasRegions.RoadEu.First(region => region.Id == "roadway");
                        string worldspaceProperty = roadway.GetDestinationProperty(layer.MaterialProperty);
                        if (RoadTextureSourceRegistry.TryGet(ruleId, "roadway", worldspaceProperty, out _, out _))
                        {
                            TextureAsset replacement = GetOrCreateCapturedTexture(ruleId, cache, "roadway", worldspaceProperty, layer);
                            if (replacement != null)
                            {
                                textures[worldspaceProperty] = replacement;
                                changedMaps++;
                            }
                        }
                    }

                }
                if (regionIds.Contains("sidewalk") || regionIds.Contains("median"))
                {
                    ReplaceStandardRoadMap(textures, ruleId, cache, "_BaseColorMap",
                        "RoadEU_BaseColor_", true, ref changedMaps);
                    ReplaceStandardRoadMap(textures, ruleId, cache, "_NormalMap",
                        "RoadEU_Normal_", false, ref changedMaps);
                    ReplaceStandardRoadMap(textures, ruleId, cache, "_MaskMap",
                        "RoadEU_MaskMap_", false, ref changedMaps);
                }
                if (cachedMaterial != null)
                {
                    cachedMaterial.UpdateTextures(textures);
                    cachedMaterial.UpdateFloats(floats);
                    cachedMaterial.UpdateVectors(vectors);
                    cachedMaterial.UpdateColors(colors);
                    cachedMaterial.UpdateKeywords(effectiveKeywords);
                    /* Mod.Log.InfoFormat("Road material clone refreshed: ruleId='{0}', source='{1}', clone='{2}', replacedMaps={3}, keywordSource='{4}', keywords=[{5}]",
                        ruleId, source.name, cachedMaterial.name, changedMaps,
                        hasReplacementKeywords ? keywordSource : "road prefab material",
                        string.Join(",", effectiveKeywords.OrderBy(keyword => keyword, StringComparer.Ordinal))) */;
                    return cachedMaterial;
                }
                if (changedMaps == 0 && !changedMaterialParameters) return source;

                string assetName = "RoadMaterial_Rule_" + ruleId + "_" + ShortHash(materialKey);
                SurfaceAsset clone = cache.RuntimeAssetDatabase.AddAsset<SurfaceAsset>(
                    AssetDataPath.Create("Replacement Solutions Runtime", assetName), CreateRuntimeGuid("Surface/" + materialKey));
                if (clone == null) return null;
                clone.CopyFrom(source);
                clone.UpdateTextures(textures);
                clone.UpdateFloats(floats);
                clone.UpdateVectors(vectors);
                clone.UpdateColors(colors);
                clone.UpdateKeywords(effectiveKeywords);
                cache.Materials[cacheKey] = clone;
                LogRoadMaterialComparison(source, clone);
                /* Mod.Log.InfoFormat("Road material clone created: ruleId='{0}', source='{1}', clone='{2}', replacedMaps={3}, keywordSource='{4}', keywords=[{5}]",
                    ruleId, source.name, clone.name, changedMaps,
                    hasReplacementKeywords ? keywordSource : "road prefab material",
                    string.Join(",", effectiveKeywords.OrderBy(keyword => keyword, StringComparer.Ordinal))) */;
                return clone;
            }
            catch (Exception)
            {
                /* Mod.Log.Error(exception, "Could not clone road material " + source.name) */;
                return null;
            }
            finally
            {
                if (loaded) source.UnloadProperties();
            }
        }

        private static bool ApplyReplacementMaterialParameters(int ruleId, IReadOnlyCollection<string> regionIds,
            SurfaceAsset roadMaterial, Dictionary<string, float> floats, Dictionary<string, Vector4> vectors,
            Dictionary<string, Color> colors)
        {
            string selectedRegion = regionIds.Contains("roadway") ? "roadway" :
                regionIds.Contains("sidewalk") ? "sidewalk" :
                regionIds.OrderBy(region => region, StringComparer.Ordinal).FirstOrDefault();
            if (selectedRegion == null ||
                !RoadTextureSourceRegistry.TryGetMaterialParameters(ruleId, selectedRegion,
                    out RoadSurfaceMaterialParameters replacementParameters)) return false;

            Material roadTemplate = roadMaterial.GetTemplateMaterial();
            if (roadTemplate == null) return false;

            bool changed = false;
            foreach (KeyValuePair<string, float> parameter in replacementParameters.Floats)
            {
                if (!roadTemplate.HasProperty(Shader.PropertyToID(parameter.Key))) continue;
                floats[parameter.Key] = parameter.Value;
                changed = true;
            }
            foreach (KeyValuePair<string, Vector4> parameter in replacementParameters.Vectors)
            {
                if (!roadTemplate.HasProperty(Shader.PropertyToID(parameter.Key))) continue;
                vectors[parameter.Key] = parameter.Value;
                changed = true;
            }
            foreach (KeyValuePair<string, Color> parameter in replacementParameters.Colors)
            {
                if (!roadTemplate.HasProperty(Shader.PropertyToID(parameter.Key))) continue;
                colors[parameter.Key] = parameter.Value;
                changed = true;
            }
            return changed;
        }

        private static bool TryGetReplacementNormalKeywords(int ruleId, IReadOnlyCollection<string> regionIds,
            out string[] keywords, out string sourceDescription)
        {
            var candidates = new List<(string Region, string[] Keywords)>();
            foreach (string region in regionIds)
            {
                string property = region == "roadway" ? "_WorldspaceNormalMap" :
                    region == "sidewalk" ? "_NormalMap" : null;
                if (property == null || !RoadTextureSourceRegistry.TryGet(ruleId, region, property,
                        out _, out _, out string[] capturedKeywords)) continue;
                candidates.Add((region, capturedKeywords));
            }

            if (candidates.Count == 0)
            {
                keywords = Array.Empty<string>();
                sourceDescription = "";
                return false;
            }

            string[] first = candidates[0].Keywords;
            bool allMatch = candidates.Skip(1).All(candidate =>
                first.OrderBy(keyword => keyword, StringComparer.Ordinal)
                    .SequenceEqual(candidate.Keywords.OrderBy(keyword => keyword, StringComparer.Ordinal), StringComparer.Ordinal));
            if (!allMatch)
            {
                /* Mod.Log.WarnFormat("Road material keyword sources conflict: ruleId='{0}', regions=[{1}]; keeping road prefab keywords because this material slot serves both normal maps",
                    ruleId, string.Join("; ", candidates.Select(candidate => candidate.Region + "=[" +
                        string.Join(",", candidate.Keywords.OrderBy(keyword => keyword, StringComparer.Ordinal)) + "]"))) */;
                keywords = Array.Empty<string>();
                sourceDescription = "conflict";
                return false;
            }

            keywords = first;
            sourceDescription = string.Join("+", candidates.Select(candidate => candidate.Region));
            return true;
        }

        private void ReplaceStandardRoadMap(Dictionary<string, TextureAsset> textures, int ruleId, RulePrefabCache cache,
            string property, string expectedPrefix, bool isSrgb, ref int changedMaps)
        {
            if (!textures.TryGetValue(property, out TextureAsset original) || original == null ||
                !original.name.StartsWith(expectedPrefix, StringComparison.Ordinal)) return;
            var layer = new RoadAtlasTextureLayer(property, original.name, isSrgb);
            TextureAsset replacement = GetOrCreateSidewalkAtlasTexture(ruleId, cache, original, property, layer);
            if (replacement == null) return;
            textures[property] = replacement;
            changedMaps++;
        }

        private TextureAsset GetOrCreateSidewalkAtlasTexture(int ruleId, RulePrefabCache cache,
            TextureAsset originalAtlasAsset, string property, RoadAtlasTextureLayer layer)
        {
            string sourceKey = originalAtlasAsset.id.ToString();
            string cacheKey = "sidewalk|" + property + "|" + sourceKey;
            if (cache.CapturedTextures.TryGetValue(cacheKey, out TextureAsset cached)) return cached;

            var replacements = new List<(RoadAtlasRegion Region, TextureAsset Asset, Texture Texture)>();
            foreach (RoadAtlasRegion region in RoadAtlasRegions.RoadEu.Where(candidate =>
                         candidate.Id == "inner-curb" || candidate.Id == "sidewalk" || candidate.Id == "outer-curb" || candidate.Id == "median"))
            {
                string destination = region.GetDestinationProperty(property);
                if (!RoadTextureSourceRegistry.TryGet(ruleId, region.Id, destination,
                        out TextureAsset targetAsset, out Texture targetTexture))
                    continue;
                replacements.Add((region, targetAsset, targetTexture));
            }
            if (replacements.Count == 0) return null;

            Texture2D originalAtlas = null;
            bool loadedOriginal = false;
            Texture2D result = null;
            try
            {
                originalAtlas = originalAtlasAsset.Load<Texture2D>(0, TextureAsset.KeepOnCPU.Object);
                loadedOriginal = originalAtlas != null;
                if (originalAtlas == null) return null;

                Color32[] atlasPixels = ReadTexturePixels(originalAtlas, layer.IsSrgb);
                result = new Texture2D(originalAtlas.width, originalAtlas.height, TextureFormat.RGBA32,
                    originalAtlas.mipmapCount > 1, !layer.IsSrgb)
                {
                    name = "RoadSidewalkAtlas_Rule_" + ruleId + "_" + property,
                    wrapModeU = originalAtlas.wrapModeU,
                    wrapModeV = originalAtlas.wrapModeV,
                    filterMode = originalAtlas.filterMode,
                    anisoLevel = originalAtlas.anisoLevel,
                };

                foreach (var replacement in replacements)
                {
                    Texture target = replacement.Texture;
                    Texture2D loadedTarget = null;
                    bool loadedTargetAsset = false;
                    try
                    {
                        if (target == null && replacement.Asset != null)
                        {
                            loadedTarget = replacement.Asset.Load<Texture2D>(0, TextureAsset.KeepOnCPU.Object);
                            loadedTargetAsset = loadedTarget != null;
                            target = loadedTarget;
                        }
                        if (target == null) continue;

                        Color32[] targetPixels = ReadTexturePixels(target, layer.IsSrgb);
                        int atlasHeight = originalAtlas.height;
                        int regionHeight = replacement.Region.GetHeight(atlasHeight);
                        int left = Mathf.Clamp(replacement.Region.X, 0, originalAtlas.width - 1);
                        int right = Mathf.Clamp(replacement.Region.X + replacement.Region.Width, left + 1, originalAtlas.width);
                        int bottom = Mathf.Clamp(atlasHeight - replacement.Region.Y - regionHeight, 0, atlasHeight - 1);
                        int top = Mathf.Clamp(atlasHeight - replacement.Region.Y, bottom + 1, atlasHeight);
                        int regionWidth = right - left;
                        int cropWidth = replacement.Region.ScaleMode == RoadAtlasScaleMode.FitRegionWidth
                            ? target.width
                            : Mathf.Min(replacement.Region.Width, target.width);
                        int cropHeight = replacement.Region.UsesFullTextureHeight
                            ? target.height
                            : Mathf.Min(replacement.Region.Height, target.height);
                        cropWidth = Mathf.Max(1, cropWidth);
                        cropHeight = Mathf.Max(1, cropHeight);
                        int sourceBottom = target.height - cropHeight;
                        float tileHeight = Mathf.Max(1f, (float)regionWidth * cropHeight / cropWidth);

                        for (int y = bottom; y < top; y++)
                        {
                            float yInTile = (y - bottom) % tileHeight;
                            int targetY = Mathf.Clamp(sourceBottom + Mathf.FloorToInt(yInTile / tileHeight * cropHeight),
                                sourceBottom, target.height - 1);
                            int atlasRow = y * originalAtlas.width;
                            int targetRow = targetY * target.width;
                            for (int x = left; x < right; x++)
                            {
                                int targetX = Mathf.Clamp(Mathf.FloorToInt((x - left) / (float)regionWidth * cropWidth), 0, cropWidth - 1);
                                atlasPixels[atlasRow + x] = targetPixels[targetRow + targetX];
                            }
                        }

                        ApplyAtlasBleed(atlasPixels, originalAtlas.width, atlasHeight, replacement.Region,
                            left, right, bottom, top);
                    }
                    finally
                    {
                        if (loadedTargetAsset) replacement.Asset.Unload();
                    }
                }

                result.SetPixels32(atlasPixels);
                result.Apply(updateMipmaps: originalAtlas.mipmapCount > 1, makeNoLongerReadable: false);
                string variantHash = ShortHash(cache.VariantKey);
                string assetName = "RoadSidewalkAtlas_Rule_" + ruleId + "_" + variantHash + "_" + property;
                TextureAsset registered = cache.RuntimeAssetDatabase.AddAsset<TextureAsset, Texture>(
                    AssetDataPath.Create("Replacement Solutions Runtime", assetName), result,
                    CreateRuntimeGuid("Texture/SidewalkAtlas/" + cache.VariantKey + "/" + sourceKey + "/" + property));
                if (registered == null) return null;
                cache.CapturedTextures[cacheKey] = registered;
                result = null;
                return registered;
            }
            catch (Exception)
            {
                /* Mod.Log.Error(exception, "Could not compose sidewalk RoadEU atlas for " + property) */;
                return null;
            }
            finally
            {
                if (loadedOriginal) originalAtlasAsset.Unload();
                if (result != null) UnityEngine.Object.Destroy(result);
            }
        }

        private static Color32[] ReadTexturePixels(Texture texture, bool isSrgb)
        {
            RenderTexture previous = RenderTexture.active;
            RenderTexture target = null;
            Texture2D readable = null;
            try
            {
                target = RenderTexture.GetTemporary(texture.width, texture.height, 0, RenderTextureFormat.ARGB32,
                    isSrgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                Graphics.Blit(texture, target);
                RenderTexture.active = target;
                readable = new Texture2D(texture.width, texture.height, TextureFormat.RGBA32, false, !isSrgb);
                readable.ReadPixels(new Rect(0, 0, texture.width, texture.height), 0, 0, false);
                readable.Apply(false, false);
                return readable.GetPixels32();
            }
            finally
            {
                if (readable != null) UnityEngine.Object.Destroy(readable);
                RenderTexture.active = previous;
                if (target != null) RenderTexture.ReleaseTemporary(target);
            }
        }

        private static void ApplyAtlasBleed(Color32[] pixels, int atlasWidth, int atlasHeight,
            RoadAtlasRegion region, int left, int right, int bottom, int top)
        {
            int bleedLeft = Mathf.Min(region.BleedLeft, left);
            int bleedRight = Mathf.Min(region.BleedRight, atlasWidth - right);
            int bleedBottom = Mathf.Min(region.BleedBottom, bottom);
            int bleedTop = Mathf.Min(region.BleedTop, atlasHeight - top);
            int expandedLeft = left - bleedLeft;
            int expandedRight = right + bleedRight;
            const int edgeStripPixels = 4;
            int stripWidth = Mathf.Min(edgeStripPixels, right - left);
            int stripHeight = Mathf.Min(edgeStripPixels, top - bottom);

            for (int y = bottom; y < top; y++)
            {
                int row = y * atlasWidth;
                for (int x = expandedLeft; x < left; x++)
                {
                    float stretch = bleedLeft <= 1 ? 0f : (left - 1 - x) / (float)(bleedLeft - 1);
                    pixels[row + x] = SampleBleedStrip(pixels, row, left, 1, stripWidth, stretch);
                }

                for (int x = right; x < expandedRight; x++)
                {
                    float stretch = bleedRight <= 1 ? 0f : (x - right) / (float)(bleedRight - 1);
                    pixels[row + x] = SampleBleedStrip(pixels, row, right - 1, -1, stripWidth, stretch);
                }
            }

            for (int y = bottom - bleedBottom; y < bottom; y++)
            {
                int row = y * atlasWidth;
                float stretch = bleedBottom <= 1 ? 0f : (bottom - y - 1) / (float)(bleedBottom - 1);
                float sourcePosition = stretch * (stripHeight - 1);
                int sourceOffset = Mathf.FloorToInt(sourcePosition);
                float blend = sourcePosition - sourceOffset;
                int firstSourceRow = (bottom + sourceOffset) * atlasWidth;
                int secondSourceRow = (bottom + Mathf.Min(sourceOffset + 1, stripHeight - 1)) * atlasWidth;
                for (int x = expandedLeft; x < expandedRight; x++)
                {
                    int sourceX = Mathf.Clamp(x, left, right - 1);
                    pixels[row + x] = LerpColor32(pixels[firstSourceRow + sourceX], pixels[secondSourceRow + sourceX], blend);
                }
            }

            for (int y = top; y < top + bleedTop; y++)
            {
                int row = y * atlasWidth;
                float stretch = bleedTop <= 1 ? 0f : (y - top) / (float)(bleedTop - 1);
                float sourcePosition = stretch * (stripHeight - 1);
                int sourceOffset = Mathf.FloorToInt(sourcePosition);
                float blend = sourcePosition - sourceOffset;
                int firstSourceRow = (top - 1 - sourceOffset) * atlasWidth;
                int secondSourceRow = (top - 1 - Mathf.Min(sourceOffset + 1, stripHeight - 1)) * atlasWidth;
                for (int x = expandedLeft; x < expandedRight; x++)
                {
                    int sourceX = Mathf.Clamp(x, left, right - 1);
                    pixels[row + x] = LerpColor32(pixels[firstSourceRow + sourceX], pixels[secondSourceRow + sourceX], blend);
                }
            }
        }

        private static Color32 SampleBleedStrip(Color32[] pixels, int row, int startX, int direction,
            int stripLength, float stretch)
        {
            float sourcePosition = Mathf.Clamp01(stretch) * (stripLength - 1);
            int sourceOffset = Mathf.FloorToInt(sourcePosition);
            float blend = sourcePosition - sourceOffset;
            Color32 first = pixels[row + startX + direction * sourceOffset];
            Color32 second = pixels[row + startX + direction * Mathf.Min(sourceOffset + 1, stripLength - 1)];
            return LerpColor32(first, second, blend);
        }

        private static Color32 LerpColor32(Color32 first, Color32 second, float amount)
        {
            amount = Mathf.Clamp01(amount);
            return new Color32(
                (byte)Mathf.RoundToInt(Mathf.Lerp(first.r, second.r, amount)),
                (byte)Mathf.RoundToInt(Mathf.Lerp(first.g, second.g, amount)),
                (byte)Mathf.RoundToInt(Mathf.Lerp(first.b, second.b, amount)),
                (byte)Mathf.RoundToInt(Mathf.Lerp(first.a, second.a, amount)));
        }

        private static void LogRoadMaterialComparison(SurfaceAsset source, SurfaceAsset clone)
        {
            /* Mod.Log.Info("Road material comparison (source loaded without VT; clone after CopyFrom):\n  SOURCE: " + Describe(source) + "\n  CLONE: " + Describe(clone)); */
        }

        private TextureAsset GetOrCreateCapturedTexture(int ruleId, RulePrefabCache cache, string region,
            string destinationProperty, RoadAtlasTextureLayer layer)
        {
            if (!RoadTextureSourceRegistry.TryGet(ruleId, region, destinationProperty, out TextureAsset sourceAsset, out Texture sourceTexture))
            {
                /* Mod.Log.WarnFormat("Road replacement source texture was not captured: ruleId='{0}', region='{1}', destination='{2}'",
                    ruleId, region, destinationProperty) */;
                return null;
            }
            if (sourceAsset != null) return sourceAsset;

            string sourceId = sourceAsset != null ? sourceAsset.id.ToString() : sourceTexture != null ? sourceTexture.GetInstanceID().ToString() : "none";
            string key = cache.VariantKey + "|" + region + "|" + destinationProperty + "|" + sourceId;
            string cacheKey = region + "|" + destinationProperty + "|" + sourceId;
            if (cache.CapturedTextures.TryGetValue(cacheKey, out TextureAsset cached)) return cached;
            bool loadedSourceAsset = false;
            if (sourceTexture == null && sourceAsset != null)
            {
                sourceTexture = sourceAsset.Load<Texture2D>(0, TextureAsset.KeepOnCPU.Object);
                loadedSourceAsset = sourceTexture != null;
                if (sourceTexture == null)
                {
                    sourceAsset.Unload();
                    return null;
                }
            }
            if (sourceTexture == null) return null;

            Texture2D copy = null;
            RenderTexture target = null;
            RenderTexture previous = RenderTexture.active;
            try
            {
                bool isSrgb = layer.IsSrgb;
                target = RenderTexture.GetTemporary(sourceTexture.width, sourceTexture.height, 0,
                    RenderTextureFormat.ARGB32, isSrgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                Graphics.Blit(sourceTexture, target);
                RenderTexture.active = target;
                copy = new Texture2D(sourceTexture.width, sourceTexture.height, TextureFormat.RGBA32,
                    sourceTexture.mipmapCount > 1, !isSrgb);
                copy.ReadPixels(new Rect(0, 0, sourceTexture.width, sourceTexture.height), 0, 0, false);
                copy.wrapModeU = sourceTexture.wrapModeU;
                copy.wrapModeV = sourceTexture.wrapModeV;
                copy.filterMode = sourceTexture.filterMode;
                copy.anisoLevel = sourceTexture.anisoLevel;
                copy.Apply(updateMipmaps: sourceTexture.mipmapCount > 1, makeNoLongerReadable: false);
                string variantHash = ShortHash(cache.VariantKey);
                copy.name = "Road_Rule_" + ruleId + "_" + variantHash + "_" + region + destinationProperty;
                TextureAsset registered = cache.RuntimeAssetDatabase.AddAsset<TextureAsset, Texture>(
                    AssetDataPath.Create("Replacement Solutions Runtime", "RoadTexture_Rule_" + ruleId + "_" + variantHash + "_" + region + destinationProperty),
                    copy, CreateRuntimeGuid("Texture/" + key));
                if (registered == null) throw new InvalidOperationException("Could not register the captured roadway texture");
                cache.CapturedTextures[cacheKey] = registered;
                /* Mod.Log.InfoFormat("Road texture registered from captured surface texture unchanged: ruleId='{0}', region='{1}', destination='{2}', sourceAsset='{3}', sourceTexture='{4}', size={5}x{6}",
                    ruleId, region, destinationProperty, sourceAsset != null ? sourceAsset.name : "<material texture>",
                    sourceTexture.name, copy.width, copy.height) */;
                copy = null;
                return registered;
            }
            catch (Exception)
            {
                /* Mod.Log.Error(exception, "Could not prepare captured roadway texture " + destinationProperty) */;
                return null;
            }
            finally
            {
                RenderTexture.active = previous;
                if (target != null) RenderTexture.ReleaseTemporary(target);
                if (loadedSourceAsset) sourceAsset.Unload();
                if (copy != null) UnityEngine.Object.Destroy(copy);
            }
        }

        private void RevertAll()
        {
            int restored = 0;
            Dictionary<string, List<Entity>> originalPrefabsByName = BuildOriginalRoadPrefabNameIndex();
            using (NativeArray<Entity> roads = m_RoadInstanceQuery.ToEntityArray(Allocator.Temp))
            {
                var roadsToRestore = new Dictionary<Entity, Entity>();
                foreach (Entity road in roads)
                {
                    if (!EntityManager.Exists(road) || !EntityManager.HasComponent<PrefabRef>(road)) continue;
                    Entity replacementPrefab = EntityManager.GetComponentData<PrefabRef>(road).m_Prefab;
                    if (TryResolveOriginalRoadPrefab(replacementPrefab, originalPrefabsByName, out Entity originalPrefab))
                        roadsToRestore.Add(road, originalPrefab);
                }
                foreach (KeyValuePair<Entity, Entity> target in roadsToRestore)
                {
                    Entity road = target.Key;
                    Entity originalPrefab = target.Value;
                    if (!EntityManager.Exists(road) || !EntityManager.HasComponent<PrefabRef>(road)) continue;
                    Entity replacedPrefab = EntityManager.GetComponentData<PrefabRef>(road).m_Prefab;
                    EntityManager.SetComponentData(road, new PrefabRef(originalPrefab));
                    EnsureComponent<Updated>(road);
                    QueueRoadWearBatchRefresh(road);
                    /* Mod.Log.InfoFormat("Road PrefabRef restored by prefab name: road={0}, replacementPrefab='{1}', originalPrefab='{2}'",
                        road, m_PrefabSystem.GetPrefabName(replacedPrefab), m_PrefabSystem.GetPrefabName(originalPrefab)) */;
                    restored++;
                }
            }
            /* Mod.Log.InfoFormat("Road Revert All completed: roadsRestored={0}; source prefabs resolved by replacement prefab name", restored) */;
        }

        private Dictionary<string, List<Entity>> BuildOriginalRoadPrefabNameIndex()
        {
            var prefabsByName = new Dictionary<string, List<Entity>>(StringComparer.Ordinal);
            using (NativeArray<Entity> prefabs = m_RoadPrefabQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity prefabEntity in prefabs)
                {
                    if (!m_PrefabSystem.TryGetPrefab<NetGeometryPrefab>(prefabEntity, out NetGeometryPrefab prefab) || prefab == null)
                        continue;
                    string prefabName = m_PrefabSystem.GetPrefabName(prefabEntity);
                    if (string.IsNullOrWhiteSpace(prefabName) || TryGetOriginalRoadPrefabName(prefabName, out _))
                        continue;
                    if (!prefabsByName.TryGetValue(prefabName, out List<Entity> sameName))
                    {
                        sameName = new List<Entity>();
                        prefabsByName.Add(prefabName, sameName);
                    }
                    sameName.Add(prefabEntity);
                }
            }
            return prefabsByName;
        }

        private bool TryResolveOriginalRoadPrefab(Entity replacementPrefabEntity,
            Dictionary<string, List<Entity>> originalPrefabsByName, out Entity originalPrefabEntity)
        {
            originalPrefabEntity = Entity.Null;
            if (TryGetCachedOriginalRoadPrefab(replacementPrefabEntity, out originalPrefabEntity)) return true;

            if (!m_PrefabSystem.TryGetPrefab<NetGeometryPrefab>(replacementPrefabEntity, out NetGeometryPrefab replacementPrefab) ||
                replacementPrefab == null ||
                !TryGetOriginalRoadPrefabName(m_PrefabSystem.GetPrefabName(replacementPrefabEntity), out string originalName))
                return false;

            if (!originalPrefabsByName.TryGetValue(originalName, out List<Entity> candidates))
                return false;
            if (candidates.Count == 1)
            {
                originalPrefabEntity = candidates[0];
                return true;
            }

            int replacementSectionCount = replacementPrefab.m_Sections?.Length ?? 0;
            List<Entity> matchingCandidates = candidates.Where(candidate =>
            {
                return m_PrefabSystem.TryGetPrefab<NetGeometryPrefab>(candidate, out NetGeometryPrefab prefab) && prefab != null &&
                    (prefab.m_Sections?.Length ?? 0) == replacementSectionCount;
            }).ToList();
            if (matchingCandidates.Count == 1)
            {
                originalPrefabEntity = matchingCandidates[0];
                return true;
            }

            /* Mod.Log.WarnFormat("Road revert skipped ambiguous source prefab name: replacement='{0}', sourceName='{1}', candidates={2}, matchingSections={3}",
                m_PrefabSystem.GetPrefabName(replacementPrefabEntity), originalName, candidates.Count, matchingCandidates.Count) */;
            return false;
        }

        private bool TryGetCachedOriginalRoadPrefab(Entity replacementPrefabEntity, out Entity sourceRoadPrefabEntity)
        {
            foreach (RulePrefabCache cache in m_ReplacementCachesByRule.Values.Concat(m_RetiredReplacementCaches))
                if (cache.RoadSources.TryGetValue(replacementPrefabEntity, out sourceRoadPrefabEntity) &&
                    EntityManager.Exists(sourceRoadPrefabEntity))
                    return true;
            sourceRoadPrefabEntity = Entity.Null;
            return false;
        }

        private static bool TryGetOriginalRoadPrefabName(string replacementName, out string originalName)
        {
            originalName = null;
            if (string.IsNullOrWhiteSpace(replacementName)) return false;

            int markerIndex = replacementName.IndexOf(ReplacementRoadNameMarker, StringComparison.Ordinal);
            string marker = ReplacementRoadNameMarker;
            int legacyMarkerIndex = replacementName.IndexOf(LegacyReplacementRoadNameMarker, StringComparison.Ordinal);
            if (markerIndex < 0 || (legacyMarkerIndex >= 0 && legacyMarkerIndex < markerIndex))
            {
                markerIndex = legacyMarkerIndex;
                marker = LegacyReplacementRoadNameMarker;
            }
            if (markerIndex <= 0) return false;

            string suffix = replacementName.Substring(markerIndex + marker.Length);
            string[] suffixParts = suffix.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            bool validSuffix = marker == ReplacementRoadNameMarker
                ? suffixParts.Length == 1 && IsShortHash(suffixParts[0])
                : suffixParts.Length == 2 && int.TryParse(suffixParts[0], out _) && IsShortHash(suffixParts[1]);
            if (!validSuffix) return false;

            originalName = replacementName.Substring(0, markerIndex);
            return !string.IsNullOrWhiteSpace(originalName);
        }

        private static bool IsShortHash(string value)
        {
            if (value == null || value.Length != 16) return false;
            foreach (char character in value)
                if (!Uri.IsHexDigit(character)) return false;
            return true;
        }

        private bool IsReplacementRoadPrefab(Entity prefabEntity)
        {
            if (m_ReplacementCachesByRule.Values.Concat(m_RetiredReplacementCaches)
                .Any(cache => cache.RoadSources.ContainsKey(prefabEntity))) return true;
            if (!m_PrefabSystem.TryGetPrefab<NetGeometryPrefab>(prefabEntity, out NetGeometryPrefab prefab) || prefab == null)
                return false;
            return TryGetOriginalRoadPrefabName(m_PrefabSystem.GetPrefabName(prefabEntity), out _);
        }

        private void QueueRoadWearBatchRefresh(Entity road, RoadWearStats? wearBefore = null)
        {
            if (road != Entity.Null && !m_PendingRoadWearBatchRefreshes.ContainsKey(road))
            {
                var pending = new PendingRoadWearRefresh();
                if (wearBefore.HasValue && wearBefore.Value.LaneCount > 0)
                {
                    pending.HasBeforeSnapshot = true;
                    pending.Before = wearBefore.Value;
                }
                m_PendingRoadWearBatchRefreshes.Add(road, pending);
            }
        }

        private void RefreshPendingRoadWearBatches()
        {
            if (m_PendingRoadWearBatchRefreshes.Count == 0) return;

            var readyRoads = new HashSet<Entity>();
            RoadWearStats before = default;
            bool hasBeforeSnapshot = true;
            foreach (Entity road in m_PendingRoadWearBatchRefreshes.Keys.ToArray())
            {
                if (!EntityManager.Exists(road) || EntityManager.HasComponent<Deleted>(road))
                {
                    m_PendingRoadWearBatchRefreshes.Remove(road);
                    continue;
                }

                PendingRoadWearRefresh pending = m_PendingRoadWearBatchRefreshes[road];
                pending.FramesWaiting++;
                if (pending.FramesWaiting >= 2)
                {
                    if (pending.HasBeforeSnapshot)
                    {
                        before.LaneCount += pending.Before.LaneCount;
                        before.LanesWithWear += pending.Before.LanesWithWear;
                        before.TotalWear += pending.Before.TotalWear;
                        before.MaximumWear = math.max(before.MaximumWear, pending.Before.MaximumWear);
                    }
                    else
                    {
                        hasBeforeSnapshot = false;
                    }
                    m_PendingRoadWearBatchRefreshes.Remove(road);
                    readyRoads.Add(road);
                }
            }

            if (readyRoads.Count > 0)
            {
                RoadWearStats after = default;
                using (NativeArray<Entity> lanes = m_LaneConditionQuery.ToEntityArray(Allocator.Temp))
                {
                    foreach (Entity lane in lanes)
                    {
                        if (!readyRoads.Contains(EntityManager.GetComponentData<Owner>(lane).m_Owner)) continue;
                        float wear = EntityManager.GetComponentData<LaneCondition>(lane).m_Wear;
                        after.Add(wear);
                        EnsureComponent<BatchesUpdated>(lane);
                    }
                }

                // BatchesUpdated makes PreCullingSystem enqueue these lane
                // instances; InstancePropertiesUpdated asks BatchDataSystem to
                // reread the existing CurveDeterioration value from LaneCondition.
                // Neither component's wear value is changed here.
                m_BatchDataSystem.InstancePropertiesUpdated();
                string beforeText = hasBeforeSnapshot
                    ? string.Format(CultureInfo.InvariantCulture, "beforeLanes={0}, beforeLanesWithWear={1}, beforeTotalWear={2:F3}, beforeMaxWear={3:F3}, ",
                        before.LaneCount, before.LanesWithWear, before.TotalWear, before.MaximumWear)
                    : "beforeSnapshot=unavailable, ";
                Mod.Log.InfoFormat("Road wear batch refresh queued: roads={0}, {1}afterLanes={2}, afterLanesWithWear={3}, afterTotalWear={4:F3}, afterMaxWear={5:F3}",
                    readyRoads.Count, beforeText, after.LaneCount, after.LanesWithWear, after.TotalWear, after.MaximumWear);
            }
        }

        private void EnsureComponent<T>(Entity entity) where T : unmanaged, IComponentData
        {
            if (!EntityManager.HasComponent<T>(entity)) EntityManager.AddComponent<T>(entity);
        }

        private static Colossal.Hash128 CreateRuntimeGuid(string value)
        {
            Colossal.Hash128 guid = default;
            guid.Calculate("Replacement Solutions Runtime Asset/" + value);
            return guid;
        }

        private static string BuildReplacementPrefabName(string sourceName, int ruleId, RulePrefabCache cache,
            string prefabType, string sourceKey)
        {
            string displayName = string.IsNullOrWhiteSpace(sourceName) ? sourceKey : sourceName;
            return displayName + " - Replacement Solutions Rule " + ruleId + " " +
                BuildReplacementPrefabHash(cache, prefabType, sourceKey);
        }

        private static string BuildReplacementPrefabHash(RulePrefabCache cache, string prefabType, string sourceKey)
        {
            return ShortHash(cache.VariantKey + "|type=" + prefabType + "|source=" + sourceKey);
        }

        private static string ShortHash(string value)
        {
            using (SHA256 sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", string.Empty).Substring(0, 16);
        }

    }
}
