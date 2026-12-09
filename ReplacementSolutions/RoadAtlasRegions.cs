using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.IO.AssetDatabase;
using Game.Net;
using Game.Prefabs;
using UnityEngine;

namespace AutomaticTextureReplacer
{
    internal enum RoadAtlasScaleMode
    {
        FitRegionWidth,
        SurfacePrefab,
    }

    internal sealed class RoadAtlasRegion
    {
        public string Id { get; }
        public string Name { get; }
        public int X { get; }
        public int Y { get; }
        public int Width { get; }
        public int Height { get; }
        public bool UsesFullTextureHeight { get; }
        public RoadAtlasScaleMode ScaleMode { get; }
        public int BleedLeft { get; }
        public int BleedRight { get; }
        public int BleedTop { get; }
        public int BleedBottom { get; }
        public string ColorTextureProperty { get; }
        public string NormalTextureProperty { get; }
        public string MaskTextureProperty { get; }
        public bool IsStandaloneMaterialRegion { get; }

        public RoadAtlasRegion(string id, string name, int x, int y, int width, int height = 0,
            bool usesFullTextureHeight = false, RoadAtlasScaleMode scaleMode = RoadAtlasScaleMode.SurfacePrefab,
            int bleedLeft = 0, int bleedRight = 0, int bleedTop = 0, int bleedBottom = 0,
            string colorTextureProperty = "_BaseColorMap", string normalTextureProperty = "_NormalMap",
            string maskTextureProperty = "_MaskMap", bool isStandaloneMaterialRegion = false)
        {
            Id = id;
            Name = name;
            X = x;
            Y = y;
            Width = width;
            Height = height;
            UsesFullTextureHeight = usesFullTextureHeight;
            ScaleMode = scaleMode;
            BleedLeft = bleedLeft;
            BleedRight = bleedRight;
            BleedTop = bleedTop;
            BleedBottom = bleedBottom;
            ColorTextureProperty = colorTextureProperty;
            NormalTextureProperty = normalTextureProperty;
            MaskTextureProperty = maskTextureProperty;
            IsStandaloneMaterialRegion = isStandaloneMaterialRegion;
        }

        public int GetHeight(int textureHeight) => UsesFullTextureHeight ? textureHeight : Height;
        public int AtlasLeft => X - BleedLeft;
        public int AtlasRight => X + Width + BleedRight;

        public string GetDestinationProperty(string sourceProperty)
        {
            if (sourceProperty == "_BaseColorMap") return ColorTextureProperty;
            if (sourceProperty == "_NormalMap") return NormalTextureProperty;
            if (sourceProperty == "_MaskMap") return MaskTextureProperty;
            return sourceProperty;
        }
    }

    internal sealed class RoadAtlasTextureLayer
    {
        public string MaterialProperty { get; }
        public string TextureAssetPrefix { get; }
        public bool IsSrgb { get; }
        public RoadAtlasTextureLayer(string materialProperty, string textureAssetPrefix, bool isSrgb)
        {
            MaterialProperty = materialProperty;
            TextureAssetPrefix = textureAssetPrefix;
            IsSrgb = isSrgb;
        }
    }

    internal sealed class RoadSurfaceMaterialParameters
    {
        public readonly Dictionary<string, float> Floats = new Dictionary<string, float>(StringComparer.Ordinal);
        public readonly Dictionary<string, Vector4> Vectors = new Dictionary<string, Vector4>(StringComparer.Ordinal);
        public readonly Dictionary<string, Color> Colors = new Dictionary<string, Color>(StringComparer.Ordinal);
        public readonly Dictionary<string, Vector2> TextureScales = new Dictionary<string, Vector2>(StringComparer.Ordinal);
        public float DefaultTextureUvScale = 1f;
        public float TextureUvScale = 1f;
    }

    internal static class RoadAtlasRegions
    {
        public const int AtlasWidth = 2048;
        public const int AtlasHeight = 4096;
        public const int TiledRoadAtlasWidth = 1024;
        public const int TiledRoadTransitionAtlasWidth = 512;
        public const string RoadEuCatalogId = "RoadAreaSet:RoadEU";
        public const string RailwayCatalogId = "RoadAreaSet:Railway";
        public const string TramTrackCatalogId = "RoadAreaSet:TramTrack";
        public const string BicyclePathCatalogId = "RoadAreaSet:BicyclePath";
        public const string PedestrianPathCatalogId = "RoadAreaSet:PedestrianPath";
        public const string PedestrianStreetCatalogId = "RoadAreaSet:PedestrianStreet";
        public const string RoadEuBaseColorPrefix = "RoadEU_BaseColor_";
        public const string RoadEuNormalPrefix = "RoadEU_Normal_";
        public const string RoadEuMaskPrefix = "RoadEU_MaskMap_";
        public const string TiledRoadBaseColorPrefix = "TiledRoad_BaseColor_";
        public const string TiledRoadNormalPrefix = "TiledRoad_Normal_";
        public const string TiledRoadMaskPrefix = "TiledRoad_MaskMap_";
        public const string RoadTransitionBaseColorPrefix = "RoadTransition_BaseColor_";
        public const string RoadTransitionNormalPrefix = "RoadTransition_Normal_";
        public const string RoadTransitionMaskPrefix = "RoadTransition_MaskMap_";
        // The updated game stores the sidewalk, curb and median appearance in
        // one shared ConcreteSidewalk map that reuses the RoadEU atlas UV
        // layout. These prefixes identify that shared atlas so it can be
        // composed per-region instead of tiled with the sidewalk source.
        public const string ConcreteSidewalkBaseColorPrefix = "ConcreteSidewalk_BaseColor";
        public const string ConcreteSidewalkNormalPrefix = "ConcreteSidewalk_Normal";
        public const string ConcreteSidewalkMaskPrefix = "ConcreteSidewalk_MaskMap";
        public const string DefiningTexturePrefix = RoadEuBaseColorPrefix;

        // Small Road inventory: include only TextureAssets whose names begin with RoadEU_.
        public static readonly IReadOnlyList<RoadAtlasTextureLayer> RoadEuTextureLayers = new List<RoadAtlasTextureLayer>
        {
            new RoadAtlasTextureLayer("_BaseColorMap", RoadEuBaseColorPrefix, true),
            new RoadAtlasTextureLayer("_NormalMap", RoadEuNormalPrefix, false),
            new RoadAtlasTextureLayer("_MaskMap", RoadEuMaskPrefix, false),
        };

        public static readonly IReadOnlyList<RoadAtlasRegion> RoadEu = new List<RoadAtlasRegion>
        {
            new RoadAtlasRegion("roadway", "Roadway", 0, 0, 546, usesFullTextureHeight: true,
                scaleMode: RoadAtlasScaleMode.FitRegionWidth,
                colorTextureProperty: "_WorldspaceAlbedo", normalTextureProperty: "_WorldspaceNormalMap",
                maskTextureProperty: "_WorldspaceMaskMap"),
            new RoadAtlasRegion("sidewalk", "Sidewalk", 635, 0, 884, usesFullTextureHeight: true,
                scaleMode: RoadAtlasScaleMode.FitRegionWidth),
            // Grass is not a RoadEU atlas strip. It is a separate network
            // material, identified by the RoadGrass source material and using
            // the same worldspace slots as the roadway.
            new RoadAtlasRegion("grass", "Grass", 0, 0, 1, 1,
                colorTextureProperty: "_WorldspaceAlbedo", normalTextureProperty: "_WorldspaceNormalMap",
                maskTextureProperty: "_WorldspaceMaskMap", isStandaloneMaterialRegion: true),
            new RoadAtlasRegion("inner-curb", "Curb", 575, 0, 33, usesFullTextureHeight: true,
                bleedLeft: 29, bleedRight: 27),
            new RoadAtlasRegion("outer-curb", "Outer curb", 1551, 0, 27, usesFullTextureHeight: true,
                bleedLeft: 33, bleedRight: 38),
            new RoadAtlasRegion("median", "Median", 1664, 63, 83, 448,
                bleedLeft: 48, bleedRight: 76, bleedTop: 59, bleedBottom: 385),
            new RoadAtlasRegion("gravel", "Gravel", 0, 0, 1, 1,
                colorTextureProperty: "_WorldspaceAlbedo", normalTextureProperty: "_WorldspaceNormalMap",
                maskTextureProperty: "_WorldspaceMaskMap", isStandaloneMaterialRegion: true),
            new RoadAtlasRegion("ruts", "Ruts", 0, 0, 1, 1,
                colorTextureProperty: "_BaseColorMap", normalTextureProperty: "_NormalMap",
                maskTextureProperty: "_MaskMap", isStandaloneMaterialRegion: true),
        };

        public static readonly IReadOnlyList<RoadAtlasRegion> Railway = new List<RoadAtlasRegion>
        {
            new RoadAtlasRegion("rail", "Railway", 0, 0, 1, 1,
                colorTextureProperty: "_WorldspaceAlbedo", normalTextureProperty: "_WorldspaceNormalMap",
                maskTextureProperty: "_WorldspaceMaskMap", isStandaloneMaterialRegion: true),
        };

        public static readonly IReadOnlyList<RoadAtlasRegion> TramTrack = new List<RoadAtlasRegion>
        {
            new RoadAtlasRegion("tram", "Tram Tracks", 0, 0, 1, 1,
                colorTextureProperty: "_WorldspaceAlbedo", normalTextureProperty: "_WorldspaceNormalMap",
                maskTextureProperty: "_WorldspaceMaskMap", isStandaloneMaterialRegion: true),
        };

        public static readonly IReadOnlyList<RoadAtlasRegion> BicyclePath = new List<RoadAtlasRegion>
        {
            new RoadAtlasRegion("bike", "Bicycle Path", 0, 0, 1, 1,
                colorTextureProperty: "_WorldspaceAlbedo", normalTextureProperty: "_WorldspaceNormalMap",
                maskTextureProperty: "_WorldspaceMaskMap", isStandaloneMaterialRegion: true),
        };

        // Current game builds identify the bicycle surface by its material
        // name, but retain the known map-prefix variants for direct asset
        // lookup when the material metadata is not available.
        public static readonly IReadOnlyList<string> BicyclePathColorTexturePrefixes = new[]
        {
            "BikeConcrete_WorldspaceBaseColor_",
            "BikeConcrete_BaseColor",
            "BikePathWorldspace_BaseColor_",
            "BikePathWorldspaceBaseColor_",
            "BikePath_BaseColor_",
            "BikeLaneWorldspace_BaseColor_",
            "BikeLaneWorldspaceBaseColor_",
            "BikeLane_BaseColor_",
            "BicyclePathWorldspace_BaseColor_",
            "BicyclePathWorldspaceBaseColor_",
            "BicyclePath_BaseColor_",
            "BicycleLaneWorldspace_BaseColor_",
            "BicycleLaneWorldspaceBaseColor_",
            "BicycleLane_BaseColor_",
        };

        public static readonly IReadOnlyList<string> BicyclePathNormalTexturePrefixes = new[]
        {
            "BikeConcrete_WorldspaceNormal_",
            "BikeConcrete_Normal",
            "BikePathWorldspace_Normal_",
            "BikePathWorldspaceNormal_",
            "BikePath_Normal_",
            "BikeLaneWorldspace_Normal_",
            "BikeLaneWorldspaceNormal_",
            "BikeLane_Normal_",
            "BicyclePathWorldspace_Normal_",
            "BicyclePathWorldspaceNormal_",
            "BicyclePath_Normal_",
            "BicycleLaneWorldspace_Normal_",
            "BicycleLaneWorldspaceNormal_",
            "BicycleLane_Normal_",
        };

        // Known tram-track map prefixes. The generic name checks in the
        // replacement system cover current asset variants as well.
        public static readonly IReadOnlyList<string> TramTrackColorTexturePrefixes = new[]
        {
            "TramTrackWorldspace_BaseColor_",
            "TramTrackWorldspaceBaseColor_",
            "TramTrack_WorldspaceBaseColor_",
            "TramTrack_BaseColor_",
            "TramTracksWorldspace_BaseColor_",
            "TramTracks_BaseColor_",
            "TramRailWorldspace_BaseColor_",
            "TramRailWorldspaceBaseColor_",
            "TramRail_BaseColor_",
            "TramWorldspace_BaseColor_",
            "TramwayWorldspace_BaseColor_",
            "TramRoadWorldspaceBaseColor_",
            "TramRoad_BaseColor_",
        };

        public static readonly IReadOnlyList<string> TramTrackNormalTexturePrefixes = new[]
        {
            "TramTrackWorldspace_Normal_",
            "TramTrackWorldspaceNormal_",
            "TramTrack_WorldspaceNormal_",
            "TramTrack_Normal_",
            "TramTracksWorldspace_Normal_",
            "TramTracks_Normal_",
            "TramRailWorldspace_Normal_",
            "TramRailWorldspaceNormal_",
            "TramRail_Normal_",
            "TramWorldspace_Normal_",
            "TramwayWorldspace_Normal_",
            "TramRoadWorldspaceNormal_",
            "TramRoad_Normal_",
        };

        // Pedestrian paths use the PathwayPavement/Tallinn material and can
        // also contain the same standalone gravel and tiled-road materials.
        public static readonly IReadOnlyList<RoadAtlasRegion> TallinnSurface = new List<RoadAtlasRegion>
        {
            new RoadAtlasRegion("tallinn", "Squares", 0, 0, 1, 1,
                colorTextureProperty: "_WorldspaceAlbedo", normalTextureProperty: "_WorldspaceNormalMap",
                maskTextureProperty: "_WorldspaceMaskMap", isStandaloneMaterialRegion: true),
        };

        public static readonly IReadOnlyList<RoadAtlasRegion> TiledRoad = new List<RoadAtlasRegion>
        {
            new RoadAtlasRegion("tiled", "Tiled", 0, 0, 1, 1,
                colorTextureProperty: "_WorldspaceAlbedo", normalTextureProperty: "_WorldspaceNormalMap",
                maskTextureProperty: "_WorldspaceMaskMap", isStandaloneMaterialRegion: true),
        };

        public static readonly IReadOnlyList<RoadAtlasRegion> TiledMedian = new List<RoadAtlasRegion>
        {
            new RoadAtlasRegion("tiled-median", "Tiled Median", 0, 0, 1, 1,
                colorTextureProperty: "_WorldspaceAlbedo", normalTextureProperty: "_WorldspaceNormalMap",
                maskTextureProperty: "_WorldspaceMaskMap", isStandaloneMaterialRegion: true),
        };

        // RoadTransition is a 512x1024 atlas on the pedestrian crosswalk lane.
        // These two strips are replaced while the original atlas remains the
        // canvas, preserving its third strip and all untouched pixels.
        public static readonly IReadOnlyList<RoadAtlasRegion> TiledTransitionAtlas = new List<RoadAtlasRegion>
        {
            new RoadAtlasRegion("tiled-transition-roadway", "Transition", 40, 0, 177,
                usesFullTextureHeight: true, scaleMode: RoadAtlasScaleMode.FitRegionWidth,
                colorTextureProperty: "_WorldspaceAlbedo", normalTextureProperty: "_WorldspaceNormalMap",
                maskTextureProperty: "_WorldspaceMaskMap", isStandaloneMaterialRegion: true),
            new RoadAtlasRegion("tiled-transition-median-end", "Median End", 299, 0, 43,
                usesFullTextureHeight: true, scaleMode: RoadAtlasScaleMode.FitRegionWidth,
                colorTextureProperty: "_WorldspaceAlbedo", normalTextureProperty: "_WorldspaceNormalMap",
                maskTextureProperty: "_WorldspaceMaskMap", isStandaloneMaterialRegion: true),
        };

        // TiledRoad_BaseColor/Normal/Mask are composite atlases used by the
        // pedestrian-street material. The picker still exposes logical
        // surfaces above; these regions describe where their replacements are
        // written into the original atlas.
        public static readonly IReadOnlyList<RoadAtlasRegion> TiledRoadAtlas = new List<RoadAtlasRegion>
        {
            new RoadAtlasRegion("tiled-road-atlas-tiled", "Tiled", 0, 0, 386,
                usesFullTextureHeight: true, scaleMode: RoadAtlasScaleMode.FitRegionWidth,
                bleedRight: 34),
            new RoadAtlasRegion("tiled-road-atlas-curb-1", "Curb", 448, 0, 33,
                usesFullTextureHeight: true, bleedLeft: 29),
            new RoadAtlasRegion("tiled-road-atlas-median", "Tiled Median", 481, 0, 189,
                usesFullTextureHeight: true, scaleMode: RoadAtlasScaleMode.FitRegionWidth),
            new RoadAtlasRegion("tiled-road-atlas-curb-2", "Curb", 670, 0, 32,
                usesFullTextureHeight: true, bleedRight: 32),
            new RoadAtlasRegion("tiled-road-atlas-tiled-fragment", "Tiled", 766, 0, 96,
                usesFullTextureHeight: true, scaleMode: RoadAtlasScaleMode.FitRegionWidth,
                bleedLeft: 32),
            new RoadAtlasRegion("tiled-road-atlas-curb-3", "Curb", 862, 0, 32,
                usesFullTextureHeight: true, bleedRight: 28),
        };

        public static readonly IReadOnlyList<RoadAtlasRegion> PedestrianPathRegions = new List<RoadAtlasRegion>
        {
            TallinnSurface[0],
            RoadEu.First(region => region.Id == "gravel"),
            TiledRoad[0],
            RoadEu.First(region => region.Id == "inner-curb"),
            BicyclePath[0],
            RoadEu.First(region => region.Id == "roadway"),
        };

        // A pedestrian street has the same replaceable road parts as a normal
        // road. TiledRoad and TiledMedian are included as pedestrian-street
        // surfaces. The roadway area is not offered for pedestrian streets, and
        // the icon order below is the order shown in the rule rows.
        public static readonly IReadOnlyList<RoadAtlasRegion> PedestrianStreetRegions =
            new[] { "tiled", "grass", "tiled-median", "inner-curb",
                    "tiled-transition-median-end", "tiled-transition-roadway",
                    "sidewalk", "median" }
                .Select(FindRegion)
                .Where(region => region != null)
                .ToList();

        public static IEnumerable<RoadAtlasRegion> RegionsForCatalog(string catalogId)
        {
            if (catalogId == RoadEuCatalogId) return SelectableRoadRegions();
            if (catalogId == RailwayCatalogId) return Railway;
            if (catalogId == TramTrackCatalogId) return TramTrack;
            if (catalogId == BicyclePathCatalogId) return BicyclePath;
            if (catalogId == PedestrianPathCatalogId) return PedestrianPathRegions;
            if (catalogId == PedestrianStreetCatalogId) return PedestrianStreetRegions;
            return Enumerable.Empty<RoadAtlasRegion>();
        }

        public static RoadAtlasRegion FindRegion(string id)
        {
            return RoadEu.Concat(Railway).Concat(TramTrack).Concat(BicyclePath).Concat(TallinnSurface).Concat(TiledRoad)
                .Concat(TiledMedian).Concat(TiledTransitionAtlas)
                .FirstOrDefault(region => string.Equals(region.Id, id, StringComparison.Ordinal));
        }

        public static bool IsSelectableRoadRegion(RoadAtlasRegion region)
        {
            return region != null && region.Id != "outer-curb";
        }

        public static IEnumerable<RoadAtlasRegion> SelectableRoadRegions()
        {
            string[] order = { "roadway", "sidewalk", "inner-curb", "grass", "bike", "tiled", "median", "gravel", "ruts" };
            foreach (string id in order)
            {
                RoadAtlasRegion region = FindRegion(id);
                if (IsSelectableRoadRegion(region)) yield return region;
            }
        }

        public static string GetReplacementSourceRegionId(string destinationRegionId)
        {
            // RoadEU has two physical curb strips, but the replacement rule
            // exposes one curb surface. The inner-curb source is written to
            // both the inner- and outer-curb atlas positions.
            return destinationRegionId == "outer-curb" ? "inner-curb" : destinationRegionId;
        }
    }

    internal static class RoadPrefabPurpose
    {
        private const ulong Gravel = 0x20;
        private const ulong Tiled = 0x40;
        private const ulong Pathway = 0x200;

        public static bool IsPathway(NetGeometryPrefab geometry)
        {
            return geometry is PathwayPrefab || HasCategory(geometry, Pathway);
        }

        public static bool IsGravel(NetGeometryPrefab geometry)
        {
            return HasCategory(geometry, Gravel);
        }

        public static bool IsTiled(NetGeometryPrefab geometry)
        {
            return HasCategory(geometry, Tiled);
        }

        public static bool IsTramTrack(NetGeometryPrefab geometry)
        {
            return IsTramTrackName(geometry?.name);
        }

        public static bool IsTramTrackName(string name)
        {
            return !string.IsNullOrWhiteSpace(name) &&
                name.IndexOf("tram", StringComparison.OrdinalIgnoreCase) >= 0 &&
                name.IndexOf("track", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsBicyclePath(NetGeometryPrefab geometry)
        {
            string normalized = NormalizeName(geometry?.name);
            return normalized == "onewaybikepath" || normalized == "twowaybikepath" ||
                (normalized.IndexOf("bicyclepath", StringComparison.Ordinal) >= 0 &&
                 normalized.IndexOf("pedestrian", StringComparison.Ordinal) < 0);
        }

        public static bool IsBicyclePathSurfaceName(string name)
        {
            string normalized = NormalizeName(name);
            return normalized.IndexOf("bikepath", StringComparison.Ordinal) >= 0 ||
                normalized.IndexOf("bikelane", StringComparison.Ordinal) >= 0 ||
                normalized.IndexOf("bicyclepath", StringComparison.Ordinal) >= 0 ||
                normalized.IndexOf("bicyclelane", StringComparison.Ordinal) >= 0;
        }

        public static bool IsBicyclePathTextureName(string name, string mapPart)
        {
            string normalized = NormalizeName(name);
            return (normalized.IndexOf("bikepath", StringComparison.Ordinal) >= 0 ||
                    normalized.IndexOf("bikelane", StringComparison.Ordinal) >= 0 ||
                    normalized.IndexOf("bicyclepath", StringComparison.Ordinal) >= 0 ||
                    normalized.IndexOf("bicyclelane", StringComparison.Ordinal) >= 0) &&
                normalized.IndexOf(NormalizeName(mapPart), StringComparison.Ordinal) >= 0;
        }

        private static string NormalizeName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            return new string(name.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        }

        private static bool HasCategory(NetGeometryPrefab geometry, ulong category)
        {
            if (geometry == null) return false;
            try
            {
                System.Reflection.PropertyInfo configProperty = geometry.GetType().GetProperty(
                    "Config", System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                object config = configProperty?.CanRead == true ? configProperty.GetValue(geometry) : null;
                System.Reflection.PropertyInfo categoryProperty = config?.GetType().GetProperty(
                    "Category", System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                object value = categoryProperty?.CanRead == true ? categoryProperty.GetValue(config) : null;
                return value != null && (Convert.ToUInt64(value) & category) != 0;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    internal static class RoadTextureSourceRegistry
    {
        private static readonly object s_Lock = new object();
        private static readonly Dictionary<string, (TextureAsset Asset, Texture Texture, string[] Keywords)> s_Textures =
            new Dictionary<string, (TextureAsset, Texture, string[])>(System.StringComparer.Ordinal);
        private static readonly Dictionary<string, RoadSurfaceMaterialParameters> s_MaterialParameters =
            new Dictionary<string, RoadSurfaceMaterialParameters>(System.StringComparer.Ordinal);

        public static void ClearRule(int ruleId)
        {
            string prefix = ruleId + "|";
            lock (s_Lock)
            {
                var stale = new List<string>();
                foreach (string key in s_Textures.Keys)
                    if (key.StartsWith(prefix, System.StringComparison.Ordinal)) stale.Add(key);
                foreach (string key in stale) s_Textures.Remove(key);
                stale.Clear();
                foreach (string key in s_MaterialParameters.Keys)
                    if (key.StartsWith(prefix, System.StringComparison.Ordinal)) stale.Add(key);
                foreach (string key in stale) s_MaterialParameters.Remove(key);
            }
        }

        public static void RegisterMaterialParameters(int ruleId, string regionId, RoadSurfaceMaterialParameters parameters)
        {
            if (parameters == null) return;
            lock (s_Lock) s_MaterialParameters[ruleId + "|" + regionId] = parameters;
        }

        public static bool TryGetMaterialParameters(int ruleId, string regionId, out RoadSurfaceMaterialParameters parameters)
        {
            lock (s_Lock) return s_MaterialParameters.TryGetValue(ruleId + "|" + regionId, out parameters);
        }

        public static void Register(int ruleId, string regionId, string property, TextureAsset asset, Texture texture,
            IEnumerable<string> keywords)
        {
            lock (s_Lock) s_Textures[ruleId + "|" + regionId + "|" + property] =
                (asset, texture, keywords?.Distinct(System.StringComparer.Ordinal).ToArray() ?? Array.Empty<string>());
        }

        public static bool TryGet(int ruleId, string regionId, string property, out TextureAsset asset, out Texture texture)
        {
            return TryGet(ruleId, regionId, property, out asset, out texture, out _);
        }

        public static bool TryGet(int ruleId, string regionId, string property, out TextureAsset asset,
            out Texture texture, out string[] keywords)
        {
            lock (s_Lock)
            {
                if (s_Textures.TryGetValue(ruleId + "|" + regionId + "|" + property, out var source))
                {
                    asset = source.Asset;
                    texture = source.Texture;
                    keywords = source.Keywords.ToArray();
                    return true;
                }
            }
            asset = null;
            texture = null;
            keywords = Array.Empty<string>();
            return false;
        }
    }

    internal sealed class RoadTextureRule
    {
        public int id { get; set; }
        public bool enabled { get; set; }
        public List<string> sourceRoadIds { get; set; } = new List<string>();
        public List<string> targetSurfaceIds { get; set; } = new List<string>();
        public Dictionary<string, string> roadAreaReplacements { get; set; } = new Dictionary<string, string>();
    }
}
