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
using UnityEngine.Rendering.HighDefinition;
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
        private const float TreeWindAccelerationScale = 0.18f;
        private const string WindAccelerationProperty = "FountainWindAcceleration";

        private EntityQuery m_PrefabQuery;
        private EntityQuery m_ExistingObjectQuery;
        private PrefabSystem m_PrefabSystem;
        private RenderingSystem m_RenderingSystem;
        private SimulationSystem m_SimulationSystem;
        private Entity m_FountainEntity;
        private AssetBundle m_EffectBundle;
        private VisualEffectAsset m_EffectAsset;
        private bool m_EffectLoadAttempted;
        private bool m_LastInjectEnabled;
        private int m_FountainDiscoveryCooldown;
        private int m_SearchCooldown;
        private readonly Dictionary<Entity, VisualEffect> m_FountainEffects = new Dictionary<Entity, VisualEffect>();
        private readonly HashSet<Entity> m_FountainPrefabEntities = new HashSet<Entity>();
        private readonly List<Entity> m_EntitiesToRemove = new List<Entity>();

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
                DiscoverFountains(m_ExistingObjectQuery);
                m_FountainDiscoveryCooldown = FountainDiscoveryIntervalFrames;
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
                return true;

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
                return true;
            }

            return false;
        }

        private void DiscoverFountains(EntityQuery query)
        {
            if (query.IsEmptyIgnoreFilter)
                return;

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
                }
            }
        }

        private void UpdateFountainEffects()
        {
            Camera mainCamera = Camera.main;
            Vector3 cameraPosition = mainCamera == null ? Vector3.zero : mainCamera.transform.position;
            bool canCullByDistance = mainCamera != null;
            WindVolumeComponent windVolume = null;
            if (mainCamera != null)
            {
                HDCamera hdCamera = HDCamera.GetOrCreate(mainCamera);
                windVolume = hdCamera?.volumeStack?.GetComponent<WindVolumeComponent>();
            }
            Vector3 worldWindAcceleration = GetTreeWindAcceleration(windVolume, UnityEngine.Time.time);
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
                    continue;
                }

                Game.Objects.Transform fountainTransform = EntityManager.GetComponentData<Game.Objects.Transform>(entity);
                float3 localPosition = new float3(PositionX, PositionY, PositionZ);
                float3 worldPosition = fountainTransform.m_Position + math.rotate(fountainTransform.m_Rotation, localPosition);
                quaternion worldRotation = math.mul(fountainTransform.m_Rotation, localRotation);

                UnityEngine.Transform effectTransform = effect.transform;
                effectTransform.SetPositionAndRotation(worldPosition, worldRotation);
                effectTransform.localScale = new Vector3(JetSpread, JetHeight, JetSpread);
                UpdateFountainWindInput(effect, worldRotation, worldWindAcceleration);

                bool withinLod = !canCullByDistance ||
                    Vector3.Distance(cameraPosition, worldPosition) <= LodDistance;
                if (effect.gameObject.activeSelf != withinLod)
                    effect.gameObject.SetActive(withinLod);

                if (withinLod)
                {
                    effect.playRate = gamePlayRate * JetIntensity;
                }
            }

            foreach (Entity entity in m_EntitiesToRemove)
                m_FountainEffects.Remove(entity);
        }

        private void UpdateFountainWindInput(VisualEffect effect, quaternion worldRotation,
            Vector3 worldWindAcceleration)
        {
            Vector3 graphScale = new Vector3(Mathf.Max(0.001f, JetSpread), Mathf.Max(0.001f, JetHeight), Mathf.Max(0.001f, JetSpread));
            Quaternion inverseWorldRotation = Quaternion.Inverse(ToUnityQuaternion(worldRotation));
            Vector3 localAcceleration = inverseWorldRotation * worldWindAcceleration;
            localAcceleration = new Vector3(localAcceleration.x / graphScale.x,
                localAcceleration.y / graphScale.y, localAcceleration.z / graphScale.z);
            effect.SetVector3(WindAccelerationProperty, localAcceleration);
        }

        private static Vector3 GetTreeWindAcceleration(WindVolumeComponent wind, float time)
        {
            if (wind == null)
                return Vector3.zero;

            float directionPeriod = Mathf.Max(0.01f, wind.windDirectionVariancePeriod.value);
            float directionRadians = Mathf.Deg2Rad * wind.windDirection.value +
                Mathf.Cos(2f * Mathf.PI * time / directionPeriod) * Mathf.Deg2Rad * wind.windDirectionVariance.value;
            Vector3 direction = Quaternion.Euler(0f, directionRadians * Mathf.Rad2Deg, 0f) * Vector3.forward;

            float globalScale = wind.windGlobalStrengthScale.value * wind.windGlobalStrengthScale2.value;
            float gust = wind.windTreeGustStrengthControl.value == null
                ? 1f
                : Mathf.Max(0f, wind.windTreeGustStrengthControl.value.Evaluate(time));
            float flutterPeriod = Mathf.Max(0.01f, wind.windTreeFlutterGustVariancePeriod.value);
            float flutter = Mathf.Sin(2f * Mathf.PI * time / flutterPeriod) * wind.windTreeFlutterGustStrength.value;
            float treeWindStrength = Mathf.Max(0f,
                wind.windTreeBaseStrength.value + wind.windTreeGustStrength.value * gust + flutter) * globalScale;
            return direction * (treeWindStrength * TreeWindAccelerationScale);
        }

        private static Quaternion ToUnityQuaternion(quaternion value)
        {
            return new Quaternion(value.value.x, value.value.y, value.value.z, value.value.w);
        }

        private void DestroyAllFountainEffects()
        {
            foreach (VisualEffect effect in m_FountainEffects.Values)
            {
                if (effect != null)
                    UnityEngine.Object.Destroy(effect.gameObject);
            }

            m_FountainEffects.Clear();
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
