using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Colossal.Json;
using Colossal.IO.AssetDatabase;
using Colossal.UI.Binding;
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
    public sealed partial class ReplacementSolutionsUISystem
    {        private void StartCustomTextureScan()
        {
            m_CustomTextureScanStarted = true;
            m_CustomTextureAssetDatabase = AssetDatabase.GetTransient();
            m_CustomTextureAssetDatabaseRegistrationTask = AssetDatabase.global.RegisterDatabase(m_CustomTextureAssetDatabase);
            string textureRoot = Path.Combine(GetModsDataRoot(), "Replacement Solutions", "textures");
            try
            {
                Directory.CreateDirectory(textureRoot);
            }
            catch (Exception)
            {
                /* Mod.Log.Error(exception, "Could not create the Replacement Solutions texture folder"); */
            }

            m_CustomTextureScanTask = Task.Run(() =>
            {
                var result = new List<CustomTextureSet>();
                if (!Directory.Exists(textureRoot))
                {
                    return result;
                }

                var directories = new List<string> { textureRoot };
                try
                {
                    directories.AddRange(Directory.GetDirectories(textureRoot, "*", SearchOption.AllDirectories));
                }
                catch (Exception)
                {
                    /* Mod.Log.Warn(exception, "Could not enumerate custom texture directories under " + textureRoot); */
                }

                foreach (string directory in directories)
                {
                    string relativeDirectory = GetCustomTextureRelativeDirectory(textureRoot, directory);
                    if (relativeDirectory.Length > 0 &&
                        relativeDirectory.Split('/', '\\').Any(ShouldSkipCustomTextureDirectory))
                    {
                        continue;
                    }

                    IEnumerable<string> files;
                    try
                    {
                        files = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly).ToArray();
                    }
                    catch (Exception)
                    {
                        /* Mod.Log.Warn(exception, "Could not enumerate custom texture files under " + directory); */
                        continue;
                    }

                    // Textures are grouped per directory: a normal or mask map only
                    // pairs with a color map sitting in the same directory.
                    var setsByBaseName = new Dictionary<string, CustomTextureSet>(StringComparer.OrdinalIgnoreCase);
                    string decalJsonPath = null;
                    foreach (string filePath in files)
                    {
                        string fileName = Path.GetFileName(filePath);
                        if (string.Equals(fileName, "decal.json", StringComparison.OrdinalIgnoreCase))
                        {
                            decalJsonPath = filePath;
                            continue;
                        }
                        if (!IsSupportedCustomTextureExtension(Path.GetExtension(filePath)))
                        {
                            continue;
                        }

                        FileInfo fileInfo = new FileInfo(filePath);
                        if (!fileInfo.Exists || fileInfo.Length <= 0 || fileInfo.Length > 8 * 1024 * 1024)
                        {
                            continue;
                        }

                        if (!TryClassifyCustomTextureFile(fileName, out string baseName, out CustomTextureMapRole role))
                        {
                            continue;
                        }

                        if (!setsByBaseName.TryGetValue(baseName, out CustomTextureSet set))
                        {
                            set = new CustomTextureSet { RelativeDirectory = relativeDirectory };
                            setsByBaseName[baseName] = set;
                        }

                        switch (role)
                        {
                            case CustomTextureMapRole.Color:
                                if (set.ColorPath == null) set.ColorPath = filePath;
                                break;
                            case CustomTextureMapRole.Normal:
                                if (set.NormalPath == null) set.NormalPath = filePath;
                                break;
                            case CustomTextureMapRole.Mask:
                                if (set.MaskPath == null) set.MaskPath = filePath;
                                break;
                        }
                    }

                    Dictionary<string, float> decalParameters = decalJsonPath != null
                        ? ParseCustomDecalParameters(decalJsonPath)
                        : null;

                    foreach (KeyValuePair<string, CustomTextureSet> pair in setsByBaseName)
                    {
                        CustomTextureSet set = pair.Value;
                        if (set.ColorPath == null)
                        {
                            continue;
                        }

                        // An empty base name (files like "_BaseColorMap.png") means the
                        // folder name is the surface name.
                        set.DisplayName = pair.Key.Length > 0
                            ? pair.Key
                            : Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        if (string.IsNullOrWhiteSpace(set.DisplayName))
                        {
                            set.DisplayName = "Texture";
                        }

                        set.DecalParameters = decalParameters;
                        result.Add(set);
                    }
                }

                return result
                    .OrderBy(item => item.RelativeDirectory, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(item => item.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
            });
        }

        private static string GetCustomTextureRelativeDirectory(string textureRoot, string directory)
        {
            string fullDirectory = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullRoot = Path.GetFullPath(textureRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!fullDirectory.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }
            return fullDirectory.Substring(fullRoot.Length)
                .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Replace('\\', '/');
        }

        private static string GetModsDataRoot()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AppData", "LocalLow", "Colossal Order", "Cities Skylines II", "ModsData");
        }

        private static bool IsSupportedCustomTextureExtension(string extension)
        {
            return string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(extension, ".jpg", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(extension, ".jpeg", StringComparison.OrdinalIgnoreCase);
        }

        private enum CustomTextureMapRole
        {
            Color,
            Normal,
            Mask,
        }

        private static readonly string[] s_CustomColorMapSuffixes =
        {
            "_BaseColorMap", "_BaseColor", "_ColorMap", "_Color", "_Albedo", "_Diffuse",
        };
        private static readonly string[] s_CustomNormalMapSuffixes =
        {
            "_NormalMap", "_Normals", "_Normal",
        };
        private static readonly string[] s_CustomMaskMapSuffixes =
        {
            "_MaskMap", "_Mask", "_ORM",
        };
        private static readonly string[] s_CustomUnsupportedMapSuffixes =
        {
            "_Metallic", "_Roughness", "_AO", "_AmbientOcclusion", "_Height", "_Displacement",
            "_Emission", "_Emissive", "_Opacity", "_Specular",
        };
        private static readonly string[] s_CustomIgnoredFileNames =
        {
            "icon", "icons", "logo", "preview", "previews", "thumb", "thumbs", "thumbnail", "thumbnails",
        };

        // Splits a texture file name into the surface base name and the map role it
        // fills. "[Name]" with no map suffix is a color map; an empty base name
        // ("_BaseColorMap.png") means the containing folder names the surface.
        private static bool TryClassifyCustomTextureFile(string fileName, out string baseName, out CustomTextureMapRole role)
        {
            baseName = null;
            role = default;
            string name = Path.GetFileNameWithoutExtension(fileName);
            if (s_CustomIgnoredFileNames.Any(ignored => string.Equals(ignored, name, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
            if (TryStripCustomTextureSuffix(name, s_CustomColorMapSuffixes, out baseName))
            {
                role = CustomTextureMapRole.Color;
                return true;
            }
            if (TryStripCustomTextureSuffix(name, s_CustomNormalMapSuffixes, out baseName))
            {
                role = CustomTextureMapRole.Normal;
                return true;
            }
            if (TryStripCustomTextureSuffix(name, s_CustomMaskMapSuffixes, out baseName))
            {
                role = CustomTextureMapRole.Mask;
                return true;
            }
            if (s_CustomUnsupportedMapSuffixes.Any(suffix => name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
            baseName = name;
            role = CustomTextureMapRole.Color;
            return true;
        }

        private static bool TryStripCustomTextureSuffix(string name, string[] suffixes, out string baseName)
        {
            foreach (string suffix in suffixes)
            {
                if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    baseName = name.Substring(0, name.Length - suffix.Length);
                    return true;
                }
            }
            baseName = null;
            return false;
        }

        // Reads the "Float" section of a decal.json export (the material parameters
        // the game's own decal importer stores next to the textures).
        private static Dictionary<string, float> ParseCustomDecalParameters(string decalJsonPath)
        {
            try
            {
                if (!(JSON.Load(File.ReadAllText(decalJsonPath)) is ProxyObject root) ||
                    !root.ContainsKey("Float") ||
                    !(root["Float"] is ProxyObject floats))
                {
                    return null;
                }

                var values = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, Variant> entry in (IEnumerable<KeyValuePair<string, Variant>>)floats)
                {
                    try
                    {
                        if (entry.Value?.ToType(typeof(float), CultureInfo.InvariantCulture) is float value &&
                            !float.IsNaN(value) && !float.IsInfinity(value))
                        {
                            values[entry.Key] = value;
                        }
                    }
                    catch (Exception)
                    {
                    }
                }

                return values.Count > 0 ? values : null;
            }
            catch (Exception)
            {
                /* Mod.Log.Warn(exception, "Could not parse decal.json: " + decalJsonPath); */
                return null;
            }
        }

        private static void ApplyCustomDecalParameters(RenderedArea renderedArea, Dictionary<string, float> parameters)
        {
            if (parameters == null)
            {
                return;
            }

            if (parameters.TryGetValue("_Metallic", out float metallic))
            {
                renderedArea.m_Metallic = math.clamp(metallic, 0f, 1f);
            }
            if (parameters.TryGetValue("_Smoothness", out float smoothness))
            {
                renderedArea.m_Smoothness = math.clamp(smoothness, 0f, 1f);
            }
            if (parameters.TryGetValue("_NormalOpacity", out float normalOpacity))
            {
                renderedArea.m_NormalOpacity = math.clamp(normalOpacity, 0f, 1f);
            }
            if (parameters.TryGetValue("_MetallicOpacity", out float metallicOpacity))
            {
                renderedArea.m_MetallicOpacity = math.clamp(metallicOpacity, 0f, 1f);
            }
            if (parameters.TryGetValue("colossal_DecalLayerMask", out float decalLayerMask))
            {
                renderedArea.m_DecalLayerMask = (DecalLayers)math.clamp((int)decalLayerMask, 1, 63);
            }
        }

        private static bool ShouldSkipCustomTextureDirectory(string directoryName)
        {
            return string.IsNullOrWhiteSpace(directoryName) ||
                   directoryName.StartsWith(".", StringComparison.Ordinal) ||
                   directoryName.IndexOf("thumbnails", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   directoryName.Equals("Cache", StringComparison.OrdinalIgnoreCase) ||
                   directoryName.Equals("Caches", StringComparison.OrdinalIgnoreCase) ||
                   directoryName.Equals("Thumbnails", StringComparison.OrdinalIgnoreCase) ||
                   directoryName.Equals("Thumbnail", StringComparison.OrdinalIgnoreCase) ||
                   directoryName.Equals("Thumbs", StringComparison.OrdinalIgnoreCase) ||
                   directoryName.Equals("Thumb", StringComparison.OrdinalIgnoreCase) ||
                   directoryName.Equals("CustomThumbnails", StringComparison.OrdinalIgnoreCase) ||
                   directoryName.Equals("Icons", StringComparison.OrdinalIgnoreCase) ||
                   directoryName.Equals("Icon", StringComparison.OrdinalIgnoreCase) ||
                   directoryName.Equals("Previews", StringComparison.OrdinalIgnoreCase) ||
                   directoryName.Equals("Preview", StringComparison.OrdinalIgnoreCase) ||
                   directoryName.Equals("Temp", StringComparison.OrdinalIgnoreCase) ||
                   directoryName.Equals("Tmp", StringComparison.OrdinalIgnoreCase);
        }

        private void RegisterCustomTextures(PrefabSystem prefabSystem, int maxPerFrame)
        {
            if (prefabSystem == null || m_CustomTextureSets == null)
            {
                return;
            }

            int processed = 0;
            while (m_CustomTextureSetIndex < m_CustomTextureSets.Count && processed < maxPerFrame)
            {
                CustomTextureSet set = m_CustomTextureSets[m_CustomTextureSetIndex++];
                processed++;
                Texture colorTexture = null;
                Texture normalTexture = null;
                Texture maskTexture = null;
                try
                {
                    string relativeDirectory = set.RelativeDirectory.Replace('\\', '/');
                    string surfaceKey = relativeDirectory.Length > 0
                        ? relativeDirectory + "/" + set.DisplayName
                        : set.DisplayName;

                    colorTexture = LoadCustomSurfaceTexture(set.ColorPath, "Color", linear: false);
                    if (colorTexture == null)
                    {
                        continue;
                    }

                    normalTexture = LoadCustomSurfaceTexture(set.NormalPath, "Normal", linear: true);
                    maskTexture = LoadCustomSurfaceTexture(set.MaskPath, "Mask", linear: true);

                    // Custom normal maps are frequently authored in the OpenGL
                    // (+Y up) encoding, while the game expects its own packing.
                    // Run them through the same encoding check and correction
                    // used for mod surface normals.
                    if (normalTexture != null &&
                        SurfaceTextureGpu.HasIncorrectNormalAtCenter(normalTexture, out _))
                    {
                        Texture2D fixedNormal = SurfaceTextureGpu.TransformIncorrectNormal(normalTexture);
                        if (fixedNormal != null)
                        {
                            UnityEngine.Object.Destroy(normalTexture);
                            normalTexture = fixedNormal;
                        }
                    }

                    TextureAsset colorAsset = AddCustomSurfaceTextureAsset(surfaceKey + "/_BaseColorMap", colorTexture);
                    TextureAsset normalAsset = normalTexture != null
                        ? AddCustomSurfaceTextureAsset(surfaceKey + "/_NormalMap", normalTexture)
                        : null;
                    TextureAsset maskAsset = maskTexture != null
                        ? AddCustomSurfaceTextureAsset(surfaceKey + "/_MaskMap", maskTexture)
                        : null;

                    SurfacePreview preview = CreateSurfacePreview(colorTexture);
                    if (colorAsset == null || preview?.Thumbnail == null ||
                        !TryCreateCustomSurface(prefabSystem, set, colorAsset, normalAsset, maskAsset, preview.Thumbnail, out Entity surfaceEntity))
                    {
                        UnityEngine.Object.Destroy(colorTexture);
                        UnityEngine.Object.Destroy(normalTexture);
                        UnityEngine.Object.Destroy(maskTexture);
                        continue;
                    }

                    if (!prefabSystem.TryGetPrefab<SurfacePrefab>(surfaceEntity, out SurfacePrefab registeredPrefab) || registeredPrefab == null)
                    {
                        UnityEngine.Object.Destroy(colorTexture);
                        UnityEngine.Object.Destroy(normalTexture);
                        UnityEngine.Object.Destroy(maskTexture);
                        continue;
                    }

                    m_CustomSurfacesById[registeredPrefab.GetPrefabID().ToString()] = new CustomSurfaceInfo
                    {
                        RelativePath = relativeDirectory.Length > 0 ? relativeDirectory : set.DisplayName,
                        DisplayName = set.DisplayName,
                        Group = relativeDirectory.Length > 0 ? relativeDirectory : "Textures",
                        Thumbnail = preview.Thumbnail,
                        TooltipThumbnail = preview.TooltipThumbnail,
                    };
                }
                catch (Exception)
                {
                    /* Mod.Log.Error(exception, "Custom surface texture registration failed for " + set.ColorPath); */
                }
            }
        }

        private static Texture2D LoadCustomSurfaceTexture(string path, string role, bool linear)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false, linear)
                {
                    name = "Replacement Solutions - " + Path.GetFileNameWithoutExtension(path),
                    wrapMode = TextureWrapMode.Repeat,
                    filterMode = FilterMode.Bilinear,
                    anisoLevel = 4,
                };
                if (!ImageConversion.LoadImage(texture, bytes, false) || texture.width < 128 || texture.height < 128 || texture.width > 8192 || texture.height > 8192)
                {
                    UnityEngine.Object.Destroy(texture);
                    /* Mod.Log.WarnFormat("Custom surface {0} texture skipped (unsupported or invalid image): '{1}'", role, path); */
                    return null;
                }

                return texture;
            }
            catch (Exception)
            {
                /* Mod.Log.Warn(exception, "Could not load custom surface " + role + " texture: " + path); */
                return null;
            }
        }

        private TextureAsset AddCustomSurfaceTextureAsset(string relativeKey, Texture texture)
        {
            string stableHash = GetStableCustomSurfaceHash(relativeKey);
            Colossal.Hash128 textureGuid = default;
            textureGuid.Calculate("Replacement Solutions/" + relativeKey.ToLowerInvariant());
            return m_CustomTextureAssetDatabase.AddAsset<TextureAsset, Texture>(
                AssetDataPath.Create("Custom Surfaces", stableHash),
                texture,
                textureGuid);
        }

        private bool TryCreateCustomSurface(
            PrefabSystem prefabSystem,
            CustomTextureSet set,
            TextureAsset colorAsset,
            TextureAsset normalAsset,
            TextureAsset maskAsset,
            string thumbnail,
            out Entity surfaceEntity)
        {
            surfaceEntity = Entity.Null;
            SurfacePrefab template = null;
            using (NativeArray<Entity> surfaces = m_SurfaceQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity entity in surfaces)
                {
                    if (!prefabSystem.TryGetPrefab<SurfacePrefab>(entity, out SurfacePrefab candidate) || candidate == null ||
                        !candidate.TryGet<RenderedArea>(out RenderedArea rendered) || rendered == null)
                    {
                        continue;
                    }

                    if (string.Equals(candidate.name, ReplacementRuleCatalog.TransparentSurfaceTemplateName, StringComparison.OrdinalIgnoreCase))
                    {
                        template = candidate;
                        break;
                    }

                    if (template == null)
                    {
                        template = candidate;
                    }
                }
            }

            if (template == null)
            {
                /* Mod.Log.WarnFormat("Custom surface skipped because no RenderedArea template was available: '{0}'", set.ColorPath); */
                return false;
            }

            string relativeDirectory = set.RelativeDirectory.Replace('\\', '/');
            string safeName = SanitizePrefabName(relativeDirectory.Length > 0
                ? relativeDirectory.Replace('/', '_') + "_" + set.DisplayName
                : set.DisplayName);
            string prefabName = safeName;
            SurfacePrefab custom = (SurfacePrefab)template.Clone(prefabName);
            custom.Remove<UIObject>();
            UIAssetCategoryPrefab surfaceCategory = FindTilesSurfacesMenuCategory(prefabSystem);
            if (surfaceCategory != null)
            {
                UIObject uiObject = custom.AddComponent<UIObject>();
                uiObject.m_Group = surfaceCategory;
                uiObject.m_Priority = m_CustomSurfaceMenuPriority++;
                uiObject.m_Icon = thumbnail;
            }
            else
            {
                /* Mod.Log.WarnFormat("Custom surface could not be added to the Tiles / Surfaces menu because its category was not found: '{0}'", set.ColorPath); */
            }
            if (!custom.TryGet<RenderedArea>(out RenderedArea renderedArea) || renderedArea == null)
            {
                return false;
            }

            renderedArea.m_Version = RenderedArea.Version.OverrideMaterial;
            renderedArea.m_Material = null;
            renderedArea.m_BaseColor = Color.white;
            renderedArea.m_BaseColorMap = colorAsset;
            renderedArea.m_NormalMap = normalAsset;
            renderedArea.m_MaskMap = maskAsset;
            renderedArea.m_Metallic = 0f;
            renderedArea.m_Smoothness = 0f;
            ApplyCustomDecalParameters(renderedArea, set.DecalParameters);

            if (!prefabSystem.AddPrefab(custom))
            {
                /* Mod.Log.WarnFormat("Custom surface registration failed: PrefabSystem.AddPrefab returned false for '{0}'", set.ColorPath); */
                return false;
            }

            surfaceEntity = prefabSystem.GetEntity(custom);
            prefabSystem.UpdatePrefab(custom);
            string localeId = GameManager.instance?.localizationManager?.fallbackLocaleId ?? "en-US";
            GameManager.instance?.localizationManager?.AddSource(localeId, new CustomSurfaceNameLocale(
                "Assets.NAME[" + custom.name + "]",
                set.DisplayName));
            return surfaceEntity != Entity.Null;
        }

        private sealed class CustomSurfaceNameLocale : Colossal.IDictionarySource
        {
            private readonly string m_Key;
            private readonly string m_Value;

            public CustomSurfaceNameLocale(string key, string value)
            {
                m_Key = key;
                m_Value = value;
            }

            public IEnumerable<KeyValuePair<string, string>> ReadEntries(
                IList<Colossal.IDictionaryEntryError> errors,
                Dictionary<string, int> indexCounts)
            {
                return new[] { new KeyValuePair<string, string>(m_Key, m_Value) };
            }

            public void Unload()
            {
            }
        }

        private UIAssetCategoryPrefab FindTilesSurfacesMenuCategory(PrefabSystem prefabSystem)
        {
            if (prefabSystem == null)
            {
                return null;
            }

            // Reuse the category assigned to the game's own Tiles Surface prefabs;
            // this remains correct if the game localizes or renames the menu labels.
            using (NativeArray<Entity> surfaces = m_SurfaceQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity entity in surfaces)
                {
                    if (!prefabSystem.TryGetPrefab<SurfacePrefab>(entity, out SurfacePrefab surface) || surface == null ||
                        surface.isBuiltin != true ||
                        !(surface.name.StartsWith("Tiles Surface", StringComparison.OrdinalIgnoreCase) ||
                          surface.name.StartsWith("Tile Surface", StringComparison.OrdinalIgnoreCase)) ||
                        !surface.TryGet<UIObject>(out UIObject uiObject) ||
                        !(uiObject.m_Group is UIAssetCategoryPrefab category) || category.m_Menu == null)
                    {
                        continue;
                    }

                    return category;
                }
            }

            // Fallback for game versions that rename the built-in surface assets.
            EntityManager entityManager = prefabSystem.World.EntityManager;
            using EntityQuery query = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<PrefabData>(),
                ComponentType.ReadOnly<UIAssetMenuData>(),
                ComponentType.ReadOnly<UIGroupElement>());
            using NativeArray<Entity> menus = query.ToEntityArray(Allocator.Temp);
            foreach (Entity menuEntity in menus)
            {
                if (!prefabSystem.TryGetPrefab<UIAssetMenuPrefab>(menuEntity, out UIAssetMenuPrefab menu) || menu == null)
                {
                    continue;
                }

                DynamicBuffer<UIGroupElement> categories = entityManager.GetBuffer<UIGroupElement>(menuEntity, true);
                foreach (UIGroupElement categoryElement in categories)
                {
                    if (!prefabSystem.TryGetPrefab<UIAssetCategoryPrefab>(categoryElement.m_Prefab, out UIAssetCategoryPrefab category) ||
                        category == null || category.m_Menu == null)
                    {
                        continue;
                    }

                    string menuName = menu.name ?? string.Empty;
                    string categoryName = category.name ?? string.Empty;
                    bool hasTiles = menuName.IndexOf("tile", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        categoryName.IndexOf("tile", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool hasSurfaces = menuName.IndexOf("surface", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        categoryName.IndexOf("surface", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (hasTiles && hasSurfaces)
                    {
                        return category;
                    }
                }
            }

            return null;
        }

        private static string SanitizePrefabName(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "Texture";
            var builder = new StringBuilder(value.Length);
            foreach (char character in value)
            {
                builder.Append(char.IsLetterOrDigit(character) || character == '-' || character == '_' ? character : '_');
            }
            return builder.ToString();
        }

        private static string GetStableCustomSurfaceHash(string relativeKey)
        {
            using (SHA256 sha = SHA256.Create())
            {
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(relativeKey.ToLowerInvariant())))
                    .Replace("-", string.Empty).Substring(0, 16);
            }
        }

        private static SurfacePreview CreateSurfacePreview(Texture source)
        {
            string thumbnail = CaptureTexturePreview(source, 128, cropToTopLeftQuarter: true);
            string tooltip = CaptureTexturePreview(source, 384);
            return new SurfacePreview { Thumbnail = thumbnail, TooltipThumbnail = tooltip ?? thumbnail };
        }

        private SurfacePreview GetSurfaceTexturePreview(SurfacePrefab prefab, Entity surfaceEntity)
        {
            RenderedArea renderedArea = null;
            if (prefab != null && prefab.TryGet<RenderedArea>(out renderedArea) && renderedArea != null)
            {
                if (renderedArea.m_BaseColorMap != null && renderedArea.m_BaseColorMap.guid.isValid)
                {
                    string assetGuid = renderedArea.m_BaseColorMap.guid.ToString();
                    if (m_SurfaceAssetPreviewCache.TryGetValue(assetGuid, out SurfacePreview cachedAssetPreview))
                    {
                        return cachedAssetPreview;
                    }

                    TextureAsset textureAsset = AssetDatabase.global.GetAsset<TextureAsset>(renderedArea.m_BaseColorMap.guid);
                    if (textureAsset != null)
                    {
                        bool loadedTextureAsset = false;
                        try
                        {
                            Texture baseColorTexture = textureAsset.Load<Texture2D>(0);
                            loadedTextureAsset = true;
                            SurfacePreview assetPreview = CreateSurfacePreview(baseColorTexture);
                            if (assetPreview.Thumbnail != null)
                            {
                                m_SurfaceAssetPreviewCache[assetGuid] = assetPreview;
                                return assetPreview;
                            }
                        }
                        catch (Exception)
                        {
                            /* Mod.Log.Warn(exception, "Could not load the prefab texture for a surface preview: " + prefab.name); */
                        }
                        finally
                        {
                            if (loadedTextureAsset)
                            {
                                textureAsset.Unload();
                            }
                        }
                    }
                }

                SurfacePreview materialPreview = GetMaterialTexturePreview(renderedArea.m_Material);
                if (materialPreview != null)
                {
                    return materialPreview;
                }
            }

            // Some older/modded surfaces only expose their texture through a runtime area batch.
            if (prefab == null || m_AreaBatchSystem == null)
            {
                return null;
            }

            if (surfaceEntity == Entity.Null || !EntityManager.HasComponent<RenderedAreaData>(surfaceEntity))
            {
                return null;
            }
            int batchIndex = EntityManager.GetComponentData<RenderedAreaData>(surfaceEntity).m_BatchIndex;
            if (batchIndex < 0 || batchIndex >= m_AreaBatchSystem.GetBatchCount() ||
                !m_AreaBatchSystem.GetAreaBatch(batchIndex, out _, out _, out _, out Material material, out _, out _, out _) || material == null)
            {
                return null;
            }

            return GetMaterialTexturePreview(material);
        }

        private SurfacePreview GetMaterialTexturePreview(Material material)
        {
            int property = Shader.PropertyToID("_BaseColorMap");
            Texture texture = material != null && material.HasProperty(property) ? material.GetTexture(property) : null;
            if (texture == null) return null;
            int textureId = texture.GetInstanceID();
            if (m_SurfacePreviewCache.TryGetValue(textureId, out SurfacePreview cached))
            {
                return cached;
            }

            SurfacePreview preview = CreateSurfacePreview(texture);
            if (preview.Thumbnail != null)
            {
                m_SurfacePreviewCache[textureId] = preview;
                return preview;
            }
            return null;
        }

        private void UpdateSurfaceCatalogPreviews(int maxPerFrame)
        {
            if (m_SurfaceCatalogPublished || m_SurfaceCatalogEntries == null || m_SurfaceCatalogBuildTask != null)
            {
                return;
            }

            int processed = 0;
            while (m_SurfacePreviewQueueIndex < m_SurfacePreviewQueue.Count && processed < maxPerFrame)
            {
                SurfacePreviewRequest request = m_SurfacePreviewQueue[m_SurfacePreviewQueueIndex++];
                processed++;
                SurfacePreview preview = GetSurfaceTexturePreview(request.Prefab, request.SurfaceEntity);
                if (preview == null)
                {
                    continue;
                }

                request.CatalogEntry["thumbnail"] = preview.Thumbnail;
                request.CatalogEntry["tooltipThumbnail"] = preview.TooltipThumbnail;
            }

            if (m_SurfacePreviewQueueIndex >= m_SurfacePreviewQueue.Count)
            {
                m_SurfaceCatalog.Update(JSON.Dump(m_SurfaceCatalogEntries));
                m_SurfaceCatalogPublished = true;
            }
        }

        private static string CaptureTexturePreview(Texture source, int size, bool cropToTopLeftQuarter = false)
        {
            if (source == null) return null;
            RenderTexture renderTarget = null;
            Texture2D readback = null;
            RenderTexture previous = RenderTexture.active;
            try
            {
                renderTarget = RenderTexture.GetTemporary(size, size, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                if (cropToTopLeftQuarter)
                {
                    // Generate a sharp thumbnail directly from the source texture's
                    // upper-left UV quadrant. Scaling an already downsampled thumbnail
                    // in the UI would blur it and can distort its aspect ratio.
                    Graphics.Blit(source, renderTarget, new Vector2(0.5f, 0.5f), Vector2.zero);
                }
                else
                {
                    Graphics.Blit(source, renderTarget);
                }
                RenderTexture.active = renderTarget;
                readback = new Texture2D(size, size, TextureFormat.RGBA32, false, false);
                readback.ReadPixels(new Rect(0, 0, size, size), 0, 0, false);
                readback.Apply(false, false);
                byte[] png = readback.EncodeToPNG();
                return "data:image/png;base64," + Convert.ToBase64String(png);
            }
            catch (Exception)
            {
                /* Mod.Log.Warn(exception, "Could not generate a top-down surface texture preview"); */
                return null;
            }
            finally
            {
                RenderTexture.active = previous;
                if (readback != null) UnityEngine.Object.Destroy(readback);
                if (renderTarget != null) RenderTexture.ReleaseTemporary(renderTarget);
            }
        }

        private void TryFixIncorrectModSurfaceNormals(PrefabSystem prefabSystem)
        {
            if (m_ModSurfaceNormalFixCompleted || prefabSystem == null)
            {
                return;
            }

            if (m_SurfaceQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            Dictionary<Entity, string> surfaceMenuPaths = GetSurfaceMenuPaths(prefabSystem);
            var fixedModSurfaceNormals = new List<string>();
            using (NativeArray<Entity> entities = m_SurfaceQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity entity in entities)
                {
                    if (!prefabSystem.TryGetPrefab<SurfacePrefab>(entity, out SurfacePrefab prefab) || prefab == null ||
                        m_CustomSurfacesById.ContainsKey(prefab.GetPrefabID().ToString()))
                    {
                        continue;
                    }

                    string name = prefab.name ?? prefab.GetPrefabID().ToString();
                    if (IsExcludedSurfaceName(name))
                    {
                        continue;
                    }

                    string menuPath = surfaceMenuPaths.TryGetValue(entity, out string registeredMenuPath)
                        ? registeredMenuPath
                        : GetSurfaceMenuPath(prefab);
                    if (string.Equals(menuPath, "In-game asset", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string group = GetSurfaceGroup(prefab, menuPath);
                    if (!IsModSurfaceGroup(group) ||
                        !TryFixIncorrectModSurfaceNormal(prefabSystem, prefab, out string fixedSurfaceName))
                    {
                        continue;
                    }

                    fixedModSurfaceNormals.Add(fixedSurfaceName);
                }
            }

            m_ModSurfaceNormalFixCompleted = true;
            m_ModSurfaceNormalFixFramesToWait = fixedModSurfaceNormals.Count > 0 ? 2 : 0;
            if (fixedModSurfaceNormals.Count > 0)
            {
                /* Mod.Log.InfoFormat(
                    "Incorrect mod surface normal maps fixed before replacement preparation: count={0}, surfaces=[{1}]",
                    fixedModSurfaceNormals.Count,
                    string.Join(", ", fixedModSurfaceNormals)); */
            }
        }

        private void StartSurfaceCatalogBuild()
        {
            PrefabSystem prefabSystem = World.GetExistingSystemManaged<PrefabSystem>();
            if (prefabSystem == null || m_SurfaceQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            EnsureTransparentSurfacePrefab(prefabSystem);
            m_SurfaceCatalogBuildStarted = true;
            StartAreaCatalogBuild(prefabSystem);
            List<Dictionary<string, string>> catalog = new List<Dictionary<string, string>>();
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            Dictionary<Entity, string> surfaceMenuPaths = GetSurfaceMenuPaths(prefabSystem);
            int modSurfaceCount = 0;
            int surfacesWithoutMenuSkipped = 0;
            bool anarchyEnabled = IsAnarchyEnabled();
            bool shouldSuppressTrees = !anarchyEnabled;
            int surfacesWithTreeSuppression = 0;
            using (NativeArray<Entity> entities = m_SurfaceQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity entity in entities)
                {
                    if (!prefabSystem.TryGetPrefab<SurfacePrefab>(entity, out SurfacePrefab prefab) || prefab == null)
                    {
                        continue;
                    }

                    if (shouldSuppressTrees && EntityManager.HasComponent<AreaGeometryData>(entity))
                    {
                        AreaGeometryData geometry = EntityManager.GetComponentData<AreaGeometryData>(entity);
                        if ((geometry.m_Flags & GeometryFlags.ClearArea) == 0)
                        {
                            geometry.m_Flags |= GeometryFlags.ClearArea;
                            EntityManager.SetComponentData(entity, geometry);
                            surfacesWithTreeSuppression++;
                        }
                    }

                    string id = prefab.GetPrefabID().ToString();
                    bool isCustomSurface = m_CustomSurfacesById.TryGetValue(id, out CustomSurfaceInfo customSurface);
                    bool isMod = !isCustomSurface && !prefab.isBuiltin && IsOwnedByMod(prefab);
                    string prefabName = prefab.name ?? id;
                    string name = isCustomSurface
                        ? customSurface.DisplayName
                        : GetMenuDisplayName(prefab) ?? prefabName;
                    bool isTransparentSurface = ReplacementRuleCatalog.IsTransparentSurface(prefabName);
                    if (IsExcludedSurfaceName(prefabName) && !isTransparentSurface && !isCustomSurface)
                    {
                        continue;
                    }

                    if (!seen.Add(id))
                    {
                        continue;
                    }

                    if (isTransparentSurface)
                    {
                        name = ReplacementRuleCatalog.TransparentSurfaceDisplayName;
                    }
                    string assetIcon = isTransparentSurface || isCustomSurface ? null : GetAssetIcon(prefab);
                    string menuPath = isTransparentSurface
                        ? "In-game / Transparent Surface"
                        : isCustomSurface
                            ? customSurface.RelativePath
                        : surfaceMenuPaths.TryGetValue(entity, out string registeredMenuPath)
                            ? registeredMenuPath
                            : GetSurfaceMenuPath(prefab);
                    if (!isTransparentSurface && !isCustomSurface && string.Equals(menuPath, "In-game asset", StringComparison.Ordinal))
                    {
                        surfacesWithoutMenuSkipped++;
                        continue;
                    }

                    string group = isTransparentSurface ? "In-game" : isCustomSurface ? customSurface.Group : GetSurfaceGroup(prefab, menuPath);
                    if (isMod)
                    {
                        modSurfaceCount++;
                    }

                    if (ContainsSpecialIndustry(name) || ContainsSpecialIndustry(menuPath))
                    {
                        /* Mod.Log.InfoFormat(
                            "Special-industry surface catalog candidate: asset='{0}', group='{1}', menuPath='{2}', isBuiltin={3}, isMod={4}",
                            name,
                            group,
                            menuPath,
                            prefab.isBuiltin,
                            isMod); */
                    }

                    var catalogEntry = new Dictionary<string, string>
                    {
                        ["id"] = id,
                        ["entityIndex"] = entity.Index.ToString(),
                        ["entityVersion"] = entity.Version.ToString(),
                        ["name"] = name,
                        ["thumbnail"] = isTransparentSurface
                            ? "coui://replacementsolutions/images/TransparentSurface.svg"
                            : isCustomSurface
                                ? customSurface.Thumbnail
                                : GetSurfaceThumbnail(prefab, assetIcon),
                        ["tooltipThumbnail"] = isTransparentSurface
                            ? "coui://replacementsolutions/images/TransparentSurface.svg"
                            : isCustomSurface
                                ? customSurface.TooltipThumbnail
                                : GetLargeThumbnail(prefab, assetIcon),
                        ["group"] = group,
                        ["menuPath"] = menuPath,
                        ["menuIcon"] = isTransparentSurface || isCustomSurface
                            ? null
                            : assetIcon ?? "Media/Placeholder.svg",
                        ["isMod"] = isMod.ToString(),
                        ["customTexture"] = isCustomSurface.ToString(),
                        ["transparentSurface"] = isTransparentSurface.ToString(),
                    };
                    catalog.Add(catalogEntry);
                    if (!isTransparentSurface && !isCustomSurface)
                    {
                        m_SurfacePreviewQueue.Add(new SurfacePreviewRequest
                        {
                            Prefab = prefab,
                            SurfaceEntity = entity,
                            CatalogEntry = catalogEntry,
                        });
                    }
                }

            }

            /* Mod.Log.InfoFormat(
                "Surface catalog snapshot captured: surfaces={0}, modSurfaces={1}, menuRegisteredSurfaces={2}, surfacesWithoutMenuSkipped={3}, queriedPrefabs={4}, treeSuppressionFlagsAdded={5}, anarchyEnabled={6}",
                catalog.Count,
                modSurfaceCount,
                surfaceMenuPaths.Count,
                surfacesWithoutMenuSkipped,
                m_SurfaceQuery.CalculateEntityCount(),
                surfacesWithTreeSuppression,
                !shouldSuppressTrees); */
            m_SurfaceCatalogEntries = catalog;
            m_SurfaceCatalogBuildTask = Task.Run(() => catalog
                .OrderBy(item => item["name"], StringComparer.CurrentCultureIgnoreCase)
                .ToList())
                .ContinueWith(task => JSON.Dump(task.GetAwaiter().GetResult()), TaskScheduler.Default);
        }

        private bool TryFixIncorrectModSurfaceNormal(PrefabSystem prefabSystem, SurfacePrefab prefab,
            out string fixedSurfaceName)
        {
            fixedSurfaceName = null;
            if (prefab == null || !prefab.TryGet<RenderedArea>(out RenderedArea renderedArea) || renderedArea == null)
            {
                return false;
            }

            TextureAsset sourceAsset = ResolveTextureAsset(renderedArea.m_NormalMap);
            Texture sourceTexture = null;
            Material prefabMaterial = renderedArea.m_Material;
            bool loadedSourceAsset = false;
            string prefabId = prefab.GetPrefabID().ToString();
            try
            {
                if (prefabMaterial != null && prefabMaterial.HasProperty(s_NormalMapProperty))
                {
                    sourceTexture = prefabMaterial.GetTexture(s_NormalMapProperty);
                }
                if (sourceTexture == null && sourceAsset != null)
                {
                    sourceTexture = sourceAsset.Load<Texture2D>(0);
                    loadedSourceAsset = true;
                }
                if (sourceTexture == null)
                {
                    return false;
                }

                if (!SurfaceTextureGpu.HasIncorrectNormalAtCenter(sourceTexture, out _))
                {
                    return false;
                }

                Texture2D transformedTexture = SurfaceTextureGpu.TransformIncorrectNormal(sourceTexture);
                if (transformedTexture == null)
                    return false;

                // Keep the original TextureAsset and its GUID. Every prefab and
                // material that already refers to this map must see the fixed
                // pixels through the ordinary asset-reference path; a new asset
                // in our transient database would not have that guarantee.
                if (sourceAsset != null)
                {
                    sourceAsset.Unload(force: true);
                    loadedSourceAsset = false;
                    sourceAsset.SetData(transformedTexture);
                    renderedArea.m_NormalMap = sourceAsset;
                }

                if (prefabMaterial != null && prefabMaterial.HasProperty(s_NormalMapProperty))
                {
                    // Mutate the material owned by the mod prefab itself. Do not
                    // clone it and do not switch the prefab to OverrideMaterial:
                    // the original material already contains the complete set of
                    // surface maps and shader parameters.
                    prefabMaterial.SetTexture(s_NormalMapProperty, transformedTexture);
                }

                prefabSystem.UpdatePrefab(prefab);
                fixedSurfaceName = prefab.name + " [" + prefabId + "]";
                return true;
            }
            catch (Exception /* exception */)
            {
                /* Mod.Log.Error(exception,
                    "Could not replace an incorrect mod surface normal map in prefab '" + prefab.name + "'"); */;
                return false;
            }
            finally
            {
                if (loadedSourceAsset)
                    sourceAsset.Unload();
            }
        }

        private void EnsureTransparentSurfacePrefab(PrefabSystem prefabSystem)
        {
            if (m_TransparentSurfaceInitializationAttempted)
            {
                return;
            }

            m_TransparentSurfaceInitializationAttempted = true;
            m_AreaBatchSystem = World.GetOrCreateSystemManaged<AreaBatchSystem>();
            try
            {
                using (NativeArray<Entity> entities = m_SurfaceQuery.ToEntityArray(Allocator.Temp))
                {
                    foreach (Entity entity in entities)
                    {
                        if (!prefabSystem.TryGetPrefab<SurfacePrefab>(entity, out SurfacePrefab existing) ||
                            existing == null ||
                            !ReplacementRuleCatalog.IsTransparentSurface(existing.name))
                        {
                            continue;
                        }

                        m_TransparentSurfaceEntity = entity;
                        return;
                    }

                    SurfacePrefab template = null;
                    Entity templateEntity = Entity.Null;
                    foreach (Entity entity in entities)
                    {
                        if (!prefabSystem.TryGetPrefab<SurfacePrefab>(entity, out SurfacePrefab candidate) || candidate == null ||
                            !string.Equals(candidate.name, ReplacementRuleCatalog.TransparentSurfaceTemplateName, StringComparison.OrdinalIgnoreCase) ||
                            !candidate.TryGet<RenderedArea>(out RenderedArea rendered) || rendered == null)
                        {
                            continue;
                        }

                        template = candidate;
                        templateEntity = entity;
                        break;
                    }

                    // Missing Area is the intended structural template. Keep a
                    // fallback for game versions/mod combinations where it is not
                    // exposed through the prefab query.
                    if (template == null)
                    foreach (Entity entity in entities)
                    {
                        if (!prefabSystem.TryGetPrefab<SurfacePrefab>(entity, out SurfacePrefab candidate) || candidate == null ||
                            candidate.TryGet<RenderedArea>(out RenderedArea rendered) == false || rendered == null)
                        {
                            continue;
                        }

                        template = candidate;
                        templateEntity = entity;
                        break;
                    }

                    if (template == null)
                    {
                        /* Mod.Log.Warn("Transparent surface initialization skipped: no RenderedArea surface template found"); */
                        return;
                    }

                    SurfacePrefab transparent = (SurfacePrefab)template.Clone(ReplacementRuleCatalog.TransparentSurfacePrefabName);
                    transparent.Remove<UIObject>();
                    if (!transparent.TryGet<RenderedArea>(out RenderedArea transparentRendered) || transparentRendered == null)
                    {
                        /* Mod.Log.Warn("Transparent surface initialization skipped: cloned template has no RenderedArea"); */
                        return;
                    }

                    transparentRendered.m_Version = RenderedArea.Version.OverrideMaterial;
                    transparentRendered.m_BaseColor = Color.clear;
                    transparent.m_Color = Color.clear;
                    transparent.m_EdgeColor = Color.clear;
                    transparent.m_SelectionColor = Color.clear;
                    transparent.m_SelectionEdgeColor = Color.clear;

                    // Use an available area material only to reuse its shader;
                    // the transparent prefab does not copy or assign texture maps.
                    Material sourceMaterial = transparentRendered.m_Material;
                    if (sourceMaterial == null && EntityManager.HasComponent<RenderedAreaData>(templateEntity))
                    {
                        int batchIndex = EntityManager.GetComponentData<RenderedAreaData>(templateEntity).m_BatchIndex;
                        if (m_AreaBatchSystem.GetAreaBatch(batchIndex, out _, out _, out _, out Material batchMaterial, out _, out _, out _) &&
                            batchMaterial != null)
                        {
                            sourceMaterial = batchMaterial;
                        }
                    }

                    // Some built-in surface prefabs do not have RenderedAreaData
                    // yet when the catalog is built. In that case the prefab's
                    // material is null and its batch index is not usable, but an
                    // already-created area batch still provides a compatible
                    // area shader/material template.
                    if (sourceMaterial == null && m_AreaBatchSystem != null)
                    {
                        for (int batchIndex = 0; batchIndex < m_AreaBatchSystem.GetBatchCount(); batchIndex++)
                        {
                            if (!m_AreaBatchSystem.GetAreaBatch(batchIndex, out _, out _, out _, out Material batchMaterial, out _, out _, out _) ||
                                batchMaterial == null)
                            {
                                continue;
                            }

                            sourceMaterial = batchMaterial;
                            break;
                        }
                    }

                    if (sourceMaterial != null)
                    {
                        // Do not clone the Missing Area material itself. A clone
                        // would inherit its textures and lighting properties and
                        // could remain visible even with a clear base color.
                        // Reuse only the compatible area shader and initialize a
                        // fresh material with explicitly transparent properties.
                        Material transparentMaterial = new Material(sourceMaterial.shader)
                        {
                            name = "ATR Transparent Surface Material",
                            renderQueue = 3000,
                        };
                        transparentMaterial.SetColor("_BaseColor", Color.clear);
                        if (transparentMaterial.HasProperty("_Color"))
                        {
                            transparentMaterial.SetColor("_Color", Color.clear);
                        }
                        if (transparentMaterial.HasProperty("_EmissionColor"))
                        {
                            transparentMaterial.SetColor("_EmissionColor", Color.clear);
                        }
                        if (transparentMaterial.HasProperty("_SpecColor"))
                        {
                            transparentMaterial.SetColor("_SpecColor", Color.clear);
                        }
                        if (transparentMaterial.HasProperty("_Metallic"))
                        {
                            transparentMaterial.SetFloat("_Metallic", 0f);
                        }
                        if (transparentMaterial.HasProperty("_Smoothness"))
                        {
                            transparentMaterial.SetFloat("_Smoothness", 0f);
                        }
                        transparentMaterial.SetFloat("_SurfaceType", 1f);
                        transparentMaterial.SetFloat("_AlphaCutoffEnable", 0f);
                        transparentMaterial.SetFloat("_BlendMode", 0f);
                        transparentMaterial.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                        transparentMaterial.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                        transparentMaterial.SetInt("_ZWrite", 0);
                        transparentMaterial.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                        transparentRendered.m_Material = transparentMaterial;
                    }
                    if (!prefabSystem.AddPrefab(transparent))
                    {
                        /* Mod.Log.Warn("Transparent surface initialization failed: PrefabSystem.AddPrefab returned false"); */
                        return;
                    }

                    m_TransparentSurfaceEntity = prefabSystem.GetEntity(transparent);
                    // AddPrefab creates the prefab entity, while UpdatePrefab queues
                    // the normal prefab-update path that initializes dependent
                    // RenderedAreaData/AreaBatch state for the new surface.
                    prefabSystem.UpdatePrefab(transparent);
                    /* Mod.Log.InfoFormat(
                        "Transparent surface registered: entity={0}, prefabId='{1}'",
                        m_TransparentSurfaceEntity,
                        transparent.GetPrefabID()); */
                }
            }
            catch (Exception)
            {
                /* Mod.Log.Error(exception, "Transparent surface initialization failed"); */
            }
        }

        // The in-game Areas menu groups specialized-industry areas (extractors,
        // forestry, oil, ore, farming, fishing) under a single tab. We locate
        // that tab the same way the mod already locates a surface's menu tab
        // (GetSurfaceMenuPaths / GetSurfaceMenuPath): walk every asset menu,
        // read its category buffer, and for each category read its item buffer.
        // An item is kept only when it resolves to an AreaPrefab (LotPrefab
        // derives from it) and its category is the specialized-industry tab.
        // This filter is scoped to the area catalog only and never touches the
        // surface catalog.
        private void StartAreaCatalogBuild(PrefabSystem prefabSystem)
        {
            // This runs from StartSurfaceCatalogBuild before the surface loop.
            // A throw here would abort the whole surface catalog (and with it
            // the mod surfaces), so guard the entire body and never propagate.
            try
            {
                BuildAreaCatalog(prefabSystem);
            }
            catch (Exception exception)
            {
                Mod.Log.Error(exception, "Area catalog build failed (surface catalog unaffected)");
                m_AreaCatalogIndustryCount = 0;
                m_AreaCatalogBuildTask = Task.Run(() => JSON.Dump(new List<Dictionary<string, string>>()));
            }
        }

        private void BuildAreaCatalog(PrefabSystem prefabSystem)
        {
            List<Dictionary<string, string>> catalog = new List<Dictionary<string, string>>();
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            EntityManager entityManager = prefabSystem.World.EntityManager;
            List<string> diagnostics = new List<string>();

            // Original enumeration, restored from before any filtering was
            // added: walk every asset menu, each of its categories, and every
            // item the category lists - exactly how the area dialog was first
            // populated. No type filter (is AreaPrefab) and no component
            // filter (ExtractorAreaData/StorageAreaData) is applied to the
            // items; those were later, wrong additions. The only extra test is
            // the menu-visibility flag below.
            using (EntityQuery query = entityManager.CreateEntityQuery(
                       ComponentType.ReadOnly<PrefabData>(),
                       ComponentType.ReadOnly<UIAssetMenuData>(),
                       ComponentType.ReadOnly<UIGroupElement>()))
            using (NativeArray<Entity> menuEntities = query.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity menuEntity in menuEntities)
                {
                    if (!prefabSystem.TryGetPrefab<UIAssetMenuPrefab>(menuEntity, out UIAssetMenuPrefab menu) || menu == null)
                    {
                        continue;
                    }

                    DynamicBuffer<UIGroupElement> categories = entityManager.GetBuffer<UIGroupElement>(menuEntity, true);
                    foreach (UIGroupElement categoryEntry in categories)
                    {
                        if (!prefabSystem.TryGetPrefab<UIAssetCategoryPrefab>(categoryEntry.m_Prefab, out UIAssetCategoryPrefab category) ||
                            category == null)
                        {
                            continue;
                        }

                        string menuName = menu.name ?? string.Empty;
                        string categoryName = category.name ?? string.Empty;
                        string localizedCategory = GetLocalizedPrefabName(category, "SubServices.NAME");
                        if (!IsSpecializedIndustryCategory(menuName, categoryName, localizedCategory))
                        {
                            continue;
                        }

                        string localizedMenu = GetLocalizedPrefabName(category.m_Menu, "Services.NAME");

                        DynamicBuffer<UIGroupElement> items = entityManager.GetBuffer<UIGroupElement>(categoryEntry.m_Prefab, true);
                        int bufferCount = 0;
                        int keptForCategory = 0;
                        List<string> hiddenForCategory = new List<string>();
                        List<string> keptForCategoryNames = new List<string>();
                        List<string> signaturesForCategory = new List<string>();
                        foreach (UIGroupElement itemEntry in items)
                        {
                            if (!prefabSystem.TryGetPrefab<PrefabBase>(itemEntry.m_Prefab, out PrefabBase prefab) ||
                                prefab == null)
                            {
                                continue;
                            }

                            bufferCount++;

                            // Component signature: dump which of the candidate
                            // area/zone/building components each buffer item
                            // carries, plus the RAW UIObjectData.m_Group entity
                            // (the game's IsMatchingAssetCategory compares this
                            // raw group, not the merged one), so one retest
                            // reveals what separates the areas the game shows
                            // from the extras it hides.
                            Entity itemEntity = itemEntry.m_Prefab;
                            string rawGroup = "<none>";
                            if (entityManager.HasComponent<UIObjectData>(itemEntity))
                            {
                                UIObjectData itemObjectData = entityManager.GetComponentData<UIObjectData>(itemEntity);
                                if (itemObjectData.m_Group != Entity.Null &&
                                    entityManager.HasComponent<PrefabData>(itemObjectData.m_Group))
                                {
                                    rawGroup = prefabSystem.GetPrefab<PrefabBase>(itemObjectData.m_Group).name ?? string.Empty;
                                }
                            }
                            if (signaturesForCategory.Count < 40)
                            {
                                signaturesForCategory.Add(string.Format("{0} '{1}' [rawGroup={2} Zone={3} Area={4} Extractor={5} Storage={6} Building={7} Placeholder={8} Placeable={9} Unlock={10}]",
                                    prefab.GetType().Name, prefab.name, rawGroup,
                                    entityManager.HasComponent<ZoneData>(itemEntity) ? "Y" : "-",
                                    entityManager.HasComponent<AreaData>(itemEntity) ? "Y" : "-",
                                    entityManager.HasComponent<ExtractorAreaData>(itemEntity) ? "Y" : "-",
                                    entityManager.HasComponent<StorageAreaData>(itemEntity) ? "Y" : "-",
                                    entityManager.HasComponent<BuildingData>(itemEntity) ? "Y" : "-",
                                    entityManager.HasComponent<PlaceholderBuildingData>(itemEntity) ? "Y" : "-",
                                    entityManager.HasComponent<PlaceableObjectData>(itemEntity) ? "Y" : "-",
                                    entityManager.HasComponent<UnlockRequirement>(itemEntity) ? "Y" : "-"));
                            }

                            // Which tab the game actually shows an item under is
                            // decided by the item's OWN resolved category
                            // (UIAssetCategoryMerge.Resolve(uiObject.m_Group)),
                            // not by the category whose buffer happens to list
                            // it (Game.decompiled.cs ~808527). So an item that
                            // is listed here but whose UIObject resolves to a
                            // different category belongs to that other tab and
                            // must not appear under this one. Keep only items
                            // whose resolved category is exactly this category.
                            bool hasUiObject = prefab.TryGet<UIObject>(out UIObject uiObject) &&
                                               uiObject != null &&
                                               uiObject.m_Group != null;
                            UIAssetCategoryPrefab resolved = hasUiObject
                                ? UIAssetCategoryMerge.Resolve(uiObject.m_Group) as UIAssetCategoryPrefab
                                : null;

                            // The game's zone menu (the "Specialized Industry"
                            // tab) is populated by m_UnlockableZoneQuery
                            // (Game.decompiled.cs ~241089): an item appears
                            // there only when it carries [ZoneData +
                            // UnlockRequirement] OR [PlaceholderBuildingData +
                            // PlaceableObjectData + UnlockRequirement]. The
                            // offshore rigs and hub-storage facilities this
                            // category's buffer also lists are plain buildings
                            // (BuildingData only, no PlaceholderBuildingData)
                            // — the game shows them in the Buildings menu, not
                            // here. The per-item signature dump confirmed
                            // PlaceholderBuildingData is the ONLY field that
                            // separates the 12 area placeholders from the 8
                            // extras (rawGroup/Zone/Area/Extractor/Storage/
                            // Building/Placeable/Unlock are identical).
                            bool zoneMenuEligible =
                                (entityManager.HasComponent<ZoneData>(itemEntity) &&
                                 entityManager.HasComponent<UnlockRequirement>(itemEntity)) ||
                                (entityManager.HasComponent<PlaceholderBuildingData>(itemEntity) &&
                                 entityManager.HasComponent<PlaceableObjectData>(itemEntity) &&
                                 entityManager.HasComponent<UnlockRequirement>(itemEntity));
                            bool visible = zoneMenuEligible && resolved != null && resolved == category;

                            if (!visible)
                            {
                                if (hiddenForCategory.Count < 40)
                                {
                                    string groupName = hasUiObject ? (uiObject.m_Group.name ?? string.Empty) : "<none>";
                                    string resolvedName = resolved != null ? (resolved.name ?? string.Empty) : "<unresolved>";
                                    string menuOfResolved = resolved?.m_Menu != null ? (resolved.m_Menu.name ?? string.Empty) : "<no menu>";
                                    hiddenForCategory.Add(string.Format("{0} '{1}' [zoneMenuEligible={2} group={3} resolved={4} menu={5}]",
                                        prefab.GetType().Name, prefab.name, zoneMenuEligible ? "Y" : "-", groupName, resolvedName, menuOfResolved));
                                }
                                continue;
                            }

                            if (AddAreaCatalogEntry(catalog, seen, prefab, localizedCategory, localizedMenu))
                            {
                                keptForCategory++;
                                if (keptForCategoryNames.Count < 40)
                                {
                                    string resolvedName = resolved != null ? (resolved.name ?? string.Empty) : "<unresolved>";
                                    keptForCategoryNames.Add(string.Format("{0} '{1}' [resolved={2}]", prefab.GetType().Name, prefab.name, resolvedName));
                                }
                            }
                        }

                        diagnostics.Add(string.Format("MATCH menu='{0}' category='{1}' localized='{2}' buffer={3} kept={4} hidden={5}",
                            menuName, categoryName, localizedCategory, bufferCount, keptForCategory, hiddenForCategory.Count));
                        if (signaturesForCategory.Count > 0)
                        {
                            diagnostics.Add("      items: " + string.Join(" | ", signaturesForCategory));
                        }
                        if (keptForCategoryNames.Count > 0)
                        {
                            diagnostics.Add("      kept: " + string.Join(", ", keptForCategoryNames));
                        }
                        if (hiddenForCategory.Count > 0)
                        {
                            diagnostics.Add("      hidden: " + string.Join(", ", hiddenForCategory));
                        }
                    }
                }
            }

            Mod.Log.InfoFormat("Area catalog: {0} areas total:\n{1}",
                catalog.Count, string.Join("\n", diagnostics));

            m_AreaCatalogIndustryCount = catalog.Count;
            m_AreaCatalogBuildTask = Task.Run(() => JSON.Dump(catalog));
        }

        // Adds one area to the catalog unless it is a placeholder or already
        // present. Returns true when a new entry was added.
        private static bool AddAreaCatalogEntry(
            List<Dictionary<string, string>> catalog,
            HashSet<string> seen,
            PrefabBase prefab,
            string localizedCategory,
            string localizedMenu)
        {
            string displayName = GetIndustryMenuDisplayName(prefab);
            if (IsExcludedIndustryEntry(prefab.name))
            {
                return false;
            }

            string id = prefab.GetPrefabID().ToString();
            if (!seen.Add(id))
            {
                return false;
            }

            string icon = ImageSystem.GetIcon(prefab);
            if (string.IsNullOrWhiteSpace(icon))
            {
                icon = ImageSystem.GetThumbnail(prefab);
            }

            catalog.Add(new Dictionary<string, string>
            {
                ["id"] = id,
                ["name"] = displayName ?? id,
                ["thumbnail"] = icon ?? "Media/Placeholder.svg",
                ["tooltipThumbnail"] = icon ?? "Media/Placeholder.svg",
                ["group"] = localizedCategory,
                ["menuPath"] = string.IsNullOrEmpty(localizedMenu) ? localizedCategory : localizedMenu + " / " + localizedCategory,
                ["isMod"] = (!prefab.isBuiltin).ToString(),
            });
            return true;
        }

        // Identifies the specialized-industry tab. Matches the stable internal
        // asset name ("...Extractor...") and, as a fallback for renamed assets,
        // the localized wording ("Specialized Industry"). Deliberately does not
        // match plain industrial/office/residential/commercial zones.
        private static bool IsSpecializedIndustryCategory(string menuName, string categoryName, string localizedCategory)
        {
            foreach (string candidate in new[] { categoryName, localizedCategory })
            {
                if (string.IsNullOrEmpty(candidate))
                {
                    continue;
                }

                if (candidate.IndexOf("extractor", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }

                bool special = candidate.IndexOf("special", StringComparison.OrdinalIgnoreCase) >= 0;
                bool industry = candidate.IndexOf("industr", StringComparison.OrdinalIgnoreCase) >= 0;
                if (special && industry)
                {
                    return true;
                }
            }

            return false;
        }

        private static string GetLocalizedPrefabName(PrefabBase prefab, string keyPrefix)
        {
            if (prefab == null || string.IsNullOrEmpty(prefab.name))
            {
                return string.Empty;
            }

            string localeId = keyPrefix + "[" + prefab.name + "]";
            GameManager gameManager = GameManager.instance;
            string displayName = null;
            if (gameManager?.localizationManager?.activeDictionary != null &&
                gameManager.localizationManager.activeDictionary.TryGetValue(localeId, out string localizedName) &&
                !string.IsNullOrWhiteSpace(localizedName) &&
                !string.Equals(localizedName, localeId, StringComparison.Ordinal))
            {
                displayName = localizedName;
            }

            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = prefab.name;
            }

            return displayName.Trim();
        }

        private static string GetMenuDisplayName(PrefabBase prefab)
        {
            if (prefab == null)
            {
                return null;
            }

            string localeId = "Assets.NAME[" + prefab.name + "]";
            GameManager gameManager = GameManager.instance;
            string displayName = null;
            if (gameManager?.localizationManager?.activeDictionary != null &&
                gameManager.localizationManager.activeDictionary.TryGetValue(localeId, out string localizedName) &&
                !string.IsNullOrWhiteSpace(localizedName) &&
                !string.Equals(localizedName, localeId, StringComparison.Ordinal))
            {
                displayName = localizedName;
            }

            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = prefab.name;
            }

            return displayName.Trim();
        }

        private static string GetIndustryMenuDisplayName(PrefabBase prefab)
        {
            string displayName = GetMenuDisplayName(prefab);
            return displayName?.Replace("Placeholder", string.Empty).Trim();
        }

        private static bool IsExcludedIndustryEntry(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return true;
            }

            string normalizedName = new string(name.Where(character => !char.IsWhiteSpace(character)).ToArray());
            return string.Equals(normalizedName, "AquacultureAreaPlaceholder-Water", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(normalizedName, "OffshoreOilIndustryPlaceholder", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsExcludedSurfaceName(string name)
        {
            return name.EndsWith("Placeholder", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "Clip Surface", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "Surface Area", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "Missing Area", StringComparison.OrdinalIgnoreCase);
        }

        private static string GetSurfaceGroup(SurfacePrefab prefab, string menuPath)
        {
            string name = prefab.name ?? string.Empty;
            if (ContainsSpecialIndustry(name) || ContainsSpecialIndustry(menuPath))
            {
                return "Special Industries";
            }

            if (IsOwnedByMod(prefab))
            {
                return GetModDisplayName(prefab) ?? menuPath;
            }

            return "In-game";
        }

        private static bool IsModSurfaceGroup(string group)
        {
            return !string.IsNullOrWhiteSpace(group) &&
                   !string.Equals(group, "In-game", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(group, "Area", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(group, "Areas", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(group, "Special Industries", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsOwnedByMod(SurfacePrefab prefab)
        {
            return prefab != null && (FindOwningMod(prefab) != null || GetModFolderName(prefab.asset?.path) != null);
        }

        private bool IsAnarchyEnabled()
        {
            foreach (ComponentSystemBase system in World.Systems)
            {
                Type type = system.GetType();
                if (!string.Equals(type.FullName, "Anarchy.Systems.Common.AnarchyUISystem", StringComparison.Ordinal))
                {
                    continue;
                }

                PropertyInfo property = type.GetProperty("AnarchyEnabled", BindingFlags.Instance | BindingFlags.Public);
                return property != null && property.PropertyType == typeof(bool) &&
                       property.GetValue(system, null) is bool enabled && enabled;
            }

            return false;
        }

        private static bool ContainsSpecialIndustry(string value)
        {
            return GetSpecialIndustryName(value) != null;
        }

        private static string GetSpecialIndustryName(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return null;
            }

            string[] segments = value.Split(new[] { '/', '\\', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string segment in segments)
            {
                if (segment.Equals("Agriculture", StringComparison.OrdinalIgnoreCase)) return "Agriculture";
                if (segment.Equals("Forestry", StringComparison.OrdinalIgnoreCase)) return "Forestry";
                if (segment.Equals("Oil", StringComparison.OrdinalIgnoreCase)) return "Oil";
                if (segment.Equals("Ore", StringComparison.OrdinalIgnoreCase)) return "Ore";
                if (segment.Equals("Fish", StringComparison.OrdinalIgnoreCase) ||
                    segment.Equals("Fishery", StringComparison.OrdinalIgnoreCase) ||
                    segment.Equals("Fisheries", StringComparison.OrdinalIgnoreCase) ||
                    segment.Equals("Fishing", StringComparison.OrdinalIgnoreCase)) return "Fishing";
            }

            return value.IndexOf("Special Industries", StringComparison.OrdinalIgnoreCase) >= 0
                ? "Special Industries"
                : null;
        }

        private static string GetSurfaceMenuPath(SurfacePrefab prefab)
        {
            if (prefab != null && prefab.TryGet<UIObject>(out UIObject uiObject) && uiObject?.m_Group != null)
            {
                if (uiObject.m_Group is UIAssetCategoryPrefab category && category.m_Menu != null)
                {
                    return category.m_Menu.name + " / " + category.name;
                }

                return uiObject.m_Group.name;
            }

            return "In-game asset";
        }

        private Dictionary<Entity, string> GetSurfaceMenuPaths(PrefabSystem prefabSystem)
        {
            Dictionary<Entity, string> menuPaths = new Dictionary<Entity, string>();
            EntityManager entityManager = prefabSystem.World.EntityManager;
            using (EntityQuery query = entityManager.CreateEntityQuery(
                       ComponentType.ReadOnly<PrefabData>(),
                       ComponentType.ReadOnly<UIAssetMenuData>(),
                       ComponentType.ReadOnly<UIGroupElement>()))
            using (NativeArray<Entity> menus = query.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity menuEntity in menus)
                {
                    if (!prefabSystem.TryGetPrefab<UIAssetMenuPrefab>(menuEntity, out UIAssetMenuPrefab menu) || menu == null)
                    {
                        continue;
                    }

                    DynamicBuffer<UIGroupElement> categories = entityManager.GetBuffer<UIGroupElement>(menuEntity, true);
                    foreach (UIGroupElement categoryEntry in categories)
                    {
                        if (!prefabSystem.TryGetPrefab<UIAssetCategoryPrefab>(categoryEntry.m_Prefab, out UIAssetCategoryPrefab category) ||
                            category == null)
                        {
                            continue;
                        }

                        DynamicBuffer<UIGroupElement> menuEntries = entityManager.GetBuffer<UIGroupElement>(categoryEntry.m_Prefab, true);
                        string path = menu.name + " / " + category.name;
                        foreach (UIGroupElement menuEntry in menuEntries)
                        {
                            if (prefabSystem.TryGetPrefab<SurfacePrefab>(menuEntry.m_Prefab, out SurfacePrefab surface) && surface != null)
                            {
                                menuPaths[menuEntry.m_Prefab] = path;
                            }
                        }
                    }
                }
            }

            // Some built-in surfaces have a registered UIObjectData group even
            // when a category buffer does not list them directly. Resolve that
            // group through the same category-to-menu relationship used by the
            // asset browser.
            using (NativeArray<Entity> surfaces = m_SurfaceQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity surfaceEntity in surfaces)
                {
                    if (!entityManager.HasComponent<UIObjectData>(surfaceEntity))
                    {
                        continue;
                    }

                    Entity groupEntity = entityManager.GetComponentData<UIObjectData>(surfaceEntity).m_Group;
                    if (!prefabSystem.TryGetPrefab<UIAssetCategoryPrefab>(groupEntity, out UIAssetCategoryPrefab category) ||
                        category == null || category.m_Menu == null)
                    {
                        continue;
                    }

                    menuPaths[surfaceEntity] = category.m_Menu.name + " / " + category.name;
                }
            }

            return menuPaths;
        }

        private static string GetLargeThumbnail(SurfacePrefab prefab, string icon)
        {
            if (!string.IsNullOrWhiteSpace(icon))
            {
                return icon;
            }

            return ImageSystem.GetThumbnail(prefab) is string thumbnail &&
                   !string.IsNullOrWhiteSpace(thumbnail) &&
                   !thumbnail.StartsWith("thumbnail://", StringComparison.OrdinalIgnoreCase)
                ? thumbnail
                : prefab.thumbnailUrl + "?width=512&height=512";
        }

        private static string GetSurfaceThumbnail(SurfacePrefab prefab, string icon)
        {
            return icon ?? ImageSystem.GetThumbnail(prefab) ?? "Media/Placeholder.svg";
        }

        private static string GetAssetIcon(PrefabBase prefab)
        {
            // Asset Icon Library uses coui://ail/ for files in its thumbnail
            // roots. Since the recent library update, some files are named
            // with the full prefab id and some existing packs still use the
            // prefab name. Probe both forms and all supported image types.
            if (prefab == null)
            {
                return null;
            }

            string prefabType = prefab.GetType().Name;
            string prefabId = prefab.GetPrefabID().ToString();
            string[] iconStems =
            {
                prefabType + "." + prefab.name,
                prefabType + "." + prefabId,
            };
            string[] extensions = { ".svg", ".png", ".jpg", ".jpeg" };
            string iconRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AppData", "LocalLow", "Colossal Order", "Cities Skylines II", "ModsData",
                "AssetIconLibrary");
            string[] thumbnailRoots =
            {
                Path.Combine(iconRoot, ".Thumbnails"),
                Path.Combine(iconRoot, ".CustomThumbnails"),
                Path.Combine(iconRoot, "CustomThumbnails"),
            };

            foreach (string thumbnailRoot in thumbnailRoots)
            {
                foreach (string stem in iconStems)
                {
                    foreach (string extension in extensions)
                    {
                        string iconName = stem + extension;
                        if (File.Exists(Path.Combine(thumbnailRoot, iconName)))
                        {
                            return "coui://ail/" + iconName;
                        }
                    }
                }
            }

            string icon = ImageSystem.GetIcon(prefab);
            return string.IsNullOrWhiteSpace(icon) ? null : icon;
        }

        private static string GetModDisplayName(SurfacePrefab prefab)
        {
            ModManager.ModInfo owner = FindOwningMod(prefab);
            if (owner != null)
            {
                string ownerDisplayName = owner.asset.GetMeta().displayName;
                if (!string.IsNullOrWhiteSpace(ownerDisplayName))
                {
                    return ownerDisplayName;
                }

                if (!string.IsNullOrWhiteSpace(owner.asset.name))
                {
                    return owner.asset.name;
                }
            }

            if (prefab.asset != null)
            {
                string displayName = prefab.asset.GetMeta().displayName;
                if (!string.IsNullOrWhiteSpace(displayName))
                {
                    string assetSuffix = GetModAssetNameSuffix(prefab);
                    if (!string.IsNullOrEmpty(assetSuffix) &&
                        displayName.EndsWith(assetSuffix, StringComparison.OrdinalIgnoreCase))
                    {
                        displayName = displayName.Substring(0, displayName.Length - assetSuffix.Length).TrimEnd();
                    }

                    return displayName;
                }
            }

            string modFolder = GetModFolderName(prefab.asset?.path);
            if (modFolder != null && GameManager.instance?.modManager != null)
            {
                foreach (ModManager.ModInfo mod in GameManager.instance.modManager)
                {
                    if (string.Equals(GetModFolderName(mod.asset?.path), modFolder, StringComparison.OrdinalIgnoreCase))
                    {
                        string displayName = mod.asset.GetMeta().displayName;
                        if (!string.IsNullOrWhiteSpace(displayName))
                        {
                            return displayName;
                        }
                    }
                }
            }

            return null;
        }

        private static string GetModAssetNameSuffix(SurfacePrefab prefab)
        {
            if (prefab.TryGet<UIObject>(out UIObject uiObject) &&
                !string.IsNullOrWhiteSpace(uiObject?.m_Group?.name))
            {
                return " " + uiObject.m_Group.name + " " + prefab.name;
            }

            return " " + prefab.name;
        }

        private static string GetModFolderName(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            string directory = Path.GetDirectoryName(path);
            while (!string.IsNullOrEmpty(directory))
            {
                string name = Path.GetFileName(directory);
                int separator = name.IndexOf('_');
                if (separator > 0 && int.TryParse(name.Substring(0, separator), out _))
                {
                    return name.Substring(0, separator);
                }

                directory = Path.GetDirectoryName(directory);
            }

            return null;
        }

        private static string GetModId(SurfacePrefab prefab)
        {
            if (prefab.asset != null)
            {
                string platformId = prefab.asset.GetMeta().platformID;
                if (!string.IsNullOrWhiteSpace(platformId))
                {
                    return platformId;
                }
            }

            ModManager.ModInfo owner = FindOwningMod(prefab);
            if (owner?.asset != null)
            {
                string ownerPlatformId = owner.asset.GetMeta().platformID;
                if (!string.IsNullOrWhiteSpace(ownerPlatformId))
                {
                    return ownerPlatformId;
                }

                string ownerFolderId = GetModFolderName(owner.asset.path);
                if (!string.IsNullOrWhiteSpace(ownerFolderId))
                {
                    return ownerFolderId;
                }
            }

            return GetModFolderName(prefab.asset?.path);
        }

        private static ModManager.ModInfo FindOwningMod(SurfacePrefab prefab)
        {
            string sourceName = prefab.asset?.GetMeta().displayName;
            if (string.IsNullOrWhiteSpace(sourceName))
            {
                sourceName = prefab.name;
            }

            ModManager modManager = GameManager.instance?.modManager;
            if (modManager == null || string.IsNullOrWhiteSpace(sourceName))
            {
                return null;
            }

            ModManager.ModInfo bestMatch = null;
            int bestMatchLength = 0;
            foreach (ModManager.ModInfo mod in modManager)
            {
                if (mod?.asset == null)
                {
                    continue;
                }

                string[] possibleNames =
                {
                    mod.asset.name,
                    mod.asset.GetMeta().displayName,
                };
                foreach (string possibleName in possibleNames)
                {
                    if (string.IsNullOrWhiteSpace(possibleName) || possibleName.Length <= bestMatchLength ||
                        !sourceName.StartsWith(possibleName, StringComparison.OrdinalIgnoreCase) ||
                        (sourceName.Length > possibleName.Length && !char.IsWhiteSpace(sourceName[possibleName.Length])))
                    {
                        continue;
                    }

                    bestMatch = mod;
                    bestMatchLength = possibleName.Length;
                }
            }

            return bestMatch;
        }

        private void SetSurfacePickerPosition(string value)
        {
            string[] parts = value?.Split(',');
            if (parts == null || parts.Length != 2 ||
                !int.TryParse(parts[0], out int x) || !int.TryParse(parts[1], out int y) ||
                Mod.Settings == null)
            {
                return;
            }

            Mod.Settings.SurfacePickerX = x;
            Mod.Settings.SurfacePickerY = y;
            Mod.Settings.ApplyAndSave();
            m_SurfacePickerX.Update(x);
            m_SurfacePickerY.Update(y);
        }

        private void SetSurfacePickerSize(string value)
        {
            string[] parts = value?.Split(',');
            if (parts == null || parts.Length != 2 ||
                !int.TryParse(parts[0], out int width) || !int.TryParse(parts[1], out int height) ||
                Mod.Settings == null)
            {
                return;
            }

            width = Math.Max(520, Math.Min(width, 1800));
            height = Math.Max(360, Math.Min(height, 1300));
            Mod.Settings.SurfacePickerWidth = width;
            Mod.Settings.SurfacePickerHeight = height;
            Mod.Settings.ApplyAndSave();
            m_SurfacePickerWidth.Update(width);
            m_SurfacePickerHeight.Update(height);
        }

        private void SetSurfacePickerCollapsedGroups(string value)
        {
            if (Mod.Settings == null)
            {
                return;
            }

            string json = string.IsNullOrWhiteSpace(value) ? "{}" : value;
            Mod.Settings.SurfacePickerCollapsedGroupsJson = json;
            Mod.Settings.ApplyAndSave();
            m_SurfacePickerCollapsedGroups.Update(json);
        }

    }
}
