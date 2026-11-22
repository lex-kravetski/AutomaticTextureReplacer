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
using Unity.Jobs;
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

        private sealed class PrefabCloneSample
        {
            public string Kind;
            public string Name;
            public double Milliseconds;
            public int ComponentCount;
            public string Components;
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
            public double PiecePrefabCreationMilliseconds;
            public double RoadPrefabCreationMilliseconds;
            public double PrefabCloneMilliseconds;
            public double PrefabRegistrationMilliseconds;
            public double CloneJsonSerializeMilliseconds;
            public double CloneJsonLoadMilliseconds;
            public double CloneJsonDeserializeMilliseconds;
            public double CloneComponentCopyMilliseconds;
            public readonly Dictionary<string, double> CloneComponentMilliseconds =
                new Dictionary<string, double>(StringComparer.Ordinal);
            public double PrefabUpdateWaitMilliseconds;
            public double AssetDatabaseWaitMilliseconds;
            public double PrefabValidationMilliseconds;
            // Kept in the timing record while PNG diagnostics are temporarily disabled.
            public double DiagnosticExportMilliseconds = 0d;
            public double RoadPrefabReplacementMilliseconds;
            public int DeferredPasses;
            public int RoadInstancesScanned;
            public int SourceRoadTypes;
            public int PrefabsCreated;
            public int PiecePrefabsCreated;
            public int LodPrefabsCreated;
            public int SectionPrefabsCreated;
            public int RoadPrefabsCreated;
            public readonly List<PrefabCloneSample> CloneSamples = new List<PrefabCloneSample>();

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
            public int StableFrames;
            public int MaterialCountWhenQueued;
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
            public readonly Dictionary<string, string[]> PieceAreas = new Dictionary<string, string[]>(StringComparer.Ordinal);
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
        private readonly Dictionary<Entity, PendingRoadWearRefresh> m_RoadWearRefreshReady = new Dictionary<Entity, PendingRoadWearRefresh>();
        private readonly Dictionary<Entity, PendingRoadWearRefresh> m_RoadsAwaitingLaneWearRefresh = new Dictionary<Entity, PendingRoadWearRefresh>();
        private readonly Dictionary<Entity, string> m_WatchedLaneStates = new Dictionary<Entity, string>();
        private readonly Dictionary<int, string> m_WatchedRoadBatchMaterials = new Dictionary<int, string>();
        private bool m_RoadBuilderWarmupCompleted;
        private int m_RoadWearPipelineWatchFrames;
        private int m_RoadWearPipelineWatchPoll;
        private RoadWearStats m_WatchedLaneWearSummary;
        private int m_RoadBatchMaterialWatchFrames;
        private int m_RoadBatchMaterialWatchPoll;
        private int m_WatchedRoadBatchMaterialCount;
        private EntityQuery m_RoadPrefabQuery;
        private EntityQuery m_RoadInstanceQuery;
        private EntityQuery m_NewRoadInstanceQuery;
        private EntityQuery m_LaneConditionQuery;
        private EntityQuery m_RoadRenderLaneQuery;
        private EntityQuery m_NetCompositionPieceQuery;
        private const string ReplacementRoadNameMarker = " (replacement) ";
        private const string LegacyReplacementRoadNameMarker = " - Replacement Solutions Rule ";
        private PrefabSystem m_PrefabSystem;
        private BatchDataSystem m_BatchDataSystem;
        private ManagedBatchSystem m_ManagedBatchSystem;
        private PreCullingSystem m_PreCullingSystem;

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
            m_ManagedBatchSystem = World.GetOrCreateSystemManaged<ManagedBatchSystem>();
            m_PreCullingSystem = World.GetOrCreateSystemManaged<PreCullingSystem>();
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
            // CarLane is the renderer layer that contains the tire-mark
            // material. It is not equivalent to LaneCondition: a lane can be
            // visible while having no simulated deterioration component.
            m_RoadRenderLaneQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<Curve>(), ComponentType.ReadOnly<PrefabRef>() },
                Any = new[]
                {
                    ComponentType.ReadOnly<Game.Net.CarLane>(),
                    ComponentType.ReadOnly<Game.Net.PedestrianLane>(),
                    ComponentType.ReadOnly<Game.Net.TrackLane>(),
                },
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

            // TEMP road-wear refresh experiments are disabled.  The required
            // ordering is handled in ApplyRule: all road PrefabRefs are
            // replaced first, then all road Updated markers are added once.
            // RefreshPendingRoadWearBatches();
            // TEMP diagnostics disabled: this used to load/unload every cloned
            // material on every frame for 600 frames, although all resulting
            // log messages are intentionally suppressed.
            // MonitorRoadReplacementInputs();
            // TEMP road-wear experiment: lane/mesh-batch monitoring confirmed that
            // tire-mark recovery can occur without a change in either structure.
            // MonitorRoadWearLanePipeline();
            MonitorRoadBatchMaterials();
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

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);

            // The first copy of a Road Builder component performs one-time
            // serializer/type initialization. Do it from the game's preload
            // lifecycle, while the prefab catalog is available and before the
            // map's road instances are processed.
            if (!m_RoadBuilderWarmupCompleted)
                TryWarmRoadBuilderComponentSerialization();
        }

        private void TryWarmRoadBuilderComponentSerialization()
        {
            using (NativeArray<Entity> prefabs = m_RoadPrefabQuery.ToEntityArray(Allocator.Temp))
            {
                if (prefabs.Length == 0)
                {
                    Mod.Log.Info("Road Builder component warmup skipped: road prefabs are not initialized");
                    return;
                }

                var sourceComponents = new List<ComponentBase>();
                var componentTypes = new HashSet<Type>();
                var visited = new HashSet<NetSectionPrefab>();
                foreach (Entity prefabEntity in prefabs)
                {
                    if (!m_PrefabSystem.TryGetPrefab<NetGeometryPrefab>(prefabEntity, out NetGeometryPrefab road) ||
                        road == null) continue;
                    foreach (NetSectionInfo section in road.m_Sections ?? Array.Empty<NetSectionInfo>())
                    {
                        FindRoadBuilderComponents(section?.m_Section, visited, sourceComponents, componentTypes);
                    }
                }

                if (sourceComponents.Count == 0)
                {
                    Mod.Log.Info("Road Builder component warmup skipped: no RoadBuilder component was found");
                    m_RoadBuilderWarmupCompleted = true;
                    return;
                }

                Stopwatch warmupTimer = Stopwatch.StartNew();
                try
                {
                    foreach (ComponentBase sourceComponent in sourceComponents)
                    {
                        // This must be the same operation as in
                        // ClonePrefabWithoutUiObject. AddComponentFrom uses a
                        // different path and only warmed RoadBuilderLaneGroup,
                        // while the first Instantiate of RoadBuilderLaneInfo
                        // was still taking several seconds during Replace.
                        ComponentBase temporary = UnityEngine.Object.Instantiate(sourceComponent);
                        UnityEngine.Object.Destroy(temporary);
                    }
                    m_RoadBuilderWarmupCompleted = true;
                    warmupTimer.Stop();
                    Mod.Log.InfoFormat("Road Builder component warmup completed: component='{0}'",
                        string.Join(",", sourceComponents.Select(component => component.GetType().FullName)));
                    Mod.Log.InfoFormat("Road Builder component warmup timing: elapsedMs={0:F1}",
                        warmupTimer.Elapsed.TotalMilliseconds);
                }
                catch (Exception exception)
                {
                    Mod.Log.Warn(exception, "Road Builder component warmup failed");
                }
            }
        }

        private static void FindRoadBuilderComponents(NetSectionPrefab section,
            HashSet<NetSectionPrefab> visited, List<ComponentBase> components, HashSet<Type> componentTypes)
        {
            if (section == null || !visited.Add(section)) return;
            foreach (ComponentBase component in section.components ?? new List<ComponentBase>())
            {
                if (component == null ||
                    !component.GetType().Name.StartsWith("RoadBuilder", StringComparison.Ordinal) ||
                    !componentTypes.Add(component.GetType())) continue;
                components.Add(component);
            }

            foreach (NetSubSectionInfo subsection in section.m_SubSections ?? Array.Empty<NetSubSectionInfo>())
                FindRoadBuilderComponents(subsection?.m_Section, visited, components, componentTypes);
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
            Stopwatch piecePrefabCreationTimer = Stopwatch.StartNew();
            Dictionary<Entity, Entity> replacementPieces = BuildReplacementPieces(rule, sourceRoadsInUse, cache, timing);
            piecePrefabCreationTimer.Stop();
            timing.PiecePrefabCreationMilliseconds += piecePrefabCreationTimer.Elapsed.TotalMilliseconds;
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

            Stopwatch roadPrefabCreationTimer = Stopwatch.StartNew();
            Dictionary<Entity, Entity> replacementRoads = BuildReplacementRoadPrefabs(rule, sourceRoadsInUse, cache, replacementPieces, timing);
            roadPrefabCreationTimer.Stop();
            timing.RoadPrefabCreationMilliseconds += roadPrefabCreationTimer.Elapsed.TotalMilliseconds;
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

            int clearedCompositionCaches = ClearReplacementPrefabCompositionCaches(replacementRoads.Values);

            // TEMP: generated colour/normal/mask maps are correct, but PNG
            // readback and export are expensive on every Replace.  Keep the
            // call here as a switchable diagnostic, disabled for normal runs.
            // Stopwatch diagnosticExportTimer = Stopwatch.StartNew();
            // ExportSidewalkAtlasDiagnostics(rule.id, cache);
            // diagnosticExportTimer.Stop();
            // timing.DiagnosticExportMilliseconds += diagnosticExportTimer.Elapsed.TotalMilliseconds;

            /* Mod.Log.InfoFormat(
                "Road pipeline stage 1/4: rule data resolved; sourcePrefabs={0}, replacementRoadPrefabs={1}, replacementPieces={2}, replacementLodPrefabs={3}, clonedMaterials={4}, cachedTextures={5}; road instances will receive PrefabRef changes and the game will rebuild Composition and batches",
                sourceRoads.Count, replacementRoads.Count, replacementPieces.Count, m_ReplacementLodPrefabs.Count,
                m_ReplacementMaterials.Count, m_RoadwaySourceTextures.Count) */;

            int roadsChanged = 0;
            var roadsToUpdate = new List<Entity>();
            Stopwatch roadPrefabReplacementTimer = Stopwatch.StartNew();
            if (onlyRoads == null)
            {
                using NativeArray<Entity> roads = m_RoadInstanceQuery.ToEntityArray(Allocator.Temp);
                foreach (Entity road in roads)
                {
                    if (TryApplyToMatchingRoad(road, replacementRoadsByCurrentPrefab))
                    {
                        roadsChanged++;
                        roadsToUpdate.Add(road);
                    }
                }
            }
            else
            {
                foreach (Entity road in onlyRoads)
                {
                    if (TryApplyToMatchingRoad(road, replacementRoadsByCurrentPrefab))
                    {
                        roadsChanged++;
                        roadsToUpdate.Add(road);
                    }
                }
            }

            // Do not mark roads while the replacement pass is still walking
            // the network.  CompositionSelectSystem can then observe the
            // complete set of new PrefabRefs, including roads that meet at an
            // intersection, and rebuild all derived compositions together.
            foreach (Entity road in roadsToUpdate)
                EnsureComponent<Updated>(road);

            roadPrefabReplacementTimer.Stop();
            timing.RoadPrefabReplacementMilliseconds += roadPrefabReplacementTimer.Elapsed.TotalMilliseconds;

            Mod.Log.InfoFormat("Road replacement applied: roadsChanged={0}, updatedAfterFullRoadPass={1}, compositionCachesCleared={2}",
                roadsChanged, roadsToUpdate.Count, clearedCompositionCaches);
            CompleteReplacementTiming(rule.id, timing, roadsChanged);
            // TEMP diagnostics disabled: material/composition input watching is
            // not part of the replacement operation and adds a post-pass hot
            // path without producing visible output.
            // StartRoadReplacementInputWatch();
            // TEMP road-wear experiment; retained for the next low-level lane test.
            // StartRoadWearLanePipelineWatch();
            // TEMP batch-material watcher established that replacement creates
            // its Unity materials after the ECS composition pass.  Keep it
            // disabled so ordinary Replace runs stay readable.
            // StartRoadBatchMaterialWatch();
        }

        private static void CompleteReplacementTiming(int ruleId, ReplacementTiming timing, int roadsChanged)
        {
            if (timing == null || !timing.Total.IsRunning) return;
            timing.Total.Stop();
            double totalMilliseconds = timing.Total.Elapsed.TotalMilliseconds;
            double measuredMilliseconds = timing.RequestQueueWaitMilliseconds + timing.RuleParseMilliseconds +
                timing.SourcePrefabResolveMilliseconds + timing.RoadDiscoveryMilliseconds + timing.PrefabCreationMilliseconds +
                timing.PrefabValidationMilliseconds + timing.DiagnosticExportMilliseconds + timing.RoadPrefabReplacementMilliseconds +
                timing.PrefabCloneMilliseconds + timing.PrefabRegistrationMilliseconds;
            double otherMilliseconds = Math.Max(0d, totalMilliseconds - measuredMilliseconds);
            Mod.Log.InfoFormat(
                "Road replacement timing: ruleId={0}, origin='{1}', roadsChanged={2}, roadInstancesScanned={3}, sourceRoadTypes={4}, prefabsCreated={5}, piecePrefabs={6}, lodPrefabs={7}, sectionPrefabs={8}, roadPrefabs={9}, prefabCloneMs={10:F1}, prefabAddMs={11:F1}, queueWaitMs={12:F1}, prefabUpdateWaitMs={13:F1}, assetDatabaseWaitMs={14:F1}, ruleParseMs={15:F1}, sourcePrefabResolveMs={16:F1}, roadDiscoveryMs={17:F1}, prefabCreationMs={18:F1}, piecePrefabCreationMs={19:F1}, roadPrefabCreationMs={20:F1}, prefabValidationMs={21:F1}, diagnosticExportMs={22:F1}, roadPrefabReplacementMs={23:F1}, otherMs={24:F1}, totalElapsedMs={25:F1}, deferredPasses={26}",
                ruleId, timing.Origin, roadsChanged, timing.RoadInstancesScanned, timing.SourceRoadTypes,
                timing.PrefabsCreated, timing.PiecePrefabsCreated, timing.LodPrefabsCreated,
                timing.SectionPrefabsCreated, timing.RoadPrefabsCreated, timing.PrefabCloneMilliseconds,
                timing.PrefabRegistrationMilliseconds, timing.RequestQueueWaitMilliseconds,
                timing.PrefabUpdateWaitMilliseconds, timing.AssetDatabaseWaitMilliseconds,
                timing.RuleParseMilliseconds, timing.SourcePrefabResolveMilliseconds,
                timing.RoadDiscoveryMilliseconds, timing.PrefabCreationMilliseconds,
                timing.PiecePrefabCreationMilliseconds, timing.RoadPrefabCreationMilliseconds,
                timing.PrefabValidationMilliseconds, timing.DiagnosticExportMilliseconds,
                timing.RoadPrefabReplacementMilliseconds, otherMilliseconds, totalMilliseconds,
                timing.DeferredPasses);

            if (timing.CloneSamples.Count > 0)
            {
                string slowest = string.Join("; ", timing.CloneSamples
                    .OrderByDescending(sample => sample.Milliseconds)
                    .Take(8)
                    .Select(sample => string.Format(CultureInfo.InvariantCulture,
                        "{0}:'{1}'={2:F1}ms,components={3}[{4}]",
                        sample.Kind, sample.Name, sample.Milliseconds, sample.ComponentCount, sample.Components)));
                Mod.Log.InfoFormat("Road prefab clone profile: samples={0}, slowest=[{1}]",
                    timing.CloneSamples.Count, slowest);
                string componentTimes = string.Join(", ", timing.CloneComponentMilliseconds
                    .OrderByDescending(entry => entry.Value)
                    .Take(8)
                    .Select(entry => string.Format(CultureInfo.InvariantCulture,
                        "{0}={1:F1}ms", entry.Key, entry.Value)));
                Mod.Log.InfoFormat(
                    "Road prefab clone stages: toJsonMs={0:F1}, jsonLoadMs={1:F1}, fromJsonMs={2:F1}, componentCopyMs={3:F1}, componentTimes=[{4}]",
                    timing.CloneJsonSerializeMilliseconds, timing.CloneJsonLoadMilliseconds,
                    timing.CloneJsonDeserializeMilliseconds, timing.CloneComponentCopyMilliseconds,
                    componentTimes);
            }
        }

        private static void RecordPrefabClone(ReplacementTiming timing, string kind, PrefabBase source,
            double milliseconds)
        {
            if (timing == null || source == null) return;
            ComponentBase[] components = source.components?.Where(component => component != null).ToArray() ??
                Array.Empty<ComponentBase>();
            timing.CloneSamples.Add(new PrefabCloneSample
            {
                Kind = kind,
                Name = source.name,
                Milliseconds = milliseconds,
                ComponentCount = components.Length,
                Components = string.Join(",", components.Select(component => component.GetType().Name)
                    .Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal)),
            });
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
                cache.PieceAreas.Clear();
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

        private void StartRoadWearLanePipelineWatch()
        {
            m_WatchedLaneStates.Clear();
            m_WatchedLaneWearSummary = CaptureWornLaneRenderStates(m_WatchedLaneStates);
            m_RoadWearPipelineWatchFrames = 3600;
            m_RoadWearPipelineWatchPoll = 0;
            Mod.Log.InfoFormat("Road wear lane pipeline watch started: frames=3600, lanes={0}, lanesWithWear={1}; add and remove a connected road to capture lane/batch changes",
                m_WatchedLaneWearSummary.LaneCount, m_WatchedLaneWearSummary.LanesWithWear);
        }

        private void MonitorRoadWearLanePipeline()
        {
            if (m_RoadWearPipelineWatchFrames <= 0) return;
            m_RoadWearPipelineWatchFrames--;
            if (++m_RoadWearPipelineWatchPoll % 5 != 0) return;

            var currentStates = new Dictionary<Entity, string>();
            RoadWearStats currentSummary = CaptureWornLaneRenderStates(currentStates);
            if (currentSummary.LaneCount != m_WatchedLaneWearSummary.LaneCount ||
                currentSummary.LanesWithWear != m_WatchedLaneWearSummary.LanesWithWear)
                Mod.Log.InfoFormat("Road wear lane pipeline totals changed: framesRemaining={0}, lanes={1}->{2}, lanesWithWear={3}->{4}",
                    m_RoadWearPipelineWatchFrames,
                    m_WatchedLaneWearSummary.LaneCount, currentSummary.LaneCount,
                    m_WatchedLaneWearSummary.LanesWithWear, currentSummary.LanesWithWear);

            var nextStates = new Dictionary<Entity, string>();
            foreach (KeyValuePair<Entity, string> entry in currentStates)
            {
                if (!m_WatchedLaneStates.TryGetValue(entry.Key, out string previous))
                {
                    Mod.Log.InfoFormat("Road wear lane pipeline: lane added, framesRemaining={0}, lane={1}, {2}",
                        m_RoadWearPipelineWatchFrames, entry.Key, entry.Value);
                    nextStates.Add(entry.Key, entry.Value);
                    continue;
                }
                // A zero culling index means PreCulling currently has no entry for
                // this lane. Ignore that transient visibility/culling state and keep
                // the last valid batch mapping until the lane is indexed again.
                if (entry.Value.IndexOf("culling=no-entry", StringComparison.Ordinal) >= 0)
                {
                    nextStates.Add(entry.Key, previous);
                    continue;
                }
                if (!string.Equals(previous, entry.Value, StringComparison.Ordinal))
                    Mod.Log.InfoFormat("Road wear lane pipeline: lane state changed, framesRemaining={0}, lane={1}, before=[{2}], after=[{3}]",
                        m_RoadWearPipelineWatchFrames, entry.Key, previous, entry.Value);
                nextStates.Add(entry.Key, entry.Value);
            }
            foreach (KeyValuePair<Entity, string> entry in m_WatchedLaneStates)
                if (!nextStates.ContainsKey(entry.Key))
                    Mod.Log.InfoFormat("Road wear lane pipeline: lane removed, framesRemaining={0}, lane={1}, before=[{2}]",
                        m_RoadWearPipelineWatchFrames, entry.Key, entry.Value);

            m_WatchedLaneStates.Clear();
            foreach (KeyValuePair<Entity, string> entry in nextStates)
                m_WatchedLaneStates.Add(entry.Key, entry.Value);
            m_WatchedLaneWearSummary = currentSummary;
        }

        private RoadWearStats CaptureWornLaneRenderStates(Dictionary<Entity, string> states)
        {
            RoadWearStats summary = default;
            NativeList<PreCullingData> cullingData = m_PreCullingSystem.GetCullingData(true, out JobHandle dependencies);
            dependencies.Complete();

            using (NativeArray<Entity> lanes = m_LaneConditionQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity lane in lanes)
                {
                    LaneCondition condition = EntityManager.GetComponentData<LaneCondition>(lane);
                    summary.Add(condition.m_Wear);

                    Entity owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
                    Entity prefab = EntityManager.HasComponent<PrefabRef>(lane)
                        ? EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab
                        : Entity.Null;
                    int cullingIndex = EntityManager.HasComponent<CullingInfo>(lane)
                        ? EntityManager.GetComponentData<CullingInfo>(lane).m_CullingIndex
                        : 0;
                    bool hasCullingData = cullingIndex > 0 && cullingIndex < cullingData.Length;
                    PreCullingFlags flags = hasCullingData ? cullingData[cullingIndex].m_Flags : 0;
                    string cullingState = hasCullingData
                        ? string.Format(CultureInfo.InvariantCulture, "laneCondition={0},updated={1},batchesUpdated={2}",
                            (flags & PreCullingFlags.LaneCondition) != 0,
                            (flags & PreCullingFlags.Updated) != 0,
                            (flags & PreCullingFlags.BatchesUpdated) != 0)
                        : "no-entry";
                    string meshBatches = "no-entry";
                    if (hasCullingData && EntityManager.HasBuffer<MeshBatch>(lane))
                    {
                        DynamicBuffer<MeshBatch> batches = EntityManager.GetBuffer<MeshBatch>(lane, true);
                        var batchItems = new List<string>(batches.Length);
                        for (int i = 0; i < batches.Length; i++)
                        {
                            MeshBatch batch = batches[i];
                            batchItems.Add(string.Format(CultureInfo.InvariantCulture, "g{0}/i{1}/mg{2}/m{3}/t{4}",
                                batch.m_GroupIndex, batch.m_InstanceIndex, batch.m_MeshGroup,
                                batch.m_MeshIndex, batch.m_TileIndex));
                        }
                        meshBatches = string.Join(";", batchItems);
                    }
                    else if (hasCullingData)
                    {
                        meshBatches = "none";
                    }

                    string state = string.Format(CultureInfo.InvariantCulture,
                        "owner={0},prefab={1},wearPresent={2},ecsUpdated={3},ecsBatchesUpdated={4},culling={5},meshBatches=[{6}]",
                        owner, prefab, condition.m_Wear > 0f,
                        EntityManager.HasComponent<Updated>(lane), EntityManager.HasComponent<BatchesUpdated>(lane),
                        cullingState, meshBatches);
                    states[lane] = state;
                }
            }
            return summary;
        }

        private void StartRoadBatchMaterialWatch()
        {
            m_WatchedRoadBatchMaterials.Clear();
            m_WatchedRoadBatchMaterialCount = CaptureRoadBatchMaterials(m_WatchedRoadBatchMaterials);
            m_RoadBatchMaterialWatchFrames = 3600;
            m_RoadBatchMaterialWatchPoll = 0;
            Mod.Log.InfoFormat("Road batch-material watch started: frames=3600, matchingMaterials={0}, totalMaterials={1}; attach and remove a connected road to compare the actual renderer materials",
                m_WatchedRoadBatchMaterialCount, m_ManagedBatchSystem.materialCount);
        }

        private void MonitorRoadBatchMaterials()
        {
            if (m_RoadBatchMaterialWatchFrames <= 0) return;
            m_RoadBatchMaterialWatchFrames--;
            if (++m_RoadBatchMaterialWatchPoll % 10 != 0) return;

            var current = new Dictionary<int, string>();
            int currentCount = CaptureRoadBatchMaterials(current);
            var changes = new List<string>();
            foreach (KeyValuePair<int, string> material in current)
            {
                if (!m_WatchedRoadBatchMaterials.TryGetValue(material.Key, out string previous))
                    changes.Add("added=" + material.Value);
                else if (!string.Equals(previous, material.Value, StringComparison.Ordinal))
                    changes.Add("changed=" + material.Value);
            }
            foreach (KeyValuePair<int, string> material in m_WatchedRoadBatchMaterials)
                if (!current.ContainsKey(material.Key)) changes.Add("removed=" + material.Value);

            if (changes.Count > 0 || currentCount != m_WatchedRoadBatchMaterialCount)
                Mod.Log.InfoFormat("Road batch-material state changed: framesRemaining={0}, matchingMaterials={1}->{2}, totalMaterials={3}, changes=[{4}]",
                    m_RoadBatchMaterialWatchFrames, m_WatchedRoadBatchMaterialCount, currentCount,
                    m_ManagedBatchSystem.materialCount, string.Join("; ", changes));

            m_WatchedRoadBatchMaterials.Clear();
            foreach (KeyValuePair<int, string> material in current)
                m_WatchedRoadBatchMaterials.Add(material.Key, material.Value);
            m_WatchedRoadBatchMaterialCount = currentCount;
        }

        private int CaptureRoadBatchMaterials(Dictionary<int, string> materials)
        {
            if (m_ManagedBatchSystem == null) return 0;
            foreach (UnityEngine.Material material in m_ManagedBatchSystem.materials.Values)
            {
                if (material == null ||
                    (!material.HasProperty("colossal_CurveDeterioration") &&
                     !material.HasProperty("_WorldspaceAlbedo") &&
                     !material.HasProperty("_BaseColorMap"))) continue;

                Texture baseColor = material.HasProperty("_BaseColorMap") ? material.GetTexture("_BaseColorMap") : null;
                Texture worldspaceAlbedo = material.HasProperty("_WorldspaceAlbedo") ? material.GetTexture("_WorldspaceAlbedo") : null;
                Texture normal = material.HasProperty("_NormalMap") ? material.GetTexture("_NormalMap") : null;
                Texture worldspaceNormal = material.HasProperty("_WorldspaceNormalMap") ? material.GetTexture("_WorldspaceNormalMap") : null;
                Texture mask = material.HasProperty("_MaskMap") ? material.GetTexture("_MaskMap") : null;
                materials[material.GetInstanceID()] = string.Format(CultureInfo.InvariantCulture,
                    "id={0},name='{1}',shader='{2}',base={3},worldspaceAlbedo={4},normal={5},worldspaceNormal={6},mask={7}",
                    material.GetInstanceID(), material.name, material.shader != null ? material.shader.name : "<null>",
                    DescribeUnityTexture(baseColor), DescribeUnityTexture(worldspaceAlbedo),
                    DescribeUnityTexture(normal), DescribeUnityTexture(worldspaceNormal), DescribeUnityTexture(mask));
            }
            return materials.Count;
        }

        private static string DescribeUnityTexture(Texture texture)
        {
            return texture == null ? "<null>" : texture.name + "#" + texture.GetInstanceID();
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

        private bool TryApplyToMatchingRoad(Entity road, Dictionary<Entity, Entity> replacementRoads)
        {
            if (!EntityManager.Exists(road) || !EntityManager.HasComponent<PrefabRef>(road) ||
                !EntityManager.HasComponent<Composition>(road)) return false;

            PrefabRef currentPrefabRef = EntityManager.GetComponentData<PrefabRef>(road);
            Entity sourceRoadPrefab = currentPrefabRef.m_Prefab;
            if (!replacementRoads.TryGetValue(sourceRoadPrefab, out Entity replacementRoadPrefab))
                return false;

            if (currentPrefabRef.m_Prefab == replacementRoadPrefab) return false;

            EntityManager.SetComponentData(road, new PrefabRef(replacementRoadPrefab));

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
            RulePrefabCache cache, ReplacementTiming timing)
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
                Stopwatch cloneTimer = Stopwatch.StartNew();
                var clone = ClonePrefabWithoutUiObject(sourcePiece, BuildReplacementPrefabName(
                    sourcePiece.name, rule.id, cache, "NetPiecePrefab", cacheKey), timing);
                cloneTimer.Stop();
                timing.PrefabCloneMilliseconds += cloneTimer.Elapsed.TotalMilliseconds;
                RecordPrefabClone(timing, "piece", sourcePiece, cloneTimer.Elapsed.TotalMilliseconds);
                CopyRenderGeometry(sourcePiece, clone);
                clone.Remove<UIObject>();
                clone.surfaceAssets = clonedMaterials;
                int lodMeshesChanged = CloneLodMeshes(rule.id, cache, sourcePiece, clone, ref addedPrefab, timing);
                Stopwatch addPrefabTimer = Stopwatch.StartNew();
                bool added = m_PrefabSystem.AddPrefab(clone);
                addPrefabTimer.Stop();
                timing.PrefabRegistrationMilliseconds += addPrefabTimer.Elapsed.TotalMilliseconds;
                if (!added)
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
                timing.PiecePrefabsCreated++;
                string[] areas = cache.PieceAreas.TryGetValue(cacheKey, out string[] cachedAreas)
                    ? cachedAreas
                    : Array.Empty<string>();
                Mod.Log.InfoFormat("Road piece prefab created: source='{0}', area='{1}', sourceUV={2}, replacementUV={3}",
                    sourcePiece.name, areas.Length == 0 ? "none" : string.Join("+", areas),
                    DescribePrefabUv(sourcePiece), DescribePrefabUv(clone));
            }

            return replacements;
        }

        private int CloneLodMeshes(int ruleId, RulePrefabCache cache, RenderPrefab source, RenderPrefab clone,
            ref bool addedPrefab, ReplacementTiming timing)
        {
            if (!source.TryGet<LodProperties>(out LodProperties sourceLod) || sourceLod?.m_LodMeshes == null ||
                !clone.TryGet<LodProperties>(out LodProperties cloneLod) || cloneLod == null)
                return 0;

            int changed = 0;
            for (int index = 0; index < sourceLod.m_LodMeshes.Length; index++)
            {
                RenderPrefab sourceLodMesh = sourceLod.m_LodMeshes[index];
                if (sourceLodMesh == null) continue;

                RenderPrefab replacement = GetOrCreateReplacementLodPrefab(ruleId, cache, sourceLodMesh,
                    ref addedPrefab, timing);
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
            ref bool addedPrefab, ReplacementTiming timing)
        {
            string cacheKey = source.GetPrefabID().ToString();
            if (cache.LodPrefabs.TryGetValue(cacheKey, out RenderPrefab cached) && cached != null)
                return cached;

            SurfaceAsset[] clonedMaterials = ClonePieceMaterials(ruleId, cache, source);
            Stopwatch cloneTimer = Stopwatch.StartNew();
            var clone = ClonePrefabWithoutUiObject(source, BuildReplacementPrefabName(
                source.name, ruleId, cache, "RenderPrefab", cacheKey), timing);
            cloneTimer.Stop();
            timing.PrefabCloneMilliseconds += cloneTimer.Elapsed.TotalMilliseconds;
            RecordPrefabClone(timing, "lod", source, cloneTimer.Elapsed.TotalMilliseconds);
            CopyRenderGeometry(source, clone);
            bool changed = clonedMaterials != null;
            if (changed) clone.surfaceAssets = clonedMaterials;

            int nestedChanged = CloneLodMeshes(ruleId, cache, source, clone, ref addedPrefab, timing);
            changed |= nestedChanged != 0;
            if (!changed)
            {
                UnityEngine.Object.Destroy(clone);
                return source;
            }

            clone.Remove<UIObject>();

            Stopwatch addPrefabTimer = Stopwatch.StartNew();
            bool added = m_PrefabSystem.AddPrefab(clone);
            addPrefabTimer.Stop();
            timing.PrefabRegistrationMilliseconds += addPrefabTimer.Elapsed.TotalMilliseconds;
            if (!added)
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
            timing.LodPrefabsCreated++;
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

        private static T ClonePrefabWithoutUiObject<T>(T source, string name, ReplacementTiming timing)
            where T : PrefabBase
        {
            if (source == null) return null;

            int uiIndex = -1;
            UIObject uiObject = null;
            for (int index = 0; index < (source.components?.Count ?? 0); index++)
            {
                if (!(source.components[index] is UIObject candidate)) continue;
                uiIndex = index;
                uiObject = candidate;
                source.components.RemoveAt(index);
                break;
            }

            try
            {
                T clone = (T)ScriptableObject.CreateInstance(source.GetType());

                Stopwatch jsonSerializeTimer = Stopwatch.StartNew();
                string serialized = UnityEngine.JsonUtility.ToJson(source);
                jsonSerializeTimer.Stop();
                timing.CloneJsonSerializeMilliseconds += jsonSerializeTimer.Elapsed.TotalMilliseconds;

                Stopwatch jsonLoadTimer = Stopwatch.StartNew();
                Colossal.Json.ProxyObject proxyObject = Colossal.Json.JSON.Load(serialized) as Colossal.Json.ProxyObject;
                if (proxyObject != null)
                {
                    proxyObject.Remove("components");
                    proxyObject.Remove("m_NameOverride");
                }
                jsonLoadTimer.Stop();
                timing.CloneJsonLoadMilliseconds += jsonLoadTimer.Elapsed.TotalMilliseconds;

                Stopwatch jsonDeserializeTimer = Stopwatch.StartNew();
                UnityEngine.JsonUtility.FromJsonOverwrite(proxyObject.ToJSON(), clone);
                clone.name = name;
                jsonDeserializeTimer.Stop();
                timing.CloneJsonDeserializeMilliseconds += jsonDeserializeTimer.Elapsed.TotalMilliseconds;

                foreach (ComponentBase component in source.components ?? new List<ComponentBase>())
                {
                    Stopwatch componentTimer = Stopwatch.StartNew();
                    // AddComponentFrom serializes external Road Builder
                    // components through JsonUtility.  The first
                    // RoadBuilderLaneInfo copy pays a multi-second serializer
                    // initialization cost even though the component is only a
                    // small ScriptableObject.  Unity can clone the component
                    // itself while preserving its serialized fields.
                    ComponentBase componentClone = UnityEngine.Object.Instantiate(component);
                    componentClone.name = component.name;
                    componentClone.prefab = clone;
                    clone.components.Add(componentClone);
                    componentTimer.Stop();
                    double componentMilliseconds = componentTimer.Elapsed.TotalMilliseconds;
                    timing.CloneComponentCopyMilliseconds += componentMilliseconds;
                    string componentName = component.GetType().Name;
                    timing.CloneComponentMilliseconds.TryGetValue(componentName, out double previous);
                    timing.CloneComponentMilliseconds[componentName] = previous + componentMilliseconds;
                }
                return clone;
            }
            finally
            {
                if (uiIndex >= 0 && uiObject != null)
                    source.components.Insert(uiIndex, uiObject);
            }
        }

        private Dictionary<Entity, Entity> BuildReplacementRoadPrefabs(RoadTextureRule rule,
            HashSet<Entity> sourceRoads, RulePrefabCache cache, Dictionary<Entity, Entity> replacementPieces,
            ReplacementTiming timing)
        {
            var result = new Dictionary<Entity, Entity>();
            bool addedPrefab = false;
            foreach (Entity sourceRoadEntity in sourceRoads)
            {
                if (!m_PrefabSystem.TryGetPrefab<NetGeometryPrefab>(sourceRoadEntity, out NetGeometryPrefab sourceRoad) ||
                    sourceRoad == null) continue;

                NetGeometryPrefab replacementRoad = GetOrCreateReplacementRoadPrefab(
                    rule.id, cache, sourceRoad, replacementPieces, ref addedPrefab, timing);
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
            NetGeometryPrefab source, Dictionary<Entity, Entity> replacementPieces, ref bool addedPrefab,
            ReplacementTiming timing)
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
                    ruleId, cache, sourceInfo.m_Section, replacementPieces, ref addedPrefab, timing);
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
            Stopwatch cloneTimer = Stopwatch.StartNew();
            var clone = ClonePrefabWithoutUiObject(source,
                sourceName + ReplacementRoadNameMarker + BuildReplacementPrefabHash(cache, "RoadPrefab", cacheKey), timing);
            cloneTimer.Stop();
            timing.PrefabCloneMilliseconds += cloneTimer.Elapsed.TotalMilliseconds;
            RecordPrefabClone(timing, "road", source, cloneTimer.Elapsed.TotalMilliseconds);
            clone.m_Sections = replacementSections;
            clone.Remove<UIObject>();
            Stopwatch addPrefabTimer = Stopwatch.StartNew();
            bool added = m_PrefabSystem.AddPrefab(clone);
            addPrefabTimer.Stop();
            timing.PrefabRegistrationMilliseconds += addPrefabTimer.Elapsed.TotalMilliseconds;
            if (!added)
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
            timing.RoadPrefabsCreated++;
            /* Mod.Log.InfoFormat("Road replacement prefab created: ruleId='{0}', source='{1}', sourceId='{2}', clone='{3}', cloneId='{4}', sections={5}",
                ruleId, source.name, source.GetPrefabID(), clone.name, clone.GetPrefabID(), replacementSections.Length) */;
            return clone;
        }

        private NetSectionPrefab GetOrCreateReplacementSection(int ruleId, RulePrefabCache cache,
            NetSectionPrefab source, Dictionary<Entity, Entity> replacementPieces, ref bool addedPrefab,
            ReplacementTiming timing)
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
                    ruleId, cache, sourceInfo.m_Section, replacementPieces, ref addedPrefab, timing);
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
            Stopwatch cloneTimer = Stopwatch.StartNew();
            var clone = ClonePrefabWithoutUiObject(source, cloneName, timing);
            cloneTimer.Stop();
            timing.PrefabCloneMilliseconds += cloneTimer.Elapsed.TotalMilliseconds;
            RecordPrefabClone(timing, "section", source, cloneTimer.Elapsed.TotalMilliseconds);
            clone.m_Pieces = replacementPiecesInfo;
            clone.m_SubSections = replacementSubSections;
            clone.Remove<UIObject>();
            Stopwatch addPrefabTimer = Stopwatch.StartNew();
            bool added = m_PrefabSystem.AddPrefab(clone);
            addPrefabTimer.Stop();
            timing.PrefabRegistrationMilliseconds += addPrefabTimer.Elapsed.TotalMilliseconds;
            if (!added)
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
            timing.SectionPrefabsCreated++;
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
            var areas = new HashSet<string>(StringComparer.Ordinal);
            bool changed = false;
            for (int index = 0; index < sourceMaterials.Length; index++)
            {
                SurfaceAsset source = sourceMaterials[index];
                if (source == null) continue;
                List<string> regionIds = GetRoadTextureRegions(sourcePiece, index, source, hasUvRegions, uvRegions);
                if (regionIds.Count == 0) continue;
                foreach (string regionId in regionIds) areas.Add(regionId);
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
            cache.PieceAreas[sourcePiece.GetPrefabID().ToString()] = areas
                .OrderBy(area => area, StringComparer.Ordinal)
                .ToArray();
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

                RenderTexture previous = RenderTexture.active;
                RenderTexture targetAtlas = null;
                Material blitMaterial = null;
                try
                {
                    targetAtlas = RenderTexture.GetTemporary(originalAtlas.width, originalAtlas.height, 0,
                        RenderTextureFormat.ARGB32,
                        layer.IsSrgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                    targetAtlas.filterMode = originalAtlas.filterMode;
                    targetAtlas.wrapModeU = originalAtlas.wrapModeU;
                    targetAtlas.wrapModeV = originalAtlas.wrapModeV;

                    // Keep the original atlas on the GPU.  The old path used
                    // ReadPixels here and then rewrote every pixel on the CPU.
                    Graphics.Blit(originalAtlas, targetAtlas);
                    blitMaterial = CreateRoadAtlasBlitMaterial();
                    if (blitMaterial == null) return null;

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

                            DrawRoadAtlasReplacement(targetAtlas, blitMaterial, target, replacement.Region,
                                layer.IsSrgb);
                        }
                        finally
                        {
                            if (loadedTargetAsset) replacement.Asset.Unload();
                        }
                    }

                    // One GPU->CPU readback for the completed atlas, instead
                    // of one readback for the original and every replacement.
                    RenderTexture.active = targetAtlas;
                    result = new Texture2D(originalAtlas.width, originalAtlas.height, TextureFormat.RGBA32,
                        originalAtlas.mipmapCount > 1, !layer.IsSrgb)
                    {
                        name = "RoadSidewalkAtlas_Rule_" + ruleId + "_" + property,
                        wrapModeU = originalAtlas.wrapModeU,
                        wrapModeV = originalAtlas.wrapModeV,
                        filterMode = originalAtlas.filterMode,
                        anisoLevel = originalAtlas.anisoLevel,
                    };
                    result.ReadPixels(new Rect(0, 0, originalAtlas.width, originalAtlas.height), 0, 0, false);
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
                finally
                {
                    RenderTexture.active = previous;
                    if (blitMaterial != null) UnityEngine.Object.Destroy(blitMaterial);
                    if (targetAtlas != null) RenderTexture.ReleaseTemporary(targetAtlas);
                }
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

        private static Material CreateRoadAtlasBlitMaterial()
        {
            Shader shader = Shader.Find("Hidden/BlitCopy") ?? Shader.Find("Unlit/Texture");
            if (shader == null) return null;
            return new Material(shader)
            {
                hideFlags = HideFlags.HideAndDontSave,
            };
        }

        private static void DrawRoadAtlasReplacement(RenderTexture atlas, Material material, Texture source,
            RoadAtlasRegion region, bool isSrgb)
        {
            int atlasWidth = atlas.width;
            int atlasHeight = atlas.height;
            int regionHeight = region.GetHeight(atlasHeight);
            int left = Mathf.Clamp(region.X, 0, atlasWidth - 1);
            int right = Mathf.Clamp(region.X + region.Width, left + 1, atlasWidth);
            int bottom = Mathf.Clamp(atlasHeight - region.Y - regionHeight, 0, atlasHeight - 1);
            int top = Mathf.Clamp(atlasHeight - region.Y, bottom + 1, atlasHeight);
            int regionWidth = right - left;
            int cropWidth = region.ScaleMode == RoadAtlasScaleMode.FitRegionWidth
                ? source.width
                : Mathf.Min(region.Width, source.width);
            int cropHeight = region.UsesFullTextureHeight
                ? source.height
                : Mathf.Min(region.Height, source.height);
            cropWidth = Mathf.Max(1, cropWidth);
            cropHeight = Mathf.Max(1, cropHeight);
            int sourceBottom = source.height - cropHeight;
            float tileHeight = Mathf.Max(1f, (float)regionWidth * cropHeight / cropWidth);
            int stripWidth = Mathf.Min(4, cropWidth);
            int stripHeight = Mathf.Min(4, cropHeight);

            RenderTexture previous = RenderTexture.active;
            bool previousSrgbWrite = GL.sRGBWrite;
            try
            {
                Graphics.SetRenderTarget(atlas);
                RenderTexture.active = atlas;
                GL.sRGBWrite = isSrgb;
                GL.PushMatrix();
                GL.LoadPixelMatrix(0f, atlasWidth, 0f, atlasHeight);
                material.SetTexture("_MainTex", source);
                if (!material.SetPass(0))
                {
                    GL.PopMatrix();
                    return;
                }

                for (float y = bottom; y < top; y += tileHeight)
                {
                    float height = Mathf.Min(tileHeight, top - y);
                    float v0 = sourceBottom / (float)source.height;
                    float v1 = v0 + height / tileHeight * cropHeight / source.height;
                    float u0 = 0f;
                    float u1 = cropWidth / (float)source.width;

                    DrawRoadAtlasQuad(left, y, regionWidth, height, u0, v0, u1, v1);

                    // GPU edge bleed: stretch the four-pixel source strip,
                    // instead of sampling and interpolating every atlas pixel.
                    if (region.BleedLeft > 0)
                        DrawRoadAtlasQuad(left - region.BleedLeft, y, region.BleedLeft, height,
                            u0, v0, stripWidth / (float)source.width, v1);
                    if (region.BleedRight > 0)
                        DrawRoadAtlasQuad(right, y, region.BleedRight, height,
                            u1, v0, (cropWidth - stripWidth) / (float)source.width, v1);
                }

                if (region.BleedBottom > 0)
                {
                    float v0 = (sourceBottom + stripHeight) / (float)source.height;
                    float v1 = sourceBottom / (float)source.height;
                    DrawRoadAtlasQuad(left, bottom - region.BleedBottom, regionWidth, region.BleedBottom,
                        0f, v0, cropWidth / (float)source.width, v1);
                }
                if (region.BleedTop > 0)
                {
                    float v0 = (sourceBottom + cropHeight) / (float)source.height;
                    float v1 = (sourceBottom + cropHeight - stripHeight) / (float)source.height;
                    DrawRoadAtlasQuad(left, top, regionWidth, region.BleedTop,
                        0f, v0, cropWidth / (float)source.width, v1);
                }
                GL.PopMatrix();
            }
            finally
            {
                GL.sRGBWrite = previousSrgbWrite;
                RenderTexture.active = previous;
            }
        }

        private static void DrawRoadAtlasQuad(float x, float y, float width, float height,
            float u0, float v0, float u1, float v1)
        {
            GL.Begin(GL.QUADS);
            GL.TexCoord2(u0, v0);
            GL.Vertex3(x, y, 0f);
            GL.TexCoord2(u1, v0);
            GL.Vertex3(x + width, y, 0f);
            GL.TexCoord2(u1, v1);
            GL.Vertex3(x + width, y + height, 0f);
            GL.TexCoord2(u0, v1);
            GL.Vertex3(x, y + height, 0f);
            GL.End();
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
                    EntityManager.SetComponentData(road, new PrefabRef(originalPrefab));
                    restored++;
                }

                // Revert uses the same atomic network pass as replacement:
                // restore every PrefabRef first, then notify the game once so
                // connected segments are recomposed from one consistent set.
                foreach (Entity road in roadsToRestore.Keys)
                    if (EntityManager.Exists(road) && EntityManager.HasComponent<PrefabRef>(road))
                        EnsureComponent<Updated>(road);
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

        private int ClearReplacementPrefabCompositionCaches(IEnumerable<Entity> replacementRoadPrefabs)
        {
            int clearedEntries = 0;
            var visited = new HashSet<Entity>();
            foreach (Entity prefab in replacementRoadPrefabs)
            {
                if (prefab == Entity.Null || !visited.Add(prefab) ||
                    !EntityManager.Exists(prefab) || !EntityManager.HasBuffer<NetGeometryComposition>(prefab))
                    continue;

                DynamicBuffer<NetGeometryComposition> compositions = EntityManager.GetBuffer<NetGeometryComposition>(prefab);
                clearedEntries += compositions.Length;
                compositions.Clear();
            }
            return clearedEntries;
        }

        private void QueueRoadWearBatchRefresh(Entity road, RoadWearStats? wearBefore = null)
        {
            if (road != Entity.Null && !m_PendingRoadWearBatchRefreshes.ContainsKey(road))
            {
                var pending = new PendingRoadWearRefresh
                {
                    // ManagedBatchSystem creates the material groups after the
                    // composition pass.  Remembering this count lets the final
                    // refresh wait for that pass instead of updating the old
                    // lane instances which are about to be discarded.
                    MaterialCountWhenQueued = m_ManagedBatchSystem != null ? m_ManagedBatchSystem.materialCount : 0,
                };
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

            using NativeArray<Entity> lanes = m_RoadRenderLaneQuery.ToEntityArray(Allocator.Temp);
            var lanesByRoad = new Dictionary<Entity, List<Entity>>();
            foreach (Entity lane in lanes)
            {
                Entity owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
                if (!m_PendingRoadWearBatchRefreshes.ContainsKey(owner)) continue;
                if (!lanesByRoad.TryGetValue(owner, out List<Entity> roadLanes))
                {
                    roadLanes = new List<Entity>();
                    lanesByRoad.Add(owner, roadLanes);
                }
                roadLanes.Add(lane);
            }

            foreach (Entity road in m_PendingRoadWearBatchRefreshes.Keys.ToArray())
            {
                if (!EntityManager.Exists(road) || EntityManager.HasComponent<Deleted>(road))
                {
                    m_PendingRoadWearBatchRefreshes.Remove(road);
                    continue;
                }

                PendingRoadWearRefresh pending = m_PendingRoadWearBatchRefreshes[road];
                pending.FramesWaiting++;
                bool networkUpdateInProgress = EntityManager.HasComponent<Updated>(road);
                bool hasFinalLaneBatches = false;
                if (lanesByRoad.TryGetValue(road, out List<Entity> roadLanes))
                {
                    foreach (Entity lane in roadLanes)
                    {
                        hasFinalLaneBatches |= EntityManager.HasBuffer<MeshBatch>(lane) &&
                            EntityManager.GetBuffer<MeshBatch>(lane, true).Length > 0;
                        if (EntityManager.HasComponent<Updated>(lane) || EntityManager.HasComponent<BatchesUpdated>(lane))
                        {
                            networkUpdateInProgress = true;
                        }
                    }
                }

                // A prefab replacement first tears down the old lane batches,
                // then creates the new managed batches asynchronously.  The
                // earlier experiment refreshed LaneCondition as soon as the
                // ECS markers disappeared, i.e. before this second step, and
                // therefore never touched the final CarLane overlay instances.
                // The material count can rise before the game finishes adding
                // lane instances (the prior code observed this after 5 frames).
                // Always wait through the full renderer hand-off, including
                // the cached-material case.
                bool rendererSettled = pending.FramesWaiting >= 90;
                pending.StableFrames = !networkUpdateInProgress && hasFinalLaneBatches && rendererSettled
                    ? pending.StableFrames + 1 : 0;
                if (pending.StableFrames < 5) continue;

                m_PendingRoadWearBatchRefreshes.Remove(road);
                int refreshedLanes = 0;
                int invalidatedBatches = 0;
                if (lanesByRoad.TryGetValue(road, out List<Entity> finalLanes))
                {
                    foreach (Entity lane in finalLanes)
                    {
                        // BatchInstanceSystem normally preserves an existing
                        // MeshBatch when mesh-group/index/tile still match.
                        // That is exactly what made the earlier Updated-only
                        // refresh a no-op.  A real topology change makes these
                        // identities differ, so it removes the old CarLane
                        // instance and adds a fresh one.  Invalidate only this
                        // transient identity: the game still owns both the
                        // removal and recreation in its normal batch pass.
                        invalidatedBatches += InvalidateLaneBatchIdentity(lane);

                        // This is deliberately a lane-instance refresh, not a
                        // LaneCondition edit. RoadVisualTweaks identifies the
                        // tire-mark layer as CarLane material/batches; keeping
                        // the current condition intact is essential.
                        EnsureComponent<Updated>(lane);
                        EnsureComponent<BatchesUpdated>(lane);
                        refreshedLanes++;
                    }
                }
                m_BatchDataSystem.InstancePropertiesUpdated();
                /* Mod.Log.InfoFormat("Road lane-overlay batches recreated after replacement: road={0}, lanes={1}, batches={2}, waitedFrames={3}, materials={4}->{5}",
                    road, refreshedLanes, invalidatedBatches, pending.FramesWaiting, pending.MaterialCountWhenQueued,
                    m_ManagedBatchSystem != null ? m_ManagedBatchSystem.materialCount : 0); */
            }
        }

        private int InvalidateLaneBatchIdentity(Entity lane)
        {
            if (!EntityManager.HasBuffer<MeshBatch>(lane)) return 0;
            DynamicBuffer<MeshBatch> batches = EntityManager.GetBuffer<MeshBatch>(lane);
            for (int index = 0; index < batches.Length; index++)
            {
                MeshBatch batch = batches[index];
                // A mesh index is stored as a byte.  The sentinel is not read
                // as a prefab index: BatchInstanceSystem copies it as the old
                // identity, clears the buffer, removes its valid old instance,
                // then writes the freshly computed real index.
                batch.m_MeshIndex = byte.MaxValue;
                batches[index] = batch;
            }
            return batches.Length;
        }

        public void RebuildReadyRoadWearCompositions()
        {
            if (m_RoadWearRefreshReady.Count == 0) return;

            var readyRoads = new HashSet<Entity>();
            foreach (KeyValuePair<Entity, PendingRoadWearRefresh> entry in m_RoadWearRefreshReady)
            {
                if (!EntityManager.Exists(entry.Key) || EntityManager.HasComponent<Deleted>(entry.Key)) continue;
                readyRoads.Add(entry.Key);
                // RoadReplacementSystem runs in PrefabUpdate, after these game
                // systems. Reassert Updated here so CompositionSelectSystem and
                // LaneSystem consume it on their next pass instead of cleanup
                // removing the late marker first.
                EnsureComponent<Updated>(entry.Key);
                m_RoadsAwaitingLaneWearRefresh[entry.Key] = entry.Value;
            }
            m_RoadWearRefreshReady.Clear();
            if (readyRoads.Count == 0) return;

            Mod.Log.InfoFormat("Road wear network rebuild requested before CompositionSelectSystem: roads={0}", readyRoads.Count);
        }

        public void RefreshLaneWearAfterNativeRebuild()
        {
            if (m_RoadsAwaitingLaneWearRefresh.Count == 0) return;

            var readyRoads = new HashSet<Entity>();
            RoadWearStats before = default;
            bool hasBeforeSnapshot = true;
            foreach (KeyValuePair<Entity, PendingRoadWearRefresh> entry in m_RoadsAwaitingLaneWearRefresh)
            {
                if (!EntityManager.Exists(entry.Key) || EntityManager.HasComponent<Deleted>(entry.Key)) continue;
                readyRoads.Add(entry.Key);
                if (!entry.Value.HasBeforeSnapshot)
                {
                    hasBeforeSnapshot = false;
                    continue;
                }
                before.LaneCount += entry.Value.Before.LaneCount;
                before.LanesWithWear += entry.Value.Before.LanesWithWear;
                before.TotalWear += entry.Value.Before.TotalWear;
                before.MaximumWear = math.max(before.MaximumWear, entry.Value.Before.MaximumWear);
            }
            m_RoadsAwaitingLaneWearRefresh.Clear();
            if (readyRoads.Count == 0) return;

            RoadWearStats after = default;
            using (NativeArray<Entity> lanes = m_LaneConditionQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity lane in lanes)
                {
                    if (!readyRoads.Contains(EntityManager.GetComponentData<Owner>(lane).m_Owner)) continue;
                    float wear = EntityManager.GetComponentData<LaneCondition>(lane).m_Wear;
                    after.Add(wear);
                    // LaneSystem has rebuilt this lane from the new road
                    // composition. Reassert its update event after the barrier
                    // so PreCulling and BatchDataSystem process the final lane.
                    EnsureComponent<Updated>(lane);
                }
            }

            // Request the property upload after LaneSystem's command buffer has
            // played back; BatchDataSystem runs after PreCulling in this frame.
            m_BatchDataSystem.InstancePropertiesUpdated();
            string beforeText = hasBeforeSnapshot
                ? string.Format(CultureInfo.InvariantCulture, "beforeLanes={0}, beforeLanesWithWear={1}, beforeTotalWear={2:F3}, beforeMaxWear={3:F3}, ",
                    before.LaneCount, before.LanesWithWear, before.TotalWear, before.MaximumWear)
                : "beforeSnapshot=unavailable, ";
            Mod.Log.InfoFormat("Road wear lane properties refreshed after LaneSystem barrier: roads={0}, {1}lanes={2}, lanesWithWear={3}, totalWear={4:F3}, maxWear={5:F3}",
                readyRoads.Count, beforeText, after.LaneCount, after.LanesWithWear, after.TotalWear, after.MaximumWear);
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

    public sealed partial class RoadWearRefreshSystem : GameSystemBase
    {
        private RoadReplacementSystem m_RoadReplacementSystem;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_RoadReplacementSystem = World.GetOrCreateSystemManaged<RoadReplacementSystem>();
        }

        protected override void OnUpdate()
        {
            m_RoadReplacementSystem.RebuildReadyRoadWearCompositions();
        }
    }

    public sealed partial class RoadWearFinalizeSystem : GameSystemBase
    {
        private RoadReplacementSystem m_RoadReplacementSystem;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_RoadReplacementSystem = World.GetOrCreateSystemManaged<RoadReplacementSystem>();
        }

        protected override void OnUpdate()
        {
            m_RoadReplacementSystem.RefreshLaneWearAfterNativeRebuild();
        }
    }
}
