using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.IO.AssetDatabase;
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
        public string ColorTextureProperty { get; }
        public string NormalTextureProperty { get; }
        public string MaskTextureProperty { get; }

        public RoadAtlasRegion(string id, string name, int x, int y, int width, int height = 0,
            bool usesFullTextureHeight = false, RoadAtlasScaleMode scaleMode = RoadAtlasScaleMode.SurfacePrefab,
            string colorTextureProperty = "_BaseColorMap", string normalTextureProperty = "_NormalMap",
            string maskTextureProperty = "_MaskMap")
        {
            Id = id;
            Name = name;
            X = x;
            Y = y;
            Width = width;
            Height = height;
            UsesFullTextureHeight = usesFullTextureHeight;
            ScaleMode = scaleMode;
            ColorTextureProperty = colorTextureProperty;
            NormalTextureProperty = normalTextureProperty;
            MaskTextureProperty = maskTextureProperty;
        }

        public int GetHeight(int textureHeight) => UsesFullTextureHeight ? textureHeight : Height;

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
        public string TextureAssetName { get; }
        public bool IsSrgb { get; }
        public RoadAtlasTextureLayer(string materialProperty, string textureAssetName, bool isSrgb)
        {
            MaterialProperty = materialProperty;
            TextureAssetName = textureAssetName;
            IsSrgb = isSrgb;
        }
    }

    internal static class RoadAtlasRegions
    {
        public const int AtlasWidth = 2048;
        public const int AtlasHeight = 4096;
        public const string RoadEuCatalogId = "RoadAreaSet:RoadEU";
        public const string DefiningTexturePrefix = "RoadEU_BaseColor_";

        // Small Road inventory: include only TextureAssets whose names begin with RoadEU_.
        public static readonly IReadOnlyList<RoadAtlasTextureLayer> RoadEuTextureLayers = new List<RoadAtlasTextureLayer>
        {
            new RoadAtlasTextureLayer("_BaseColorMap", "RoadEU_BaseColor_fcd6e988046753d4682cb5472360a801", true),
            new RoadAtlasTextureLayer("_NormalMap", "RoadEU_Normal_0f7d11c19a1d7dc4aba9ef85b90f7f8c", false),
            // TEMP disabled while checking road and sidewalk color/normal routing.
            // The generated mask was nearly black and previously produced fragmented shading.
            // new RoadAtlasTextureLayer("_MaskMap", "RoadEU_MaskMap_2c3140860fed2b34da0146470995c6c6", false),
        };

        public static readonly IReadOnlyList<RoadAtlasRegion> RoadEu = new List<RoadAtlasRegion>
        {
            new RoadAtlasRegion("roadway", "Roadway", 0, 0, 546, usesFullTextureHeight: true,
                scaleMode: RoadAtlasScaleMode.FitRegionWidth,
                colorTextureProperty: "_WorldspaceAlbedo", normalTextureProperty: "_WorldspaceNormalMap",
                maskTextureProperty: "_WorldspaceMaskMap"),
            new RoadAtlasRegion("inner-curb", "Inner curb", 546, 0, 89, usesFullTextureHeight: true),
            new RoadAtlasRegion("sidewalk", "Sidewalk", 638, 0, 882, usesFullTextureHeight: true,
                scaleMode: RoadAtlasScaleMode.FitRegionWidth),
            new RoadAtlasRegion("outer-curb", "Outer curb", 1520, 0, 96, usesFullTextureHeight: true),
            new RoadAtlasRegion("median", "Median", 1616, 4, 207, 932),
        };
    }

    internal static class RoadTextureSourceRegistry
    {
        private static readonly object s_Lock = new object();
        private static readonly Dictionary<string, (TextureAsset Asset, Texture Texture, string[] Keywords)> s_Textures =
            new Dictionary<string, (TextureAsset, Texture, string[])>(System.StringComparer.Ordinal);

        public static void ClearRule(int ruleId)
        {
            string prefix = ruleId + "|";
            lock (s_Lock)
            {
                var stale = new List<string>();
                foreach (string key in s_Textures.Keys)
                    if (key.StartsWith(prefix, System.StringComparison.Ordinal)) stale.Add(key);
                foreach (string key in stale) s_Textures.Remove(key);
            }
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
