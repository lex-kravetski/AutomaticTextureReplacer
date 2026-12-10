using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Globalization;
using System.Reflection;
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
            public bool RevertRule;
            public bool RemoveRule;
            public string RuleId;
            public string RulesJson;
            public ReplacementTiming Timing;
            public string Origin;
            public long QueuedAtTimestamp;
            public bool DiagnosticContinue;
            public bool DiagnosticApplyStart;
        }

        private sealed class ReplacementTiming
        {
            public readonly Stopwatch Total = Stopwatch.StartNew();
            public readonly string Origin;
            public bool IsRailway;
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
            public double PrefabUpdateWaitMilliseconds;
            public double AssetDatabaseWaitMilliseconds;
            public double PrefabValidationMilliseconds;
            public double RoadPrefabReplacementMilliseconds;
            public int DeferredPasses;
            public int RoadInstancesScanned;
            public int SourceRoadTypes;
            public int PrefabsCreated;
            public int PiecePrefabsCreated;
            public int LodPrefabsCreated;
            public int SectionPrefabsCreated;
            public int RoadPrefabsCreated;

            public ReplacementTiming(string origin)
            {
                Origin = origin ?? "unknown";
            }
        }

        private sealed class RulePrefabCache
        {
            public int RuleId;
            public bool IsRailway;
            public bool IsRoadEuRule;
            public string VariantKey;
            public ILocalAssetDatabase RuntimeAssetDatabase;
            public Task RuntimeAssetDatabaseRegistration;
            public bool RuntimeAssetDatabaseReady;
            public bool RuntimeAssetDatabaseFailed;
            public readonly Dictionary<string, Entity> Pieces = new Dictionary<string, Entity>(StringComparer.Ordinal);
            public readonly Dictionary<string, RenderPrefab> LodPrefabs = new Dictionary<string, RenderPrefab>(StringComparer.Ordinal);
            public readonly Dictionary<string, NetLaneGeometryPrefab> CrosswalkLanes = new Dictionary<string, NetLaneGeometryPrefab>(StringComparer.Ordinal);
            public readonly Dictionary<Entity, Entity> TransitionLanePrefabs = new Dictionary<Entity, Entity>();
            public readonly HashSet<Entity> TiledTransitionLaneSources = new HashSet<Entity>();
            public readonly Dictionary<string, NetSectionPrefab> Sections = new Dictionary<string, NetSectionPrefab>(StringComparer.Ordinal);
            public readonly Dictionary<string, NetGeometryPrefab> Roads = new Dictionary<string, NetGeometryPrefab>(StringComparer.Ordinal);
            public readonly Dictionary<string, Entity> RoadEntities = new Dictionary<string, Entity>(StringComparer.Ordinal);
            public readonly HashSet<string> PreparedSourceRoads = new HashSet<string>(StringComparer.Ordinal);
            public readonly Dictionary<Entity, Entity> RoadSources = new Dictionary<Entity, Entity>();
            public readonly Dictionary<string, SurfaceAsset> Materials = new Dictionary<string, SurfaceAsset>(StringComparer.Ordinal);
            public readonly Dictionary<string, NetSurfacePrefab> SurfacePrefabs = new Dictionary<string, NetSurfacePrefab>(StringComparer.Ordinal);
            public readonly Dictionary<string, TextureAsset> CapturedTextures = new Dictionary<string, TextureAsset>(StringComparer.Ordinal);
            public readonly Dictionary<string, string[]> PieceAreas = new Dictionary<string, string[]>(StringComparer.Ordinal);
            public readonly List<PrefabBase> RegisteredPrefabs = new List<PrefabBase>();
            public readonly Dictionary<PrefabBase, Entity> PrefabEntities = new Dictionary<PrefabBase, Entity>();
            public readonly HashSet<Entity> PendingCompositionCacheRoads = new HashSet<Entity>();
            public bool PrefabsBuilt;
            public bool PrefabsPrepared;
            public bool CleanupStarted;
            public int CleanupPrefabCount;
            public readonly List<Entity> CleanupPrefabEntities = new List<Entity>();
            public Task RuntimeAssetDatabaseUnregistration;
        }

        private enum RoadTextureCopyKind
        {
            Worldspace,
            RoadEuAtlas,
            TiledRoadAtlas,
            TiledTransitionAtlas,
            ConcreteSidewalkAtlas,
        }

        private readonly struct RoadTextureCopy
        {
            public readonly RoadTextureCopyKind Kind;
            public readonly string RegionId;
            public readonly string Property;
            public readonly string ExpectedPrefix;
            public readonly bool IsSrgb;

            public RoadTextureCopy(RoadTextureCopyKind kind, string regionId, string property,
                string expectedPrefix, bool isSrgb)
            {
                Kind = kind;
                RegionId = regionId;
                Property = property;
                ExpectedPrefix = expectedPrefix;
                IsSrgb = isSrgb;
            }
        }

        private sealed class RoadPrefabCategoryCache
        {
            public bool RoadEuChecked;
            public bool RoadEu;
            public bool RailwayChecked;
            public bool Railway;
            public bool TramTrackChecked;
            public bool TramTrack;
            public bool BicyclePathChecked;
            public bool BicyclePath;
            public bool PedestrianPathChecked;
            public bool PedestrianPath;
            public bool PedestrianStreetChecked;
            public bool PedestrianStreet;
        }

        private readonly struct RoadAtlasTileLayout
        {
            public readonly float TileWidth;
            public readonly float TileHeight;
            public readonly float SourceU1;
            public readonly float FinalColumnSourceU1;
            public readonly int TilesX;
            public readonly int TilesY;

            public RoadAtlasTileLayout(float tileWidth, float tileHeight, float sourceU1,
                float finalColumnSourceU1, int tilesX, int tilesY)
            {
                TileWidth = tileWidth;
                TileHeight = tileHeight;
                SourceU1 = sourceU1;
                FinalColumnSourceU1 = finalColumnSourceU1;
                TilesX = tilesX;
                TilesY = tilesY;
            }
        }

        private enum RoadTextureScaleType
        {
            RoadEuAtlas,
            RoadWorldspace,
            RoadwayGrassWorldspace,
            RoadEuSidewalkWorldspace,
            GravelWorldspace,
            RailroadWorldspace,
            TramTrackWorldspace,
            BicyclePathWorldspace,
            PedestrianPathWorldspace,
            PedestrianTiledWorldspace,
            TiledMedian,
            PedestrianSidewalk,
            PedestrianTiledAtlas,
            TransitionTilesAtlas,
        }

        private const float RoadTextureCalibrationWidth = 1024f;
        private const float RoadTextureCalibrationUvScale = 0.5f;
        private const float RoadWorldspaceScaleAdjustment = 4f / 5f;
        private const float RoadAtlasScaleAdjustment = 5f / 4f;
        private const float PedestrianStreetScaleAdjustment = 4f / 5f;
        private const float RailroadScaleAdjustment = 1f / 2f;
        private const float TramTrackScaleAdjustment = 1f / 2f;
        private const float BicyclePathScaleAdjustment = 1f / 2f;
        private const float PedestrianPathScaleAdjustment = 1f / 2f;
        private const float GravelScaleAdjustment = 1f / 2f;
        private const float RoadRutScaleAdjustment = 5f / 3f;
        private const int RoadTextureBakeVersion = 34;

        private sealed class DiagnosticBuildState
        {
            public RoadTextureRule Rule;
            public HashSet<Entity> OnlyRoads;
            public ReplacementTiming Timing;
            public HashSet<Entity> SourceRoadsInUse;
            public Dictionary<Entity, Entity> SourceRoadByCurrentPrefab;
            public RulePrefabCache Cache;
            public Dictionary<Entity, Entity> ReplacementPieces;
        }

        private static readonly object s_RequestLock = new object();
        private static readonly Queue<Request> s_Requests = new Queue<Request>();
        private static readonly HashSet<string> s_LoggedTiledTextureLayouts = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> s_LoggedRoadAtlasUvLayouts = new HashSet<string>(StringComparer.Ordinal);
        private static bool s_DiagnosticActive;
        private static bool s_DiagnosticDispatchAllowed;
        private static bool s_DiagnosticDefinitionDispatchAllowed;
        private static bool s_DiagnosticApplyAllowed;
        private static bool s_DiagnosticCompleted;
        private static bool s_DiagnosticPrepared;
        private static bool s_DiagnosticApplyStarted;
        private static string s_DiagnosticRuleId;
        private static string s_DiagnosticPhase = "Replace";

        private readonly Dictionary<int, RulePrefabCache> m_ReplacementCachesByRule = new Dictionary<int, RulePrefabCache>();
        private readonly List<RulePrefabCache> m_RetiredReplacementCaches = new List<RulePrefabCache>();
        private readonly Dictionary<Entity, RoadPrefabCategoryCache> m_RoadPrefabCategoryCache = new Dictionary<Entity, RoadPrefabCategoryCache>();
        private bool m_RuntimePrefabsNeedStabilizationPass;
        private bool m_RuntimePrefabsPendingUpdate;
        private bool m_NetworkApplyRequested;
        private readonly HashSet<Entity> m_PendingDefinitionUpdates = new HashSet<Entity>();
        private readonly Dictionary<Entity, Entity> m_DiagnosticRoadReplacements = new Dictionary<Entity, Entity>();
        private bool m_DiagnosticDefinitionsQueued;
        private DiagnosticBuildState m_DiagnosticBuildState;
        private RoadTextureRule m_DiagnosticPreparedRule;
        private Dictionary<Entity, Entity> m_DiagnosticPreparedRoads;
        private Dictionary<Entity, Entity> m_DiagnosticPreparedSourceRoadByCurrentPrefab;
        private bool m_RoadBuilderWarmupCompleted;
        private EntityQuery m_RoadPrefabQuery;
        private EntityQuery m_RoadInstanceQuery;
        private EntityQuery m_NewRoadInstanceQuery;
        private EntityQuery m_NetCompositionPieceQuery;
        private const string ReplacementRoadNameMarker = " (replacement) ";
        private const string LegacyReplacementRoadNameMarker = " - Replacement Solutions Rule ";
        private const string RoadBuilderNetworkBuilderPrefabInterfaceName =
            "RoadBuilder.Domain.Prefabs.INetworkBuilderPrefab";
        private PrefabSystem m_PrefabSystem;

        public static void QueueReplacement(string ruleId, string rulesJson)
        {
            QueueReplacementInternal(ruleId, rulesJson, "external-trigger");
        }

        public static string AdvanceDiagnosticReplacement(string ruleId, string rulesJson)
        {
            lock (s_RequestLock)
            {
                bool differentRule = !string.Equals(s_DiagnosticRuleId, ruleId ?? string.Empty, StringComparison.Ordinal);
                bool startNew = !s_DiagnosticActive || differentRule;
                if (startNew)
                {
                    s_DiagnosticActive = true;
                    s_DiagnosticDispatchAllowed = false;
                    s_DiagnosticDefinitionDispatchAllowed = false;
                    s_DiagnosticApplyAllowed = false;
                    s_DiagnosticCompleted = false;
                    s_DiagnosticPrepared = false;
                    s_DiagnosticApplyStarted = false;
                    s_DiagnosticRuleId = ruleId ?? string.Empty;
                    SetDiagnosticPhase("Prep");
                    s_Requests.Enqueue(new Request
                    {
                        RuleId = s_DiagnosticRuleId,
                        RulesJson = rulesJson ?? "[]",
                        Timing = new ReplacementTiming("diagnostic-replace"),
                        Origin = "diagnostic-replace",
                        QueuedAtTimestamp = Stopwatch.GetTimestamp(),
                    });
                }
                else if (!s_DiagnosticPrepared)
                {
                    // Preparation is still running. Do not enqueue an apply
                    // request against an incomplete prefab cache.
                    return s_DiagnosticPhase;
                }
                else if (!s_DiagnosticApplyStarted || s_DiagnosticCompleted)
                {
                    s_DiagnosticApplyStarted = true;
                    s_DiagnosticCompleted = false;
                    // Applying a prepared rule is one transaction. Definitions
                    // must be dispatched and committed before the next render,
                    // otherwise the generated temporary network becomes visible
                    // for one frame.
                    s_DiagnosticDispatchAllowed = true;
                    s_DiagnosticDefinitionDispatchAllowed = true;
                    s_DiagnosticApplyAllowed = true;
                    SetDiagnosticPhase("A1");
                    SetDiagnosticDetail("A1 requested");
                    s_Requests.Enqueue(new Request
                    {
                        RuleId = s_DiagnosticRuleId,
                        RulesJson = rulesJson ?? "[]",
                        Origin = "diagnostic-apply-start",
                        DiagnosticApplyStart = true,
                        QueuedAtTimestamp = Stopwatch.GetTimestamp(),
                    });
                }
                // The apply transaction is dispatched and committed without
                // waiting for another button press. Do not report completion
                // before the network commit has actually happened.
                return s_DiagnosticPhase;
            }
        }

        public static string GetDiagnosticPhase()
        {
            lock (s_RequestLock)
                return s_DiagnosticPhase;
        }

        private static bool IsDiagnosticDispatchBlocked()
        {
            lock (s_RequestLock)
                return s_DiagnosticActive && !s_DiagnosticDispatchAllowed;
        }

        internal static bool IsDiagnosticApplyBlocked()
        {
            lock (s_RequestLock)
                return s_DiagnosticActive && !s_DiagnosticApplyAllowed;
        }

        internal static bool IsDiagnosticActive()
        {
            lock (s_RequestLock)
                return s_DiagnosticActive && !s_DiagnosticCompleted;
        }

        private static bool IsDiagnosticPreparationPending()
        {
            lock (s_RequestLock)
                return s_DiagnosticActive && !s_DiagnosticPrepared;
        }

        internal static bool IsDiagnosticDispatchAllowed()
        {
            lock (s_RequestLock)
                return s_DiagnosticActive && s_DiagnosticDefinitionDispatchAllowed && !s_DiagnosticCompleted;
        }

        internal static void SetDiagnosticPhase(string phase)
        {
            lock (s_RequestLock)
                if (s_DiagnosticActive && !string.Equals(s_DiagnosticPhase, phase, StringComparison.Ordinal))
                {
                    s_DiagnosticPhase = phase;
                    /* Mod.Log.InfoFormat("Road replacement diagnostic phase: {0}", phase); */
                }
        }

        internal static void SetDiagnosticDetail(string detail)
        {
            /* lock (s_RequestLock)
                if (s_DiagnosticActive)
                    Mod.Log.InfoFormat("Road replacement diagnostic detail: {0}", detail); */
        }

        internal static void CompleteDiagnosticReplacement()
        {
            lock (s_RequestLock)
            {
                if (!s_DiagnosticActive) return;
                s_DiagnosticCompleted = true;
                SetDiagnosticDetail("A1 done");
            }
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

        public static void QueueRevertRule(int ruleId)
        {
            lock (s_RequestLock)
                s_Requests.Enqueue(new Request { RevertRule = true, RuleId = ruleId.ToString() });
            /* Mod.Log.InfoFormat("Road Revert Rule request queued: ruleId={0}", ruleId) */;
        }

        internal bool HasPendingNetworkApply => m_NetworkApplyRequested;

        private int PrepareTransitionLaneReplacements(HashSet<Entity> sourceRoads, RulePrefabCache cache, ReplacementTiming timing)
        {
            var candidateEdges = new HashSet<Entity>();
            using (NativeArray<Entity> liveRoads = m_RoadInstanceQuery.ToEntityArray(Allocator.Temp))
                foreach (Entity road in liveRoads)
                    candidateEdges.Add(road);

            int preparedReplacements = 0;
            foreach (Entity edge in candidateEdges)
            {
                if (!EntityManager.Exists(edge) || !EntityManager.HasComponent<PrefabRef>(edge) ||
                    !EntityManager.HasBuffer<Game.Net.SubLane>(edge))
                    continue;

                Entity roadPrefab = EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab;
                if (!sourceRoads.Contains(roadPrefab) && !cache.RoadEntities.Values.Contains(roadPrefab)) continue;
                bool addedPrefab = false;
                DynamicBuffer<Game.Net.SubLane> subLanes = EntityManager.GetBuffer<Game.Net.SubLane>(edge, true);
                for (int index = 0; index < subLanes.Length; index++)
                {
                    Entity laneEntity = subLanes[index].m_SubLane;
                    if (!EntityManager.Exists(laneEntity) || !EntityManager.HasComponent<PrefabRef>(laneEntity))
                        continue;

                    PrefabRef lanePrefabRef = EntityManager.GetComponentData<PrefabRef>(laneEntity);
                    Entity sourceLanePrefabEntity = lanePrefabRef.m_Prefab;
                    if (cache.TransitionLanePrefabs.ContainsKey(sourceLanePrefabEntity)) continue;
                    if (m_PrefabSystem.TryGetPrefab<NetLaneGeometryPrefab>(sourceLanePrefabEntity,
                            out NetLaneGeometryPrefab sourceLane) && sourceLane != null &&
                        HasRoadReplacementLaneTexture(sourceLane))
                    {
                        NetLaneGeometryPrefab replacementLane = GetOrCreateReplacementCrosswalkLane(
                            cache.RuleId, cache, sourceLane, ref addedPrefab, timing);
                        if (replacementLane != null && replacementLane != sourceLane)
                            preparedReplacements++;
                    }
                }
            }

            /* if (preparedReplacements > 0)
                Mod.Log.InfoFormat("Road transition lane prefabs prepared: candidates={0}, replacementPrefabs={1}",
                    candidateEdges.Count, preparedReplacements); */
            return preparedReplacements;
        }

        internal int PatchTransitionLanesBeforeLaneSystem()
        {
            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
            int result = PatchTransitionLanesCore();
            double elapsedMs = watch.Elapsed.TotalMilliseconds;
            if (elapsedMs >= 15.0)
            {
                /* Mod.Log.WarnFormat(
                    "PatchTransitionLanes took {0} ms (runs in PreCulling, twice per frame); changedLanes={1}",
                    elapsedMs.ToString("F1"),
                    result); */
            }
            return result;
        }

        private int PatchTransitionLanesCore()
        {
            int changedLanes = 0;
            var originalsByReplacement = new Dictionary<Entity, Entity>();
            foreach (RulePrefabCache knownCache in m_ReplacementCachesByRule.Values.Concat(m_RetiredReplacementCaches))
                foreach (KeyValuePair<Entity, Entity> mapping in knownCache.TransitionLanePrefabs)
                    if (knownCache.TiledTransitionLaneSources.Contains(mapping.Key))
                        originalsByReplacement[mapping.Value] = mapping.Key;
            if (originalsByReplacement.Count == 0) return 0;
            using (NativeArray<Entity> roads = m_RoadInstanceQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity road in roads)
                {
                    if (!EntityManager.Exists(road) || !EntityManager.HasComponent<PrefabRef>(road) ||
                        !EntityManager.HasComponent<Composition>(road))
                        continue;

                    Entity roadPrefab = EntityManager.GetComponentData<PrefabRef>(road).m_Prefab;
                    RulePrefabCache cache = m_ReplacementCachesByRule.Values.Concat(m_RetiredReplacementCaches).FirstOrDefault(candidate =>
                        candidate.RoadEntities.Values.Contains(roadPrefab));
                    if (!EntityManager.HasBuffer<Game.Net.SubLane>(road)) continue;

                    Game.Net.SubLane[] subLanes;
                    using (NativeArray<Game.Net.SubLane> snapshot = EntityManager.GetBuffer<Game.Net.SubLane>(road, true).ToNativeArray(Allocator.Temp))
                        subLanes = snapshot.ToArray();
                    for (int index = 0; index < subLanes.Length; index++)
                    {
                        Entity laneEntity = subLanes[index].m_SubLane;
                        if (!EntityManager.Exists(laneEntity) || !EntityManager.HasComponent<PrefabRef>(laneEntity))
                            continue;

                        PrefabRef lanePrefabRef = EntityManager.GetComponentData<PrefabRef>(laneEntity);
                        Entity currentLane = lanePrefabRef.m_Prefab;
                        Entity originalLane = originalsByReplacement.TryGetValue(currentLane, out Entity source)
                            ? source : currentLane;
                        Entity replacementLane = originalLane;
                        Entity mappedLane = Entity.Null;
                        bool hasMappedReplacement = cache != null &&
                            cache.TransitionLanePrefabs.TryGetValue(originalLane, out mappedLane);
                        bool isTiledTransitionLane = hasMappedReplacement &&
                            cache.TiledTransitionLaneSources.Contains(originalLane);
                        if (isTiledTransitionLane)
                            replacementLane = mappedLane;
                        if (!isTiledTransitionLane)
                            continue;
                        if (replacementLane == currentLane || !EntityManager.Exists(replacementLane))
                            continue;

                        if (!EntityManager.HasBuffer<Game.Prefabs.SubMesh>(replacementLane)) continue;
                        DynamicBuffer<Game.Prefabs.SubMesh> meshes = EntityManager.GetBuffer<Game.Prefabs.SubMesh>(replacementLane, true);
                        if (meshes.Length == 0) continue;
                        bool ready = true;
                        foreach (Game.Prefabs.SubMesh mesh in meshes)
                            if (!EntityManager.Exists(mesh.m_SubMesh) || !EntityManager.HasBuffer<BatchGroup>(mesh.m_SubMesh) ||
                                EntityManager.GetBuffer<BatchGroup>(mesh.m_SubMesh, true).Length == 0)
                                ready = false;
                        if (!ready) continue;

                        Entity sourceLane = lanePrefabRef.m_Prefab;
                        lanePrefabRef.m_Prefab = replacementLane;
                        EntityManager.SetComponentData(laneEntity, lanePrefabRef);
                        if (!EntityManager.HasComponent<BatchesUpdated>(laneEntity))
                            EntityManager.AddComponent<BatchesUpdated>(laneEntity);
                        changedLanes++;
                        /* Mod.Log.InfoFormat(
                            "Road transition live sublane updated: road={0}, lane={1}, sourcePrefab='{2}', targetPrefab='{3}'",
                            road, laneEntity, m_PrefabSystem.GetPrefabName(sourceLane),
                            m_PrefabSystem.GetPrefabName(replacementLane)); */
                    }
                }
            }

            if (changedLanes > 0)
                /* Mod.Log.InfoFormat("Road transition live sublanes updated: lanes={0}",
                    changedLanes); */ { }
            return changedLanes;
        }

        private int PatchReplacementPrefabLaneReferences()
        {
            int changed = 0;
            foreach (RulePrefabCache cache in m_ReplacementCachesByRule.Values.Concat(m_RetiredReplacementCaches))
            {
                int cacheChanged = 0;
                int subLaneChanges = 0;
                int compositionChanges = 0;
                var prefabEntities = new HashSet<Entity>(cache.PrefabEntities.Values);
                prefabEntities.UnionWith(cache.RoadEntities.Values);
                foreach (Entity prefabEntity in prefabEntities)
                {
                    if (!EntityManager.Exists(prefabEntity)) continue;
                    if (EntityManager.HasBuffer<Game.Prefabs.SubLane>(prefabEntity))
                    {
                        DynamicBuffer<Game.Prefabs.SubLane> subLanes =
                            EntityManager.GetBuffer<Game.Prefabs.SubLane>(prefabEntity);
                        for (int index = 0; index < subLanes.Length; index++)
                        {
                            Game.Prefabs.SubLane subLane = subLanes[index];
                            if (!TryGetReplacementLane(cache, subLane.m_Prefab, out Entity replacement)) continue;
                            subLane.m_Prefab = replacement;
                            subLanes[index] = subLane;
                            changed++;
                            cacheChanged++;
                            subLaneChanges++;
                        }
                    }

                    int prefabCompositionChanges = PatchReplacementCompositionLaneReferences(cache, prefabEntity);
                    changed += prefabCompositionChanges;
                    cacheChanged += prefabCompositionChanges;
                    compositionChanges += prefabCompositionChanges;
                    if (!EntityManager.HasBuffer<Game.Prefabs.NetGeometryComposition>(prefabEntity)) continue;
                    DynamicBuffer<Game.Prefabs.NetGeometryComposition> compositions =
                        EntityManager.GetBuffer<Game.Prefabs.NetGeometryComposition>(prefabEntity, true);
                    foreach (Game.Prefabs.NetGeometryComposition composition in compositions)
                    {
                        if (EntityManager.Exists(composition.m_Composition))
                        {
                            int compositionEntityChanges = PatchReplacementCompositionLaneReferences(cache, composition.m_Composition);
                            changed += compositionEntityChanges;
                            cacheChanged += compositionEntityChanges;
                            compositionChanges += compositionEntityChanges;
                        }
                    }
                }
                if (cacheChanged > 0)
                    /* Mod.Log.InfoFormat("Road replacement prefab lane references patched: ruleId={0}, total={1}, subLanes={2}, compositionLanes={3}",
                        cache.RuleId, cacheChanged, subLaneChanges, compositionChanges); */ { }
            }
            return changed;
        }

        private int PatchReplacementCompositionLaneReferences(RulePrefabCache cache, Entity composition)
        {
            int changed = 0;
            if (EntityManager.HasBuffer<Game.Prefabs.NetCompositionLane>(composition))
            {
                DynamicBuffer<Game.Prefabs.NetCompositionLane> lanes =
                    EntityManager.GetBuffer<Game.Prefabs.NetCompositionLane>(composition);
                for (int index = 0; index < lanes.Length; index++)
                {
                    Game.Prefabs.NetCompositionLane lane = lanes[index];
                    if (!TryGetReplacementLane(cache, lane.m_Lane, out Entity replacement)) continue;
                    lane.m_Lane = replacement;
                    lanes[index] = lane;
                    changed++;
                }
            }
            if (EntityManager.HasBuffer<Game.Prefabs.NetCompositionCrosswalk>(composition))
            {
                DynamicBuffer<Game.Prefabs.NetCompositionCrosswalk> crosswalks =
                    EntityManager.GetBuffer<Game.Prefabs.NetCompositionCrosswalk>(composition);
                for (int index = 0; index < crosswalks.Length; index++)
                {
                    Game.Prefabs.NetCompositionCrosswalk crosswalk = crosswalks[index];
                    if (!TryGetReplacementLane(cache, crosswalk.m_Lane, out Entity replacement)) continue;
                    crosswalk.m_Lane = replacement;
                    crosswalks[index] = crosswalk;
                    changed++;
                }
            }
            return changed;
        }

        private static bool TryGetReplacementLane(RulePrefabCache cache, Entity source, out Entity replacement)
        {
            replacement = Entity.Null;
            if (source == Entity.Null || cache == null ||
                !cache.TransitionLanePrefabs.TryGetValue(source, out replacement) ||
                replacement == Entity.Null || replacement == source)
            {
                replacement = Entity.Null;
                return false;
            }
            return true;
        }

        internal void CompleteNetworkApply()
        {
            m_NetworkApplyRequested = false;
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            m_PrefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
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
            m_NetCompositionPieceQuery = GetEntityQuery(ComponentType.ReadOnly<NetCompositionPiece>());
        }

        protected override void OnUpdate()
        {
            OnUpdateImpl();
        }

        private void OnUpdateImpl()
        {
            // PrefabSystem and systems such as FindIt's prefab indexer must not
            // be updated recursively while the game is still loading.
            if (GameManager.instance != null && GameManager.instance.isGameLoading)
            {
                m_RoadPrefabCategoryCache.Clear();
                return;
            }

            // Runtime prefab creation must happen before PrefabInitializeSystem.
            // Leave the next pass empty so PrefabInitializeSystem can finish the
            // complete prefab tree before any road definition is created.
            if (m_RuntimePrefabsNeedStabilizationPass)
            {
                m_RuntimePrefabsNeedStabilizationPass = false;
                return;
            }

            // ApplyNetSystem has not finished transferring the replacement
            // definitions yet. Do not scan the still-original PrefabRefs and
            // enqueue the same roads a second time before that commit lands.
            // Requests remain in the static queue for the next clean pass.
            if (m_NetworkApplyRequested)
                return;

            // The empty pass above allowed PrefabInitializeSystem to process
            // all runtime prefab additions. Only this following cached-rule
            // pass may create network definitions.
            m_RuntimePrefabsPendingUpdate = false;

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
                else if (request.RevertRule)
                {
                    if (int.TryParse(request.RuleId, out int revertRuleId)) RevertRule(revertRuleId);
                }
                else if (request.RemoveRule)
                {
                    if (int.TryParse(request.RuleId, out int ruleId)) RetireRuleCache(ruleId);
                }
                else
                    ApplyRequestedRule(request);
            }

            if (Mod.Settings?.AlsoNewRoads == true && !IsDiagnosticPreparationPending())
                ApplyRulesToNewRoads(Mod.Settings.RoadRulesJson);

            if (IsDiagnosticDispatchAllowed() && !m_DiagnosticDefinitionsQueued &&
                m_DiagnosticRoadReplacements.Count != 0)
                QueueDiagnosticDefinitions();

            // Publish all network-definition update signals only after every
            // replacement definition from this PrefabUpdate pass has been
            // assembled and the pass did not create any new runtime prefab.
            // If another rule was still building its prefab tree, keep even
            // already-created definitions pending until the next clean pass.
            // This prevents one rule from starting composition/batch work while
            // another rule is still registering the prefab set it needs.
            if (!m_RuntimePrefabsPendingUpdate)
                DispatchPendingDefinitionUpdates();
            else
                m_RuntimePrefabsNeedStabilizationPass = true;
            CollectRetiredReplacementPrefabs();
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);

            // Normally this one-time warmup has already run in the main menu.
            // Keep a preload fallback in case a save is opened before the road
            // prefab catalog had time to settle there. This warmup runs once
            // per session: our runtime replacement prefabs changing the road
            // prefab count must not re-trigger it.
            if (!m_RoadBuilderWarmupCompleted)
                TryWarmRoadBuilderComponentSerialization();
        }

        internal void PrepareRoadBuilderSerializationWhenMenuReady()
        {
            int roadPrefabCount = m_RoadPrefabQuery.CalculateEntityCount();
            if (roadPrefabCount > 0 && !m_RoadBuilderWarmupCompleted)
                TryWarmRoadBuilderComponentSerialization();
        }

        private void TryWarmRoadBuilderComponentSerialization()
        {
            using (NativeArray<Entity> prefabs = m_RoadPrefabQuery.ToEntityArray(Allocator.Temp))
            {
                if (prefabs.Length == 0)
                {
                    /* Mod.Log.Info("Road Builder component warmup skipped: road prefabs are not initialized"); */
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
                    /* Mod.Log.Info("Road Builder component warmup skipped: no RoadBuilder component was found"); */
                    m_RoadBuilderWarmupCompleted = true;
                    return;
                }

                Stopwatch warmupTimer = Stopwatch.StartNew();
                try
                {
                    foreach (ComponentBase sourceComponent in sourceComponents)
                    {
                        // Exercise the same Road Builder copy path used by
                        // ClonePrefabWithoutUiObject without invoking Unity's
                        // serializer for its external ulong enum fields.
                        ComponentBase temporary = CloneRoadBuilderComponent(sourceComponent);
                        UnityEngine.Object.Destroy(temporary);
                    }
                    m_RoadBuilderWarmupCompleted = true;
                    warmupTimer.Stop();
                    /* Mod.Log.InfoFormat("Road Builder component warmup completed: component='{0}'",
                        string.Join(",", sourceComponents.Select(component => component.GetType().FullName))); */
                    /* Mod.Log.InfoFormat("Road Builder component warmup timing: elapsedMs={0:F1}",
                        warmupTimer.Elapsed.TotalMilliseconds); */
                }
                catch (Exception /* exception */)
                {
                    /* Mod.Log.Warn(exception, "Road Builder component warmup failed"); */;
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
            if (request.DiagnosticApplyStart)
            {
                ApplyPreparedDiagnosticRule();
                return;
            }

            if (request.DiagnosticContinue)
            {
                ContinueDiagnosticPrefabBuild();
                return;
            }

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
            string[] sourceCategories = sourceIds.Where(sourceId =>
                sourceId == RoadAtlasRegions.RoadEuCatalogId ||
                sourceId == RoadAtlasRegions.RailwayCatalogId ||
                sourceId == RoadAtlasRegions.TramTrackCatalogId ||
                sourceId == RoadAtlasRegions.BicyclePathCatalogId ||
                sourceId == RoadAtlasRegions.PedestrianPathCatalogId ||
                sourceId == RoadAtlasRegions.PedestrianStreetCatalogId).ToArray();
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
                    bool matches = sourceIds.Contains(prefabId) || sourceCategories.Any(sourceId =>
                        MatchesRoadSourceCategory(entity, geometry, sourceId));
                    if (matches) result.Add(entity);
                }
            }
            return result;
        }

        private bool MatchesRoadSourceCategory(Entity entity, NetGeometryPrefab geometry, string sourceId)
        {
            if (!m_RoadPrefabCategoryCache.TryGetValue(entity, out RoadPrefabCategoryCache category))
            {
                category = new RoadPrefabCategoryCache();
                m_RoadPrefabCategoryCache.Add(entity, category);
            }

            if (sourceId == RoadAtlasRegions.RoadEuCatalogId)
            {
                if (!category.RoadEuChecked)
                {
                    category.RoadEu = GeometryUsesRoadEu(geometry);
                    category.RoadEuChecked = true;
                }
                return category.RoadEu;
            }
            if (sourceId == RoadAtlasRegions.RailwayCatalogId)
            {
                if (!category.RailwayChecked)
                {
                    category.Railway = GeometryUsesRailway(geometry);
                    category.RailwayChecked = true;
                }
                return category.Railway;
            }
            if (sourceId == RoadAtlasRegions.TramTrackCatalogId)
            {
                if (!category.TramTrackChecked)
                {
                    category.TramTrack = GeometryUsesTramTrack(geometry);
                    category.TramTrackChecked = true;
                }
                return category.TramTrack;
            }
            if (sourceId == RoadAtlasRegions.BicyclePathCatalogId)
            {
                if (!category.BicyclePathChecked)
                {
                    category.BicyclePath = GeometryUsesBicyclePath(geometry);
                    category.BicyclePathChecked = true;
                }
                return category.BicyclePath;
            }
            if (sourceId == RoadAtlasRegions.PedestrianPathCatalogId)
            {
                if (!category.PedestrianPathChecked)
                {
                    category.PedestrianPath = GeometryUsesPedestrianPath(geometry);
                    category.PedestrianPathChecked = true;
                }
                return category.PedestrianPath;
            }
            if (sourceId == RoadAtlasRegions.PedestrianStreetCatalogId)
            {
                if (!category.PedestrianStreetChecked)
                {
                    category.PedestrianStreet = GeometryUsesPedestrianStreet(geometry);
                    category.PedestrianStreetChecked = true;
                }
                return category.PedestrianStreet;
            }
            return false;
        }

        private bool GeometryUsesRoadEu(NetGeometryPrefab geometry)
        {
            if (IsNamedPedestrianStreet(geometry) || RoadPrefabPurpose.IsBicyclePath(geometry) ||
                RoadPrefabPurpose.IsPathway(geometry) ||
                RoadPrefabPurpose.IsTiled(geometry)) return false;
            // Since the update, some ordinary RoadPrefab materials no longer
            // expose the old RoadEU texture asset during source resolution.
            // Their prefab type is still the authoritative distinction from
            // pathways, tiled roads and pedestrian streets.
            if (geometry is RoadPrefab) return true;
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
                    bool keepRegisteredVTDataLoaded = false;
                    bool loaded = false;
                    try
                    {
                        keepRegisteredVTDataLoaded = SurfaceAssetPropertyLifetime.LoadForRead(surface);
                        loaded = true;
                        if (RoadAtlasRegions.RoadEuTextureLayers.Any(layer =>
                            surface.textures.TryGetValue(layer.MaterialProperty, out TextureAsset texture) &&
                            texture != null && texture.name.StartsWith(layer.TextureAssetPrefix, StringComparison.Ordinal))) return true;
                    }
                    finally { SurfaceAssetPropertyLifetime.ReleaseAfterRead(surface, loaded, keepRegisteredVTDataLoaded); }
                }
            }
            return false;
        }

        private bool GeometryUsesRailway(NetGeometryPrefab geometry)
        {
            return !RoadPrefabPurpose.IsTramTrack(geometry) &&
                (GeometryUsesStandaloneRoadType(geometry, "TrainGravelWorldspace_BaseColor_", "TrainSubwayTrack_BaseColor_") ||
                 GeometryUsesStandaloneRoadType(geometry, "Ballast_Tracks_BaseColor_", "TrainSubwayTrack_BaseColor_"));
        }

        private bool GeometryUsesTramTrack(NetGeometryPrefab geometry)
        {
            return RoadPrefabPurpose.IsTramTrack(geometry) ||
                RoadAtlasRegions.TramTrackColorTexturePrefixes.Any(prefix =>
                    GeometryUsesStandaloneRoadType(geometry, prefix, prefix));
        }

        private bool GeometryUsesBicyclePath(NetGeometryPrefab geometry)
        {
            return RoadPrefabPurpose.IsBicyclePath(geometry);
        }

        private bool GeometryUsesPedestrianPath(NetGeometryPrefab geometry)
        {
            return !RoadPrefabPurpose.IsBicyclePath(geometry) &&
                (RoadPrefabPurpose.IsPathway(geometry) ||
                ((GeometryUsesStandaloneRoadType(geometry, "PathwayPavementWorldspace_BaseColor_", "PathwayPavement3_BaseColor_") ||
                   GeometryUsesStandaloneRoadType(geometry, "PathwayTilesWorldspace_BaseColor_", "PathwayTilesWorldspace_BaseColor_")) &&
                    !GeometryUsesRoadEu(geometry)));
        }

        private bool GeometryUsesPedestrianStreet(NetGeometryPrefab geometry)
        {
            bool hasTiledSurface = GeometryUsesStandaloneRoadType(geometry, "TiledRoadWorldspace_BaseColor_", RoadAtlasRegions.TiledRoadBaseColorPrefix);
            return (RoadPrefabPurpose.IsTiled(geometry) || IsNamedPedestrianStreet(geometry)) &&
                (hasTiledSurface || GeometryUsesRoadEu(geometry));
        }

        private static bool IsNamedPedestrianStreet(NetGeometryPrefab geometry)
        {
            string name = geometry?.name ?? string.Empty;
            return name.IndexOf("Pedestrian Street", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Pavement Street", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private bool GeometryUsesStandaloneRoadType(NetGeometryPrefab geometry, string worldspacePrefix, string atlasPrefix)
        {
            var pieces = new HashSet<Entity>();
            var visited = new HashSet<NetSectionPrefab>();
            foreach (NetSectionInfo section in geometry?.m_Sections ?? Array.Empty<NetSectionInfo>())
                if (section?.m_Section != null) CollectSectionPieces(section.m_Section, visited, pieces);
            foreach (Entity entity in pieces)
            {
                if (!m_PrefabSystem.TryGetPrefab<NetPiecePrefab>(entity, out NetPiecePrefab piece) || piece == null) continue;
                foreach (SurfaceAsset surface in piece.surfaceAssets ?? Enumerable.Empty<SurfaceAsset>())
                {
                    if (surface == null) continue;
                    bool keepRegisteredVTDataLoaded = false;
                    bool loaded = false;
                    try
                    {
                        keepRegisteredVTDataLoaded = SurfaceAssetPropertyLifetime.LoadForRead(surface);
                        loaded = true;
                        if ((surface.textures ?? new Dictionary<string, TextureAsset>(StringComparer.Ordinal)).Values.Any(texture =>
                            texture != null && (texture.name.StartsWith(worldspacePrefix, StringComparison.Ordinal) ||
                                texture.name.StartsWith(atlasPrefix, StringComparison.Ordinal)))) return true;
                    }
                    finally
                    {
                        SurfaceAssetPropertyLifetime.ReleaseAfterRead(surface, loaded, keepRegisteredVTDataLoaded);
                    }
                }
            }
            return false;
        }

        private void BeginDiagnosticPrefabBuild(
            RoadTextureRule rule,
            HashSet<Entity> onlyRoads,
            ReplacementTiming timing,
            HashSet<Entity> sourceRoadsInUse,
            Dictionary<Entity, Entity> sourceRoadByCurrentPrefab,
            RulePrefabCache cache)
        {
            m_DiagnosticRoadReplacements.Clear();
            m_DiagnosticDefinitionsQueued = false;
            Stopwatch prefabCreationTimer = Stopwatch.StartNew();
            int registeredPrefabsBefore = cache.RegisteredPrefabs.Count;
            Stopwatch piecePrefabCreationTimer = Stopwatch.StartNew();
            SetDiagnosticDetail("Prep: pieces");
            Dictionary<Entity, Entity> replacementPieces = BuildReplacementPieces(rule, sourceRoadsInUse, cache, timing);
            piecePrefabCreationTimer.Stop();
            timing.PiecePrefabCreationMilliseconds += piecePrefabCreationTimer.Elapsed.TotalMilliseconds;
            prefabCreationTimer.Stop();
            timing.PrefabCreationMilliseconds += prefabCreationTimer.Elapsed.TotalMilliseconds;
            timing.PrefabsCreated += cache.RegisteredPrefabs.Count - registeredPrefabsBefore;

            if (replacementPieces.Count == 0)
            {
                CompleteReplacementTiming(rule.id, timing, 0);
                m_DiagnosticBuildState = null;
                return;
            }

            m_DiagnosticBuildState = new DiagnosticBuildState
            {
                Rule = rule,
                OnlyRoads = onlyRoads,
                Timing = timing,
                SourceRoadsInUse = sourceRoadsInUse,
                SourceRoadByCurrentPrefab = sourceRoadByCurrentPrefab,
                Cache = cache,
                ReplacementPieces = replacementPieces,
            };
            if (m_RuntimePrefabsPendingUpdate)
            {
                lock (s_RequestLock)
                    s_Requests.Enqueue(new Request
                    {
                        RuleId = rule.id.ToString(),
                        RulesJson = Mod.Settings?.RoadRulesJson ?? "[]",
                        Origin = "diagnostic-continue",
                        DiagnosticContinue = true,
                        QueuedAtTimestamp = Stopwatch.GetTimestamp(),
                    });
            }
            else
            {
                ContinueDiagnosticPrefabBuild();
            }
        }

        private void ContinueDiagnosticPrefabBuild()
        {
            DiagnosticBuildState state = m_DiagnosticBuildState;
            if (state == null)
                return;

            SetDiagnosticDetail("Prep: sections");
            bool addedPrefab = false;
            foreach (Entity sourceRoadEntity in state.SourceRoadsInUse)
            {
                if (!m_PrefabSystem.TryGetPrefab<NetGeometryPrefab>(sourceRoadEntity,
                        out NetGeometryPrefab sourceRoad) || sourceRoad == null)
                    continue;
                foreach (NetSectionInfo section in sourceRoad.m_Sections ?? Array.Empty<NetSectionInfo>())
                {
                    if (section?.m_Section != null)
                        GetOrCreateReplacementSection(state.Rule.id, state.Cache,
                            section.m_Section, state.ReplacementPieces, ref addedPrefab, state.Timing);
                }
            }

            SetDiagnosticDetail("Prep: roads");
            Stopwatch roadPrefabCreationTimer = Stopwatch.StartNew();
            Dictionary<Entity, Entity> replacementRoads = BuildReplacementRoadPrefabs(
                state.Rule, state.SourceRoadsInUse, state.Cache, state.ReplacementPieces, state.Timing);
            roadPrefabCreationTimer.Stop();
            state.Timing.RoadPrefabCreationMilliseconds += roadPrefabCreationTimer.Elapsed.TotalMilliseconds;
            state.Timing.RoadPrefabsCreated = Math.Max(state.Timing.RoadPrefabsCreated,
                state.Cache.Roads.Count);

            if (m_RuntimePrefabsPendingUpdate)
            {
                lock (s_RequestLock)
                    s_Requests.Enqueue(new Request
                    {
                        RuleId = state.Rule.id.ToString(),
                        RulesJson = Mod.Settings?.RoadRulesJson ?? "[]",
                        Origin = "diagnostic-continue",
                        DiagnosticContinue = true,
                        QueuedAtTimestamp = Stopwatch.GetTimestamp(),
                    });
                return;
            }

            int clearedCompositionCaches = ClearReplacementPrefabCompositionCaches(replacementRoads.Values);
            /* Mod.Log.InfoFormat("Road replacement prefab preparation completed: ruleId={0}, compositionCachesCleared={1}",
                state.Rule.id, clearedCompositionCaches); */
            state.Timing.PrefabsCreated = Math.Max(state.Timing.PrefabsCreated,
                state.Cache.RegisteredPrefabs.Count);
            m_DiagnosticPreparedRule = state.Rule;
            m_DiagnosticPreparedRoads = replacementRoads;
            m_DiagnosticPreparedSourceRoadByCurrentPrefab = state.SourceRoadByCurrentPrefab;
            CompleteReplacementTiming(state.Rule.id, state.Timing, 0);
            m_DiagnosticBuildState = null;
            lock (s_RequestLock)
                s_DiagnosticPrepared = true;
            SetDiagnosticDetail("Prep ready");
            SetDiagnosticPhase("A1");
        }

        private void ApplyPreparedDiagnosticRule()
        {
            if (m_DiagnosticPreparedRule == null || m_DiagnosticPreparedRoads == null ||
                m_DiagnosticPreparedSourceRoadByCurrentPrefab == null)
                return;

            SetDiagnosticDetail("A1: definitions");
            int pendingBefore = m_PendingDefinitionUpdates.Count;
            ApplyReplacement(
                m_DiagnosticPreparedRule,
                null,
                m_DiagnosticPreparedSourceRoadByCurrentPrefab,
                m_DiagnosticPreparedRoads,
                new ReplacementTiming("diagnostic-apply"),
                captureDiagnosticRoads: false);
            m_DiagnosticDefinitionsQueued = true;
            if (m_PendingDefinitionUpdates.Count == pendingBefore)
                CompleteDiagnosticReplacement();
        }

        private void ApplyRule(RoadTextureRule rule, HashSet<Entity> onlyRoads, ReplacementTiming timing = null)
        {
            timing ??= new ReplacementTiming("also-new-roads");
            timing.IsRailway = (rule.roadAreaReplacements?.ContainsKey("rail") ?? false) ||
                (rule.roadAreaReplacements?.ContainsKey("tram") ?? false) ||
                (rule.sourceRoadIds?.Contains(RoadAtlasRegions.RailwayCatalogId) ?? false) ||
                (rule.sourceRoadIds?.Contains(RoadAtlasRegions.TramTrackCatalogId) ?? false);
            Stopwatch sourcePrefabResolveTimer = Stopwatch.StartNew();
            HashSet<Entity> sourceRoads = ResolveSourceRoadPrefabs(rule);
            sourcePrefabResolveTimer.Stop();
            timing.SourcePrefabResolveMilliseconds += sourcePrefabResolveTimer.Elapsed.TotalMilliseconds;
            /* Mod.Log.InfoFormat(
                "Road replacement source resolution: ruleId={0}, origin='{1}', sourceIds=[{2}], resolvedSourcePrefabs={3}, prefabCandidates={4}",
                rule.id, timing.Origin, string.Join(",", rule.sourceRoadIds ?? new List<string>()),
                sourceRoads.Count, m_RoadPrefabQuery.CalculateEntityCount()); */;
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
            var sourceCategories = new HashSet<string>(
                (rule.sourceRoadIds ?? new List<string>()).Where(sourceId =>
                    sourceId == RoadAtlasRegions.RoadEuCatalogId ||
                    sourceId == RoadAtlasRegions.RailwayCatalogId ||
                    sourceId == RoadAtlasRegions.TramTrackCatalogId ||
                    sourceId == RoadAtlasRegions.BicyclePathCatalogId ||
                    sourceId == RoadAtlasRegions.PedestrianPathCatalogId ||
                    sourceId == RoadAtlasRegions.PedestrianStreetCatalogId),
                StringComparer.Ordinal);
            var unmatchedCurrentPrefabs = new HashSet<Entity>();
            var directCategoryMatches = new HashSet<Entity>();
            foreach (Entity road in roadsToScan)
            {
                if (!EntityManager.Exists(road) || !EntityManager.HasComponent<PrefabRef>(road) ||
                    !EntityManager.HasComponent<Composition>(road)) continue;
                Entity currentRoadPrefab = EntityManager.GetComponentData<PrefabRef>(road).m_Prefab;
                // Replace only roads that still use an original game prefab.
                // Replacements belonging to another rule are deliberately
                // skipped so Replace and Replace All remain idempotent. A road
                // already pointing at this rule's own replacement prefab stays
                // in the scan: it resolves back to its cached original below,
                // so changing this rule's mappings re-variants the live roads
                // instead of leaving them on the previous prefab until Revert
                // All or a game restart.
                if (IsReplacementRoadPrefab(currentRoadPrefab) &&
                    !IsReplacementRoadPrefabOfRule(currentRoadPrefab, rule.id)) continue;
                Entity sourceRoadPrefab = currentRoadPrefab;
                bool matchesRuleSource = sourceRoads.Contains(sourceRoadPrefab);
                if (!matchesRuleSource && TryGetCachedOriginalRoadPrefab(currentRoadPrefab, out Entity cachedSourceRoadPrefab) &&
                    sourceRoads.Contains(cachedSourceRoadPrefab))
                {
                    sourceRoadPrefab = cachedSourceRoadPrefab;
                    matchesRuleSource = true;
                }

                if (!matchesRuleSource)
                {
                    // A replacement prefab that did not resolve back to a
                    // cached original (its source prefab is no longer part of
                    // this rule) must never become a clone source itself.
                    if (IsReplacementRoadPrefab(currentRoadPrefab))
                    {
                        unmatchedCurrentPrefabs.Add(currentRoadPrefab);
                        continue;
                    }

                    // Some updated game prefabs are valid NetGeometryPrefabs
                    // but are not present in the generic prefab query at the
                    // moment the replacement request is processed. Classify
                    // the prefab referenced by the live road directly as a
                    // fallback, otherwise a whole catalog can resolve while
                    // no live instance is considered a source.
                    if (sourceCategories.Count == 0 ||
                        !m_PrefabSystem.TryGetPrefab<NetGeometryPrefab>(currentRoadPrefab,
                            out NetGeometryPrefab fallbackGeometry) || fallbackGeometry == null ||
                        !sourceCategories.Any(sourceId =>
                            MatchesRoadSourceCategory(currentRoadPrefab, fallbackGeometry, sourceId)))
                    {
                        unmatchedCurrentPrefabs.Add(currentRoadPrefab);
                        continue;
                    }

                    sourceRoadPrefab = currentRoadPrefab;
                    directCategoryMatches.Add(currentRoadPrefab);
                    sourceRoads.Add(currentRoadPrefab);
                }
                sourceRoadByCurrentPrefab[currentRoadPrefab] = sourceRoadPrefab;
                sourceRoadsInUse.Add(sourceRoadPrefab);
            }
            /* Mod.Log.InfoFormat(
                "Road replacement road scan: ruleId={0}, roadsScanned={1}, sourceRoadTypesInUse={2}, currentPrefabsMatched={3}, directCategoryMatches={4}, unmatchedCurrentPrefabs={5}",
                rule.id, roadsToScan.Count, sourceRoadsInUse.Count, sourceRoadByCurrentPrefab.Count,
                directCategoryMatches.Count, unmatchedCurrentPrefabs.Count); */;
            if (sourceRoadsInUse.Count == 0)
            {
                if (unmatchedCurrentPrefabs.Count > 0)
                {
                    string unmatched = string.Join("; ", unmatchedCurrentPrefabs.Take(20).Select(entity =>
                    {
                        return m_PrefabSystem.TryGetPrefab<NetGeometryPrefab>(entity, out NetGeometryPrefab geometry) && geometry != null
                            ? geometry.name + " [" + geometry.GetPrefabID() + "]"
                            : entity.ToString();
                    }));
                    /* Mod.Log.InfoFormat("Road replacement unmatched current prefabs: ruleId={0}, prefabs=[{1}]",
                        rule.id, unmatched); */;
                }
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
            cache.IsRailway = timing.IsRailway;
            cache.IsRoadEuRule = (rule.sourceRoadIds ?? new List<string>()).Contains(RoadAtlasRegions.RoadEuCatalogId);
            if (!EnsureRuleAssetDatabaseReady(cache))
            {
                if (!cache.RuntimeAssetDatabaseFailed)
                    QueueReplacementInternal(rule.id.ToString(), Mod.Settings?.RoadRulesJson ?? "[]", "runtime-asset-database", timing);
                else
                    CompleteReplacementTiming(rule.id, timing, 0);
                return;
            }

            if (cache.PrefabsBuilt && !cache.PrefabsPrepared &&
                !FinalizeRulePrefabPreparation(cache))
                return;

            if (TryGetPreparedReplacementRoads(sourceRoadsInUse, cache, out Dictionary<Entity, Entity> cachedReplacementRoads))
            {
                /* if (!timing.IsRailway)
                    Mod.Log.InfoFormat("Road replacement applying prepared prefabs: ruleId={0}, sourceRoadTypes={1}, replacementRoadPrefabs={2}",
                        rule.id, sourceRoadsInUse.Count, cachedReplacementRoads.Count); */
                ApplyReplacement(rule, onlyRoads, sourceRoadByCurrentPrefab, cachedReplacementRoads, timing);
                return;
            }

            if (IsDiagnosticActive())
            {
                BeginDiagnosticPrefabBuild(rule, onlyRoads, timing, sourceRoadsInUse,
                    sourceRoadByCurrentPrefab, cache);
                return;
            }

            if (PrepareRulePrefabs(rule, sourceRoadsInUse, cache, timing,
                    out Dictionary<Entity, Entity> preparedReplacementRoads))
            {
                /* Mod.Log.InfoFormat("Road replacement prepared prefabs: ruleId={0}, sourceRoadTypes={1}, replacementRoadPrefabs={2}",
                    rule.id, sourceRoadsInUse.Count, preparedReplacementRoads.Count); */;
                ApplyReplacement(rule, onlyRoads, sourceRoadByCurrentPrefab, preparedReplacementRoads, timing);
            }
        }

        private bool PrepareRulePrefabs(
            RoadTextureRule rule,
            HashSet<Entity> sourceRoadsInUse,
            RulePrefabCache cache,
            ReplacementTiming timing,
            out Dictionary<Entity, Entity> replacementRoads)
        {
            replacementRoads = new Dictionary<Entity, Entity>();
            Stopwatch prefabCreationTimer = Stopwatch.StartNew();
            int registeredPrefabsBefore = cache.RegisteredPrefabs.Count;
            Stopwatch piecePrefabCreationTimer = Stopwatch.StartNew();
            SetDiagnosticDetail("Prep: pieces");
            Dictionary<Entity, Entity> replacementPieces = BuildReplacementPieces(rule, sourceRoadsInUse, cache, timing);
            piecePrefabCreationTimer.Stop();
            timing.PiecePrefabCreationMilliseconds += piecePrefabCreationTimer.Elapsed.TotalMilliseconds;
            /* Mod.Log.InfoFormat("Road replacement piece preparation: ruleId={0}, sourceRoadTypes={1}, replacementPieces={2}",
                rule.id, sourceRoadsInUse.Count, replacementPieces.Count); */;
            if (replacementPieces.Count == 0)
            {
                prefabCreationTimer.Stop();
                timing.PrefabCreationMilliseconds += prefabCreationTimer.Elapsed.TotalMilliseconds;
                timing.PrefabsCreated += cache.RegisteredPrefabs.Count - registeredPrefabsBefore;
                foreach (Entity sourceRoad in sourceRoadsInUse)
                    if (m_PrefabSystem.TryGetPrefab<NetGeometryPrefab>(sourceRoad, out NetGeometryPrefab geometry) && geometry != null)
                        cache.PreparedSourceRoads.Add(geometry.GetPrefabID().ToString());
                cache.PrefabsPrepared = true;
                CompleteReplacementTiming(rule.id, timing, 0);
                return true;
            }

            Stopwatch roadPrefabCreationTimer = Stopwatch.StartNew();
            SetDiagnosticDetail("Prep: sections");
            replacementRoads = BuildReplacementRoadPrefabs(rule, sourceRoadsInUse, cache, replacementPieces, timing);
            cache.PendingCompositionCacheRoads.UnionWith(replacementRoads.Values);
            roadPrefabCreationTimer.Stop();
            timing.RoadPrefabCreationMilliseconds += roadPrefabCreationTimer.Elapsed.TotalMilliseconds;
            prefabCreationTimer.Stop();
            timing.PrefabCreationMilliseconds += prefabCreationTimer.Elapsed.TotalMilliseconds;
            timing.PrefabsCreated += cache.RegisteredPrefabs.Count - registeredPrefabsBefore;
            /* Mod.Log.InfoFormat("Road replacement road prefab preparation: ruleId={0}, replacementRoadPrefabs={1}, registeredPrefabs={2}",
                rule.id, replacementRoads.Count, cache.RegisteredPrefabs.Count - registeredPrefabsBefore); */;
            cache.PrefabsBuilt = true;
            if (m_RuntimePrefabsPendingUpdate)
            {
                QueueReplacementInternal(rule.id.ToString(), Mod.Settings?.RoadRulesJson ?? "[]", "prefab-update-retry", timing);
                return false;
            }

            // No road definitions are created in the prefab-building phase.
            // The separate ApplyReplacement call below is the only path that
            // starts a live road update.
            FinalizeRulePrefabPreparation(cache);
                /* if (!timing.IsRailway)
                    Mod.Log.InfoFormat("Road replacement prefab preparation completed: ruleId={0}, sourceRoadTypes={1}, replacementRoadPrefabs={2}",
                    rule.id, sourceRoadsInUse.Count, replacementRoads.Count); */
            return true;
        }

        private bool FinalizeRulePrefabPreparation(RulePrefabCache cache)
        {
            if (m_RuntimePrefabsPendingUpdate)
                return false;

            ClearReplacementPrefabCompositionCaches(cache.PendingCompositionCacheRoads);
            cache.PendingCompositionCacheRoads.Clear();
            // All lane/material prefab work must be complete before any live
            // road definition is queued. Do not defer rut-lane assignment to
            // the rendering phase.
            PatchReplacementPrefabLaneReferences();
            cache.PrefabsPrepared = true;
            return true;
        }

        private bool TryGetPreparedReplacementRoads(
            HashSet<Entity> sourceRoadsInUse,
            RulePrefabCache cache,
            out Dictionary<Entity, Entity> replacementRoads)
        {
            replacementRoads = new Dictionary<Entity, Entity>();
            if (!cache.PrefabsPrepared)
                return false;

            foreach (Entity sourceRoad in sourceRoadsInUse)
            {
                if (!m_PrefabSystem.TryGetPrefab<NetGeometryPrefab>(sourceRoad, out NetGeometryPrefab geometry) || geometry == null)
                    return false;
                string sourceKey = geometry.GetPrefabID().ToString();
                if (!cache.PreparedSourceRoads.Contains(sourceKey))
                    return false;
                if (cache.RoadEntities.TryGetValue(sourceKey, out Entity replacementEntity) &&
                    EntityManager.Exists(replacementEntity))
                    replacementRoads[sourceRoad] = replacementEntity;
            }

            return true;
        }

        private void ApplyReplacement(
            RoadTextureRule rule,
            HashSet<Entity> onlyRoads,
            Dictionary<Entity, Entity> sourceRoadByCurrentPrefab,
            Dictionary<Entity, Entity> replacementRoads,
            ReplacementTiming timing,
            bool captureDiagnosticRoads = true)
        {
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

            if (IsDiagnosticActive())
            {
                m_DiagnosticRoadReplacements.Clear();
                m_DiagnosticDefinitionsQueued = false;
            }

            int roadsChanged = 0;
            var roadsToUpdate = new List<Entity>();
            Stopwatch roadPrefabReplacementTimer = Stopwatch.StartNew();
            if (onlyRoads == null)
            {
                using NativeArray<Entity> roads = m_RoadInstanceQuery.ToEntityArray(Allocator.Temp);
                foreach (Entity road in roads)
                {
                    if (TryQueueMatchingRoadReplacement(road, replacementRoadsByCurrentPrefab, rule.id, captureDiagnosticRoads))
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
                    if (TryQueueMatchingRoadReplacement(road, replacementRoadsByCurrentPrefab, rule.id, captureDiagnosticRoads))
                    {
                        roadsChanged++;
                        roadsToUpdate.Add(road);
                    }
                }
            }

            roadPrefabReplacementTimer.Stop();
            timing.RoadPrefabReplacementMilliseconds += roadPrefabReplacementTimer.Elapsed.TotalMilliseconds;

            /* Mod.Log.InfoFormat("Road replacement apply result: ruleId={0}, replacementRoadPrefabs={1}, currentPrefabsMatched={2}, roadsChanged={3}, definitions={4}",
                rule.id, replacementRoads.Count, replacementRoadsByCurrentPrefab.Count, roadsChanged, roadsToUpdate.Count); */;

            /* if (!timing.IsRailway)
                Mod.Log.InfoFormat("Road replacement definitions queued: roadsChanged={0}, definitions={1}, compositionCachesCleared={2}",
                    roadsChanged, roadsToUpdate.Count, 0); */
            CompleteReplacementTiming(rule.id, timing, roadsChanged);
        }

        private static void CompleteReplacementTiming(int ruleId, ReplacementTiming timing, int roadsChanged)
        {
            if (timing == null || !timing.Total.IsRunning) return;
            timing.Total.Stop();
            double totalMilliseconds = timing.Total.Elapsed.TotalMilliseconds;
            double measuredMilliseconds = timing.RequestQueueWaitMilliseconds + timing.RuleParseMilliseconds +
                timing.SourcePrefabResolveMilliseconds + timing.RoadDiscoveryMilliseconds + timing.PrefabCreationMilliseconds +
                timing.PrefabValidationMilliseconds + timing.RoadPrefabReplacementMilliseconds +
                timing.PrefabCloneMilliseconds + timing.PrefabRegistrationMilliseconds;
            double otherMilliseconds = Math.Max(0d, totalMilliseconds - measuredMilliseconds);
            /* Mod.Log.InfoFormat(
                "Road replacement timing summary: ruleId={0}, origin='{1}', roadsChanged={2}, roadsScanned={3}, sourceRoadTypes={4}, prefabsCreated={5}, piecesCreated={6}, roadPrefabsCreated={7}, totalMs={8:F1}, deferredPasses={9}",
                ruleId, timing.Origin, roadsChanged, timing.RoadInstancesScanned, timing.SourceRoadTypes,
                timing.PrefabsCreated, timing.PiecePrefabsCreated, timing.RoadPrefabsCreated,
                totalMilliseconds, timing.DeferredPasses); */;
            /* Mod.Log.InfoFormat(
                "Road replacement timing: ruleId={0}, origin='{1}', roadsChanged={2}, roadInstancesScanned={3}, sourceRoadTypes={4}, prefabsCreated={5}, piecePrefabs={6}, lodPrefabs={7}, sectionPrefabs={8}, roadPrefabs={9}, prefabCloneMs={10:F1}, prefabAddMs={11:F1}, queueWaitMs={12:F1}, prefabUpdateWaitMs={13:F1}, assetDatabaseWaitMs={14:F1}, ruleParseMs={15:F1}, sourcePrefabResolveMs={16:F1}, roadDiscoveryMs={17:F1}, prefabCreationMs={18:F1}, piecePrefabCreationMs={19:F1}, roadPrefabCreationMs={20:F1}, prefabValidationMs={21:F1}, roadPrefabReplacementMs={22:F1}, otherMs={23:F1}, totalElapsedMs={24:F1}, deferredPasses={25}",
                ruleId, timing.Origin, roadsChanged, timing.RoadInstancesScanned, timing.SourceRoadTypes,
                timing.PrefabsCreated, timing.PiecePrefabsCreated, timing.LodPrefabsCreated,
                timing.SectionPrefabsCreated, timing.RoadPrefabsCreated, timing.PrefabCloneMilliseconds,
                timing.PrefabRegistrationMilliseconds, timing.RequestQueueWaitMilliseconds,
                timing.PrefabUpdateWaitMilliseconds, timing.AssetDatabaseWaitMilliseconds,
                timing.RuleParseMilliseconds, timing.SourcePrefabResolveMilliseconds,
                timing.RoadDiscoveryMilliseconds, timing.PrefabCreationMilliseconds,
                timing.PiecePrefabCreationMilliseconds, timing.RoadPrefabCreationMilliseconds,
                timing.PrefabValidationMilliseconds, timing.RoadPrefabReplacementMilliseconds,
                otherMilliseconds, totalMilliseconds,
                timing.DeferredPasses); */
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
                            /* if (!cache.IsRailway)
                                Mod.Log.InfoFormat("Road replacement prefab removed: name='{0}', entity={1}, ruleId={2}",
                                    prefab.name, prefabEntity, cache.RuleId); */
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
                /* if (!cache.IsRailway)
                    Mod.Log.InfoFormat("Road replacement prefab cache collected: ruleId={0}, prefabsRemoved={1}",
                        cache.RuleId, cache.CleanupPrefabCount); */
                m_RetiredReplacementCaches.RemoveAt(i);
            }
        }

        private bool HasRoadUsingReplacementCache(RulePrefabCache cache)
        {
            var replacementRoadEntities = new HashSet<Entity>(cache.RoadEntities.Values);
            var replacementLaneEntities = new HashSet<Entity>(cache.TransitionLanePrefabs.Values);
            using (NativeArray<Entity> roads = m_RoadInstanceQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity road in roads)
                {
                    if (EntityManager.Exists(road) && EntityManager.HasComponent<PrefabRef>(road) &&
                        replacementRoadEntities.Contains(EntityManager.GetComponentData<PrefabRef>(road).m_Prefab))
                        return true;
                    if (!EntityManager.Exists(road) || !EntityManager.HasBuffer<Game.Net.SubLane>(road)) continue;
                    foreach (Game.Net.SubLane subLane in EntityManager.GetBuffer<Game.Net.SubLane>(road, true))
                        if (EntityManager.Exists(subLane.m_SubLane) &&
                            EntityManager.HasComponent<PrefabRef>(subLane.m_SubLane) &&
                            replacementLaneEntities.Contains(EntityManager.GetComponentData<PrefabRef>(subLane.m_SubLane).m_Prefab))
                            return true;
                }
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

        private bool TryQueueMatchingRoadReplacement(
            Entity road,
            Dictionary<Entity, Entity> replacementRoads,
            int ruleId,
            bool captureDiagnosticRoads = true)
        {
            if (!EntityManager.Exists(road) || !EntityManager.HasComponent<PrefabRef>(road) ||
                !EntityManager.HasComponent<Composition>(road)) return false;

            PrefabRef currentPrefabRef = EntityManager.GetComponentData<PrefabRef>(road);
            // Do not replace a road that already points at another rule's
            // replacement prefab. A road pointing at this rule's own previous
            // replacement prefab is allowed through: the dictionary maps it to
            // the current variant, so changing the rule's mappings re-variants
            // live roads. RevertAll calls QueueRoadPrefabReplacement directly
            // and therefore remains able to restore these roads.
            if (IsReplacementRoadPrefab(currentPrefabRef.m_Prefab) &&
                !IsReplacementRoadPrefabOfRule(currentPrefabRef.m_Prefab, ruleId)) return false;
            Entity sourceRoadPrefab = currentPrefabRef.m_Prefab;
            if (!replacementRoads.TryGetValue(sourceRoadPrefab, out Entity replacementRoadPrefab))
                return false;

            if (currentPrefabRef.m_Prefab == replacementRoadPrefab) return false;

            if (IsDiagnosticActive())
            {
                m_DiagnosticRoadReplacements[road] = replacementRoadPrefab;
                if (captureDiagnosticRoads)
                {
                    // Preparation only records the intended road/prefab pairs.
                    // Creating CreationDefinition here would already let the
                    // game start a network preview.
                    return true;
                }
            }

            return QueueRoadPrefabReplacement(road, replacementRoadPrefab);
        }

        private bool QueueRoadPrefabReplacement(Entity road, Entity replacementRoadPrefab)
        {
            if (road == Entity.Null || replacementRoadPrefab == Entity.Null ||
                !EntityManager.Exists(road) || !EntityManager.HasComponent<PrefabRef>(road) ||
                !EntityManager.HasComponent<Edge>(road) || !EntityManager.HasComponent<Curve>(road) ||
                !EntityManager.HasComponent<Composition>(road))
                return false;

            PrefabRef currentPrefab = EntityManager.GetComponentData<PrefabRef>(road);
            if (currentPrefab.m_Prefab == replacementRoadPrefab)
                return false;

            // LaneSystem recreates the render lanes from this definition. Keep
            // the existing LaneCondition values so the final rut overlay can
            // be uploaded into the replacement material after that rebuild.
            Edge edge = EntityManager.GetComponentData<Edge>(road);
            Curve curve = EntityManager.GetComponentData<Curve>(road);
            NetCourse course = new NetCourse
            {
                m_Curve = curve.m_Bezier,
                m_Length = curve.m_Length,
                m_FixedIndex = EntityManager.HasComponent<Fixed>(road)
                    ? EntityManager.GetComponentData<Fixed>(road).m_Index
                    : -1,
                m_StartPosition = new CoursePos
                {
                    m_Entity = edge.m_Start,
                    m_Position = curve.m_Bezier.a,
                    m_Rotation = NetUtils.GetNodeRotation(MathUtils.StartTangent(curve.m_Bezier)),
                    m_CourseDelta = 0f
                },
                m_EndPosition = new CoursePos
                {
                    m_Entity = edge.m_End,
                    m_Position = curve.m_Bezier.d,
                    m_Rotation = NetUtils.GetNodeRotation(MathUtils.EndTangent(curve.m_Bezier)),
                    m_CourseDelta = 1f
                }
            };

            Entity definition = EntityManager.CreateEntity();
            EntityManager.AddComponentData(definition, new CreationDefinition
            {
                m_Prefab = replacementRoadPrefab,
                m_Original = road,
                // GenerateEdgesSystem hides the original road as soon as it
                // creates the temporary replacement. Without this flag the
                // temporary replacement is rendered during the generation
                // window, which exposes the intermediate texture state.
                // Keep both sides hidden until ApplyNetSystem commits them.
                m_Flags = CreationFlags.Hidden,
                m_RandomSeed = road.Index
            });
            EntityManager.AddComponentData(definition, course);

            // NetToolSystem supplies the owner definition for subnets and
            // aggregate pieces.  Without it GenerateEdgesSystem would treat
            // such a piece as standalone and the generated transition pieces
            // would no longer be attached to their original owner.
            if (EntityManager.HasComponent<Owner>(road))
            {
                Entity owner = EntityManager.GetComponentData<Owner>(road).m_Owner;
                if (owner != Entity.Null && EntityManager.HasComponent<Curve>(owner) &&
                    EntityManager.HasComponent<PrefabRef>(owner))
                {
                    Curve ownerCurve = EntityManager.GetComponentData<Curve>(owner);
                    EntityManager.AddComponentData(definition, new OwnerDefinition
                    {
                        m_Prefab = EntityManager.GetComponentData<PrefabRef>(owner).m_Prefab,
                        m_Position = ownerCurve.m_Bezier.a,
                        m_Rotation = new float4(ownerCurve.m_Bezier.d, 0f)
                    });
                }
            }

            // This is the same input shape used by the game's network tools.
            // Do not set PrefabRef on the live edge here: GenerateEdgesSystem
            // creates Temp.m_Original, and LaneSystem uses that link to carry
            // LaneCondition to the rebuilt lane entities.
            // The definition is intentionally not marked Updated here. All
            // definitions created during this PrefabUpdate pass are signalled
            // together by DispatchPendingDefinitionUpdates().
            m_PendingDefinitionUpdates.Add(definition);
            World.GetOrCreateSystemManaged<RoadReplacementVisibilitySystem>().Track(road);
            return true;
        }

        private void DispatchPendingDefinitionUpdates()
        {
            if (m_PendingDefinitionUpdates.Count != 0 && IsDiagnosticDispatchBlocked())
            {
                SetDiagnosticDetail("A1 ready");
                return;
            }

            bool definitionsUpdated = false;
            foreach (Entity definition in m_PendingDefinitionUpdates)
            {
                if (EntityManager.Exists(definition) &&
                    !EntityManager.HasComponent<Updated>(definition))
                {
                    EntityManager.AddComponent<Updated>(definition);
                    definitionsUpdated = true;
                }
            }
            m_PendingDefinitionUpdates.Clear();
            if (definitionsUpdated)
            {
                m_NetworkApplyRequested = true;
                SetDiagnosticDetail(IsDiagnosticDispatchAllowed() ? "A1 pending" : "A1 ready");
            }
        }

        private void QueueDiagnosticDefinitions()
        {
            m_DiagnosticDefinitionsQueued = true;
            int definitions = 0;
            foreach (KeyValuePair<Entity, Entity> replacement in m_DiagnosticRoadReplacements)
                if (QueueRoadPrefabReplacement(replacement.Key, replacement.Value))
                    definitions++;

            /* Mod.Log.InfoFormat("Road replacement diagnostic definitions created: definitions={0}", definitions); */
        }

        private string GetRuleVariantKey(RoadTextureRule rule)
        {
            var key = new StringBuilder().Append("rule=").Append(rule.id);
            if ((rule.sourceRoadIds ?? new List<string>()).Contains(RoadAtlasRegions.RoadEuCatalogId))
                key.Append("|road-eu");
            if ((rule.sourceRoadIds ?? new List<string>()).Contains(RoadAtlasRegions.TramTrackCatalogId))
                key.Append("|tram-source=").Append(string.Join(",", rule.sourceRoadIds.OrderBy(id => id, StringComparer.Ordinal)));
            // Source-road selection determines which geometry gets replaced,
            // but it does not change the prepared texture/material variant.
            // Keeping it out of this key lets copies of another road prefab
            // reuse the already-built materials and shared piece prefabs.
            foreach (KeyValuePair<string, string> replacement in (rule.roadAreaReplacements ?? new Dictionary<string, string>())
                         .OrderBy(item => item.Key, StringComparer.Ordinal))
                key.Append('|').Append(replacement.Key).Append('=').Append(replacement.Value);
            return key.ToString();
        }

        private Dictionary<Entity, Entity> BuildReplacementPieces(RoadTextureRule rule, HashSet<Entity> sourceRoads,
            RulePrefabCache cache, ReplacementTiming timing)
        {
            // Prepare the lane and its mesh during PrefabUpdate, before network
            // definitions are dispatched. The normal stabilization pass then
            // initializes SubMesh and BatchGroup for the renderer.
            PrepareTransitionLaneReplacements(sourceRoads, cache, timing);
            bool tramRoadContext = sourceRoads.Count > 0 && sourceRoads.All(road =>
                m_PrefabSystem.TryGetPrefab<NetGeometryPrefab>(road, out NetGeometryPrefab geometry) &&
                geometry != null && GeometryUsesTramTrack(geometry));
            if (tramRoadContext)
                /* Mod.Log.InfoFormat("Tram preparation: rule={0}, sourceRoads={1}", rule.id, sourceRoads.Count); */ { }
            var sourcePieces = new HashSet<Entity>();
            foreach (Entity roadPrefab in sourceRoads)
            {
                if (!m_PrefabSystem.TryGetPrefab<NetGeometryPrefab>(roadPrefab, out NetGeometryPrefab geometry) || geometry == null) continue;
                var visited = new HashSet<NetSectionPrefab>();
                var roadPieces = new HashSet<Entity>();
                foreach (NetSectionInfo section in geometry.m_Sections ?? Array.Empty<NetSectionInfo>())
                {
                    if (section?.m_Section == null) continue;
                    CollectSectionPieces(section.m_Section, visited, roadPieces);
                }
                sourcePieces.UnionWith(roadPieces);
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

                SurfaceAsset[] clonedMaterials = ClonePieceMaterials(rule.id, cache, sourcePiece, tramRoadContext);
                if (tramRoadContext && clonedMaterials != null)
                    /* Mod.Log.InfoFormat("Tram prepared piece: rule={0}, piece='{1}'", rule.id, sourcePiece.name); */ { }
                NetLaneInfo[] replacementPieceLanes = null;
                NetPieceLane[] replacementPieceLaneBuffer = null;
                if (EntityManager.HasBuffer<NetPieceLane>(pieceEntity))
                {
                    DynamicBuffer<NetPieceLane> sourceLaneBuffer = EntityManager.GetBuffer<NetPieceLane>(pieceEntity, true);
                    var laneBufferCopy = new NetPieceLane[sourceLaneBuffer.Length];
                    bool laneBufferChanged = false;
                    for (int laneIndex = 0; laneIndex < sourceLaneBuffer.Length; laneIndex++)
                    {
                        NetPieceLane laneInfo = sourceLaneBuffer[laneIndex];
                        if (m_PrefabSystem.TryGetPrefab<NetLaneGeometryPrefab>(laneInfo.m_Lane,
                                out NetLaneGeometryPrefab laneGeometry) && laneGeometry != null &&
                            HasRoadReplacementLaneTexture(laneGeometry))
                        {
                            NetLaneGeometryPrefab replacementLane = GetOrCreateReplacementCrosswalkLane(
                                rule.id, cache, laneGeometry, ref addedPrefab, timing);
                            if (replacementLane != null && replacementLane != laneGeometry &&
                                m_PrefabSystem.TryGetEntity(replacementLane, out Entity replacementLaneEntity))
                            {
                                laneInfo.m_Lane = replacementLaneEntity;
                                laneBufferChanged = true;
                                /* if (!timing.IsRailway) Mod.Log.InfoFormat("Road piece ECS lane texture replacement: piece='{0}', lane='{1}', replacement='{2}'",
                                    sourcePiece.name, laneGeometry.name, replacementLane.name); */
                            }
                        }
                        laneBufferCopy[laneIndex] = laneInfo;
                    }
                    if (laneBufferChanged) replacementPieceLaneBuffer = laneBufferCopy;
                }
                if (sourcePiece.TryGet<NetPieceLanes>(out NetPieceLanes pieceLanes) && pieceLanes.m_Lanes != null)
                {
                    var laneCopies = new NetLaneInfo[pieceLanes.m_Lanes.Length];
                    bool lanesChanged = false;
                    for (int laneIndex = 0; laneIndex < laneCopies.Length; laneIndex++)
                    {
                        NetLaneInfo info = pieceLanes.m_Lanes[laneIndex];
                        if (info == null) continue;
                        NetLanePrefab replacementLane = info.m_Lane;
                        if (info.m_Lane is NetLaneGeometryPrefab laneGeometry && HasRoadReplacementLaneTexture(laneGeometry))
                        {
                            NetLaneGeometryPrefab candidate = GetOrCreateReplacementCrosswalkLane(
                                rule.id, cache, laneGeometry, ref addedPrefab, timing);
                            if (candidate != null && candidate != laneGeometry)
                            {
                                replacementLane = candidate;
                                lanesChanged = true;
                                /* if (!timing.IsRailway) Mod.Log.InfoFormat("Road piece lane texture replacement: piece='{0}', lane='{1}', replacement='{2}'",
                                    sourcePiece.name, laneGeometry.name, candidate.name); */
                            }
                        }
                        laneCopies[laneIndex] = new NetLaneInfo
                        {
                            m_Lane = replacementLane,
                            m_Position = info.m_Position,
                            m_FindAnchor = info.m_FindAnchor,
                        };
                    }
                    if (lanesChanged) replacementPieceLanes = laneCopies;
                }
                NetLaneGeometryPrefab sourceCrosswalkLane = null;
                NetLaneGeometryPrefab replacementCrosswalkLane = null;
                if (sourcePiece.TryGet<NetPieceCrosswalk>(out NetPieceCrosswalk crosswalk))
                {
                    sourceCrosswalkLane = crosswalk.m_Lane as NetLaneGeometryPrefab;
                    /* if (!timing.IsRailway) Mod.Log.InfoFormat("Road crosswalk source component: piece='{0}', lane='{1}', laneType='{2}', meshes={3}",
                        sourcePiece.name, crosswalk.m_Lane?.name ?? "<null>",
                        crosswalk.m_Lane?.GetType().Name ?? "<null>", sourceCrosswalkLane?.m_Meshes?.Length ?? 0); */
                    if (sourceCrosswalkLane != null)
                        replacementCrosswalkLane = GetOrCreateReplacementCrosswalkLane(
                            rule.id, cache, sourceCrosswalkLane, ref addedPrefab, timing);
                }
                if (sourceCrosswalkLane == null && EntityManager.HasComponent<NetCrosswalkData>(pieceEntity))
                {
                    NetCrosswalkData crosswalkData = EntityManager.GetComponentData<NetCrosswalkData>(pieceEntity);
                    if (m_PrefabSystem.TryGetPrefab<NetLaneGeometryPrefab>(crosswalkData.m_Lane,
                        out NetLaneGeometryPrefab lane) && lane != null)
                    {
                        sourceCrosswalkLane = lane;
                        /* if (!timing.IsRailway) Mod.Log.InfoFormat("Road crosswalk source data resolved from prefab entity: piece='{0}', lane='{1}', meshes={2}",
                            sourcePiece.name, lane.name, lane.m_Meshes?.Length ?? 0); */
                        replacementCrosswalkLane = GetOrCreateReplacementCrosswalkLane(
                            rule.id, cache, lane, ref addedPrefab, timing);
                    }
                }
                if (clonedMaterials == null && replacementCrosswalkLane == sourceCrosswalkLane &&
                    replacementPieceLanes == null && replacementPieceLaneBuffer == null) continue;
                Stopwatch cloneTimer = Stopwatch.StartNew();
                var clone = ClonePrefabWithoutUiObject(sourcePiece, BuildReplacementPrefabName(
                    sourcePiece.name, rule.id, cache, "NetPiecePrefab", cacheKey), timing);
                cloneTimer.Stop();
                timing.PrefabCloneMilliseconds += cloneTimer.Elapsed.TotalMilliseconds;
                CopyRenderGeometry(sourcePiece, clone);
                clone.Remove<UIObject>();
                if (clonedMaterials != null) clone.surfaceAssets = clonedMaterials;
                if (replacementPieceLanes != null && clone.TryGet<NetPieceLanes>(out NetPieceLanes cloneLanes))
                    cloneLanes.m_Lanes = replacementPieceLanes;
                if (replacementCrosswalkLane != null && replacementCrosswalkLane != sourceCrosswalkLane &&
                    clone.TryGet<NetPieceCrosswalk>(out NetPieceCrosswalk cloneCrosswalk))
                    cloneCrosswalk.m_Lane = replacementCrosswalkLane;
                int lodMeshesChanged = CloneLodMeshes(rule.id, cache, sourcePiece, clone, ref addedPrefab,
                    timing, tramRoadContext);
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
                if (replacementPieceLaneBuffer != null && EntityManager.HasBuffer<NetPieceLane>(cloneEntity))
                {
                    DynamicBuffer<NetPieceLane> cloneLaneBuffer = EntityManager.GetBuffer<NetPieceLane>(cloneEntity);
                    cloneLaneBuffer.Clear();
                    foreach (NetPieceLane lane in replacementPieceLaneBuffer)
                        cloneLaneBuffer.Add(lane);
                }
                m_RuntimePrefabsPendingUpdate = true;
                cache.Pieces[cacheKey] = cloneEntity;
                replacements[pieceEntity] = cloneEntity;
                addedPrefab = true;
                timing.PiecePrefabsCreated++;
                string[] areas = cache.PieceAreas.TryGetValue(cacheKey, out string[] cachedAreas)
                    ? cachedAreas
                    : Array.Empty<string>();
                /* if (!timing.IsRailway) Mod.Log.InfoFormat("Road piece prefab created: source='{0}', area='{1}', sourceUV={2}, replacementUV={3}",
                    sourcePiece.name, areas.Length == 0 ? "none" : string.Join("+", areas),
                    DescribePrefabUv(sourcePiece), DescribePrefabUv(clone)); */
                /* if (!timing.IsRailway) Mod.Log.InfoFormat("Road piece material inventory: source='{0}', prefabId='{1}', area='{2}', sourceUV={3}, sourceSlots=[{4}], replacementSlots=[{5}]",
                    sourcePiece.name, sourcePiece.GetPrefabID(),
                    areas.Length == 0 ? "none" : string.Join("+", areas), DescribePrefabUv(sourcePiece),
                    DescribeRoadPieceTextureSlots(sourcePiece.surfaceAssets),
                    DescribeRoadPieceTextureSlots(clone.surfaceAssets)); */
                bool hasInnerCurb = areas.Contains("inner-curb", StringComparer.Ordinal);
                bool hasTiledSurface = areas.Contains("tiled", StringComparer.Ordinal) ||
                    areas.Contains("tiled-median", StringComparer.Ordinal);
                /* if (hasInnerCurb && hasTiledSurface)
                    Mod.Log.InfoFormat("Tiled and curb texture assignment diagnostic: source='{0}', area='{1}', sourceSlots=[{2}], replacementSlots=[{3}]",
                        sourcePiece.name, string.Join("+", areas),
                        DescribeRoadPieceTextureSlots(sourcePiece.surfaceAssets),
                        DescribeRoadPieceTextureSlots(clone.surfaceAssets)); */
                /* if (sourcePiece.name.StartsWith("Tiled End Piece", StringComparison.OrdinalIgnoreCase))
                    Mod.Log.InfoFormat("Tiled End Piece texture diagnostic: source='{0}', sourceSlots=[{1}], replacementSlots=[{2}]",
                        sourcePiece.name,
                        DescribeRoadPieceTextureSlots(sourcePiece.surfaceAssets),
                        DescribeRoadPieceTextureSlots(clone.surfaceAssets)); */
            }

            return replacements;
        }

        private static bool HasRoadReplacementLaneTexture(NetLaneGeometryPrefab lane)
        {
            return HasTiledTransitionLaneTexture(lane) ||
                HasGravelRutLaneTexture(lane, new HashSet<NetLaneGeometryPrefab>()) ||
                HasBicyclePathLaneTexture(lane, new HashSet<NetLaneGeometryPrefab>());
        }

        private static bool HasBicyclePathLaneTexture(NetLaneGeometryPrefab lane,
            HashSet<NetLaneGeometryPrefab> visited)
        {
            if (lane == null || !visited.Add(lane)) return false;
            foreach (NetLaneMeshInfo mesh in lane.m_Meshes ?? Array.Empty<NetLaneMeshInfo>())
            foreach (SurfaceAsset surface in mesh?.m_Mesh?.surfaceAssets ?? Array.Empty<SurfaceAsset>())
            {
                if (surface == null) continue;
                bool keepRegisteredVTDataLoaded = false;
                bool loaded = false;
                try
                {
                    keepRegisteredVTDataLoaded = SurfaceAssetPropertyLifetime.LoadForRead(surface);
                    loaded = true;
                    if (IsBicyclePathMaterial(surface.GetTemplateMaterial(), surface) || IsTramBaseDecal(surface))
                        return true;
                }
                finally
                {
                    SurfaceAssetPropertyLifetime.ReleaseAfterRead(surface, loaded, keepRegisteredVTDataLoaded);
                }
            }
            if (lane.TryGet<AuxiliaryLanes>(out AuxiliaryLanes auxiliary))
                foreach (AuxiliaryLaneInfo info in auxiliary.m_AuxiliaryLanes ?? Array.Empty<AuxiliaryLaneInfo>())
                    if (info?.m_Lane is NetLaneGeometryPrefab child && HasBicyclePathLaneTexture(child, visited))
                        return true;
            if (lane.TryGet<Game.Prefabs.SecondaryLane>(out Game.Prefabs.SecondaryLane secondary))
            {
                foreach (SecondaryLaneInfo info in secondary.m_LeftLanes ?? Array.Empty<SecondaryLaneInfo>())
                    if (info?.m_Lane is NetLaneGeometryPrefab child && HasBicyclePathLaneTexture(child, visited))
                        return true;
                foreach (SecondaryLaneInfo info in secondary.m_RightLanes ?? Array.Empty<SecondaryLaneInfo>())
                    if (info?.m_Lane is NetLaneGeometryPrefab child && HasBicyclePathLaneTexture(child, visited))
                        return true;
                foreach (SecondaryLaneInfo2 info in secondary.m_CrossingLanes ?? Array.Empty<SecondaryLaneInfo2>())
                    if (info?.m_Lane is NetLaneGeometryPrefab child && HasBicyclePathLaneTexture(child, visited))
                        return true;
            }
            return false;
        }

        private static bool HasGravelRutLaneTexture(NetLaneGeometryPrefab lane,
            HashSet<NetLaneGeometryPrefab> visited)
        {
            if (lane == null || !visited.Add(lane)) return false;
            foreach (NetLaneMeshInfo mesh in lane.m_Meshes ?? Array.Empty<NetLaneMeshInfo>())
            foreach (SurfaceAsset surface in mesh?.m_Mesh?.surfaceAssets ?? Array.Empty<SurfaceAsset>())
            {
                if (surface == null) continue;
                bool keepRegisteredVTDataLoaded = false;
                bool loaded = false;
                try
                {
                    keepRegisteredVTDataLoaded = SurfaceAssetPropertyLifetime.LoadForRead(surface);
                    loaded = true;
                    if (IsDirectRoadMaterial(surface, "ParkDirtLane_BaseColor", "ParkDirtLane_Normal"))
                        return true;
                }
                finally
                {
                    SurfaceAssetPropertyLifetime.ReleaseAfterRead(surface, loaded, keepRegisteredVTDataLoaded);
                }
            }
            if (lane.TryGet<AuxiliaryLanes>(out AuxiliaryLanes auxiliary))
                foreach (AuxiliaryLaneInfo info in auxiliary.m_AuxiliaryLanes ?? Array.Empty<AuxiliaryLaneInfo>())
                    if (info?.m_Lane is NetLaneGeometryPrefab child && HasGravelRutLaneTexture(child, visited))
                        return true;
            if (lane.TryGet<Game.Prefabs.SecondaryLane>(out Game.Prefabs.SecondaryLane secondary))
            {
                foreach (SecondaryLaneInfo info in secondary.m_LeftLanes ?? Array.Empty<SecondaryLaneInfo>())
                    if (info?.m_Lane is NetLaneGeometryPrefab child && HasGravelRutLaneTexture(child, visited))
                        return true;
                foreach (SecondaryLaneInfo info in secondary.m_RightLanes ?? Array.Empty<SecondaryLaneInfo>())
                    if (info?.m_Lane is NetLaneGeometryPrefab child && HasGravelRutLaneTexture(child, visited))
                        return true;
                foreach (SecondaryLaneInfo2 info in secondary.m_CrossingLanes ?? Array.Empty<SecondaryLaneInfo2>())
                    if (info?.m_Lane is NetLaneGeometryPrefab child && HasGravelRutLaneTexture(child, visited))
                        return true;
            }
            return false;
        }

        private static bool HasTiledTransitionLaneTexture(NetLaneGeometryPrefab lane)
        {
            return HasTiledTransitionLaneTexture(lane, new HashSet<NetLaneGeometryPrefab>());
        }

        private static bool HasTiledTransitionLaneTexture(NetLaneGeometryPrefab lane,
            HashSet<NetLaneGeometryPrefab> visited)
        {
            if (lane == null || !visited.Add(lane)) return false;
            foreach (NetLaneMeshInfo mesh in lane.m_Meshes ?? Array.Empty<NetLaneMeshInfo>())
            foreach (SurfaceAsset surface in mesh?.m_Mesh?.surfaceAssets ?? Array.Empty<SurfaceAsset>())
            {
                if (surface == null) continue;
                bool keepRegisteredVTDataLoaded = false;
                bool loaded = false;
                try
                {
                    keepRegisteredVTDataLoaded = SurfaceAssetPropertyLifetime.LoadForRead(surface);
                    loaded = true;
                    if (HasTiledTransitionAtlasTexture(surface)) return true;
                }
                finally { SurfaceAssetPropertyLifetime.ReleaseAfterRead(surface, loaded, keepRegisteredVTDataLoaded); }
            }
            if (lane.TryGet<AuxiliaryLanes>(out AuxiliaryLanes auxiliary))
                foreach (AuxiliaryLaneInfo info in auxiliary.m_AuxiliaryLanes ?? Array.Empty<AuxiliaryLaneInfo>())
                    if (info?.m_Lane is NetLaneGeometryPrefab child && HasTiledTransitionLaneTexture(child, visited))
                        return true;
            if (lane.TryGet<Game.Prefabs.SecondaryLane>(out Game.Prefabs.SecondaryLane secondary))
            {
                foreach (SecondaryLaneInfo info in secondary.m_LeftLanes ?? Array.Empty<SecondaryLaneInfo>())
                    if (info?.m_Lane is NetLaneGeometryPrefab child && HasTiledTransitionLaneTexture(child, visited))
                        return true;
                foreach (SecondaryLaneInfo info in secondary.m_RightLanes ?? Array.Empty<SecondaryLaneInfo>())
                    if (info?.m_Lane is NetLaneGeometryPrefab child && HasTiledTransitionLaneTexture(child, visited))
                        return true;
                foreach (SecondaryLaneInfo2 info in secondary.m_CrossingLanes ?? Array.Empty<SecondaryLaneInfo2>())
                    if (info?.m_Lane is NetLaneGeometryPrefab child && HasTiledTransitionLaneTexture(child, visited))
                        return true;
            }
            return false;
        }

        private NetLaneGeometryPrefab GetOrCreateReplacementCrosswalkLane(int ruleId, RulePrefabCache cache,
            NetLaneGeometryPrefab source, ref bool addedPrefab, ReplacementTiming timing)
        {
            if (source == null) return null;
            bool candidateHasRoadReplacementTexture = HasRoadReplacementLaneTexture(source);
            /* Mod.Log.InfoFormat("Highway bike lane diagnostic: rule={0}, lane='{1}', prefabId='{2}', meshes=[{3}]",
                    ruleId, source.name, source.GetPrefabID(),
                    string.Join(", ", (source.m_Meshes ?? Array.Empty<NetLaneMeshInfo>())
                        .Select(info => info?.m_Mesh?.name ?? "<none>"))); */
            string cacheKey = source.GetPrefabID().ToString();
            if (cache.CrosswalkLanes.TryGetValue(cacheKey, out NetLaneGeometryPrefab cached) && cached != null)
            {
                if (m_PrefabSystem.TryGetEntity(source, out Entity cachedSourceEntity) &&
                    m_PrefabSystem.TryGetEntity(cached, out Entity cachedEntity))
                {
                    cache.TransitionLanePrefabs[cachedSourceEntity] = cachedEntity;
                    if (HasTiledTransitionLaneTexture(source) ||
                        HasBicyclePathLaneTexture(source, new HashSet<NetLaneGeometryPrefab>()))
                        cache.TiledTransitionLaneSources.Add(cachedSourceEntity);
                }
                return cached;
            }

            NetLaneMeshInfo[] sourceMeshes = source.m_Meshes ?? Array.Empty<NetLaneMeshInfo>();
            var replacementMeshes = new NetLaneMeshInfo[sourceMeshes.Length];
            bool changed = false;
            for (int index = 0; index < sourceMeshes.Length; index++)
            {
                NetLaneMeshInfo sourceInfo = sourceMeshes[index];
                if (sourceInfo == null) continue;
                /* if (!timing.IsRailway) Mod.Log.InfoFormat("Road crosswalk lane mesh candidate: lane='{0}', mesh='{1}', uvRegions={2}, slots=[{3}]",
                    source.name, sourceInfo.m_Mesh?.name ?? "<null>",
                    DescribeTiledTransitionUvRegions(sourceInfo.m_Mesh),
                    DescribeRoadPieceTextureSlots(sourceInfo.m_Mesh?.surfaceAssets)); */
                RenderPrefab replacementMesh = sourceInfo.m_Mesh == null ? null :
                    GetOrCreateReplacementLodPrefab(ruleId, cache, sourceInfo.m_Mesh, ref addedPrefab, timing);
                /* if (!timing.IsRailway) Mod.Log.InfoFormat("Road crosswalk lane mesh result: lane='{0}', source='{1}', replacement='{2}', changed={3}",
                    source.name, sourceInfo.m_Mesh?.name ?? "<null>", replacementMesh?.name ?? "<null>",
                    replacementMesh != null && replacementMesh != sourceInfo.m_Mesh); */
                replacementMeshes[index] = new NetLaneMeshInfo
                {
                    m_Mesh = replacementMesh ?? sourceInfo.m_Mesh,
                    m_RequireSafe = sourceInfo.m_RequireSafe,
                    m_RequireLevelCrossing = sourceInfo.m_RequireLevelCrossing,
                    m_RequireEditor = sourceInfo.m_RequireEditor,
                    m_RequireTrackCrossing = sourceInfo.m_RequireTrackCrossing,
                    m_RequireClear = sourceInfo.m_RequireClear,
                    m_RequireLeftHandTraffic = sourceInfo.m_RequireLeftHandTraffic,
                    m_RequireRightHandTraffic = sourceInfo.m_RequireRightHandTraffic,
                };
                changed |= replacementMesh != null && replacementMesh != sourceInfo.m_Mesh;
            }
            AuxiliaryLaneInfo[] replacementAuxiliaryLanes = null;
            if (source.TryGet<AuxiliaryLanes>(out AuxiliaryLanes sourceAuxiliary) && sourceAuxiliary.m_AuxiliaryLanes != null)
            {
                replacementAuxiliaryLanes = new AuxiliaryLaneInfo[sourceAuxiliary.m_AuxiliaryLanes.Length];
                for (int index = 0; index < replacementAuxiliaryLanes.Length; index++)
                {
                    AuxiliaryLaneInfo info = sourceAuxiliary.m_AuxiliaryLanes[index];
                    if (info == null) continue;
                    NetLanePrefab replacementLane = info.m_Lane;
                    if (info.m_Lane is NetLaneGeometryPrefab child && child != source && HasRoadReplacementLaneTexture(child))
                    {
                        NetLaneGeometryPrefab replacement = GetOrCreateReplacementCrosswalkLane(ruleId, cache, child, ref addedPrefab, timing);
                        if (replacement != null && replacement != child)
                        {
                            replacementLane = replacement;
                            changed = true;
                            /* if (!timing.IsRailway) Mod.Log.InfoFormat("Road auxiliary transition lane replacement: parent='{0}', source='{1}', replacement='{2}'",
                                source.name, child.name, replacement.name); */
                        }
                    }
                    replacementAuxiliaryLanes[index] = new AuxiliaryLaneInfo
                    {
                        m_Lane = replacementLane, m_Position = info.m_Position, m_RequireAll = info.m_RequireAll,
                        m_RequireAny = info.m_RequireAny, m_RequireNone = info.m_RequireNone,
                        m_Spacing = info.m_Spacing, m_EvenSpacing = info.m_EvenSpacing, m_FindAnchor = info.m_FindAnchor,
                    };
                }
            }
            SecondaryLaneInfo[] replacementLeftLanes = null;
            SecondaryLaneInfo[] replacementRightLanes = null;
            SecondaryLaneInfo2[] replacementCrossingLanes = null;
            if (source.TryGet<Game.Prefabs.SecondaryLane>(out Game.Prefabs.SecondaryLane sourceSecondary))
            {
                replacementLeftLanes = ReplaceSecondaryLaneInfos(ruleId, cache, source, sourceSecondary.m_LeftLanes,
                    ref addedPrefab, timing, ref changed);
                replacementRightLanes = ReplaceSecondaryLaneInfos(ruleId, cache, source, sourceSecondary.m_RightLanes,
                    ref addedPrefab, timing, ref changed);
                replacementCrossingLanes = ReplaceSecondaryLaneInfos(ruleId, cache, source, sourceSecondary.m_CrossingLanes,
                    ref addedPrefab, timing, ref changed);
            }
            if (!changed)
            {
                cache.CrosswalkLanes[cacheKey] = source;
                if (candidateHasRoadReplacementTexture)
                    /* Mod.Log.WarnFormat("Road material lane had no replacement mesh: ruleId={0}, source='{1}', prefabId={2}",
                        ruleId, source.name, cacheKey); */ { }
                return source;
            }

            Stopwatch cloneTimer = Stopwatch.StartNew();
            NetLaneGeometryPrefab clone = ClonePrefabWithoutUiObject(source,
                BuildReplacementPrefabName(source.name, ruleId, cache, "NetLaneGeometryPrefab", cacheKey), timing);
            cloneTimer.Stop();
            timing.PrefabCloneMilliseconds += cloneTimer.Elapsed.TotalMilliseconds;
            clone.m_Meshes = replacementMeshes;
            if (replacementAuxiliaryLanes != null && clone.TryGet<AuxiliaryLanes>(out AuxiliaryLanes cloneAuxiliary))
                cloneAuxiliary.m_AuxiliaryLanes = replacementAuxiliaryLanes;
            if (clone.TryGet<Game.Prefabs.SecondaryLane>(out Game.Prefabs.SecondaryLane cloneSecondary))
            {
                if (replacementLeftLanes != null) cloneSecondary.m_LeftLanes = replacementLeftLanes;
                if (replacementRightLanes != null) cloneSecondary.m_RightLanes = replacementRightLanes;
                if (replacementCrossingLanes != null) cloneSecondary.m_CrossingLanes = replacementCrossingLanes;
            }
            clone.Remove<UIObject>();

            Stopwatch addPrefabTimer = Stopwatch.StartNew();
            bool added = m_PrefabSystem.AddPrefab(clone);
            addPrefabTimer.Stop();
            timing.PrefabRegistrationMilliseconds += addPrefabTimer.Elapsed.TotalMilliseconds;
            if (!added)
            {
                UnityEngine.Object.Destroy(clone);
                return source;
            }

            Entity cloneEntity = m_PrefabSystem.GetEntity(clone);
            if (cloneEntity == Entity.Null || !EntityManager.Exists(cloneEntity)) return source;
            cache.RegisteredPrefabs.Add(clone);
            cache.PrefabEntities[clone] = cloneEntity;
            cache.CrosswalkLanes[cacheKey] = clone;
            if (m_PrefabSystem.TryGetEntity(source, out Entity originalSourceEntity))
            {
                cache.TransitionLanePrefabs[originalSourceEntity] = cloneEntity;
                if (HasTiledTransitionLaneTexture(source) ||
                    HasBicyclePathLaneTexture(source, new HashSet<NetLaneGeometryPrefab>()))
                    cache.TiledTransitionLaneSources.Add(originalSourceEntity);
                /* Mod.Log.InfoFormat("Road material lane prefab created: ruleId={0}, source='{1}', sourceEntity={2}, replacement='{3}', replacementEntity={4}, meshes={5}",
                    ruleId, source.name, originalSourceEntity, clone.name, cloneEntity,
                    replacementMeshes.Count(mesh => mesh?.m_Mesh != null)); */
            }
            else
            {
                /* Mod.Log.WarnFormat("Road material lane prefab has no source entity mapping: ruleId={0}, source='{1}', replacement='{2}', replacementEntity={3}",
                    ruleId, source.name, clone.name, cloneEntity); */
            }
            m_RuntimePrefabsPendingUpdate = true;
            addedPrefab = true;
            /* if (!timing.IsRailway) Mod.Log.InfoFormat("Road crosswalk lane prefab created: source='{0}', replacement='{1}', meshes={2}",
                source.name, clone.name, replacementMeshes.Count(mesh => mesh?.m_Mesh != null)); */
            return clone;
        }

        private SecondaryLaneInfo[] ReplaceSecondaryLaneInfos(int ruleId, RulePrefabCache cache,
            NetLaneGeometryPrefab parent, SecondaryLaneInfo[] sourceInfos, ref bool addedPrefab,
            ReplacementTiming timing, ref bool changed)
        {
            if (sourceInfos == null) return null;
            var result = new SecondaryLaneInfo[sourceInfos.Length];
            for (int index = 0; index < sourceInfos.Length; index++)
            {
                SecondaryLaneInfo info = sourceInfos[index];
                if (info == null) continue;
                NetLanePrefab replacementLane = info.m_Lane;
                    if (info.m_Lane is NetLaneGeometryPrefab child && child != parent && HasRoadReplacementLaneTexture(child))
                {
                    NetLaneGeometryPrefab replacement = GetOrCreateReplacementCrosswalkLane(
                        ruleId, cache, child, ref addedPrefab, timing);
                    if (replacement != null && replacement != child)
                    {
                        replacementLane = replacement;
                        changed = true;
                        /* if (!timing.IsRailway) Mod.Log.InfoFormat("Road secondary transition lane replacement: parent='{0}', side='left/right', source='{1}', replacement='{2}'",
                            parent.name, child.name, replacement.name); */
                    }
                }
                result[index] = new SecondaryLaneInfo
                {
                    m_Lane = replacementLane,
                    m_RequireSafe = info.m_RequireSafe,
                    m_RequireUnsafe = info.m_RequireUnsafe,
                    m_RequireSingle = info.m_RequireSingle,
                    m_RequireMultiple = info.m_RequireMultiple,
                    m_RequireAllowPassing = info.m_RequireAllowPassing,
                    m_RequireForbidPassing = info.m_RequireForbidPassing,
                    m_RequireMerge = info.m_RequireMerge,
                    m_RequireContinue = info.m_RequireContinue,
                    m_RequireSafeMaster = info.m_RequireSafeMaster,
                    m_RequireRoundabout = info.m_RequireRoundabout,
                    m_RequireNotRoundabout = info.m_RequireNotRoundabout,
                };
            }
            return result;
        }

        private SecondaryLaneInfo2[] ReplaceSecondaryLaneInfos(int ruleId, RulePrefabCache cache,
            NetLaneGeometryPrefab parent, SecondaryLaneInfo2[] sourceInfos, ref bool addedPrefab,
            ReplacementTiming timing, ref bool changed)
        {
            if (sourceInfos == null) return null;
            var result = new SecondaryLaneInfo2[sourceInfos.Length];
            for (int index = 0; index < sourceInfos.Length; index++)
            {
                SecondaryLaneInfo2 info = sourceInfos[index];
                if (info == null) continue;
                NetLanePrefab replacementLane = info.m_Lane;
                if (info.m_Lane is NetLaneGeometryPrefab child && child != parent && HasRoadReplacementLaneTexture(child))
                {
                    NetLaneGeometryPrefab replacement = GetOrCreateReplacementCrosswalkLane(
                        ruleId, cache, child, ref addedPrefab, timing);
                    if (replacement != null && replacement != child)
                    {
                        replacementLane = replacement;
                        changed = true;
                        /* if (!timing.IsRailway) Mod.Log.InfoFormat("Road secondary transition lane replacement: parent='{0}', side='crossing', source='{1}', replacement='{2}'",
                            parent.name, child.name, replacement.name); */
                    }
                }
                result[index] = new SecondaryLaneInfo2
                {
                    m_Lane = replacementLane,
                    m_RequireStop = info.m_RequireStop,
                    m_RequireYield = info.m_RequireYield,
                    m_RequirePavement = info.m_RequirePavement,
                    m_RequireContinue = info.m_RequireContinue,
                };
            }
            return result;
        }

        private int CloneLodMeshes(int ruleId, RulePrefabCache cache, RenderPrefab source, RenderPrefab clone,
            ref bool addedPrefab, ReplacementTiming timing, bool tramRoadContext = false)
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
                    ref addedPrefab, timing, tramRoadContext);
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

        private static string DescribeTiledTransitionUvRegions(RenderPrefab prefab)
        {
            GeometryAsset geometry = prefab?.geometryAsset;
            if (geometry == null) return "<no geometry>";
            int transitionTriangles = 0;
            int medianEndTriangles = 0;
            bool hasUv = false;
            float minU = float.PositiveInfinity;
            float maxU = float.NegativeInfinity;
            try
            {
                Mesh[] meshes = geometry.ObtainMeshes();
                if (meshes == null) return "<no meshes>";
                var uv = new List<Vector2>();
                foreach (Mesh mesh in meshes)
                {
                    if (mesh == null) continue;
                    uv.Clear();
                    mesh.GetUVs(0, uv);
                    foreach (Vector2 coordinate in uv)
                    {
                        minU = Mathf.Min(minU, coordinate.x);
                        maxU = Mathf.Max(maxU, coordinate.x);
                        hasUv = true;
                    }
                    int[] triangles = mesh.triangles;
                    for (int index = 0; index + 2 < triangles.Length; index += 3)
                    {
                        int a = triangles[index];
                        int b = triangles[index + 1];
                        int c = triangles[index + 2];
                        if (a >= uv.Count || b >= uv.Count || c >= uv.Count) continue;
                        float triangleMin = Mathf.Min(uv[a].x, uv[b].x, uv[c].x);
                        float triangleMax = Mathf.Max(uv[a].x, uv[b].x, uv[c].x);
                        foreach (RoadAtlasRegion region in RoadAtlasRegions.TiledTransitionAtlas)
                        {
                            float regionMin = region.AtlasLeft / (float)RoadAtlasRegions.TiledRoadTransitionAtlasWidth;
                            float regionMax = region.AtlasRight / (float)RoadAtlasRegions.TiledRoadTransitionAtlasWidth;
                            if (triangleMax < regionMin || triangleMin >= regionMax) continue;
                            if (region.Id == "tiled-transition-roadway") transitionTriangles++;
                            else if (region.Id == "tiled-transition-median-end") medianEndTriangles++;
                        }
                    }
                }
                return hasUv
                    ? string.Format(CultureInfo.InvariantCulture,
                        "u={0:F5}..{1:F5},transitionTriangles={2},medianEndTriangles={3}",
                        minU, maxU, transitionTriangles, medianEndTriangles)
                    : "<no UV0>";
            }
            catch (Exception exception)
            {
                return "<error:" + exception.GetType().Name + ">";
            }
            finally
            {
                geometry.ReleaseMeshes();
            }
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
                    int[] triangles = mesh.triangles;
                    for (int triangleIndex = 0; triangleIndex + 2 < triangles.Length; triangleIndex += 3)
                    {
                        int first = triangles[triangleIndex];
                        int second = triangles[triangleIndex + 1];
                        int third = triangles[triangleIndex + 2];
                        if (first >= uv.Count || second >= uv.Count || third >= uv.Count) continue;

                        float minU = Mathf.Min(uv[first].x, uv[second].x, uv[third].x);
                        float maxU = Mathf.Max(uv[first].x, uv[second].x, uv[third].x);
                        foreach (RoadAtlasRegion region in RoadAtlasRegions.RoadEu.Concat(RoadAtlasRegions.TiledRoadAtlas))
                        {
                            if (region.IsStandaloneMaterialRegion) continue;
                            int atlasWidth = RoadAtlasRegions.TiledRoadAtlas.Contains(region)
                                ? RoadAtlasRegions.TiledRoadAtlasWidth
                                : RoadAtlasRegions.AtlasWidth;
                            if (!TriangleUvRangeOverlapsRegion(minU, maxU, region, atlasWidth)) continue;
                            if (region.Id == "roadway" || region.Id == "sidewalk" ||
                                region.Id == "inner-curb" || region.Id == "outer-curb" || region.Id == "median")
                                regions.Add(region.Id);
                            else if (RoadAtlasRegions.TiledRoadAtlas.Contains(region))
                                regions.Add(region.Id);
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

        private static bool TriangleUvRangeOverlapsRegion(float minU, float maxU, RoadAtlasRegion region,
            int atlasWidth)
        {
            float regionMin = (float)region.AtlasLeft / atlasWidth;
            float regionMax = (float)region.AtlasRight / atlasWidth;
            return maxU >= regionMin && minU < regionMax;
        }

        private const string RoadSurfaceShaderName = "BH/NetCompositionMeshLitShader";

        private RenderPrefab GetOrCreateReplacementLodPrefab(int ruleId, RulePrefabCache cache, RenderPrefab source,
            ref bool addedPrefab, ReplacementTiming timing, bool tramRoadContext = false)
        {
            string cacheKey = source.GetPrefabID().ToString() + (tramRoadContext ? "|tram-road" : "");
            if (cache.LodPrefabs.TryGetValue(cacheKey, out RenderPrefab cached) && cached != null)
                return cached;

            SurfaceAsset[] clonedMaterials = ClonePieceMaterials(ruleId, cache, source, tramRoadContext);
            Stopwatch cloneTimer = Stopwatch.StartNew();
            var clone = ClonePrefabWithoutUiObject(source, BuildReplacementPrefabName(
                source.name, ruleId, cache, "RenderPrefab", cacheKey), timing);
            cloneTimer.Stop();
            timing.PrefabCloneMilliseconds += cloneTimer.Elapsed.TotalMilliseconds;
            CopyRenderGeometry(source, clone);
            bool changed = clonedMaterials != null;
            if (changed) clone.surfaceAssets = clonedMaterials;

            int nestedChanged = CloneLodMeshes(ruleId, cache, source, clone, ref addedPrefab,
                timing, tramRoadContext);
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
                Type runtimeReplacementType = GetRuntimeReplacementPrefabType(source);
                T clone = (T)ScriptableObject.CreateInstance(runtimeReplacementType);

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
                    if (component is ObsoleteIdentifiers)
                    {
                        // Runtime replacement prefabs have their own IDs and
                        // must not claim the source prefab's legacy aliases.
                        continue;
                    }

                    if (IsRoadBuilderComponent(component.GetType()))
                    {
                        // Runtime replacement prefabs are implementation details,
                        // not Road Builder content. Copying any Road Builder
                        // component makes replacement sections discoverable as
                        // custom sections and can leave Road Builder with invalid
                        // lane/configuration references.
                        continue;
                    }

                    ComponentBase componentClone = CloneRoadBuilderComponent(component);
                    componentClone.name = component.name;
                    componentClone.prefab = clone;
                    clone.components.Add(componentClone);
                }
                return clone;
            }
            finally
            {
                if (uiIndex >= 0 && uiObject != null)
                    source.components.Insert(uiIndex, uiObject);
            }
        }

        private static ComponentBase CloneRoadBuilderComponent(ComponentBase source)
        {
            if (source == null) return null;
            if (!IsRoadBuilderComponent(source.GetType()))
                return UnityEngine.Object.Instantiate(source);

            // RoadBuilderLaneInfo contains RoadCategory, an external ulong enum.
            // Unity's object serializer does not support this enum and emits
            // "Unsupported enum type" while cloning the component. Copy the
            // managed fields directly so the Road Builder configuration remains
            // intact without passing through JsonUtility/Unity serialization.
            Type componentType = source.GetType();
            ComponentBase clone = (ComponentBase)ScriptableObject.CreateInstance(componentType);
            for (Type type = componentType;
                 type != null && type != typeof(UnityEngine.Object);
                 type = type.BaseType)
            {
                foreach (FieldInfo field in type.GetFields(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (field.IsStatic || field.IsNotSerialized || field.IsInitOnly)
                        continue;

                    object value = field.GetValue(source);
                    if (value is Array array)
                        value = array.Clone();
                    field.SetValue(clone, value);
                }
            }

            return clone;
        }

        private static bool IsRoadBuilderComponent(Type componentType)
        {
            return componentType != null &&
                (componentType.FullName?.StartsWith("RoadBuilder.", StringComparison.Ordinal) ?? false);
        }

        private static Type GetRuntimeReplacementPrefabType(PrefabBase source)
        {
            Type prefabType = source.GetType();
            while (HasRoadBuilderNetworkBuilderPrefabInterface(prefabType) &&
                prefabType.BaseType != null &&
                typeof(PrefabBase).IsAssignableFrom(prefabType.BaseType))
            {
                prefabType = prefabType.BaseType;
            }

            return prefabType;
        }

        private static bool HasRoadBuilderNetworkBuilderPrefabInterface(Type prefabType)
        {
            return prefabType.GetInterfaces().Any(interfaceType =>
                string.Equals(interfaceType.FullName, RoadBuilderNetworkBuilderPrefabInterfaceName,
                    StringComparison.Ordinal));
        }

        /// <summary>
        /// The game recomputes NetGeometryData.m_SurfaceType for every prefab that carries
        /// NetGeometryData (NetSurfaceInitializeSystem.UpdateSurfaceTypes -> FindSurfaceType).
        /// For a stock road it resolves the surface by scanning the surface pieces' asset GUIDs
        /// against the registry built from NetSurfacePrefab.m_Surfaces. Replacement pieces carry
        /// mod-owned SurfaceAsset GUIDs that are absent from that registry, so the scan returns
        /// Entity.Null, the clone's m_SurfaceType becomes null, and junction composition
        /// (SurfaceConnectionResolver.GetWinner / CalculateCrossRoles) can no longer see the road
        /// arm. An adjacent Pedestrian Street then loses its CrossRole.Side, so
        /// CompositionSelectSystem skips RemoveNeighbourPaving and the road's sidewalk bleeds into
        /// the pedestrian node.
        ///
        /// FindSurfaceType has a fast path: when the prefab declares a NetSurface component it
        /// returns that surface directly and never runs the GUID scan. Attach that component so the
        /// replacement keeps a surface type. It must not point at the source NetSurfacePrefab,
        /// though: at a junction between two different surfaces (asphalt road meeting a gravel road)
        /// the game blends the losing arm's node slice toward the winning arm's surface by copying
        /// the winner NetSurfacePrefab.m_Surfaces[0] world-space textures into the slice
        /// (CompositionRenderer.AddSurfaceBlend). Pointing at the source prefab would inject the
        /// original, un-replaced textures and undo the replacement over the blend region. Instead
        /// attach a replacement NetSurfacePrefab whose m_Surfaces[0] is the replaced SurfaceAsset, so
        /// the blend injects the replaced textures. When both arms share a surface the game skips the
        /// blend entirely, so this only matters for mixed junctions.
        /// </summary>
        private void TryAttachReplacementSurfaceType(int ruleId, RulePrefabCache cache,
            NetGeometryPrefab clone, NetGeometryPrefab source, ReplacementTiming timing)
        {
            if (clone == null || source == null || cache == null)
                return;

            if (!m_PrefabSystem.TryGetEntity(source, out Entity sourceEntity) || !EntityManager.Exists(sourceEntity))
                return;

            if (!EntityManager.HasComponent<NetGeometryData>(sourceEntity))
                return;

            Entity sourceSurfaceType = EntityManager.GetComponentData<NetGeometryData>(sourceEntity).m_SurfaceType;
            if (sourceSurfaceType == Entity.Null)
                return;

            if (!m_PrefabSystem.TryGetPrefab<NetSurfacePrefab>(sourceSurfaceType, out NetSurfacePrefab surfacePrefab) ||
                surfacePrefab == null)
                return;

            NetSurfacePrefab replacementSurfacePrefab =
                GetOrCreateReplacementSurfacePrefab(ruleId, cache, surfacePrefab, timing);

            NetSurface netSurface = clone.AddOrGetComponent<NetSurface>();
            netSurface.m_Surface = replacementSurfacePrefab ?? surfacePrefab;
        }

        /// <summary>
        /// Builds (once per source surface prefab) a NetSurfacePrefab clone whose m_Surfaces[0] is
        /// the mod's replaced SurfaceAsset for the source surface. The game only reads
        /// m_Surfaces[0] when blending a losing junction arm toward this surface, so replacing just
        /// that entry makes the blend inject replaced textures. Returns null when the source surface
        /// is not a replaceable road surface (or the replacement could not be built), in which case
        /// the caller keeps the original surface prefab.
        /// </summary>
        private NetSurfacePrefab GetOrCreateReplacementSurfacePrefab(int ruleId, RulePrefabCache cache,
            NetSurfacePrefab source, ReplacementTiming timing)
        {
            if (source == null)
                return null;

            string cacheKey = source.GetPrefabID().ToString();
            if (cache.SurfacePrefabs.TryGetValue(cacheKey, out NetSurfacePrefab cachedSurfacePrefab) &&
                cachedSurfacePrefab != null)
                return cachedSurfacePrefab;

            SurfaceAsset sourceSurfaceAsset = source.m_Surfaces != null && source.m_Surfaces.Length > 0
                ? source.m_Surfaces[0]
                : null;
            if (sourceSurfaceAsset == null)
                return null;

            List<string> regionIds = GetRoadTextureRegions(null, 0, sourceSurfaceAsset, false, null, false);
            if (regionIds == null || regionIds.Count == 0)
                return null;

            SurfaceAsset replacementSurfaceAsset =
                GetOrCreateReplacementMaterial(ruleId, cache, sourceSurfaceAsset, regionIds);
            if (replacementSurfaceAsset == null || replacementSurfaceAsset == sourceSurfaceAsset)
                return null;

            string cloneName = BuildReplacementPrefabName(source.name, ruleId, cache, "NetSurfacePrefab", cacheKey);
            Stopwatch cloneTimer = Stopwatch.StartNew();
            NetSurfacePrefab cloneSurfacePrefab = ClonePrefabWithoutUiObject(source, cloneName, timing);
            cloneTimer.Stop();
            timing.PrefabCloneMilliseconds += cloneTimer.Elapsed.TotalMilliseconds;
            if (cloneSurfacePrefab == null)
                return null;

            cloneSurfacePrefab.m_Surfaces = new[] { new AssetReference<SurfaceAsset>(replacementSurfaceAsset.id) };
            // The JSON clone round-trip does not reliably restore references to
            // other prefabs, so copy the connection and override links straight
            // from the source. They point at shared, already-registered prefabs
            // and keep the replacement's junction connection behaviour identical
            // to the surface it replaces; only m_Surfaces[0] differs.
            cloneSurfacePrefab.m_Connection = source.m_Connection;
            cloneSurfacePrefab.m_Overrides = source.m_Overrides;
            MarkRuntimeReplacementAsDeleted(cloneSurfacePrefab);

            bool added = m_PrefabSystem.AddPrefab(cloneSurfacePrefab);
            if (!added)
            {
                UnityEngine.Object.Destroy(cloneSurfacePrefab);
                return null;
            }

            Entity cloneEntity = m_PrefabSystem.GetEntity(cloneSurfacePrefab);
            cache.SurfacePrefabs[cacheKey] = cloneSurfacePrefab;
            cache.RegisteredPrefabs.Add(cloneSurfacePrefab);
            cache.PrefabEntities[cloneSurfacePrefab] = cloneEntity;
            m_RuntimePrefabsPendingUpdate = true;
            return cloneSurfacePrefab;
        }

        private static void MarkRuntimeReplacementAsDeleted(PrefabBase clone)
        {
            if (clone == null) return;
            try
            {
                PropertyInfo deletedProperty = clone.GetType().GetProperty(
                    "Deleted", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (deletedProperty?.CanWrite == true && deletedProperty.PropertyType == typeof(bool))
                    deletedProperty.SetValue(clone, true);
            }
            catch (Exception)
            {
                /* Runtime Road Builder metadata is optional for built-in prefabs. */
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
            {
                cache.PreparedSourceRoads.Add(cacheKey);
                return cached;
            }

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
            {
                // This source was examined and has no matching replacement
                // pieces. Remember that result so a later Replace only applies
                // the already prepared cache instead of rebuilding it.
                cache.PreparedSourceRoads.Add(cacheKey);
                return source;
            }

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
            clone.m_Sections = replacementSections;
            clone.Remove<UIObject>();
            MarkRuntimeReplacementAsDeleted(clone);
            TryAttachReplacementSurfaceType(ruleId, cache, clone, source, timing);
            Stopwatch addPrefabTimer = Stopwatch.StartNew();
            SetDiagnosticDetail("Prep: road registration");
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
            cache.PreparedSourceRoads.Add(cacheKey);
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
            clone.m_Pieces = replacementPiecesInfo;
            clone.m_SubSections = replacementSubSections;
            clone.Remove<UIObject>();
            Stopwatch addPrefabTimer = Stopwatch.StartNew();
            SetDiagnosticDetail("Prep: section registration");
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

        private SurfaceAsset[] ClonePieceMaterials(int ruleId, RulePrefabCache cache, RenderPrefab sourcePiece,
            bool tramRoadContext = false)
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
                List<string> regionIds = GetRoadTextureRegions(sourcePiece, index, source, hasUvRegions, uvRegions, tramRoadContext);
                /* Diagnostic geometry inspection disabled after validating bike-lane tiling. */
                if (regionIds.Count == 0) continue;
                LogRoadAtlasUvLayout(sourcePiece, index, source, regionIds);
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

        private static void LogHighwayBikeGeometry(int ruleId, RenderPrefab piece, int slot, SurfaceAsset surface)
        {
            bool keepRegisteredVTDataLoaded = false;
            bool loaded = false;
            GeometryAsset geometry = piece.geometryAsset;
            bool meshesObtained = false;
            try
            {
                keepRegisteredVTDataLoaded = SurfaceAssetPropertyLifetime.LoadForRead(surface);
                loaded = true;
                Material material = surface.GetTemplateMaterial();
                string maps = string.Join(", ", (surface.textures ?? new Dictionary<string, TextureAsset>())
                    .Select(entry => entry.Key + "=" + (entry.Value?.name ?? "<none>")));
                string scales = material == null ? "<no material>" : string.Join(", ",
                    new[] { "_BaseColorMap", "_NormalMap", "_MaskMap", "_WorldspaceAlbedo", "_WorldspaceNormalMap", "_WorldspaceMaskMap" }
                    .Where(property => material.HasProperty(property))
                    .Select(property => property + "=" + material.GetTextureScale(property)));
                /* Mod.Log.InfoFormat("Highway bike material diagnostic: rule={0}, prefab='{1}', prefabId='{2}', slot={3}, surface='{4}', material='{5}', shader='{6}', maps=[{7}], scales=[{8}]",
                    ruleId, piece.name, piece.GetPrefabID(), slot, surface.name, material?.name ?? "<none>",
                    material?.shader?.name ?? "<none>", maps, scales); */ { }
                if (geometry == null)
                {
                    /* Mod.Log.WarnFormat("Highway bike geometry diagnostic: rule={0}, prefab='{1}', geometry missing", ruleId, piece.name); */ { }
                    return;
                }
                Mesh[] meshes = geometry.ObtainMeshes();
                meshesObtained = true;
                foreach (Mesh mesh in meshes ?? Array.Empty<Mesh>())
                {
                    if (mesh == null) continue;
                    var vertices = new List<Vector3>();
                    var uv = new List<Vector2>();
                    mesh.GetVertices(vertices);
                    mesh.GetUVs(0, uv);
                    int[] triangles = slot < mesh.subMeshCount ? mesh.GetTriangles(slot) : Array.Empty<int>();
                    var samples = new List<string>();
                    var horizontalSpans = new HashSet<string>(StringComparer.Ordinal);
                    for (int i = 0; i + 2 < triangles.Length; i += 3)
                    {
                        int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
                        if (a >= vertices.Count || b >= vertices.Count || c >= vertices.Count ||
                            a >= uv.Count || b >= uv.Count || c >= uv.Count) continue;
                        Vector3 normal = Vector3.Cross(vertices[b] - vertices[a], vertices[c] - vertices[a]);
                        if (normal.sqrMagnitude < 0.000001f || Mathf.Abs(normal.normalized.y) < 0.9f) continue;
                        float minX = Mathf.Min(vertices[a].x, vertices[b].x, vertices[c].x);
                        float maxX = Mathf.Max(vertices[a].x, vertices[b].x, vertices[c].x);
                        float minU = Mathf.Min(uv[a].x, uv[b].x, uv[c].x);
                        float maxU = Mathf.Max(uv[a].x, uv[b].x, uv[c].x);
                        horizontalSpans.Add(string.Format(CultureInfo.InvariantCulture,
                            "x={0:F3}..{1:F3}, y={2:F3}..{3:F3}, u={4:F5}..{5:F5}",
                            minX, maxX, Mathf.Min(vertices[a].y, vertices[b].y, vertices[c].y),
                            Mathf.Max(vertices[a].y, vertices[b].y, vertices[c].y), minU, maxU));
                    }
                    if (horizontalSpans.Count > 0)
                        /* Mod.Log.InfoFormat("Highway bike horizontal UV spans: rule={0}, prefab='{1}', mesh='{2}', slot={3}, spans=[{4}]",
                            ruleId, piece.name, mesh.name, slot, string.Join("; ", horizontalSpans.OrderBy(span => span, StringComparer.Ordinal))); */ { }
                    for (int i = 0; i + 2 < triangles.Length && samples.Count < 4; i += 3)
                    {
                        int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
                        if (a >= vertices.Count || b >= vertices.Count || c >= vertices.Count ||
                            a >= uv.Count || b >= uv.Count || c >= uv.Count) continue;
                        Vector2 ab = uv[b] - uv[a], ac = uv[c] - uv[a];
                        float determinant = ab.x * ac.y - ab.y * ac.x;
                        if (Mathf.Abs(determinant) < 0.000001f) continue;
                        Vector3 pb = vertices[b] - vertices[a], pc = vertices[c] - vertices[a];
                        Vector3 uAxis = (pb * ac.y - pc * ab.y) / determinant;
                        Vector3 vAxis = (pc * ab.x - pb * ac.x) / determinant;
                        samples.Add(string.Format(CultureInfo.InvariantCulture,
                            "triangle={0}, p0={1}, p1={2}, p2={3}, uv0={4}, uv1={5}, uv2={6}, dPdu={7}, dPdv={8}, lengths={9:F4}/{10:F4}",
                            i / 3, vertices[a], vertices[b], vertices[c], uv[a], uv[b], uv[c],
                            uAxis, vAxis, uAxis.magnitude, vAxis.magnitude));
                    }
                    /* Mod.Log.InfoFormat("Highway bike geometry diagnostic: rule={0}, prefab='{1}', geometry='{2}', mesh='{3}', slot={4}, vertices={5}, uv0={6}, triangles={7}, samples=[{8}]",
                        ruleId, piece.name, geometry.name, mesh.name, slot, vertices.Count, uv.Count,
                        triangles.Length / 3, samples.Count == 0 ? "<no nondegenerate UV triangles>" : string.Join("; ", samples)); */ { }
                }
            }
            catch (Exception /* exception */)
            {
                /* Mod.Log.WarnFormat("Highway bike diagnostic failed: rule={0}, prefab='{1}', slot={2}, error='{3}'",
                    ruleId, piece?.name ?? "<none>", slot, exception); */ { }
            }
            finally
            {
                if (meshesObtained) geometry.ReleaseMeshes();
                SurfaceAssetPropertyLifetime.ReleaseAfterRead(surface, loaded, keepRegisteredVTDataLoaded);
            }
        }

        private static List<string> GetRoadTextureRegions(RenderPrefab piece, int slotIndex, SurfaceAsset surface,
            bool hasUvRegions, IReadOnlyCollection<string> uvRegions, bool tramRoadContext)
        {
            var regions = new List<string>(2);
            bool keepRegisteredVTDataLoaded = false;
            bool loadedSurface = false;
            try
            {
                keepRegisteredVTDataLoaded = SurfaceAssetPropertyLifetime.LoadForRead(surface);
                loadedSurface = true;

                Material template = surface.GetTemplateMaterial();
                // These decal textures describe replaceable surface layers;
                // markings and other overlays retain their original textures.
                if (template?.shader != null &&
                    template.shader.name.IndexOf("Decal", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    !HasTiledTransitionAtlasTexture(surface) && !IsTramBaseDecal(surface) &&
                    !IsBikeLaneSurfaceDecal(surface) && !IsRoadRutsMaterial(template, surface))
                {
                    return regions;
                }
                bool hasTiledTransitionAtlasTexture = HasTiledTransitionAtlasTexture(surface);
                bool isDirectRoadSpecialMaterial = IsRoadRutsMaterial(template, surface) ||
                    IsDirectRoadMaterial(surface, "GravelLane_BaseColor_", "GravelLane_Normal_") ||
                    IsTramBaseDecal(surface);
                bool isBicyclePathMaterial = IsBicyclePathMaterial(template, surface);
                if (template?.shader == null ||
                    (template.shader.name != RoadSurfaceShaderName && !hasTiledTransitionAtlasTexture &&
                     !isDirectRoadSpecialMaterial && !isBicyclePathMaterial))
                {
                    return regions;
                }

                bool hasRoadEuAtlas = surface.textures != null && surface.textures.TryGetValue("_BaseColorMap", out TextureAsset baseColor) &&
                    baseColor != null && baseColor.name.StartsWith(RoadAtlasRegions.DefiningTexturePrefix, StringComparison.Ordinal);
                bool hasRoadEuWorldspaceAlbedo = surface.textures != null && surface.textures.TryGetValue("_WorldspaceAlbedo", out TextureAsset worldspaceAlbedo) &&
                    worldspaceAlbedo != null && worldspaceAlbedo.name.StartsWith("RoadEUWorldspace_BaseColor_", StringComparison.Ordinal);
                bool hasRoadEuWorldspaceNormal = surface.textures != null && surface.textures.TryGetValue("_WorldspaceNormalMap", out TextureAsset worldspaceNormal) &&
                    worldspaceNormal != null && worldspaceNormal.name.StartsWith("RoadEUWorldspace_Normal_", StringComparison.Ordinal);
                bool hasAsphaltWorldspaceAlbedo = surface.textures != null && surface.textures.TryGetValue("_WorldspaceAlbedo", out TextureAsset asphaltWorldspaceAlbedo) &&
                    asphaltWorldspaceAlbedo != null && asphaltWorldspaceAlbedo.name.StartsWith("Asphalt_WorldspaceBaseColor_", StringComparison.OrdinalIgnoreCase);
                bool hasAsphaltWorldspaceNormal = surface.textures != null && surface.textures.TryGetValue("_WorldspaceNormalMap", out TextureAsset asphaltWorldspaceNormal) &&
                    asphaltWorldspaceNormal != null && asphaltWorldspaceNormal.name.StartsWith("Asphalt_WorldspaceNormal_", StringComparison.OrdinalIgnoreCase);
                bool hasConcreteSidewalkMaps = HasConcreteSidewalkMaps(surface);
                string materialName = template?.name ?? string.Empty;
                if (materialName.StartsWith("Batch (", StringComparison.Ordinal) && materialName.EndsWith(")", StringComparison.Ordinal))
                    materialName = materialName.Substring(7, materialName.Length - 8);
                bool namedRoadwayMaterial = (materialName.StartsWith("Road_", StringComparison.OrdinalIgnoreCase) ||
                    materialName.StartsWith("Roadway_", StringComparison.OrdinalIgnoreCase) ||
                    materialName.StartsWith("Asphalt_", StringComparison.OrdinalIgnoreCase)) &&
                    template.HasProperty("_WorldspaceAlbedo") && template.HasProperty("_WorldspaceNormalMap");
                bool isRoadwayMaterial = (hasRoadEuWorldspaceAlbedo && hasRoadEuWorldspaceNormal) ||
                    (hasAsphaltWorldspaceAlbedo && hasAsphaltWorldspaceNormal) || namedRoadwayMaterial;
                bool isRoadGrassMaterial = IsRoadGrassMaterial(template, surface);
                bool isRoadGravelMaterial = IsRoadGravelMaterial(template, surface);
                bool isRoadRutsMaterial = IsRoadRutsMaterial(template, surface);
                bool isTramTrackMaterial = (tramRoadContext &&
                    hasAsphaltWorldspaceAlbedo && hasAsphaltWorldspaceNormal) || IsTramBaseDecal(surface);
                bool isRailwayMaterial = !isTramTrackMaterial && IsRailwayMaterial(template, surface);
                bool isTallinnSurfaceMaterial = IsTallinnSurfaceMaterial(template, surface);
                bool isTiledRoadMaterial = IsTiledRoadMaterial(template, surface);
                bool hasTiledRoadWorldspaceTexture = HasTiledRoadWorldspaceTexture(surface);
                bool hasTiledRoadAtlasTexture = HasTiledRoadAtlasTexture(surface);
                if (!hasRoadEuAtlas && !isRoadwayMaterial && !isRoadGrassMaterial &&
                    !isRoadGravelMaterial && !isRailwayMaterial && !isTramTrackMaterial && !isTallinnSurfaceMaterial &&
                    !isBicyclePathMaterial && !isRoadRutsMaterial && !isTiledRoadMaterial && !hasTiledTransitionAtlasTexture)
                {
                    return regions;
                }

                // Match Enhanced Graphics: the road shader plus the original RoadEU worldspace
                // albedo and normal identify roadway materials independently of BaseColorMap.
                if (isRoadwayMaterial)
                    regions.Add("roadway");
                // The updated game stores the sidewalk and curb appearance in
                // one shared ConcreteSidewalk material map instead of the old
                // RoadEU atlas. Treat that map as the sidewalk replacement
                // source for the whole shared surface.
                if (hasConcreteSidewalkMaps)
                    regions.Add("sidewalk");
                if (isRoadGrassMaterial)
                    regions.Add("grass");
                if (isRoadGravelMaterial)
                    regions.Add("gravel");
                if (isRoadRutsMaterial)
                    regions.Add("ruts");
                if (isRailwayMaterial)
                    regions.Add("rail");
                if (isTramTrackMaterial)
                    regions.Add("tram");
                if (isBicyclePathMaterial)
                    regions.Add("bike");
                if (isTallinnSurfaceMaterial)
                    regions.Add("tallinn");
                if (isTiledRoadMaterial)
                {
                    // The same SurfaceAsset can be sampled through both the
                    // TiledRoad atlas and the worldspace slots. Classify both
                    // independently, just as RoadEU combines atlas UV areas
                    // with its worldspace roadway area.
                    if (hasTiledRoadAtlasTexture && hasUvRegions && uvRegions != null)
                    {
                        if (uvRegions.Contains("tiled-road-atlas-tiled") ||
                            uvRegions.Contains("tiled-road-atlas-tiled-fragment"))
                            regions.Add("tiled");
                        if (uvRegions.Contains("tiled-road-atlas-median"))
                            regions.Add("tiled-median");
                        if (uvRegions.Contains("tiled-road-atlas-curb-1") ||
                            uvRegions.Contains("tiled-road-atlas-curb-2") ||
                            uvRegions.Contains("tiled-road-atlas-curb-3"))
                            regions.Add("inner-curb");
                    }
                    if (regions.IndexOf("tiled") < 0 && regions.IndexOf("tiled-median") < 0 &&
                        regions.IndexOf("inner-curb") < 0)
                        regions.Add("tiled");
                    LogTiledTextureLayout(piece, surface, template, regions);
                }
                if (hasTiledTransitionAtlasTexture)
                {
                    regions.Add("tiled-transition-roadway");
                    regions.Add("tiled-transition-median-end");
                }
                if (hasRoadEuAtlas && hasUvRegions && uvRegions != null)
                {
                    foreach (string atlasRegion in new[] { "sidewalk", "inner-curb", "outer-curb", "median" })
                        if (uvRegions.Contains(atlasRegion)) regions.Add(atlasRegion);
                }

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
                SurfaceAssetPropertyLifetime.ReleaseAfterRead(surface, loadedSurface, keepRegisteredVTDataLoaded);
            }
        }

        private static bool IsRoadGrassMaterial(Material material, SurfaceAsset surface)
        {
            if (material == null || material.shader == null ||
                !string.Equals(material.shader.name, RoadSurfaceShaderName, StringComparison.Ordinal))
                return false;

            string name = material.name ?? string.Empty;
            if (name.StartsWith("Batch (", StringComparison.Ordinal) && name.EndsWith(")", StringComparison.Ordinal))
                name = name.Substring(7, name.Length - 8);
            bool hasGrassMaterialName = name.StartsWith("RoadGrass_", StringComparison.OrdinalIgnoreCase);
            bool hasGrassSurfaceName = surface != null &&
                surface.name.StartsWith("RoadGrass", StringComparison.OrdinalIgnoreCase);
            bool hasWorldspaceProperties = material.HasProperty("_WorldspaceAlbedo") &&
                material.HasProperty("_WorldspaceNormalMap") && material.HasProperty("_WorldspaceMaskMap");
            if ((hasGrassMaterialName || hasGrassSurfaceName) && hasWorldspaceProperties) return true;

            if (surface?.textures == null || !hasWorldspaceProperties) return false;
            bool hasGrassColor = surface.textures.TryGetValue("_WorldspaceAlbedo", out TextureAsset color) &&
                color != null && (color.name.StartsWith("Grass01_BaseColor", StringComparison.OrdinalIgnoreCase) ||
                    color.name.StartsWith("RoadGrass", StringComparison.OrdinalIgnoreCase));
            bool hasGrassNormal = surface.textures.TryGetValue("_WorldspaceNormalMap", out TextureAsset normal) &&
                normal != null && (normal.name.StartsWith("Grass01_Normal", StringComparison.OrdinalIgnoreCase) ||
                    normal.name.StartsWith("RoadGrass", StringComparison.OrdinalIgnoreCase));
            return hasGrassColor && hasGrassNormal;
        }

        private static bool HasConcreteSidewalkMaps(SurfaceAsset surface)
        {
            if (surface?.textures == null) return false;
            bool hasColor = surface.textures.TryGetValue("_BaseColorMap", out TextureAsset color) &&
                color != null && color.name.StartsWith("ConcreteSidewalk_BaseColor", StringComparison.OrdinalIgnoreCase);
            bool hasNormal = surface.textures.TryGetValue("_NormalMap", out TextureAsset normal) &&
                normal != null && normal.name.StartsWith("ConcreteSidewalk_Normal", StringComparison.OrdinalIgnoreCase);
            bool hasMask = surface.textures.TryGetValue("_MaskMap", out TextureAsset mask) &&
                mask != null && mask.name.StartsWith("ConcreteSidewalk_MaskMap", StringComparison.OrdinalIgnoreCase);
            return hasColor && hasNormal && hasMask;
        }

        // A _BaseColorMap/_NormalMap/_MaskMap texture is a shared atlas when it is the
        // RoadEU atlas or the ConcreteSidewalk map. Both are sampled by the sidewalk,
        // curb and median UV regions, so they must not be overwritten by a single region.
        private static bool IsSharedRoadAtlasTexture(TextureAsset texture)
        {
            if (texture == null || string.IsNullOrEmpty(texture.name)) return false;
            return texture.name.StartsWith("RoadEU_", StringComparison.OrdinalIgnoreCase) ||
                texture.name.StartsWith("ConcreteSidewalk_", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsRoadGravelMaterial(Material material, SurfaceAsset surface)
        {
            return IsStandaloneRoadMaterial(material, surface, "Gravel_",
                    "GravelWorldspace_BaseColor_", "GravelWorldspace_Normal_", "Gravel_BaseColor_") ||
                IsStandaloneRoadMaterial(material, surface, "GravelRoad",
                    "GravelRoad_WorldspaceBaseColor_", "GravelRoad_WorldspaceNormal_",
                    "GravelRoad_BaseColor_");
        }

        private static bool IsRoadRutsMaterial(Material material, SurfaceAsset surface)
        {
            return IsStandaloneRoadMaterial(material, surface, "Dirt_",
                    "Dirt_WorldspaceBaseColor_", "Dirt_WorldspaceNormal_", "Dirt_BaseColor_") ||
                IsDirectRoadMaterial(surface, "TiremarkConcrete_BaseColor", "TiremarkConcrete_Normal") ||
                IsDirectRoadMaterial(surface, "ParkDirtLane_BaseColor", "ParkDirtLane_Normal");
        }

        private static bool IsDirectRoadMaterial(SurfaceAsset surface, string colorPrefix, string normalPrefix)
        {
            if (surface?.textures == null) return false;
            bool hasColor = surface.textures.TryGetValue("_BaseColorMap", out TextureAsset color) &&
                color != null && color.name.StartsWith(colorPrefix, StringComparison.OrdinalIgnoreCase);
            bool hasNormal = surface.textures.TryGetValue("_NormalMap", out TextureAsset normal) &&
                normal != null && normal.name.StartsWith(normalPrefix, StringComparison.OrdinalIgnoreCase);
            return hasColor && hasNormal;
        }

        private static bool IsRailwayMaterial(Material material, SurfaceAsset surface)
        {
            return IsStandaloneRoadMaterial(material, surface, "TrainSubwayTrack_",
                    "TrainGravelWorldspace_BaseColor_", "TrainGravelWorldspace_Normal_", "TrainSubwayTrack_BaseColor_") ||
                IsStandaloneRoadMaterial(material, surface, "TrainSubwayTrack_",
                    "Ballast_Tracks_BaseColor_", "Ballast_Tracks_Normal_", "TrainSubwayTrack_BaseColor_");
        }

        private static bool IsTramTrackMaterial(Material material, SurfaceAsset surface)
        {
            if (material == null || material.shader == null ||
                !string.Equals(material.shader.name, RoadSurfaceShaderName, StringComparison.Ordinal))
                return false;

            string materialName = material.name ?? string.Empty;
            if (materialName.StartsWith("Batch (", StringComparison.Ordinal) &&
                materialName.EndsWith(")", StringComparison.Ordinal))
                materialName = materialName.Substring(7, materialName.Length - 8);
            bool namedTramMaterial = RoadPrefabPurpose.IsTramTrackName(materialName) ||
                materialName.IndexOf("TramRail", StringComparison.OrdinalIgnoreCase) >= 0;
            bool hasWorldspaceProperties = material.HasProperty("_WorldspaceAlbedo") &&
                material.HasProperty("_WorldspaceNormalMap");
            if (namedTramMaterial && hasWorldspaceProperties)
                return true;

            if (surface?.textures == null)
                return false;
            bool hasColor = surface.textures.Values.Any(texture => texture != null &&
                (RoadAtlasRegions.TramTrackColorTexturePrefixes.Any(prefix =>
                    texture.name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
                 IsTramTrackTextureName(texture.name, "basecolor") ||
                 IsTramTrackTextureName(texture.name, "albedo")));
            bool hasNormal = surface.textures.Values.Any(texture => texture != null &&
                (RoadAtlasRegions.TramTrackNormalTexturePrefixes.Any(prefix =>
                    texture.name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
                 IsTramTrackTextureName(texture.name, "normal")));
            return hasColor && hasNormal;
        }

        private static bool IsTramTrackTextureName(string name, string mapPart)
        {
            return !string.IsNullOrWhiteSpace(name) &&
                name.IndexOf("tram", StringComparison.OrdinalIgnoreCase) >= 0 &&
                (name.IndexOf("track", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 name.IndexOf("rail", StringComparison.OrdinalIgnoreCase) >= 0) &&
                name.IndexOf(mapPart, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsBicyclePathMaterial(Material material, SurfaceAsset surface)
        {
            if (material?.shader != null && material.shader.name == "BH/Decals/CurvedDecalShader")
                return surface?.textures != null && surface.textures.TryGetValue("_BaseColorMap", out TextureAsset decal) &&
                    decal != null && decal.name.StartsWith("BikeLane150cm_BaseColor_", StringComparison.OrdinalIgnoreCase);
            string materialName = material?.name ?? string.Empty;
            if (materialName.StartsWith("Batch (", StringComparison.Ordinal) &&
                materialName.EndsWith(")", StringComparison.Ordinal))
                materialName = materialName.Substring(7, materialName.Length - 8);
            bool namedBicycleSurface = RoadPrefabPurpose.IsBicyclePathSurfaceName(materialName) ||
                RoadPrefabPurpose.IsBicyclePathSurfaceName(surface?.name);
            if (namedBicycleSurface)
                return true;

            if (surface?.textures == null)
                return false;
            bool hasColor = surface.textures.Values.Any(texture => texture != null &&
                (RoadAtlasRegions.BicyclePathColorTexturePrefixes.Any(prefix =>
                    texture.name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
                 RoadPrefabPurpose.IsBicyclePathTextureName(texture.name, "basecolor") ||
                 RoadPrefabPurpose.IsBicyclePathTextureName(texture.name, "albedo")));
            bool hasNormal = surface.textures.Values.Any(texture => texture != null &&
                (RoadAtlasRegions.BicyclePathNormalTexturePrefixes.Any(prefix =>
                    texture.name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
                 RoadPrefabPurpose.IsBicyclePathTextureName(texture.name, "normal")));
            return hasColor && hasNormal;
        }

        private static bool IsTramBaseDecal(SurfaceAsset surface)
        {
            return surface?.textures != null && surface.textures.TryGetValue("_BaseColorMap", out TextureAsset color) &&
                color != null && color.name.StartsWith("TramRailsBase_BaseColor_", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsBikeLaneSurfaceDecal(SurfaceAsset surface)
        {
            return surface?.textures != null && surface.textures.TryGetValue("_BaseColorMap", out TextureAsset color) &&
                color != null && color.name.StartsWith("BikeLane150cm_BaseColor_", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsTallinnSurfaceMaterial(Material material, SurfaceAsset surface)
        {
            return IsStandaloneRoadMaterial(material, surface, "PathwayPavement",
                    "PathwayPavementWorldspace_BaseColor_", "PathwayPavementWorldspace_Normal_", "PathwayPavement3_BaseColor_") ||
                IsStandaloneRoadMaterial(material, surface, "PathwayTiles",
                    "PathwayTilesWorldspace_BaseColor_", "PathwayTilesWorldspace_Normal_",
                    "PathwayTilesWorldspace_BaseColor_");
        }

        private static bool IsTiledRoadMaterial(Material material, SurfaceAsset surface)
        {
            return IsStandaloneRoadMaterial(material, surface, "TiledRoad_",
                "TiledRoadWorldspace_BaseColor_", "TiledRoadWorldspace_Normal_", RoadAtlasRegions.TiledRoadBaseColorPrefix);
        }

        private static bool HasTiledRoadWorldspaceTexture(SurfaceAsset surface)
        {
            if (surface?.textures == null) return false;
            bool hasColor = surface.textures.TryGetValue("_WorldspaceAlbedo", out TextureAsset color) &&
                color != null && color.name.StartsWith("TiledRoadWorldspace_BaseColor_", StringComparison.OrdinalIgnoreCase);
            bool hasNormal = surface.textures.TryGetValue("_WorldspaceNormalMap", out TextureAsset normal) &&
                normal != null && normal.name.StartsWith("TiledRoadWorldspace_Normal_", StringComparison.OrdinalIgnoreCase);
            return hasColor && hasNormal;
        }

        private static bool HasTiledRoadAtlasTexture(SurfaceAsset surface)
        {
            if (surface?.textures == null) return false;
            bool hasColor = surface.textures.TryGetValue("_BaseColorMap", out TextureAsset color) &&
                color != null && color.name.StartsWith(RoadAtlasRegions.TiledRoadBaseColorPrefix, StringComparison.OrdinalIgnoreCase);
            return hasColor;
        }

        private static bool HasTiledTransitionAtlasTexture(SurfaceAsset surface)
        {
            return surface?.textures != null &&
                surface.textures.TryGetValue("_BaseColorMap", out TextureAsset color) &&
                color != null && color.name.StartsWith(RoadAtlasRegions.RoadTransitionBaseColorPrefix, StringComparison.OrdinalIgnoreCase);
        }

        private static void LogTiledTextureLayout(RenderPrefab piece, SurfaceAsset surface, Material template,
            IReadOnlyCollection<string> regions)
        {
            string key = (piece?.GetPrefabID().ToString() ?? "<no-piece>") + "|" + (surface?.id.ToString() ?? "<no-surface>");
            if (!s_LoggedTiledTextureLayouts.Add(key)) return;
            string maps = surface?.textures == null
                ? "<no maps>"
                : string.Join(", ", surface.textures
                    .OrderBy(item => item.Key, StringComparer.Ordinal)
                    .Select(item => item.Key + "=" + (item.Value == null ? "<null>" : item.Value.name)));
            /* Mod.Log.InfoFormat("Tiled texture layout: piece='{0}', surface='{1}', material='{2}', classified='{3}', maps=[{4}]",
                piece?.name ?? "<none>", surface?.name ?? "<none>", template?.name ?? "<none>",
                string.Join("+", regions), maps); */
        }

        private static void LogRoadAtlasUvLayout(RenderPrefab piece, int slotIndex, SurfaceAsset surface,
            IReadOnlyCollection<string> regions)
        {
            string key = (piece?.GetPrefabID().ToString() ?? "<no-piece>") + "|" +
                (surface?.id.ToString() ?? "<no-surface>");
            if (!s_LoggedRoadAtlasUvLayouts.Add(key)) return;

            GeometryAsset geometry = piece?.geometryAsset;
            if (geometry == null) return;

            var actualRanges = regions.ToDictionary(region => region,
                region => new UvRange(), StringComparer.Ordinal);
            bool loaded = false;
            try
            {
                Mesh[] meshes = geometry.ObtainMeshes();
                loaded = meshes != null;
                if (meshes == null) return;

                var uv = new List<Vector2>();
                foreach (Mesh mesh in meshes)
                {
                    if (mesh == null || slotIndex < 0 || slotIndex >= mesh.subMeshCount) continue;
                    uv.Clear();
                    mesh.GetUVs(0, uv);
                    int[] triangles = mesh.GetTriangles(slotIndex);
                    for (int triangleIndex = 0; triangleIndex + 2 < triangles.Length; triangleIndex += 3)
                    {
                        int first = triangles[triangleIndex];
                        int second = triangles[triangleIndex + 1];
                        int third = triangles[triangleIndex + 2];
                        if (first >= uv.Count || second >= uv.Count || third >= uv.Count) continue;

                        Vector2 firstUv = uv[first];
                        Vector2 secondUv = uv[second];
                        Vector2 thirdUv = uv[third];
                        float triangleMinU = Mathf.Min(firstUv.x, secondUv.x, thirdUv.x);
                        float triangleMaxU = Mathf.Max(firstUv.x, secondUv.x, thirdUv.x);
                        foreach (string regionId in regions)
                        {
                            RoadAtlasRegion region = RoadAtlasRegions.FindRegion(regionId);
                            if (region == null || region.IsStandaloneMaterialRegion ||
                                !RoadAtlasRegions.RoadEu.Contains(region)) continue;
                            int atlasWidth = RoadAtlasRegions.AtlasWidth;
                            if (!TriangleUvRangeOverlapsRegion(triangleMinU, triangleMaxU, region, atlasWidth)) continue;

                            UvRange range = actualRanges[regionId];
                            range.Include(firstUv);
                            range.Include(secondUv);
                            range.Include(thirdUv);
                        }
                    }
                }

                foreach (string regionId in regions)
                {
                    RoadAtlasRegion region = RoadAtlasRegions.FindRegion(regionId);
                    if (region == null || region.IsStandaloneMaterialRegion ||
                        !RoadAtlasRegions.RoadEu.Contains(region)) continue;
                    int atlasWidth = RoadAtlasRegions.AtlasWidth;
                    int atlasHeight = RoadAtlasRegions.AtlasHeight;
                    float expectedMinU = region.AtlasLeft / (float)atlasWidth;
                    float expectedMaxU = region.AtlasRight / (float)atlasWidth;
                    float expectedMinV = region.Y / (float)atlasHeight;
                    float expectedMaxV = (region.Y + region.GetHeight(atlasHeight)) / (float)atlasHeight;
                    UvRange actual = actualRanges[regionId];
                    string actualText = actual.HasValue
                        ? string.Format(CultureInfo.InvariantCulture,
                            "({0:F5},{1:F5})..({2:F5},{3:F5}), span=({4:F5},{5:F5})",
                            actual.Min.x, actual.Min.y, actual.Max.x, actual.Max.y,
                            actual.Max.x - actual.Min.x, actual.Max.y - actual.Min.y)
                        : "<none>";
                    /* Mod.Log.InfoFormat(
                        "Road atlas UV layout: piece='{0}', slot={1}, surface='{2}', region='{3}', atlasUV=({4:F5},{5:F5})..({6:F5},{7:F5}), meshUV={8}",
                        piece?.name ?? "<none>", slotIndex, surface?.name ?? "<none>", regionId,
                        expectedMinU, expectedMinV, expectedMaxU, expectedMaxV, actualText); */;
                }
            }
            catch (Exception /* exception */)
            {
                /* Mod.Log.WarnFormat("Could not inspect road atlas UV layout: piece='{0}', slot={1}, surface='{2}', error='{3}'",
                    piece?.name ?? "<none>", slotIndex, surface?.name ?? "<none>", exception.Message); */;
            }
            finally
            {
                if (loaded) geometry.ReleaseMeshes();
            }
        }

        private sealed class UvRange
        {
            public Vector2 Min = new Vector2(float.PositiveInfinity, float.PositiveInfinity);
            public Vector2 Max = new Vector2(float.NegativeInfinity, float.NegativeInfinity);

            public bool HasValue => Min.x != float.PositiveInfinity;

            public void Include(Vector2 value)
            {
                Min = Vector2.Min(Min, value);
                Max = Vector2.Max(Max, value);
            }
        }

        private static string DescribeRoadPieceTextureSlots(IEnumerable<SurfaceAsset> surfaces)
        {
            SurfaceAsset[] surfaceArray = surfaces?.ToArray();
            if (surfaceArray == null || surfaceArray.Length == 0) return "<none>";
            var slots = new List<string>(surfaceArray.Length);
            for (int index = 0; index < surfaceArray.Length; index++)
            {
                SurfaceAsset surface = surfaceArray[index];
                if (surface == null)
                {
                    slots.Add("slot=" + index + ":<null>");
                    continue;
                }

                bool loaded = false;
                bool keepRegisteredVTDataLoaded = false;
                try
                {
                    keepRegisteredVTDataLoaded = SurfaceAssetPropertyLifetime.LoadForRead(surface);
                    loaded = true;
                    Material template = surface.GetTemplateMaterial();
                    string maps = surface.textures == null
                        ? "<none>"
                        : string.Join(",", surface.textures.OrderBy(item => item.Key, StringComparer.Ordinal)
                            .Select(item => item.Key + "=" + (item.Value == null
                                ? "<null>"
                                : item.Value.name + " [" + item.Value.id + "]")));
                    string renderKeywords = string.Join(",", (surface.keywords ?? Array.Empty<string>())
                        .OrderBy(keyword => keyword, StringComparer.Ordinal));
                    string[] renderProperties = { "_ZWrite", "_ZTest", "_Cull", "_SrcBlend", "_DstBlend" };
                    string renderValues = template == null ? "<no material>" : string.Join(",",
                        renderProperties.Where(template.HasProperty)
                            .Select(property => property + "=" + template.GetFloat(property).ToString("0.###", CultureInfo.InvariantCulture)));
                    slots.Add("slot=" + index + ",surface='" + surface.name + "',material='" +
                        (template != null ? template.name : "<none>") + "',shader='" +
                        (template != null && template.shader != null ? template.shader.name : "<none>") +
                        "',renderQueue=" + (template != null ? template.renderQueue : -1) +
                        ",keywords=[" + renderKeywords + "],renderProperties=[" + renderValues + "],maps=[" + maps + "]");
                }
                catch (Exception exception)
                {
                    slots.Add("slot=" + index + ",surface='" + surface.name + "',error='" + exception.Message + "'");
                }
                finally
                {
                    SurfaceAssetPropertyLifetime.ReleaseAfterRead(surface, loaded, keepRegisteredVTDataLoaded);
                }
            }
            return string.Join("; ", slots);
        }

        private static bool IsStandaloneRoadMaterial(Material material, SurfaceAsset surface, string materialPrefix,
            string worldspaceColorPrefix, string worldspaceNormalPrefix, string atlasColorPrefix)
        {
            if (material == null || material.shader == null ||
                !string.Equals(material.shader.name, RoadSurfaceShaderName, StringComparison.Ordinal)) return false;
            string name = material.name ?? string.Empty;
            if (name.StartsWith("Batch (", StringComparison.Ordinal) && name.EndsWith(")", StringComparison.Ordinal))
                name = name.Substring(7, name.Length - 8);
            if (name.StartsWith(materialPrefix, StringComparison.OrdinalIgnoreCase) &&
                material.HasProperty("_WorldspaceAlbedo") && material.HasProperty("_WorldspaceNormalMap")) return true;

            if (surface?.textures == null) return false;
            bool hasColor = surface.textures.Values.Any(texture => texture != null &&
                (texture.name.StartsWith(worldspaceColorPrefix, StringComparison.OrdinalIgnoreCase) ||
                 texture.name.StartsWith(atlasColorPrefix, StringComparison.OrdinalIgnoreCase)));
            bool hasNormal = surface.textures.Values.Any(texture => texture != null &&
                texture.name.StartsWith(worldspaceNormalPrefix, StringComparison.OrdinalIgnoreCase));
            return hasColor && hasNormal;
        }

        private SurfaceAsset GetOrCreateReplacementMaterial(int ruleId, RulePrefabCache cache, SurfaceAsset source,
            IReadOnlyCollection<string> regionIds)
        {
            string regionId = string.Join("+", regionIds.OrderBy(region => region, StringComparer.Ordinal));
            string materialKey = cache.VariantKey + "|region=" + regionId + "|" + source.id;
            string cacheKey = "region=" + regionId + "|" + source.id;
            cache.Materials.TryGetValue(cacheKey, out SurfaceAsset cachedMaterial);

            bool keepRegisteredVTDataLoaded = false;
            bool loaded = false;
            try
            {
                keepRegisteredVTDataLoaded = SurfaceAssetPropertyLifetime.LoadForRead(source);
                loaded = true;
                var textures = source.textures == null
                    ? new Dictionary<string, TextureAsset>(StringComparer.Ordinal)
                    : source.textures.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
                bool hasTiledRoadWorldspaceTexture = HasTiledRoadWorldspaceTexture(source);
                bool hasTiledRoadAtlasTexture = HasTiledRoadAtlasTexture(source);
                bool hasTiledTransitionAtlasTexture = HasTiledTransitionAtlasTexture(source);
                bool hasConcreteSidewalkMaps = HasConcreteSidewalkMaps(source);
                var floats = source.floats.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
                var vectors = source.vectors.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
                var colors = source.colors.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
                // Shader keywords belong to the road shader variant. Do not
                // import them from the replacement surface: its keywords may
                // select a different normal-map/material path and make the
                // road render with the wrong interpretation of the maps.
                IEnumerable<string> effectiveKeywords = source.keywords;
                List<RoadTextureCopy> textureCopyPlan = BuildRoadTextureCopyPlan(regionIds,
                    hasTiledRoadWorldspaceTexture, hasTiledRoadAtlasTexture, hasTiledTransitionAtlasTexture,
                    hasConcreteSidewalkMaps);
                int changedMaps = ApplyRoadTextureCopyPlan(textures, ruleId, cache,
                    source.GetTemplateMaterial(), textureCopyPlan);
                // Replacement-surface material parameter transfer is enabled
                // again for the normal-map conversion comparison.
                bool changedMaterialParameters = ApplyReplacementMaterialParameters(ruleId, regionIds, source,
                    floats, vectors, colors);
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
                if (regionIds.Contains("ruts"))
                {
                    string cloneMaps = clone.textures == null ? "<none>" :
                        string.Join(",", clone.textures.OrderBy(item => item.Key, StringComparer.Ordinal)
                            .Select(item => item.Key + "=" + (item.Value == null ? "<null>" : item.Value.name + "#" + item.Value.id)));
                    /* Mod.Log.InfoFormat("Road rut material clone maps: source='{0}', clone='{1}', maps=[{2}]",
                        source.name, clone.name, cloneMaps); */
                }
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
                SurfaceAssetPropertyLifetime.ReleaseAfterRead(source, loaded, keepRegisteredVTDataLoaded);
            }
        }

        private static List<RoadTextureCopy> BuildRoadTextureCopyPlan(IReadOnlyCollection<string> regionIds,
            bool hasTiledRoadWorldspaceTexture, bool hasTiledRoadAtlasTexture,
            bool hasTiledTransitionAtlasTexture, bool hasConcreteSidewalkMaps)
        {
            var plan = new List<RoadTextureCopy>();
            bool replaceTiledRoadAtlas = hasTiledRoadAtlasTexture &&
                (regionIds.Contains("tiled-median") || regionIds.Contains("inner-curb"));
            bool replaceTiledTransitionAtlas = hasTiledTransitionAtlasTexture &&
                regionIds.Any(region => region == "tiled-transition-roadway" || region == "tiled-transition-median-end");

            if (replaceTiledRoadAtlas)
                AddRoadAtlasTextureCopies(plan, RoadTextureCopyKind.TiledRoadAtlas,
                    RoadAtlasRegions.TiledRoadBaseColorPrefix, RoadAtlasRegions.TiledRoadNormalPrefix,
                    RoadAtlasRegions.TiledRoadMaskPrefix);

            if (replaceTiledTransitionAtlas)
                AddRoadAtlasTextureCopies(plan, RoadTextureCopyKind.TiledTransitionAtlas,
                    RoadAtlasRegions.RoadTransitionBaseColorPrefix, RoadAtlasRegions.RoadTransitionNormalPrefix,
                    RoadAtlasRegions.RoadTransitionMaskPrefix);

            if (hasTiledRoadWorldspaceTexture)
                AddWorldspaceTextureCopies(plan, "tiled");

            foreach (string regionId in new[] { "roadway", "gravel", "ruts", "rail", "tram", "bike", "tallinn", "tiled", "tiled-median" })
            {
                if (!regionIds.Contains(regionId)) continue;
                if (hasTiledRoadWorldspaceTexture && (regionId == "tiled" || regionId == "tiled-median"))
                    continue;

                if (regionId == "roadway")
                    AddRoadwayTextureCopies(plan);
                else if (regionId == "ruts")
                    AddRutsTextureCopies(plan);
                else if (regionId == "bike" || regionId == "tram")
                {
                    AddWorldspaceTextureCopies(plan, regionId);
                    plan.Add(new RoadTextureCopy(RoadTextureCopyKind.Worldspace, regionId,
                        "_BaseColorMap", null, true));
                    plan.Add(new RoadTextureCopy(RoadTextureCopyKind.Worldspace, regionId,
                        "_NormalMap", null, false));
                    plan.Add(new RoadTextureCopy(RoadTextureCopyKind.Worldspace, regionId,
                        "_MaskMap", null, false));
                }
                else
                    AddWorldspaceTextureCopies(plan, regionId);

                if ((regionId == "tiled" || regionId == "tiled-median") &&
                    !hasTiledRoadWorldspaceTexture && !replaceTiledRoadAtlas)
                {
                    plan.Add(new RoadTextureCopy(RoadTextureCopyKind.Worldspace, regionId,
                        "_BaseColorMap", null, true));
                    plan.Add(new RoadTextureCopy(RoadTextureCopyKind.Worldspace, regionId,
                        "_NormalMap", null, false));
                    plan.Add(new RoadTextureCopy(RoadTextureCopyKind.Worldspace, regionId,
                        "_MaskMap", null, false));
                }
            }

            if (hasConcreteSidewalkMaps &&
                (regionIds.Contains("sidewalk") || regionIds.Contains("inner-curb") ||
                 regionIds.Contains("outer-curb") || regionIds.Contains("median")))
                AddRoadAtlasTextureCopies(plan, RoadTextureCopyKind.ConcreteSidewalkAtlas,
                    RoadAtlasRegions.ConcreteSidewalkBaseColorPrefix,
                    RoadAtlasRegions.ConcreteSidewalkNormalPrefix,
                    RoadAtlasRegions.ConcreteSidewalkMaskPrefix);
            else if (!hasTiledRoadWorldspaceTexture &&
                (regionIds.Contains("sidewalk") || regionIds.Contains("inner-curb") ||
                 regionIds.Contains("outer-curb") || regionIds.Contains("median")))
                AddRoadAtlasTextureCopies(plan, RoadTextureCopyKind.RoadEuAtlas,
                    RoadAtlasRegions.RoadEuBaseColorPrefix, RoadAtlasRegions.RoadEuNormalPrefix,
                    RoadAtlasRegions.RoadEuMaskPrefix,
                    includeNormal: true, includeMask: true);

            if (regionIds.Contains("grass"))
                AddWorldspaceTextureCopies(plan, "grass");

            return plan;
        }

        private static void AddRoadAtlasTextureCopies(List<RoadTextureCopy> plan,
            RoadTextureCopyKind kind, string colorPrefix, string normalPrefix, string maskPrefix)
        {
            AddRoadAtlasTextureCopies(plan, kind, colorPrefix, normalPrefix, maskPrefix,
                includeNormal: true, includeMask: true);
        }

        private static void AddRoadAtlasTextureCopies(List<RoadTextureCopy> plan,
            RoadTextureCopyKind kind, string colorPrefix, string normalPrefix, string maskPrefix,
            bool includeNormal, bool includeMask)
        {
            plan.Add(new RoadTextureCopy(kind, null, "_BaseColorMap", colorPrefix, true));
            if (includeNormal)
                plan.Add(new RoadTextureCopy(kind, null, "_NormalMap", normalPrefix, false));
            if (includeMask)
                plan.Add(new RoadTextureCopy(kind, null, "_MaskMap", maskPrefix, false));
        }

        private static void AddWorldspaceTextureCopies(List<RoadTextureCopy> plan, string regionId)
        {
            RoadAtlasRegion region = RoadAtlasRegions.FindRegion(regionId);
            if (region == null) return;
            foreach (RoadAtlasTextureLayer layer in RoadAtlasRegions.RoadEuTextureLayers)
                plan.Add(new RoadTextureCopy(RoadTextureCopyKind.Worldspace, regionId,
                    region.GetDestinationProperty(layer.MaterialProperty), null, layer.IsSrgb));
        }

        private static void AddRutsTextureCopies(List<RoadTextureCopy> plan)
        {
            RoadAtlasRegion region = RoadAtlasRegions.FindRegion("ruts");
            if (region == null) return;
            foreach (RoadAtlasTextureLayer layer in RoadAtlasRegions.RoadEuTextureLayers)
            {
                plan.Add(new RoadTextureCopy(RoadTextureCopyKind.Worldspace, "ruts",
                    region.GetDestinationProperty(layer.MaterialProperty), null, layer.IsSrgb));
                string worldspaceProperty = layer.MaterialProperty == "_BaseColorMap" ? "_WorldspaceAlbedo" :
                    layer.MaterialProperty == "_NormalMap" ? "_WorldspaceNormalMap" : "_WorldspaceMaskMap";
                plan.Add(new RoadTextureCopy(RoadTextureCopyKind.Worldspace, "ruts",
                    worldspaceProperty, null, layer.IsSrgb));
            }
        }

        private static void AddRoadwayTextureCopies(List<RoadTextureCopy> plan)
        {
            AddWorldspaceTextureCopies(plan, "roadway");
            plan.Add(new RoadTextureCopy(RoadTextureCopyKind.Worldspace, "roadway",
                "_BaseColorMap", null, true));
            plan.Add(new RoadTextureCopy(RoadTextureCopyKind.Worldspace, "roadway",
                "_NormalMap", null, false));
            plan.Add(new RoadTextureCopy(RoadTextureCopyKind.Worldspace, "roadway",
                "_MaskMap", null, false));
        }

        private int ApplyRoadTextureCopyPlan(Dictionary<string, TextureAsset> textures, int ruleId,
            RulePrefabCache cache, Material sourceTemplate, IEnumerable<RoadTextureCopy> plan)
        {
            int changedMaps = 0;
            foreach (RoadTextureCopy copy in plan)
            {
                switch (copy.Kind)
                {
                    case RoadTextureCopyKind.RoadEuAtlas:
                        ReplaceStandardRoadMap(textures, ruleId, cache, copy.Property,
                            copy.ExpectedPrefix, copy.IsSrgb, sourceTemplate, ref changedMaps);
                        break;
                    case RoadTextureCopyKind.TiledRoadAtlas:
                        ReplaceTiledRoadAtlasMap(textures, ruleId, cache, copy.Property,
                            copy.ExpectedPrefix, copy.IsSrgb, sourceTemplate, ref changedMaps);
                        break;
                    case RoadTextureCopyKind.TiledTransitionAtlas:
                        ReplaceTiledTransitionAtlasMap(textures, ruleId, cache, copy.Property,
                            copy.ExpectedPrefix, copy.IsSrgb, sourceTemplate, ref changedMaps);
                        break;
                    case RoadTextureCopyKind.ConcreteSidewalkAtlas:
                        ReplaceConcreteSidewalkAtlasMap(textures, ruleId, cache, copy.Property,
                            copy.ExpectedPrefix, copy.IsSrgb, sourceTemplate, ref changedMaps);
                        break;
                    default:
                        ReplaceWorldspaceRoadMap(textures, sourceTemplate, ruleId, cache,
                            copy.RegionId, copy.Property, copy.IsSrgb, ref changedMaps);
                        break;
                }
            }
            return changedMaps;
        }

        private static bool ApplyReplacementMaterialParameters(int ruleId, IReadOnlyCollection<string> regionIds,
            SurfaceAsset roadMaterial, Dictionary<string, float> floats, Dictionary<string, Vector4> vectors,
            Dictionary<string, Color> colors)
        {
            string selectedRegion = regionIds.Contains("roadway") ? "roadway" :
                regionIds.Contains("grass") ? "grass" :
                regionIds.Contains("gravel") ? "gravel" :
                regionIds.Contains("ruts") ? "ruts" :
                regionIds.Contains("rail") ? "rail" :
                regionIds.Contains("tram") ? "tram" :
                regionIds.Contains("bike") ? "bike" :
                regionIds.Contains("tiled-transition-roadway") ? "tiled-transition-roadway" :
                regionIds.Contains("tiled-transition-median-end") ? "tiled-transition-median-end" :
                regionIds.Contains("tiled-median") ? "tiled-median" :
                regionIds.Contains("tiled") ? "tiled" :
                regionIds.Contains("sidewalk") ? "sidewalk" :
                regionIds.Contains("inner-curb") ? "inner-curb" :
                regionIds.Contains("outer-curb") ? "outer-curb" :
                regionIds.Contains("median") ? "median" :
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

        private void ReplaceWorldspaceRoadMap(Dictionary<string, TextureAsset> textures, Material sourceTemplate,
            int ruleId, RulePrefabCache cache, string regionId, string property, bool isSrgb, ref int changedMaps)
        {
            textures.TryGetValue(property, out TextureAsset original);
            if (original == null) return;
            // The roadway region owns the worldspace slots for the carriageway. Its direct
            // _BaseColorMap/_NormalMap/_MaskMap aliases exist only for plain carriageway tiles
            // (GravelLane/Asphalt). When those slots instead hold the shared RoadEU or
            // ConcreteSidewalk atlas, that atlas is sampled by the sidewalk, curb and median UV
            // regions, so writing the roadway texture into it makes the carriageway bleed over
            // the sidewalk and median. Leave the shared atlas to the dedicated atlas path.
            if (regionId == "roadway" &&
                (property == "_BaseColorMap" || property == "_NormalMap" || property == "_MaskMap") &&
                IsSharedRoadAtlasTexture(original))
                return;
            if (regionId == "bike" && !original.name.StartsWith("BikeConcrete_", StringComparison.OrdinalIgnoreCase) &&
                !original.name.StartsWith("BikeLane150cm_", StringComparison.OrdinalIgnoreCase)) return;
            if (regionId == "tram" && !property.StartsWith("_Worldspace", StringComparison.Ordinal) &&
                !original.name.StartsWith("TramRailsBase_", StringComparison.OrdinalIgnoreCase) &&
                !original.name.StartsWith("ConcreteSidewalk_", StringComparison.OrdinalIgnoreCase)) return;
            if (!RoadTextureSourceRegistry.TryGet(ruleId, regionId, property,
                    out TextureAsset sourceAsset, out Texture sourceTexture)) return;

            if (property == "_WorldspaceNormalMap" && sourceAsset == null && sourceTexture == null)
            {
                textures.Remove(property);
                changedMaps++;
                return;
            }

            var layer = new RoadAtlasTextureLayer(property, original?.name ?? property, isSrgb);
            TextureAsset replacement = GetOrCreateTiledReplacementTexture(ruleId, cache, regionId, property,
                original, layer, sourceTemplate);
            if (replacement == null) return;
            textures[property] = replacement;
            changedMaps++;
        }

        private static bool TryGetReplacementNormalKeywords(int ruleId, IReadOnlyCollection<string> regionIds,
            out string[] keywords, out string sourceDescription)
        {
            var candidates = new List<(string Region, string[] Keywords)>();
            foreach (string region in regionIds)
            {
                string property = region == "roadway" ? "_WorldspaceNormalMap" :
                    region == "sidewalk" || region == "inner-curb" || region == "outer-curb" || region == "median" || region == "ruts" ? "_NormalMap" :
                    region == "grass" || region == "gravel" || region == "rail" || region == "tram" || region == "bike" || region == "tallinn" ||
                    region == "tiled" || region == "tiled-median" ||
                    region == "tiled-transition-roadway" || region == "tiled-transition-median-end"
                        ? "_WorldspaceNormalMap" : null;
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
            string property, string expectedPrefix, bool isSrgb, Material destinationTemplate, ref int changedMaps)
        {
            if (!textures.TryGetValue(property, out TextureAsset original) || original == null)
            {
                /* if (property == "_NormalMap")
                    Mod.Log.WarnFormat("Road normal atlas skipped: destination material has no '{0}' texture, expectedPrefix='{1}'",
                        property, expectedPrefix); */
                return;
            }
            if (!original.name.StartsWith(expectedPrefix, StringComparison.Ordinal))
            {
                /* if (property == "_NormalMap")
                    Mod.Log.WarnFormat("Road normal atlas skipped: destination texture name='{0}', expectedPrefix='{1}'",
                        original.name, expectedPrefix); */
                return;
            }
            var layer = new RoadAtlasTextureLayer(property, original.name, isSrgb);
            TextureAsset replacement = GetOrCreateSidewalkAtlasTexture(ruleId, cache, original, property, layer,
                destinationTemplate);
            if (replacement == null) return;
            textures[property] = replacement;
            changedMaps++;
        }

        private TextureAsset GetOrCreateSidewalkAtlasTexture(int ruleId, RulePrefabCache cache,
            TextureAsset originalAtlasAsset, string property, RoadAtlasTextureLayer layer,
            Material destinationTemplate)
        {
            return GetOrCreateComposedRoadAtlasTexture(ruleId, cache, originalAtlasAsset, property, layer,
                "sidewalk", RoadAtlasRegions.RoadEu
                    .Where(candidate => candidate.Id == "inner-curb" || candidate.Id == "sidewalk" ||
                        candidate.Id == "outer-curb" || candidate.Id == "median")
                    .Select(region => (region, RoadAtlasRegions.GetReplacementSourceRegionId(region.Id))),
                destinationTemplate);
        }

        private TextureAsset GetOrCreateTiledRoadAtlasTexture(int ruleId, RulePrefabCache cache,
            TextureAsset originalAtlasAsset, string property, RoadAtlasTextureLayer layer,
            Material destinationTemplate)
        {
            IReadOnlyList<RoadAtlasRegion> atlas = RoadAtlasRegions.TiledRoadAtlas;
            return GetOrCreateComposedRoadAtlasTexture(ruleId, cache, originalAtlasAsset, property, layer,
                "tiled-road", new[]
                {
                    (atlas[0], "tiled"),
                    (atlas[1], "inner-curb"),
                    (atlas[2], "tiled-median"),
                    (atlas[3], "inner-curb"),
                    (atlas[4], "tiled"),
                    (atlas[5], "inner-curb"),
                }, destinationTemplate);
        }

        private TextureAsset GetOrCreateTiledTransitionAtlasTexture(int ruleId, RulePrefabCache cache,
            TextureAsset originalAtlasAsset, string property, RoadAtlasTextureLayer layer,
            Material destinationTemplate)
        {
            return GetOrCreateComposedRoadAtlasTexture(ruleId, cache, originalAtlasAsset, property, layer,
                "tiled-transition", RoadAtlasRegions.TiledTransitionAtlas
                    .Select(region => (region, region.Id)), destinationTemplate);
        }

        private void ReplaceTiledRoadAtlasMap(Dictionary<string, TextureAsset> textures, int ruleId,
            RulePrefabCache cache, string property, string expectedPrefix, bool isSrgb,
            Material destinationTemplate, ref int changedMaps)
        {
            if (!textures.TryGetValue(property, out TextureAsset original) || original == null ||
                !original.name.StartsWith(expectedPrefix, StringComparison.Ordinal)) return;
            var layer = new RoadAtlasTextureLayer(property, original.name, isSrgb);
            TextureAsset replacement = GetOrCreateTiledRoadAtlasTexture(ruleId, cache, original, property, layer,
                destinationTemplate);
            if (replacement == null) return;
            textures[property] = replacement;
            changedMaps++;
        }

        private void ReplaceTiledTransitionAtlasMap(Dictionary<string, TextureAsset> textures, int ruleId,
            RulePrefabCache cache, string property, string expectedPrefix, bool isSrgb,
            Material destinationTemplate, ref int changedMaps)
        {
            if (!textures.TryGetValue(property, out TextureAsset original) || original == null ||
                !original.name.StartsWith(expectedPrefix, StringComparison.Ordinal)) return;
            var layer = new RoadAtlasTextureLayer(property, original.name, isSrgb);
            TextureAsset replacement = GetOrCreateTiledTransitionAtlasTexture(ruleId, cache, original, property, layer,
                destinationTemplate);
            if (replacement == null) return;
            textures[property] = replacement;
            changedMaps++;
            /* Mod.Log.InfoFormat("Road TiledTransition atlas map replaced: property='{0}', source='{1}', replacement='{2}'",
                property, original.name, replacement.name); */
        }

        private void ReplaceConcreteSidewalkAtlasMap(Dictionary<string, TextureAsset> textures, int ruleId,
            RulePrefabCache cache, string property, string expectedPrefix, bool isSrgb,
            Material destinationTemplate, ref int changedMaps)
        {
            if (!textures.TryGetValue(property, out TextureAsset original) || original == null ||
                !original.name.StartsWith(expectedPrefix, StringComparison.Ordinal)) return;
            var layer = new RoadAtlasTextureLayer(property, original.name, isSrgb);
            TextureAsset replacement = GetOrCreateConcreteSidewalkAtlasTexture(ruleId, cache, original, property,
                layer, destinationTemplate);
            if (replacement == null) return;
            textures[property] = replacement;
            changedMaps++;
            /* Mod.Log.InfoFormat("Road ConcreteSidewalk atlas map replaced: property='{0}', source='{1}', replacement='{2}'",
                property, original.name, replacement.name); */
        }

        // The updated game keeps the sidewalk, curb and median in one shared
        // ConcreteSidewalk map laid out like the old RoadEU atlas. Compose it
        // per region so each area gets its own replacement source instead of
        // tiling the sidewalk texture across the whole shared map. Regions
        // without a registered source keep their original content.
        private TextureAsset GetOrCreateConcreteSidewalkAtlasTexture(int ruleId, RulePrefabCache cache,
            TextureAsset originalAtlasAsset, string property, RoadAtlasTextureLayer layer,
            Material destinationTemplate)
        {
            return GetOrCreateComposedRoadAtlasTexture(ruleId, cache, originalAtlasAsset, property, layer,
                "concrete-sidewalk", RoadAtlasRegions.RoadEu
                    .Where(candidate => candidate.Id == "inner-curb" || candidate.Id == "sidewalk" ||
                        candidate.Id == "outer-curb" || candidate.Id == "median")
                    .Select(region => (region, RoadAtlasRegions.GetReplacementSourceRegionId(region.Id))),
                destinationTemplate);
        }

        private TextureAsset GetOrCreateComposedRoadAtlasTexture(int ruleId, RulePrefabCache cache,
            TextureAsset originalAtlasAsset, string property, RoadAtlasTextureLayer layer,
            string cacheKeyPrefix,
            IEnumerable<(RoadAtlasRegion Region, string SourceRegionId)> targetRegions,
            Material destinationTemplate)
        {
            // The pedestrian transition atlas is only 512px wide, so a 1024px
            // replacement source is minified ~6x into its narrow strips and
            // looks blurred. Bake this atlas at a higher resolution so the
            // strips carry more pixels at the same world density: the game
            // samples by normalized UVs, so a larger canvas with the strips at
            // the same normalized positions simply holds more detail.
            int supersample = string.Equals(cacheKeyPrefix, "tiled-transition", StringComparison.Ordinal)
                ? 4
                : 1;
            string sourceKey = originalAtlasAsset.id.ToString();
            var replacements = new List<(RoadAtlasRegion Region, string SourceRegionId,
                TextureAsset Asset, Texture Texture, float SourceUvScale,
                float CalibrationUvScale, float UvScaleMultiplier)>();
            foreach ((RoadAtlasRegion Region, string SourceRegionId) targetRegion in targetRegions)
            {
                string destination = cacheKeyPrefix == "tiled-transition"
                    ? property
                    : targetRegion.Region.GetDestinationProperty(property);
                if (!RoadTextureSourceRegistry.TryGet(ruleId, targetRegion.SourceRegionId, destination,
                        out TextureAsset targetAsset, out Texture targetTexture))
                    continue;
                float sourceUvScale = 1f;
                float calibrationUvScale = RoadTextureCalibrationUvScale;
                if (RoadTextureSourceRegistry.TryGetMaterialParameters(ruleId, targetRegion.SourceRegionId,
                        out RoadSurfaceMaterialParameters sourceParameters))
                {
                    sourceUvScale = Mathf.Abs(sourceParameters.TextureUvScale);
                    if (sourceUvScale <= 0.0001f) sourceUvScale = 1f;
                }
                float uvScaleMultiplier = calibrationUvScale / sourceUvScale;
                replacements.Add((ScaleRoadAtlasRegion(targetRegion.Region, supersample),
                    targetRegion.SourceRegionId,
                    targetAsset, targetTexture, sourceUvScale, calibrationUvScale,
                    uvScaleMultiplier));
            }
            if (replacements.Count == 0)
            {
                /* if (property == "_NormalMap")
                    Mod.Log.WarnFormat("Road normal atlas skipped: no replacement normal source, ruleId={0}, atlas='{1}'",
                        ruleId, cacheKeyPrefix); */
                return null;
            }

            string scaleKey = string.Join(";", replacements.Select(replacement =>
                replacement.SourceRegionId + "=" + replacement.SourceUvScale.ToString("R", CultureInfo.InvariantCulture) +
                "/" + replacement.CalibrationUvScale.ToString("R", CultureInfo.InvariantCulture)));
            string replacementSourceKey = string.Join(";", replacements.Select(replacement =>
                replacement.SourceRegionId + "=" +
                (replacement.Asset != null
                    ? "asset:" + replacement.Asset.id
                    : replacement.Texture != null
                        ? "texture:" + replacement.Texture.GetInstanceID().ToString(CultureInfo.InvariantCulture)
                        : "none")));
            string cacheKey = cacheKeyPrefix + "|bakeVersion=" + RoadTextureBakeVersion + "|" + property + "|" + sourceKey +
                "|scales=" + scaleKey + "|replacementSources=" + replacementSourceKey;
            if (cache.CapturedTextures.TryGetValue(cacheKey, out TextureAsset cached)) return cached;

            Texture2D originalAtlas = null;
            bool loadedOriginal = false;
            Texture2D result = null;
            try
            {
                originalAtlas = originalAtlasAsset.Load<Texture2D>(0, TextureAsset.KeepOnCPU.Object);
                loadedOriginal = originalAtlas != null;
                if (originalAtlas == null) return null;

                int canvasWidth = originalAtlas.width * supersample;
                int canvasHeight = originalAtlas.height * supersample;

                RenderTexture previous = RenderTexture.active;
                RenderTexture targetAtlas = null;
                RenderTexture maskCompositionTarget = null;
                Material blitMaterial = null;
                try
                {
                    targetAtlas = RenderTexture.GetTemporary(canvasWidth, canvasHeight, 0,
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
                        RoadTextureScaleType scaleType = GetRoadAtlasScaleType(cacheKeyPrefix,
                            replacement.SourceRegionId);
                        float coefficient = GetRoadTextureScaleMultiplier(scaleType) *
                            RoadAtlasScaleAdjustment;
                        if (IsPedestrianStreetScaleType(scaleType))
                            coefficient *= PedestrianStreetScaleAdjustment;
                        float atlasTileScaleMultiplier = coefficient * replacement.UvScaleMultiplier * supersample;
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
                            if (target == null)
                            {
                                /* Mod.Log.WarnFormat(
                                    "Road atlas replacement source could not be loaded: ruleId={0}, region='{1}', property='{2}', assetId='{3}', asset='{4}', materialTexture='{5}'",
                                    ruleId, replacement.SourceRegionId, property,
                                    replacement.Asset?.id.ToString() ?? "<none>",
                                    replacement.Asset?.name ?? "<no asset>",
                                    replacement.Texture?.name ?? "<none>"); */;
                                continue;
                            }

                            if (property == "_BaseColorMap" || property == "_WorldspaceAlbedo")
                            {
                                LogRoadTextureTilingInputs(ruleId, replacement.SourceRegionId, property,
                                    target, replacement.SourceUvScale, replacement.Region.Width,
                                    destinationTemplate);
                                RoadAtlasTileLayout layout = CalculateRoadAtlasTileLayout(target,
                                    replacement.Region, canvasWidth, canvasHeight,
                                    atlasTileScaleMultiplier);
                                float sourceWhRatio = target.width / (float)Mathf.Max(1, target.height);
                                /* Mod.Log.InfoFormat(
                                    "Road atlas tiling calculation: ruleId={0}, region='{1}', source={2}x{3}, canvas={4}x{5}, block={6}x{7}, scaleType={8}, calibrationUvScale={9}, uvScale={10}, uvScaleMultiplier={11:F6}, coefficient={12:F6}, effectiveScaleMultiplier={13:F6}, resolutionMultiplier={14:F6}, sourceWHRatio={15:F6}, tileWidth=sourceWidth*effectiveScaleMultiplier*resolutionMultiplier={16:F2}, tileHeight=tileWidth/sourceWHRatio={17:F2}, repeats={18}x{19}, finalColumnSourceU1={20:F4}",
                                    ruleId, replacement.SourceRegionId, target.width, target.height,
                                    originalAtlas.width, originalAtlas.height, replacement.Region.Width,
                                    replacement.Region.GetHeight(originalAtlas.height), scaleType,
                                    replacement.CalibrationUvScale, replacement.SourceUvScale,
                                    replacement.UvScaleMultiplier, coefficient, atlasTileScaleMultiplier,
                                    RoadTextureCalibrationWidth / Mathf.Max(1f, target.width), sourceWhRatio,
                                    layout.TileWidth, layout.TileHeight, layout.TilesX, layout.TilesY,
                                    layout.FinalColumnSourceU1); */;
                            }

                            bool copyMaskAlphaOnly = property == "_MaskMap";
                            /* if (copyMaskAlphaOnly)
                                Mod.Log.InfoFormat("Road atlas mask copy: copying alpha only, preserving destination RGB, atlas='{0}', sourceRegion='{1}', regionX={2}, width={3}",
                                    cacheKeyPrefix, replacement.SourceRegionId, replacement.Region.X,
                                    replacement.Region.Width); */
                            DrawRoadAtlasReplacement(targetAtlas, blitMaterial, target, replacement.Region,
                                layer.IsSrgb, atlasTileScaleMultiplier);
                        }
                        finally
                        {
                            if (loadedTargetAsset) replacement.Asset.Unload();
                        }
                    }

                    // One GPU->CPU readback for the completed atlas, instead
                    // of one readback for the original and every replacement.
                    RenderTexture readbackTarget = targetAtlas;
                    if (property == "_MaskMap")
                    {
                        maskCompositionTarget = RenderTexture.GetTemporary(canvasWidth, canvasHeight, 0,
                            RenderTextureFormat.ARGB32,
                            layer.IsSrgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                        if (!SurfaceTextureGpu.ComposeMaskAlphaOnly(originalAtlas, targetAtlas,
                                maskCompositionTarget, layer.IsSrgb))
                            return null;
                        readbackTarget = maskCompositionTarget;
                    }

                    RenderTexture.active = readbackTarget;
                    result = new Texture2D(canvasWidth, canvasHeight, TextureFormat.RGBA32,
                        originalAtlas.mipmapCount > 1, !layer.IsSrgb)
                    {
                        name = "RoadAtlas_Rule_" + ruleId + "_" + cacheKeyPrefix + "_" + property,
                        wrapModeU = originalAtlas.wrapModeU,
                        wrapModeV = originalAtlas.wrapModeV,
                        filterMode = originalAtlas.filterMode,
                        anisoLevel = originalAtlas.anisoLevel,
                    };
                    result.ReadPixels(new Rect(0, 0, canvasWidth, canvasHeight), 0, 0, false);
                    result.Apply(updateMipmaps: originalAtlas.mipmapCount > 1, makeNoLongerReadable: false);
                    string variantHash = ShortHash(cache.VariantKey);
                    string atlasInputHash = ShortHash(cacheKey);
                    string assetName = "RoadAtlas_Rule_" + ruleId + "_" + cacheKeyPrefix + "_" + variantHash +
                        "_" + atlasInputHash + "_" + property;
                    TextureAsset registered = cache.RuntimeAssetDatabase.AddAsset<TextureAsset, Texture>(
                        AssetDataPath.Create("Replacement Solutions Runtime", assetName), result,
                        CreateRuntimeGuid("Texture/" + cacheKeyPrefix + "Atlas/" + cache.VariantKey + "/" +
                            atlasInputHash + "/" + property));
                    if (registered == null) return null;
                    cache.CapturedTextures[cacheKey] = registered;
                    result = null;
                    return registered;
                }
                finally
                {
                    RenderTexture.active = previous;
                    if (blitMaterial != null) UnityEngine.Object.Destroy(blitMaterial);
                    if (maskCompositionTarget != null) RenderTexture.ReleaseTemporary(maskCompositionTarget);
                    if (targetAtlas != null) RenderTexture.ReleaseTemporary(targetAtlas);
                }
            }
            catch (Exception /* exception */)
            {
                if (property == "_NormalMap")
                    /* Mod.Log.Error(exception, "Could not compose " + cacheKeyPrefix + " road normal atlas"); */ { }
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

        private static void LogRoadTextureTilingInputs(int ruleId, string region, string destinationProperty,
            Texture sourceTexture, float surfaceUvScale, int blockWidth, Material destinationTemplate)
        {
            if (sourceTexture == null) return;
            string workingTextureProperty = destinationProperty.StartsWith("_Worldspace", StringComparison.Ordinal)
                ? "_WorldspaceAlbedo"
                : "_BaseColorMap";
            Vector2 materialTextureScale = GetMaterialTextureScale(destinationTemplate, workingTextureProperty);
            Vector2 sourceMaterialTextureScale = Vector2.one;
            if (RoadTextureSourceRegistry.TryGetMaterialParameters(ruleId, region,
                    out RoadSurfaceMaterialParameters sourceParameters) &&
                sourceParameters.TextureScales.TryGetValue(workingTextureProperty,
                    out Vector2 capturedSourceMaterialTextureScale))
            {
                sourceMaterialTextureScale = capturedSourceMaterialTextureScale;
            }
            /* Mod.Log.InfoFormat(
                "Road texture tiling inputs: ruleId={0}, region='{1}', replacementResolution={2}x{3}, surfaceUvScale={4}, blockWidth={5}, materialTexture='{6}', sourceMaterialTextureScale=({7},{8}), destinationMaterialTextureScale=({9},{10})",
                ruleId, region, sourceTexture.width, sourceTexture.height, surfaceUvScale, blockWidth,
                workingTextureProperty, sourceMaterialTextureScale.x, sourceMaterialTextureScale.y,
                materialTextureScale.x, materialTextureScale.y); */;
        }

        private static Vector2 GetMaterialTextureScale(Material material, string textureProperty)
        {
            if (material == null || !material.HasProperty(Shader.PropertyToID(textureProperty)))
                return Vector2.one;
            return material.GetTextureScale(textureProperty);
        }

        private static RoadTextureScaleType GetRoadAtlasScaleType(string atlasKind,
            string sourceRegionId)
        {
            if (string.Equals(atlasKind, "tiled-transition", StringComparison.Ordinal))
                return RoadTextureScaleType.TransitionTilesAtlas;
            if (string.Equals(atlasKind, "tiled-road", StringComparison.Ordinal))
                return string.Equals(sourceRegionId, "tiled", StringComparison.Ordinal)
                    ? RoadTextureScaleType.PedestrianTiledAtlas
                    : RoadTextureScaleType.TiledMedian;
            return RoadTextureScaleType.RoadEuAtlas;
        }

        private static RoadTextureScaleType GetWorldspaceScaleType(string region)
        {
            if (string.Equals(region, "roadway", StringComparison.Ordinal) ||
                string.Equals(region, "grass", StringComparison.Ordinal))
                return RoadTextureScaleType.RoadwayGrassWorldspace;
            if (string.Equals(region, "sidewalk", StringComparison.Ordinal))
                return RoadTextureScaleType.RoadEuSidewalkWorldspace;
            if (string.Equals(region, "gravel", StringComparison.Ordinal))
                return RoadTextureScaleType.GravelWorldspace;
            if (string.Equals(region, "ruts", StringComparison.Ordinal))
                return RoadTextureScaleType.RoadwayGrassWorldspace;
            if (string.Equals(region, "rail", StringComparison.Ordinal))
                return RoadTextureScaleType.RailroadWorldspace;
            if (string.Equals(region, "tram", StringComparison.Ordinal))
                return RoadTextureScaleType.TramTrackWorldspace;
            if (string.Equals(region, "bike", StringComparison.Ordinal))
                return RoadTextureScaleType.BicyclePathWorldspace;
            if (string.Equals(region, "tiled", StringComparison.Ordinal) ||
                string.Equals(region, "tiled-median", StringComparison.Ordinal))
                return RoadTextureScaleType.PedestrianTiledWorldspace;
            if (string.Equals(region, "tallinn", StringComparison.Ordinal))
                return RoadTextureScaleType.PedestrianPathWorldspace;
            return RoadTextureScaleType.RoadWorldspace;
        }

        private static bool HasAtlasVariant(RoadTextureScaleType scaleType)
        {
            return scaleType == RoadTextureScaleType.RoadEuSidewalkWorldspace ||
                scaleType == RoadTextureScaleType.PedestrianTiledWorldspace;
        }

        private static bool IsPedestrianStreetScaleType(RoadTextureScaleType scaleType)
        {
            return scaleType == RoadTextureScaleType.PedestrianTiledWorldspace ||
                scaleType == RoadTextureScaleType.PedestrianTiledAtlas ||
                scaleType == RoadTextureScaleType.TiledMedian ||
                scaleType == RoadTextureScaleType.PedestrianSidewalk ||
                scaleType == RoadTextureScaleType.TransitionTilesAtlas;
        }

        private static float GetRoadTextureScaleMultiplier(RoadTextureScaleType scaleType)
        {
            switch (scaleType)
            {
                case RoadTextureScaleType.RoadWorldspace:
                    return 1f;
                case RoadTextureScaleType.RoadwayGrassWorldspace:
                    return 1f / 4f;
                case RoadTextureScaleType.RoadEuSidewalkWorldspace:
                    return 8f / 63f;
                case RoadTextureScaleType.GravelWorldspace:
                    return 1f;
                case RoadTextureScaleType.RailroadWorldspace:
                    return 1f;
                case RoadTextureScaleType.TramTrackWorldspace:
                    return 1f;
                case RoadTextureScaleType.BicyclePathWorldspace:
                    return 1f;
                case RoadTextureScaleType.PedestrianPathWorldspace:
                    return 1f;
                case RoadTextureScaleType.PedestrianTiledWorldspace:
                    return 1f;
                case RoadTextureScaleType.PedestrianTiledAtlas:
                    return 1f;
                // RoadEuAtlas carries the highway sidewalk, curb and median to
                // the RoadEU/ConcreteSidewalk atlases; these are paved 25/3
                // times larger than the base atlas scale. The pedestrian
                // atlases (TiledMedian, PedestrianSidewalk,
                // TransitionTilesAtlas) keep the base atlas scale.
                case RoadTextureScaleType.RoadEuAtlas:
                    return 25f / 126f;
                // TiledMedian carries the pedestrian Tiled Median and Curb
                // tiles of the tiled-road atlas; TransitionTilesAtlas carries
                // the pedestrian Transition and Median End tiles. Both are
                // pedestrian-only scale types (the highway sidewalk/curb/median
                // go through RoadEuAtlas), so scaling them here by 1/4 does not
                // touch the same-named highway coefficients.
                case RoadTextureScaleType.TiledMedian:
                    return 1f / 4f;
                case RoadTextureScaleType.PedestrianSidewalk:
                    return 1f;
                case RoadTextureScaleType.TransitionTilesAtlas:
                    return 4f / 25f;
                default:
                    return 1f;
            }
        }

        private static Vector2 GetReplacementTextureTileSize(float sourceWidth, float sourceHeight,
            float tileScaleMultiplier = 1f)
        {
            sourceWidth = Mathf.Max(1f, sourceWidth);
            sourceHeight = Mathf.Max(1f, sourceHeight);
            tileScaleMultiplier = Mathf.Max(0.0001f, tileScaleMultiplier);

            float resolutionMultiplier = RoadTextureCalibrationWidth / sourceWidth;
            float tileWidth = Mathf.Max(1f, sourceWidth * tileScaleMultiplier * resolutionMultiplier);
            float sourceWhRatio = sourceWidth / sourceHeight;
            float tileHeight = Mathf.Max(1f, tileWidth / sourceWhRatio);
            return new Vector2(
                tileWidth,
                tileHeight);
        }

        private static Vector2 GetWorldspaceReplacementTextureTileSize(float sourceWidth, float sourceHeight,
            int destinationWidth, float tileScaleMultiplier)
        {
            sourceWidth = Mathf.Max(1f, sourceWidth);
            sourceHeight = Mathf.Max(1f, sourceHeight);
            destinationWidth = Mathf.Max(1, destinationWidth);
            tileScaleMultiplier = Mathf.Max(0.0001f, tileScaleMultiplier);

            float tileWidth = destinationWidth * tileScaleMultiplier;
            float sourceWhRatio = sourceWidth / sourceHeight;
            return new Vector2(Mathf.Max(1f, tileWidth),
                Mathf.Max(1f, tileWidth / sourceWhRatio));
        }

        // Returns a copy of the region with all pixel geometry (position, size,
        // bleed) multiplied by the atlas supersample factor, so a region defined
        // for the original atlas maps to the same normalized area of a larger
        // canvas. Regions that are not supersampled (factor <= 1) are returned
        // unchanged.
        private static RoadAtlasRegion ScaleRoadAtlasRegion(RoadAtlasRegion region, int factor)
        {
            if (region == null || factor <= 1) return region;
            return new RoadAtlasRegion(region.Id, region.Name,
                region.X * factor, region.Y * factor, region.Width * factor, region.Height * factor,
                region.UsesFullTextureHeight, region.ScaleMode,
                region.BleedLeft * factor, region.BleedRight * factor,
                region.BleedTop * factor, region.BleedBottom * factor,
                region.ColorTextureProperty, region.NormalTextureProperty, region.MaskTextureProperty,
                region.IsStandaloneMaterialRegion);
        }

        private static RoadAtlasTileLayout CalculateRoadAtlasTileLayout(Texture source,
            RoadAtlasRegion region, int atlasWidth, int atlasHeight,
            float tileScaleMultiplier = 1f)
        {
            int regionHeight = region.GetHeight(atlasHeight);
            int regionWidth = Mathf.Max(1, region.Width);
            int cropWidth = Mathf.Max(1, source.width);
            int cropHeight = Mathf.Max(1, source.height);
            float sourceU1 = cropWidth / (float)source.width;
            // A complete tile always samples the complete source texture. The
            // target block must never define a tile's size: doing that makes
            // every strip fit an exact number of repeats, e.g. a 1024-pixel
            // texture was squeezed into 5.4 pixels in a 27-pixel curb.
            // Only the final tile is cropped by the block boundary.
            Vector2 tileSize = GetReplacementTextureTileSize(cropWidth, cropHeight, tileScaleMultiplier);
            int tilesX = Mathf.Max(1, Mathf.CeilToInt(regionWidth / tileSize.x));
            float finalColumnWidth = regionWidth - (tilesX - 1) * tileSize.x;
            float finalColumnSourceU1 = sourceU1 * Mathf.Clamp01(finalColumnWidth / tileSize.x);
            return new RoadAtlasTileLayout(
                tileSize.x,
                tileSize.y,
                sourceU1,
                finalColumnSourceU1,
                tilesX,
                Mathf.Max(1, Mathf.CeilToInt(regionHeight / tileSize.y)));
        }

        private static void DrawRoadAtlasReplacement(RenderTexture atlas, Material material, Texture source,
            RoadAtlasRegion region, bool isSrgb, float tileScaleMultiplier = 1f)
        {
            int atlasWidth = atlas.width;
            int atlasHeight = atlas.height;
            int regionHeight = region.GetHeight(atlasHeight);
            int left = Mathf.Clamp(region.X, 0, atlasWidth - 1);
            int right = Mathf.Clamp(region.X + region.Width, left + 1, atlasWidth);
            int bottom = Mathf.Clamp(atlasHeight - region.Y - regionHeight, 0, atlasHeight - 1);
            int top = Mathf.Clamp(atlasHeight - region.Y, bottom + 1, atlasHeight);
            int regionWidth = right - left;
            int cropWidth = source.width;
            int cropHeight = source.height;
            cropWidth = Mathf.Max(1, cropWidth);
            cropHeight = Mathf.Max(1, cropHeight);
            int sourceBottom = source.height - cropHeight;
            RoadAtlasTileLayout layout = CalculateRoadAtlasTileLayout(source, region, atlasWidth, atlasHeight,
                tileScaleMultiplier);
            float sourceU1 = layout.SourceU1;
            float tileWidth = layout.TileWidth;
            float tileHeight = layout.TileHeight;
            int stripWidth = Mathf.Min(4, cropWidth);
            int stripHeight = Mathf.Min(4, cropHeight);

            // When a replacement tile is minified into a narrow atlas strip
            // (e.g. a 1024px source squeezed into the 43px Median End strip),
            // sampling the source with a single bilinear tap smears it. Custom
            // textures are loaded without mipmaps, so build a mipmapped copy
            // for the draw whenever the source is downsampled significantly.
            // Game textures already carry mipmaps and are used directly.
            float sourcePxPerAtlasX = tileWidth > 0.0001f ? cropWidth / tileWidth : 1f;
            float sourcePxPerAtlasY = tileHeight > 0.0001f ? cropHeight / tileHeight : 1f;
            Texture sampleTexture = source;
            Texture2D mipmappedSource = null;
            if (source.mipmapCount <= 1 &&
                Mathf.Max(sourcePxPerAtlasX, sourcePxPerAtlasY) > 1.25f)
            {
                mipmappedSource = CreateMipmappedAtlasSource(source, isSrgb);
                if (mipmappedSource != null) sampleTexture = mipmappedSource;
            }

            RenderTexture previous = RenderTexture.active;
            bool previousSrgbWrite = GL.sRGBWrite;
            try
            {
                Graphics.SetRenderTarget(atlas);
                RenderTexture.active = atlas;
                GL.sRGBWrite = isSrgb;
                GL.PushMatrix();
                GL.LoadPixelMatrix(0f, atlasWidth, 0f, atlasHeight);
                material.SetTexture("_MainTex", sampleTexture);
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
                    float rowSourceU1 = sourceU1;
                    for (float x = left; x < right; x += tileWidth)
                    {
                        float width = Mathf.Min(tileWidth, right - x);
                        float tileSourceU1 = sourceU1 * width / tileWidth;
                        rowSourceU1 = tileSourceU1;
                        DrawRoadAtlasQuad(x, y, width, height, 0f, v0, tileSourceU1, v1);
                    }

                    // GPU edge bleed: stretch the four-pixel source strip,
                    // instead of sampling and interpolating every atlas pixel.
                    if (region.BleedLeft > 0)
                        DrawRoadAtlasQuad(left - region.BleedLeft, y, region.BleedLeft, height,
                            stripWidth / (float)source.width, v0, 0f, v1);
                    if (region.BleedRight > 0)
                        DrawRoadAtlasQuad(right, y, region.BleedRight, height,
                            rowSourceU1, v0, Mathf.Max(0f, rowSourceU1 - stripWidth / (float)source.width), v1);
                }

                if (region.BleedBottom > 0)
                {
                    float v0 = (sourceBottom + stripHeight) / (float)source.height;
                    float v1 = sourceBottom / (float)source.height;
                    DrawRoadAtlasTiledRow(left, right, bottom - region.BleedBottom, region.BleedBottom,
                        tileWidth, sourceU1, v0, v1);
                }
                if (region.BleedTop > 0)
                {
                    float v0 = (sourceBottom + cropHeight) / (float)source.height;
                    float v1 = (sourceBottom + cropHeight - stripHeight) / (float)source.height;
                    DrawRoadAtlasTiledRow(left, right, top, region.BleedTop,
                        tileWidth, sourceU1, v0, v1);
                }
                GL.PopMatrix();
            }
            finally
            {
                GL.sRGBWrite = previousSrgbWrite;
                RenderTexture.active = previous;
                if (mipmappedSource != null) UnityEngine.Object.Destroy(mipmappedSource);
            }
        }

        // A trilinear, mipmapped copy of the source so a minified atlas tile is
        // downsampled once by the GPU from a proper mip chain instead of being
        // aliased by a single bilinear tap on a mip-less texture.
        private static Texture2D CreateMipmappedAtlasSource(Texture source, bool isSrgb)
        {
            if (source == null || source.width <= 0 || source.height <= 0) return null;
            RenderTexture previous = RenderTexture.active;
            RenderTexture temp = null;
            Texture2D copy = null;
            try
            {
                temp = RenderTexture.GetTemporary(source.width, source.height, 0,
                    RenderTextureFormat.ARGB32,
                    isSrgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                Graphics.Blit(source, temp);
                RenderTexture.active = temp;
                copy = new Texture2D(source.width, source.height, TextureFormat.RGBA32,
                    mipChain: true, linear: !isSrgb)
                {
                    name = source.name + " (mips)",
                    wrapModeU = source.wrapModeU,
                    wrapModeV = source.wrapModeV,
                    filterMode = FilterMode.Trilinear,
                    anisoLevel = Mathf.Max(4, source.anisoLevel),
                };
                copy.ReadPixels(new Rect(0, 0, source.width, source.height), 0, 0, false);
                copy.Apply(updateMipmaps: true, makeNoLongerReadable: false);
                return copy;
            }
            catch
            {
                if (copy != null) UnityEngine.Object.Destroy(copy);
                return null;
            }
            finally
            {
                RenderTexture.active = previous;
                if (temp != null) RenderTexture.ReleaseTemporary(temp);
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

        // Same as DrawRoadAtlasQuad but with the texture axes swapped: the
        // destination X axis samples the source V axis and the destination Y
        // axis samples the source U axis, turning the tile by 90 degrees to
        // match the orientation the game uses for its worldspace UVs.
        private static void DrawRoadAtlasQuadRotated(float x, float y, float width, float height,
            float u1, float v1)
        {
            GL.Begin(GL.QUADS);
            GL.TexCoord2(0f, 0f);
            GL.Vertex3(x, y, 0f);
            GL.TexCoord2(0f, v1);
            GL.Vertex3(x + width, y, 0f);
            GL.TexCoord2(u1, v1);
            GL.Vertex3(x + width, y + height, 0f);
            GL.TexCoord2(u1, 0f);
            GL.Vertex3(x, y + height, 0f);
            GL.End();
        }

        private static void DrawRoadAtlasTiledRow(float left, float right, float y, float height,
            float tileWidth, float sourceU1, float v0, float v1)
        {
            for (float x = left; x < right; x += tileWidth)
            {
                float width = Mathf.Min(tileWidth, right - x);
                float tileSourceU1 = sourceU1 * width / tileWidth;
                DrawRoadAtlasQuad(x, y, width, height, 0f, v0, tileSourceU1, v1);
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

        private TextureAsset GetOrCreateTiledReplacementTexture(int ruleId, RulePrefabCache cache, string region,
            string destinationProperty, TextureAsset originalDestinationAsset, RoadAtlasTextureLayer layer,
            Material destinationTemplate)
        {
            if (!RoadTextureSourceRegistry.TryGet(ruleId, region, destinationProperty, out TextureAsset sourceAsset, out Texture sourceTexture))
            {
                if (region == "ruts")
                    /* Mod.Log.WarnFormat("Road rut replacement source texture was not captured: ruleId={0}, destination='{1}'",
                        ruleId, destinationProperty); */ { }
                return null;
            }
            if (originalDestinationAsset == null) return null;

            float sourceUvScale = 1f;
            float calibrationUvScale = RoadTextureCalibrationUvScale;
            if (RoadTextureSourceRegistry.TryGetMaterialParameters(ruleId, region,
                    out RoadSurfaceMaterialParameters sourceParameters))
            {
                sourceUvScale = Mathf.Abs(sourceParameters.TextureUvScale);
                if (sourceUvScale <= 0.0001f) sourceUvScale = 1f;
            }
            if (calibrationUvScale <= 0.0001f) calibrationUvScale = sourceUvScale;
            float uvScaleMultiplier = calibrationUvScale / sourceUvScale;

            string sourceId = sourceAsset != null ? sourceAsset.id.ToString() : sourceTexture != null ? sourceTexture.GetInstanceID().ToString() : "none";
            string destinationId = originalDestinationAsset.id.ToString();
            string key = cache.VariantKey + "|bakeVersion=" + RoadTextureBakeVersion + "|" + region + "|" + destinationProperty + "|" + sourceId +
                "|destination=" + destinationId + "|calibrationUvScale=" + calibrationUvScale.ToString("R", CultureInfo.InvariantCulture) +
                "|sourceUvScale=" + sourceUvScale.ToString("R", CultureInfo.InvariantCulture);
            string cacheKey = "bakeVersion=" + RoadTextureBakeVersion + "|" + region + "|" + destinationProperty + "|" + sourceId + "|destination=" + destinationId +
                "|calibrationUvScale=" + calibrationUvScale.ToString("R", CultureInfo.InvariantCulture) +
                "|sourceUvScale=" + sourceUvScale.ToString("R", CultureInfo.InvariantCulture);
            if (cache.CapturedTextures.TryGetValue(cacheKey, out TextureAsset cached)) return cached;

            bool loadedSourceAsset = false;
            bool loadedDestinationAsset = false;
            Texture2D destinationTexture = null;
            if (sourceAsset != null)
            {
                sourceTexture = sourceAsset.Load<Texture2D>(0, TextureAsset.KeepOnCPU.Object);
                loadedSourceAsset = true;
            }
            if (sourceTexture == null)
            {
                if (loadedSourceAsset) sourceAsset.Unload();
                return null;
            }

            destinationTexture = originalDestinationAsset.Load<Texture2D>(0, TextureAsset.KeepOnCPU.Object);
            loadedDestinationAsset = true;
            if (destinationTexture == null)
            {
                if (loadedDestinationAsset) originalDestinationAsset.Unload();
                if (loadedSourceAsset) sourceAsset.Unload();
                return null;
            }
            if (sourceTexture.width <= 0 || sourceTexture.height <= 0 ||
                destinationTexture.width <= 0 || destinationTexture.height <= 0)
            {
                if (loadedDestinationAsset) originalDestinationAsset.Unload();
                if (loadedSourceAsset) sourceAsset.Unload();
                return null;
            }

            if (destinationProperty == "_WorldspaceAlbedo")
            {
                LogRoadTextureTilingInputs(ruleId, region, destinationProperty,
                    sourceTexture, sourceUvScale, destinationTexture.width, destinationTemplate);
            }

            Texture2D copy = null;
            RenderTexture target = null;
            RenderTexture maskCompositionTarget = null;
            RenderTexture previous = RenderTexture.active;
            bool previousSrgbWrite = GL.sRGBWrite;
            Material blitMaterial = null;
            try
            {
                bool isSrgb = layer.IsSrgb;
                bool copyMaskAlphaOnly = destinationProperty == "_MaskMap" ||
                    destinationProperty == "_WorldspaceMaskMap";
                bool trackDecal = originalDestinationAsset.name.StartsWith("BikeLane150cm_", StringComparison.OrdinalIgnoreCase) ||
                    originalDestinationAsset.name.StartsWith("TramRailsBase_", StringComparison.OrdinalIgnoreCase);
                target = RenderTexture.GetTemporary(destinationTexture.width, destinationTexture.height, 0,
                    RenderTextureFormat.ARGB32, isSrgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                target.filterMode = destinationTexture.filterMode;
                target.wrapModeU = destinationTexture.wrapModeU;
                target.wrapModeV = destinationTexture.wrapModeV;

                blitMaterial = CreateRoadAtlasBlitMaterial();
                if (blitMaterial == null) return null;
                Graphics.SetRenderTarget(target);
                RenderTexture.active = target;
                GL.sRGBWrite = isSrgb;
                // Match the road-atlas path: start from the destination map
                // and draw the replacement texture over it. This is
                // important for non-square track/decal maps, where clearing
                // the target and treating the replacement as a standalone
                // square changes the visible stretch/alpha behavior.
                Graphics.Blit(destinationTexture, target);
                Graphics.SetRenderTarget(target);
                RenderTexture.active = target;
                GL.sRGBWrite = isSrgb;

                RoadTextureScaleType scaleType = GetWorldspaceScaleType(region);
                float coefficient = GetRoadTextureScaleMultiplier(scaleType);
                coefficient *= RoadWorldspaceScaleAdjustment;
                if (HasAtlasVariant(scaleType))
                    coefficient *= RoadAtlasScaleAdjustment;
                if (IsPedestrianStreetScaleType(scaleType))
                    coefficient *= PedestrianStreetScaleAdjustment;
                if (scaleType == RoadTextureScaleType.RailroadWorldspace)
                    coefficient *= RailroadScaleAdjustment;
                if (scaleType == RoadTextureScaleType.TramTrackWorldspace)
                    coefficient *= TramTrackScaleAdjustment;
                if (scaleType == RoadTextureScaleType.BicyclePathWorldspace)
                {
                    coefficient *= BicyclePathScaleAdjustment;
                    coefficient *= originalDestinationAsset.name.StartsWith("BikeConcrete_", StringComparison.OrdinalIgnoreCase) &&
                        !originalDestinationAsset.name.StartsWith("BikeConcrete_Worldspace", StringComparison.OrdinalIgnoreCase)
                            ? 5f / 16f : 3f / 2f;
                    if (originalDestinationAsset.name.StartsWith("BikeConcrete_Worldspace", StringComparison.OrdinalIgnoreCase))
                        coefficient *= 2f;
                    else if (originalDestinationAsset.name.StartsWith("BikeConcrete_", StringComparison.OrdinalIgnoreCase))
                        coefficient *= 9f / 2f;
                    else if (originalDestinationAsset.name.StartsWith("BikeLane150cm_", StringComparison.OrdinalIgnoreCase))
                        coefficient *= 4f / 7f;
                }
                if (scaleType == RoadTextureScaleType.PedestrianPathWorldspace)
                    coefficient *= PedestrianPathScaleAdjustment;
                if (scaleType == RoadTextureScaleType.GravelWorldspace)
                    coefficient *= GravelScaleAdjustment;
                if (string.Equals(region, "ruts", StringComparison.Ordinal))
                    coefficient *= RoadRutScaleAdjustment;
                float appliedUvScaleMultiplier = uvScaleMultiplier;
                // _WorldspaceUVScale transfer is temporarily disabled, so the
                // scale compensation is applied in the generated texture only
                // for regions that also have an atlas representation.
                float tileScaleMultiplier = coefficient * appliedUvScaleMultiplier;
                // The game samples _Worldspace* maps with UVs whose axes are
                // swapped relative to the source texture orientation, so the
                // replacement must be tiled rotated by 90 degrees. The tile
                // aspect then follows the swapped source dimensions.
                bool rotateWorldspace = destinationProperty.StartsWith("_Worldspace", StringComparison.Ordinal);
                int tileSizeSourceWidth = rotateWorldspace ? sourceTexture.height : sourceTexture.width;
                int tileSizeSourceHeight = rotateWorldspace ? sourceTexture.width : sourceTexture.height;
                Vector2 tileSize = scaleType == RoadTextureScaleType.TramTrackWorldspace ||
                    scaleType == RoadTextureScaleType.BicyclePathWorldspace
                    ? GetReplacementTextureTileSize(tileSizeSourceWidth, tileSizeSourceHeight, tileScaleMultiplier)
                    : GetWorldspaceReplacementTextureTileSize(tileSizeSourceWidth, tileSizeSourceHeight,
                        destinationTexture.width, tileScaleMultiplier);
                float tileHeight = tileSize.y;
                float tileWidth = tileSize.x;
                if (region == "bike" &&
                    originalDestinationAsset.name.StartsWith("BikeLane150cm_", StringComparison.OrdinalIgnoreCase))
                    tileWidth *= 4f;
                if (cache.IsRoadEuRule && (region == "bike" || region == "roadway"))
                    /* Mod.Log.InfoFormat("Highway bike tiling diagnostic: rule={0}, region='{1}', property='{2}', destination='{3}', source='{4}', sourceSize={5}x{6}, destinationSize={7}x{8}, uvScale={9}, uvMultiplier={10}, coefficient={11}, tile={12}x{13}, widthAdjustment={14}, shader='{15}', textureScale={16}",
                        ruleId, region, destinationProperty, originalDestinationAsset.name, sourceTexture.name,
                        sourceTexture.width, sourceTexture.height, destinationTexture.width, destinationTexture.height,
                        sourceUvScale, uvScaleMultiplier, coefficient, tileWidth, tileHeight,
                        tileWidth / tileSize.x, destinationTemplate?.shader?.name ?? "<none>",
                        GetMaterialTextureScale(destinationTemplate, destinationProperty)); */ { }

                GL.PushMatrix();
                GL.LoadPixelMatrix(0f, destinationTexture.width, 0f, destinationTexture.height);
                blitMaterial.SetTexture("_MainTex", sourceTexture);
                if (!blitMaterial.SetPass(0))
                {
                    GL.PopMatrix();
                    return null;
                }
                for (float y = 0f; y < destinationTexture.height; y += tileHeight)
                {
                    float height = Mathf.Min(tileHeight, destinationTexture.height - y);
                    if (height <= 0f) continue;
                    float sourceV1 = Mathf.Clamp01(height / tileHeight);
                    for (float x = 0f; x < destinationTexture.width; x += tileWidth)
                    {
                        float left = x;
                        float width = Mathf.Min(tileWidth, destinationTexture.width - left);
                        if (width <= 0f) continue;
                        float sourceU1 = Mathf.Clamp01(width / tileWidth);
                        if (rotateWorldspace)
                            DrawRoadAtlasQuadRotated(left, y, width, height, sourceV1, sourceU1);
                        else
                            DrawRoadAtlasQuad(left, y, width, height,
                                0f, 0f, sourceU1, sourceV1);
                    }
                }
                GL.PopMatrix();

                RenderTexture readbackTarget = target;
                if (copyMaskAlphaOnly || (trackDecal && destinationProperty == "_BaseColorMap"))
                {
                    maskCompositionTarget = RenderTexture.GetTemporary(destinationTexture.width,
                        destinationTexture.height, 0, RenderTextureFormat.ARGB32,
                        isSrgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                    bool composed = trackDecal && destinationProperty == "_BaseColorMap"
                        ? SurfaceTextureGpu.ComposeMaskAlphaOnly(target, destinationTexture, maskCompositionTarget, isSrgb)
                        : SurfaceTextureGpu.ComposeMaskAlphaOnly(destinationTexture, target, maskCompositionTarget, isSrgb);
                    if (!composed) return null;
                    readbackTarget = maskCompositionTarget;
                }

                RenderTexture.active = readbackTarget;
                copy = new Texture2D(destinationTexture.width, destinationTexture.height, TextureFormat.RGBA32,
                    destinationTexture.mipmapCount > 1, !isSrgb);
                copy.ReadPixels(new Rect(0, 0, destinationTexture.width, destinationTexture.height), 0, 0, false);
                copy.wrapModeU = destinationTexture.wrapModeU;
                copy.wrapModeV = trackDecal ? TextureWrapMode.Repeat : destinationTexture.wrapModeV;
                copy.filterMode = destinationTexture.filterMode;
                copy.anisoLevel = destinationTexture.anisoLevel;
                copy.Apply(updateMipmaps: destinationTexture.mipmapCount > 1, makeNoLongerReadable: false);
                string variantHash = ShortHash(cache.VariantKey);
                copy.name = "Road_Rule_" + ruleId + "_" + variantHash + "_" + region + destinationProperty;
                TextureAsset registered = cache.RuntimeAssetDatabase.AddAsset<TextureAsset, Texture>(
                    AssetDataPath.Create("Replacement Solutions Runtime", "RoadTexture_Rule_" + ruleId + "_" + variantHash + "_" +
                        region + destinationProperty + "_" + ShortHash(destinationId)),
                    copy, CreateRuntimeGuid("Texture/" + key));
                if (registered == null) throw new InvalidOperationException("Could not register the captured roadway texture");
                cache.CapturedTextures[cacheKey] = registered;
                if (region == "ruts")
                    /* Mod.Log.InfoFormat("Road rut generated texture: destination='{0}', source='{1}', result='{2}', size={3}x{4}",
                        destinationProperty, sourceTexture.name + "#" + sourceTexture.GetInstanceID(),
                        registered.name, copy == null ? destinationTexture.width : copy.width,
                        copy == null ? destinationTexture.height : copy.height); */ { }
                /* Mod.Log.InfoFormat("Road texture registered as tiled full-map replacement: ruleId='{0}', region='{1}', destination='{2}', sourceAsset='{3}', sourceTexture='{4}', size={5}x{6}, tiles={7}x{8}",
                    ruleId, region, destinationProperty, sourceAsset != null ? sourceAsset.name : "<material texture>",
                    sourceTexture.name, copy.width, copy.height, 0, 0) */;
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
                GL.sRGBWrite = previousSrgbWrite;
                RenderTexture.active = previous;
                if (maskCompositionTarget != null) RenderTexture.ReleaseTemporary(maskCompositionTarget);
                if (target != null) RenderTexture.ReleaseTemporary(target);
                if (blitMaterial != null) UnityEngine.Object.Destroy(blitMaterial);
                if (loadedSourceAsset) sourceAsset.Unload();
                if (loadedDestinationAsset) originalDestinationAsset.Unload();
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
                    if (QueueRoadPrefabReplacement(road, originalPrefab))
                        restored++;
                }
            }
            /* Mod.Log.InfoFormat("Road Revert All completed: roadsRestored={0}; source prefabs resolved by replacement prefab name", restored) */;
        }

        private void RevertRule(int ruleId)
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
                    if (!IsReplacementRoadPrefabOfRule(replacementPrefab, ruleId)) continue;
                    if (TryResolveOriginalRoadPrefab(replacementPrefab, originalPrefabsByName, out Entity originalPrefab))
                        roadsToRestore.Add(road, originalPrefab);
                }
                foreach (KeyValuePair<Entity, Entity> target in roadsToRestore)
                {
                    Entity road = target.Key;
                    Entity originalPrefab = target.Value;
                    if (!EntityManager.Exists(road) || !EntityManager.HasComponent<PrefabRef>(road)) continue;
                    if (QueueRoadPrefabReplacement(road, originalPrefab))
                        restored++;
                }
            }
            /* Mod.Log.InfoFormat("Road Revert Rule completed: ruleId={0}, roadsRestored={1}", ruleId, restored) */;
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

        private bool IsReplacementRoadPrefabOfRule(Entity prefabEntity, int ruleId)
        {
            foreach (RulePrefabCache cache in m_ReplacementCachesByRule.Values.Concat(m_RetiredReplacementCaches))
                if (cache.RuleId == ruleId && cache.RoadSources.ContainsKey(prefabEntity)) return true;
            return false;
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


    /// <summary>
    /// Commits replacement network definitions through the same ApplyNetSystem
    /// used by the game tools. RoadReplacementSystem creates definitions late
    /// in PrefabUpdate; by the next ToolUpdate the normal generation pipeline
    /// has produced temporary edges and lanes. If they are not applied here,
    /// ToolClearSystem treats them as a preview and restores the original road.
    /// </summary>
    public sealed partial class RoadReplacementCommitSystem : GameSystemBase
    {
        private EntityQuery m_TemporaryEdgeQuery;
        private RoadReplacementSystem m_RoadReplacementSystem;
        private ApplyNetSystem m_ApplyNetSystem;
        private ToolOutputBarrier m_ToolOutputBarrier;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_TemporaryEdgeQuery = GetEntityQuery(
                ComponentType.ReadOnly<Temp>(),
                ComponentType.ReadOnly<Edge>());
            m_RoadReplacementSystem = World.GetOrCreateSystemManaged<RoadReplacementSystem>();
            m_ApplyNetSystem = World.GetOrCreateSystemManaged<ApplyNetSystem>();
            m_ToolOutputBarrier = World.GetOrCreateSystemManaged<ToolOutputBarrier>();
        }

        protected override void OnUpdate()
        {
            if (!m_RoadReplacementSystem.HasPendingNetworkApply)
                return;

            Stopwatch commitTimer = Stopwatch.StartNew();

            if (RoadReplacementSystem.IsDiagnosticApplyBlocked())
            {
                RoadReplacementSystem.SetDiagnosticDetail("A1 ready");
                return;
            }

            using NativeArray<Entity> temporaryEdges =
                m_TemporaryEdgeQuery.ToEntityArray(Allocator.Temp);
            if (temporaryEdges.Length == 0)
                return;

            var originalRoads = new HashSet<Entity>();
            foreach (Entity temporaryEdge in temporaryEdges)
            {
                if (!EntityManager.Exists(temporaryEdge) ||
                    !EntityManager.HasComponent<Temp>(temporaryEdge))
                    continue;
                Entity original = EntityManager.GetComponentData<Temp>(temporaryEdge).m_Original;
                if (original != Entity.Null)
                    originalRoads.Add(original);
            }

            // GenerateEdgesSystem has already hidden the original edges, and
            // the replacement definitions deliberately hide the temporary
            // edges as well. Queue the reveal after the generator's commands
            // but before ApplyNetSystem's commands. The single barrier flush
            // then keeps the original visible until the replacement commit.
            Stopwatch revealQueueTimer = Stopwatch.StartNew();
            EntityCommandBuffer revealBuffer = m_ToolOutputBarrier.CreateCommandBuffer();
            QueueOriginalRoadReveal(revealBuffer, originalRoads);
            revealQueueTimer.Stop();

            // ApplyNetSystem consumes all linked temporary nodes, edges and
            // lanes, not just the root edge. That is what transfers the
            // original LaneCondition to the rebuilt lane entities.
            Stopwatch applyNetTimer = Stopwatch.StartNew();
            RoadReplacementSystem.SetDiagnosticDetail("A1 apply");
            m_ApplyNetSystem.Update();
            applyNetTimer.Stop();
            // ApplyNetSystem writes through ToolOutputBarrier. Play that
            // buffer now, before rendering can observe the temporary network.
            // SafeCommandBufferSystem locks itself after Update(), so reopen
            // it for the regular ToolOutput/ClearTool lifecycle in this frame.
            Stopwatch barrierTimer = Stopwatch.StartNew();
            m_ToolOutputBarrier.Update();
            m_ToolOutputBarrier.AllowUsage();
            World.GetOrCreateSystemManaged<RoadReplacementVisibilitySystem>().Committed();
            barrierTimer.Stop();
            commitTimer.Stop();
            m_RoadReplacementSystem.CompleteNetworkApply();
            RoadReplacementSystem.CompleteDiagnosticReplacement();
            /* if (!trace.RailwayOnly) Mod.Log.InfoFormat(
                "Road replacement network apply committed: temporaryEdges={0}, originalRoads={1}, revealQueueMs={2:F1}, applyNetUpdateMs={3:F1}, barrierFlushMs={4:F1}, commitMs={5:F1}",
                temporaryEdges.Length, originalRoads.Count, revealQueueTimer.Elapsed.TotalMilliseconds,
                applyNetTimer.Elapsed.TotalMilliseconds, barrierTimer.Elapsed.TotalMilliseconds,
                commitTimer.Elapsed.TotalMilliseconds); */
        }

        private void QueueOriginalRoadReveal(
            EntityCommandBuffer commandBuffer,
            HashSet<Entity> originalRoads)
        {
            foreach (Entity original in originalRoads)
            {
                if (!EntityManager.Exists(original))
                    continue;
                if (EntityManager.HasComponent<Hidden>(original))
                {
                    commandBuffer.RemoveComponent<Hidden>(original);
                    if (!EntityManager.HasComponent<BatchesUpdated>(original))
                        commandBuffer.AddComponent<BatchesUpdated>(original);
                }
            }
        }
    }

    /// <summary>
    /// Replace transition lane prefab references before LaneSystem reads the
    /// live road SubLane buffers and builds their render batches.
    /// </summary>
    public sealed partial class RoadTransitionCompositionLaneSystem : GameSystemBase
    {
        private RoadReplacementSystem m_RoadReplacementSystem;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_RoadReplacementSystem = World.GetOrCreateSystemManaged<RoadReplacementSystem>();
        }

        protected override void OnUpdate()
        {
            m_RoadReplacementSystem.PatchTransitionLanesBeforeLaneSystem();
        }
    }

    /// <summary>
    /// LaneSystem may recreate live sublane prefab references while rebuilding
    /// the network. Apply the replacement once more after that rebuild so the
    /// renderer cannot retain the original rut lane for the frame.
    /// </summary>
    public sealed partial class RoadTransitionCompositionLaneAfterSystem : GameSystemBase
    {
        private RoadReplacementSystem m_RoadReplacementSystem;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_RoadReplacementSystem = World.GetOrCreateSystemManaged<RoadReplacementSystem>();
        }

        protected override void OnUpdate()
        {
            m_RoadReplacementSystem.PatchTransitionLanesBeforeLaneSystem();
        }
    }

}
