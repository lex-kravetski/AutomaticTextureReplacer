using System;
using System.Collections.Generic;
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
using UnityEngine.Experimental.Rendering;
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
        private const float LodDistance = 300f;
        private const int FountainDiscoveryIntervalFrames = 120;
        private const float TreeWindAccelerationScale = 0.18f;
        private const string WindAccelerationProperty = "FountainWindAcceleration";
        private const double MinimumParticleDiagnosticInterval = 1000d;
        private const float DensityReferenceRate = 3000f;
        private const float DensityReferenceSpeed = 17.15f;
        private const float DensityReferenceConeAngle = 2f;
        private const float DensityReferenceSize = 1f;
        private const float DensityReferenceSourceY = 0.65f;
        private const float DensityReferenceCutoffY = 0.8f;
        private const float DensityMaxParticleRate = 100000f;
        private static readonly double s_ReferenceDensityMetric = CalculateDensityMetric(
            DensityReferenceSpeed, DensityReferenceConeAngle, DensityReferenceSize,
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
            public double DiagnosticParticleAccumulator;
            public long DiagnosticParticleCount;
        }

        private sealed class PreparedPropCollision : IDisposable
        {
            public Mesh CombinedMesh;
            public MeshToSDFBaker Baker;
            public Bounds Bounds;
            public bool SourceCollisionProbeRequested;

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
            }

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
                Mod.Log.InfoFormat("Prepared prop collision field: prop='{0}', mesh parts={1}, triangles={2}, grid={3}.",
                    propPrefab.name, acquiredGeometries.Count, triangles.Count / 3,
                    prepared.Baker.GetGridSize());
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
            if (collision != null && !collision.SourceCollisionProbeRequested)
            {
                collision.SourceCollisionProbeRequested = true;
                FountainJetConfiguration configuration = GetConfiguration(profileId);
                Game.Objects.Transform instanceTransform = EntityManager.GetComponentData<Game.Objects.Transform>(prop);
                Vector3 configuredSource = new Vector3(
                    configuration.PositionX, configuration.PositionY, configuration.PositionZ);
                LogSourceCollisionProbe(collision, configuration, instanceTransform, configuredSource);
            }

            GameObject effectObject = new GameObject("Prop Water Jet - " + profileId)
            {
                hideFlags = HideFlags.HideAndDontSave,
            };
            VisualEffect effect = effectObject.AddComponent<VisualEffect>();
            effect.visualEffectAsset = m_EffectAsset;
            effect.Reinit();
            bool hasDistanceField = effect.HasTexture("FountainPropDistanceField");
            bool hasFieldTransform = effect.HasMatrix4x4("FountainPropFieldTransform");
            if (collision?.DistanceField == null || !hasDistanceField || !hasFieldTransform)
            {
                UnityEngine.Object.Destroy(effectObject);
                Mod.Log.Warn("Skipped prop water jet: SDF collision field or graph input is unavailable.");
                return;
            }
            effect.SetTexture("FountainPropDistanceField", collision.DistanceField);
            effect.SetMatrix4x4("FountainPropFieldTransform", collision.FieldTransform);
            var jet = new FountainJetInstance
            {
                Effect = effect,
                ProfileId = profileId,
            };
            effect.Play();
            effect.playRate = 0f;
            m_FountainEffects.Add(prop, jet);
        }

        private static void LogSourceCollisionProbe(PreparedPropCollision collision,
            FountainJetConfiguration configuration, Game.Objects.Transform instanceTransform, Vector3 actualSource)
        {
            RenderTexture sdf = collision.DistanceField as RenderTexture;
            if (sdf == null)
            {
                Mod.Log.Warn("Fountain source collision probe skipped: the prepared SDF texture is missing.");
                return;
            }

            Vector3 localSource = new Vector3(configuration.PositionX, configuration.PositionY, configuration.PositionZ);
            Quaternion worldRotation = ToUnityQuaternion(instanceTransform.m_Rotation);
            Matrix4x4 instanceLocalToWorld = Matrix4x4.TRS(instanceTransform.m_Position, worldRotation, Vector3.one);
            Vector3 worldOrigin = instanceTransform.m_Position;
            Vector3 worldSource = instanceLocalToWorld.MultiplyPoint3x4(localSource);
            Vector3 worldActualSource = instanceLocalToWorld.MultiplyPoint3x4(actualSource);
            Vector3 localPlanePoint = new Vector3(0f, 0.1f, 0f);
            Vector3 worldPlanePoint = instanceLocalToWorld.MultiplyPoint3x4(localPlanePoint);
            Mod.Log.InfoFormat(
                "Fountain coordinate probe: instanceOriginWorld={0}, configuredLocalSource={1}, vfxLocalSource={2}, configuredWorldSource={3}, vfxWorldSource={4}, localPlanePoint={5}, worldPlanePoint={6}, vfxSpace=Local.",
                worldOrigin.ToString("F3"), localSource.ToString("F3"), actualSource.ToString("F3"),
                worldSource.ToString("F3"), worldActualSource.ToString("F3"),
                localPlanePoint.ToString("F3"), worldPlanePoint.ToString("F3"));

            Vector3[] samplePositions =
            {
                actualSource,
                actualSource + Vector3.up * 0.02f,
                actualSource + Vector3.up * 0.1f,
            };
            Vector3Int grid = collision.Baker.GetGridSize();
            Vector3 fieldSize = collision.Bounds.size;
            Vector3 fieldCenter = collision.Bounds.center;
            float sdfScale = Mathf.Max(fieldSize.x, Mathf.Max(fieldSize.y, fieldSize.z));
            Mod.Log.InfoFormat(
                "Fountain SDF texture: dimension={0}, size=({1}, {2}, {3}), format={4}.",
                sdf.dimension, sdf.width, sdf.height, sdf.volumeDepth, sdf.graphicsFormat);
            AsyncGPUReadback.Request(sdf, 0, 0, sdf.width, 0, sdf.height, 0, sdf.volumeDepth,
                GraphicsFormat.R32_SFloat, request =>
            {
                if (request.hasError)
                {
                    Mod.Log.Warn("Fountain source collision probe failed: AsyncGPUReadback could not read the prepared SDF.");
                    return;
                }

                int sliceLength = sdf.width * sdf.height;
                float[] samples = new float[sliceLength * sdf.volumeDepth];
                int copiedSliceCount = 0;
                for (int sliceIndex = 0; sliceIndex < sdf.volumeDepth; sliceIndex++)
                {
                    NativeArray<float> slice = request.GetData<float>(sliceIndex);
                    if (slice.Length < sliceLength)
                        continue;
                    for (int sampleIndex = 0; sampleIndex < sliceLength; sampleIndex++)
                        samples[sliceIndex * sliceLength + sampleIndex] = slice[sampleIndex];
                    copiedSliceCount++;
                }
                int finiteSampleCount = 0;
                float minimumSample = float.PositiveInfinity;
                float maximumSample = float.NegativeInfinity;
                for (int i = 0; i < samples.Length; i++)
                {
                    float value = samples[i];
                    if (float.IsNaN(value) || float.IsInfinity(value))
                        continue;
                    finiteSampleCount++;
                    minimumSample = Mathf.Min(minimumSample, value);
                    maximumSample = Mathf.Max(maximumSample, value);
                }
                Mod.Log.InfoFormat(
                    "Fountain SDF readback: format={0}, grid={1}, slices={2}/{3}, values={4}, expected={5}, finite={6}, min={7:F5}, max={8:F5}.",
                    sdf.graphicsFormat, grid, copiedSliceCount, sdf.volumeDepth, samples.Length,
                    grid.x * grid.y * grid.z, finiteSampleCount, minimumSample, maximumSample);
                for (int i = 0; i < samplePositions.Length; i++)
                {
                    Vector3 localPosition = samplePositions[i];
                    Vector3 fieldPosition = new Vector3(
                        (localPosition.x - fieldCenter.x) / fieldSize.x,
                        (localPosition.y - fieldCenter.y) / fieldSize.y,
                        (localPosition.z - fieldCenter.z) / fieldSize.z);
                    Vector3 uvw = new Vector3(
                        Mathf.Clamp01(fieldPosition.x + 0.5f),
                        Mathf.Clamp01(fieldPosition.y + 0.5f),
                        Mathf.Clamp01(fieldPosition.z + 0.5f));
                    float normalizedDistance = SampleSdfTrilinear(samples, grid, uvw);
                    float distance = normalizedDistance * sdfScale;
                    float outsideDistance = Mathf.Max(Mathf.Abs(fieldPosition.x),
                        Mathf.Max(Mathf.Abs(fieldPosition.y), Mathf.Abs(fieldPosition.z)));
                    bool collisionSdfWouldKillHere = distance <= 0f && outsideDistance < 0.5f;
                    Mod.Log.InfoFormat(
                        "Fountain SDF probe: localPosition={0}, fieldUVW={1}, signedDistance={2:F5}, outsideDistance={3:F5}, collisionSdfWouldKill={4}.",
                        localPosition.ToString("F3"), uvw.ToString("F4"), distance, outsideDistance,
                        collisionSdfWouldKillHere);
                }
            });
        }

        private static float SampleSdfTrilinear(float[] values, Vector3Int size, Vector3 uvw)
        {
            float x = Mathf.Clamp(uvw.x * size.x - 0.5f, 0f, size.x - 1f);
            float y = Mathf.Clamp(uvw.y * size.y - 0.5f, 0f, size.y - 1f);
            float z = Mathf.Clamp(uvw.z * size.z - 0.5f, 0f, size.z - 1f);
            int x0 = Mathf.FloorToInt(x);
            int y0 = Mathf.FloorToInt(y);
            int z0 = Mathf.FloorToInt(z);
            int x1 = Mathf.Min(x0 + 1, size.x - 1);
            int y1 = Mathf.Min(y0 + 1, size.y - 1);
            int z1 = Mathf.Min(z0 + 1, size.z - 1);
            float tx = x - x0;
            float ty = y - y0;
            float tz = z - z0;

            float c00 = Mathf.Lerp(ReadSdfVoxel(values, size, x0, y0, z0),
                ReadSdfVoxel(values, size, x1, y0, z0), tx);
            float c10 = Mathf.Lerp(ReadSdfVoxel(values, size, x0, y1, z0),
                ReadSdfVoxel(values, size, x1, y1, z0), tx);
            float c01 = Mathf.Lerp(ReadSdfVoxel(values, size, x0, y0, z1),
                ReadSdfVoxel(values, size, x1, y0, z1), tx);
            float c11 = Mathf.Lerp(ReadSdfVoxel(values, size, x0, y1, z1),
                ReadSdfVoxel(values, size, x1, y1, z1), tx);
            return Mathf.Lerp(Mathf.Lerp(c00, c10, ty), Mathf.Lerp(c01, c11, ty), tz);
        }

        private static float ReadSdfVoxel(float[] values, Vector3Int size, int x, int y, int z)
        {
            int index = x + size.x * (y + size.y * z);
            return index >= 0 && index < values.Length ? values[index] : float.NaN;
        }

        private static void ApplyJetConfiguration(VisualEffect effect, FountainJetConfiguration configuration,
            Game.Objects.Transform fountainTransform)
        {
            SetFloat(effect, "FountainJetSpeed", configuration.InitialSpeed);
            SetFloat(effect, "FountainJetConeAngle", configuration.ConeAngle * Mathf.Deg2Rad);
            SetFloat(effect, "FountainDropletSize", configuration.ParticleSize);
            // VFX Graph angle attributes are degrees, so angularVelocityZ is degrees per second.
            SetFloat(effect, "FountainDropletMaxAngularSpeed", configuration.MaxAngularSpeed);
            SetVector3(effect, "FountainJetSourcePosition", new Vector3(
                configuration.PositionX, configuration.PositionY, configuration.PositionZ));
            quaternion coneRotation = quaternion.EulerXYZ(math.radians(new float3(
                configuration.RotationX, configuration.RotationY, configuration.RotationZ)));
            Quaternion coneRotationUnity = ToUnityQuaternion(coneRotation);
            SetVector3(effect, "FountainJetBasisX", coneRotationUnity * Vector3.right);
            SetVector3(effect, "FountainJetBasisY", coneRotationUnity * Vector3.up);
            SetVector3(effect, "FountainJetBasisZ", coneRotationUnity * Vector3.forward);
            Vector3 worldJetDirection = ToUnityQuaternion(fountainTransform.m_Rotation) *
                (coneRotationUnity * Vector3.up);
            SetFloat(effect, "FountainParticleRate", CalculateParticleRate(configuration, worldJetDirection));
            UnityEngine.Transform effectTransform = effect.transform;
            SetFloat(effect, "FountainFoamOpacity", configuration.FoamOpacity);
            SetFloat(effect, "FountainDropletSpeed", configuration.DropletSpeed);
            SetFloat(effect, "FountainDropletConeAngle", configuration.DropletConeAngle * Mathf.Deg2Rad);
            SetFloat(effect, "FountainSplashSizeMultiplier", configuration.SplashSizeMultiplier);
            SetFloat(effect, "FountainSplashFoamSizeMultiplier", configuration.SplashSizeMultiplier);
            if (effect.HasUInt("FountainDropletCount"))
                effect.SetUInt("FountainDropletCount", (uint)configuration.DropletCount);
        }

        private static float CalculateParticleRate(FountainJetConfiguration configuration, Vector3 worldJetDirection)
        {
            if (configuration.Density <= 0f || s_ReferenceDensityMetric <= 0d)
                return 0f;

            double metric = CalculateDensityMetric(configuration.InitialSpeed, configuration.ConeAngle,
                configuration.ParticleSize, configuration.PositionY, DensityReferenceCutoffY,
                worldJetDirection);
            if (metric <= 0d || double.IsNaN(metric) || double.IsInfinity(metric))
                return 0f;

            double rate = DensityReferenceRate * configuration.Density * metric / s_ReferenceDensityMetric;
            return (float)Math.Min(DensityMaxParticleRate, Math.Max(0d, rate));
        }

        private static double CalculateDensityMetric(float speed, float coneAngleDegrees, float particleSize,
            float sourceY, float cutoffY, Vector3 jetDirection)
        {
            const double gravity = 9.81d;
            const double pi = Math.PI;
            const double minimumDistance = 1e-4d;
            const double minimumFlightTime = 1e-3d;
            const double meanSpeedRatio = (0.5714285714285714d + 1d) * 0.5d;
            const double meanParticleDiameter = 2.2d;

            double particleDiameter = meanParticleDiameter * Math.Max(0.1d, particleSize);
            double particleRadius = particleDiameter * 0.5d;
            double halfAngle = Math.Max(0d, Math.Min(90d, coneAngleDegrees)) * pi / 180d;
            double tilt = Math.Acos(Math.Max(-1d, Math.Min(1d, jetDirection.normalized.y)));

            // The highest ray is the cone edge nearest vertical. Its ballistic
            // apex distance defines the approximate plume length; source tilt
            // therefore changes the volume even though gravity stays vertical.
            double apexTilt = Math.Max(0d, tilt - halfAngle);
            double verticalSpeed = Math.Max(0d, speed) * Math.Cos(apexTilt);
            double apexTime = verticalSpeed / gravity;
            double horizontalOffset = Math.Max(0d, speed) * Math.Sin(apexTilt) * apexTime;
            double verticalOffset = verticalSpeed * verticalSpeed / (2d * gravity);
            double coneLength = Math.Sqrt(horizontalOffset * horizontalOffset + verticalOffset * verticalOffset);
            coneLength = Math.Max(coneLength, particleDiameter);

            // Expand the angular envelope by one particle radius so a zero-angle
            // stream still has a finite volume. Solid angle keeps the estimate
            // finite when the configured cone reaches 90 degrees.
            double effectiveHalfAngle = Math.Min(pi * 0.5d,
                halfAngle + Math.Atan2(particleRadius, Math.Max(coneLength, minimumDistance)));
            double solidAngle = 2d * pi * (1d - Math.Cos(effectiveHalfAngle));
            double coneVolume = solidAngle * coneLength * coneLength * coneLength / 3d;
            double particleVolume = pi * particleDiameter * particleDiameter * particleDiameter / 6d;

            // Estimate plume residence time with a reference height, independent
            // of the prop's collision surface. The actual particles collide with
            // the prepared prop SDF and are otherwise killed below local Y=-0.5.
            double meanCosElevation = halfAngle < minimumDistance
                ? 1d
                : Math.Sin(halfAngle) / halfAngle;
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

                effectTransform.SetPositionAndRotation(fountainPosition, ToUnityQuaternion(fountainTransform.m_Rotation));
                effectTransform.localScale = Vector3.one;
                ApplyJetConfiguration(effect, configuration, fountainTransform);

                SetVector3(effect, "FountainGravityAcceleration",
                    effectTransform.InverseTransformDirection(Vector3.down * 9.81f));
                UpdateFountainWindInput(effect, fountainTransform.m_Rotation, worldWindAcceleration);

                bool withinLod = !canCullByDistance ||
                    Vector3.Distance(cameraPosition, fountainPosition) <= LodDistance;
                if (effect.gameObject.activeSelf != withinLod)
                    effect.gameObject.SetActive(withinLod);

                if (withinLod)
                {
                    effect.playRate = gamePlayRate;
                    UpdateParticleDiagnostics(jet, effect);
                }
            }

            foreach (Entity entity in m_EntitiesToRemove)
                m_FountainEffects.Remove(entity);
        }

        private static void UpdateParticleDiagnostics(FountainJetInstance jet, VisualEffect effect)
        {
            if (!effect.isActiveAndEnabled || effect.culled || effect.playRate <= 0f ||
                !effect.HasFloat("FountainParticleRate"))
                return;

            double particlesPerSecond = effect.GetFloat("FountainParticleRate") * effect.playRate;
            if (particlesPerSecond <= 0d || double.IsNaN(particlesPerSecond) ||
                double.IsInfinity(particlesPerSecond))
                return;

            double reportInterval = Math.Max(MinimumParticleDiagnosticInterval, particlesPerSecond);
            jet.DiagnosticParticleAccumulator += particlesPerSecond * UnityEngine.Time.unscaledDeltaTime;
            if (jet.DiagnosticParticleAccumulator < reportInterval)
                return;

            long estimatedSinceLastLog = (long)jet.DiagnosticParticleAccumulator;
            jet.DiagnosticParticleCount += estimatedSinceLastLog;
            jet.DiagnosticParticleAccumulator = 0d;

            Vector3 source = effect.HasVector3("FountainJetSourcePosition")
                ? effect.GetVector3("FountainJetSourcePosition")
                : Vector3.zero;
            var particleSystemNames = new List<string>();
            effect.GetParticleSystemNames(particleSystemNames);
            string particleSystems = string.Join(",", particleSystemNames.Select(name =>
            {
                VFXParticleSystemInfo info = effect.GetParticleSystemInfo(name);
                return string.Format("{0}:alive={1},capacity={2},sleeping={3}",
                    name, info.aliveCount, info.capacity, info.sleeping);
            }));
            Mod.Log.InfoFormat(
                "Fountain particle checkpoint: estimatedSinceLastLog={0}, estimatedTotal={1}, source={2}, rate={3:0.##}, active={4}, culled={5}, alive={6}, anyAwake={7}, systems=[{8}]",
                estimatedSinceLastLog,
                jet.DiagnosticParticleCount,
                source.ToString("F3"),
                effect.GetFloat("FountainParticleRate"),
                effect.isActiveAndEnabled,
                effect.culled,
                effect.aliveParticleCount,
                effect.HasAnySystemAwake(),
                particleSystems);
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
