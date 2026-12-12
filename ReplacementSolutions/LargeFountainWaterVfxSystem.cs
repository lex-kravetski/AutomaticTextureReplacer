using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Game;
using Game.Common;
using Game.Objects;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.VFX;

namespace AutomaticTextureReplacer
{
    /// <summary>
    /// Attaches one custom VFX Graph instance to each built-in Large Fountain 01
    /// entity. The effect remains a runtime child of the prop, not a placeable prop.
    /// </summary>
    public sealed partial class LargeFountainWaterVfxSystem : GameSystemBase
    {
        private const string FountainName = "LargeFountain01";
        private const string BundleName = "fountainwaterjet";
        private const string GraphAssetName = "assets/effects/fountainwaterjet.vfx";
        private const float LodDistance = 300f;
        private const int FountainDiscoveryIntervalFrames = 120;
        private const float JetParticleSpawnRate = 2880f;
        private const float ParticleTelemetryIntervalSeconds = 10f;
        private const int SprayParticlesPerGpuDeathEvent = 12;

        private EntityQuery m_PrefabQuery;
        private EntityQuery m_ExistingObjectQuery;
        private PrefabSystem m_PrefabSystem;
        private RenderingSystem m_RenderingSystem;
        private SimulationSystem m_SimulationSystem;
        private Entity m_FountainEntity;
        private AssetBundle m_EffectBundle;
        private VisualEffectAsset m_EffectAsset;
        private bool m_MissingTargetLogged;
        private bool m_MissingBundleLogged;
        private bool m_EffectLoadAttempted;
        private bool m_LastInjectEnabled;
        private bool m_RuntimeStateLogged;
        private int m_RuntimeStateFrames;
        private int m_FountainDiscoveryCooldown;
        private bool m_InitialFountainScanLogged;
        private int m_SearchCooldown;
        private readonly Dictionary<Entity, VisualEffect> m_FountainEffects = new Dictionary<Entity, VisualEffect>();
        private readonly Dictionary<Entity, ParticleTelemetry> m_ParticleTelemetry = new Dictionary<Entity, ParticleTelemetry>();
        private readonly HashSet<Entity> m_FountainPrefabEntities = new HashSet<Entity>();
        private readonly List<Entity> m_EntitiesToRemove = new List<Entity>();

        private struct ParticleTelemetry
        {
            public float ElapsedSeconds;
            public float EstimatedJetBirths;
            public int PreviousAliveParticles;
            public bool HasAliveSample;
        }

        private static bool InjectEnabled => Mod.Settings?.FountainWaterVfxInject ?? true;
        private static float PositionX => Mod.Settings?.FountainWaterVfxPositionX ?? 0f;
        private static float PositionY => Mod.Settings?.FountainWaterVfxPositionY ?? 0.51f;
        private static float PositionZ => Mod.Settings?.FountainWaterVfxPositionZ ?? 0f;
        private static float RotationX => Mod.Settings?.FountainWaterVfxRotationX ?? 0f;
        private static float RotationY => Mod.Settings?.FountainWaterVfxRotationY ?? 0f;
        private static float RotationZ => Mod.Settings?.FountainWaterVfxRotationZ ?? 0f;
        private static float JetHeight => Mod.Settings?.FountainWaterVfxHeight ?? 1f;
        private static float JetSpread => Mod.Settings?.FountainWaterVfxSpread ?? 1f;
        private static float JetIntensity => Mod.Settings?.FountainWaterVfxIntensity ?? 1f;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_PrefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_RenderingSystem = World.GetOrCreateSystemManaged<RenderingSystem>();
            m_SimulationSystem = World.GetOrCreateSystemManaged<SimulationSystem>();

            m_PrefabQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<PrefabData>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() },
            });
            m_ExistingObjectQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<Game.Objects.Object>(),
                    ComponentType.ReadOnly<PrefabRef>(),
                    ComponentType.ReadOnly<Game.Objects.Transform>(),
                },
                None = new[] { ComponentType.ReadOnly<Deleted>() },
            });
        }

        protected override void OnUpdate()
        {
            if (!InjectEnabled)
            {
                DestroyAllFountainEffects();
                m_LastInjectEnabled = false;
                return;
            }

            if (!m_LastInjectEnabled)
            {
                m_LastInjectEnabled = true;
                m_FountainDiscoveryCooldown = 0;
                m_InitialFountainScanLogged = false;
            }

            if (!m_EffectLoadAttempted && !TryLoadEffectAsset())
                return;
            if (m_EffectAsset == null)
                return;

            if (m_FountainEntity == Entity.Null)
            {
                if (m_SearchCooldown > 0)
                {
                    m_SearchCooldown--;
                    return;
                }

                m_SearchCooldown = 60;
                if (!TryFindFountain())
                    return;
            }

            // This full-world object query is deliberately rate-limited. Running it
            // every frame allocates and walks every built object while only a new
            // fountain needs discovery.
            if (m_FountainDiscoveryCooldown <= 0)
            {
                int attached = DiscoverFountains(m_ExistingObjectQuery, out int matchingPrefabs);
                m_FountainDiscoveryCooldown = FountainDiscoveryIntervalFrames;
                if (!m_InitialFountainScanLogged || attached > 0)
                {
                    Mod.Log.InfoFormat(
                        "Fountain discovery scan: objects={0}, matching new fountains={1}, effects attached={2}",
                        m_ExistingObjectQuery.CalculateEntityCount(),
                        matchingPrefabs,
                        attached);
                    m_InitialFountainScanLogged = true;
                }
            }
            else
            {
                m_FountainDiscoveryCooldown--;
            }

            UpdateFountainEffects();
        }

        private bool TryLoadEffectAsset()
        {
            m_EffectLoadAttempted = true;
            string assemblyDirectory = Mod.GetAssemblyDirectory();
            string bundlePath = string.IsNullOrEmpty(assemblyDirectory)
                ? null
                : Path.Combine(assemblyDirectory, BundleName);

            if (!string.IsNullOrEmpty(bundlePath) && File.Exists(bundlePath))
            {
                m_EffectBundle = AssetBundle.LoadFromFile(bundlePath);
                m_EffectAsset = m_EffectBundle?.LoadAsset<VisualEffectAsset>(GraphAssetName);
            }

            if (m_EffectAsset != null)
            {
                Mod.Log.InfoFormat("Loaded custom fountain VFX Graph from '{0}'", bundlePath);
                return true;
            }

            if (!m_MissingBundleLogged)
            {
                m_MissingBundleLogged = true;
                Mod.Log.ErrorFormat(
                    "Custom fountain VFX Graph could not be loaded from '{0}' (bundle present={1})",
                    bundlePath ?? "<mod assembly path unavailable>",
                    !string.IsNullOrEmpty(bundlePath) && File.Exists(bundlePath));
            }

            return false;
        }

        private bool TryFindFountain()
        {
            Entity firstFountainEntity = Entity.Null;
            using (NativeArray<Entity> entities = m_PrefabQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity entity in entities)
                {
                    if (NormalizeName(m_PrefabSystem.GetPrefabName(entity)) != FountainName ||
                        !m_PrefabSystem.TryGetPrefab<StaticObjectPrefab>(entity, out StaticObjectPrefab fountain) ||
                        fountain == null)
                    {
                        continue;
                    }

                    Entity fountainEntity = m_PrefabSystem.GetEntity(fountain);
                    if (fountainEntity == Entity.Null)
                        continue;

                    m_FountainPrefabEntities.Add(fountainEntity);
                    if (firstFountainEntity == Entity.Null)
                        firstFountainEntity = fountainEntity;
                }
            }

            if (firstFountainEntity != Entity.Null)
            {
                m_FountainEntity = firstFountainEntity;
                Mod.Log.InfoFormat("Custom water jet is enabled for built-in prop '{0}'", FountainName);
                return true;
            }

            if (!m_MissingTargetLogged)
            {
                m_MissingTargetLogged = true;
                Mod.Log.WarnFormat("Custom fountain VFX is waiting for built-in prop '{0}'", FountainName);
            }

            return false;
        }

        private int DiscoverFountains(EntityQuery query, out int matchingPrefabs)
        {
            matchingPrefabs = 0;
            if (query.IsEmptyIgnoreFilter)
                return 0;

            int attached = 0;
            using (NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity entity in entities)
                {
                    if (m_FountainEffects.ContainsKey(entity) || !EntityManager.HasComponent<PrefabRef>(entity))
                    {
                        continue;
                    }

                    Entity prefabEntity = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                    if (!m_FountainPrefabEntities.Contains(prefabEntity))
                        continue;
                    matchingPrefabs++;

                    GameObject effectObject = new GameObject("Large Fountain Water Jet")
                    {
                        hideFlags = HideFlags.HideAndDontSave,
                    };
                    VisualEffect effect = effectObject.AddComponent<VisualEffect>();
                    effect.visualEffectAsset = m_EffectAsset;
                    effect.Reinit();
                    effect.Play();
                    effect.playRate = 0f;
                    m_FountainEffects.Add(entity, effect);
                    m_ParticleTelemetry[entity] = default;
                    attached++;
                }
            }

            return attached;
        }

        private void UpdateFountainEffects()
        {
            Camera mainCamera = Camera.main;
            Vector3 cameraPosition = mainCamera == null ? Vector3.zero : mainCamera.transform.position;
            bool canCullByDistance = mainCamera != null;
            float deltaTime = World.Time.DeltaTime;
            bool simulationPaused = m_SimulationSystem.selectedSpeed <= 0f;
            float gamePlayRate = simulationPaused
                ? 0f
                : m_RenderingSystem.frameDelta / math.max(1e-6f, deltaTime * 60f);
            quaternion localRotation = quaternion.EulerXYZ(
                math.radians(new float3(RotationX, RotationY, RotationZ)));

            m_EntitiesToRemove.Clear();
            foreach (KeyValuePair<Entity, VisualEffect> item in m_FountainEffects)
            {
                Entity entity = item.Key;
                VisualEffect effect = item.Value;
                if (!EntityManager.Exists(entity) || EntityManager.HasComponent<Deleted>(entity) || effect == null)
                {
                    if (effect != null)
                        UnityEngine.Object.Destroy(effect.gameObject);
                    m_EntitiesToRemove.Add(entity);
                    m_ParticleTelemetry.Remove(entity);
                    continue;
                }

                Game.Objects.Transform fountainTransform = EntityManager.GetComponentData<Game.Objects.Transform>(entity);
                float3 localPosition = new float3(PositionX, PositionY, PositionZ);
                float3 worldPosition = fountainTransform.m_Position + math.rotate(fountainTransform.m_Rotation, localPosition);
                quaternion worldRotation = math.mul(fountainTransform.m_Rotation, localRotation);

                UnityEngine.Transform effectTransform = effect.transform;
                effectTransform.SetPositionAndRotation(worldPosition, worldRotation);
                effectTransform.localScale = new Vector3(JetSpread, JetHeight, JetSpread);

                bool withinLod = !canCullByDistance ||
                    Vector3.Distance(cameraPosition, worldPosition) <= LodDistance;
                if (effect.gameObject.activeSelf != withinLod)
                    effect.gameObject.SetActive(withinLod);

                if (withinLod)
                {
                    effect.playRate = gamePlayRate * JetIntensity;

                    ParticleTelemetry telemetry = m_ParticleTelemetry.TryGetValue(entity, out ParticleTelemetry current)
                        ? current
                        : default;
                    float frameSeconds = Mathf.Max(0f, UnityEngine.Time.unscaledDeltaTime);
                    telemetry.ElapsedSeconds += frameSeconds;
                    telemetry.EstimatedJetBirths += JetParticleSpawnRate * Mathf.Max(0f, effect.playRate) * frameSeconds;

                    if (telemetry.ElapsedSeconds >= ParticleTelemetryIntervalSeconds)
                    {
                        // aliveParticleCount is sampled only once per telemetry window. It is
                        // the VFX Graph-wide total (jet, ripples, and spray), not a per-system count.
                        int aliveParticles = effect.aliveParticleCount;
                        int aliveDelta = telemetry.HasAliveSample
                            ? aliveParticles - telemetry.PreviousAliveParticles
                            : aliveParticles;
                        float expectedSpraysIfEveryJetParticleDies = telemetry.EstimatedJetBirths * SprayParticlesPerGpuDeathEvent;

                        Mod.Log.InfoFormat(
                            "Fountain particle telemetry (10s window): entity={0}, jetBirthsEstimate={1}, aliveAllSystems={2}, aliveDelta={3}, expectedSpraysIfAllEstimatedBirthsDie={4}, actualGpuDeathsAndSprays=not exposed by VisualEffect API",
                            entity,
                            Mathf.RoundToInt(telemetry.EstimatedJetBirths),
                            aliveParticles,
                            aliveDelta,
                            Mathf.RoundToInt(expectedSpraysIfEveryJetParticleDies));

                        telemetry.PreviousAliveParticles = aliveParticles;
                        telemetry.HasAliveSample = true;
                        telemetry.ElapsedSeconds = 0f;
                        telemetry.EstimatedJetBirths = 0f;
                    }

                    m_ParticleTelemetry[entity] = telemetry;
                }

                if (!m_RuntimeStateLogged && withinLod && ++m_RuntimeStateFrames >= 120)
                {
                    m_RuntimeStateLogged = true;
                    Mod.Log.InfoFormat(
                        "Fountain VFX runtime: active={0}, culled={1}, aliveParticles={2}, playRate={3:F3}, distance={4:F1}, position={5}",
                        effect.isActiveAndEnabled,
                        effect.culled,
                        effect.aliveParticleCount,
                        effect.playRate,
                        Vector3.Distance(cameraPosition, worldPosition),
                        worldPosition);
                }
            }

            foreach (Entity entity in m_EntitiesToRemove)
                m_FountainEffects.Remove(entity);
        }

        private void DestroyAllFountainEffects()
        {
            foreach (VisualEffect effect in m_FountainEffects.Values)
            {
                if (effect != null)
                    UnityEngine.Object.Destroy(effect.gameObject);
            }

            m_FountainEffects.Clear();
            m_ParticleTelemetry.Clear();
        }

        protected override void OnDestroy()
        {
            DestroyAllFountainEffects();
            if (m_EffectBundle != null)
                m_EffectBundle.Unload(false);
            base.OnDestroy();
        }

        private static string NormalizeName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return string.Empty;
            return new string(name.Where(char.IsLetterOrDigit).ToArray());
        }
    }
}
