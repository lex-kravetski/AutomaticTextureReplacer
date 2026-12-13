using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Colossal.Json;
using Colossal.IO.AssetDatabase;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game;
using Game.Areas;
using Game.Common;
using Game.Modding;
using Game.Prefabs;
using Game.Rendering;
using Game.SceneFlow;
using Game.Tools;
using Game.UI;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace AutomaticTextureReplacer
{
    public sealed partial class ReplacementSolutionsUISystem : UISystemBase
    {
        private ValueBinding<bool> m_DialogOpen;
        private ValueBinding<bool> m_FountainJetDialogOpen;
        private ValueBinding<string> m_FountainJetParametersJson;
        private ValueBinding<int> m_DialogX;
        private ValueBinding<int> m_DialogY;
        private ValueBinding<int> m_DialogWidth;
        private ValueBinding<int> m_DialogHeight;
        private ValueBinding<int> m_FountainJetDialogX;
        private ValueBinding<int> m_FountainJetDialogY;
        private ValueBinding<int> m_FountainJetDialogWidth;
        private ValueBinding<int> m_FountainJetDialogHeight;
        private ValueBinding<int> m_DialogFontSize;
        private ValueBinding<string> m_ReplacementScope;
        private ValueBinding<string> m_ActiveMainTab;
        private ValueBinding<bool> m_AlsoNewSurfaceBuildings;
        private ValueBinding<bool> m_AlsoNewIndustryAreas;
        private ValueBinding<bool> m_AlsoNewRoads;
        private ValueBinding<string> m_RoadRulesJson;
        private ValueBinding<string> m_RoadReplacementPhase;
        private ValueBinding<string> m_RoadCatalog;
        private ValueBinding<bool> m_RoadPickerOpen;
        private ValueBinding<string> m_RoadPickerContext;
        private ValueBinding<string> m_RoadPickerCollapsedGroups;
        private ValueBinding<int> m_RulesScrollY;
        private ValueBinding<int> m_RoadPickerX;
        private ValueBinding<int> m_RoadPickerY;
        private ValueBinding<int> m_RoadPickerWidth;
        private ValueBinding<int> m_RoadPickerHeight;
        private ValueBinding<bool> m_ShowInGameSurfacesAsTargets;
        private ValueBinding<bool> m_ShowSpecialIndustrySurfacesAsTargets;
        private ValueBinding<bool> m_ShowModSurfacesAsSources;
        private ValueBinding<bool> m_ShowRevertAllButton;
        private ValueBinding<bool> m_ShowSurfaceBaseColorSettings;
        private ValueBinding<int> m_SurfacePickerX;
        private ValueBinding<int> m_SurfacePickerY;
        private ValueBinding<int> m_SurfacePickerWidth;
        private ValueBinding<int> m_SurfacePickerHeight;
        private ValueBinding<bool> m_SurfacePickerOpen;
        private ValueBinding<string> m_SurfacePickerContext;
        private ValueBinding<string> m_SurfacePickerCollapsedGroups;
        private ValueBinding<string> m_SurfaceCatalog;
        private ValueBinding<string> m_AreaCatalog;
        private ValueBinding<string> m_RulesJson;
        private ValueBinding<string> m_AreaRulesJson;
        private ValueBinding<string> m_SurfaceScalesJson;
        private ValueBinding<string> m_SurfaceEdgeFadesJson;
        private ValueBinding<string> m_SurfaceEdgeFadeEndsJson;
        private ValueBinding<string> m_SurfaceEdgeNoisesJson;
        private ValueBinding<string> m_SurfaceEdgeNoiseScalesJson;
        private ValueBinding<string> m_SurfaceBaseColorsJson;
        private ValueBinding<bool> m_SurfaceScaleEditorOpen;
        private ValueBinding<string> m_SurfaceScaleSurfaceId;
        private ValueBinding<string> m_SurfaceScaleSurfaceName;
        private ValueBinding<int> m_SurfaceScaleHundredths;
        private ValueBinding<float> m_SurfaceScaleDefault;
        private ValueBinding<float> m_SurfaceEdgeFadePercent;
        private ValueBinding<float> m_SurfaceEdgeFadeEndPercent;
        private ValueBinding<float> m_SurfaceEdgeNoisePercent;
        private ValueBinding<float> m_SurfaceEdgeNoiseScale;
        private ValueBinding<float> m_SurfaceEdgeFadeDefault;
        private ValueBinding<float> m_SurfaceEdgeNoiseDefault;
        private ValueBinding<float> m_SurfaceEdgeNoiseScaleDefault;
        private ValueBinding<float> m_SurfaceBaseColorHue;
        private ValueBinding<float> m_SurfaceBaseColorSaturation;
        private ValueBinding<float> m_SurfaceBaseColorBrightness;
        private ValueBinding<float> m_SurfaceBaseColorAlpha;
        private ValueBinding<int> m_SurfaceScaleRevertVersion;
        private int m_SurfaceScaleRevertCounter;
        private ValueBinding<int> m_SurfaceScaleEditorX;
        private ValueBinding<int> m_SurfaceScaleEditorY;
        private ValueBinding<string> m_SurfaceScaleEditorOrigin;
        private EntityQuery m_SurfaceQuery;
        private EntityQuery m_RoadPrefabQuery;
        private string m_LastRoadCatalog;
        private bool m_RoadCatalogBuildCompleted;
        private bool m_RoadCatalogBuildPending = true;
        private bool m_RoadStartupTexturePreGenerationScheduled;
        private readonly Dictionary<string, TextureAsset> m_RoadDefiningTextures = new Dictionary<string, TextureAsset>(StringComparer.Ordinal);
        private Texture m_RoadAtlasDefiningTexture;
        private TextureAsset m_RoadGrassDefiningTexture;
        private Texture m_RoadGrassPreviewTexture;
        private readonly Dictionary<int, RoadTextureGenerationState> m_RoadTextureGenerationStates = new Dictionary<int, RoadTextureGenerationState>();
        private readonly HashSet<int> m_PendingRoadReplacementRules = new HashSet<int>();
        private readonly object m_RoadTextureGenerationLock = new object();
        private EntityQuery m_SurfaceScaleInstancesQuery;
        private int m_LastDialogFontSize = -1;
        private bool? m_LastShowInGameSurfacesAsTargets;
        private bool? m_LastShowSpecialIndustrySurfacesAsTargets;
        private bool? m_LastShowModSurfacesAsSources;
        private bool? m_LastShowRevertAllButton;
        private bool? m_LastShowSurfaceBaseColorSettings;
        private bool m_SurfaceCatalogBuildStarted;
        private bool m_ModSurfaceNormalFixCompleted;
        private int m_ModSurfaceNormalFixFramesToWait;
        private int m_LastCatalogSurfacePrefabCount = -1;
        private int m_CatalogSurfacePrefabStableFrames;
        private int m_LastCatalogRoadPrefabCount = -1;
        private int m_CatalogRoadPrefabStableFrames;
        private Entity m_TransparentSurfaceEntity;
        private bool m_TransparentSurfaceInitializationAttempted;
        private AreaBatchSystem m_AreaBatchSystem;
        private Task<string> m_SurfaceCatalogBuildTask;
        private Task<string> m_AreaCatalogBuildTask;
        private int m_AreaCatalogIndustryCount;
        private bool m_CustomTextureScanStarted;
        private Task<List<CustomTextureSet>> m_CustomTextureScanTask;
        private List<CustomTextureSet> m_CustomTextureSets;
        private int m_CustomTextureSetIndex;
        // Custom surfaces are registered in the same root-folder/path order as
        // the picker catalog; monotonically increasing menu priorities preserve
        // that order in the game's Tiles / Surfaces menu.
        private int m_CustomSurfaceMenuPriority;
        private readonly Dictionary<string, CustomSurfaceInfo> m_CustomSurfacesById = new Dictionary<string, CustomSurfaceInfo>(StringComparer.Ordinal);
        private readonly Dictionary<string, float> m_SurfaceScaleValues = new Dictionary<string, float>(StringComparer.Ordinal);
        private readonly Dictionary<string, float> m_SurfaceScaleBaseValues = new Dictionary<string, float>(StringComparer.Ordinal);
        private readonly Dictionary<string, float> m_SurfaceEdgeFadeValues = new Dictionary<string, float>(StringComparer.Ordinal);
        private readonly Dictionary<string, float> m_SurfaceEdgeFadeEndValues = new Dictionary<string, float>(StringComparer.Ordinal);
        private readonly Dictionary<string, float2> m_SurfaceEdgeFadeBaseValues = new Dictionary<string, float2>(StringComparer.Ordinal);
        private readonly Dictionary<string, float> m_SurfaceEdgeNoiseValues = new Dictionary<string, float>(StringComparer.Ordinal);
        private readonly Dictionary<string, float> m_SurfaceEdgeNoiseScaleValues = new Dictionary<string, float>(StringComparer.Ordinal);
        private readonly Dictionary<string, Color> m_SurfaceBaseColors = new Dictionary<string, Color>(StringComparer.Ordinal);
        private readonly Dictionary<string, Color> m_SurfaceBaseColorDefaults = new Dictionary<string, Color>(StringComparer.Ordinal);
        private readonly Dictionary<string, float2> m_SurfaceEdgeNoiseBaseValues = new Dictionary<string, float2>(StringComparer.Ordinal);
        private readonly HashSet<string> m_SurfaceScaleMaterialCloneIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> m_SurfaceScaleMaterialUnavailableLogged = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> m_RestoredSurfaceScaleIds = new HashSet<string>(StringComparer.Ordinal);
        private string m_ActiveSurfaceScaleId;
        private float m_ActiveSurfaceScaleBefore;
        private float m_ActiveSurfaceScaleSavedValue;
        private bool m_ActiveSurfaceScaleHadSavedValue;
        private float m_ActiveSurfaceScaleDefault;
        private float m_ActiveSurfaceEdgeNoiseDefault;
        private bool m_SurfaceScaleEditorIsOpen;
        private bool m_RestorePickerOnNextToolbarOpen;
        private readonly Dictionary<int, SurfacePreview> m_SurfacePreviewCache = new Dictionary<int, SurfacePreview>();
        private readonly Dictionary<string, SurfacePreview> m_SurfaceAssetPreviewCache = new Dictionary<string, SurfacePreview>(StringComparer.Ordinal);
        private ILocalAssetDatabase m_CustomTextureAssetDatabase;
        private Task m_CustomTextureAssetDatabaseRegistrationTask;
        private bool m_CustomTextureAssetDatabaseReady;
        private bool m_CustomTextureAssetDatabaseFailed;

        private sealed class CustomTextureSet
        {
            public string ColorPath;
            public string NormalPath;
            public string MaskPath;
            public string RelativeDirectory;
            public string DisplayName;
            public Dictionary<string, float> DecalParameters;
        }

        private sealed class CustomSurfaceInfo
        {
            public string RelativePath;
            public string DisplayName;
            public string Group;
            public string Thumbnail;
            public string TooltipThumbnail;
        }

        private sealed class SurfacePreview
        {
            public string Thumbnail;
            public string TooltipThumbnail;
        }

        private sealed class SurfacePreviewRequest
        {
            public SurfacePrefab Prefab;
            public Entity SurfaceEntity;
            public Dictionary<string, string> CatalogEntry;
        }

        private List<Dictionary<string, string>> m_SurfaceCatalogEntries;
        private readonly List<SurfacePreviewRequest> m_SurfacePreviewQueue = new List<SurfacePreviewRequest>();
        private int m_SurfacePreviewQueueIndex;
        private static readonly FieldInfo s_AreaBatchUvScaleField = typeof(AreaBatchSystem).GetField(
            "m_UVScale",
            BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly int s_BaseColorProperty = Shader.PropertyToID("_BaseColor");
        private static readonly int s_NormalMapProperty = Shader.PropertyToID("_NormalMap");
        private static readonly int s_MetallicProperty = Shader.PropertyToID("_Metallic");
        private static readonly int s_SmoothnessProperty = Shader.PropertyToID("_Smoothness");
        private static readonly int s_WorldspaceUvScaleProperty = Shader.PropertyToID("_WorldspaceUVScale");
        private static readonly int s_NormalOpacityProperty = Shader.PropertyToID("_NormalOpacity");
        private static readonly int s_MetallicOpacityProperty = Shader.PropertyToID("_MetallicOpacity");
        private static readonly int s_NormalAlphaSourceProperty = Shader.PropertyToID("_NormalAlphaSource");
        private static readonly int s_MetallicAlphaSourceProperty = Shader.PropertyToID("_MetallicAlphaSource");
        private static readonly int s_EdgeNormalProperty = Shader.PropertyToID("colossal_EdgeNormal");
        private static readonly int s_EdgeFadeRangeProperty = Shader.PropertyToID("colossal_EdgeFadeRange");
        private static readonly int s_EdgeNormalRangeProperty = Shader.PropertyToID("colossal_EdgeNormalRange");
        private static readonly int s_EdgeNoiseProperty = Shader.PropertyToID("colossal_EdgeNoise");
        private bool m_SurfaceCatalogPublished;
        private bool m_SurfaceDefaultsCaptured;

        protected override void OnCreate()
        {
            base.OnCreate();

            ReplacementSolutionsSettings settings = Mod.Settings;
            AddBinding(m_DialogOpen = new ValueBinding<bool>("replacementsolutions", "dialogOpen", settings?.DialogOpen ?? false));
            AddBinding(m_FountainJetDialogOpen = new ValueBinding<bool>("replacementsolutions", "fountainJetDialogOpen", false));
            AddBinding(m_FountainJetParametersJson = new ValueBinding<string>(
                "replacementsolutions", "fountainJetParametersJson",
                JsonUtility.ToJson(LargeFountainWaterVfxSystem.GetConfiguration(LargeFountainWaterVfxSystem.FountainJetProfileId))));
            AddBinding(m_DialogX = new ValueBinding<int>("replacementsolutions", "dialogX", settings?.DialogX ?? -1));
            AddBinding(m_DialogY = new ValueBinding<int>("replacementsolutions", "dialogY", settings?.DialogY ?? -1));
            AddBinding(m_DialogWidth = new ValueBinding<int>("replacementsolutions", "dialogWidth", settings?.DialogWidth ?? -1));
            AddBinding(m_DialogHeight = new ValueBinding<int>("replacementsolutions", "dialogHeight", settings?.DialogHeight ?? -1));
            AddBinding(m_FountainJetDialogX = new ValueBinding<int>("replacementsolutions", "fountainJetDialogX", settings?.FountainJetDialogX ?? -1));
            AddBinding(m_FountainJetDialogY = new ValueBinding<int>("replacementsolutions", "fountainJetDialogY", settings?.FountainJetDialogY ?? -1));
            AddBinding(m_FountainJetDialogWidth = new ValueBinding<int>("replacementsolutions", "fountainJetDialogWidth", settings?.FountainJetDialogWidth ?? -1));
            AddBinding(m_FountainJetDialogHeight = new ValueBinding<int>("replacementsolutions", "fountainJetDialogHeight", settings?.FountainJetDialogHeight ?? -1));
            AddBinding(m_DialogFontSize = new ValueBinding<int>("replacementsolutions", "dialogFontSize", settings?.DialogFontSize ?? 100));
            AddBinding(m_ReplacementScope = new ValueBinding<string>(
                "replacementsolutions",
                "replacementScope",
                settings?.ReplacementScope ?? "assets"));
            AddBinding(m_ActiveMainTab = new ValueBinding<string>(
                "replacementsolutions",
                "activeMainTab",
                settings?.ActiveMainTab ?? "surfaces"));
            AddBinding(m_AlsoNewSurfaceBuildings = new ValueBinding<bool>(
                "replacementsolutions",
                "alsoNewSurfaceBuildings",
                settings?.AlsoNewSurfaceBuildings ?? false));
            AddBinding(m_AlsoNewIndustryAreas = new ValueBinding<bool>(
                "replacementsolutions",
                "alsoNewIndustryAreas",
                settings?.AlsoNewIndustryAreas ?? false));
            AddBinding(m_AlsoNewRoads = new ValueBinding<bool>("replacementsolutions", "alsoNewRoads", settings?.AlsoNewRoads ?? false));
            AddBinding(m_RoadRulesJson = new ValueBinding<string>("replacementsolutions", "roadRulesJson", settings?.RoadRulesJson ?? "[]"));
            AddBinding(m_RoadReplacementPhase = new ValueBinding<string>("replacementsolutions", "roadReplacementPhase", "Replace"));
            AddBinding(m_RoadCatalog = new ValueBinding<string>("replacementsolutions", "roadCatalog", "[]"));
            AddBinding(m_RoadPickerOpen = new ValueBinding<bool>("replacementsolutions", "roadPickerOpen", settings?.RoadPickerOpen ?? false));
            AddBinding(m_RoadPickerContext = new ValueBinding<string>("replacementsolutions", "roadPickerContext", settings?.RoadPickerContextJson ?? "{}"));
            AddBinding(m_RoadPickerCollapsedGroups = new ValueBinding<string>("replacementsolutions", "roadPickerCollapsedGroups", settings?.RoadPickerCollapsedGroupsJson ?? "{}"));
            AddBinding(m_RulesScrollY = new ValueBinding<int>("replacementsolutions", "rulesScrollY", settings?.RulesScrollY ?? 0));
            AddBinding(m_RoadPickerX = new ValueBinding<int>("replacementsolutions", "roadPickerX", settings?.RoadPickerX ?? -1));
            AddBinding(m_RoadPickerY = new ValueBinding<int>("replacementsolutions", "roadPickerY", settings?.RoadPickerY ?? -1));
            AddBinding(m_RoadPickerWidth = new ValueBinding<int>("replacementsolutions", "roadPickerWidth", settings?.RoadPickerWidth ?? -1));
            AddBinding(m_RoadPickerHeight = new ValueBinding<int>("replacementsolutions", "roadPickerHeight", settings?.RoadPickerHeight ?? -1));
            AddBinding(m_ShowInGameSurfacesAsTargets = new ValueBinding<bool>(
                "replacementsolutions",
                "showInGameSurfacesAsTargets",
                settings?.ShowInGameSurfacesAsTargets ?? false));
            AddBinding(m_ShowSpecialIndustrySurfacesAsTargets = new ValueBinding<bool>(
                "replacementsolutions",
                "showSpecialIndustrySurfacesAsTargets",
                settings?.ShowSpecialIndustrySurfacesAsTargets ?? false));
            AddBinding(m_ShowModSurfacesAsSources = new ValueBinding<bool>(
                "replacementsolutions",
                "showModSurfacesAsSources",
                settings?.ShowModSurfacesAsSources ?? false));
            AddBinding(m_ShowRevertAllButton = new ValueBinding<bool>(
                "replacementsolutions",
                "showRevertAllButton",
                settings?.ShowRevertAllButton ?? false));
            AddBinding(m_ShowSurfaceBaseColorSettings = new ValueBinding<bool>(
                "replacementsolutions",
                "showSurfaceBaseColorSettings",
                settings?.ShowSurfaceBaseColorSettings ?? false));
            AddBinding(m_SurfacePickerX = new ValueBinding<int>("replacementsolutions", "surfacePickerX", settings?.SurfacePickerX ?? -1));
            AddBinding(m_SurfacePickerY = new ValueBinding<int>("replacementsolutions", "surfacePickerY", settings?.SurfacePickerY ?? -1));
            AddBinding(m_SurfacePickerWidth = new ValueBinding<int>("replacementsolutions", "surfacePickerWidth", settings?.SurfacePickerWidth ?? -1));
            AddBinding(m_SurfacePickerHeight = new ValueBinding<int>("replacementsolutions", "surfacePickerHeight", settings?.SurfacePickerHeight ?? -1));
            AddBinding(m_SurfacePickerOpen = new ValueBinding<bool>("replacementsolutions", "surfacePickerOpen", settings?.SurfacePickerOpen ?? false));
            AddBinding(m_SurfacePickerContext = new ValueBinding<string>("replacementsolutions", "surfacePickerContext", settings?.SurfacePickerContextJson ?? ""));
            AddBinding(m_SurfacePickerCollapsedGroups = new ValueBinding<string>(
                "replacementsolutions",
                "surfacePickerCollapsedGroups",
                settings?.SurfacePickerCollapsedGroupsJson ?? "{}"));
            AddBinding(m_SurfaceCatalog = new ValueBinding<string>("replacementsolutions", "surfaceCatalog", "[]"));
            AddBinding(m_AreaCatalog = new ValueBinding<string>("replacementsolutions", "areaCatalog", "[]"));
            AddBinding(m_RulesJson = new ValueBinding<string>("replacementsolutions", "rulesJson", settings?.RulesJson ?? "[]"));
            AddBinding(m_AreaRulesJson = new ValueBinding<string>("replacementsolutions", "areaRulesJson", settings?.AreaRulesJson ?? "[]"));
            LoadSurfaceScaleValues(settings?.SurfaceScalesJson);
            AddBinding(m_SurfaceScalesJson = new ValueBinding<string>(
                "replacementsolutions", "surfaceScalesJson", SerializeSurfaceScaleValues()));
            LoadSurfaceEdgeFadeValues(settings?.SurfaceEdgeFadesJson);
            AddBinding(m_SurfaceEdgeFadesJson = new ValueBinding<string>(
                "replacementsolutions", "surfaceEdgeFadesJson", SerializeSurfaceEdgeFadeValues()));
            LoadSurfaceEdgeFadeEndValues(settings?.SurfaceEdgeFadeEndsJson);
            AddBinding(m_SurfaceEdgeFadeEndsJson = new ValueBinding<string>(
                "replacementsolutions", "surfaceEdgeFadeEndsJson", SerializeSurfaceEdgeFadeEndValues()));
            LoadSurfaceEdgeNoiseValues(settings?.SurfaceEdgeNoisesJson);
            AddBinding(m_SurfaceEdgeNoisesJson = new ValueBinding<string>(
                "replacementsolutions", "surfaceEdgeNoisesJson", SerializeSurfaceEdgeNoiseValues()));
            LoadSurfaceEdgeNoiseScaleValues(settings?.SurfaceEdgeNoiseScalesJson);
            AddBinding(m_SurfaceEdgeNoiseScalesJson = new ValueBinding<string>(
                "replacementsolutions", "surfaceEdgeNoiseScalesJson", SerializeSurfaceEdgeNoiseScaleValues()));
            LoadSurfaceBaseColors(settings?.SurfaceBaseColorsJson);
            AddBinding(m_SurfaceBaseColorsJson = new ValueBinding<string>(
                "replacementsolutions", "surfaceBaseColorsJson", SerializeSurfaceBaseColors()));
            AddBinding(m_SurfaceScaleEditorOpen = new ValueBinding<bool>("replacementsolutions", "surfaceScaleEditorOpen", false));
            AddBinding(m_SurfaceScaleSurfaceId = new ValueBinding<string>("replacementsolutions", "surfaceScaleSurfaceId", ""));
            AddBinding(m_SurfaceScaleSurfaceName = new ValueBinding<string>("replacementsolutions", "surfaceScaleSurfaceName", ""));
            AddBinding(m_SurfaceScaleHundredths = new ValueBinding<int>("replacementsolutions", "surfaceScaleHundredths", 100));
            AddBinding(m_SurfaceScaleDefault = new ValueBinding<float>("replacementsolutions", "surfaceScaleDefault", 1f));
            AddBinding(m_SurfaceEdgeFadePercent = new ValueBinding<float>("replacementsolutions", "surfaceEdgeFadePercent", 0f));
            AddBinding(m_SurfaceEdgeFadeEndPercent = new ValueBinding<float>("replacementsolutions", "surfaceEdgeFadeEndPercent", 0f));
            AddBinding(m_SurfaceEdgeNoisePercent = new ValueBinding<float>("replacementsolutions", "surfaceEdgeNoisePercent", 0f));
            AddBinding(m_SurfaceEdgeNoiseScale = new ValueBinding<float>("replacementsolutions", "surfaceEdgeNoiseScale", 0.2f));
            AddBinding(m_SurfaceEdgeFadeDefault = new ValueBinding<float>("replacementsolutions", "surfaceEdgeFadeDefault", 0f));
            AddBinding(m_SurfaceEdgeNoiseDefault = new ValueBinding<float>("replacementsolutions", "surfaceEdgeNoiseDefault", 0f));
            AddBinding(m_SurfaceEdgeNoiseScaleDefault = new ValueBinding<float>("replacementsolutions", "surfaceEdgeNoiseScaleDefault", 0.2f));
            AddBinding(m_SurfaceBaseColorHue = new ValueBinding<float>("replacementsolutions", "surfaceBaseColorHue", 0f));
            AddBinding(m_SurfaceBaseColorSaturation = new ValueBinding<float>("replacementsolutions", "surfaceBaseColorSaturation", 0f));
            AddBinding(m_SurfaceBaseColorBrightness = new ValueBinding<float>("replacementsolutions", "surfaceBaseColorBrightness", 1f));
            AddBinding(m_SurfaceBaseColorAlpha = new ValueBinding<float>("replacementsolutions", "surfaceBaseColorAlpha", 1f));
            AddBinding(m_SurfaceScaleRevertVersion = new ValueBinding<int>("replacementsolutions", "surfaceScaleRevertVersion", 0));
            AddBinding(m_SurfaceScaleEditorX = new ValueBinding<int>("replacementsolutions", "surfaceScaleEditorX", settings?.SurfaceParametersX ?? -1));
            AddBinding(m_SurfaceScaleEditorY = new ValueBinding<int>("replacementsolutions", "surfaceScaleEditorY", settings?.SurfaceParametersY ?? -1));
            AddBinding(m_SurfaceScaleEditorOrigin = new ValueBinding<string>("replacementsolutions", "surfaceScaleEditorOrigin", "picker"));

            m_SurfaceQuery = GetEntityQuery(
                new EntityQueryDesc
                {
                    All = new[]
                    {
                        ComponentType.ReadOnly<PrefabData>(),
                        ComponentType.ReadOnly<SurfaceData>(),
                    },
                },
                new EntityQueryDesc
                {
                    All = new[]
                    {
                        ComponentType.ReadOnly<PrefabData>(),
                        ComponentType.ReadOnly<AreaData>(),
                    },
                });
            m_RoadPrefabQuery = GetEntityQuery(ComponentType.ReadOnly<PrefabData>(), ComponentType.ReadOnly<NetGeometryData>());
            m_SurfaceScaleInstancesQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<PrefabRef>(),
                    ComponentType.ReadWrite<Batch>(),
                },
                None = new[]
                {
                    ComponentType.ReadOnly<Temp>(),
                    ComponentType.ReadOnly<Deleted>(),
                },
            });
            AddBinding(new TriggerBinding("replacementsolutions", "toggleDialog", () =>
                ToggleModDialogs()));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "setFountainJetParameters", SetFountainJetParameters));
            AddBinding(new TriggerBinding("replacementsolutions", "logFountainJetParameters", LogFountainJetParameters));
            AddBinding(new TriggerBinding("replacementsolutions", "logFountainCameraDistance", LogFountainCameraDistance));
            AddBinding(new TriggerBinding("replacementsolutions", "toggleFountainJetDialog", ToggleFountainJetDialog));
            AddBinding(new TriggerBinding("replacementsolutions", "closeDialog", () => SetDialogOpen(false)));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "setDialogPosition", SetDialogPosition));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "setDialogSize", SetDialogSize));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "setFountainJetDialogPosition", SetFountainJetDialogPosition));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "setFountainJetDialogSize", SetFountainJetDialogSize));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "openSurfacePicker", OpenSurfacePicker));
            AddBinding(new TriggerBinding("replacementsolutions", "closeSurfacePicker", CloseSurfacePicker));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "openSurfaceScaleEditor", OpenSurfaceScaleEditor));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "setSurfaceScaleEditorPosition", SetSurfaceScaleEditorPosition));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "setSurfaceScalePreview", SetSurfaceScalePreview));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "setSurfaceEdgeFadePreview", SetSurfaceEdgeFadePreview));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "setSurfaceEdgeFadeEndPreview", SetSurfaceEdgeFadeEndPreview));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "setSurfaceEdgeNoisePreview", SetSurfaceEdgeNoisePreview));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "setSurfaceEdgeNoiseScalePreview", SetSurfaceEdgeNoiseScalePreview));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "setSurfaceBaseColorPreview", SetSurfaceBaseColorPreview));
            AddBinding(new TriggerBinding("replacementsolutions", "revertSurfaceScale", RevertSurfaceScale));
            AddBinding(new TriggerBinding("replacementsolutions", "applySurfaceScale", ApplySurfaceScale));
            AddBinding(new TriggerBinding("replacementsolutions", "cancelSurfaceScale", CancelSurfaceScale));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "saveRules", SetRulesJson));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "saveAreaRules", SetAreaRulesJson));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "replaceSurfaces", ReplaceSurfaces));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "replaceAreas", ReplaceAreas));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "setReplacementScope", SetReplacementScope));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "setActiveMainTab", SetActiveMainTab));
            AddBinding(new TriggerBinding<bool>("replacementsolutions", "setAlsoNewSurfaceBuildings", SetAlsoNewSurfaceBuildings));
            AddBinding(new TriggerBinding<bool>("replacementsolutions", "setAlsoNewIndustryAreas", SetAlsoNewIndustryAreas));
            AddBinding(new TriggerBinding("replacementsolutions", "revertAllSurfaces", RevertAllSurfaces));
            AddBinding(new TriggerBinding("replacementsolutions", "revertAllAreas", () => SurfaceReplacementSystem.QueueAreaRevertAll()));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "saveRoadRules", SetRoadRulesJson));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "openRoadPicker", OpenRoadPicker));
            AddBinding(new TriggerBinding("replacementsolutions", "closeRoadPicker", CloseRoadPicker));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "setRoadPickerPosition", SetRoadPickerPosition));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "setRoadPickerSize", SetRoadPickerSize));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "saveRoadPickerCollapsedGroups", SetRoadPickerCollapsedGroups));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "setRulesScrollY", SetRulesScrollY));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "replaceRoads", ReplaceRoads));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "revertRoadRule", RevertRoadRule));
            AddBinding(new TriggerBinding("replacementsolutions", "revertAllRoads", RevertAllRoads));
            AddBinding(new TriggerBinding<bool>("replacementsolutions", "setAlsoNewRoads", SetAlsoNewRoads));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "setSurfacePickerPosition", SetSurfacePickerPosition));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "setSurfacePickerSize", SetSurfacePickerSize));
            AddBinding(new TriggerBinding<string>("replacementsolutions", "saveSurfacePickerCollapsedGroups", SetSurfacePickerCollapsedGroups));
        }

        protected override void OnUpdate()
        {
            OnUpdateImpl();
        }

        private void OnUpdateImpl()
        {
            base.OnUpdate();
            ProcessRoadTextureGenerationTasks();
            // m_RoadReplacementPhase.Update(RoadReplacementSystem.GetDiagnosticPhase());

            // The catalog can be built at the main menu once surface prefabs and custom
            // textures are ready; only operations that touch live area batches wait for
            // the map to finish loading.
            GameManager gameManager = GameManager.instance;
            bool gameLoading = gameManager != null && gameManager.isGameLoading;
            bool mapReady = gameManager != null &&
                !gameLoading &&
                gameManager.shouldUpdateWorld &&
                (string.Equals(gameManager.gameMode.ToString(), "Game", StringComparison.Ordinal) ||
                 string.Equals(gameManager.gameMode.ToString(), "Editor", StringComparison.Ordinal));
            PrefabSystem prefabSystem = World.GetExistingSystemManaged<PrefabSystem>();
            bool prefabsReady = prefabSystem != null && !m_SurfaceQuery.IsEmptyIgnoreFilter;
            int catalogSurfacePrefabCount = prefabsReady ? m_SurfaceQuery.CalculateEntityCount() : 0;
            if (catalogSurfacePrefabCount != m_LastCatalogSurfacePrefabCount)
            {
                m_LastCatalogSurfacePrefabCount = catalogSurfacePrefabCount;
                m_CatalogSurfacePrefabStableFrames = 0;
                if (m_ModSurfaceNormalFixCompleted && !m_SurfaceCatalogBuildStarted)
                {
                    // Before the catalog snapshot, a changed prefab count can
                    // mean late mod surfaces arrived. Afterward, the catalog
                    // may add our own transparent helper prefab; that must not
                    // trigger a second normal-map scan.
                    m_ModSurfaceNormalFixCompleted = false;
                    m_ModSurfaceNormalFixFramesToWait = 0;
                }
            }
            else if (prefabsReady)
            {
                m_CatalogSurfacePrefabStableFrames++;
            }

            int catalogRoadPrefabCount = prefabSystem != null && !m_RoadPrefabQuery.IsEmptyIgnoreFilter
                ? m_RoadPrefabQuery.CalculateEntityCount()
                : 0;
            if (catalogRoadPrefabCount != m_LastCatalogRoadPrefabCount)
            {
                m_LastCatalogRoadPrefabCount = catalogRoadPrefabCount;
                m_CatalogRoadPrefabStableFrames = 0;
                // The road picker catalog only ever lists the base-game road
                // types (Road/Railway/Tram/Bicycle/Pedestrian) and captures a
                // Blit + ReadPixels + EncodeToPNG preview for every region.
                // Applying a rule creates our own runtime replacement road
                // prefabs, which changes this count; that must NOT re-arm the
                // catalog, or the whole preview capture re-runs on the main
                // thread ~120 frames later and freezes the game right after a
                // replacement. Build it once per session; keep retrying only
                // while it has never succeeded.
                if (!m_RoadCatalogBuildCompleted)
                    m_RoadCatalogBuildPending = true;
            }
            else if (catalogRoadPrefabCount > 0)
            {
                m_CatalogRoadPrefabStableFrames++;
            }
            if (!gameLoading && m_CatalogRoadPrefabStableFrames >= 120)
            {
                World.GetExistingSystemManaged<RoadReplacementSystem>()?
                    .PrepareRoadBuilderSerializationWhenMenuReady();
            }
            if (!m_CustomTextureScanStarted)
            {
                StartCustomTextureScan();
            }

            if (m_CustomTextureScanTask != null && m_CustomTextureScanTask.IsCompleted)
            {
                if (m_CustomTextureScanTask.Status == TaskStatus.RanToCompletion)
                {
                    m_CustomTextureSets = m_CustomTextureScanTask.Result;
                }
                else
                {
                    /* Mod.Log.Error(m_CustomTextureScanTask.Exception, "Custom surface texture scan failed"); */
                    m_CustomTextureSets = new List<CustomTextureSet>();
                }
                m_CustomTextureScanTask = null;
            }

            if (m_CustomTextureAssetDatabaseRegistrationTask != null && m_CustomTextureAssetDatabaseRegistrationTask.IsCompleted)
            {
                if (m_CustomTextureAssetDatabaseRegistrationTask.Status == TaskStatus.RanToCompletion)
                {
                    m_CustomTextureAssetDatabaseReady = true;
                }
                else
                {
                    m_CustomTextureAssetDatabaseFailed = true;
                    /* Mod.Log.Error(m_CustomTextureAssetDatabaseRegistrationTask.Exception, "Custom texture asset database registration failed"); */
                }
                m_CustomTextureAssetDatabaseRegistrationTask = null;
            }

            if (m_ModSurfaceNormalFixFramesToWait > 0)
            {
                m_ModSurfaceNormalFixFramesToWait--;
            }
            if (!gameLoading && prefabsReady && m_CatalogSurfacePrefabStableFrames >= 120)
            {
                TryFixIncorrectModSurfaceNormals(prefabSystem);
            }

            if (m_ModSurfaceNormalFixCompleted && m_ModSurfaceNormalFixFramesToWait == 0)
            {
                if (!gameLoading)
                    TryBuildRoadCatalogWhenReady(prefabSystem);
                if (prefabsReady && !m_SurfaceDefaultsCaptured)
                {
                    CaptureSurfaceDefaults(prefabSystem);
                    m_SurfaceDefaultsCaptured = true;
                }
                if (mapReady && prefabsReady)
                {
                    RestoreConfiguredSurfaceScales(prefabSystem);
                }
            }

            if (!m_SurfaceCatalogBuildStarted && prefabsReady && m_CustomTextureSets != null)
            {
                if (m_CustomTextureAssetDatabaseReady && !gameLoading)
                {
                    RegisterCustomTextures(prefabSystem, maxPerFrame: 16);
                }

                bool gameStarted = gameManager != null && !gameLoading;
                bool catalogReady = mapReady || m_CatalogSurfacePrefabStableFrames >= 120;
                if (m_ModSurfaceNormalFixCompleted && m_ModSurfaceNormalFixFramesToWait == 0 &&
                    (m_CustomTextureAssetDatabaseReady || m_CustomTextureAssetDatabaseFailed) &&
                    gameStarted && catalogReady && m_CustomTextureSetIndex >= m_CustomTextureSets.Count)
                {
                    StartSurfaceCatalogBuild();
                }
            }

            if (m_ModSurfaceNormalFixCompleted && m_ModSurfaceNormalFixFramesToWait == 0)
            {
                TryScheduleRoadTexturePreGeneration();
            }

            if (m_SurfaceCatalogBuildTask != null && m_SurfaceCatalogBuildTask.IsCompleted)
            {
                if (m_SurfaceCatalogBuildTask.Status == TaskStatus.RanToCompletion)
                {
                    if (m_SurfaceCatalogEntries != null)
                    {
                        m_SurfaceCatalogEntries.Sort((first, second) =>
                            string.Compare(first["name"], second["name"], StringComparison.CurrentCultureIgnoreCase));
                    }
                }
                else if (m_SurfaceCatalogBuildTask.IsFaulted)
                {
                    /* Mod.Log.Error(m_SurfaceCatalogBuildTask.Exception, "Surface catalog background processing failed"); */
                }

                m_SurfaceCatalogBuildTask = null;
            }

            if (m_AreaCatalogBuildTask != null && m_AreaCatalogBuildTask.IsCompleted)
            {
                if (m_AreaCatalogBuildTask.Status == TaskStatus.RanToCompletion)
                {
                    m_AreaCatalog.Update(m_AreaCatalogBuildTask.Result);
                    /* Mod.Log.InfoFormat("Special industry menu catalog cached: entries={0}", m_AreaCatalogIndustryCount); */
                }
                else if (m_AreaCatalogBuildTask.IsFaulted)
                {
                    /* Mod.Log.Error(m_AreaCatalogBuildTask.Exception, "Special industry menu catalog background processing failed"); */
                }

                m_AreaCatalogBuildTask = null;
            }

            UpdateSurfaceCatalogPreviews(maxPerFrame: 8);

            int fontSize = Mod.Settings?.DialogFontSize ?? 100;
            if (fontSize != m_LastDialogFontSize)
            {
                m_LastDialogFontSize = fontSize;
                m_DialogFontSize.Update(fontSize);
            }

            bool showInGameTargets = Mod.Settings?.ShowInGameSurfacesAsTargets ?? false;
            if (showInGameTargets != m_LastShowInGameSurfacesAsTargets)
            {
                m_LastShowInGameSurfacesAsTargets = showInGameTargets;
                m_ShowInGameSurfacesAsTargets.Update(showInGameTargets);
            }

            bool showSpecialIndustryTargets = Mod.Settings?.ShowSpecialIndustrySurfacesAsTargets ?? false;
            if (showSpecialIndustryTargets != m_LastShowSpecialIndustrySurfacesAsTargets)
            {
                m_LastShowSpecialIndustrySurfacesAsTargets = showSpecialIndustryTargets;
                m_ShowSpecialIndustrySurfacesAsTargets.Update(showSpecialIndustryTargets);
            }

            bool showModSources = Mod.Settings?.ShowModSurfacesAsSources ?? false;
            if (showModSources != m_LastShowModSurfacesAsSources)
            {
                m_LastShowModSurfacesAsSources = showModSources;
                m_ShowModSurfacesAsSources.Update(showModSources);
            }

            bool showRevertAllButton = Mod.Settings?.ShowRevertAllButton ?? false;
            if (showRevertAllButton != m_LastShowRevertAllButton)
            {
                m_LastShowRevertAllButton = showRevertAllButton;
                m_ShowRevertAllButton.Update(showRevertAllButton);
            }

            bool showSurfaceBaseColorSettings = Mod.Settings?.ShowSurfaceBaseColorSettings ?? false;
            if (showSurfaceBaseColorSettings != m_LastShowSurfaceBaseColorSettings)
            {
                m_LastShowSurfaceBaseColorSettings = showSurfaceBaseColorSettings;
                m_ShowSurfaceBaseColorSettings.Update(showSurfaceBaseColorSettings);
            }
        }

        private void TryBuildRoadCatalogWhenReady(PrefabSystem prefabSystem = null)
        {
            if (!m_RoadCatalogBuildPending || m_RoadCatalogBuildCompleted ||
                m_CatalogRoadPrefabStableFrames < 120)
                return;

            prefabSystem ??= World.GetExistingSystemManaged<PrefabSystem>();
            if (prefabSystem == null || m_RoadPrefabQuery.IsEmptyIgnoreFilter)
                return;

            string roadCatalog = BuildRoadCatalog(prefabSystem);
            if (!string.Equals(roadCatalog, m_LastRoadCatalog, StringComparison.Ordinal))
            {
                m_LastRoadCatalog = roadCatalog;
                m_RoadCatalog.Update(roadCatalog);
            }

            if (m_RoadCatalogBuildCompleted)
                m_RoadCatalogBuildPending = false;
        }

        private void SetDialogOpen(bool isOpen)
        {
            if (Mod.Settings == null)
            {
                return;
            }

            Mod.Settings.DialogOpen = isOpen;
            Mod.Settings.ApplyAndSave();
            m_DialogOpen.Update(isOpen);
        }

        private void SetFountainJetParameters(string json)
        {
            FountainJetConfiguration configuration;
            try
            {
                configuration = JsonUtility.FromJson<FountainJetConfiguration>(json);
            }
            catch (Exception exception)
            {
                Mod.Log.Error(exception, "Invalid Fountain Water Jet parameters.");
                return;
            }
            if (configuration == null)
                return;

            LargeFountainWaterVfxSystem.SetConfiguration(
                LargeFountainWaterVfxSystem.FountainJetProfileId, configuration);
            m_FountainJetParametersJson.Update(JsonUtility.ToJson(configuration));
        }

        private void ToggleFountainJetDialog()
        {
            bool open = !m_FountainJetDialogOpen.value;
            if (open && Mod.Settings?.DialogOpen == true)
                SetDialogOpen(false);
            m_FountainJetDialogOpen.Update(open);
        }

        private void LogFountainJetParameters()
        {
            FountainJetConfiguration configuration = LargeFountainWaterVfxSystem.GetConfiguration(
                LargeFountainWaterVfxSystem.FountainJetProfileId);
            World.GetExistingSystemManaged<LargeFountainWaterVfxSystem>()?.LogFountainJetConfiguration(configuration);
        }

        private void LogFountainCameraDistance()
        {
            World.GetExistingSystemManaged<LargeFountainWaterVfxSystem>()?.LogNearestFountainDistance();
        }

        private void ToggleModDialogs()
        {
            if (Mod.Settings == null)
            {
                return;
            }

            bool anyDialogOpen = Mod.Settings.DialogOpen || Mod.Settings.SurfacePickerOpen || Mod.Settings.RoadPickerOpen || m_SurfaceScaleEditorIsOpen;
            if (anyDialogOpen)
            {
                if (m_SurfaceScaleEditorIsOpen)
                {
                    CancelSurfaceScale();
                }

                if (Mod.Settings.RoadPickerOpen)
                {
                    CloseRoadPicker();
                }
                else
                {
                    m_RestorePickerOnNextToolbarOpen = Mod.Settings.SurfacePickerOpen;
                    CloseSurfacePicker();
                }
                SetDialogOpen(false);
                return;
            }

            SetDialogOpen(true);
            if (m_RestorePickerOnNextToolbarOpen)
            {
                m_RestorePickerOnNextToolbarOpen = false;
                OpenSurfacePicker(Mod.Settings.SurfacePickerContextJson);
            }
        }

        private void SetDialogPosition(string value)
        {
            string[] parts = value?.Split(',');
            if (parts == null || parts.Length != 2 ||
                !int.TryParse(parts[0], out int x) || !int.TryParse(parts[1], out int y) ||
                Mod.Settings == null)
            {
                return;
            }

            Mod.Settings.DialogX = x;
            Mod.Settings.DialogY = y;
            Mod.Settings.ApplyAndSave();
            m_DialogX.Update(x);
            m_DialogY.Update(y);
        }

        private void SetDialogSize(string value)
        {
            string[] parts = value?.Split(',');
            if (parts == null || parts.Length != 2 ||
                !int.TryParse(parts[0], out int width) || !int.TryParse(parts[1], out int height) ||
                Mod.Settings == null)
            {
                return;
            }

            int fontSize = System.Math.Max(100, System.Math.Min(Mod.Settings.DialogFontSize, 200));
            int minimumWidth = (int)System.Math.Ceiling(760d * fontSize / 100d);
            width = System.Math.Max(minimumWidth, System.Math.Min(width, 1600));
            height = System.Math.Max(200, System.Math.Min(height, 1200));
            Mod.Settings.DialogWidth = width;
            Mod.Settings.DialogHeight = height;
            Mod.Settings.ApplyAndSave();
            m_DialogWidth.Update(width);
            m_DialogHeight.Update(height);
        }

        private void SetFountainJetDialogPosition(string value)
        {
            string[] parts = value?.Split(',');
            if (parts == null || parts.Length != 2 ||
                !int.TryParse(parts[0], out int x) || !int.TryParse(parts[1], out int y) ||
                Mod.Settings == null)
                return;

            Mod.Settings.FountainJetDialogX = System.Math.Max(0, x);
            Mod.Settings.FountainJetDialogY = System.Math.Max(0, y);
            Mod.Settings.ApplyAndSave();
            m_FountainJetDialogX.Update(Mod.Settings.FountainJetDialogX);
            m_FountainJetDialogY.Update(Mod.Settings.FountainJetDialogY);
        }

        private void SetFountainJetDialogSize(string value)
        {
            string[] parts = value?.Split(',');
            if (parts == null || parts.Length != 2 ||
                !int.TryParse(parts[0], out int width) || !int.TryParse(parts[1], out int height) ||
                Mod.Settings == null)
                return;

            Mod.Settings.FountainJetDialogWidth = System.Math.Max(1, width);
            Mod.Settings.FountainJetDialogHeight = System.Math.Max(1, height);
            Mod.Settings.ApplyAndSave();
            m_FountainJetDialogWidth.Update(Mod.Settings.FountainJetDialogWidth);
            m_FountainJetDialogHeight.Update(Mod.Settings.FountainJetDialogHeight);
        }

        private void OpenSurfacePicker(string contextJson)
        {
            if (Mod.Settings != null)
            {
                Mod.Settings.SurfacePickerContextJson = contextJson ?? "";
                Mod.Settings.SurfacePickerOpen = true;
                Mod.Settings.RoadPickerOpen = false;
                Mod.Settings.ApplyAndSave();
            }
            m_RoadPickerOpen.Update(false);
            m_SurfacePickerContext.Update(contextJson ?? "");
            m_SurfacePickerOpen.Update(true);
        }

        private void SetRulesJson(string value)
        {
            if (Mod.Settings == null)
            {
                return;
            }

            string json = string.IsNullOrWhiteSpace(value) ? "[]" : value;
            Mod.Settings.RulesJson = json;
            Mod.Settings.ApplyAndSave();
            m_RulesJson.Update(json);
        }

        private void SetAreaRulesJson(string value)
        {
            if (Mod.Settings == null)
            {
                return;
            }

            string json = string.IsNullOrWhiteSpace(value) ? "[]" : value;
            Mod.Settings.AreaRulesJson = json;
            Mod.Settings.ApplyAndSave();
            m_AreaRulesJson.Update(json);
        }

        private void SetRoadRulesJson(string value)
        {
            if (Mod.Settings == null) return;
            string json = string.IsNullOrWhiteSpace(value) ? "[]" : value;
            string previousJson = Mod.Settings.RoadRulesJson ?? "[]";
            Mod.Settings.RoadRulesJson = json;
            Mod.Settings.ApplyAndSave();
            m_RoadRulesJson.Update(json);
            GenerateChangedRoadAreaTextures(previousJson, json);
        }

        private void OpenRoadPicker(string contextJson)
        {
            if (Mod.Settings != null)
            {
                Mod.Settings.RoadPickerContextJson = contextJson ?? "{}";
                Mod.Settings.RoadPickerOpen = true;
                Mod.Settings.ApplyAndSave();
            }
            m_RoadPickerContext.Update(contextJson ?? "{}");
            m_RoadPickerOpen.Update(true);
        }

        private void CloseRoadPicker()
        {
            if (Mod.Settings != null)
            {
                Mod.Settings.RoadPickerOpen = false;
                Mod.Settings.ApplyAndSave();
            }
            m_RoadPickerOpen.Update(false);
        }

        private void SetRoadPickerPosition(string value)
        {
            string[] parts = value?.Split(',');
            if (Mod.Settings == null || parts == null || parts.Length != 2 ||
                !int.TryParse(parts[0], out int x) || !int.TryParse(parts[1], out int y)) return;
            Mod.Settings.RoadPickerX = x;
            Mod.Settings.RoadPickerY = y;
            Mod.Settings.ApplyAndSave();
            m_RoadPickerX.Update(x);
            m_RoadPickerY.Update(y);
        }

        private void SetRoadPickerSize(string value)
        {
            string[] parts = value?.Split(',');
            if (Mod.Settings == null || parts == null || parts.Length != 2 ||
                !int.TryParse(parts[0], out int width) || !int.TryParse(parts[1], out int height)) return;
            width = Math.Max(520, Math.Min(width, 1800));
            height = Math.Max(360, Math.Min(height, 1300));
            Mod.Settings.RoadPickerWidth = width;
            Mod.Settings.RoadPickerHeight = height;
            Mod.Settings.ApplyAndSave();
            m_RoadPickerWidth.Update(width);
            m_RoadPickerHeight.Update(height);
        }

        private void SetRoadPickerCollapsedGroups(string value)
        {
            if (Mod.Settings == null) return;
            Mod.Settings.RoadPickerCollapsedGroupsJson = string.IsNullOrWhiteSpace(value) ? "{}" : value;
            Mod.Settings.ApplyAndSave();
            m_RoadPickerCollapsedGroups.Update(Mod.Settings.RoadPickerCollapsedGroupsJson);
        }

        private void SetRulesScrollY(string value)
        {
            if (Mod.Settings == null || !int.TryParse(value, out int scrollY) || scrollY < 0) return;
            if (Mod.Settings.RulesScrollY == scrollY) return;
            Mod.Settings.RulesScrollY = scrollY;
            Mod.Settings.ApplyAndSave();
            m_RulesScrollY.Update(scrollY);
        }

        private void ReplaceRoads(string requestedRuleId)
        {
            if (!int.TryParse(requestedRuleId, out int ruleId))
            {
                /* Mod.Log.WarnFormat("Road replacement button request has an invalid rule id: '{0}'", requestedRuleId); */;
                return;
            }

            bool hasGeneration = m_RoadTextureGenerationStates.TryGetValue(ruleId, out RoadTextureGenerationState generation);
            /* Mod.Log.InfoFormat(
                "Road replacement button request: requestedRuleId='{0}', ruleId={1}, hasTexturePreparation={2}, preparationStatus='{3}'",
                requestedRuleId,
                ruleId,
                hasGeneration,
                generation?.Task?.Status.ToString() ?? "<none>"); */;

            if (hasGeneration &&
                (generation.Task == null || !generation.Task.IsCompleted))
            {
                m_PendingRoadReplacementRules.Add(ruleId);
                /* Mod.Log.InfoFormat("Road replacement queued until texture preparation completes: ruleId='{0}'", ruleId); */;
                return;
            }
            if (generation != null && generation.Task != null && generation.Task.Status != TaskStatus.RanToCompletion)
            {
                /* Mod.Log.WarnFormat(
                    "Road replacement was not started because texture preparation failed or was cancelled: ruleId='{0}', status='{1}'",
                    ruleId,
                    generation.Task.Status); */;
                return;
            }

            RoadReplacementSystem.QueueReplacement(
                ruleId.ToString(), Mod.Settings?.RoadRulesJson ?? "[]");
        }

        private void RevertAllRoads()
        {
            RoadReplacementSystem.QueueRevertAll();
        }

        private void RevertRoadRule(string requestedRuleId)
        {
            if (!int.TryParse(requestedRuleId, out int ruleId))
            {
                /* Mod.Log.WarnFormat("Road revert button request has an invalid rule id: '{0}'", requestedRuleId); */;
                return;
            }
            RoadReplacementSystem.QueueRevertRule(ruleId);
        }

        private void SetAlsoNewRoads(bool value)
        {
            if (Mod.Settings == null) return;
            Mod.Settings.AlsoNewRoads = value;
            Mod.Settings.ApplyAndSave();
            m_AlsoNewRoads.Update(value);
        }

        private string BuildRoadCatalog(PrefabSystem prefabSystem)
        {
            Entity smallRoad = Entity.Null;
            Entity fourLaneRoad = Entity.Null;
            Entity gravelRoad = Entity.Null;
            Entity railway = Entity.Null;
            Entity tramTrack = Entity.Null;
            Entity bicyclePath = Entity.Null;
            Entity pedestrianPath = Entity.Null;
            Entity pedestrianStreet = Entity.Null;
            NetGeometryPrefab pavementPathIconPrefab = null;
            NetGeometryPrefab defaultGravelPrefab = null;
            NetGeometryPrefab defaultPedestrianStreetPrefab = null;
            TextureAsset defaultRoadAtlasTexture = null;
            TextureAsset defaultGravelTexture = null;
            TextureAsset defaultRutsTexture = null;
            TextureAsset defaultBicyclePathTexture = null;
            TextureAsset defaultTiledTexture = null;
            TextureAsset defaultTiledTransitionAtlasTexture = null;
            TextureAsset defaultGrassTexture = null;
            using (NativeArray<Entity> entities = m_RoadPrefabQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity entity in entities)
                {
                    if (!prefabSystem.TryGetPrefab<NetGeometryPrefab>(entity, out NetGeometryPrefab prefab) || prefab == null)
                        continue;
                    if (string.Equals(prefab.name, "Small Road", StringComparison.OrdinalIgnoreCase))
                        smallRoad = entity;
                    if (fourLaneRoad == Entity.Null && string.Equals(prefab.name, "Four-Lane Road", StringComparison.OrdinalIgnoreCase))
                        fourLaneRoad = entity;
                    else if (gravelRoad == Entity.Null && GeometryUsesRoadGravel(prefab))
                        gravelRoad = entity;
                    else if (railway == Entity.Null && GeometryUsesRailway(prefab))
                        railway = entity;
                    // Prefer the ordinary Tram Track menu prefab for the icon;
                    // one-way and double-track variants may also match.
                    if (GeometryUsesTramTrack(prefab) &&
                        (tramTrack == Entity.Null ||
                         string.Equals(prefab.name, "Tram Track", StringComparison.OrdinalIgnoreCase)))
                        tramTrack = entity;
                    // Prefer the ordinary two-way menu prefab for the icon;
                    // one-way bicycle paths may also match the name test.
                    if (GeometryUsesBicyclePath(prefab) &&
                        (bicyclePath == Entity.Null ||
                         string.Equals(prefab.name, "TwoWayBikePath", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(prefab.name, "Bicycle Path", StringComparison.OrdinalIgnoreCase)))
                        bicyclePath = entity;
                    // Prefer the exact vanilla menu prefab. Other tiled pedestrian
                    // variants, including one-way roads, may also match the texture test.
                    if (GeometryUsesPedestrianStreet(prefab) &&
                        (pedestrianStreet == Entity.Null ||
                         string.Equals(prefab.name, "Pedestrian Street", StringComparison.OrdinalIgnoreCase)))
                        pedestrianStreet = entity;
                    if (pedestrianPath == Entity.Null && GeometryUsesPedestrianPath(prefab))
                        pedestrianPath = entity;
                    if (pavementPathIconPrefab == null &&
                        string.Equals(prefab.name, "Pavement Path", StringComparison.OrdinalIgnoreCase))
                        pavementPathIconPrefab = prefab;

                }
            }

            if (gravelRoad != Entity.Null && prefabSystem.TryGetPrefab<NetGeometryPrefab>(gravelRoad,
                out NetGeometryPrefab gravelPrefab))
            {
                defaultGravelPrefab = gravelPrefab;
                TryFindStandaloneRoadTexture(defaultGravelPrefab, "GravelWorldspace_BaseColor_", out defaultGravelTexture);
                if (defaultGravelTexture == null)
                    TryFindStandaloneRoadTexture(defaultGravelPrefab, "GravelRoad_WorldspaceBaseColor_", out defaultGravelTexture);
                TryFindStandaloneRoadTexture(defaultGravelPrefab, "TiremarkConcrete_BaseColor", out defaultRutsTexture);
                if (defaultRutsTexture == null)
                    TryFindStandaloneRoadTexture(defaultGravelPrefab, "Dirt_WorldspaceBaseColor_", out defaultRutsTexture);
            }
            if (pedestrianStreet != Entity.Null && prefabSystem.TryGetPrefab<NetGeometryPrefab>(pedestrianStreet,
                out defaultPedestrianStreetPrefab))
            {
                if (defaultRoadAtlasTexture == null)
                {
                    m_RoadDefiningTextures.Clear();
                    TryFindRoadDefiningTextures(defaultPedestrianStreetPrefab,
                        new HashSet<NetSectionPrefab>(),
                        new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    m_RoadDefiningTextures.TryGetValue("_BaseColorMap", out defaultRoadAtlasTexture);
                }
                TryFindStandaloneRoadTexture(defaultPedestrianStreetPrefab, "TiledRoadWorldspace_BaseColor_",
                    out defaultTiledTexture);
                TryFindTiledTransitionAtlasTexture(defaultPedestrianStreetPrefab,
                    out defaultTiledTransitionAtlasTexture);
            }
            if (bicyclePath != Entity.Null && prefabSystem.TryGetPrefab<NetGeometryPrefab>(bicyclePath,
                out NetGeometryPrefab bicyclePathPrefab))
                TryFindBicyclePathTexture(bicyclePathPrefab, out defaultBicyclePathTexture);

            var entries = new List<Dictionary<string, string>>();
            if (smallRoad != Entity.Null && prefabSystem.TryGetPrefab<NetGeometryPrefab>(smallRoad, out NetGeometryPrefab smallRoadPrefab))
            {
                if (defaultRutsTexture == null)
                    TryFindStandaloneRoadTexture(smallRoadPrefab, "TiremarkConcrete_BaseColor", out defaultRutsTexture);
                m_RoadDefiningTextures.Clear();
                m_RoadAtlasDefiningTexture = null;
                m_RoadGrassDefiningTexture = null;
                m_RoadGrassPreviewTexture = null;
                TryFindRoadDefiningTextures(smallRoadPrefab, new HashSet<NetSectionPrefab>(),
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                if (m_RoadDefiningTextures.TryGetValue("_BaseColorMap", out TextureAsset smallRoadAtlasTexture))
                    defaultRoadAtlasTexture = smallRoadAtlasTexture;
                if (defaultRoadAtlasTexture == null && fourLaneRoad != Entity.Null &&
                    prefabSystem.TryGetPrefab<NetGeometryPrefab>(fourLaneRoad, out NetGeometryPrefab fourLaneRoadPrefab))
                {
                    m_RoadDefiningTextures.Clear();
                    TryFindRoadDefiningTextures(fourLaneRoadPrefab, new HashSet<NetSectionPrefab>(),
                        new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    m_RoadDefiningTextures.TryGetValue("_BaseColorMap", out defaultRoadAtlasTexture);
                }
                /* Mod.Log.InfoFormat(
                    "Road catalog RoadEU atlas source: asset='{0}', materialTexture='{1}', materialTextureSize={2}x{3}",
                    defaultRoadAtlasTexture?.name ?? "<none>",
                    m_RoadAtlasDefiningTexture?.name ?? "<none>",
                    m_RoadAtlasDefiningTexture?.width ?? 0,
                    m_RoadAtlasDefiningTexture?.height ?? 0); */;
                defaultGrassTexture = m_RoadGrassDefiningTexture;
                NetGeometryPrefab iconPrefab = null;
                if (fourLaneRoad != Entity.Null)
                    prefabSystem.TryGetPrefab<NetGeometryPrefab>(fourLaneRoad, out iconPrefab);
                entries.Add(BuildRoadCatalogEntry(smallRoadPrefab, RoadAtlasRegions.RoadEuCatalogId,
                    "Road", RoadAtlasRegions.SelectableRoadRegions(), iconPrefab,
                    fallbackGravelTexture: defaultGravelTexture,
                    fallbackRutsTexture: defaultRutsTexture,
                    fallbackTiledTexture: defaultTiledTexture,
                    fallbackGrassTexture: defaultGrassTexture,
                    fallbackBicyclePathTexture: defaultBicyclePathTexture,
                    fallbackRoadAtlasTexture: defaultRoadAtlasTexture));
            }
            if (railway != Entity.Null && prefabSystem.TryGetPrefab<NetGeometryPrefab>(railway, out NetGeometryPrefab railwayPrefab))
                entries.Add(BuildRoadCatalogEntry(railwayPrefab, RoadAtlasRegions.RailwayCatalogId,
                    "Railway", RoadAtlasRegions.Railway));
            if (tramTrack != Entity.Null && prefabSystem.TryGetPrefab<NetGeometryPrefab>(tramTrack, out NetGeometryPrefab tramTrackPrefab))
                entries.Add(BuildRoadCatalogEntry(tramTrackPrefab, RoadAtlasRegions.TramTrackCatalogId,
                    "Tram Tracks", RoadAtlasRegions.TramTrack));
            if (bicyclePath != Entity.Null && prefabSystem.TryGetPrefab<NetGeometryPrefab>(bicyclePath, out NetGeometryPrefab bicyclePathCatalogPrefab))
                entries.Add(BuildRoadCatalogEntry(bicyclePathCatalogPrefab, RoadAtlasRegions.BicyclePathCatalogId,
                    "Bicycle Path", RoadAtlasRegions.BicyclePath,
                    fallbackBicyclePathTexture: defaultBicyclePathTexture));
            if (pedestrianPath != Entity.Null && prefabSystem.TryGetPrefab<NetGeometryPrefab>(pedestrianPath, out NetGeometryPrefab pedestrianPathPrefab))
            {
                TextureAsset fallbackTiled = null;
                if (defaultPedestrianStreetPrefab != null)
                    TryFindStandaloneRoadTexture(defaultPedestrianStreetPrefab, "TiledRoadWorldspace_BaseColor_", out fallbackTiled);
                entries.Add(BuildRoadCatalogEntry(pedestrianPathPrefab, RoadAtlasRegions.PedestrianPathCatalogId,
                    "Pedestrian Path", RoadAtlasRegions.PedestrianPathRegions,
                    iconPrefab: pavementPathIconPrefab,
                    fallbackGravelTexture: defaultGravelTexture, fallbackTiledTexture: fallbackTiled,
                    fallbackGrassTexture: defaultGrassTexture,
                    fallbackBicyclePathTexture: defaultBicyclePathTexture,
                    fallbackRoadAtlasTexture: defaultRoadAtlasTexture));
            }
            if (pedestrianStreet != Entity.Null && prefabSystem.TryGetPrefab<NetGeometryPrefab>(pedestrianStreet, out NetGeometryPrefab pedestrianStreetPrefab))
                entries.Add(BuildRoadCatalogEntry(pedestrianStreetPrefab, RoadAtlasRegions.PedestrianStreetCatalogId,
                    "Pedestrian Street", RoadAtlasRegions.PedestrianStreetRegions,
                    fallbackTiledTexture: defaultTiledTexture,
                    fallbackGrassTexture: defaultGrassTexture,
                    fallbackRoadAtlasTexture: defaultRoadAtlasTexture,
                    fallbackTiledTransitionAtlasTexture: defaultTiledTransitionAtlasTexture));

            m_RoadCatalogBuildCompleted = entries.Count > 0;
            return JSON.Dump(entries);
        }

        private Dictionary<string, string> BuildRoadCatalogEntry(NetGeometryPrefab prefab, string catalogId,
            string displayName, IEnumerable<RoadAtlasRegion> regions, NetGeometryPrefab iconPrefab = null,
            TextureAsset fallbackGravelTexture = null, TextureAsset fallbackRutsTexture = null,
            TextureAsset fallbackTiledTexture = null,
            TextureAsset fallbackGrassTexture = null, TextureAsset fallbackRoadAtlasTexture = null,
            TextureAsset fallbackTiledTransitionAtlasTexture = null,
            TextureAsset fallbackBicyclePathTexture = null)
        {
            NetGeometryPrefab visualPrefab = iconPrefab ?? prefab;
            string icon = GetAssetIcon(visualPrefab);
            if (string.IsNullOrWhiteSpace(icon)) icon = ImageSystem.GetThumbnail(visualPrefab);
            m_RoadDefiningTextures.Clear();
            m_RoadGrassDefiningTexture = null;
            m_RoadGrassPreviewTexture = null;

            TextureAsset atlasDefiningTexture = null;
            TextureAsset definingTexture = null;
            bool usesRoadAtlas = catalogId == RoadAtlasRegions.RoadEuCatalogId ||
                catalogId == RoadAtlasRegions.PedestrianStreetCatalogId ||
                catalogId == RoadAtlasRegions.PedestrianPathCatalogId;
            if (usesRoadAtlas)
            {
                TryFindRoadDefiningTextures(prefab, new HashSet<NetSectionPrefab>(),
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                m_RoadDefiningTextures.TryGetValue("_BaseColorMap", out atlasDefiningTexture);
                atlasDefiningTexture = atlasDefiningTexture ?? fallbackRoadAtlasTexture;
                if (catalogId == RoadAtlasRegions.PedestrianPathCatalogId &&
                    fallbackRoadAtlasTexture != null)
                    atlasDefiningTexture = fallbackRoadAtlasTexture;
                if (catalogId == RoadAtlasRegions.RoadEuCatalogId)
                    definingTexture = atlasDefiningTexture;
                else if (catalogId == RoadAtlasRegions.PedestrianStreetCatalogId)
                    TryFindStandaloneRoadTexture(prefab, "TiledRoadWorldspace_BaseColor_", out definingTexture);
                else
                {
                    TryFindStandaloneRoadTexture(prefab, "PathwayPavementWorldspace_BaseColor_", out definingTexture);
                    if (definingTexture == null)
                        TryFindStandaloneRoadTexture(prefab, "PathwayTilesWorldspace_BaseColor_", out definingTexture);
                }
            }
            else
            {
                if (catalogId == RoadAtlasRegions.TramTrackCatalogId)
                {
                    TryFindStandaloneRoadTexture(prefab, "Asphalt_WorldspaceBaseColor_", out definingTexture);
                }
                else if (catalogId == RoadAtlasRegions.BicyclePathCatalogId)
                    TryFindBicyclePathTexture(prefab, out definingTexture);
                else
                {
                    string prefix = "TrainGravelWorldspace_BaseColor_";
                    TryFindStandaloneRoadTexture(prefab, prefix, out definingTexture);
                    if (definingTexture == null && catalogId == RoadAtlasRegions.RailwayCatalogId)
                        TryFindStandaloneRoadTexture(prefab, "Ballast_Tracks_BaseColor_", out definingTexture);
                }
            }

            var standaloneDefiningTextures = new Dictionary<string, TextureAsset>(StringComparer.Ordinal)
            {
                ["tallinn"] = definingTexture,
            };
            if (regions.Any(region => region.Id == "gravel"))
            {
                TryFindStandaloneRoadTexture(prefab, "GravelWorldspace_BaseColor_", out TextureAsset gravelTexture);
                if (gravelTexture == null)
                    TryFindStandaloneRoadTexture(prefab, "GravelRoad_WorldspaceBaseColor_", out gravelTexture);
                standaloneDefiningTextures["gravel"] = gravelTexture ?? fallbackGravelTexture;
            }
            if (regions.Any(region => region.Id == "ruts"))
            {
                TryFindStandaloneRoadTexture(prefab, "TiremarkConcrete_BaseColor", out TextureAsset rutsTexture);
                if (rutsTexture == null)
                    TryFindStandaloneRoadTexture(prefab, "Dirt_WorldspaceBaseColor_", out rutsTexture);
                standaloneDefiningTextures["ruts"] = rutsTexture ?? fallbackRutsTexture;
            }
            if (regions.Any(region => region.Id == "tiled"))
            {
                TryFindStandaloneRoadTexture(prefab, "TiledRoadWorldspace_BaseColor_", out TextureAsset tiledTexture);
                standaloneDefiningTextures["tiled"] = tiledTexture ?? fallbackTiledTexture;
            }
            if (regions.Any(region => region.Id == "tiled-median"))
            {
                TryFindStandaloneRoadTexture(prefab, "TiledRoadWorldspace_BaseColor_", out TextureAsset tiledMedianTexture);
                standaloneDefiningTextures["tiled-median"] = tiledMedianTexture ?? fallbackTiledTexture;
            }
            if (catalogId == RoadAtlasRegions.RailwayCatalogId)
                standaloneDefiningTextures["rail"] = definingTexture;
            if (catalogId == RoadAtlasRegions.TramTrackCatalogId)
                standaloneDefiningTextures["tram"] = definingTexture;
            if (regions.Any(region => region.Id == "bike"))
            {
                TryFindBicyclePathTexture(prefab, out TextureAsset bicycleTexture);
                standaloneDefiningTextures["bike"] = bicycleTexture ?? fallbackBicyclePathTexture;
            }

            var areaEntries = new List<Dictionary<string, string>>();
            var loadedTextures = new Dictionary<TextureAsset, Texture2D>();
            Texture atlasTexture = m_RoadAtlasDefiningTexture;
            Texture2D grassTexture = null;
            bool loadedGrass = false;
            try
            {
                foreach (TextureAsset textureAsset in standaloneDefiningTextures.Values
                    .Concat(new[] { atlasDefiningTexture, fallbackTiledTransitionAtlasTexture })
                    .Where(texture => texture != null)
                    .Distinct())
                {
                    Texture2D texture = textureAsset.Load<Texture2D>(0, TextureAsset.KeepOnCPU.Object);
                    if (texture != null) loadedTextures[textureAsset] = texture;
                }
                if (atlasDefiningTexture != null)
                {
                    if (loadedTextures.TryGetValue(atlasDefiningTexture, out Texture2D loadedAtlasTexture))
                        atlasTexture = loadedAtlasTexture;
                }
                /* Mod.Log.InfoFormat(
                    "Road catalog atlas preview source: catalog='{0}', asset='{1}', directTexture='{2}', selected='{3}', size={4}x{5}",
                    catalogId,
                    atlasDefiningTexture?.name ?? "<none>",
                    m_RoadAtlasDefiningTexture?.name ?? "<none>",
                    atlasTexture?.name ?? "<none>",
                    atlasTexture?.width ?? 0,
                    atlasTexture?.height ?? 0); */;
                Texture2D tiledTransitionAtlasTexture = null;
                if (fallbackTiledTransitionAtlasTexture != null)
                    loadedTextures.TryGetValue(fallbackTiledTransitionAtlasTexture, out tiledTransitionAtlasTexture);
                if (usesRoadAtlas &&
                    (m_RoadGrassDefiningTexture ?? fallbackGrassTexture) != null)
                {
                    TextureAsset grassDefiningTexture = m_RoadGrassDefiningTexture ?? fallbackGrassTexture;
                    grassTexture = grassDefiningTexture.Load<Texture2D>(0, TextureAsset.KeepOnCPU.Object);
                    loadedGrass = grassTexture != null;
                }
                Texture grassPreviewSource = grassTexture ?? m_RoadGrassPreviewTexture ?? FindLoadedRoadGrassTexture();
                foreach (RoadAtlasRegion region in regions)
                {
                    bool isTiledTransitionRegion = region.Id == "tiled-transition-roadway" ||
                        region.Id == "tiled-transition-median-end";
                    Texture previewSource = region.Id == "grass" ? grassPreviewSource :
                        isTiledTransitionRegion ? tiledTransitionAtlasTexture :
                        region.IsStandaloneMaterialRegion
                            ? (standaloneDefiningTextures.TryGetValue(region.Id, out TextureAsset standaloneAsset) &&
                                standaloneAsset != null && loadedTextures.TryGetValue(standaloneAsset, out Texture2D standaloneTexture)
                                    ? standaloneTexture : null)
                            : atlasTexture;
                    Texture atlasPreviewSource = isTiledTransitionRegion ? tiledTransitionAtlasTexture :
                        region.IsStandaloneMaterialRegion ? previewSource : atlasTexture;
                    if (catalogId == RoadAtlasRegions.PedestrianPathCatalogId &&
                        region.Id == "inner-curb" && fallbackRoadAtlasTexture != null &&
                        loadedTextures.TryGetValue(fallbackRoadAtlasTexture, out Texture2D curbAtlasTexture))
                        atlasPreviewSource = curbAtlasTexture;
                    string thumbnail = region.IsStandaloneMaterialRegion && !isTiledTransitionRegion
                        ? CaptureRoadTexturePreview(previewSource, 128, region.Id == "ruts" ? 520 : 0)
                        : atlasPreviewSource == null ? "Media/Placeholder.svg" : CaptureRoadRegionPreview(atlasPreviewSource, region, 128);
                    string tooltipThumbnail = region.IsStandaloneMaterialRegion && !isTiledTransitionRegion
                        ? CaptureRoadTexturePreview(previewSource, 384, region.Id == "ruts" ? 520 : 0)
                        : atlasPreviewSource == null ? "Media/Placeholder.svg" : CaptureRoadRegionPreview(atlasPreviewSource, region, 384, cropToMaximumSquare: true);
                    /* Mod.Log.InfoFormat(
                        "Road catalog region preview: catalog='{0}', region='{1}', standalone={2}, previewSource='{3}', atlasSource='{4}', thumbnail='{5}', tooltip='{6}'",
                        catalogId,
                        region.Id,
                        region.IsStandaloneMaterialRegion,
                        previewSource?.name ?? "<none>",
                        atlasPreviewSource?.name ?? "<none>",
                        string.IsNullOrEmpty(thumbnail) ? "<empty>" : thumbnail.StartsWith("Media/Placeholder", StringComparison.Ordinal) ? "<placeholder>" : "<data>",
                        string.IsNullOrEmpty(tooltipThumbnail) ? "<empty>" : tooltipThumbnail.StartsWith("Media/Placeholder", StringComparison.Ordinal) ? "<placeholder>" : "<data>"); */;
                    areaEntries.Add(new Dictionary<string, string>
                    {
                        ["id"] = region.Id,
                        // On the road (highway) catalog the median area is shown as
                        // "Median End"; the pedestrian catalog keeps "Median".
                        ["name"] = catalogId == RoadAtlasRegions.RoadEuCatalogId && region.Id == "median"
                            ? "Median End"
                            : region.Name,
                        ["x"] = region.X.ToString(),
                        ["y"] = region.Y.ToString(),
                        ["width"] = region.Width.ToString(),
                        ["height"] = (atlasPreviewSource == null ? region.Height : region.GetHeight(atlasPreviewSource.height)).ToString(),
                        ["scaleMode"] = region.ScaleMode.ToString(),
                        ["thumbnail"] = thumbnail ?? "Media/Placeholder.svg",
                        ["tooltipThumbnail"] = tooltipThumbnail ?? thumbnail ?? "Media/Placeholder.svg",
                    });
                }
            }
            catch (Exception)
            {
                /* Mod.Log.Warn(exception, "Could not create road texture previews") */;
            }
            finally
            {
                foreach (TextureAsset textureAsset in loadedTextures.Keys)
                    textureAsset.Unload();
                if (loadedGrass)
                    (m_RoadGrassDefiningTexture ?? fallbackGrassTexture)?.Unload();
            }

            return new Dictionary<string, string>
            {
                ["id"] = catalogId,
                ["name"] = displayName,
                ["thumbnail"] = string.IsNullOrWhiteSpace(icon) ? "Media/Placeholder.svg" : icon,
                // Keep all road types in one small picker group. The type
                // grouping is used by the Roads rules list, not this picker.
                ["group"] = "Roads",
                ["roadType"] = displayName,
                ["areasJson"] = JSON.Dump(areaEntries),
            };
        }

        private bool TryFindTiledTransitionAtlasTexture(NetGeometryPrefab geometry, out TextureAsset texture)
        {
            texture = null;
            if (geometry?.m_Sections == null) return false;
            var visitedSections = new HashSet<NetSectionPrefab>();
            var visitedPieces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (NetSectionInfo section in geometry.m_Sections)
                if (section?.m_Section != null && TryFindTiledTransitionAtlasTexture(
                    section.m_Section, visitedSections, visitedPieces, ref texture))
                    return true;
            return texture != null;
        }

        private bool TryFindTiledTransitionAtlasTexture(NetSectionPrefab section,
            HashSet<NetSectionPrefab> visitedSections, HashSet<string> visitedPieces, ref TextureAsset texture)
        {
            if (section == null || !visitedSections.Add(section)) return false;
            foreach (NetSubSectionInfo subsection in section.m_SubSections ?? Array.Empty<NetSubSectionInfo>())
                if (subsection?.m_Section != null && TryFindTiledTransitionAtlasTexture(
                    subsection.m_Section, visitedSections, visitedPieces, ref texture))
                    return true;

            foreach (NetPieceInfo pieceInfo in section.m_Pieces ?? Array.Empty<NetPieceInfo>())
            {
                NetPiecePrefab piece = pieceInfo?.m_Piece;
                if (piece == null || !visitedPieces.Add(piece.GetPrefabID().ToString()) ||
                    !piece.TryGet<NetPieceCrosswalk>(out NetPieceCrosswalk crosswalk) ||
                    !(crosswalk.m_Lane is NetLaneGeometryPrefab lane)) continue;

                foreach (NetLaneMeshInfo meshInfo in lane.m_Meshes ?? Array.Empty<NetLaneMeshInfo>())
                {
                    RenderPrefab mesh = meshInfo?.m_Mesh;
                    foreach (SurfaceAsset surface in mesh?.surfaceAssets ?? Array.Empty<SurfaceAsset>())
                    {
                        if (surface == null) continue;
                        bool keepRegisteredVTDataLoaded = false;
                        bool loaded = false;
                        try
                        {
                            keepRegisteredVTDataLoaded = SurfaceAssetPropertyLifetime.LoadForRead(surface);
                            loaded = true;
                            if (surface.textures != null &&
                                surface.textures.TryGetValue("_BaseColorMap", out TextureAsset color) &&
                                color != null && color.name.StartsWith(RoadAtlasRegions.RoadTransitionBaseColorPrefix,
                                    StringComparison.OrdinalIgnoreCase))
                            {
                                texture = color;
                                /* Mod.Log.InfoFormat("Pedestrian Street transition atlas resolved: piece='{0}', lane='{1}', mesh='{2}', surface='{3}', texture='{4}'",
                                    piece.name, lane.name, mesh?.name ?? "<null>", surface.name, color.name); */
                                return true;
                            }
                        }
                        catch (Exception)
                        {
                            // A missing optional preview texture should not prevent the road catalog from loading.
                        }
                        finally
                        {
                            SurfaceAssetPropertyLifetime.ReleaseAfterRead(surface, loaded, keepRegisteredVTDataLoaded);
                        }
                    }
                }
            }
            return false;
        }

        private bool TryFindStandaloneRoadTexture(NetGeometryPrefab geometry, string colorPrefix,
            out TextureAsset definingTexture)
        {
            definingTexture = null;
            var visitedSections = new HashSet<NetSectionPrefab>();
            var visitedPieces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return TryFindStandaloneRoadTexture(geometry, colorPrefix, visitedSections, visitedPieces, ref definingTexture);
        }

        private bool TryFindStandaloneRoadTexture(NetGeometryPrefab geometry, string colorPrefix,
            HashSet<NetSectionPrefab> visitedSections, HashSet<string> visitedPieces,
            ref TextureAsset definingTexture)
        {
            if (geometry?.m_Sections == null) return false;
            foreach (NetSectionInfo sectionInfo in geometry.m_Sections)
                if (sectionInfo?.m_Section != null)
                    TryFindStandaloneRoadTexture(sectionInfo.m_Section, colorPrefix, visitedSections, visitedPieces,
                        ref definingTexture);
            return definingTexture != null;
        }

        private bool TryFindStandaloneRoadTexture(NetSectionPrefab section, string colorPrefix,
            HashSet<NetSectionPrefab> visitedSections, HashSet<string> visitedPieces,
            ref TextureAsset definingTexture)
        {
            if (section == null || !visitedSections.Add(section)) return definingTexture != null;
            foreach (NetSubSectionInfo subSection in section.m_SubSections ?? Array.Empty<NetSubSectionInfo>())
                if (subSection?.m_Section != null)
                    TryFindStandaloneRoadTexture(subSection.m_Section, colorPrefix, visitedSections, visitedPieces,
                        ref definingTexture);
            foreach (NetPieceInfo pieceInfo in section.m_Pieces ?? Array.Empty<NetPieceInfo>())
            {
                NetPiecePrefab piece = pieceInfo?.m_Piece;
                if (piece == null || !visitedPieces.Add(piece.GetPrefabID().ToString())) continue;
                foreach (SurfaceAsset surface in piece.surfaceAssets ?? Array.Empty<SurfaceAsset>())
                {
                    if (surface == null) continue;
                    bool keepRegisteredVTDataLoaded = false;
                    bool loaded = false;
                    try
                    {
                        keepRegisteredVTDataLoaded = SurfaceAssetPropertyLifetime.LoadForRead(surface);
                        loaded = true;
                        if (surface.textures != null)
                        {
                            if (surface.textures.TryGetValue("_WorldspaceAlbedo", out TextureAsset worldspaceTexture) &&
                                worldspaceTexture != null && worldspaceTexture.name.StartsWith(colorPrefix, StringComparison.OrdinalIgnoreCase))
                                definingTexture = worldspaceTexture;
                            else if (surface.textures.TryGetValue("_BaseColorMap", out TextureAsset baseColorTexture) &&
                                baseColorTexture != null && baseColorTexture.name.StartsWith(colorPrefix, StringComparison.OrdinalIgnoreCase))
                                definingTexture = baseColorTexture;
                        }
                    }
                    finally
                    {
                        SurfaceAssetPropertyLifetime.ReleaseAfterRead(surface, loaded, keepRegisteredVTDataLoaded);
                    }
                    if (definingTexture != null) return true;
                }

                if (piece.TryGet<NetPieceLanes>(out NetPieceLanes pieceLanes))
                {
                    foreach (NetLaneInfo laneInfo in pieceLanes.m_Lanes ?? Array.Empty<NetLaneInfo>())
                        if (laneInfo?.m_Lane is NetLaneGeometryPrefab lane &&
                            TryFindStandaloneRoadTexture(lane, colorPrefix,
                                new HashSet<NetLaneGeometryPrefab>(), ref definingTexture))
                            return true;
                }
                if (piece.TryGet<NetPieceCrosswalk>(out NetPieceCrosswalk crosswalk) &&
                    crosswalk.m_Lane is NetLaneGeometryPrefab crosswalkLane &&
                    TryFindStandaloneRoadTexture(crosswalkLane, colorPrefix,
                        new HashSet<NetLaneGeometryPrefab>(), ref definingTexture))
                    return true;
            }
            return definingTexture != null;
        }

        private bool TryFindStandaloneRoadTexture(NetLaneGeometryPrefab lane, string colorPrefix,
            HashSet<NetLaneGeometryPrefab> visitedLanes, ref TextureAsset definingTexture)
        {
            if (lane == null || !visitedLanes.Add(lane)) return definingTexture != null;
            foreach (NetLaneMeshInfo meshInfo in lane.m_Meshes ?? Array.Empty<NetLaneMeshInfo>())
            {
                foreach (SurfaceAsset surface in meshInfo?.m_Mesh?.surfaceAssets ?? Array.Empty<SurfaceAsset>())
                {
                    if (surface == null) continue;
                    bool keepRegisteredVTDataLoaded = false;
                    bool loaded = false;
                    try
                    {
                        keepRegisteredVTDataLoaded = SurfaceAssetPropertyLifetime.LoadForRead(surface);
                        loaded = true;
                        if (surface.textures != null)
                        {
                            if (surface.textures.TryGetValue("_WorldspaceAlbedo", out TextureAsset worldspaceTexture) &&
                                worldspaceTexture != null && worldspaceTexture.name.StartsWith(colorPrefix, StringComparison.OrdinalIgnoreCase))
                                definingTexture = worldspaceTexture;
                            else if (surface.textures.TryGetValue("_BaseColorMap", out TextureAsset baseColorTexture) &&
                                baseColorTexture != null && baseColorTexture.name.StartsWith(colorPrefix, StringComparison.OrdinalIgnoreCase))
                                definingTexture = baseColorTexture;
                        }
                    }
                    finally
                    {
                        SurfaceAssetPropertyLifetime.ReleaseAfterRead(surface, loaded, keepRegisteredVTDataLoaded);
                    }
                    if (definingTexture != null) return true;
                }
            }
            if (lane.TryGet<AuxiliaryLanes>(out AuxiliaryLanes auxiliary))
                foreach (AuxiliaryLaneInfo info in auxiliary.m_AuxiliaryLanes ?? Array.Empty<AuxiliaryLaneInfo>())
                    if (info?.m_Lane is NetLaneGeometryPrefab child &&
                        TryFindStandaloneRoadTexture(child, colorPrefix, visitedLanes, ref definingTexture))
                        return true;
            if (lane.TryGet<Game.Prefabs.SecondaryLane>(out Game.Prefabs.SecondaryLane secondary))
            {
                foreach (SecondaryLaneInfo info in secondary.m_LeftLanes ?? Array.Empty<SecondaryLaneInfo>())
                    if (info?.m_Lane is NetLaneGeometryPrefab child &&
                        TryFindStandaloneRoadTexture(child, colorPrefix, visitedLanes, ref definingTexture))
                        return true;
                foreach (SecondaryLaneInfo info in secondary.m_RightLanes ?? Array.Empty<SecondaryLaneInfo>())
                    if (info?.m_Lane is NetLaneGeometryPrefab child &&
                        TryFindStandaloneRoadTexture(child, colorPrefix, visitedLanes, ref definingTexture))
                        return true;
                foreach (SecondaryLaneInfo2 info in secondary.m_CrossingLanes ?? Array.Empty<SecondaryLaneInfo2>())
                    if (info?.m_Lane is NetLaneGeometryPrefab child &&
                        TryFindStandaloneRoadTexture(child, colorPrefix, visitedLanes, ref definingTexture))
                        return true;
            }
            return definingTexture != null;
        }

        private bool TryFindBicyclePathTexture(NetGeometryPrefab geometry, out TextureAsset definingTexture)
        {
            definingTexture = null;
            var visitedSections = new HashSet<NetSectionPrefab>();
            var visitedPieces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visitedLanes = new HashSet<NetLaneGeometryPrefab>();
            foreach (NetSectionInfo sectionInfo in geometry?.m_Sections ?? Array.Empty<NetSectionInfo>())
                if (sectionInfo?.m_Section != null && TryFindBicyclePathTexture(
                    sectionInfo.m_Section, visitedSections, visitedPieces, visitedLanes, ref definingTexture))
                    return true;
            return definingTexture != null;
        }

        private bool TryFindBicyclePathTexture(NetSectionPrefab section,
            HashSet<NetSectionPrefab> visitedSections, HashSet<string> visitedPieces,
            HashSet<NetLaneGeometryPrefab> visitedLanes, ref TextureAsset definingTexture)
        {
            if (section == null || !visitedSections.Add(section)) return false;
            foreach (NetSubSectionInfo subSection in section.m_SubSections ?? Array.Empty<NetSubSectionInfo>())
                if (subSection?.m_Section != null && TryFindBicyclePathTexture(
                    subSection.m_Section, visitedSections, visitedPieces, visitedLanes, ref definingTexture))
                    return true;

            foreach (NetPieceInfo pieceInfo in section.m_Pieces ?? Array.Empty<NetPieceInfo>())
            {
                NetPiecePrefab piece = pieceInfo?.m_Piece;
                if (piece == null || !visitedPieces.Add(piece.GetPrefabID().ToString())) continue;
                if (TryFindBicyclePathTexture(piece.surfaceAssets, ref definingTexture)) return true;
                if (piece.TryGet<NetPieceLanes>(out NetPieceLanes pieceLanes))
                    foreach (NetLaneInfo laneInfo in pieceLanes.m_Lanes ?? Array.Empty<NetLaneInfo>())
                        if (laneInfo?.m_Lane is NetLaneGeometryPrefab lane && TryFindBicyclePathTexture(
                            lane, visitedLanes, ref definingTexture)) return true;
                if (piece.TryGet<NetPieceCrosswalk>(out NetPieceCrosswalk crosswalk) &&
                    crosswalk.m_Lane is NetLaneGeometryPrefab crosswalkLane && TryFindBicyclePathTexture(
                        crosswalkLane, visitedLanes, ref definingTexture)) return true;
            }
            return definingTexture != null;
        }

        private bool TryFindBicyclePathTexture(NetLaneGeometryPrefab lane,
            HashSet<NetLaneGeometryPrefab> visitedLanes, ref TextureAsset definingTexture)
        {
            if (lane == null || !visitedLanes.Add(lane)) return false;
            foreach (NetLaneMeshInfo meshInfo in lane.m_Meshes ?? Array.Empty<NetLaneMeshInfo>())
                if (TryFindBicyclePathTexture(meshInfo?.m_Mesh?.surfaceAssets, ref definingTexture)) return true;

            if (lane.TryGet<AuxiliaryLanes>(out AuxiliaryLanes auxiliary))
                foreach (AuxiliaryLaneInfo info in auxiliary.m_AuxiliaryLanes ?? Array.Empty<AuxiliaryLaneInfo>())
                    if (info?.m_Lane is NetLaneGeometryPrefab child && TryFindBicyclePathTexture(
                        child, visitedLanes, ref definingTexture)) return true;
            if (lane.TryGet<SecondaryLane>(out SecondaryLane secondary))
            {
                foreach (SecondaryLaneInfo info in secondary.m_LeftLanes ?? Array.Empty<SecondaryLaneInfo>())
                    if (info?.m_Lane is NetLaneGeometryPrefab child && TryFindBicyclePathTexture(
                        child, visitedLanes, ref definingTexture)) return true;
                foreach (SecondaryLaneInfo info in secondary.m_RightLanes ?? Array.Empty<SecondaryLaneInfo>())
                    if (info?.m_Lane is NetLaneGeometryPrefab child && TryFindBicyclePathTexture(
                        child, visitedLanes, ref definingTexture)) return true;
                foreach (SecondaryLaneInfo2 info in secondary.m_CrossingLanes ?? Array.Empty<SecondaryLaneInfo2>())
                    if (info?.m_Lane is NetLaneGeometryPrefab child && TryFindBicyclePathTexture(
                        child, visitedLanes, ref definingTexture)) return true;
            }
            return definingTexture != null;
        }

        private static bool TryFindBicyclePathTexture(IEnumerable<SurfaceAsset> surfaces,
            ref TextureAsset definingTexture)
        {
            foreach (SurfaceAsset surface in surfaces ?? Array.Empty<SurfaceAsset>())
            {
                if (surface == null) continue;
                bool keepRegisteredVTDataLoaded = false;
                bool loaded = false;
                try
                {
                    keepRegisteredVTDataLoaded = SurfaceAssetPropertyLifetime.LoadForRead(surface);
                    loaded = true;
                    Material template = surface.GetTemplateMaterial();
                    bool namedBicycleSurface = RoadPrefabPurpose.IsBicyclePathSurfaceName(surface.name) ||
                        RoadPrefabPurpose.IsBicyclePathSurfaceName(template?.name);
                    bool hasBicycleColor = (surface.textures ?? new Dictionary<string, TextureAsset>())
                        .Values.Any(texture => texture != null &&
                            (RoadAtlasRegions.BicyclePathColorTexturePrefixes.Any(prefix =>
                                texture.name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
                             RoadPrefabPurpose.IsBicyclePathTextureName(texture.name, "basecolor") ||
                             RoadPrefabPurpose.IsBicyclePathTextureName(texture.name, "albedo")));
                    if (!namedBicycleSurface && !hasBicycleColor) continue;
                    if (surface.textures != null &&
                        surface.textures.TryGetValue("_BaseColorMap", out TextureAsset bikeBaseColor) &&
                        bikeBaseColor != null && bikeBaseColor.name.StartsWith("BikeConcrete_BaseColor", StringComparison.OrdinalIgnoreCase))
                        definingTexture = bikeBaseColor;
                    else if (surface.textures != null &&
                        surface.textures.TryGetValue("_WorldspaceAlbedo", out TextureAsset worldspace) &&
                        worldspace != null)
                        definingTexture = worldspace;
                    else if (surface.textures != null &&
                        surface.textures.TryGetValue("_BaseColorMap", out TextureAsset baseColor) &&
                        baseColor != null)
                        definingTexture = baseColor;
                    if (definingTexture != null) return true;
                }
                finally
                {
                    SurfaceAssetPropertyLifetime.ReleaseAfterRead(surface, loaded, keepRegisteredVTDataLoaded);
                }
            }
            return definingTexture != null;
        }

        private bool GeometryUsesRoadGravel(NetGeometryPrefab geometry)
        {
            string name = geometry?.name ?? string.Empty;
            bool isDefaultGravelRoad = name.IndexOf("Gravel Road", StringComparison.OrdinalIgnoreCase) >= 0;
            return !RoadPrefabPurpose.IsPathway(geometry) && (RoadPrefabPurpose.IsGravel(geometry) || isDefaultGravelRoad) &&
                (GeometryUsesStandaloneRoadTexture(geometry, "GravelWorldspace_BaseColor_", "Gravel_BaseColor_") ||
                 GeometryUsesStandaloneRoadTexture(geometry, "GravelRoad_WorldspaceBaseColor_", "GravelRoad_BaseColor_"));
        }

        private bool GeometryUsesRailway(NetGeometryPrefab geometry)
        {
            return !RoadPrefabPurpose.IsTramTrack(geometry) &&
                (GeometryUsesStandaloneRoadTexture(geometry, "TrainGravelWorldspace_BaseColor_", "TrainSubwayTrack_BaseColor_") ||
                 GeometryUsesStandaloneRoadTexture(geometry, "Ballast_Tracks_BaseColor_", "TrainSubwayTrack_BaseColor_"));
        }

        private bool GeometryUsesTramTrack(NetGeometryPrefab geometry)
        {
            return RoadPrefabPurpose.IsTramTrack(geometry) ||
                RoadAtlasRegions.TramTrackColorTexturePrefixes.Any(prefix =>
                    GeometryUsesStandaloneRoadTexture(geometry, prefix, prefix));
        }

        private bool GeometryUsesBicyclePath(NetGeometryPrefab geometry)
        {
            return RoadPrefabPurpose.IsBicyclePath(geometry);
        }

        private bool GeometryUsesPedestrianPath(NetGeometryPrefab geometry)
        {
            return !RoadPrefabPurpose.IsBicyclePath(geometry) &&
                (RoadPrefabPurpose.IsPathway(geometry) ||
                ((GeometryUsesStandaloneRoadTexture(geometry, "PathwayPavementWorldspace_BaseColor_", "PathwayPavement3_BaseColor_") ||
                  GeometryUsesStandaloneRoadTexture(geometry, "PathwayTilesWorldspace_BaseColor_", "PathwayTilesWorldspace_BaseColor_") ) &&
                    !GeometryUsesRoadEu(geometry)));
        }

        private bool GeometryUsesPedestrianStreet(NetGeometryPrefab geometry)
        {
            bool hasTiledSurface = GeometryUsesStandaloneRoadTexture(geometry, "TiledRoadWorldspace_BaseColor_", RoadAtlasRegions.TiledRoadBaseColorPrefix);
            return (RoadPrefabPurpose.IsTiled(geometry) || IsNamedPedestrianStreet(geometry)) &&
                (hasTiledSurface || GeometryUsesRoadEu(geometry));
        }

        private static bool IsNamedPedestrianStreet(NetGeometryPrefab geometry)
        {
            string name = geometry?.name ?? string.Empty;
            return name.IndexOf("Pedestrian Street", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Pavement Street", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private bool GeometryUsesRoadEu(NetGeometryPrefab geometry)
        {
            if (IsNamedPedestrianStreet(geometry) || RoadPrefabPurpose.IsBicyclePath(geometry) ||
                RoadPrefabPurpose.IsPathway(geometry) ||
                RoadPrefabPurpose.IsTiled(geometry)) return false;
            if (geometry is RoadPrefab) return true;
            return GeometryUsesStandaloneRoadTexture(geometry, "RoadEUWorldspace_BaseColor_", RoadAtlasRegions.RoadEuBaseColorPrefix);
        }

        private bool GeometryUsesStandaloneRoadTexture(NetGeometryPrefab geometry, string worldspacePrefix,
            string atlasPrefix)
        {
            if (geometry?.m_Sections == null) return false;
            var visitedSections = new HashSet<NetSectionPrefab>();
            var visitedPieces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return GeometryUsesStandaloneRoadTexture(geometry, worldspacePrefix, atlasPrefix, visitedSections, visitedPieces);
        }

        private bool GeometryUsesStandaloneRoadTexture(NetGeometryPrefab geometry, string worldspacePrefix,
            string atlasPrefix, HashSet<NetSectionPrefab> visitedSections, HashSet<string> visitedPieces)
        {
            foreach (NetSectionInfo sectionInfo in geometry.m_Sections ?? Array.Empty<NetSectionInfo>())
                if (sectionInfo?.m_Section != null &&
                    GeometryUsesStandaloneRoadTexture(sectionInfo.m_Section, worldspacePrefix, atlasPrefix,
                        visitedSections, visitedPieces)) return true;
            return false;
        }

        private bool GeometryUsesStandaloneRoadTexture(NetSectionPrefab section, string worldspacePrefix,
            string atlasPrefix, HashSet<NetSectionPrefab> visitedSections, HashSet<string> visitedPieces)
        {
            if (section == null || !visitedSections.Add(section)) return false;
            foreach (NetSubSectionInfo subSection in section.m_SubSections ?? Array.Empty<NetSubSectionInfo>())
                if (subSection?.m_Section != null &&
                    GeometryUsesStandaloneRoadTexture(subSection.m_Section, worldspacePrefix, atlasPrefix,
                        visitedSections, visitedPieces)) return true;
            foreach (NetPieceInfo pieceInfo in section.m_Pieces ?? Array.Empty<NetPieceInfo>())
            {
                NetPiecePrefab piece = pieceInfo?.m_Piece;
                if (piece == null || !visitedPieces.Add(piece.GetPrefabID().ToString())) continue;
                foreach (SurfaceAsset surface in piece.surfaceAssets ?? Array.Empty<SurfaceAsset>())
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

        private bool TryFindRoadDefiningTextures(NetGeometryPrefab geometry, HashSet<NetSectionPrefab> visitedSections, HashSet<string> visitedPieces)
        {
            if (geometry?.m_Sections == null) return false;
            foreach (NetSectionInfo sectionInfo in geometry.m_Sections)
                if (sectionInfo?.m_Section != null)
                    TryFindRoadDefiningTextures(sectionInfo.m_Section, visitedSections, visitedPieces);
            return m_RoadDefiningTextures.ContainsKey("_BaseColorMap");
        }

        private bool TryFindRoadDefiningTextures(NetSectionPrefab section, HashSet<NetSectionPrefab> visitedSections, HashSet<string> visitedPieces)
        {
            if (section == null || !visitedSections.Add(section)) return false;
            if (section.m_SubSections != null)
                foreach (NetSubSectionInfo subSection in section.m_SubSections)
                    if (subSection?.m_Section != null)
                        TryFindRoadDefiningTextures(subSection.m_Section, visitedSections, visitedPieces);
            if (section.m_Pieces != null)
            foreach (NetPieceInfo pieceInfo in section.m_Pieces)
            {
                NetPiecePrefab piece = pieceInfo?.m_Piece;
                if (piece == null || !visitedPieces.Add(piece.GetPrefabID().ToString()) || piece.surfaceAssets == null) continue;
                foreach (SurfaceAsset surface in piece.surfaceAssets)
                {
                    if (surface == null) continue;
                    bool keepRegisteredVTDataLoaded = false;
                    bool loaded = false;
                    try
                    {
                        keepRegisteredVTDataLoaded = SurfaceAssetPropertyLifetime.LoadForRead(surface);
                        loaded = true;
                        Material template = surface.GetTemplateMaterial();
                        if (template != null && template.HasProperty("_BaseColorMap"))
                        {
                            Texture materialTexture = template.GetTexture("_BaseColorMap");
                            if (materialTexture != null && materialTexture.name.StartsWith(
                                RoadAtlasRegions.RoadEuBaseColorPrefix, StringComparison.OrdinalIgnoreCase))
                                m_RoadAtlasDefiningTexture = materialTexture;
                        }
                        bool grassNamed = IsGrassNamedForCatalog(piece.name) || IsGrassNamedForCatalog(surface.name) ||
                            IsGrassNamedForCatalog(template?.name);
                        if (grassNamed && template != null && template.HasProperty("_WorldspaceAlbedo"))
                            m_RoadGrassPreviewTexture = template.GetTexture("_WorldspaceAlbedo");
                        foreach (KeyValuePair<string, TextureAsset> texture in surface.textures ??
                            new Dictionary<string, TextureAsset>(StringComparer.Ordinal))
                        {
                            if (texture.Value == null) continue;
                            if (grassNamed && string.Equals(texture.Key, "_WorldspaceAlbedo", StringComparison.Ordinal))
                                m_RoadGrassDefiningTexture = texture.Value;
                            RoadAtlasTextureLayer layer = RoadAtlasRegions.RoadEuTextureLayers.FirstOrDefault(candidate =>
                                string.Equals(candidate.MaterialProperty, texture.Key, StringComparison.Ordinal) &&
                                texture.Value.name.StartsWith(candidate.TextureAssetPrefix, StringComparison.Ordinal));
                            if (layer == null) continue;
                            m_RoadDefiningTextures[texture.Key] = texture.Value;
                        }
                    }
                    finally
                    {
                        SurfaceAssetPropertyLifetime.ReleaseAfterRead(surface, loaded, keepRegisteredVTDataLoaded);
                    }
                }
            }
            return m_RoadDefiningTextures.ContainsKey("_BaseColorMap");
        }

        private static bool IsGrassNamedForCatalog(string name)
        {
            return !string.IsNullOrWhiteSpace(name) &&
                (name.IndexOf("grass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 name.IndexOf("lawn", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 name.IndexOf("turf", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static Texture FindLoadedRoadGrassTexture()
        {
            foreach (Material material in Resources.FindObjectsOfTypeAll<Material>())
            {
                if (material == null || material.shader == null ||
                    !string.Equals(material.shader.name, "BH/NetCompositionMeshLitShader", StringComparison.Ordinal))
                    continue;
                string name = material.name ?? string.Empty;
                if (name.StartsWith("Batch (", StringComparison.Ordinal) && name.EndsWith(")", StringComparison.Ordinal))
                    name = name.Substring(7, name.Length - 8);
                if (!name.StartsWith("RoadGrass", StringComparison.OrdinalIgnoreCase) ||
                    !material.HasProperty("_WorldspaceAlbedo")) continue;
                Texture texture = material.GetTexture("_WorldspaceAlbedo");
                if (texture != null) return texture;
            }
            return null;
        }

        private static string CaptureRoadRegionPreview(Texture source, RoadAtlasRegion region, int size, bool cropToMaximumSquare = false)
        {
            if (source == null)
            {
                /* Mod.Log.WarnFormat("Could not crop a road atlas region preview: region='{0}', source='<none>'",
                    region?.Id ?? "<none>"); */;
                return null;
            }
            int height = region.GetHeight(source.height);
            int maximumCropSide = Math.Min(region.Width, height);
            int cropSide = cropToMaximumSquare ? maximumCropSide : Math.Min(size, maximumCropSide);
            if (cropSide <= 0) return null;
            RenderTexture target = null;
            Texture2D readback = null;
            RenderTexture previous = RenderTexture.active;
            try
            {
                target = RenderTexture.GetTemporary(size, size, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                Vector2 scale = new Vector2((float)cropSide / source.width, (float)cropSide / source.height);
                Vector2 offset = new Vector2((float)region.X / source.width, 1f - (float)(region.Y + cropSide) / source.height);
                Graphics.Blit(source, target, scale, offset);
                RenderTexture.active = target;
                readback = new Texture2D(size, size, TextureFormat.RGBA32, false, false);
                readback.ReadPixels(new Rect(0, 0, size, size), 0, 0, false);
                readback.Apply(false, false);
                return "data:image/png;base64," + Convert.ToBase64String(readback.EncodeToPNG());
            }
            catch (Exception /* exception */)
            {
                /* Mod.Log.WarnFormat(
                    "Could not crop a road atlas region preview: region='{0}', source='{1}', sourceSize={2}x{3}, regionRect={4},{5} {6}x{7}, error='{8}'",
                    region?.Id ?? "<none>", source.name, source.width, source.height,
                    region?.X ?? 0, region?.Y ?? 0, region?.Width ?? 0, region?.Height ?? 0,
                    exception.Message); */;
                return null;
            }
            finally
            {
                RenderTexture.active = previous;
                if (readback != null) UnityEngine.Object.Destroy(readback);
                if (target != null) RenderTexture.ReleaseTemporary(target);
            }
        }

        private static string CaptureRoadTexturePreview(Texture source, int size, int requestedCropSide)
        {
            if (source == null || source.width <= 0 || source.height <= 0 || size <= 0)
                return "Media/Placeholder.svg";
            int cropSide = Math.Min(source.width, source.height);
            if (requestedCropSide > 0) cropSide = Math.Min(cropSide, requestedCropSide);
            RenderTexture target = null;
            Texture2D readback = null;
            RenderTexture previous = RenderTexture.active;
            try
            {
                target = RenderTexture.GetTemporary(size, size, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                Vector2 scale = new Vector2((float)cropSide / source.width, (float)cropSide / source.height);
                Vector2 offset = new Vector2(0f, 1f - (float)cropSide / source.height);
                Graphics.Blit(source, target, scale, offset);
                RenderTexture.active = target;
                readback = new Texture2D(size, size, TextureFormat.RGBA32, false, false);
                readback.ReadPixels(new Rect(0, 0, size, size), 0, 0, false);
                readback.Apply(false, false);
                return "data:image/png;base64," + Convert.ToBase64String(readback.EncodeToPNG());
            }
            catch (Exception)
            {
                return "Media/Placeholder.svg";
            }
            finally
            {
                RenderTexture.active = previous;
                if (readback != null) UnityEngine.Object.Destroy(readback);
                if (target != null) RenderTexture.ReleaseTemporary(target);
            }
        }

        private void ReplaceSurfaces(string requestedRuleId)
        {
            if (Mod.Settings == null)
            {
                return;
            }

            SurfaceReplacementSystem.QueueReplacement(requestedRuleId, Mod.Settings.RulesJson);
        }

        private void ReplaceAreas(string requestedRuleId)
        {
            if (Mod.Settings == null)
            {
                return;
            }

            SurfaceReplacementSystem.QueueAreaReplacement(requestedRuleId, Mod.Settings.AreaRulesJson);
        }

        private void SetReplacementScope(string value)
        {
            if (Mod.Settings == null ||
                (value != "assets" && value != "hand-drawn-surfaces" && value != "all"))
            {
                return;
            }

            Mod.Settings.ReplacementScope = value;
            Mod.Settings.ApplyAndSave();
            m_ReplacementScope.Update(value);
        }

        private void SetActiveMainTab(string value)
        {
            if (Mod.Settings == null || (value != "surfaces" && value != "areas" && value != "roads"))
            {
                return;
            }

            Mod.Settings.ActiveMainTab = value;
            Mod.Settings.ApplyAndSave();
            m_ActiveMainTab.Update(value);
        }

        private void SetAlsoNewSurfaceBuildings(bool value)
        {
            if (Mod.Settings == null)
            {
                return;
            }

            Mod.Settings.AlsoNewSurfaceBuildings = value;
            Mod.Settings.ApplyAndSave();
            m_AlsoNewSurfaceBuildings.Update(value);
        }

        private void SetAlsoNewIndustryAreas(bool value)
        {
            if (Mod.Settings == null)
            {
                return;
            }

            Mod.Settings.AlsoNewIndustryAreas = value;
            Mod.Settings.ApplyAndSave();
            m_AlsoNewIndustryAreas.Update(value);
        }

        private void RevertAllSurfaces()
        {
            SurfaceReplacementSystem.QueueRevertAll();
        }

        private void CloseSurfacePicker()
        {
            if (Mod.Settings != null)
            {
                Mod.Settings.SurfacePickerOpen = false;
                Mod.Settings.ApplyAndSave();
            }
            m_SurfacePickerOpen.Update(false);
        }


    }
}
