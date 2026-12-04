using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.IO.AssetDatabase;
using Game;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Rendering;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;

namespace AutomaticTextureReplacer
{
    // Bounded diagnostic for one network transaction. Group and loading counts
    // are taken only from MeshBatch entries attached to its tracked entities.
    public sealed partial class RoadReplacementTraceSystem : GameSystemBase
    {
        // The detailed composition audit can traverse thousands of meshes and
        // materials in one frame. Enable only when investigating rendering.
        private static readonly bool DetailedRenderDiagnostics = false;
        private readonly Dictionary<Entity, Entity> m_Roads = new Dictionary<Entity, Entity>();
        private readonly Dictionary<Entity, string> m_SourceRoadNames = new Dictionary<Entity, string>();
        private readonly Dictionary<Entity, Entity> m_SourceRoadPrefabs = new Dictionary<Entity, Entity>();
        private readonly HashSet<Entity> m_RailwayRoads = new HashSet<Entity>();
        private readonly List<Entity> m_Temporary = new List<Entity>();
        private BatchManagerSystem m_Batches;
        private BatchMeshSystem m_Meshes;
        private PrefabSystem m_Prefabs;
        private EntityQuery m_LiveCrosswalkLaneQuery;
        private int m_StartFrame;
        private int m_CommitFrame = -1;
        private int m_LastFrame = -1;
        private int m_Sequence;
        private bool m_GravelCompositionAuditLogged;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Batches = World.GetOrCreateSystemManaged<BatchManagerSystem>();
            m_Meshes = World.GetOrCreateSystemManaged<BatchMeshSystem>();
            m_Prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_LiveCrosswalkLaneQuery = GetEntityQuery(
                ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.ReadOnly<Game.Net.PedestrianLane>(),
                ComponentType.ReadOnly<MeshBatch>());
        }

        internal bool RailwayOnly => m_Roads.Count != 0 && m_RailwayRoads.Count == m_Roads.Count;

        internal void Track(Entity road, Entity target, bool railway)
        {
            if (m_Roads.Count == 0 || m_CommitFrame >= 0)
            {
                m_Roads.Clear();
                m_SourceRoadNames.Clear();
                m_SourceRoadPrefabs.Clear();
                m_RailwayRoads.Clear();
                m_Temporary.Clear();
                m_CommitFrame = -1;
                m_StartFrame = UnityEngine.Time.frameCount;
                m_LastFrame = -1;
                m_GravelCompositionAuditLogged = false;
                m_Sequence++;
                /* if (!railway) Mod.Log.InfoFormat("Road render trace start: id={0}, frame={1}", m_Sequence, m_StartFrame); */
            }
            m_Roads[road] = target;
            string sourceName = "<unknown>";
            Entity sourcePrefab = Entity.Null;
            if (EntityManager.Exists(road) && EntityManager.HasComponent<PrefabRef>(road))
            {
                sourcePrefab = EntityManager.GetComponentData<PrefabRef>(road).m_Prefab;
                sourceName = m_Prefabs.GetPrefabName(sourcePrefab) ?? "<unknown>";
            }
            m_SourceRoadNames[road] = sourceName;
            m_SourceRoadPrefabs[road] = sourcePrefab;
            if (railway) m_RailwayRoads.Add(road); else m_RailwayRoads.Remove(road);
        }

        internal void SetTemporaryEdges(NativeArray<Entity> edges)
        {
            m_Temporary.Clear();
            foreach (Entity edge in edges)
            {
                if (EntityManager.Exists(edge) && EntityManager.HasComponent<Temp>(edge) &&
                    m_Roads.ContainsKey(EntityManager.GetComponentData<Temp>(edge).m_Original))
                    m_Temporary.Add(edge);
            }
        }

        internal void Committed() => m_CommitFrame = UnityEngine.Time.frameCount;

        internal void PreserveOriginalVisibility()
        {
            if (m_Roads.Count == 0 || m_CommitFrame >= 0) return;
            int revealed = 0;
            foreach (Entity road in m_Roads.Keys)
            {
                if (!EntityManager.Exists(road) || EntityManager.HasComponent<Deleted>(road) ||
                    EntityManager.HasComponent<Temp>(road) || !EntityManager.HasComponent<Hidden>(road)) continue;
                EntityManager.RemoveComponent<Hidden>(road);
                if (!EntityManager.HasComponent<BatchesUpdated>(road))
                    EntityManager.AddComponent<BatchesUpdated>(road);
                revealed++;
            }
            /* if (revealed > 0 && !RailwayOnly)
                Mod.Log.InfoFormat("Road render visibility preserved: id={0}, frame={1}, originalsRevealed={2}",
                    m_Sequence, UnityEngine.Time.frameCount, revealed); */
        }

        protected override void OnUpdate()
        {
            if (m_Roads.Count == 0 || m_LastFrame == UnityEngine.Time.frameCount) return;
            m_LastFrame = UnityEngine.Time.frameCount;
            Capture("preculling");
            if (!m_GravelCompositionAuditLogged && m_CommitFrame >= 0 &&
                UnityEngine.Time.frameCount - m_CommitFrame >= 10 && !RailwayOnly)
            {
                m_GravelCompositionAuditLogged = true;
                AuditTrackedRoadCompositions();
            }
            if ((m_CommitFrame >= 0 && UnityEngine.Time.frameCount - m_CommitFrame >= 20) ||
                UnityEngine.Time.frameCount - m_StartFrame >= 180)
            {
                /* if (!RailwayOnly) Mod.Log.InfoFormat("Road render trace end: id={0}, frame={1}, committed={2}",
                    m_Sequence, UnityEngine.Time.frameCount, m_CommitFrame >= 0); */
                m_Roads.Clear();
                m_SourceRoadNames.Clear();
                m_SourceRoadPrefabs.Clear();
                m_RailwayRoads.Clear();
                m_Temporary.Clear();
            }
        }

        internal void Capture(string stage)
        {
            if (!DetailedRenderDiagnostics || m_Roads.Count == 0 || RailwayOnly) return;
            int exists = 0, hidden = 0, target = 0, updated = 0, withBatches = 0, tempExists = 0, tempHidden = 0, tempWithBatches = 0;
            var groups = new HashSet<int>();
            foreach (var pair in m_Roads)
            {
                Entity road = pair.Key;
                if (!EntityManager.Exists(road)) continue;
                exists++;
                if (EntityManager.HasComponent<Hidden>(road)) hidden++;
                if (EntityManager.HasComponent<PrefabRef>(road) && EntityManager.GetComponentData<PrefabRef>(road).m_Prefab == pair.Value) target++;
                if (EntityManager.HasComponent<BatchesUpdated>(road)) updated++;
                if (!EntityManager.HasBuffer<MeshBatch>(road)) continue;
                var batches = EntityManager.GetBuffer<MeshBatch>(road, true);
                if (batches.Length > 0) withBatches++;
                foreach (MeshBatch batch in batches) groups.Add(batch.m_GroupIndex);
            }

            foreach (Entity edge in m_Temporary)
            {
                if (!EntityManager.Exists(edge)) continue;
                tempExists++;
                if (EntityManager.HasComponent<Temp>(edge) &&
                    (EntityManager.GetComponentData<Temp>(edge).m_Flags & TempFlags.Hidden) != 0) tempHidden++;
                if (!EntityManager.HasBuffer<MeshBatch>(edge)) continue;
                var batches = EntityManager.GetBuffer<MeshBatch>(edge, true);
                if (batches.Length > 0) tempWithBatches++;
                foreach (MeshBatch batch in batches) groups.Add(batch.m_GroupIndex);
            }

            var nativeGroups = m_Batches.GetNativeBatchGroups(true, out var groupDeps);
            var loading = m_Meshes.GetLoadingState(out var loadingDeps);
            groupDeps.Complete();
            loadingDeps.Complete();
            var managed = m_Batches.GetManagedBatches();
            var counts = new Dictionary<string, int>();
            int validGroups = 0, loadedMaterial = 0, otherMaterial = 0, missingMesh = 0;
            var samples = new List<string>();
            foreach (int group in groups)
            {
                if (group < 0 || group >= nativeGroups.GetGroupCount() || !nativeGroups.IsValidGroup(group)) continue;
                validGroups++;
                for (int i = 0; i < nativeGroups.GetBatchCount(group); i++)
                {
                    int index = nativeGroups.GetManagedBatchIndex(group, i);
                    if (index < 0) continue;
                    string state = index < loading.Length ? loading[index].ToString() : "out-of-range";
                    counts.TryGetValue(state, out int count);
                    counts[state] = count + 1;
                    if (!(managed.GetBatch(index) is CustomBatch batch)) continue;
                    if (batch.loadedMaterial != null && batch.material == batch.loadedMaterial) loadedMaterial++; else otherMaterial++;
                    if (batch.mesh == null) missingMesh++;
                    if (samples.Count < 3)
                        samples.Add(string.Format("g{0}/b{1}:{2},surface={3},material={4},loaded={5},mesh={6}",
                            group, index, state, batch.sourceSurface?.name ?? "null", batch.material != null ? batch.material.name : "null",
                            batch.loadedMaterial != null ? batch.loadedMaterial.name : "null", batch.mesh != null ? batch.mesh.name : "null"));
                }
            }
            /* Mod.Log.InfoFormat("Road render trace: id={0}, frame={1}, stage={2}, sinceStart={3}, sinceCommit={4}, roads={5}, exists={6}, hidden={7}, targetPrefab={8}, batchesUpdated={9}, roadsWithMeshBatch={10}, temp={11}, tempHiddenFlag={12}, groups={13}/{14}, loading=[{15}], loadedMaterial={16}, otherMaterial={17}, missingMesh={18}, samples=[{19}], tempWithMeshBatch={20}",
                m_Sequence, UnityEngine.Time.frameCount, stage, UnityEngine.Time.frameCount - m_StartFrame, m_CommitFrame < 0 ? -1 : UnityEngine.Time.frameCount - m_CommitFrame,
                m_Roads.Count, exists, hidden, target, updated, withBatches, tempExists, tempHidden, validGroups, groups.Count,
                string.Join(",", counts.OrderBy(pair => pair.Key).Select(pair => pair.Key + "=" + pair.Value)), loadedMaterial, otherMaterial, missingMesh, string.Join("; ", samples), tempWithBatches); */
        }

        private void AuditTrackedRoadCompositions()
        {
            var auditedBuffers = new HashSet<Entity>();
            var auditedSourcePrefabs = new HashSet<Entity>();
            var selectedRoads = m_Roads
                .Where(pair => m_SourceRoadNames.TryGetValue(pair.Key, out string name) &&
                    name.IndexOf("Gravel Road", StringComparison.OrdinalIgnoreCase) >= 0)
                .Take(6).ToArray();
            /* Mod.Log.InfoFormat("Road gravel composition audit: traceId={0}, trackedGravelRoads={1}, sampled={2}",
                m_Sequence,
                m_SourceRoadNames.Count(pair => pair.Value.IndexOf("Gravel Road", StringComparison.OrdinalIgnoreCase) >= 0),
                selectedRoads.Length); */
            if (selectedRoads.Length == 0)
            {
                /* Mod.Log.Warn("Road gravel composition audit: this replacement transaction did not include a source prefab named 'Gravel Road'. Replace a Gravel Road to capture its composition."); */
                return;
            }

            foreach (KeyValuePair<Entity, Entity> trackedRoad in selectedRoads)
            {
                Entity road = trackedRoad.Key;
                if (m_RailwayRoads.Contains(road) || !EntityManager.Exists(road)) continue;
                string sourceName = m_SourceRoadNames.TryGetValue(road, out string recordedName)
                    ? recordedName : "<unknown>";
                string currentName = EntityManager.HasComponent<PrefabRef>(road)
                    ? m_Prefabs.GetPrefabName(EntityManager.GetComponentData<PrefabRef>(road).m_Prefab)
                    : "<no PrefabRef>";
                /* Mod.Log.InfoFormat("Road gravel composition road: traceId={0}, road={1}, sourcePrefab='{2}', currentPrefab='{3}', hasComposition={4}",
                    m_Sequence, road, sourceName, currentName, EntityManager.HasComponent<Composition>(road)); */
                if (m_SourceRoadPrefabs.TryGetValue(road, out Entity sourcePrefab) &&
                    sourcePrefab != Entity.Null && auditedSourcePrefabs.Add(sourcePrefab))
                    AuditSourceRoadPrefab(road, sourcePrefab, auditedBuffers);
                AuditEntityBatches(road, "road", road);
                if (!EntityManager.HasComponent<Composition>(road)) continue;

                Composition composition = EntityManager.GetComponentData<Composition>(road);
                AuditCompositionEntity(road, "edge", composition.m_Edge, auditedBuffers);
                AuditCompositionEntity(road, "start-node", composition.m_StartNode, auditedBuffers);
                AuditCompositionEntity(road, "end-node", composition.m_EndNode, auditedBuffers);
                AuditRoadSubLanes(road);
            }
        }

        private void AuditSourceRoadPrefab(Entity road, Entity prefabEntity, HashSet<Entity> auditedBuffers)
        {
            string prefabName = m_Prefabs.TryGetPrefab<NetGeometryPrefab>(prefabEntity,
                out NetGeometryPrefab prefab) && prefab != null ? prefab.name : "<unresolved>";
            bool hasCompositions = EntityManager.HasBuffer<Game.Prefabs.NetGeometryComposition>(prefabEntity);
            /* Mod.Log.InfoFormat("Road gravel source prefab: traceId={0}, road={1}, prefab={2}, name='{3}', hasCompositions={4}",
                m_Sequence, road, prefabEntity, prefabName, hasCompositions); */
            if (!hasCompositions) return;

            DynamicBuffer<Game.Prefabs.NetGeometryComposition> compositions =
                EntityManager.GetBuffer<Game.Prefabs.NetGeometryComposition>(prefabEntity, true);
            for (int index = 0; index < compositions.Length; index++)
            {
                Entity composition = compositions[index].m_Composition;
                /* Mod.Log.InfoFormat("Road gravel source composition reference: traceId={0}, road={1}, prefab={2}, index={3}, composition={4}",
                    m_Sequence, road, prefabEntity, index, composition); */
                AuditCompositionEntity(road, "source-prefab:" + index, composition, auditedBuffers);
            }
        }

        private void AuditRoadSubLanes(Entity road)
        {
            var owners = new HashSet<Entity> { road };
            if (EntityManager.HasComponent<Edge>(road))
            {
                Edge edge = EntityManager.GetComponentData<Edge>(road);
                owners.Add(edge.m_Start);
                owners.Add(edge.m_End);
            }

            var visited = new HashSet<Entity>();
            foreach (Entity owner in owners)
            {
                if (owner == Entity.Null || !EntityManager.Exists(owner) ||
                    !EntityManager.HasBuffer<Game.Net.SubLane>(owner)) continue;
                foreach (Game.Net.SubLane item in EntityManager.GetBuffer<Game.Net.SubLane>(owner, true))
                {
                    Entity lane = item.m_SubLane;
                    if (!EntityManager.Exists(lane) || !visited.Add(lane) ||
                        !EntityManager.HasComponent<PrefabRef>(lane)) continue;
                    Entity prefabEntity = EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab;
                    string prefabName = m_Prefabs.GetPrefabName(prefabEntity);
                    string meshes = "<no lane geometry>";
                    if (m_Prefabs.TryGetPrefab<NetLaneGeometryPrefab>(prefabEntity,
                            out NetLaneGeometryPrefab prefab) && prefab != null)
                        meshes = string.Join(";", (prefab.m_Meshes ?? Array.Empty<NetLaneMeshInfo>())
                            .Where(info => info?.m_Mesh != null).Select(info => DescribeObjectMesh(info.m_Mesh)));
                    /* Mod.Log.InfoFormat("Road gravel live sublane: traceId={0}, road={1}, owner={2}, lane={3}, prefab='{4}', meshes=[{5}], hasMeshBatch={6}",
                        m_Sequence, road, owner, lane, prefabName, meshes,
                        EntityManager.HasBuffer<MeshBatch>(lane)); */
                    AuditEntityBatches(road, "sublane:" + prefabName, lane);
                }
            }
        }

        private void AuditConnectedNode(Entity road, string role, Entity node, HashSet<Entity> auditedNodes,
            HashSet<Entity> auditedBuffers)
        {
            if (!EntityManager.Exists(node) || !auditedNodes.Add(node)) return;
            /* Mod.Log.InfoFormat("Road node full inventory: traceId={0}, selectedRoad={1}, role={2}, node={3}",
                m_Sequence, road, role, node); */
            AuditEntityBatches(road, "node", node);
            AuditNodeLanes(road, role, node);
            if (!EntityManager.HasBuffer<ConnectedEdge>(node)) return;
            var edges = EntityManager.GetBuffer<ConnectedEdge>(node, true);
            foreach (ConnectedEdge connected in edges)
            {
                Entity edgeEntity = connected.m_Edge;
                if (!EntityManager.Exists(edgeEntity)) continue;
                string prefabName = "<unresolved>";
                if (EntityManager.HasComponent<PrefabRef>(edgeEntity) &&
                    m_Prefabs.TryGetPrefab<NetGeometryPrefab>(EntityManager.GetComponentData<PrefabRef>(edgeEntity).m_Prefab,
                        out NetGeometryPrefab prefab) && prefab != null) prefabName = prefab.name;
                /* Mod.Log.InfoFormat("Road node connected edge: traceId={0}, selectedRoad={1}, node={2}, edge={3}, prefab='{4}'",
                    m_Sequence, road, node, edgeEntity, prefabName); */
                AuditEntityBatches(road, "connected-edge", edgeEntity);
                AuditNodeLanes(road, "connected-edge", edgeEntity);
                if (!EntityManager.HasComponent<Composition>(edgeEntity)) continue;
                Composition composition = EntityManager.GetComponentData<Composition>(edgeEntity);
                AuditCompositionEntity(edgeEntity, "connected-edge", composition.m_Edge, auditedBuffers);
                if (EntityManager.HasComponent<Edge>(edgeEntity))
                {
                    Edge edge = EntityManager.GetComponentData<Edge>(edgeEntity);
                    if (edge.m_Start == node) AuditCompositionEntity(edgeEntity, "connected-start-node", composition.m_StartNode, auditedBuffers);
                    if (edge.m_End == node) AuditCompositionEntity(edgeEntity, "connected-end-node", composition.m_EndNode, auditedBuffers);
                }
            }
        }

        private void AuditEntityBatches(Entity road, string role, Entity entity)
        {
            if (!EntityManager.Exists(entity) || !EntityManager.HasBuffer<MeshBatch>(entity)) return;
            var groups = m_Batches.GetNativeBatchGroups(true, out var dependency);
            dependency.Complete();
            var managed = m_Batches.GetManagedBatches();
            var seen = new HashSet<int>();
            int logged = 0;
            foreach (MeshBatch entry in EntityManager.GetBuffer<MeshBatch>(entity, true))
            {
                if (logged >= 16) break;
                int group = entry.m_GroupIndex;
                if (!seen.Add(group) || group < 0 || group >= groups.GetGroupCount() || !groups.IsValidGroup(group)) continue;
                for (int index = 0; index < groups.GetBatchCount(group); index++)
                {
                    if (logged >= 16) break;
                    int batchIndex = groups.GetManagedBatchIndex(group, index);
                    if (batchIndex < 0 || !(managed.GetBatch(batchIndex) is CustomBatch batch)) continue;
                    /* Mod.Log.InfoFormat("Road gravel render batch: traceId={0}, road={1}, role={2}, entity={3}, group={4}, batch={5}, surface='{6}', material='{7}', loaded='{8}', mesh='{9}', sourceMesh={10}, surfaceMaps=[{11}], loadedMaps=[{12}]",
                        m_Sequence, road, role, entity, group, batchIndex, batch.sourceSurface?.name ?? "<null>",
                        batch.material?.name ?? "<null>", batch.loadedMaterial?.name ?? "<null>",
                        batch.mesh?.name ?? "<null>", batch.sourceMeshEntity,
                        batch.sourceSurface == null ? "<none>" : DescribePieceSurface(batch.sourceSurface),
                        DescribeMaterialTextures(batch.loadedMaterial)); */
                    logged++;
                }
            }
        }

        private void AuditNodeLanes(Entity road, string role, Entity node)
        {
            if (!EntityManager.Exists(node) || !EntityManager.HasBuffer<Game.Net.SubLane>(node)) return;
            var lanes = EntityManager.GetBuffer<Game.Net.SubLane>(node, true);
            for (int index = 0; index < lanes.Length; index++)
            {
                Entity laneEntity = lanes[index].m_SubLane;
                if (!EntityManager.Exists(laneEntity) || !EntityManager.HasComponent<PrefabRef>(laneEntity)) continue;
                Entity prefabEntity = EntityManager.GetComponentData<PrefabRef>(laneEntity).m_Prefab;
                if (!m_Prefabs.TryGetPrefab<NetLaneGeometryPrefab>(prefabEntity, out NetLaneGeometryPrefab prefab) || prefab == null) continue;
                string meshes = string.Join(";", (prefab.m_Meshes ?? Array.Empty<NetLaneMeshInfo>())
                    .Where(info => info?.m_Mesh != null).Select(info => DescribeObjectMesh(info.m_Mesh)));
                if (string.IsNullOrEmpty(meshes)) continue;
                /* Mod.Log.InfoFormat("Road node rendered lane inventory: traceId={0}, road={1}, role={2}, node={3}, lane={4}, prefab='{5}', meshes=[{6}]",
                    m_Sequence, road, role, node, laneEntity, prefab.name, meshes); */
                AuditEntityBatches(road, "node-lane", laneEntity);
            }
        }

        private void AuditCompositionEntity(Entity road, string role, Entity compositionEntity,
            HashSet<Entity> auditedBuffers)
        {
            if (compositionEntity == Entity.Null || !EntityManager.Exists(compositionEntity))
            {
                /* Mod.Log.InfoFormat("Road composition audit part: traceId={0}, road={1}, role={2}, entity={3}, missing=true",
                    m_Sequence, road, role, compositionEntity); */
                return;
            }

            AuditEntityBatches(road, role, compositionEntity);

            /* Mod.Log.InfoFormat("Road gravel composition part: traceId={0}, road={1}, role={2}, entity={3}, hasData={4}, hasPieces={5}, hasMeshRef={6}, hasObjects={7}, hasAreas={8}, hasCrosswalks={9}",
                m_Sequence, road, role, compositionEntity,
                EntityManager.HasComponent<NetCompositionData>(compositionEntity),
                EntityManager.HasBuffer<NetCompositionPiece>(compositionEntity),
                EntityManager.HasComponent<NetCompositionMeshRef>(compositionEntity),
                EntityManager.HasBuffer<NetCompositionObject>(compositionEntity),
                EntityManager.HasBuffer<NetCompositionArea>(compositionEntity),
                EntityManager.HasBuffer<NetCompositionCrosswalk>(compositionEntity)); */

            if (EntityManager.HasBuffer<NetCompositionLane>(compositionEntity))
            {
                foreach (NetCompositionLane lane in EntityManager.GetBuffer<NetCompositionLane>(compositionEntity, true))
                {
                    string parent = m_Prefabs.TryGetPrefab<NetLanePrefab>(lane.m_Lane, out NetLanePrefab parentPrefab) && parentPrefab != null
                        ? parentPrefab.name : "<unknown>";
                    string parentMeshes = parentPrefab is NetLaneGeometryPrefab parentGeometry
                        ? string.Join(";", (parentGeometry.m_Meshes ?? Array.Empty<NetLaneMeshInfo>())
                            .Where(info => info?.m_Mesh != null).Select(info => DescribeObjectMesh(info.m_Mesh)))
                        : "<no direct geometry>";
                    /* Mod.Log.InfoFormat("Road gravel composition lane: traceId={0}, road={1}, role={2}, composition={3}, laneEntity={4}, lane='{5}', laneType='{6}', meshes=[{7}]",
                        m_Sequence, road, role, compositionEntity, lane.m_Lane, parent,
                        parentPrefab?.GetType().Name ?? "<unknown>", parentMeshes); */
                    if (!EntityManager.Exists(lane.m_Lane) || !EntityManager.HasBuffer<AuxiliaryNetLane>(lane.m_Lane)) continue;
                    foreach (AuxiliaryNetLane auxiliary in EntityManager.GetBuffer<AuxiliaryNetLane>(lane.m_Lane, true))
                    {
                        if (!m_Prefabs.TryGetPrefab<NetLaneGeometryPrefab>(auxiliary.m_Prefab, out NetLaneGeometryPrefab child) || child == null) continue;
                        string meshes = string.Join(";", (child.m_Meshes ?? Array.Empty<NetLaneMeshInfo>())
                            .Where(info => info?.m_Mesh != null).Select(info => DescribeObjectMesh(info.m_Mesh)));
                        /* Mod.Log.InfoFormat("Road gravel composition lane: traceId={0}, road={1}, role={2}, composition={3}, parent='{4}', parentType='{5}', parentEntity={6}, auxiliary='{7}', auxiliaryEntity={8}, meshes=[{9}]",
                            m_Sequence, road, role, compositionEntity, parent, parentPrefab?.GetType().Name ?? "<unknown>", lane.m_Lane, child.name, auxiliary.m_Prefab, meshes); */
                    }
                }
            }

            if (EntityManager.HasBuffer<NetCompositionPiece>(compositionEntity))
                AuditCompositionPieceBuffer(road, role + ":source", compositionEntity, auditedBuffers);

            if (!EntityManager.HasComponent<NetCompositionMeshRef>(compositionEntity)) return;
            Entity mesh = EntityManager.GetComponentData<NetCompositionMeshRef>(compositionEntity).m_Mesh;
            /* Mod.Log.InfoFormat("Road gravel composition mesh: traceId={0}, road={1}, role={2}, entity={3}, hasPieces={4}",
                m_Sequence, road, role, mesh, mesh != Entity.Null && EntityManager.Exists(mesh) &&
                    EntityManager.HasBuffer<NetCompositionPiece>(mesh)); */
            if (mesh != Entity.Null && EntityManager.Exists(mesh) && EntityManager.HasBuffer<NetCompositionPiece>(mesh))
                AuditCompositionPieceBuffer(road, role + ":mesh", mesh, auditedBuffers);
        }

        private void AuditCompositionPieceBuffer(Entity road, string role, Entity owner,
            HashSet<Entity> auditedBuffers)
        {
            if (!auditedBuffers.Add(owner))
            {
                /* Mod.Log.InfoFormat("Road composition audit pieces reused: traceId={0}, road={1}, role={2}, owner={3}",
                    m_Sequence, road, role, owner); */
                return;
            }

            DynamicBuffer<NetCompositionPiece> pieces = EntityManager.GetBuffer<NetCompositionPiece>(owner, true);
            for (int index = 0; index < pieces.Length; index++)
            {
                NetCompositionPiece piece = pieces[index];
                string name = "<unresolved piece>";
                string surfaces = "<none>";
                if (m_Prefabs.TryGetPrefab<NetPiecePrefab>(piece.m_Piece, out NetPiecePrefab prefab) && prefab != null)
                {
                    name = prefab.name;
                    surfaces = DescribePieceSurfaces(prefab);
                }
                string geometry = m_Prefabs.TryGetPrefab<NetPiecePrefab>(piece.m_Piece,
                    out NetPiecePrefab geometryPrefab) && geometryPrefab?.geometryAsset != null
                    ? geometryPrefab.geometryAsset.name : "<none>";
                if (EntityManager.HasComponent<NetCrosswalkData>(piece.m_Piece))
                {
                    NetCrosswalkData crosswalkData = EntityManager.GetComponentData<NetCrosswalkData>(piece.m_Piece);
                    string laneName = m_Prefabs.TryGetPrefab<NetLanePrefab>(crosswalkData.m_Lane,
                        out NetLanePrefab lane) && lane != null ? lane.name : "<unresolved>";
                    /* Mod.Log.InfoFormat("Road composition audit crosswalk source piece: traceId={0}, road={1}, role={2}, index={3}, piece='{4}', lane='{5}'",
                        m_Sequence, road, role, index, name, laneName); */
                }
                /* Mod.Log.InfoFormat("Road gravel composition piece: traceId={0}, road={1}, role={2}, owner={3}, index={4}, piece={5}, name='{6}', geometry='{7}', section={8}, offset={9}, size={10}, sectionFlags={11}, pieceFlags={12}, surfaces=[{13}]",
                    m_Sequence, road, role, owner, index, piece.m_Piece, name, geometry,
                    piece.m_SectionIndex, piece.m_Offset, piece.m_Size, piece.m_SectionFlags, piece.m_PieceFlags, surfaces); */
            }
        }

        private void AuditCompositionObjects(Entity road, string role, Entity owner)
        {
            DynamicBuffer<NetCompositionObject> objects = EntityManager.GetBuffer<NetCompositionObject>(owner, true);
            for (int index = 0; index < objects.Length; index++)
            {
                NetCompositionObject item = objects[index];
                string prefabDescription = "<unresolved object prefab>";
                if (m_Prefabs.TryGetPrefab<ObjectPrefab>(item.m_Prefab, out ObjectPrefab prefab) && prefab != null)
                {
                    prefabDescription = prefab.name;
                    if (prefab is ObjectGeometryPrefab geometry && geometry.m_Meshes != null)
                    {
                        string[] meshes = geometry.m_Meshes.Where(mesh => mesh?.m_Mesh != null)
                            .Select(mesh => DescribeObjectMesh(mesh.m_Mesh)).ToArray();
                        prefabDescription += "{meshes=" + string.Join(";", meshes) + "}";
                    }
                }
                /* Mod.Log.InfoFormat("Road composition audit object: traceId={0}, road={1}, role={2}, owner={3}, index={4}, prefab={5}, position={6}, offset={7}, rotation={8}, flags={9}, spacing={10}, avoidSpacing={11}, minLength={12}",
                    m_Sequence, road, role, owner, index, prefabDescription, item.m_Position,
                    item.m_Offset, item.m_Rotation, item.m_Flags, item.m_Spacing, item.m_AvoidSpacing,
                    item.m_MinLength); */
            }
        }

        private void AuditCompositionAreas(Entity road, string role, Entity owner)
        {
            DynamicBuffer<NetCompositionArea> areas = EntityManager.GetBuffer<NetCompositionArea>(owner, true);
            for (int index = 0; index < areas.Length; index++)
            {
                NetCompositionArea area = areas[index];
                /* Mod.Log.InfoFormat("Road composition audit area: traceId={0}, road={1}, role={2}, owner={3}, index={4}, flags={5}, position={6}, width={7}, snapPosition={8}, snapWidth={9}",
                    m_Sequence, road, role, owner, index, area.m_Flags, area.m_Position,
                    area.m_Width, area.m_SnapPosition, area.m_SnapWidth); */
            }
        }

        private void AuditCompositionCrosswalks(Entity road, string role, Entity owner)
        {
            DynamicBuffer<NetCompositionCrosswalk> crosswalks = EntityManager.GetBuffer<NetCompositionCrosswalk>(owner, true);
            for (int index = 0; index < crosswalks.Length; index++)
            {
                NetCompositionCrosswalk crosswalk = crosswalks[index];
                string laneDescription = "<unresolved lane prefab>";
                if (m_Prefabs.TryGetPrefab<NetLanePrefab>(crosswalk.m_Lane, out NetLanePrefab lane) && lane != null)
                {
                    laneDescription = lane.name;
                    if (lane is NetLaneGeometryPrefab geometry && geometry.m_Meshes != null)
                    {
                        string[] meshes = geometry.m_Meshes.Where(mesh => mesh?.m_Mesh != null)
                            .Select(mesh => DescribeObjectMesh(mesh.m_Mesh)).ToArray();
                        laneDescription += "{meshes=" + string.Join(";", meshes) + "}";
                    }
                }
                /* Mod.Log.InfoFormat("Road composition audit crosswalk: traceId={0}, road={1}, role={2}, owner={3}, index={4}, lane={5}, lanePrefab={6}, start={7}, end={8}, flags={9}",
                    m_Sequence, road, role, owner, index, crosswalk.m_Lane, laneDescription,
                    crosswalk.m_Start, crosswalk.m_End, crosswalk.m_Flags); */
                AuditGeneratedCrosswalkLane(road, role, index, crosswalk.m_Lane);
            }
        }

        private void AuditGeneratedCrosswalkLane(Entity road, string role, int index, Entity lanePrefab)
        {
            using NativeArray<Entity> lanes = m_LiveCrosswalkLaneQuery.ToEntityArray(Allocator.Temp);
            int matches = 0;
            var groupIndexes = new HashSet<int>();
            foreach (Entity lane in lanes)
            {
                PrefabRef prefabRef = EntityManager.GetComponentData<PrefabRef>(lane);
                if (prefabRef.m_Prefab != lanePrefab || !EntityManager.HasBuffer<MeshBatch>(lane)) continue;
                matches++;
                DynamicBuffer<MeshBatch> batches = EntityManager.GetBuffer<MeshBatch>(lane, true);
                for (int batchIndex = 0; batchIndex < batches.Length; batchIndex++)
                {
                    MeshBatch meshBatch = batches[batchIndex];
                    groupIndexes.Add(meshBatch.m_GroupIndex);
                }
            }
            var nativeGroups = m_Batches.GetNativeBatchGroups(true, out var groupsDependency);
            var managed = m_Batches.GetManagedBatches();
            groupsDependency.Complete();
            foreach (int group in groupIndexes)
            {
                if (group < 0 || group >= nativeGroups.GetGroupCount() || !nativeGroups.IsValidGroup(group)) continue;
                for (int batchIndex = 0; batchIndex < nativeGroups.GetBatchCount(group); batchIndex++)
                {
                    int managedIndex = nativeGroups.GetManagedBatchIndex(group, batchIndex);
                    if (managedIndex < 0 || !(managed.GetBatch(managedIndex) is CustomBatch batch)) continue;
                    string uvDescription = DescribeUv(batch.mesh);
                    /* Mod.Log.InfoFormat("Road live crosswalk lane batch: traceId={0}, road={1}, role={2}, crosswalkIndex={3}, lanePrefab={4}, group={5}, batch={6}, surface={7}, material={8}, loadedMaterial={9}, mesh={10}, sourceMesh={11}, uv={12}",
                        m_Sequence, road, role, index, lanePrefab, group, managedIndex,
                        batch.sourceSurface?.name ?? "<null>", batch.material?.name ?? "<null>",
                        batch.loadedMaterial?.name ?? "<null>", batch.mesh?.name ?? "<null>",
                        batch.sourceMeshEntity, uvDescription); */
                }
            }
            /* Mod.Log.InfoFormat("Road live crosswalk lane lookup: traceId={0}, road={1}, role={2}, crosswalkIndex={3}, lanePrefab={4}, matchingRenderedLanes={5}",
                m_Sequence, road, role, index, lanePrefab, matches); */
        }

        private static string DescribeUv(Mesh mesh)
        {
            if (mesh == null) return "<no mesh>";
            var uv = new List<Vector2>();
            mesh.GetUVs(0, uv);
            if (uv.Count == 0) return "<no UV0>";
            float min = float.PositiveInfinity;
            float max = float.NegativeInfinity;
            var samples = new SortedSet<string>(StringComparer.Ordinal);
            int medianEndVertices = 0;
            foreach (Vector2 value in uv)
            {
                min = Mathf.Min(min, value.x);
                max = Mathf.Max(max, value.x);
                samples.Add(value.x.ToString("F5", System.Globalization.CultureInfo.InvariantCulture));
                if (value.x >= 299f / 512f && value.x < 342f / 512f) medianEndVertices++;
            }
            int medianEndOverlappingTriangles = 0;
            int medianEndContainedTriangles = 0;
            int[] triangles = mesh.triangles;
            for (int i = 0; i + 2 < triangles.Length; i += 3)
            {
                float a = uv[triangles[i]].x;
                float b = uv[triangles[i + 1]].x;
                float c = uv[triangles[i + 2]].x;
                float triangleMin = Mathf.Min(a, b, c);
                float triangleMax = Mathf.Max(a, b, c);
                if (triangleMax >= 299f / 512f && triangleMin < 342f / 512f)
                    medianEndOverlappingTriangles++;
                if (triangleMin >= 299f / 512f && triangleMax < 342f / 512f)
                    medianEndContainedTriangles++;
            }
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "vertices={0},u={1:F5}..{2:F5},uniqueU=[{3}],medianEndVertices={4},medianEndTriangles(overlap/inside)={5}/{6}",
                uv.Count, min, max, string.Join(",", samples), medianEndVertices,
                medianEndOverlappingTriangles, medianEndContainedTriangles);
        }

        private string DescribeObjectMesh(RenderPrefabBase mesh)
        {
            if (mesh is RenderPrefab renderPrefab)
                return mesh.name + "[" + DescribePieceSurfaces(renderPrefab) + "]";
            return mesh.name;
        }

        private static string DescribePieceSurfaces(RenderPrefab prefab)
        {
            if (prefab.surfaceAssets == null) return "<none>";
            var descriptions = new List<string>();
            foreach (SurfaceAsset surface in prefab.surfaceAssets)
            {
                if (surface == null)
                {
                    descriptions.Add("<null>");
                    continue;
                }

                bool loaded = false;
                try
                {
                    surface.LoadProperties(useVT: false);
                    loaded = true;
                    // Default TiledTransition texture export disabled; inspect
                    // the generated replacement atlas instead.
                    string maps = surface.textures == null
                        ? "<no maps>"
                        : string.Join(",", surface.textures.OrderBy(item => item.Key, StringComparer.Ordinal)
                            .Select(item => item.Key + "=" + (item.Value == null ? "<null>" : item.Value.name)));
                    Material material = surface.GetTemplateMaterial();
                    descriptions.Add(surface.name + "{material=" + (material?.name ?? "<null>") +
                        ",shader=" + (material?.shader?.name ?? "<null>") + "," + maps + "}");
                }
                catch (Exception exception)
                {
                    descriptions.Add(surface.name + "{error=" + exception.GetType().Name + "}");
                }
                finally
                {
                    if (loaded) surface.Unload();
                }
            }
            return string.Join(";", descriptions);
        }

        private static string DescribePieceSurface(SurfaceAsset surface)
        {
            try
            {
                surface.LoadProperties(useVT: false);
                Material material = surface.GetTemplateMaterial();
                string maps = surface.textures == null ? "<no maps>" : string.Join(",", surface.textures
                    .OrderBy(item => item.Key, StringComparer.Ordinal)
                    .Select(item => item.Key + "=" + (item.Value?.name ?? "<null>")));
                return "material=" + (material?.name ?? "<null>") + ",shader=" +
                    (material?.shader?.name ?? "<null>") + "," + maps;
            }
            catch (Exception exception) { return "<error:" + exception.GetType().Name + ">"; }
            finally { surface.UnloadProperties(); }
        }

        private static string DescribeMaterialTextures(Material material)
        {
            if (material == null) return "<unloaded>";
            string[] properties =
            {
                "_BaseColorMap", "_NormalMap", "_MaskMap", "_WorldspaceAlbedo",
                "_WorldspaceNormalMap", "_WorldspaceMaskMap"
            };
            return string.Join(",", properties.Where(material.HasProperty).Select(property =>
            {
                Texture texture = material.GetTexture(property);
                return property + "=" + (texture == null ? "<null>" : texture.name);
            }));
        }
    }

    // Generation can hide originals one rendered frame before the ToolUpdate
    // commit. Preserve their existing visual batches before culling reads them.
    public sealed partial class RoadReplacementVisibilitySystem : GameSystemBase
    {
        private RoadReplacementTraceSystem m_Trace;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Trace = World.GetOrCreateSystemManaged<RoadReplacementTraceSystem>();
        }

        protected override void OnUpdate() => m_Trace.PreserveOriginalVisibility();
    }
}
