using Colossal.IO.AssetDatabase;

namespace AutomaticTextureReplacer
{
    internal static class SurfaceAssetPropertyLifetime
    {
        public static bool LoadForRead(SurfaceAsset asset)
        {
            // UnloadProperties clears VTAtlassingInfos. If this read becomes
            // the asset's first data reference after VT registration, load it
            // with VT enabled and retain that reference so streaming keeps its
            // registration intact.
            bool keepRegisteredVTDataLoaded = asset != null && !asset.isDataLoaded &&
                (asset.VTAtlassingInfos != null || asset.PreReservedAtlassingInfos != null);
            asset.LoadProperties(useVT: keepRegisteredVTDataLoaded);
            return keepRegisteredVTDataLoaded;
        }

        public static void ReleaseAfterRead(SurfaceAsset asset, bool loaded, bool keepRegisteredVTDataLoaded)
        {
            if (loaded && !keepRegisteredVTDataLoaded)
                asset.UnloadProperties();
        }
    }
}
