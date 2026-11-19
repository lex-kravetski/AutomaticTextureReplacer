using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
        private sealed class PendingRoadConditionTransfer
        {
            public NetCondition NetCondition;
            public bool HasNetCondition;
            public int FramesWaiting;
            public readonly List<LaneWearSnapshot> Lanes = new List<LaneWearSnapshot>();
        }

        private struct LaneWearSnapshot
        {
            public Entity Entity;
            public float3 Midpoint;
            public float Wear;
            public bool IsParkingLane;
        }

        private struct LaneWearTarget
        {
            public Entity Entity;
            public float3 Midpoint;
            public bool IsParkingLane;
        }

        private sealed class Request
        {
            public bool RevertAll;
            public string RuleId;
            public string RulesJson;
        }

        private static readonly object s_RequestLock = new object();
        private static readonly Queue<Request> s_Requests = new Queue<Request>();

        private readonly Dictionary<string, Entity> m_ReplacementPieces = new Dictionary<string, Entity>(StringComparer.Ordinal);
        private readonly Dictionary<string, NetPiecePrefab> m_ReplacementPiecePrefabs = new Dictionary<string, NetPiecePrefab>(StringComparer.Ordinal);
        private readonly Dictionary<string, RenderPrefab> m_ReplacementLodPrefabs = new Dictionary<string, RenderPrefab>(StringComparer.Ordinal);
        private readonly Dictionary<string, Entity> m_ReplacementSections = new Dictionary<string, Entity>(StringComparer.Ordinal);
        private readonly Dictionary<string, NetGeometryPrefab> m_ReplacementRoadPrefabs = new Dictionary<string, NetGeometryPrefab>(StringComparer.Ordinal);
        private readonly Dictionary<string, SurfaceAsset> m_ReplacementMaterials = new Dictionary<string, SurfaceAsset>(StringComparer.Ordinal);
        private readonly Dictionary<string, TextureAsset> m_RoadwaySourceTextures = new Dictionary<string, TextureAsset>(StringComparer.Ordinal);
        private bool m_SmallRoadReplacementTreeLogged;
        private bool m_RuntimePrefabsPendingUpdate;
        private int m_RoadReplacementWatchFrames;
        private readonly Dictionary<string, string> m_WatchedMaterialStates = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<Entity, string> m_WatchedRoadCompositions = new Dictionary<Entity, string>();
        private readonly Dictionary<Entity, PendingRoadConditionTransfer> m_PendingRoadConditionTransfers =
            new Dictionary<Entity, PendingRoadConditionTransfer>();
        private EntityQuery m_RoadPrefabQuery;
        private EntityQuery m_RoadInstanceQuery;
        private EntityQuery m_NewRoadInstanceQuery;
        private EntityQuery m_LaneConditionQuery;
        private const string ReplacementRoadNameMarker = " (replacement) ";
        private const string LegacyReplacementRoadNameMarker = " - Replacement Solutions Rule ";
        private PrefabSystem m_PrefabSystem;
        private ILocalAssetDatabase m_RuntimeAssetDatabase;
        private Task m_RuntimeAssetDatabaseRegistration;
        private bool m_RuntimeAssetDatabaseReady;

        public static void QueueReplacement(string ruleId, string rulesJson)
        {
            QueueReplacementInternal(ruleId, rulesJson, "external-trigger");
        }

        private static void QueueReplacementInternal(string ruleId, string rulesJson, string origin)
        {
            lock (s_RequestLock)
                s_Requests.Enqueue(new Request { RuleId = ruleId ?? string.Empty, RulesJson = rulesJson ?? "[]" });
            Mod.Log.InfoFormat("Road replacement request queued: ruleId='{0}', origin='{1}'", ruleId ?? string.Empty, origin);
        }

        public static void QueueRevertAll()
        {
            lock (s_RequestLock)
                s_Requests.Enqueue(new Request { RevertAll = true });
            Mod.Log.Info("Road Revert All request queued");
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
            m_LaneConditionQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<LaneCondition>(), ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<Curve>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            m_RuntimeAssetDatabase = AssetDatabase.GetTransient();
            m_RuntimeAssetDatabaseRegistration = AssetDatabase.global.RegisterDatabase(m_RuntimeAssetDatabase);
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

            RestorePendingRoadConditions();
            MonitorRoadReplacementInputs();
            if (!EnsureRuntimeAssetDatabaseReady()) return;

            Request[] requests;
            lock (s_RequestLock)
            {
                requests = s_Requests.ToArray();
                s_Requests.Clear();
            }

            foreach (Request request in requests)
            {
                if (request.RevertAll)
                    RevertAll();
                else
                    ApplyRequestedRule(request);
            }

            if (Mod.Settings?.AlsoNewRoads == true)
                ApplyRulesToNewRoads(Mod.Settings.RoadRulesJson);
        }

        private bool EnsureRuntimeAssetDatabaseReady()
        {
            if (m_RuntimeAssetDatabaseReady) return true;
            if (m_RuntimeAssetDatabaseRegistration == null || !m_RuntimeAssetDatabaseRegistration.IsCompleted) return false;
            if (m_RuntimeAssetDatabaseRegistration.Status != TaskStatus.RanToCompletion)
            {
                Mod.Log.Error(m_RuntimeAssetDatabaseRegistration.Exception, "Road replacement runtime asset database registration failed");
                m_RuntimeAssetDatabaseRegistration = null;
                return false;
            }
            m_RuntimeAssetDatabaseReady = true;
            m_RuntimeAssetDatabaseRegistration = null;
            return true;
        }

        private void ApplyRequestedRule(Request request)
        {
            if (!int.TryParse(request.RuleId, out int ruleId))
            {
                Mod.Log.WarnFormat("Road replacement ignored invalid rule id '{0}'", request.RuleId);
                return;
            }

            List<RoadTextureRule> rules = ParseRules(request.RulesJson);
            RoadTextureRule rule = rules.FirstOrDefault(item => item != null && item.id == ruleId);
            if (rule == null)
            {
                Mod.Log.WarnFormat("Road replacement rule not found: ruleId='{0}'", ruleId);
                return;
            }

            ApplyRule(rule, null);
        }

        private static List<RoadTextureRule> ParseRules(string json)
        {
            try
            {
                return Colossal.Json.JSON.MakeInto<List<RoadTextureRule>>(Colossal.Json.JSON.Load(json ?? "[]")) ?? new List<RoadTextureRule>();
            }
            catch (Exception exception)
            {
                Mod.Log.Warn(exception, "Could not parse road replacement rules");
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
            // Replacement road prefabs are registered in the same PrefabSystem
            // as the originals. They must never become sources of another clone.
            var replacementPrefabs = new HashSet<NetGeometryPrefab>(m_ReplacementRoadPrefabs.Values);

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

        private void ApplyRule(RoadTextureRule rule, HashSet<Entity> onlyRoads)
        {
            HashSet<Entity> sourceRoads = ResolveSourceRoadPrefabs(rule);
            if (sourceRoads.Count == 0)
            {
                Mod.Log.WarnFormat("Road rule has no resolved source prefab: ruleId='{0}', sourceIds=[{1}], geometryPrefabEntities={2}; no road prefab clones or instance changes were made",
                    rule.id, string.Join(",", rule.sourceRoadIds ?? new List<string>()), m_RoadPrefabQuery.CalculateEntityCount());
                return;
            }

            string variantKey = GetRuleVariantKey(rule);
            Dictionary<Entity, Entity> replacementPieces = BuildReplacementPieces(rule, sourceRoads, variantKey);
            if (replacementPieces.Count == 0)
            {
                Mod.Log.WarnFormat("Road rule produced no replacement piece prefabs: ruleId='{0}'", rule.id);
                return;
            }
            DumpSmallRoadReplacementTree(replacementPieces);

            Dictionary<Entity, Entity> replacementRoads = BuildReplacementRoadPrefabs(rule, sourceRoads, variantKey, replacementPieces);
            if (m_RuntimePrefabsPendingUpdate)
            {
                QueueReplacementInternal(rule.id.ToString(), Mod.Settings?.RoadRulesJson ?? "[]", "prefab-update-retry");
                Mod.Log.InfoFormat("Road replacement deferred one frame: ruleId='{0}'; runtime prefab additions/updates will be processed by the normal PrefabUpdate phase before PrefabRef changes",
                    rule.id);
                return;
            }
            if (replacementRoads.Count == 0)
            {
                Mod.Log.WarnFormat("Road rule produced no replacement road prefabs: ruleId='{0}'", rule.id);
                return;
            }

            foreach (KeyValuePair<Entity, Entity> pair in replacementRoads)
            {
                if (!EntityManager.HasBuffer<NetGeometrySection>(pair.Value) ||
                    !EntityManager.HasBuffer<NetGeometrySection>(pair.Key) ||
                    EntityManager.GetBuffer<NetGeometrySection>(pair.Value, true).Length !=
                    EntityManager.GetBuffer<NetGeometrySection>(pair.Key, true).Length)
                {
                    int sourceCount = EntityManager.HasBuffer<NetGeometrySection>(pair.Key) ? EntityManager.GetBuffer<NetGeometrySection>(pair.Key, true).Length : -1;
                    int replacementCount = EntityManager.HasBuffer<NetGeometrySection>(pair.Value) ? EntityManager.GetBuffer<NetGeometrySection>(pair.Value, true).Length : -1;
                    Mod.Log.WarnFormat("Road replacement aborted: prefab geometry sections not initialized or do not match source; source={0}, sourceSections={1}, replacement={2}, replacementSections={3}, replacementCreated={4}; no road PrefabRefs changed", pair.Key, sourceCount, pair.Value, replacementCount, EntityManager.HasComponent<Created>(pair.Value));
                    return;
                }
            }

            ExportRoadNormalDiagnostics(rule.id, replacementPieces.Keys);
            ExportRoadColorDiagnostics(rule.id, replacementPieces.Keys);

            Mod.Log.InfoFormat(
                "Road pipeline stage 1/4: rule data resolved; sourcePrefabs={0}, replacementRoadPrefabs={1}, replacementPieces={2}, replacementLodPrefabs={3}, clonedMaterials={4}, cachedTextures={5}; road instances will receive PrefabRef changes and the game will rebuild Composition and batches",
                sourceRoads.Count, replacementRoads.Count, replacementPieces.Count, m_ReplacementLodPrefabs.Count,
                m_ReplacementMaterials.Count, m_RoadwaySourceTextures.Count);

            int roadsScanned = 0;
            int roadsChanged = 0;
            if (onlyRoads == null)
            {
                using NativeArray<Entity> roads = m_RoadInstanceQuery.ToEntityArray(Allocator.Temp);
                Dictionary<Entity, List<LaneWearSnapshot>> laneSnapshots = CaptureLaneWearSnapshots(roads);
                foreach (Entity road in roads)
                {
                    if (TryApplyToMatchingRoad(rule.id, road, sourceRoads, replacementRoads, laneSnapshots, ref roadsScanned)) roadsChanged++;
                }
            }
            else
            {
                Dictionary<Entity, List<LaneWearSnapshot>> laneSnapshots = CaptureLaneWearSnapshots(onlyRoads);
                foreach (Entity road in onlyRoads)
                    if (TryApplyToMatchingRoad(rule.id, road, sourceRoads, replacementRoads, laneSnapshots, ref roadsScanned)) roadsChanged++;
            }

            string mappings = string.Join("; ", (rule.roadAreaReplacements ?? new Dictionary<string, string>())
                .Select(entry => entry.Key + "=" + entry.Value));
            Mod.Log.InfoFormat("Road replacement applied: ruleId='{0}', mappings=[{1}], sourcePrefabs={2}, replacementRoadPrefabs={3}, clonedPieces={4}, roadsScanned={5}, roadsChanged={6}; Composition and batches are delegated to the game pipeline",
                rule.id, mappings, sourceRoads.Count, replacementRoads.Count, replacementPieces.Count, roadsScanned, roadsChanged);
            StartRoadReplacementInputWatch();
        }

        private void ExportRoadNormalDiagnostics(int ruleId, IEnumerable<Entity> sourcePieceEntities)
        {
            string userDataPath = Environment.GetEnvironmentVariable("CSII_USERDATAPATH");
            if (string.IsNullOrWhiteSpace(userDataPath))
                userDataPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "AppData", "LocalLow", "Colossal Order", "Cities Skylines II");
            string directory = Path.Combine(userDataPath, "ModsData", "Replacement Solutions", "textures");
            try
            {
                Directory.CreateDirectory(directory);
                string prefix = "RoadNormals_Rule_" + ruleId + "_";
                string selectedRoadwayPath = Path.Combine(directory, prefix + "Selected_Roadway.png");
                string selectedSidewalkPath = Path.Combine(directory, prefix + "Selected_Sidewalk.png");
                string roadEuPath = Path.Combine(directory, prefix + "Original_RoadEU.png");
                string worldspacePath = Path.Combine(directory, prefix + "Original_Worldspace.png");
                foreach (string oldFile in new[] { selectedRoadwayPath, selectedSidewalkPath, roadEuPath, worldspacePath })
                {
                    if (!File.Exists(oldFile)) continue;
                    try { File.Delete(oldFile); }
                    catch (Exception exception) { Mod.Log.Warn(exception, "Could not remove stale road normal diagnostic " + oldFile); }
                }

                ExportCapturedRoadNormal(ruleId, "roadway", "_WorldspaceNormalMap",
                    selectedRoadwayPath);
                ExportCapturedRoadNormal(ruleId, "sidewalk", "_NormalMap",
                    selectedSidewalkPath);

                bool savedRoadEuNormal = false;
                bool savedWorldspaceNormal = false;
                foreach (Entity pieceEntity in sourcePieceEntities)
                {
                    if (!m_PrefabSystem.TryGetPrefab<NetPiecePrefab>(pieceEntity, out NetPiecePrefab piece) || piece == null)
                        continue;
                    foreach (SurfaceAsset material in piece.surfaceAssets ?? Array.Empty<SurfaceAsset>())
                    {
                        if (material == null || (savedRoadEuNormal && savedWorldspaceNormal)) continue;
                        bool loaded = false;
                        try
                        {
                            material.LoadProperties(useVT: false);
                            loaded = true;
                            if (material.textures == null) continue;

                            if (!savedRoadEuNormal && material.textures.TryGetValue("_NormalMap", out TextureAsset roadEuNormal) &&
                                roadEuNormal != null && roadEuNormal.name.StartsWith("RoadEU_Normal_", StringComparison.Ordinal))
                            {
                                savedRoadEuNormal = ExportRoadTextureDiagnostic(roadEuNormal, null,
                                    roadEuPath, "normal", "RoadEU _NormalMap");
                            }
                            if (!savedWorldspaceNormal && material.textures.TryGetValue("_WorldspaceNormalMap", out TextureAsset worldspaceNormal) &&
                                worldspaceNormal != null && worldspaceNormal.name.StartsWith("RoadEUWorldspace_Normal_", StringComparison.Ordinal))
                            {
                                savedWorldspaceNormal = ExportRoadTextureDiagnostic(worldspaceNormal, null,
                                    worldspacePath, "normal", "RoadEU _WorldspaceNormalMap");
                            }
                        }
                        catch (Exception exception)
                        {
                            Mod.Log.Warn(exception, "Could not inspect original road normal maps on piece " + piece.name);
                        }
                        finally
                        {
                            if (loaded) material.UnloadProperties();
                        }
                    }
                    if (savedRoadEuNormal && savedWorldspaceNormal) break;
                }

                if (!savedRoadEuNormal)
                    Mod.Log.WarnFormat("Road normal diagnostic source not found: ruleId='{0}', source='RoadEU _NormalMap'", ruleId);
                if (!savedWorldspaceNormal)
                    Mod.Log.WarnFormat("Road normal diagnostic source not found: ruleId='{0}', source='RoadEU _WorldspaceNormalMap'", ruleId);
                Mod.Log.InfoFormat("Road normal diagnostic export completed: ruleId='{0}', directory='{1}', roadwaySelected={2}, sidewalkSelected={3}, roadEu={4}, worldspace={5}",
                    ruleId, directory,
                    File.Exists(selectedRoadwayPath),
                    File.Exists(selectedSidewalkPath),
                    savedRoadEuNormal, savedWorldspaceNormal);
            }
            catch (Exception exception)
            {
                Mod.Log.Error(exception, "Could not export road normal diagnostics to " + directory);
            }
        }

        private void ExportRoadColorDiagnostics(int ruleId, IEnumerable<Entity> sourcePieceEntities)
        {
            string userDataPath = Environment.GetEnvironmentVariable("CSII_USERDATAPATH");
            if (string.IsNullOrWhiteSpace(userDataPath))
                userDataPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "AppData", "LocalLow", "Colossal Order", "Cities Skylines II");
            string directory = Path.Combine(userDataPath, "ModsData", "Replacement Solutions", "textures");
            try
            {
                Directory.CreateDirectory(directory);
                string prefix = "RoadColors_Rule_" + ruleId + "_";
                string selectedRoadwayPath = Path.Combine(directory, prefix + "Selected_Roadway.png");
                string selectedSidewalkPath = Path.Combine(directory, prefix + "Selected_Sidewalk.png");
                string roadEuPath = Path.Combine(directory, prefix + "Original_RoadEU.png");
                string worldspacePath = Path.Combine(directory, prefix + "Original_Worldspace.png");
                foreach (string oldFile in new[] { selectedRoadwayPath, selectedSidewalkPath, roadEuPath, worldspacePath })
                {
                    if (!File.Exists(oldFile)) continue;
                    try { File.Delete(oldFile); }
                    catch (Exception exception) { Mod.Log.Warn(exception, "Could not remove stale road color diagnostic " + oldFile); }
                }

                ExportCapturedRoadTexture(ruleId, "roadway", "_WorldspaceAlbedo", selectedRoadwayPath, "color");
                ExportCapturedRoadTexture(ruleId, "sidewalk", "_BaseColorMap", selectedSidewalkPath, "color");

                bool savedRoadEuColor = false;
                bool savedWorldspaceColor = false;
                foreach (Entity pieceEntity in sourcePieceEntities)
                {
                    if (!m_PrefabSystem.TryGetPrefab<NetPiecePrefab>(pieceEntity, out NetPiecePrefab piece) || piece == null)
                        continue;
                    foreach (SurfaceAsset material in piece.surfaceAssets ?? Array.Empty<SurfaceAsset>())
                    {
                        if (material == null || (savedRoadEuColor && savedWorldspaceColor)) continue;
                        bool loaded = false;
                        try
                        {
                            material.LoadProperties(useVT: false);
                            loaded = true;
                            if (material.textures == null) continue;

                            if (!savedRoadEuColor && material.textures.TryGetValue("_BaseColorMap", out TextureAsset roadEuColor) &&
                                roadEuColor != null && roadEuColor.name.StartsWith("RoadEU_BaseColor_", StringComparison.Ordinal))
                            {
                                savedRoadEuColor = ExportRoadTextureDiagnostic(roadEuColor, null,
                                    roadEuPath, "color", "RoadEU _BaseColorMap");
                            }
                            if (!savedWorldspaceColor && material.textures.TryGetValue("_WorldspaceAlbedo", out TextureAsset worldspaceColor) &&
                                worldspaceColor != null && worldspaceColor.name.StartsWith("RoadEUWorldspace_BaseColor_", StringComparison.Ordinal))
                            {
                                savedWorldspaceColor = ExportRoadTextureDiagnostic(worldspaceColor, null,
                                    worldspacePath, "color", "RoadEU _WorldspaceAlbedo");
                            }
                        }
                        catch (Exception exception)
                        {
                            Mod.Log.Warn(exception, "Could not inspect original road color maps on piece " + piece.name);
                        }
                        finally
                        {
                            if (loaded) material.UnloadProperties();
                        }
                    }
                    if (savedRoadEuColor && savedWorldspaceColor) break;
                }

                if (!savedRoadEuColor)
                    Mod.Log.WarnFormat("Road color diagnostic source not found: ruleId='{0}', source='RoadEU _BaseColorMap'", ruleId);
                if (!savedWorldspaceColor)
                    Mod.Log.WarnFormat("Road color diagnostic source not found: ruleId='{0}', source='RoadEU _WorldspaceAlbedo'", ruleId);
                Mod.Log.InfoFormat("Road color diagnostic export completed: ruleId='{0}', directory='{1}', roadwaySelected={2}, sidewalkSelected={3}, roadEu={4}, worldspace={5}",
                    ruleId, directory,
                    File.Exists(selectedRoadwayPath),
                    File.Exists(selectedSidewalkPath),
                    savedRoadEuColor, savedWorldspaceColor);
            }
            catch (Exception exception)
            {
                Mod.Log.Error(exception, "Could not export road color diagnostics to " + directory);
            }
        }

        private static void ExportCapturedRoadNormal(int ruleId, string region, string property, string path)
        {
            if (!RoadTextureSourceRegistry.TryGet(ruleId, region, property, out TextureAsset asset, out Texture texture))
            {
                Mod.Log.InfoFormat("Road normal diagnostic export skipped: no optional normal map was captured for ruleId='{0}', region='{1}', property='{2}'",
                    ruleId, region, property);
                return;
            }
            ExportRoadTextureDiagnostic(asset, texture, path, "normal", region + " " + property);
        }

        private static void ExportCapturedRoadTexture(int ruleId, string region, string property, string path, string kind)
        {
            if (!RoadTextureSourceRegistry.TryGet(ruleId, region, property, out TextureAsset asset, out Texture texture))
            {
                Mod.Log.InfoFormat("Road {0} diagnostic export skipped: no texture was captured for ruleId='{1}', region='{2}', property='{3}'",
                    kind, ruleId, region, property);
                return;
            }
            ExportRoadTextureDiagnostic(asset, texture, path, kind, region + " " + property);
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
                Mod.Log.InfoFormat("Saved road {0} diagnostic: source='{1}', size={2}x{3}, path='{4}'",
                    kind, description, texture.width, texture.height, path);
                return true;
            }
            catch (Exception exception)
            {
                Mod.Log.Error(exception, "Could not save road " + kind + " diagnostic " + description);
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
            foreach (KeyValuePair<string, SurfaceAsset> entry in m_ReplacementMaterials)
                m_WatchedMaterialStates[entry.Key] = DescribeMaterialState(entry.Value);
            m_WatchedRoadCompositions.Clear();
            using (NativeArray<Entity> roads = m_RoadInstanceQuery.ToEntityArray(Allocator.Temp))
                foreach (Entity road in roads)
                    if (EntityManager.HasComponent<PrefabRef>(road) &&
                        IsReplacementRoadPrefab(EntityManager.GetComponentData<PrefabRef>(road).m_Prefab))
                        m_WatchedRoadCompositions[road] = DescribeRoadPrefab(road);
            m_RoadReplacementWatchFrames = 600;
            Mod.Log.InfoFormat("Road replacement input watch started: frames=600, materials={0}, smallRoadInstances={1}",
                m_WatchedMaterialStates.Count, m_WatchedRoadCompositions.Count);
        }

        private void MonitorRoadReplacementInputs()
        {
            if (m_RoadReplacementWatchFrames <= 0) return;
            m_RoadReplacementWatchFrames--;
            foreach (KeyValuePair<string, SurfaceAsset> entry in m_ReplacementMaterials.ToArray())
            {
                string current = DescribeMaterialState(entry.Value);
                if (!m_WatchedMaterialStates.TryGetValue(entry.Key, out string previous))
                {
                    m_WatchedMaterialStates[entry.Key] = current;
                    continue;
                }
                if (string.Equals(previous, current, StringComparison.Ordinal)) continue;
                Mod.Log.WarnFormat("Road replacement input changed after Apply: kind=material, framesRemaining={0}, key='{1}'\n  before: {2}\n  after:  {3}",
                    m_RoadReplacementWatchFrames, entry.Key, previous, current);
                m_WatchedMaterialStates[entry.Key] = current;
            }
            foreach (Entity road in m_WatchedRoadCompositions.Keys.ToArray())
            {
                if (!EntityManager.Exists(road) || !EntityManager.HasComponent<PrefabRef>(road)) continue;
                string current = DescribeRoadPrefab(road);
                string previous = m_WatchedRoadCompositions[road];
                if (string.Equals(previous, current, StringComparison.Ordinal)) continue;
                Mod.Log.WarnFormat("Road replacement input changed after Apply: kind=road PrefabRef, framesRemaining={0}, road={1}, before='{2}', after='{3}'",
                    m_RoadReplacementWatchFrames, road, previous, current);
                m_WatchedRoadCompositions[road] = current;
            }
            if (m_RoadReplacementWatchFrames == 0)
                Mod.Log.Info("Road replacement input watch completed: no further input-state changes will be recorded");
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

        private bool TryApplyToMatchingRoad(int ruleId, Entity road, HashSet<Entity> sourceRoads,
            Dictionary<Entity, Entity> replacementRoads, Dictionary<Entity, List<LaneWearSnapshot>> laneSnapshots,
            ref int roadsScanned)
        {
            if (!EntityManager.Exists(road) || !EntityManager.HasComponent<PrefabRef>(road) ||
                !EntityManager.HasComponent<Composition>(road)) return false;

            PrefabRef currentPrefabRef = EntityManager.GetComponentData<PrefabRef>(road);
            Entity sourceRoadPrefab = currentPrefabRef.m_Prefab;
            if (!sourceRoads.Contains(sourceRoadPrefab) || !replacementRoads.TryGetValue(sourceRoadPrefab, out Entity replacementRoadPrefab))
                return false;

            roadsScanned++;
            if (currentPrefabRef.m_Prefab == replacementRoadPrefab) return false;

            BeginRoadConditionTransfer(road, laneSnapshots);
            EntityManager.SetComponentData(road, new PrefabRef(replacementRoadPrefab));

            // CompositionSelectSystem is the authoritative owner of road
            // Composition. Updated makes it select the composition belonging
            // to the new PrefabRef, after which the normal net and batch
            // systems rebuild their derived data.
            EnsureComponent<Updated>(road);
            Mod.Log.InfoFormat("Road PrefabRef replaced: ruleId='{0}', road={1}, sourcePrefab={2}, replacementPrefab={3}; Updated added for CompositionSelectSystem",
                ruleId, road, sourceRoadPrefab, replacementRoadPrefab);
            return true;
        }

        private string GetRuleVariantKey(RoadTextureRule rule)
        {
            var key = new StringBuilder().Append("rule=").Append(rule.id);
            foreach (KeyValuePair<string, string> replacement in (rule.roadAreaReplacements ?? new Dictionary<string, string>())
                         .OrderBy(item => item.Key, StringComparer.Ordinal))
                key.Append('|').Append(replacement.Key).Append('=').Append(replacement.Value);
            return key.ToString();
        }

        private Dictionary<Entity, Entity> BuildReplacementPieces(RoadTextureRule rule, HashSet<Entity> sourceRoads, string variantKey)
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
                string cacheKey = variantKey + "|" + sourcePiece.GetPrefabID();
                if (m_ReplacementPieces.TryGetValue(cacheKey, out Entity cached) && EntityManager.Exists(cached))
                {
                    if (m_ReplacementPiecePrefabs.TryGetValue(cacheKey, out NetPiecePrefab cachedPrefab) && cachedPrefab != null)
                    {
                        SurfaceAsset[] refreshedMaterials = ClonePieceMaterials(rule.id, variantKey, sourcePiece) ??
                            (sourcePiece.surfaceAssets?.ToArray() ?? Array.Empty<SurfaceAsset>());
                        if (!cachedPrefab.surfaceAssets.SequenceEqual(refreshedMaterials))
                        {
                            cachedPrefab.surfaceAssets = refreshedMaterials;
                            m_PrefabSystem.UpdatePrefab(cachedPrefab);
                            m_RuntimePrefabsPendingUpdate = true;
                            addedPrefab = true;
                            Mod.Log.InfoFormat("Road piece clone refreshed: ruleId='{0}', source='{1}', clone='{2}'",
                                rule.id, sourcePiece.name, cachedPrefab.name);
                        }
                    }
                    replacements[pieceEntity] = cached;
                    continue;
                }

                SurfaceAsset[] clonedMaterials = ClonePieceMaterials(rule.id, variantKey, sourcePiece);
                if (clonedMaterials == null) continue;
                var clone = (NetPiecePrefab)sourcePiece.Clone(sourcePiece.name + " - Replacement Solutions Rule " + rule.id + " " + ShortHash(cacheKey));
                CopyRenderGeometry(sourcePiece, clone);
                clone.surfaceAssets = clonedMaterials;
                int lodMeshesChanged = CloneLodMeshes(rule.id, variantKey, sourcePiece, clone, ref addedPrefab);
                if (!m_PrefabSystem.AddPrefab(clone))
                {
                    Mod.Log.WarnFormat("Could not register road piece clone: ruleId='{0}', source='{1}'", rule.id, sourcePiece.name);
                    continue;
                }
                Entity cloneEntity = m_PrefabSystem.GetEntity(clone);
                if (cloneEntity == Entity.Null || !EntityManager.Exists(cloneEntity)) continue;
                m_RuntimePrefabsPendingUpdate = true;
                m_ReplacementPieces[cacheKey] = cloneEntity;
                m_ReplacementPiecePrefabs[cacheKey] = clone;
                replacements[pieceEntity] = cloneEntity;
                addedPrefab = true;
                Mod.Log.InfoFormat("Road piece clone created: ruleId='{0}', source='{1}', sourceId='{2}', clone='{3}', cloneId='{4}', lodMeshesChanged={5}",
                    rule.id, sourcePiece.name, sourcePiece.GetPrefabID(), clone.name, clone.GetPrefabID(), lodMeshesChanged);
            }

            return replacements;
        }

        private int CloneLodMeshes(int ruleId, string variantKey, RenderPrefab source, RenderPrefab clone, ref bool addedPrefab)
        {
            if (!source.TryGet<LodProperties>(out LodProperties sourceLod) || sourceLod?.m_LodMeshes == null ||
                !clone.TryGet<LodProperties>(out LodProperties cloneLod) || cloneLod == null)
                return 0;

            int changed = 0;
            for (int index = 0; index < sourceLod.m_LodMeshes.Length; index++)
            {
                RenderPrefab sourceLodMesh = sourceLod.m_LodMeshes[index];
                if (sourceLodMesh == null) continue;

                RenderPrefab replacement = GetOrCreateReplacementLodPrefab(ruleId, variantKey, sourceLodMesh, ref addedPrefab);
                if (replacement == null || replacement == sourceLodMesh) continue;
                cloneLod.m_LodMeshes[index] = replacement;
                changed++;
            }
            return changed;
        }

        private RenderPrefab GetOrCreateReplacementLodPrefab(int ruleId, string variantKey, RenderPrefab source, ref bool addedPrefab)
        {
            string cacheKey = variantKey + "|" + source.GetPrefabID();
            if (m_ReplacementLodPrefabs.TryGetValue(cacheKey, out RenderPrefab cached) && cached != null)
                return cached;

            SurfaceAsset[] clonedMaterials = ClonePieceMaterials(ruleId, variantKey, source);
            var clone = (RenderPrefab)source.Clone(source.name + " - Replacement Solutions Rule " + ruleId + " " + ShortHash(cacheKey));
            CopyRenderGeometry(source, clone);
            bool changed = clonedMaterials != null;
            if (changed) clone.surfaceAssets = clonedMaterials;

            int nestedChanged = CloneLodMeshes(ruleId, variantKey, source, clone, ref addedPrefab);
            changed |= nestedChanged != 0;
            if (!changed)
            {
                UnityEngine.Object.Destroy(clone);
                return source;
            }

            if (!m_PrefabSystem.AddPrefab(clone))
            {
                Mod.Log.WarnFormat("Could not register road LOD prefab clone: ruleId='{0}', source='{1}'", ruleId, source.name);
                UnityEngine.Object.Destroy(clone);
                return source;
            }

            m_ReplacementLodPrefabs[cacheKey] = clone;
            m_RuntimePrefabsPendingUpdate = true;
            addedPrefab = true;
            Mod.Log.InfoFormat("Road LOD prefab clone created: ruleId='{0}', source='{1}', clone='{2}', nestedLodMeshesChanged={3}",
                ruleId, source.name, clone.name, nestedChanged);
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

        private void RefreshReplacementPieceEntities()
        {
            foreach (KeyValuePair<string, NetPiecePrefab> entry in m_ReplacementPiecePrefabs.ToArray())
            {
                NetPiecePrefab prefab = entry.Value;
                if (prefab == null) continue;

                Entity refreshed = m_PrefabSystem.GetEntity(prefab);
                if (refreshed == Entity.Null || !EntityManager.Exists(refreshed))
                {
                    Mod.Log.WarnFormat(
                        "Road replacement piece entity refresh failed: key='{0}', prefab='{1}'",
                        entry.Key, prefab.name);
                    continue;
                }

                if (!m_ReplacementPieces.TryGetValue(entry.Key, out Entity previous) || previous == refreshed) continue;
                m_ReplacementPieces[entry.Key] = refreshed;
                Mod.Log.InfoFormat(
                    "Road replacement piece entity refreshed after PrefabSystem.Update: prefab='{0}', old={1}, current={2}",
                    prefab.name, previous, refreshed);
            }
        }

        private Dictionary<Entity, Entity> BuildReplacementRoadPrefabs(RoadTextureRule rule,
            HashSet<Entity> sourceRoads, string variantKey, Dictionary<Entity, Entity> replacementPieces)
        {
            var result = new Dictionary<Entity, Entity>();
            bool addedPrefab = false;
            foreach (Entity sourceRoadEntity in sourceRoads)
            {
                if (!m_PrefabSystem.TryGetPrefab<NetGeometryPrefab>(sourceRoadEntity, out NetGeometryPrefab sourceRoad) ||
                    sourceRoad == null) continue;

                NetGeometryPrefab replacementRoad = GetOrCreateReplacementRoadPrefab(
                    rule.id, variantKey, sourceRoad, replacementPieces, ref addedPrefab);
                if (replacementRoad == null || replacementRoad == sourceRoad) continue;

                Entity replacementEntity = m_PrefabSystem.GetEntity(replacementRoad);
                if (replacementEntity != Entity.Null && EntityManager.Exists(replacementEntity))
                    result[sourceRoadEntity] = replacementEntity;
            }

            return result;
        }

        private NetGeometryPrefab GetOrCreateReplacementRoadPrefab(int ruleId, string variantKey,
            NetGeometryPrefab source, Dictionary<Entity, Entity> replacementPieces, ref bool addedPrefab)
        {
            string cacheKey = variantKey + "|road|" + source.GetPrefabID();
            if (m_ReplacementRoadPrefabs.TryGetValue(cacheKey, out NetGeometryPrefab cached) && cached != null)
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
                    ruleId, variantKey, sourceInfo.m_Section, replacementPieces, ref addedPrefab);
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
                sourceName + ReplacementRoadNameMarker + ShortHash(cacheKey));
            clone.m_Sections = replacementSections;
            if (!m_PrefabSystem.AddPrefab(clone))
            {
                Mod.Log.WarnFormat("Could not register replacement road prefab: ruleId='{0}', source='{1}'", ruleId, source.name);
                UnityEngine.Object.Destroy(clone);
                return source;
            }

            m_ReplacementRoadPrefabs[cacheKey] = clone;
            m_RuntimePrefabsPendingUpdate = true;
            addedPrefab = true;
            Mod.Log.InfoFormat("Road replacement prefab created: ruleId='{0}', source='{1}', sourceId='{2}', clone='{3}', cloneId='{4}', sections={5}",
                ruleId, source.name, source.GetPrefabID(), clone.name, clone.GetPrefabID(), replacementSections.Length);
            return clone;
        }

        private NetSectionPrefab GetOrCreateReplacementSection(int ruleId, string variantKey,
            NetSectionPrefab source, Dictionary<Entity, Entity> replacementPieces, ref bool addedPrefab)
        {
            if (source == null || !m_PrefabSystem.TryGetEntity(source, out Entity sourceEntity))
                return source;

            string cacheKey = variantKey + "|section|" + source.GetPrefabID();
            if (m_ReplacementSections.TryGetValue(cacheKey, out Entity cachedEntity) &&
                EntityManager.Exists(cachedEntity) &&
                m_PrefabSystem.TryGetPrefab<NetSectionPrefab>(cachedEntity, out NetSectionPrefab cached))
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
                    ruleId, variantKey, sourceInfo.m_Section, replacementPieces, ref addedPrefab);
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

            string cloneName = source.name + " - Replacement Solutions Rule " + ruleId + " " + ShortHash(cacheKey);
            var clone = (NetSectionPrefab)source.Clone(cloneName);
            clone.m_Pieces = replacementPiecesInfo;
            clone.m_SubSections = replacementSubSections;
            if (!m_PrefabSystem.AddPrefab(clone))
            {
                Mod.Log.WarnFormat("Could not register replacement road section: ruleId='{0}', source='{1}'", ruleId, source.name);
                UnityEngine.Object.Destroy(clone);
                return source;
            }

            Entity cloneEntity = m_PrefabSystem.GetEntity(clone);
            m_ReplacementSections[cacheKey] = cloneEntity;
            m_RuntimePrefabsPendingUpdate = true;
            addedPrefab = true;
            Mod.Log.InfoFormat("Road replacement section created: ruleId='{0}', source='{1}', clone='{2}', replacedPieces={3}, nestedSections={4}",
                ruleId, source.name, clone.name, replacementPiecesInfo.Count(info => info?.m_Piece != null), replacementSubSections.Length);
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
                    Mod.Log.Info("\n" + string.Join("\n", lines));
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

        private SurfaceAsset[] ClonePieceMaterials(int ruleId, string variantKey, RenderPrefab sourcePiece)
        {
            SurfaceAsset[] sourceMaterials = sourcePiece.surfaceAssets?.ToArray() ?? Array.Empty<SurfaceAsset>();
            var clones = (SurfaceAsset[])sourceMaterials.Clone();
            bool changed = false;
            for (int index = 0; index < sourceMaterials.Length; index++)
            {
                SurfaceAsset source = sourceMaterials[index];
                if (source == null) continue;
                List<string> regionIds = GetRoadTextureRegions(sourcePiece, index, source);
                if (regionIds.Count == 0) continue;
                SurfaceAsset replacement = GetOrCreateReplacementMaterial(ruleId, variantKey, source, regionIds);
                if (replacement == null || replacement == source) continue;
                clones[index] = replacement;
                changed = true;
                Mod.Log.InfoFormat("Road texture material assigned to mesh: piecePrefab='{0}' [{1}], geometryAsset='{2}' [{3}], assetInstanceId={4}, materialSlot={5}, region='{6}', sourceSurface='{7}', replacementSurface='{8}'",
                    sourcePiece.name, sourcePiece.GetPrefabID(),
                    sourcePiece.geometryAsset != null ? sourcePiece.geometryAsset.name : "<none>",
                    sourcePiece.geometryAsset != null ? sourcePiece.geometryAsset.id.ToString() : "<none>",
                    sourcePiece.geometryAsset != null ? sourcePiece.geometryAsset.GetInstanceId() : 0,
                    index, string.Join("+", regionIds), source.name, replacement.name);
            }
            return changed ? clones : null;
        }

        private static List<string> GetRoadTextureRegions(RenderPrefab piece, int slotIndex, SurfaceAsset surface)
        {
            var regions = new List<string>(2);
            bool loadedSurface = false;
            try
            {
                surface.LoadProperties(useVT: false);
                loadedSurface = true;
                if (surface.textures == null) return regions;

                bool hasRoadwayWorldspace = surface.textures.TryGetValue("_WorldspaceAlbedo", out TextureAsset worldspaceAlbedo) &&
                    worldspaceAlbedo != null && worldspaceAlbedo.name.StartsWith("RoadEUWorldspace_BaseColor_", StringComparison.Ordinal);
                bool hasRoadEuAtlas = surface.textures.TryGetValue("_BaseColorMap", out TextureAsset baseColor) &&
                    baseColor != null && baseColor.name.StartsWith(RoadAtlasRegions.DefiningTexturePrefix, StringComparison.Ordinal);

                if (hasRoadwayWorldspace) regions.Add("roadway");
                if (hasRoadEuAtlas) regions.Add("sidewalk");

                Mod.Log.InfoFormat("Road material slot classified by prefab SurfaceAsset maps: piece='{0}' [{1}], slot={2}, classifiedAs='{3}', worldspaceAlbedo='{4}', baseColorMap='{5}'",
                    piece.name, piece.GetPrefabID(), slotIndex, regions.Count == 0 ? "none" : string.Join("+", regions),
                    hasRoadwayWorldspace ? worldspaceAlbedo.name : "<no RoadEU worldspace map>",
                    hasRoadEuAtlas ? baseColor.name : "<no RoadEU atlas>");
                return regions;
            }
            catch (Exception exception)
            {
                Mod.Log.Warn(exception, "Could not classify road material slot from prefab SurfaceAsset maps: piece=" + piece.name + ", slot=" + slotIndex);
                return regions;
            }
            finally
            {
                if (loadedSurface) surface.UnloadProperties();
            }
        }

        private SurfaceAsset GetOrCreateReplacementMaterial(int ruleId, string variantKey, SurfaceAsset source,
            IReadOnlyCollection<string> regionIds)
        {
            string regionId = string.Join("+", regionIds.OrderBy(region => region, StringComparer.Ordinal));
            string materialKey = variantKey + "|region=" + regionId + "|" + source.id;
            m_ReplacementMaterials.TryGetValue(materialKey, out SurfaceAsset cachedMaterial);

            bool loaded = false;
            try
            {
                source.LoadProperties(useVT: false);
                loaded = true;
                var textures = source.textures.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
                bool hasReplacementKeywords = TryGetReplacementNormalKeywords(ruleId, regionIds,
                    out string[] replacementKeywords, out string keywordSource);
                IEnumerable<string> effectiveKeywords = hasReplacementKeywords ? replacementKeywords : source.keywords;
                int changedMaps = 0;
                if (regionIds.Contains("roadway"))
                {
                    foreach (RoadAtlasTextureLayer layer in RoadAtlasRegions.RoadEuTextureLayers)
                    {
                        RoadAtlasRegion roadway = RoadAtlasRegions.RoadEu.First(region => region.Id == "roadway");
                        string worldspaceProperty = roadway.GetDestinationProperty(layer.MaterialProperty);
                        string expectedPrefix = worldspaceProperty == "_WorldspaceAlbedo" ? "RoadEUWorldspace_BaseColor_" :
                            worldspaceProperty == "_WorldspaceNormalMap" ? "RoadEUWorldspace_Normal_" :
                            worldspaceProperty == "_WorldspaceMaskMap" ? "RoadEUWorldspace_MaskMap_" : null;
                        if (expectedPrefix != null && textures.TryGetValue(worldspaceProperty, out TextureAsset originalWorldspace) &&
                            originalWorldspace != null && originalWorldspace.name.StartsWith(expectedPrefix, StringComparison.Ordinal) &&
                            RoadTextureSourceRegistry.TryGet(ruleId, "roadway", worldspaceProperty, out _, out _))
                        {
                            TextureAsset replacement = GetOrCreateCapturedTexture(ruleId, "roadway", worldspaceProperty, layer);
                            if (replacement != null)
                            {
                                textures[worldspaceProperty] = replacement;
                                changedMaps++;
                            }
                        }
                    }

                }
                if (regionIds.Contains("sidewalk"))
                {
                    ReplaceStandardRoadMap(textures, ruleId, "sidewalk", "_BaseColorMap",
                        "RoadEU_BaseColor_", true, ref changedMaps);
                    ReplaceStandardRoadMap(textures, ruleId, "sidewalk", "_NormalMap",
                        "RoadEU_Normal_", false, ref changedMaps);
                }
                if (cachedMaterial != null)
                {
                    cachedMaterial.UpdateTextures(textures);
                    cachedMaterial.UpdateKeywords(effectiveKeywords);
                    Mod.Log.InfoFormat("Road material clone refreshed: ruleId='{0}', source='{1}', clone='{2}', replacedMaps={3}, keywordSource='{4}', keywords=[{5}]",
                        ruleId, source.name, cachedMaterial.name, changedMaps,
                        hasReplacementKeywords ? keywordSource : "road prefab material",
                        string.Join(",", effectiveKeywords.OrderBy(keyword => keyword, StringComparer.Ordinal)));
                    return cachedMaterial;
                }
                if (changedMaps == 0) return source;

                string assetName = "RoadMaterial_Rule_" + ruleId + "_" + ShortHash(materialKey);
                SurfaceAsset clone = m_RuntimeAssetDatabase.AddAsset<SurfaceAsset>(
                    AssetDataPath.Create("Replacement Solutions Runtime", assetName), CreateRuntimeGuid("Surface/" + materialKey));
                if (clone == null) return null;
                clone.CopyFrom(source);
                clone.UpdateTextures(textures);
                clone.UpdateKeywords(effectiveKeywords);
                m_ReplacementMaterials[materialKey] = clone;
                LogRoadMaterialComparison(source, clone);
                Mod.Log.InfoFormat("Road material clone created: ruleId='{0}', source='{1}', clone='{2}', replacedMaps={3}, keywordSource='{4}', keywords=[{5}]",
                    ruleId, source.name, clone.name, changedMaps,
                    hasReplacementKeywords ? keywordSource : "road prefab material",
                    string.Join(",", effectiveKeywords.OrderBy(keyword => keyword, StringComparer.Ordinal)));
                return clone;
            }
            catch (Exception exception)
            {
                Mod.Log.Error(exception, "Could not clone road material " + source.name);
                return null;
            }
            finally
            {
                if (loaded) source.UnloadProperties();
            }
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
                Mod.Log.WarnFormat("Road material keyword sources conflict: ruleId='{0}', regions=[{1}]; keeping road prefab keywords because this material slot serves both normal maps",
                    ruleId, string.Join("; ", candidates.Select(candidate => candidate.Region + "=[" +
                        string.Join(",", candidate.Keywords.OrderBy(keyword => keyword, StringComparer.Ordinal)) + "]")));
                keywords = Array.Empty<string>();
                sourceDescription = "conflict";
                return false;
            }

            keywords = first;
            sourceDescription = string.Join("+", candidates.Select(candidate => candidate.Region));
            return true;
        }

        private void ReplaceStandardRoadMap(Dictionary<string, TextureAsset> textures, int ruleId,
            string regionId, string property, string expectedPrefix, bool isSrgb, ref int changedMaps)
        {
            if (!textures.TryGetValue(property, out TextureAsset original) || original == null ||
                !original.name.StartsWith(expectedPrefix, StringComparison.Ordinal)) return;
            if (!RoadTextureSourceRegistry.TryGet(ruleId, regionId, property, out _, out _)) return;
            var layer = new RoadAtlasTextureLayer(property, original.name, isSrgb);
            TextureAsset replacement = GetOrCreateCapturedTexture(ruleId, regionId, property, layer);
            if (replacement == null) return;
            textures[property] = replacement;
            changedMaps++;
            Mod.Log.InfoFormat("Road standard material map replaced directly: ruleId='{0}', region='{1}', property='{2}', texture='{3}'",
                ruleId, regionId, property, replacement.name);
        }

        private static void LogRoadMaterialComparison(SurfaceAsset source, SurfaceAsset clone)
        {
            try
            {
                string Describe(SurfaceAsset material)
                {
                    string textures = string.Join("; ", material.textures.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                        .Select(pair => pair.Key + "=" + (pair.Value == null ? "<null>" : pair.Value.name + " [" + pair.Value.id + "]") +
                            ", handledByVT=" + material.IsHandledByVirtualTexturing(pair)));
                    return "name=" + material.name + ", template=" + material.materialTemplateHash +
                        ", isVT=" + typeof(SurfaceAsset).GetField("m_IsVTMaterial", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(material) + ", usingVT=" + material.isCurrentlyUsingVT +
                        ", vtAsset=" + material.hasVTSurfaceAsset + ", stacks=" + material.stackCount +
                        ", atlasInfos=" + (material.VTAtlassingInfos == null ? "null" : string.Join(",", material.VTAtlassingInfos.Select(info => info.ToString()))) +
                        ", reservedInfos=" + (material.PreReservedAtlassingInfos == null ? "null" : string.Join(",", material.PreReservedAtlassingInfos.Select(info => info.ToString()))) +
                        "\n    keywords: " + string.Join(", ", material.keywords.OrderBy(value => value, StringComparer.Ordinal)) +
                        "\n    floats: " + string.Join("; ", material.floats.OrderBy(pair => pair.Key).Select(pair => pair.Key + "=" + pair.Value)) +
                        "\n    ints: " + string.Join("; ", material.ints.OrderBy(pair => pair.Key).Select(pair => pair.Key + "=" + pair.Value)) +
                        "\n    vectors: " + string.Join("; ", material.vectors.OrderBy(pair => pair.Key).Select(pair => pair.Key + "=" + pair.Value)) +
                        "\n    colors: " + string.Join("; ", material.colors.OrderBy(pair => pair.Key).Select(pair => pair.Key + "=" + pair.Value)) +
                        "\n    textures: " + textures;
                }
                Mod.Log.Info("Road material comparison (source loaded without VT; clone after CopyFrom):\n  SOURCE: " + Describe(source) + "\n  CLONE: " + Describe(clone));
            }
            catch (Exception exception)
            {
                Mod.Log.Warn(exception, "Road material comparison failed");
            }
        }

        private TextureAsset GetOrCreateCapturedTexture(int ruleId, string region, string destinationProperty, RoadAtlasTextureLayer layer)
        {
            if (!RoadTextureSourceRegistry.TryGet(ruleId, region, destinationProperty, out TextureAsset sourceAsset, out Texture sourceTexture))
            {
                Mod.Log.WarnFormat("Road replacement source texture was not captured: ruleId='{0}', region='{1}', destination='{2}'",
                    ruleId, region, destinationProperty);
                return null;
            }
            if (sourceAsset != null) return sourceAsset;

            string sourceId = sourceAsset != null ? sourceAsset.id.ToString() : sourceTexture != null ? sourceTexture.GetInstanceID().ToString() : "none";
            string key = ruleId + "|" + region + "|" + destinationProperty + "|" + sourceId;
            if (m_RoadwaySourceTextures.TryGetValue(key, out TextureAsset cached)) return cached;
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
                copy.name = "Road_Rule_" + ruleId + "_" + region + destinationProperty;
                TextureAsset registered = m_RuntimeAssetDatabase.AddAsset<TextureAsset, Texture>(
                    AssetDataPath.Create("Replacement Solutions Runtime", "RoadTexture_Rule_" + ruleId + "_" + region + destinationProperty),
                    copy, CreateRuntimeGuid("Texture/" + key));
                if (registered == null) throw new InvalidOperationException("Could not register the captured roadway texture");
                m_RoadwaySourceTextures[key] = registered;
                Mod.Log.InfoFormat("Road texture registered from captured surface texture unchanged: ruleId='{0}', region='{1}', destination='{2}', sourceAsset='{3}', sourceTexture='{4}', size={5}x{6}",
                    ruleId, region, destinationProperty, sourceAsset != null ? sourceAsset.name : "<material texture>",
                    sourceTexture.name, copy.width, copy.height);
                copy = null;
                return registered;
            }
            catch (Exception exception)
            {
                Mod.Log.Error(exception, "Could not prepare captured roadway texture " + destinationProperty);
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
                Dictionary<Entity, List<LaneWearSnapshot>> laneSnapshots = CaptureLaneWearSnapshots(roadsToRestore.Keys);

                foreach (KeyValuePair<Entity, Entity> target in roadsToRestore)
                {
                    Entity road = target.Key;
                    Entity originalPrefab = target.Value;
                    if (!EntityManager.Exists(road) || !EntityManager.HasComponent<PrefabRef>(road)) continue;
                    Entity replacedPrefab = EntityManager.GetComponentData<PrefabRef>(road).m_Prefab;
                    BeginRoadConditionTransfer(road, laneSnapshots);
                    EntityManager.SetComponentData(road, new PrefabRef(originalPrefab));
                    EnsureComponent<Updated>(road);
                    Mod.Log.InfoFormat("Road PrefabRef restored by prefab name: road={0}, replacementPrefab='{1}', originalPrefab='{2}'",
                        road, m_PrefabSystem.GetPrefabName(replacedPrefab), m_PrefabSystem.GetPrefabName(originalPrefab));
                    restored++;
                }
            }
            Mod.Log.InfoFormat("Road Revert All completed: roadsRestored={0}; source prefabs resolved by replacement prefab name", restored);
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

            Mod.Log.WarnFormat("Road revert skipped ambiguous source prefab name: replacement='{0}', sourceName='{1}', candidates={2}, matchingSections={3}",
                m_PrefabSystem.GetPrefabName(replacementPrefabEntity), originalName, candidates.Count, matchingCandidates.Count);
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
            if (!m_PrefabSystem.TryGetPrefab<NetGeometryPrefab>(prefabEntity, out NetGeometryPrefab prefab) || prefab == null)
                return false;
            return TryGetOriginalRoadPrefabName(m_PrefabSystem.GetPrefabName(prefabEntity), out _);
        }

        private Dictionary<Entity, List<LaneWearSnapshot>> CaptureLaneWearSnapshots(IEnumerable<Entity> roads)
        {
            var roadOwners = new HashSet<Entity>(roads);
            var snapshots = new Dictionary<Entity, List<LaneWearSnapshot>>();
            if (roadOwners.Count == 0) return snapshots;

            using (NativeArray<Entity> lanes = m_LaneConditionQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity lane in lanes)
                {
                    Entity owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
                    if (!roadOwners.Contains(owner)) continue;
                    if (!snapshots.TryGetValue(owner, out List<LaneWearSnapshot> ownerSnapshots))
                    {
                        ownerSnapshots = new List<LaneWearSnapshot>();
                        snapshots.Add(owner, ownerSnapshots);
                    }

                    Curve curve = EntityManager.GetComponentData<Curve>(lane);
                    ownerSnapshots.Add(new LaneWearSnapshot
                    {
                        Entity = lane,
                        Midpoint = MathUtils.Position(curve.m_Bezier, 0.5f),
                        Wear = EntityManager.GetComponentData<LaneCondition>(lane).m_Wear,
                        IsParkingLane = EntityManager.HasComponent<Game.Net.ParkingLane>(lane),
                    });
                }
            }

            return snapshots;
        }

        private void BeginRoadConditionTransfer(Entity road, Dictionary<Entity, List<LaneWearSnapshot>> laneSnapshots)
        {
            // Keep the first pre-replacement state if another request arrives
            // before the game's network pipeline has recreated this road's lanes.
            if (m_PendingRoadConditionTransfers.ContainsKey(road)) return;

            var transfer = new PendingRoadConditionTransfer();
            if (EntityManager.HasComponent<NetCondition>(road))
            {
                transfer.NetCondition = EntityManager.GetComponentData<NetCondition>(road);
                transfer.HasNetCondition = true;
            }
            if (laneSnapshots.TryGetValue(road, out List<LaneWearSnapshot> sourceLanes))
                transfer.Lanes.AddRange(sourceLanes);

            m_PendingRoadConditionTransfers.Add(road, transfer);
            Mod.Log.InfoFormat("Road condition captured before prefab change: road={0}, hasNetCondition={1}, netWear={2}, laneConditions={3}, wornLanes={4}",
                road, transfer.HasNetCondition,
                transfer.HasNetCondition ? transfer.NetCondition.m_Wear.ToString() : "<none>",
                transfer.Lanes.Count, transfer.Lanes.Count(lane => lane.Wear > 0.05f));
        }

        private void RestorePendingRoadConditions()
        {
            if (m_PendingRoadConditionTransfers.Count == 0) return;

            var activeLanesByOwner = new Dictionary<Entity, List<LaneWearTarget>>();
            using (NativeArray<Entity> lanes = m_LaneConditionQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity lane in lanes)
                {
                    Entity owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
                    if (!m_PendingRoadConditionTransfers.ContainsKey(owner)) continue;
                    if (!activeLanesByOwner.TryGetValue(owner, out List<LaneWearTarget> ownerLanes))
                    {
                        ownerLanes = new List<LaneWearTarget>();
                        activeLanesByOwner.Add(owner, ownerLanes);
                    }

                    Curve curve = EntityManager.GetComponentData<Curve>(lane);
                    ownerLanes.Add(new LaneWearTarget
                    {
                        Entity = lane,
                        Midpoint = MathUtils.Position(curve.m_Bezier, 0.5f),
                        IsParkingLane = EntityManager.HasComponent<Game.Net.ParkingLane>(lane),
                    });
                }
            }

            foreach (KeyValuePair<Entity, PendingRoadConditionTransfer> entry in m_PendingRoadConditionTransfers.ToArray())
            {
                Entity road = entry.Key;
                PendingRoadConditionTransfer transfer = entry.Value;
                transfer.FramesWaiting++;
                if (!EntityManager.Exists(road))
                {
                    Mod.Log.WarnFormat("Road condition transfer abandoned because road entity no longer exists: road={0}, sourceLanes={1}",
                        road, transfer.Lanes.Count);
                    m_PendingRoadConditionTransfers.Remove(road);
                    continue;
                }

                // Created is removed before this system's next PrefabUpdate pass
                // in this game pipeline. Let the road composition pipeline run
                // for two frames, then use its live lane set.
                if (transfer.FramesWaiting >= 2 &&
                    activeLanesByOwner.TryGetValue(road, out List<LaneWearTarget> activeLanes) && activeLanes.Count > 0)
                {
                    int laneConditionsRestored = 0;
                    int reusedLaneEntities = 0;
                    if (transfer.Lanes.Count > 0)
                    {
                        foreach (LaneWearTarget target in activeLanes)
                        {
                            if (transfer.Lanes.Any(source => source.Entity == target.Entity)) reusedLaneEntities++;
                            LaneWearSnapshot nearest = transfer.Lanes[0];
                            float nearestDistance = float.MaxValue;
                            foreach (LaneWearSnapshot source in transfer.Lanes)
                            {
                                float distance = math.distancesq(source.Midpoint, target.Midpoint) +
                                    (source.IsParkingLane == target.IsParkingLane ? 0f : 100f);
                                if (distance >= nearestDistance) continue;
                                nearestDistance = distance;
                                nearest = source;
                            }

                            LaneCondition condition = EntityManager.GetComponentData<LaneCondition>(target.Entity);
                            condition.m_Wear = nearest.Wear;
                            EntityManager.SetComponentData(target.Entity, condition);
                            laneConditionsRestored++;
                        }
                    }

                    bool netConditionRestored = false;
                    if (transfer.HasNetCondition && EntityManager.Exists(road) && EntityManager.HasComponent<NetCondition>(road))
                    {
                        EntityManager.SetComponentData(road, transfer.NetCondition);
                        netConditionRestored = true;
                    }
                    Mod.Log.InfoFormat("Road condition restored after lane rebuild: road={0}, sourceLanes={1}, activeLanes={2}, reusedLaneEntities={3}, laneConditionsRestored={4}, netConditionRestored={5}, netWear={6}",
                        road, transfer.Lanes.Count, activeLanes.Count, reusedLaneEntities, laneConditionsRestored, netConditionRestored,
                        netConditionRestored ? transfer.NetCondition.m_Wear.ToString() : "<unavailable>");
                    m_PendingRoadConditionTransfers.Remove(road);
                }
                else if (transfer.FramesWaiting >= 120)
                {
                    bool netConditionRestored = false;
                    if (transfer.HasNetCondition && EntityManager.Exists(road) && EntityManager.HasComponent<NetCondition>(road))
                    {
                        EntityManager.SetComponentData(road, transfer.NetCondition);
                        netConditionRestored = true;
                    }
                    Mod.Log.WarnFormat("Road condition transfer timed out waiting for active rebuilt lanes: road={0}, sourceLanes={1}, netConditionRestored={2}; lane wear was not restored",
                        road, transfer.Lanes.Count, netConditionRestored);
                    m_PendingRoadConditionTransfers.Remove(road);
                }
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

        private static string ShortHash(string value)
        {
            using (SHA256 sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", string.Empty).Substring(0, 16);
        }

    }
}
