using System;
using System.Collections.Generic;
using System.Linq;
using Game;
using Game.Common;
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
        private readonly Dictionary<Entity, Entity> m_Roads = new Dictionary<Entity, Entity>();
        private readonly List<Entity> m_Temporary = new List<Entity>();
        private BatchManagerSystem m_Batches;
        private BatchMeshSystem m_Meshes;
        private int m_StartFrame;
        private int m_CommitFrame = -1;
        private int m_LastFrame = -1;
        private int m_Sequence;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Batches = World.GetOrCreateSystemManaged<BatchManagerSystem>();
            m_Meshes = World.GetOrCreateSystemManaged<BatchMeshSystem>();
        }

        internal void Track(Entity road, Entity target)
        {
            if (m_Roads.Count == 0 || m_CommitFrame >= 0)
            {
                m_Roads.Clear();
                m_Temporary.Clear();
                m_CommitFrame = -1;
                m_StartFrame = UnityEngine.Time.frameCount;
                m_LastFrame = -1;
                m_Sequence++;
                Mod.Log.InfoFormat("Road render trace start: id={0}, frame={1}", m_Sequence, m_StartFrame);
            }
            m_Roads[road] = target;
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
            if (revealed > 0)
                Mod.Log.InfoFormat("Road render visibility preserved: id={0}, frame={1}, originalsRevealed={2}",
                    m_Sequence, UnityEngine.Time.frameCount, revealed);
        }

        protected override void OnUpdate()
        {
            if (m_Roads.Count == 0 || m_LastFrame == UnityEngine.Time.frameCount) return;
            m_LastFrame = UnityEngine.Time.frameCount;
            Capture("preculling");
            if ((m_CommitFrame >= 0 && UnityEngine.Time.frameCount - m_CommitFrame >= 20) ||
                UnityEngine.Time.frameCount - m_StartFrame >= 180)
            {
                Mod.Log.InfoFormat("Road render trace end: id={0}, frame={1}, committed={2}",
                    m_Sequence, UnityEngine.Time.frameCount, m_CommitFrame >= 0);
                m_Roads.Clear();
                m_Temporary.Clear();
            }
        }

        internal void Capture(string stage)
        {
            if (m_Roads.Count == 0) return;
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
            Mod.Log.InfoFormat("Road render trace: id={0}, frame={1}, stage={2}, sinceStart={3}, sinceCommit={4}, roads={5}, exists={6}, hidden={7}, targetPrefab={8}, batchesUpdated={9}, roadsWithMeshBatch={10}, temp={11}, tempHiddenFlag={12}, groups={13}/{14}, loading=[{15}], loadedMaterial={16}, otherMaterial={17}, missingMesh={18}, samples=[{19}], tempWithMeshBatch={20}",
                m_Sequence, UnityEngine.Time.frameCount, stage, UnityEngine.Time.frameCount - m_StartFrame, m_CommitFrame < 0 ? -1 : UnityEngine.Time.frameCount - m_CommitFrame,
                m_Roads.Count, exists, hidden, target, updated, withBatches, tempExists, tempHidden, validGroups, groups.Count,
                string.Join(",", counts.OrderBy(pair => pair.Key).Select(pair => pair.Key + "=" + pair.Value)), loadedMaterial, otherMaterial, missingMesh, string.Join("; ", samples), tempWithBatches);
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
