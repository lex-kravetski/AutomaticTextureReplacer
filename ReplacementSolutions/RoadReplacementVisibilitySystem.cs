using System.Collections.Generic;
using Game;
using Game.Common;
using Game.Tools;
using Unity.Entities;
using UnityEngine;

namespace AutomaticTextureReplacer
{
    // Keep the original road visible until the replacement network commits.
    public sealed partial class RoadReplacementVisibilitySystem : GameSystemBase
    {
        private readonly HashSet<Entity> m_Roads = new HashSet<Entity>();
        private int m_StartFrame;
        private int m_CommitFrame = -1;

        internal void Track(Entity road)
        {
            if (m_Roads.Count == 0 || m_CommitFrame >= 0)
            {
                m_Roads.Clear();
                m_CommitFrame = -1;
                m_StartFrame = UnityEngine.Time.frameCount;
            }

            if (road != Entity.Null)
                m_Roads.Add(road);
        }

        internal void Committed()
        {
            m_CommitFrame = UnityEngine.Time.frameCount;
        }

        protected override void OnUpdate()
        {
            if (m_Roads.Count == 0)
                return;

            if (m_CommitFrame < 0)
            {
                foreach (Entity road in m_Roads)
                {
                    if (!EntityManager.Exists(road) || EntityManager.HasComponent<Deleted>(road) ||
                        EntityManager.HasComponent<Temp>(road) || !EntityManager.HasComponent<Hidden>(road))
                    {
                        continue;
                    }

                    EntityManager.RemoveComponent<Hidden>(road);
                    if (!EntityManager.HasComponent<BatchesUpdated>(road))
                        EntityManager.AddComponent<BatchesUpdated>(road);
                }
            }

            if ((m_CommitFrame >= 0 && UnityEngine.Time.frameCount - m_CommitFrame >= 20) ||
                UnityEngine.Time.frameCount - m_StartFrame >= 180)
            {
                m_Roads.Clear();
            }
        }
    }
}
