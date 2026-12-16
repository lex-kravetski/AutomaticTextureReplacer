using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Colossal.IO.AssetDatabase;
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
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using UnityEngine.VFX;
using UnityEngine.VFX.SDF;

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
        private const string DropletRefractionAlphaMapAssetName = "assets/effects/waterdropletrefraction.png";
        private const string DropletRefractionFullMapAssetName = "assets/effects/waterdropletrefractionfull.png";
        private const float RefractionFullStrengthDistance = 20f;
        private const float RefractionFadeOutDistance = 120f;
        private const int FountainDiscoveryIntervalFrames = 120;
        private const float TreeWindAccelerationScale = 0.18f;
        private const string WindAccelerationProperty = "FountainWindAcceleration";
        private const float DensityReferenceRate = 3000f;
        private const float DensityReferenceSpeed = 17.15f;
        private const float DensityReferenceConeAngle = 2f;
        private const float DensityReferenceSize = 1f;
        private const float DensityReferenceSourceY = 0.65f;
        private const float DensityReferenceCutoffY = 0.8f;
        private const float DensityMaxParticleRate = 250000f;
        private const float DetailSizeStep = 1.5f;
        private const float DetailParticleRateStep = 2.3f;
        private const float DetailLodStartDistance = 300f;
        private const int DetailLodMinimumLevel = 5;
        private static readonly double s_ReferenceDensityMetric = CalculateDensityMetric(
            DensityReferenceSpeed, 0f, DensityReferenceConeAngle, DensityReferenceSize,
            DensityReferenceSourceY, DensityReferenceCutoffY, Vector3.up);
        public const string FountainJetProfileId = "large-fountain-01.center";
        private static readonly Dictionary<string, FountainJetConfiguration> s_Configurations =
            new Dictionary<string, FountainJetConfiguration>(StringComparer.Ordinal)
            {
                [FountainJetProfileId] = FountainJetConfiguration.CreateDefault(),
            };

        private EntityQuery m_PrefabQuery;
        private EntityQuery m_ExistingObjectQuery;
        private PrefabSystem m_PrefabSystem;
        private RenderingSystem m_RenderingSystem;
        private SimulationSystem m_SimulationSystem;
        private Entity m_FountainEntity;
        private AssetBundle m_EffectBundle;
        private VisualEffectAsset m_EffectAsset;
        private Texture2D m_DropletRefractionAlphaMap;
        private Texture2D m_DropletRefractionFullMap;
        private bool m_EffectLoadAttempted;
        private bool m_LastInjectEnabled;
        private int m_FountainDiscoveryCooldown;
        private int m_SearchCooldown;
        private readonly Dictionary<Entity, FountainJetInstance> m_FountainEffects = new Dictionary<Entity, FountainJetInstance>();
        private readonly HashSet<Entity> m_FountainPrefabEntities = new HashSet<Entity>();
        private readonly Dictionary<Entity, PreparedPropCollision> m_PropCollisions = new Dictionary<Entity, PreparedPropCollision>();
        private readonly List<Entity> m_EntitiesToRemove = new List<Entity>();

        private static bool InjectEnabled => Mod.Settings?.FountainWaterVfxInject ?? true;
        private sealed class FountainJetInstance
        {
            public VisualEffect Effect;
            public string ProfileId;
            public Texture2D RefractionMap;
            public Vector2 RefractionScale;
            public bool HasRefractionScale;
            public int? LastDetailLevel;
        }

        private sealed class PreparedPropCollision : IDisposable
        {
            public Mesh CombinedMesh;
            public MeshToSDFBaker Baker;
            public Bounds Bounds;

            public Texture DistanceField => Baker?.SdfTexture;
            public Matrix4x4 FieldTransform => Matrix4x4.TRS(Bounds.center, Quaternion.identity, Bounds.size);

            public void Dispose()
            {
                Baker?.Dispose();
                Baker = null;
                if (CombinedMesh != null)
                    UnityEngine.Object.Destroy(CombinedMesh);
                CombinedMesh = null;
            }
        }

        public static FountainJetConfiguration GetConfiguration(string profileId)
        {
            return s_Configurations.TryGetValue(profileId, out FountainJetConfiguration configuration)
                ? configuration.Copy()
                : FountainJetConfiguration.CreateDefault();
        }

        public static void SetConfiguration(string profileId, FountainJetConfiguration configuration)
        {
            if (string.IsNullOrEmpty(profileId) || configuration == null)
                return;
            FountainJetConfiguration copy = configuration.Copy();
            copy.Clamp();
            s_Configurations[profileId] = copy;
        }

        public void LogNearestFountainDistance()
        {
            Camera camera = Camera.main;
            if (camera == null || m_FountainEffects.Count == 0)
            {
                Mod.Log.Info("Fountain camera distance unavailable: no camera or fountain instance.");
                return;
            }

            float nearestDistance = float.MaxValue;
            foreach (Entity fountain in m_FountainEffects.Keys)
            {
                if (!EntityManager.Exists(fountain) || !EntityManager.HasComponent<Game.Objects.Transform>(fountain))
                    continue;
                Game.Objects.Transform transform = EntityManager.GetComponentData<Game.Objects.Transform>(fountain);
                float distance = Vector3.Distance(camera.transform.position, transform.m_Position);
                nearestDistance = Mathf.Min(nearestDistance, distance);
            }

            Mod.Log.Info(nearestDistance == float.MaxValue
                ? "Fountain camera distance unavailable: no live fountain instance."
                : "Camera distance to nearest fountain instance: " + nearestDistance.ToString("F2") + " m");
        }

        public void LogFountainJetConfiguration(FountainJetConfiguration configuration)
        {
            Mod.Log.Info("Fountain Water Jet configuration: " + JsonUtility.ToJson(configuration));
        }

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
                m_DropletRefractionAlphaMap = m_EffectBundle?.LoadAsset<Texture2D>(DropletRefractionAlphaMapAssetName);
                m_DropletRefractionFullMap = m_EffectBundle?.LoadAsset<Texture2D>(DropletRefractionFullMapAssetName);
            }

            if (m_EffectAsset != null && (m_DropletRefractionAlphaMap == null || m_DropletRefractionFullMap == null))
                Mod.Log.Warn("One or both droplet refraction maps are missing from the VFX bundle.");

            return m_EffectAsset != null;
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
                    if (!m_PropCollisions.ContainsKey(fountainEntity))
                    {
                        PreparedPropCollision collider = PreparePropCollision(fountain);
                        if (collider != null)
                            m_PropCollisions.Add(fountainEntity, collider);
                    }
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

                    if (m_PropCollisions.TryGetValue(prefabEntity, out PreparedPropCollision collision))
                        CreatePropWaterJet(entity, FountainJetProfileId, collision);
                }
            }
        }

        private PreparedPropCollision PreparePropCollision(StaticObjectPrefab propPrefab)
        {
            ObjectMeshInfo[] meshInfos = propPrefab?.m_Meshes;
            if (meshInfos == null || meshInfos.Length == 0)
            {
                Mod.Log.Warn("Could not prepare prop collision: prop has no mesh parts.");
                return null;
            }

            var acquiredGeometries = new List<GeometryAsset>();
            Mesh combined = null;
            PreparedPropCollision prepared = null;
            try
            {
                var vertices = new List<Vector3>();
                var triangles = new List<int>();
                Bounds localBounds = default;
                bool hasBounds = false;
                foreach (ObjectMeshInfo meshInfo in meshInfos)
                {
                    RenderPrefab renderPrefab = meshInfo?.m_Mesh as RenderPrefab;
                    GeometryAsset geometry = renderPrefab?.geometryAsset;
                    if (geometry == null)
                        continue;
                    acquiredGeometries.Add(geometry);
                    Mesh[] meshes = geometry.ObtainMeshes();
                    if (meshes == null)
                        continue;

                    Quaternion partRotation = ToUnityQuaternion(meshInfo.m_Rotation);
                    Matrix4x4 partTransform = Matrix4x4.TRS(meshInfo.m_Position, partRotation, Vector3.one);
                    foreach (Mesh mesh in meshes)
                    {
                        if (mesh == null || mesh.vertexCount == 0 || mesh.subMeshCount == 0)
                            continue;
                        Vector3[] sourceVertices = mesh.vertices;
                        int[] sourceTriangles = mesh.triangles;
                        if (sourceVertices.Length == 0 || sourceTriangles.Length < 3)
                            continue;

                        Bounds transformedBounds = TransformBounds(mesh.bounds, partTransform);
                        if (!hasBounds)
                        {
                            localBounds = transformedBounds;
                            hasBounds = true;
                        }
                        else
                        {
                            localBounds.Encapsulate(transformedBounds);
                        }
                        int vertexOffset = vertices.Count;
                        for (int i = 0; i < sourceVertices.Length; i++)
                            vertices.Add(partTransform.MultiplyPoint3x4(sourceVertices[i]));
                        for (int i = 0; i < sourceTriangles.Length; i++)
                            triangles.Add(vertexOffset + sourceTriangles[i]);
                    }
                }

                if (!hasBounds || vertices.Count == 0 || triangles.Count < 3)
                    throw new InvalidOperationException("Prop geometry contains no usable triangles.");

                combined = new Mesh
                {
                    name = propPrefab.name + " collision source",
                    indexFormat = UnityEngine.Rendering.IndexFormat.UInt32,
                };
                combined.SetVertices(vertices);
                combined.SetTriangles(triangles, 0, false);
                combined.RecalculateBounds();
                if (combined.GetVertexAttributeStream(UnityEngine.Rendering.VertexAttribute.Position) < 0 ||
                    combined.GetVertexAttributeFormat(UnityEngine.Rendering.VertexAttribute.Position) !=
                        UnityEngine.Rendering.VertexAttributeFormat.Float32 ||
                    combined.GetIndexCount(0) == 0)
                {
                    throw new InvalidOperationException("The assembled collision mesh has no GPU-readable position or index buffer.");
                }
                localBounds.Encapsulate(combined.bounds);
                Vector3 paddedSize = Vector3.Max(localBounds.size * 1.1f, Vector3.one * 0.1f);

                prepared = new PreparedPropCollision
                {
                    CombinedMesh = combined,
                    Bounds = new Bounds(localBounds.center, paddedSize),
                };
                combined = null;
                prepared.Baker = new MeshToSDFBaker(prepared.Bounds.size, prepared.Bounds.center,
                    96, prepared.CombinedMesh, signPassesCount: 2, sdfOffset: 0.01f);
                prepared.Bounds.size = prepared.Baker.GetActualBoxSize();
                prepared.Baker.BakeSDF();
                PreparedPropCollision result = prepared;
                prepared = null;
                return result;
            }
            catch (Exception exception)
            {
                Mod.Log.Error(exception, "Failed to prepare SDF collision field for prop '" + propPrefab.name + "'.");
                if (prepared != null)
                    prepared.Dispose();
                else if (combined != null)
                    UnityEngine.Object.Destroy(combined);
                return null;
            }
            finally
            {
                foreach (GeometryAsset geometry in acquiredGeometries)
                    geometry.ReleaseMeshes();
            }
        }

        private static Bounds TransformBounds(Bounds source, Matrix4x4 transform)
        {
            Vector3 first = transform.MultiplyPoint3x4(source.min);
            Bounds transformed = new Bounds(first, Vector3.zero);
            for (int mask = 1; mask < 8; mask++)
            {
                Vector3 corner = new Vector3(
                    (mask & 1) == 0 ? source.min.x : source.max.x,
                    (mask & 2) == 0 ? source.min.y : source.max.y,
                    (mask & 4) == 0 ? source.min.z : source.max.z);
                transformed.Encapsulate(transform.MultiplyPoint3x4(corner));
            }
            return transformed;
        }

        private void CreatePropWaterJet(Entity prop, string profileId, PreparedPropCollision collision)
        {
            GameObject effectObject = new GameObject("Prop Water Jet - " + profileId)
            {
                hideFlags = HideFlags.HideAndDontSave,
            };
            VisualEffect effect = effectObject.AddComponent<VisualEffect>();
            effect.visualEffectAsset = m_EffectAsset;
            effect.Reinit();
            bool hasDistanceField = effect.HasTexture("FountainPropDistanceField");
            bool hasFieldTransform = effect.HasMatrix4x4("FountainPropFieldTransform");
            bool hasRefractionMap = effect.HasTexture("FountainDropletRefractionMap");
            if (collision?.DistanceField == null || !hasDistanceField || !hasFieldTransform || !hasRefractionMap)
            {
                UnityEngine.Object.Destroy(effectObject);
                Mod.Log.Warn("Skipped prop water jet: SDF collision field or graph input is unavailable.");
                return;
            }
            effect.SetTexture("FountainPropDistanceField", collision.DistanceField);
            effect.SetMatrix4x4("FountainPropFieldTransform", collision.FieldTransform);
            FountainJetConfiguration configuration = GetConfiguration(profileId);
            Texture2D refractionMap = configuration.DropletRefractionAlphaMask
                ? m_DropletRefractionAlphaMap
                : m_DropletRefractionFullMap;
            if (refractionMap != null)
                effect.SetTexture("FountainDropletRefractionMap", refractionMap);
            var jet = new FountainJetInstance
            {
                Effect = effect,
                ProfileId = profileId,
                RefractionMap = refractionMap,
            };
            effect.Play();
            effect.playRate = 0f;
            m_FountainEffects.Add(prop, jet);
        }

        private static float ApplyJetConfiguration(VisualEffect effect, FountainJetConfiguration configuration,
            Game.Objects.Transform fountainTransform, int detailLevel,
            out float level20ParticleRate, out float lodRateMultiplier, out float dropletSizeParameter)
        {
            // Level 20 matches the dialog's original values; each lower level
            // scales maximum particle size by 1.5 and density adjusts spawn rate.
            int detailOffset = 20 - detailLevel;
            float detailSizeMultiplier = Mathf.Pow(DetailSizeStep, detailOffset);
            float particleSize = configuration.ParticleSize * detailSizeMultiplier;
            dropletSizeParameter = particleSize;
            SetFloat(effect, "FountainJetSpeed", configuration.InitialSpeed);
            SetFloat(effect, "FountainJetConeWidth", configuration.JetConeWidth * Mathf.Deg2Rad);
            SetFloat(effect, "FountainJetConeMinAngle", configuration.JetConeMinAngle * Mathf.Deg2Rad);
            SetFloat(effect, "FountainDropletSize", particleSize);
            // VFX Graph angle attributes are degrees, so angularVelocityZ is degrees per second.
            SetFloat(effect, "FountainDropletMaxAngularSpeed", configuration.MaxAngularSpeed);
            SetVector3(effect, "FountainJetSourcePosition", new Vector3(
                configuration.PositionX, configuration.PositionY, configuration.PositionZ));
            SetFloat(effect, "FountainSafetyPlaneLocalY", 0.1f);
            quaternion coneRotation = quaternion.EulerXYZ(math.radians(new float3(
                configuration.RotationX, configuration.RotationY, configuration.RotationZ)));
            Quaternion coneRotationUnity = ToUnityQuaternion(coneRotation);
            SetVector3(effect, "FountainJetBasisX", coneRotationUnity * Vector3.right);
            SetVector3(effect, "FountainJetBasisY", coneRotationUnity * Vector3.up);
            SetVector3(effect, "FountainJetBasisZ", coneRotationUnity * Vector3.forward);
            Vector3 worldJetDirection = ToUnityQuaternion(fountainTransform.m_Rotation) *
                (coneRotationUnity * Vector3.up);
            level20ParticleRate = CalculateParticleRate(configuration, worldJetDirection,
                configuration.ParticleSize);
            lodRateMultiplier = (float)Math.Pow(DetailParticleRateStep, -detailOffset);
            float particleRate = level20ParticleRate * lodRateMultiplier;
            SetFloat(effect, "FountainParticleRate", particleRate);
            UnityEngine.Transform effectTransform = effect.transform;
            SetFloat(effect, "FountainDropletOpacity", configuration.DropletOpacity);
            SetFloat(effect, "FountainFoamOpacity", configuration.FoamOpacity);
            SetFloat(effect, "FountainSplashOpacity", configuration.SplashOpacity);
            SetFloat(effect, "FountainSplashMomentumRetention", configuration.MomentumRetentionCoefficient);
            SetFloat(effect, "FountainSplashConeWidth", configuration.SplashConeWidth * Mathf.Deg2Rad);
            SetFloat(effect, "FountainSplashSizeMultiplier", configuration.SplashSizeMultiplier);
            SetFloat(effect, "FountainSplashFoamSizeMultiplier", configuration.SplashSizeMultiplier);
            if (effect.HasUInt("FountainDropletCount"))
            {
                double countScale = Math.Pow(DetailParticleRateStep, -detailOffset);
                double scaledCount = Math.Round(configuration.DropletCount * countScale,
                    MidpointRounding.AwayFromZero);
                uint dropletCount = (uint)Math.Max(0d, Math.Min(uint.MaxValue, scaledCount));
                effect.SetUInt("FountainDropletCount", dropletCount);
            }
            return particleRate;
        }

        private static float CalculateParticleRate(FountainJetConfiguration configuration,
            Vector3 worldJetDirection, float particleSize)
        {
            if (configuration.Density <= 0f || s_ReferenceDensityMetric <= 0d)
                return 0f;

            double metric = CalculateDensityMetric(configuration.InitialSpeed, configuration.JetConeMinAngle,
                configuration.JetConeWidth,
                particleSize, configuration.PositionY, DensityReferenceCutoffY,
                worldJetDirection);
            if (metric <= 0d || double.IsNaN(metric) || double.IsInfinity(metric))
                return 0f;

            double rate = DensityReferenceRate * configuration.Density * metric / s_ReferenceDensityMetric;
            return (float)Math.Min(DensityMaxParticleRate, Math.Max(0d, rate));
        }

        private static int CalculateDetailLevel(int distanceSlider, float cameraDistance)
        {
            int distanceDetail;
            if (cameraDistance <= DetailLodStartDistance)
            {
                distanceDetail = 20;
            }
            else
            {
                double distanceCurve = 98.4678d / Math.Pow(cameraDistance, 0.0670889d) - 47.2799d;
                distanceDetail = (int)Math.Round(distanceCurve, MidpointRounding.AwayFromZero);
                distanceDetail = Mathf.Clamp(distanceDetail, DetailLodMinimumLevel, 20);
            }

            return distanceDetail - 3 + Mathf.Clamp(distanceSlider, 1, 3);
        }

        private static double CalculateDensityMetric(float speed, float coneMinAngleDegrees,
            float coneWidthDegrees, float particleSize,
            float sourceY, float cutoffY, Vector3 jetDirection)
        {
            const double gravity = 9.81d;
            const double pi = Math.PI;
            const double minimumDistance = 1e-4d;
            const double minimumFlightTime = 1e-3d;
            const double meanSpeedRatio = (0.5714285714285714d + 1d) * 0.5d;
            const double minimumParticleSize = 1.7d;
            const double particleSizeRangeAtReference = 1d;
            const double referenceMeanParticleDiameter = 2.2d;

            // The VFX graph keeps the minimum droplet size at 1.7 and scales
            // only the 1.0-wide range up to its random maximum. Keep the plume
            // geometry at its level-20 size so LOD growth cannot inflate the
            // estimated plume volume and cancel the particle-volume reduction.
            double particleDiameter = minimumParticleSize +
                particleSizeRangeAtReference * Math.Max(0.1d, particleSize) * 0.5d;
            double particleRadius = referenceMeanParticleDiameter * 0.5d;
            double minAngle = Math.Max(0d, Math.Min(90d, coneMinAngleDegrees)) * pi / 180d;
            double coneWidth = Math.Max(0d, Math.Min(90d, coneWidthDegrees)) * pi / 180d;
            double maxAngle = Math.Min(pi, minAngle + coneWidth);
            double tilt = Math.Acos(Math.Max(-1d, Math.Min(1d, jetDirection.normalized.y)));

            // Model the plume as a hollow cone: subtract the inner cone's solid
            // angle from the outer cone. The nearest ray to vertical determines
            // the ballistic apex even when the cone is tilted or hollow.
            double apexTilt = tilt < minAngle
                ? minAngle - tilt
                : tilt > maxAngle ? tilt - maxAngle : 0d;
            double verticalSpeed = Math.Max(0d, speed) * Math.Cos(apexTilt);
            verticalSpeed = Math.Max(0d, verticalSpeed);
            double apexTime = verticalSpeed / gravity;
            double horizontalOffset = Math.Max(0d, speed) * Math.Sin(apexTilt) * apexTime;
            double verticalOffset = verticalSpeed * verticalSpeed / (2d * gravity);
            double coneLength = Math.Sqrt(horizontalOffset * horizontalOffset + verticalOffset * verticalOffset);
            coneLength = Math.Max(coneLength, referenceMeanParticleDiameter);

            // Expand both edges by a particle radius so a zero-width jet still
            // has a finite volume. The solid-angle difference removes the
            // central cone and remains valid up to a 180-degree outer angle.
            double angularPadding = Math.Atan2(particleRadius, Math.Max(coneLength, minimumDistance));
            double effectiveInnerAngle = Math.Max(0d, minAngle - angularPadding);
            double effectiveOuterAngle = Math.Min(pi, maxAngle + angularPadding);
            double solidAngle = 2d * pi * (Math.Cos(effectiveInnerAngle) - Math.Cos(effectiveOuterAngle));
            double coneVolume = solidAngle * coneLength * coneLength * coneLength / 3d;
            double particleVolume = pi * particleDiameter * particleDiameter * particleDiameter / 6d;

            // Estimate plume residence time with a reference height, independent
            // of the prop's collision surface. The actual particles collide with
            // the prepared prop SDF and are otherwise killed below local Y=-0.5.
            double meanCosElevation = coneWidth < minimumDistance
                ? Math.Cos(minAngle)
                : (Math.Sin(maxAngle) - Math.Sin(minAngle)) / coneWidth;
            double meanVerticalSpeed = Math.Max(0d, speed) * meanSpeedRatio *
                jetDirection.normalized.y * meanCosElevation;
            double cutoffDelta = cutoffY - sourceY;
            double targetY = -0.5d;
            bool cutoffReachable = cutoffY > -0.5f &&
                (cutoffDelta <= 0d || (meanVerticalSpeed > 0d &&
                    meanVerticalSpeed * meanVerticalSpeed >= 2d * gravity * cutoffDelta));
            if (cutoffReachable)
                targetY = cutoffY;

            double verticalDistance = targetY - sourceY;
            double flightTime;
            if (verticalDistance >= 0d)
            {
                double discriminant = meanVerticalSpeed * meanVerticalSpeed - 2d * gravity * verticalDistance;
                flightTime = meanVerticalSpeed > 0d && discriminant >= 0d
                    ? (meanVerticalSpeed + Math.Sqrt(discriminant)) / gravity
                    : 0d;
            }
            else
            {
                flightTime = (meanVerticalSpeed + Math.Sqrt(meanVerticalSpeed * meanVerticalSpeed -
                    2d * gravity * verticalDistance)) / gravity;
            }

            if (flightTime < minimumFlightTime)
                flightTime = minimumFlightTime;
            return coneVolume / particleVolume / flightTime;
        }

        private static void SetFloat(VisualEffect effect, string name, float value)
        {
            if (effect.HasFloat(name))
                effect.SetFloat(name, value);
        }

        private static void SetVector3(VisualEffect effect, string name, Vector3 value)
        {
            if (effect.HasVector3(name))
                effect.SetVector3(name, value);
        }

        private void UpdateFountainEffects()
        {
            Camera mainCamera = Camera.main;
            Vector3 cameraPosition = mainCamera == null ? Vector3.zero : mainCamera.transform.position;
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
            m_EntitiesToRemove.Clear();
            foreach (KeyValuePair<Entity, FountainJetInstance> item in m_FountainEffects)
            {
                Entity entity = item.Key;
                FountainJetInstance jet = item.Value;
                VisualEffect effect = jet.Effect;
                if (!EntityManager.Exists(entity) || EntityManager.HasComponent<Deleted>(entity) || effect == null)
                {
                    if (effect != null)
                    {
                        UnityEngine.Object.Destroy(effect.gameObject);
                    }
                    m_EntitiesToRemove.Add(entity);
                    continue;
                }

                Game.Objects.Transform fountainTransform = EntityManager.GetComponentData<Game.Objects.Transform>(entity);
                FountainJetConfiguration configuration = GetConfiguration(jet.ProfileId);
                UnityEngine.Transform effectTransform = effect.transform;
                Vector3 fountainPosition = fountainTransform.m_Position;
                float cameraDistance = mainCamera != null
                    ? Vector3.Distance(cameraPosition, fountainPosition)
                    : 0f;
                int detailLevel = CalculateDetailLevel(configuration.DetailDistanceSlider, cameraDistance);
                int? previousDetailLevel = jet.LastDetailLevel;
                bool detailChanged = previousDetailLevel.HasValue && previousDetailLevel.Value != detailLevel;
                int aliveParticleCount = detailChanged ? effect.aliveParticleCount : 0;
                effectTransform.SetPositionAndRotation(fountainPosition, ToUnityQuaternion(fountainTransform.m_Rotation));
                effectTransform.localScale = Vector3.one;
                float particleRate = ApplyJetConfiguration(effect, configuration, fountainTransform, detailLevel,
                    out float level20ParticleRate, out float lodRateMultiplier, out float dropletSizeParameter);
                if (detailChanged)
                {
                    float actualSizeParameter = effect.HasFloat("FountainDropletSize")
                        ? effect.GetFloat("FountainDropletSize")
                        : float.NaN;
                    Mod.Log.Info("Fountain detail LOD: " + cameraDistance.ToString("F0", CultureInfo.InvariantCulture) +
                        " meters : " + previousDetailLevel.Value + " -> " + detailLevel +
                        ", alive before switch: " + aliveParticleCount +
                        ", size parameter: " + actualSizeParameter.ToString("F3", CultureInfo.InvariantCulture) +
                        " (expected " + dropletSizeParameter.ToString("F3", CultureInfo.InvariantCulture) + ")" +
                        ", expected droplet size attribute range: [" +
                        (0.1f * 1.7f * actualSizeParameter).ToString("F3", CultureInfo.InvariantCulture) + ", " +
                        (0.1f * 2.7f * actualSizeParameter).ToString("F3", CultureInfo.InvariantCulture) + "]" +
                        ", level-20 rate: " + level20ParticleRate.ToString("F2", CultureInfo.InvariantCulture) + " /s" +
                        ", LOD rate multiplier: " + lodRateMultiplier.ToString("G6", CultureInfo.InvariantCulture) +
                        ", applied rate: " + particleRate.ToString("F4", CultureInfo.InvariantCulture) + " /s");
                }
                jet.LastDetailLevel = detailLevel;
                UpdateRefractionLod(jet, configuration, cameraDistance);

                SetVector3(effect, "FountainGravityAcceleration",
                    effectTransform.InverseTransformDirection(Vector3.down * 9.81f));
                UpdateFountainWindInput(effect, fountainTransform.m_Rotation, worldWindAcceleration);

                if (!effect.gameObject.activeSelf)
                    effect.gameObject.SetActive(true);

                // A zero play rate scales the VFX delta time, but explicitly pause
                // the component as well so GPU event systems and their age-based
                // splash alpha curves cannot advance while the simulation is paused.
                effect.pause = simulationPaused;
                effect.playRate = gamePlayRate;
            }

            foreach (Entity entity in m_EntitiesToRemove)
                m_FountainEffects.Remove(entity);
        }

        private void UpdateRefractionLod(FountainJetInstance jet, FountainJetConfiguration configuration,
            float cameraDistance)
        {
            float distanceFactor;
            if (cameraDistance <= RefractionFullStrengthDistance)
            {
                distanceFactor = 1f;
            }
            else if (cameraDistance >= RefractionFadeOutDistance)
            {
                distanceFactor = 0f;
            }
            else
            {
                float t = Mathf.InverseLerp(RefractionFullStrengthDistance, RefractionFadeOutDistance,
                    cameraDistance);
                distanceFactor = 1f - Mathf.SmoothStep(0f, 1f, t);
            }

            Vector2 refractionScale = Vector2.one * (configuration.DropletRefractionStrength * distanceFactor);
            VisualEffect effect = jet.Effect;
            if (effect.HasVector2("FountainDropletRefractionScale") &&
                (!jet.HasRefractionScale || Mathf.Abs(jet.RefractionScale.x - refractionScale.x) > 0.001f ||
                 Mathf.Abs(jet.RefractionScale.y - refractionScale.y) > 0.001f))
            {
                effect.SetVector2("FountainDropletRefractionScale", refractionScale);
                jet.RefractionScale = refractionScale;
                jet.HasRefractionScale = true;
            }

            // At the far LOD the zero scale turns off refraction. Skip map
            // rebinding there and restore the selected atlas when back in range.
            if (distanceFactor <= 0f || !effect.HasTexture("FountainDropletRefractionMap"))
                return;

            Texture2D desiredMap = configuration.DropletRefractionAlphaMask
                ? m_DropletRefractionAlphaMap
                : m_DropletRefractionFullMap;
            if (desiredMap != null && jet.RefractionMap != desiredMap)
            {
                effect.SetTexture("FountainDropletRefractionMap", desiredMap);
                jet.RefractionMap = desiredMap;
            }
        }

        private void UpdateFountainWindInput(VisualEffect effect, quaternion worldRotation,
            Vector3 worldWindAcceleration)
        {
            Quaternion inverseWorldRotation = Quaternion.Inverse(ToUnityQuaternion(worldRotation));
            Vector3 localAcceleration = inverseWorldRotation * worldWindAcceleration;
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
            foreach (FountainJetInstance jet in m_FountainEffects.Values)
            {
                VisualEffect effect = jet.Effect;
                if (effect != null)
                {
                    UnityEngine.Object.Destroy(effect.gameObject);
                }
            }

            m_FountainEffects.Clear();
        }

        protected override void OnDestroy()
        {
            DestroyAllFountainEffects();
            foreach (PreparedPropCollision collision in m_PropCollisions.Values)
                collision.Dispose();
            m_PropCollisions.Clear();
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
