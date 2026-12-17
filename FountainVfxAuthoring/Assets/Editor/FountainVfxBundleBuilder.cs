using System;
using System.Collections;
using System.Linq;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using UnityEngine.VFX;

public static class FountainVfxBundleBuilder
{
    private const string AssetPath = "Assets/Effects/FountainWaterJet.vfx";
    private const string DropletTexturePath = "Assets/Effects/WaterDroplet.png";
    private const string DropletRefractionTexturePath = "Assets/Effects/WaterDropletRefraction.png";
    private const string DropletRefractionFullTexturePath = "Assets/Effects/WaterDropletRefractionFull.png";
    private const string FoamTexturePath = "Assets/Effects/FountainFoam.png";
    private const string FoamNormalTexturePath = "Assets/Effects/FountainFoamNormal.png";
    private const string PipelineAssetPath = "Assets/Settings/FountainAuthoringHDRP.asset";
    private const string BundleName = "fountainwaterjet";
    private const string DefaultParticleTextureGuid = "276d9e395ae18fe40a9b4988549f2349";
    private const float FountainJetOriginY = 0.65f;
    // The impact plane sits just above the ground.
    private const float SafetyPlaneLocalY = 0.1f;
    private static byte[] s_DropletAlphaMask;

    [MenuItem("Tools/Fountain VFX/Build graph bundle")]
    public static void BuildFromMenu()
    {
        EnsureGraphAsset();
        BuildBundle();
    }

    public static void BuildFromCommandLine()
    {
        try
        {
            EnsureGraphAsset();
            BuildBundle();
            EditorApplication.Exit(0);
        }
        catch (Exception exception)
        {
            Debug.LogException(exception);
            EditorApplication.Exit(1);
        }
    }

    private static void EnsureGraphAsset()
    {
        EnsureHdrpPipeline();
        EnsureDropletTexture();
        EnsureDropletRefractionTexture();
        EnsureFoamTextures();

        if (!File.Exists(AssetPath))
        {
            Directory.CreateDirectory("Assets/Effects");
            const string templatePath = "Packages/com.unity.visualeffectgraph/Editor/Templates/SimpleParticleSystem.vfx";
            if (!AssetDatabase.CopyAsset(templatePath, AssetPath))
                throw new FileNotFoundException("Could not copy the installed VFX Graph particle template.", templatePath);
        }

        ReplaceParticleTextureReference();
        AssetDatabase.ImportAsset(AssetPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
        AssetImporter importer = AssetImporter.GetAtPath(AssetPath);
        if (importer == null)
            throw new InvalidOperationException("Unity did not import the fountain VFX graph.");

        importer.assetBundleName = BundleName;
        importer.SaveAndReimport();
        AddPhysicsBlocks();
        AssetDatabase.SaveAssets();
        TuneParticleAppearance();
        AddPerParticleVariation();
        EnsureDropletRefractionOutput();
        AddImpactRippleSystem();
        AssetDatabase.SaveAssets();
    }

    private static void EnsureDropletTexture()
    {
        Directory.CreateDirectory("Assets/Effects");
        const int tileSize = 256;
        const int columns = 5;
        const int rows = 5;
        int width = tileSize * columns;
        int height = tileSize * rows;
        var texture = new Texture2D(width, height, TextureFormat.RGBA32, false, false)
        {
            name = "WaterDroplet",
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
        };
        var pixels = new Color[width * height];
        SplashSegment[][] sprites = Enumerable.Range(0, columns * rows).Select(CreateSplashSegments).ToArray();
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int column = x / tileSize;
                // VFX Graph numbers flipbook cells from the top row, while texture
                // pixels are written from the bottom row.
                int row = rows - 1 - y / tileSize;
                int spriteIndex = row * columns + column;
                float u = ((x % tileSize) + 0.5f) * 2f / tileSize - 1f;
                float v = ((y % tileSize) + 0.5f) * 2f / tileSize - 1f;
                if (spriteIndex == 20)
                {
                    float radius = Mathf.Sqrt((u * u) / 0.42f + (v * v) / 0.13f);
                    float edge = 0.76f + 0.035f * Mathf.Sin(Mathf.Atan2(v, u) * 5f + 0.4f);
                    float bubbleBody = 1f - Mathf.SmoothStep(edge - 0.08f, edge + 0.06f, radius);
                    float bubbleRim = Mathf.Exp(-Mathf.Pow(radius - edge, 2f) / 0.004f);
                    float glint = Mathf.Exp(-(((u + 0.16f) * (u + 0.16f)) / 0.045f + ((v - 0.09f) * (v - 0.09f)) / 0.018f) * 2f);
                    Color bubblePixel = new Color(
                        Mathf.Lerp(0.48f, 0.9f, glint + bubbleRim * 0.25f),
                        Mathf.Lerp(0.65f, 0.97f, glint + bubbleRim * 0.25f),
                        Mathf.Lerp(0.78f, 1f, glint + bubbleRim * 0.25f),
                        Mathf.Clamp01(bubbleBody * 0.72f + bubbleRim * 0.16f + glint * 0.2f));
                    pixels[y * width + x] = bubblePixel.a < 0.02f ? Color.clear : bubblePixel;
                    continue;
                }
                if (spriteIndex == 21)
                {
                    pixels[y * width + x] = CreateRipplePixel(u, v);
                    continue;
                }
                float distance = SplashDistance(u, v, sprites[spriteIndex], out Vector2 surfaceNormal);
                float edgeBlend = Mathf.InverseLerp(-0.025f, 0.035f, distance);
                float body = 1f - Mathf.SmoothStep(0f, 1f, edgeBlend);
                float rim = Mathf.Exp(-(distance * distance) / 0.0009f);
                float glintX = Mathf.Sin((spriteIndex + 1) * 2.31f) * 0.32f;
                float glintY = Mathf.Cos((spriteIndex + 1) * 1.73f) * 0.36f;
                float highlight = Mathf.Exp(-(((u - glintX) * (u - glintX)) / 0.012f + ((v - glintY) * (v - glintY)) / 0.11f) * 2f) * body;
                float secondaryGlint = Mathf.Exp(-(((u + glintX * 0.8f) * (u + glintX * 0.8f)) / 0.01f + ((v + glintY * 0.65f) * (v + glintY * 0.65f)) / 0.025f) * 2f) * body;
                float interiorDepth = Mathf.Clamp01(-distance / 0.12f);
                float opacityFlow = Mathf.Sin((u * 8.5f + v * 3.2f + spriteIndex * 0.37f) * Mathf.PI) *
                    Mathf.Sin((v * 7.1f - u * 2.4f + spriteIndex * 0.61f) * Mathf.PI);
                float opacityVariation = Mathf.Clamp(0.82f + opacityFlow * 0.1f + interiorDepth * 0.13f, 0.68f, 1.08f);
                float diffuse = 0.55f + 0.43f * Mathf.Clamp01(Vector2.Dot(surfaceNormal, new Vector2(-0.45f, 0.9f)));
                float specular = Mathf.Clamp01(Mathf.Max(highlight, secondaryGlint * 0.72f) + rim * 0.28f);
                Color waterBody = new Color(0.72f, 0.82f, 0.9f, 1f) * diffuse;
                Color waterHighlight = new Color(0.92f, 0.97f, 1f, 1f);
                pixels[y * width + x] = new Color(
                    Mathf.Lerp(waterBody.r, waterHighlight.r, specular),
                    Mathf.Lerp(waterBody.g, waterHighlight.g, specular),
                    Mathf.Lerp(waterBody.b, waterHighlight.b, specular),
                    Mathf.Clamp01(body * 0.5f * opacityVariation + rim * 0.12f + highlight * 0.68f + secondaryGlint * 0.48f));
            }
        }

        s_DropletAlphaMask = new byte[pixels.Length];
        for (int i = 0; i < pixels.Length; i++)
            s_DropletAlphaMask[i] = (byte)Mathf.RoundToInt(pixels[i].a * 255f);

        texture.SetPixels(pixels);
        texture.Apply();
        File.WriteAllBytes(DropletTexturePath, texture.EncodeToPNG());
        UnityEngine.Object.DestroyImmediate(texture);

        AssetDatabase.ImportAsset(DropletTexturePath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
        var textureImporter = AssetImporter.GetAtPath(DropletTexturePath) as TextureImporter;
        if (textureImporter == null)
            throw new InvalidOperationException("Unity did not import the custom water-droplet texture.");

        textureImporter.textureType = TextureImporterType.Default;
        textureImporter.alphaIsTransparency = true;
        textureImporter.mipmapEnabled = false;
        textureImporter.filterMode = FilterMode.Bilinear;
        textureImporter.wrapMode = TextureWrapMode.Clamp;
        textureImporter.textureCompression = TextureImporterCompression.Uncompressed;
        textureImporter.SaveAndReimport();
    }

    private static Color CreateRipplePixel(float u, float v)
    {
        float radius = Mathf.Sqrt(u * u + v * v);
        float angle = Mathf.Atan2(v, u);
        float irregularRadius = radius + Mathf.Sin(angle * 5f + 0.6f) * 0.014f +
            Mathf.Sin(angle * 9f - 1.2f) * 0.006f;
        float innerWave = Mathf.Exp(-Mathf.Pow(irregularRadius - 0.31f, 2f) / 0.0048f);
        float outerWave = Mathf.Exp(-Mathf.Pow(irregularRadius - 0.68f, 2f) / 0.008f) * 0.76f;
        float innerTrough = Mathf.Exp(-Mathf.Pow(irregularRadius - 0.405f, 2f) / 0.004f);
        float outerTrough = Mathf.Exp(-Mathf.Pow(irregularRadius - 0.79f, 2f) / 0.005f) * 0.7f;
        float innerArc = (0.7f + 0.3f * Mathf.Cos(angle * 3f + 0.75f)) * innerWave;
        float outerArc = (0.68f + 0.32f * Mathf.Cos(angle * 4f + 1.9f)) * outerWave;
        float fineGlint = Mathf.Exp(-Mathf.Pow(irregularRadius - 0.31f, 2f) / 0.0007f) * innerArc +
            Mathf.Exp(-Mathf.Pow(irregularRadius - 0.68f, 2f) / 0.001f) * outerArc;
        float centerFade = (1f - Mathf.SmoothStep(0.05f, 0.24f, radius)) * 0.12f;
        float edgeFade = 1f - Mathf.SmoothStep(0.9f, 1.08f, radius);
        float crest = Mathf.Clamp01(innerWave * 0.54f + outerWave * 0.42f);
        float trough = Mathf.Clamp01(innerTrough * 0.18f + outerTrough * 0.14f);
        float unevenness = 0.94f + 0.06f * Mathf.Sin(angle * 6f + 0.4f);
        float ringAlpha = Mathf.Clamp01((crest * 0.62f + fineGlint * 0.7f + centerFade - trough * 0.08f) *
            unevenness * edgeFade);
        float waterShade = Mathf.Clamp01(0.28f + crest * 0.48f - trough * 0.22f);
        float rippleHighlight = Mathf.Clamp01(fineGlint * 1.7f + innerArc * 0.2f + outerArc * 0.16f);
        Color deepWater = new Color(0.3f, 0.49f, 0.61f, 1f);
        Color waveFace = new Color(0.62f, 0.78f, 0.87f, 1f);
        Color specularColor = new Color(0.98f, 1f, 1f, 1f);
        Color waveColor = Color.Lerp(deepWater, waveFace, waterShade);
        waveColor = Color.Lerp(waveColor, specularColor, rippleHighlight);
        return new Color(waveColor.r, waveColor.g, waveColor.b, ringAlpha);
    }

    private static void EnsureDropletRefractionTexture()
    {
        Directory.CreateDirectory("Assets/Effects");
        const int tileSize = 256;
        const int columns = 5;
        const int rows = 5;
        int width = tileSize * columns;
        int height = tileSize * rows;
        var texture = new Texture2D(width, height, TextureFormat.RGBA32, false, true)
        {
            name = "WaterDropletRefraction",
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
        };
        var pixels = new Color[width * height];
        var fullPixels = new Color[width * height];
        if (s_DropletAlphaMask == null || s_DropletAlphaMask.Length != pixels.Length)
            throw new InvalidOperationException("Droplet alpha mask was not prepared before its refraction map.");
        SplashSegment[][] sprites = Enumerable.Range(0, columns * rows).Select(CreateSplashSegments).ToArray();
        float minRed = 1f;
        float maxRed = 0f;
        float minGreen = 1f;
        float maxGreen = 0f;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int column = x / tileSize;
                int row = rows - 1 - y / tileSize;
                int spriteIndex = row * columns + column;
                float u = ((x % tileSize) + 0.5f) * 2f / tileSize - 1f;
                float v = ((y % tileSize) + 0.5f) * 2f / tileSize - 1f;
                SplashDistance(u, v, sprites[spriteIndex], out Vector2 normal);
                // The distortion pass does not sample the color texture's alpha.
                // Reuse the exact alpha from the droplet atlas to encode neutral
                // (0.5, 0.5) vectors wherever that sprite is transparent.
                float coverage = s_DropletAlphaMask[y * width + x] / 255f;
                // RG is decoded by HDRP as (channel * 2 - 1). Keep the full
                // normalized gradient here; attenuating it made the entire map
                // nearly 0.5, so the final pixel offset rounded to zero.
                float red = 0.5f + normal.x * coverage * 0.5f;
                float green = 0.5f + normal.y * coverage * 0.5f;
                minRed = Mathf.Min(minRed, red);
                maxRed = Mathf.Max(maxRed, red);
                minGreen = Mathf.Min(minGreen, green);
                maxGreen = Mathf.Max(maxGreen, green);
                pixels[y * width + x] = new Color(
                    red,
                    green,
                    0f,
                    1f);
                fullPixels[y * width + x] = new Color(
                    0.5f + normal.x * 0.5f,
                    0.5f + normal.y * 0.5f,
                    0f,
                    1f);
            }
        }

        if (maxRed - minRed < 0.5f || maxGreen - minGreen < 0.5f)
            throw new InvalidOperationException(string.Format(
                "Droplet refraction texture has insufficient vector range: R={0:0.000}..{1:0.000}, G={2:0.000}..{3:0.000}.",
                minRed, maxRed, minGreen, maxGreen));
        Debug.LogFormat("Droplet refraction texture vector range: R={0:0.000}..{1:0.000}, G={2:0.000}..{3:0.000}.",
            minRed, maxRed, minGreen, maxGreen);

        texture.SetPixels(pixels);
        texture.Apply();
        File.WriteAllBytes(DropletRefractionTexturePath, texture.EncodeToPNG());
        texture.SetPixels(fullPixels);
        texture.Apply();
        File.WriteAllBytes(DropletRefractionFullTexturePath, texture.EncodeToPNG());
        UnityEngine.Object.DestroyImmediate(texture);

        ConfigureRefractionTexture(DropletRefractionTexturePath);
        ConfigureRefractionTexture(DropletRefractionFullTexturePath);
    }

    private static void ConfigureRefractionTexture(string path)
    {
        AssetDatabase.ImportAsset(path,
            ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
        var importer = AssetImporter.GetAtPath(path) as TextureImporter;
        if (importer == null)
            throw new InvalidOperationException("Unity did not import droplet refraction map '" + path + "'.");
        importer.textureType = TextureImporterType.Default;
        importer.sRGBTexture = false;
        importer.alphaIsTransparency = false;
        importer.mipmapEnabled = false;
        importer.filterMode = FilterMode.Bilinear;
        importer.wrapMode = TextureWrapMode.Clamp;
        importer.textureCompression = TextureImporterCompression.Uncompressed;
        importer.SaveAndReimport();
    }

    private static void EnsureFoamTextures()
    {
        ConfigureFoamTexture(FoamTexturePath, TextureImporterType.Default, true);
        ConfigureFoamTexture(FoamNormalTexturePath, TextureImporterType.NormalMap, false);
    }

    private static void ConfigureFoamTexture(string assetPath, TextureImporterType textureType, bool alphaIsTransparency)
    {
        if (!File.Exists(assetPath))
            throw new FileNotFoundException("A required fountain foam texture is missing.", assetPath);

        AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
        var importer = AssetImporter.GetAtPath(assetPath) as TextureImporter;
        if (importer == null)
            throw new InvalidOperationException("Unity did not import fountain foam texture '" + assetPath + "'.");
        importer.textureType = textureType;
        importer.alphaIsTransparency = alphaIsTransparency;
        importer.mipmapEnabled = false;
        importer.filterMode = FilterMode.Bilinear;
        importer.wrapMode = TextureWrapMode.Clamp;
        importer.textureCompression = TextureImporterCompression.Uncompressed;
        importer.SaveAndReimport();
    }

    private struct SplashSegment
    {
        public Vector2 start;
        public Vector2 end;
        public float radius;

        public SplashSegment(Vector2 start, Vector2 end, float radius)
        {
            this.start = start;
            this.end = end;
            this.radius = radius;
        }
    }

    private static SplashSegment[] CreateSplashSegments(int seed)
    {
        var random = new System.Random(7401 + seed * 7919);
        var segments = new System.Collections.Generic.List<SplashSegment>();
        int shape = seed % 3;
        float angle = (float)(random.NextDouble() * Mathf.PI * 2f);
        Vector2 axis = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
        Vector2 side = new Vector2(-axis.y, axis.x);
        float length = shape == 0 ? 0.55f : shape == 1 ? 0.9f : 1.15f;
        float centerJitter = (float)(random.NextDouble() * 0.1 - 0.05);

        if (shape == 0)
        {
            // A compact, gently curved irregular drop made from overlapping rounded lobes.
            int lobes = random.Next(4, 7);
            Vector2 previous = new Vector2(centerJitter, 0f);
            for (int i = 0; i < lobes; i++)
            {
                float t = i / (float)(lobes - 1) - 0.5f;
                Vector2 point = axis * (t * length) + side * (Mathf.Sin((t + 0.5f) * Mathf.PI) * 0.14f + centerJitter);
                float radius = Mathf.Lerp(0.19f, 0.3f, (float)random.NextDouble());
                segments.Add(new SplashSegment(point, point, radius));
                if (i > 0)
                    segments.Add(new SplashSegment(previous, point, Mathf.Lerp(0.1f, 0.15f, (float)random.NextDouble())));
                previous = point;
            }
        }
        else
        {
            int lobes = shape == 1 ? 2 : 3;
            Vector2[] centers = new Vector2[lobes];
            centers[0] = axis * (-length * 0.34f) + side * centerJitter;
            for (int i = 1; i < lobes; i++)
            {
                float bend = (float)(random.NextDouble() * 0.8 - 0.4);
                float direction = angle + (i == 1 ? 0f : Mathf.PI * 0.5f + bend);
                Vector2 bond = new Vector2(Mathf.Cos(direction), Mathf.Sin(direction)) *
                    Mathf.Lerp(0.34f, 0.43f, (float)random.NextDouble());
                centers[i] = centers[i - 1] + bond;
                centers[i] += side * (float)(random.NextDouble() * 0.1 - 0.05);
                float bulbRadius = Mathf.Lerp(0.22f, 0.32f, (float)random.NextDouble());
                segments.Add(new SplashSegment(centers[i], centers[i], bulbRadius));
            }
            float firstBulbRadius = Mathf.Lerp(0.22f, 0.32f, (float)random.NextDouble());
            segments.Add(new SplashSegment(centers[0], centers[0], firstBulbRadius));

            for (int i = 1; i < centers.Length; i++)
            {
                // Narrower rounded bridges leave a readable dumbbell silhouette while
                // the smooth union keeps every transition soft and free of sharp tips.
                segments.Add(new SplashSegment(centers[i - 1], centers[i], Mathf.Lerp(0.12f, 0.17f, (float)random.NextDouble())));
            }
        }
        return segments.ToArray();
    }

    private static float SplashDistance(float x, float y, SplashSegment[] segments, out Vector2 surfaceNormal)
    {
        float distance = float.MaxValue;
        surfaceNormal = Vector2.up;
        Vector2 blendedNormal = Vector2.up;
        foreach (SplashSegment segment in segments)
        {
            float candidateDistance = DistanceToSegment(x, y, segment, out Vector2 candidateNormal);
            if (distance == float.MaxValue)
            {
                distance = candidateDistance;
                blendedNormal = candidateNormal;
            }
            else
            {
                const float smoothness = 0.105f;
                float blend = Mathf.Clamp01(0.5f + 0.5f * (candidateDistance - distance) / smoothness);
                distance = Mathf.Lerp(candidateDistance, distance, blend) - smoothness * blend * (1f - blend);
                blendedNormal = (candidateNormal * (1f - blend) + blendedNormal * blend).normalized;
            }
        }
        if (blendedNormal.sqrMagnitude > 1e-5f)
            surfaceNormal = blendedNormal;
        return distance;
    }

    private static float DistanceToSegment(float x, float y, SplashSegment segment, out Vector2 surfaceNormal)
    {
        float dx = segment.end.x - segment.start.x;
        float dy = segment.end.y - segment.start.y;
        float lengthSquared = dx * dx + dy * dy;
        float t = lengthSquared > 1e-8f
            ? Mathf.Clamp01(((x - segment.start.x) * dx + (y - segment.start.y) * dy) / lengthSquared)
            : 0f;
        float offsetX = x - (segment.start.x + t * dx);
        float offsetY = y - (segment.start.y + t * dy);
        float distanceToCenter = Mathf.Sqrt(offsetX * offsetX + offsetY * offsetY);
        surfaceNormal = distanceToCenter > 1e-5f
            ? new Vector2(offsetX / distanceToCenter, offsetY / distanceToCenter)
            : Vector2.up;
        return distanceToCenter - segment.radius;
    }

    private static void ReplaceParticleTextureReference()
    {
        string textureGuid = AssetDatabase.AssetPathToGUID(DropletTexturePath);
        if (string.IsNullOrEmpty(textureGuid))
            throw new InvalidOperationException("Unity did not assign a GUID to the water-droplet texture.");

        string graphText = File.ReadAllText(AssetPath);
        if (graphText.Contains(textureGuid))
            return;
        if (!graphText.Contains(DefaultParticleTextureGuid))
            throw new InvalidOperationException("Could not locate the particle texture slot in the fountain graph.");

        graphText = graphText.Replace(DefaultParticleTextureGuid, textureGuid);
        File.WriteAllText(AssetPath, graphText);
    }

    private static void AddPhysicsBlocks()
    {
        Assembly[] loadedAssemblies = AppDomain.CurrentDomain.GetAssemblies();
        Type resourceType = FindVfxEditorType(loadedAssemblies, "UnityEditor.VFX.VisualEffectResource");
        Type objectExtensions = FindVfxEditorType(loadedAssemblies, "UnityEditor.VFX.VisualEffectObjectExtensions");
        Type extensionType = FindVfxEditorType(loadedAssemblies, "UnityEditor.VFX.VisualEffectResourceExtensions");
        Type blockBaseType = FindVfxEditorType(loadedAssemblies, "UnityEditor.VFX.VFXBlock");
        if (resourceType == null || blockBaseType == null)
            throw new InvalidOperationException("The VFX Graph editor assembly is unavailable.");

        object visualEffectAsset = AssetDatabase.LoadAssetAtPath<VisualEffectAsset>(AssetPath);
        MethodInfo getResource = objectExtensions?.GetMethod("GetResource", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        object resource = getResource?.Invoke(null, new[] { visualEffectAsset });
        MethodInfo getOrCreateGraph = extensionType?.GetMethod("GetOrCreateGraph", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        object graph = getOrCreateGraph?.Invoke(null, new[] { resource });
        if (graph == null)
            throw new InvalidOperationException(string.Format(
                "Could not access the fountain VFX graph model (asset={0}, resource={1}, resource extension={2}, graph method={3}).",
                visualEffectAsset != null,
                resource != null,
                extensionType != null,
                getOrCreateGraph != null));

        IEnumerable graphChildren = GetChildren(graph);
        object updateContext = graphChildren?.Cast<object>().FirstOrDefault(child => child.GetType().Name == "VFXBasicUpdate");
        if (updateContext == null)
            throw new InvalidOperationException("The fountain graph has no particle Update context.");

        FieldInfo angularIntegration = FindField(updateContext.GetType(), "angularIntegration");
        if (angularIntegration?.FieldType.IsEnum == true)
        {
            angularIntegration.SetValue(updateContext, Enum.Parse(angularIntegration.FieldType, "None"));
            EditorUtility.SetDirty((UnityEngine.Object)updateContext);
        }
        EnsureAngularVelocityIntegrationInput(updateContext, blockBaseType);
        object rotationIntegration = EnsureNamedBlock(updateContext, blockBaseType,
            "UnityEditor.VFX.Block.AngularEulerIntegration", "fountain-droplet-rotation");
        string rotationSource = rotationIntegration.GetType().GetProperty("source", BindingFlags.Public | BindingFlags.Instance)
            ?.GetValue(rotationIntegration) as string;
        if (string.IsNullOrEmpty(rotationSource) ||
            !rotationSource.Contains("angleZ += angularVelocityZ * deltaTime;"))
            throw new InvalidOperationException("The fountain rotation block does not integrate angularVelocityZ into angleZ.");

        MethodInfo addChild = updateContext.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance);
        object gravity = EnsureBlock("UnityEditor.VFX.Block.Gravity", updateContext, blockBaseType, addChild, gravity: true);
        EnsureVectorParameter(graph, "FountainGravityAcceleration", new Vector3(0f, -9.81f, 0f));
        LinkParameterToSlot(graph, "FountainGravityAcceleration", GetInputSlots(gravity).Cast<object>().First());
        RemoveContextBlocks(updateContext, "UnityEditor.VFX.Block.KillAABox");
        EnsurePropMeshCollisionBlock(graph, updateContext, addChild, "fountain-jet-prop-collision");
        EnsurePlaneImpactKillBlock(graph, updateContext, "fountain-jet-plane-impact");
        RemoveGraphParameter(graph, "FountainJetKillBoxCenter");
        RemoveGraphParameter(graph, "FountainSplashKillBoxCenter");
        RemoveGraphParameter(graph, "FountainJetCutoffNormal");
        RemoveGraphParameter(graph, "FountainJetCutoffDistance");
        RemoveGraphParameter(graph, "FountainJetKillDistance");
        RemoveGraphParameter(graph, "FountainSafetyPlaneNormal");
        RemoveGraphParameter(graph, "FountainSafetyPlaneDistance");
        RemoveGraphParameter(graph, "FountainSplashFoamPlaneY");
        RemoveObsoleteCutoffNodes(graph, updateContext, "fountain-jet-cutoff-kill");
        EnsureVectorParameter(graph, "FountainWindAcceleration", Vector3.zero);
        EnsureWindForceBlock(graph, updateContext, blockBaseType);

        EditorUtility.SetDirty((UnityEngine.Object)resource);
        EditorUtility.SetDirty((UnityEngine.Object)graph);
    }

    private static void AddPerParticleVariation()
    {
        Assembly[] loadedAssemblies = AppDomain.CurrentDomain.GetAssemblies();
        Type resourceType = FindVfxEditorType(loadedAssemblies, "UnityEditor.VFX.VisualEffectResource");
        Type objectExtensions = FindVfxEditorType(loadedAssemblies, "UnityEditor.VFX.VisualEffectObjectExtensions");
        Type extensionType = FindVfxEditorType(loadedAssemblies, "UnityEditor.VFX.VisualEffectResourceExtensions");
        Type blockBaseType = FindVfxEditorType(loadedAssemblies, "UnityEditor.VFX.VFXBlock");
        object visualEffectAsset = AssetDatabase.LoadAssetAtPath<VisualEffectAsset>(AssetPath);
        object resource = objectExtensions?.GetMethod("GetResource", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?.Invoke(null, new[] { visualEffectAsset });
        object graph = extensionType?.GetMethod("GetOrCreateGraph", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?.Invoke(null, new[] { resource });
        if (resourceType == null || blockBaseType == null || graph == null)
            throw new InvalidOperationException("Could not access the VFX graph to add random droplet shape and size.");

        EnsureExactFixedTimeStep(resource);

        object initialize = GetChildren(graph)?.Cast<object>().FirstOrDefault(child => child.GetType().Name == "VFXBasicInitialize");
        if (initialize == null)
            throw new InvalidOperationException("The fountain graph has no particle Initialize context.");

        MethodInfo addChild = initialize.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance);
        EnsureAttributeVectorOffset(graph, initialize, blockBaseType,
            "fountain-jet-source-position", "position", "FountainJetSourcePosition",
            new Vector3(0f, FountainJetOriginY, 0f));
        EnsureRandomAttribute(initialize, blockBaseType, addChild, "size", 2,
            new Vector3(1.7f, 0f, 0f), new Vector3(2.7f, 0f, 0f));
        RemoveContextBlockByLabel(initialize, "fountain-particle-size-multiplier");
        RemoveGraphParameter(graph, "FountainParticleSize");
        ConfigureRandomSizeRange(graph, initialize, "fountain-droplet-maximum-size", "size",
            1.7f, 2.7f, "FountainDropletSize");
        EnsureRandomAttribute(initialize, blockBaseType, addChild, "scale", 2,
            new Vector3(0.8f, 0.72f, 1f), new Vector3(1.35f, 1.5f, 1f));
        // VFX Graph angle attributes are degrees. Use the same scalar Uniform
        // random mode as the working foam orientation.
        EnsureRandomAttribute(initialize, blockBaseType, addChild, "angleZ", 2,
            Vector3.zero, new Vector3(360f, 0f, 0f));
        EnsureRandomAttribute(initialize, blockBaseType, addChild, "texIndex", 2,
            Vector3.zero, new Vector3(19f, 0f, 0f));
        object angularVelocity = EnsureRandomAttribute(initialize, blockBaseType, addChild, "angularVelocityZ", 2,
            Vector3.zero, new Vector3(360f, 0f, 0f));
        EnsureFloatParameter(graph, "FountainDropletMaxAngularSpeed", 360f);
        object negativeAngularSpeed = EnsureOperator(graph,
            "UnityEditor.VFX.Operator.Multiply", "fountain-droplet-angular-speed-negative");
        ConfigureScalarOperator(negativeAngularSpeed);
        LinkParameterToSlot(graph, "FountainDropletMaxAngularSpeed", FindInputSlot(negativeAngularSpeed, "a"));
        SetOperatorInputValue(negativeAngularSpeed, "b", -1f);
        LinkOperatorOutput(negativeAngularSpeed, angularVelocity, FindInputSlot(angularVelocity, "A"));
        LinkParameterToSlot(graph, "FountainDropletMaxAngularSpeed", FindInputSlot(angularVelocity, "B"));
        // VFX particles require a finite lifetime attribute, but the fountain
        // jet is ended by its spatial kill box. Keep this value far beyond any
        // expected flight so it never shapes the visible trajectory.
        EnsureRandomAttribute(initialize, blockBaseType, addChild, "lifetime", 0,
            new Vector3(10000f, 0f, 0f), new Vector3(10000f, 0f, 0f));
        object opacitySetter = EnsureAttributeSetterBlock(initialize, "fountain-droplet-opacity", "alpha", "Overwrite");
        EnsureFloatParameter(graph, "FountainDropletOpacity", 0.7f);
        LinkParameterToSlot(graph, "FountainDropletOpacity", FindInputSlot(opacitySetter, "Alpha"));
        EnsureMainDropletOpacityComposition(graph);
        RemoveBlocksWithAttribute(initialize, "UnityEditor.VFX.Block.SetCustomAttribute", "fountainClearedImpactPlane");
        ConfigurePerParticleConeVelocity(graph, initialize, "fountain-jet", 2f, 9.8f, 17.15f,
            "FountainJetSpeed", "FountainJetConeWidth",
            minimumConeParameter: "FountainJetConeMinAngle",
            speedSpreadParameter: "FountainJetSpeedSpread");
        RemoveGraphParameter(graph, "FountainJetConeAngle");
        RemoveGraphParameter(graph, "FountainDropletConeMinAngle");
        EnsureFloatParameter(graph, "FountainParticleRate", 2880f);
        object rateSlot = FindNamedInputSlot(graph, "Rate");
        if (rateSlot == null || GetSlotValueType(rateSlot) != typeof(float))
            throw new InvalidOperationException("The fountain VFX spawner has no float Rate input.");
        LinkParameterToSlot(graph, "FountainParticleRate", rateSlot);
        EnsureFloatParameter(graph, "FountainParticleRate", 2880f);

        foreach (object context in GetChildren(graph).Cast<object>())
        {
            FieldInfo sortField = FindField(context.GetType(), "sort");
            if (sortField?.FieldType.IsEnum == true)
            {
                bool impactOutput = (GetContextLabel(context) ?? string.Empty).StartsWith("fountain-impact-", StringComparison.Ordinal);
                sortField.SetValue(context, Enum.Parse(sortField.FieldType, impactOutput ? "Off" : "Auto"));
                EditorUtility.SetDirty((UnityEngine.Object)context);
            }

            FieldInfo zTestField = FindField(context.GetType(), "zTestMode");
            if (zTestField != null && zTestField.FieldType.IsEnum)
            {
                zTestField.SetValue(context, Enum.ToObject(zTestField.FieldType, 3));
                EditorUtility.SetDirty((UnityEngine.Object)context);
            }

            FieldInfo sortingPriorityField = FindField(context.GetType(), "sortingPriority");
            if (sortingPriorityField != null && sortingPriorityField.FieldType == typeof(int))
            {
                sortingPriorityField.SetValue(context, 50);
                EditorUtility.SetDirty((UnityEngine.Object)context);
            }

            FieldInfo uvModeField = FindField(context.GetType(), "uvMode");
            if (uvModeField != null && uvModeField.FieldType.IsEnum)
            {
                uvModeField.SetValue(context, Enum.ToObject(uvModeField.FieldType, 1));
                FindField(context.GetType(), "flipbookLayout")?.SetValue(context,
                    Enum.ToObject(FindField(context.GetType(), "flipbookLayout").FieldType, 0));
                context.GetType().GetMethod("ResyncSlots", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    ?.Invoke(context, new object[] { false });
                foreach (object slot in GetInputSlots(context))
                {
                    if ((string)slot.GetType().GetProperty("name").GetValue(slot) == "flipBookSize")
                        slot.GetType().GetProperty("value").SetValue(slot, new Vector2(5f, 5f));
                }
                EditorUtility.SetDirty((UnityEngine.Object)context);
            }

            foreach (object block in (GetChildren(context) ?? Enumerable.Empty<object>()).Cast<object>())
            {
                FieldInfo attributeField = FindField(block.GetType(), "attribute");
                FieldInfo compositionField = FindField(block.GetType(), "Composition");
                if (attributeField?.GetValue(block) as string == "size" && compositionField?.FieldType.IsEnum == true)
                {
                    compositionField.SetValue(block, Enum.ToObject(compositionField.FieldType, 2));
                    EditorUtility.SetDirty((UnityEngine.Object)block);
                }
            }
        }

        EditorUtility.SetDirty((UnityEngine.Object)resource);
        EditorUtility.SetDirty((UnityEngine.Object)graph);
    }

    private static void EnsureMainDropletOpacityComposition(object graph)
    {
        object mainUpdate = (GetChildren(graph) ?? Enumerable.Empty<object>()).Cast<object>()
            .FirstOrDefault(context => context.GetType().Name == "VFXBasicUpdate");
        if (mainUpdate == null)
            throw new InvalidOperationException("The fountain graph has no main Update context for droplet opacity.");
        IEnumerable outputs = mainUpdate?.GetType().GetProperty("outputContexts", BindingFlags.Public | BindingFlags.Instance)
            ?.GetValue(mainUpdate) as IEnumerable;
        object mainOutput = outputs?.Cast<object>().FirstOrDefault();
        if (mainOutput == null)
            throw new InvalidOperationException("The main fountain Update context has no output for droplet opacity.");
        EnsureOutputAlphaComposition(mainOutput, "main fountain");
    }

    private static void EnsureOutputAlphaComposition(object output, string outputDescription)
    {
        object colorCurve = (GetChildren(output) ?? Enumerable.Empty<object>()).Cast<object>()
            .FirstOrDefault(block => block.GetType().FullName == "UnityEditor.VFX.Block.AttributeFromCurve" &&
                string.Equals(FindField(block.GetType(), "attribute")?.GetValue(block) as string, "color", StringComparison.Ordinal));
        if (colorCurve == null)
            throw new InvalidOperationException("The " + outputDescription + " output has no color-over-life curve to combine with its opacity control.");

        FieldInfo alphaComposition = FindField(colorCurve.GetType(), "AlphaComposition");
        if (alphaComposition?.FieldType.IsEnum != true)
            throw new InvalidOperationException("The " + outputDescription + " color curve has no alpha composition setting.");
        alphaComposition.SetValue(colorCurve, Enum.Parse(alphaComposition.FieldType, "Multiply"));
        EditorUtility.SetDirty((UnityEngine.Object)colorCurve);
    }

    private static FieldInfo FindField(Type type, string name)
    {
        while (type != null)
        {
            FieldInfo field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (field != null)
                return field;
            type = type.BaseType;
        }
        return null;
    }

    private static object EnsureRandomAttribute(object context, Type blockBaseType, MethodInfo addChild, string attribute, int randomMode, Vector3 min, Vector3 max)
    {
        string alias = attribute == "angularVelocityZ" ? "angularVelocity" :
            attribute == "angleZ" ? "angle" : null;
        object[] matchingBlocks = (GetChildren(context) ?? Enumerable.Empty<object>()).Cast<object>().Where(child =>
        {
            if (child.GetType().FullName != "UnityEditor.VFX.Block.SetAttribute")
                return false;
            string existingAttribute = FindField(child.GetType(), "attribute")?.GetValue(child) as string;
            return string.Equals(existingAttribute, attribute, StringComparison.Ordinal) ||
                (alias != null && string.Equals(existingAttribute, alias, StringComparison.Ordinal));
        }).ToArray();
        object block = matchingBlocks.FirstOrDefault(candidate =>
            string.Equals(FindField(candidate.GetType(), "attribute")?.GetValue(candidate) as string,
                attribute, StringComparison.Ordinal)) ?? matchingBlocks.FirstOrDefault();
        foreach (object duplicate in matchingBlocks.Where(candidate => !ReferenceEquals(candidate, block)).ToArray())
            RemoveBlockFromContext(context, duplicate);

        bool created = block == null;
        if (created)
        {
            Type blockType = blockBaseType.Assembly.GetType("UnityEditor.VFX.Block.SetAttribute");
            block = ScriptableObject.CreateInstance(blockType);
            FindField(blockType, "attribute").SetValue(block, attribute);
            blockType.GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(block, new object[] { false });
        }

        FindField(block.GetType(), "attribute").SetValue(block, attribute);
        block.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)
            ?.Invoke(block, new object[] { false });

        FieldInfo randomField = FindField(block.GetType(), "Random");
        if (randomField != null && randomField.FieldType.IsEnum)
        {
            randomField.SetValue(block, Enum.ToObject(randomField.FieldType, randomMode));
            block.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)
                ?.Invoke(block, new object[] { false });
        }

        foreach (object slot in GetInputSlots(block))
        {
            string slotName = (string)slot.GetType().GetProperty("name").GetValue(slot);
            if (slotName != "A" && slotName != "B")
                continue;

            Type valueType = GetSlotValueType(slot);
            object value = valueType == typeof(float)
                ? (object)(slotName == "A" ? min.x : max.x)
                : valueType == typeof(Vector3)
                    ? (object)(slotName == "A" ? min : max)
                    : Activator.CreateInstance(valueType);
            FieldInfo vectorField = valueType.GetField("vector");
            if (vectorField != null)
            {
                vectorField.SetValue(value, slotName == "A" ? min : max);
                SetVectorSlotComponents(slot, slotName == "A" ? min : max);
            }
            slot.GetType().GetProperty("value").SetValue(slot, value);
        }
        EditorUtility.SetDirty((UnityEngine.Object)block);

        if (created)
        {
            addChild.Invoke(context, new object[] { block, -1, true });
        }
        return block;
    }

    private static void RemoveContextBlockByLabel(object context, string label)
    {
        object block = (GetChildren(context) ?? Enumerable.Empty<object>()).Cast<object>().FirstOrDefault(child =>
            string.Equals(((UnityEngine.Object)child).name, label, StringComparison.Ordinal));
        if (block == null)
            return;
        RemoveBlockFromContext(context, block);
    }

    private static void RemoveBlockFromContext(object context, object block)
    {
        foreach (object slot in GetInputSlots(block).Cast<object>().Concat(GetOutputSlots(block).Cast<object>()))
            slot.GetType().GetMethod("UnlinkAll", new[] { typeof(bool) })?.Invoke(slot, new object[] { true });
        RemoveGraphChild(context, block);
    }

    private static void ConfigureRandomSizeRange(object graph, object context, string label,
        string attribute, float minimum, float maximum, string multiplierParameter)
    {
        EnsureFloatParameter(graph, multiplierParameter, 1f);
        RemoveGraphChildrenByPrefix(graph, label + "-minimum");
        object minimumMultiplier = EnsureOperator(graph, "UnityEditor.VFX.Operator.Multiply", label + "-lower-range");
        object maximumMultiplier = EnsureOperator(graph, "UnityEditor.VFX.Operator.Multiply", label + "-upper-range");
        ConfigureScalarOperator(minimumMultiplier);
        ConfigureScalarOperator(maximumMultiplier);
        LinkParameterToSlot(graph, multiplierParameter, FindInputSlot(minimumMultiplier, "a"));
        LinkParameterToSlot(graph, multiplierParameter, FindInputSlot(maximumMultiplier, "a"));
        SetOperatorInputValue(minimumMultiplier, "b", minimum);
        SetOperatorInputValue(maximumMultiplier, "b", maximum);

        object randomAttribute = (GetChildren(context) ?? Enumerable.Empty<object>()).Cast<object>().FirstOrDefault(child =>
            child.GetType().FullName == "UnityEditor.VFX.Block.SetAttribute" &&
            string.Equals(FindField(child.GetType(), "attribute")?.GetValue(child) as string, attribute, StringComparison.Ordinal));
        object minimumSlot = FindInputSlot(randomAttribute, "A");
        object maximumSlot = FindInputSlot(randomAttribute, "B");
        if (minimumSlot == null || maximumSlot == null ||
            GetSlotValueType(minimumSlot) != typeof(float) || GetSlotValueType(maximumSlot) != typeof(float))
            throw new InvalidOperationException("The random " + attribute + " block has no scalar size range inputs.");
        LinkOperatorOutput(minimumMultiplier, randomAttribute, minimumSlot);
        LinkOperatorOutput(maximumMultiplier, randomAttribute, maximumSlot);
        EditorUtility.SetDirty((UnityEngine.Object)minimumMultiplier);
        EditorUtility.SetDirty((UnityEngine.Object)maximumMultiplier);
    }

    private static void SetVectorSlotComponents(object slot, Vector3 value)
    {
        IEnumerable children = GetChildren(slot);
        if (children == null)
            return;

        foreach (object child in children)
        {
            string name = (string)child.GetType().GetProperty("name").GetValue(child);
            if (name == "x" || name == "y" || name == "z")
            {
                float component = name == "x" ? value.x : name == "y" ? value.y : value.z;
                child.GetType().GetProperty("value").SetValue(child, component);
            }
            else
            {
                SetVectorSlotComponents(child, value);
            }
        }
    }

    private static Type FindVfxEditorType(Assembly[] assemblies, string fullName)
    {
        return assemblies.Select(assembly => assembly.GetType(fullName)).FirstOrDefault(type => type != null);
    }

    private static void EnsureAngularVelocityIntegrationInput(object updateContext, Type blockBaseType)
    {
        const string attributeName = "angularVelocityZ";
        const string setAttributeType = "UnityEditor.VFX.Block.SetAttribute";
        bool alreadyWritten = (GetChildren(updateContext) ?? Enumerable.Empty<object>()).Cast<object>().Any(block =>
            block.GetType().FullName == setAttributeType &&
            string.Equals(FindField(block.GetType(), "attribute")?.GetValue(block) as string,
                attributeName, StringComparison.Ordinal));
        if (!alreadyWritten)
        {
            // Mark angularVelocityZ as written in Update so Unity's built-in
            // Euler angular integration emits angleZ += angularVelocityZ * dt.
            AddSetAttribute(updateContext, blockBaseType, attributeName, 1, 0f);
        }
    }

    private static object EnsureBlock(string blockTypeName, object context, Type blockBaseType, MethodInfo addChild,
        bool gravity)
    {
        IEnumerable children = GetChildren(context);
        object existing = children?.Cast<object>().FirstOrDefault(child => child.GetType().FullName == blockTypeName);
        if (existing != null)
            return existing;

        Assembly editorAssembly = blockBaseType.Assembly;
        Type blockType = editorAssembly.GetType(blockTypeName);
        var block = ScriptableObject.CreateInstance(blockType);
        MethodInfo resyncSlots = blockType.GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance);
        resyncSlots?.Invoke(block, new object[] { false });

        object slot = GetInputSlots(block).Cast<object>().FirstOrDefault();
        if (slot == null)
            throw new InvalidOperationException("The VFX block has no input slot: " + blockTypeName);

        Type valueType = GetSlotValueType(slot);
        object value = Activator.CreateInstance(valueType);
        if (gravity)
        {
            valueType.GetField("vector").SetValue(value, new Vector3(0f, -9.81f, 0f));
        }
        slot.GetType().GetProperty("value").SetValue(slot, value);
        addChild.Invoke(context, new object[] { block, -1, true });
        return block;
    }

    private static void EnsurePropMeshCollisionBlock(object graph, object context, MethodInfo addChild, string label)
    {
        string blockTypeName = "UnityEditor.VFX.Block.CollisionSDF";
        Type blockType = FindVfxEditorType(AppDomain.CurrentDomain.GetAssemblies(), blockTypeName);
        object block = (GetChildren(context) ?? Enumerable.Empty<object>()).Cast<object>().FirstOrDefault(child =>
            child.GetType().FullName == blockTypeName &&
            string.Equals(((UnityEngine.Object)child).name, label, StringComparison.Ordinal));
        if (block == null)
        {
            block = ScriptableObject.CreateInstance(blockType);
            ((UnityEngine.Object)block).name = label;
            blockType.GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(block, new object[] { false });
            addChild.Invoke(context, new object[] { block, -1, true });
        }

        FieldInfo mode = FindField(blockType, "mode");
        if (mode?.FieldType.IsEnum == true)
            mode.SetValue(block, Enum.Parse(mode.FieldType, "Solid"));
        FieldInfo radiusMode = FindField(blockType, "radiusMode");
        if (radiusMode?.FieldType.IsEnum == true)
            radiusMode.SetValue(block, Enum.Parse(radiusMode.FieldType, "None"));
        blockType.GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(block, new object[] { false });
        LinkParameterToSlot(graph, "FountainPropDistanceField", FindInputSlot(block, "DistanceField"));
        LinkParameterToSlot(graph, "FountainPropFieldTransform", FindInputSlot(block, "FieldTransform"));
        SetInputValue(FindInputSlot(block, "Bounce"), 0f);
        SetInputValue(FindInputSlot(block, "Friction"), 0f);
        SetInputValue(FindInputSlot(block, "LifetimeLoss"), 1f);
        EditorUtility.SetDirty((UnityEngine.Object)block);
        EnsureImpactVelocityCapture(graph, context, label);
    }

    private static void EnsureImpactVelocityCapture(object graph, object context, string collisionLabel)
    {
        const string attributeName = "direction";
        string captureLabel = collisionLabel + "-capture-impact-velocity";
        // Older authoring builds used a custom attribute here. VFXAttributeParameter
        // can only read built-in attributes. Store the incoming velocity in the
        // built-in direction vector, which CollisionSDF leaves untouched.
        RemoveContextBlockByLabel(context, captureLabel);
        object velocity = EnsureAttributeParameter(graph, captureLabel + "-source", "velocity", "xyz");
        object block = EnsureAttributeSetterBlock(context, captureLabel, attributeName, "Overwrite");
        object valueSlot = GetInputSlots(block).Cast<object>().FirstOrDefault(slot =>
        {
            Type valueType = GetSlotValueType(slot);
            return valueType == typeof(Vector3) || valueType?.FullName == "UnityEditor.VFX.Vector";
        });
        if (valueSlot == null)
            throw new InvalidOperationException("VFX built-in attribute '" + attributeName + "' does not expose a Vector3 input.");
        LinkVfxSlots(GetOutputSlot(velocity), valueSlot);
        MoveContextBlockBefore(context, block, collisionLabel);
    }

    private static void MoveContextBlockBefore(object context, object block, string targetLabel)
    {
        object[] children = (GetChildren(context) ?? Enumerable.Empty<object>()).Cast<object>().ToArray();
        int blockIndex = Array.IndexOf(children, block);
        int targetIndex = Array.FindIndex(children, child =>
            string.Equals(((UnityEngine.Object)child).name, targetLabel, StringComparison.Ordinal));
        if (blockIndex < 0 || targetIndex < 0)
            throw new InvalidOperationException("Could not order the incoming-velocity capture before collision block '" + targetLabel + "'.");
        if (blockIndex < targetIndex)
            return;

        MethodInfo addChild = context.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance);
        if (addChild == null)
            throw new InvalidOperationException("Unity VFX Graph cannot order the incoming-velocity capture before collision.");
        addChild.Invoke(context, new[] { block, (object)targetIndex, true });

        children = (GetChildren(context) ?? Enumerable.Empty<object>()).Cast<object>().ToArray();
        blockIndex = Array.IndexOf(children, block);
        targetIndex = Array.FindIndex(children, child =>
            string.Equals(((UnityEngine.Object)child).name, targetLabel, StringComparison.Ordinal));
        if (blockIndex < 0 || targetIndex < 0 || blockIndex >= targetIndex)
            throw new InvalidOperationException("Incoming velocity is not captured before collision block '" + targetLabel + "'.");
    }

    private static void EnsurePlaneImpactKillBlock(object graph, object context, string label)
    {
        string obsoleteSafetyLabel = label == "fountain-jet-plane-impact"
            ? "fountain-jet-safety-kill"
            : "fountain-splash-safety-kill";
        RemoveContextBlockByLabel(context, obsoleteSafetyLabel + "-kill-particle");
        RemoveGraphChildrenByPrefix(graph, obsoleteSafetyLabel + "-");
        RemoveBlocksWithAttribute(context, "UnityEditor.VFX.Block.SetCustomAttribute", "fountainClearedImpactPlane");
        string[] obsoleteStatePrefixes =
        {
            label + "-above-plane",
            label + "-was-above-plane",
            label + "-has-cleared-impact-plane",
            label + "-cleared-impact-plane-state",
            label + "-remember-cleared-impact-plane",
            label + "-below-plane-after-clearing",
        };
        foreach (string prefix in obsoleteStatePrefixes)
            RemoveGraphChildrenByPrefix(graph, prefix);

        object positionY = EnsureAttributeComponent(graph, label + "-position-y", "position", "y");
        object belowPlane = EnsureCompare(graph, label + "-below-plane", "LessOrEqual");
        LinkVfxSlots(GetOutputSlot(positionY), FindInputSlot(belowPlane, "left"));
        EnsureFloatParameter(graph, "FountainSafetyPlaneLocalY", SafetyPlaneLocalY);
        LinkParameterToSlot(graph, "FountainSafetyPlaneLocalY", FindInputSlot(belowPlane, "right"));

        object velocityY = EnsureAttributeComponent(graph, label + "-velocity-y", "velocity", "y");
        object descending = EnsureCompare(graph, label + "-descending", "Less");
        LinkVfxSlots(GetOutputSlot(velocityY), FindInputSlot(descending, "left"));
        SetInputValue(FindInputSlot(descending, "right"), 0f);

        // A prop mesh hit sets age to at least lifetime in CollisionSDF. Keep that
        // impact at its SDF contact point instead of snapping it to the ground plane.
        object age = EnsureAttributeParameter(graph, label + "-age", "age", "x");
        object lifetime = EnsureAttributeParameter(graph, label + "-lifetime", "lifetime", "x");
        object notMeshImpact = EnsureCompare(graph, label + "-not-mesh-impact", "Less");
        LinkVfxSlots(GetOutputSlot(age), FindInputSlot(notMeshImpact, "left"));
        LinkVfxSlots(GetOutputSlot(lifetime), FindInputSlot(notMeshImpact, "right"));

        object planeImpact = EnsureOperator(graph, "UnityEditor.VFX.Operator.LogicalAnd", label + "-plane-impact");
        object belowAndDescending = EnsureOperator(graph, "UnityEditor.VFX.Operator.LogicalAnd",
            label + "-below-and-descending");
        LinkVfxSlots(GetOutputSlot(belowPlane), FindInputSlot(belowAndDescending, "a"));
        LinkVfxSlots(GetOutputSlot(descending), FindInputSlot(belowAndDescending, "b"));
        LinkVfxSlots(GetOutputSlot(belowAndDescending), FindInputSlot(planeImpact, "a"));
        LinkVfxSlots(GetOutputSlot(notMeshImpact), FindInputSlot(planeImpact, "b"));

        // The impact plane kills the particle; it must not move the particle.
        // Child impact particles place themselves on the plane in Initialize.
        RemoveContextBlockByLabel(context, label + "-set-plane-y");
        foreach (string obsoletePrefix in new[]
        {
            label + "-current-x", label + "-current-y", label + "-current-z",
            label + "-replacement-y", label + "-plane-position"
        })
            RemoveGraphChildrenByPrefix(graph, obsoletePrefix);

        object currentAlive = EnsureAttributeParameter(graph, label + "-current-alive", "alive", "x");
        object keepAlive = EnsureOperator(graph, "UnityEditor.VFX.Operator.LogicalAnd", label + "-keep-alive");
        LinkVfxSlots(GetOutputSlot(currentAlive), FindInputSlot(keepAlive, "a"));
        object noPlaneImpact = EnsureOperator(graph, "UnityEditor.VFX.Operator.LogicalNot", label + "-no-plane-impact");
        LinkVfxSlots(GetOutputSlot(planeImpact), FindInputSlot(noPlaneImpact, "a"));
        LinkVfxSlots(GetOutputSlot(noPlaneImpact), FindInputSlot(keepAlive, "b"));
        EnsureAliveSetter(context, label + "-kill-particle", GetOutputSlot(keepAlive));
        ValidatePlaneImpactGraph(graph, context, label);
    }

    private static void ValidatePlaneImpactGraph(object graph, object context, string label)
    {
        string[,] requiredLinks =
        {
            { label + "-below-plane", "left" }, { label + "-below-plane", "right" },
            { label + "-descending", "left" },
            { label + "-not-mesh-impact", "left" }, { label + "-not-mesh-impact", "right" },
            { label + "-below-and-descending", "a" }, { label + "-below-and-descending", "b" },
            { label + "-plane-impact", "a" }, { label + "-plane-impact", "b" },
            { label + "-keep-alive", "a" }, { label + "-keep-alive", "b" },
            { label + "-no-plane-impact", "a" },
        };
        var linkReport = new System.Collections.Generic.List<string>();
        for (int i = 0; i < requiredLinks.GetLength(0); i++)
        {
            string operatorLabel = requiredLinks[i, 0];
            object model = (GetChildren(graph) ?? Enumerable.Empty<object>()).Cast<object>().FirstOrDefault(child =>
                string.Equals(((UnityEngine.Object)child).name, operatorLabel, StringComparison.Ordinal));
            if (model == null)
                throw new InvalidOperationException("Compiled fountain plane graph is missing operator '" + operatorLabel + "'.");

            string inputName = requiredLinks[i, 1];
            object slot = FindInputSlot(model, inputName);
            object linkedSlots = slot?.GetType().GetProperty("LinkedSlots", BindingFlags.Public | BindingFlags.Instance)
                ?.GetValue(slot);
            int links = linkedSlots is IEnumerable enumerable ? enumerable.Cast<object>().Count() : 0;
            if (links == 0)
                throw new InvalidOperationException("Fountain plane operator '" + operatorLabel + "' has an unlinked input '" + inputName + "'.");
            linkReport.Add(operatorLabel + "." + inputName + "=" + links);
        }

        object belowPlaneNode = (GetChildren(graph) ?? Enumerable.Empty<object>()).Cast<object>().First(child =>
            string.Equals(((UnityEngine.Object)child).name, label + "-below-plane", StringComparison.Ordinal));
        string comparison = FindField(belowPlaneNode.GetType(), "condition")?.GetValue(belowPlaneNode)?.ToString();
        object aliveSetter = (GetChildren(context) ?? Enumerable.Empty<object>()).Cast<object>().FirstOrDefault(child =>
            string.Equals(((UnityEngine.Object)child).name, label + "-kill-particle", StringComparison.Ordinal));
        if (comparison != "LessOrEqual" || aliveSetter == null)
            throw new InvalidOperationException("Fountain plane graph validation failed: comparison=" + comparison +
                ", set-alive=" + (aliveSetter != null) + ".");

        Debug.LogFormat("Fountain VFX graph plane validation: context={0}, condition=position.y {1} FountainSafetyPlaneLocalY && velocity.y < 0 && age < lifetime, threshold={2:F3}, parentPosition=unchanged, childImpactY=FountainSafetyPlaneLocalY, alive=currentAlive AND NOT planeImpact; links=[{3}]",
            context.GetType().Name, comparison, SafetyPlaneLocalY, string.Join(",", linkReport));
    }

    private static void ValidatePlaneEventOrdering(object context, string planeLabel)
    {
        object[] children = (GetChildren(context) ?? Enumerable.Empty<object>()).Cast<object>().ToArray();
        int killIndex = Array.FindIndex(children, child =>
            string.Equals(((UnityEngine.Object)child).name, planeLabel + "-kill-particle", StringComparison.Ordinal));
        int firstEventIndex = Array.FindIndex(children, child => child.GetType().FullName == "UnityEditor.VFX.Block.GPUEventOnDie");
        if (killIndex < 0 || (firstEventIndex >= 0 && firstEventIndex < killIndex))
            throw new InvalidOperationException("Fountain plane kill block is missing or GPU death events run before it (" + planeLabel + ").");
        Debug.LogFormat("Fountain VFX graph event order: context={0}, planeKillBlockIndex={1}, firstGpuEventOnDieIndex={2}.",
            context.GetType().Name, killIndex, firstEventIndex);
    }

    private static void RemoveObsoleteCutoffNodes(object graph, object context, string prefix)
    {
        RemoveContextBlockByLabel(context, prefix + "-kill-particle");
        RemoveContextBlockByLabel(context, prefix + "-remember-above");
        RemoveBlocksWithAttribute(context, "UnityEditor.VFX.Block.SetCustomAttribute", "fountainWasAboveCutoff");
        string[] suffixes =
        {
            "-position", "-cutoff-dot", "-safety-dot", "-above-cutoff", "-below-cutoff",
            "-was-above", "-was-already-above", "-ever-above", "-state-float",
            "-below-safety", "-crossed-cutoff", "-kill-condition", "-alive-value",
        };
        Type parameterType = FindVfxEditorType(AppDomain.CurrentDomain.GetAssemblies(), "UnityEditor.VFX.VFXParameter");
        foreach (object child in (GetChildren(graph) ?? Enumerable.Empty<object>()).Cast<object>().ToArray())
        {
            if (!(child is UnityEngine.Object unityObject) ||
                !suffixes.Any(suffix => string.Equals(unityObject.name, prefix + suffix, StringComparison.Ordinal)))
                continue;
            if (parameterType != null && parameterType.IsInstanceOfType(child))
            {
                foreach (object output in GetOutputSlots(child).Cast<object>())
                    output.GetType().GetMethod("UnlinkAll", new[] { typeof(bool) })?.Invoke(output, new object[] { true });
            }
            else
            {
                foreach (object slot in GetInputSlots(child).Cast<object>().Concat(GetOutputSlots(child).Cast<object>()))
                    slot.GetType().GetMethod("UnlinkAll", new[] { typeof(bool) })?.Invoke(slot, new object[] { true });
            }
            RemoveGraphChild(graph, child);
        }
    }

    private static void RemoveGraphChildrenByPrefix(object graph, string prefix)
    {
        Type parameterType = FindVfxEditorType(AppDomain.CurrentDomain.GetAssemblies(), "UnityEditor.VFX.VFXParameter");
        foreach (object child in (GetChildren(graph) ?? Enumerable.Empty<object>()).Cast<object>().ToArray())
        {
            if (!(child is UnityEngine.Object unityObject) ||
                !unityObject.name.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            if (parameterType != null && parameterType.IsInstanceOfType(child))
            {
                foreach (object output in GetOutputSlots(child).Cast<object>())
                    output.GetType().GetMethod("UnlinkAll", new[] { typeof(bool) })?.Invoke(output, new object[] { true });
            }
            else
            {
                foreach (object slot in GetInputSlots(child).Cast<object>().Concat(GetOutputSlots(child).Cast<object>()))
                    slot.GetType().GetMethod("UnlinkAll", new[] { typeof(bool) })?.Invoke(slot, new object[] { true });
            }
            RemoveGraphChild(graph, child);
        }
    }

    private static void RemoveBlocksWithAttribute(object context, string blockTypeName, string attributeName)
    {
        foreach (object block in (GetChildren(context) ?? Enumerable.Empty<object>()).Cast<object>().Where(child =>
            child.GetType().FullName == blockTypeName &&
            string.Equals(FindField(child.GetType(), "attribute")?.GetValue(child) as string,
                attributeName, StringComparison.Ordinal)).ToArray())
        {
            foreach (object slot in GetInputSlots(block).Cast<object>().Concat(GetOutputSlots(block).Cast<object>()))
                slot.GetType().GetMethod("UnlinkAll", new[] { typeof(bool) })?.Invoke(slot, new object[] { true });
            MethodInfo removeChild = context.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(method => method.Name == "RemoveChild" && method.GetParameters().Length == 2);
            removeChild?.Invoke(context, new object[] { block, false });
        }
    }

    private static object EnsureOperator(object graph, string typeName, string label)
    {
        Type type = FindVfxEditorType(AppDomain.CurrentDomain.GetAssemblies(), typeName);
        object model = (GetChildren(graph) ?? Enumerable.Empty<object>()).Cast<object>().FirstOrDefault(child =>
            child.GetType() == type && string.Equals(((UnityEngine.Object)child).name, label, StringComparison.Ordinal));
        if (model != null)
            return model;
        model = ScriptableObject.CreateInstance(type);
        ((UnityEngine.Object)model).name = label;
        type.GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(model, new object[] { false });
        graph.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance)
            .Invoke(graph, new object[] { model, -1, false });
        return model;
    }

    private static object EnsureCompare(object graph, string label, string condition)
    {
        object compare = EnsureOperator(graph, "UnityEditor.VFX.Operator.Condition", label);
        FieldInfo setting = FindField(compare.GetType(), "condition");
        setting.SetValue(compare, Enum.Parse(setting.FieldType, condition));
        compare.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(compare, new object[] { false });
        return compare;
    }

    private static object EnsureAttributeParameter(object graph, string label, string attribute, string mask,
        string location = "Current")
    {
        object parameter = EnsureOperator(graph, "UnityEditor.VFX.VFXAttributeParameter", label);
        FindField(parameter.GetType(), "attribute").SetValue(parameter, attribute);
        FindField(parameter.GetType(), "mask").SetValue(parameter, mask);
        FieldInfo locationField = FindField(parameter.GetType(), "location");
        locationField.SetValue(parameter, Enum.Parse(locationField.FieldType, location));
        parameter.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(parameter, new object[] { false });
        return parameter;
    }

    private static object EnsureAttributeComponent(object graph, string label, string attribute, string component,
        string location = "Current")
    {
        object vectorAttribute = EnsureAttributeParameter(graph, label + "-vector", attribute, "xyz", location);
        object vector4 = EnsureOperator(graph, "UnityEditor.VFX.Operator.AppendVector", label + "-vector4");
        MethodInfo setOperandType = vector4.GetType().GetMethod("SetOperandType", new[] { typeof(int), typeof(Type) });
        if (setOperandType == null)
            throw new InvalidOperationException("Unity VFX Graph AppendVector cannot promote the " + attribute + " attribute for component selection.");
        setOperandType.Invoke(vector4, new object[] { 0, GetSlotValueType(GetOutputSlot(vectorAttribute)) });
        setOperandType.Invoke(vector4, new object[] { 1, typeof(float) });
        vector4.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)
            ?.Invoke(vector4, new object[] { false });
        LinkVfxSlots(GetOutputSlot(vectorAttribute), GetInputSlots(vector4).Cast<object>().ElementAt(0));
        SetInputValue(GetInputSlots(vector4).Cast<object>().ElementAt(1), 0f);

        object swizzle = EnsureOperator(graph, "UnityEditor.VFX.Operator.Swizzle", label);
        FindField(swizzle.GetType(), "mask").SetValue(swizzle, component);
        swizzle.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)
            ?.Invoke(swizzle, new object[] { false });
        LinkVfxSlots(GetOutputSlot(vector4), GetInputSlots(swizzle).Cast<object>().FirstOrDefault());
        return swizzle;
    }

    private static object GetOutputSlot(object model)
    {
        return GetOutputSlots(model).Cast<object>().FirstOrDefault();
    }

    private static void LinkVfxSlots(object outputSlot, object inputSlot)
    {
        if (outputSlot == null || inputSlot == null)
            throw new InvalidOperationException("Could not find VFX operator slots while building the fountain cutoff logic.");
        MethodInfo link = inputSlot.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(method => method.Name == "Link" && method.GetParameters().Length == 2 &&
                method.GetParameters()[1].ParameterType == typeof(bool));
        inputSlot.GetType().GetMethod("UnlinkAll", new[] { typeof(bool) })?.Invoke(inputSlot, new object[] { true });
        if (link == null || !(bool)link.Invoke(inputSlot, new object[] { outputSlot, true }))
            throw new InvalidOperationException("Could not connect VFX operator nodes for the fountain cutoff logic.");
    }

    private static void SetInputValue(object slot, object value)
    {
        if (slot == null || GetSlotValueType(slot) != value.GetType())
            throw new InvalidOperationException("A fountain cutoff operator input has an unexpected value type.");
        slot.GetType().GetProperty("value").SetValue(slot, value);
    }

    private static void EnsureAliveSetter(object context, string label, object valueOutput)
    {
        object block = EnsureAttributeSetterBlock(context, label, "alive", "Overwrite");
        LinkVfxSlots(valueOutput, FindInputSlot(block, "Alive"));
    }

    private static object EnsureAttributeSetterBlock(object context, string label, string attribute, string composition)
    {
        string typeName = "UnityEditor.VFX.Block.SetAttribute";
        Type type = FindVfxEditorType(AppDomain.CurrentDomain.GetAssemblies(), typeName);
        object block = (GetChildren(context) ?? Enumerable.Empty<object>()).Cast<object>().FirstOrDefault(child =>
            child.GetType() == type && string.Equals(((UnityEngine.Object)child).name, label, StringComparison.Ordinal));
        if (block == null)
        {
            block = ScriptableObject.CreateInstance(type);
            ((UnityEngine.Object)block).name = label;
        }
        FindField(type, "attribute").SetValue(block, attribute);
        FieldInfo compositionField = FindField(type, "Composition");
        compositionField.SetValue(block, Enum.Parse(compositionField.FieldType, composition));
        FieldInfo randomField = FindField(type, "Random");
        randomField.SetValue(block, Enum.Parse(randomField.FieldType, "Off"));
        type.GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(block, new object[] { false });
        if (!(GetChildren(context) ?? Enumerable.Empty<object>()).Cast<object>().Contains(block))
            context.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance)
                .Invoke(context, new object[] { block, -1, true });
        EditorUtility.SetDirty((UnityEngine.Object)block);
        return block;
    }

    private static void RemoveContextBlocks(object context, string blockTypeName)
    {
        foreach (object block in (GetChildren(context) ?? Enumerable.Empty<object>()).Cast<object>()
            .Where(child => child.GetType().FullName == blockTypeName).ToArray())
        {
            foreach (object slot in GetInputSlots(block).Cast<object>().Concat(GetOutputSlots(block).Cast<object>()))
                slot.GetType().GetMethod("UnlinkAll", new[] { typeof(bool) })?.Invoke(slot, new object[] { true });
            block.GetType().GetMethod("UnlinkAll", BindingFlags.Public | BindingFlags.Instance)?.Invoke(block, null);
            MethodInfo removeChild = context.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(method => method.Name == "RemoveChild" && method.GetParameters().Length == 2);
            if (removeChild == null)
                throw new InvalidOperationException("Unity VFX Graph cannot remove the obsolete kill block.");
            removeChild.Invoke(context, new object[] { block, false });
        }
    }

    private static void RemoveGraphParameter(object graph, string name)
    {
        Type parameterType = FindVfxEditorType(AppDomain.CurrentDomain.GetAssemblies(), "UnityEditor.VFX.VFXParameter");
        object parameter = (GetChildren(graph) ?? Enumerable.Empty<object>()).Cast<object>().FirstOrDefault(child =>
            parameterType.IsInstanceOfType(child) &&
            string.Equals(parameterType.GetProperty("exposedName")?.GetValue(child) as string, name, StringComparison.Ordinal));
        if (parameter == null)
            return;
        foreach (object slot in GetOutputSlots(parameter).Cast<object>())
            slot.GetType().GetMethod("UnlinkAll", new[] { typeof(bool) })?.Invoke(slot, new object[] { true });
        RemoveGraphChild(graph, parameter);
    }

    private static object EnsureVectorParameter(object graph, string name, Vector3 defaultValue)
    {
        return EnsureParameter(graph, name, typeof(Vector3), defaultValue);
    }

    private static object EnsureVector2Parameter(object graph, string name, Vector2 defaultValue)
    {
        return EnsureParameter(graph, name, typeof(Vector2), defaultValue);
    }

    private static object EnsureTextureParameter(object graph, string name, Texture2D defaultValue)
    {
        return EnsureParameter(graph, name, typeof(Texture2D), defaultValue);
    }

    private static object EnsureFloatParameter(object graph, string name, float defaultValue)
    {
        return EnsureParameter(graph, name, typeof(float), defaultValue);
    }

    private static object EnsureUIntParameter(object graph, string name, uint defaultValue)
    {
        return EnsureParameter(graph, name, typeof(uint), defaultValue);
    }

    private static object EnsureParameter(object graph, string name, Type valueType, object defaultValue)
    {
        Type parameterType = FindVfxEditorType(AppDomain.CurrentDomain.GetAssemblies(), "UnityEditor.VFX.VFXParameter");
        if (parameterType == null)
            throw new InvalidOperationException("Unity VFX Graph has no parameter model for " + name + ".");

        object parameter = (GetChildren(graph) ?? Enumerable.Empty<object>()).Cast<object>()
            .FirstOrDefault(child => parameterType.IsInstanceOfType(child) &&
                string.Equals(parameterType.GetProperty("exposedName")?.GetValue(child) as string, name, StringComparison.Ordinal));
        if (parameter == null)
        {
            parameter = ScriptableObject.CreateInstance(parameterType);
            parameterType.GetMethod("Init", BindingFlags.Public | BindingFlags.Instance)
                .Invoke(parameter, new object[] { valueType });
            FindField(parameterType, "m_ExposedName").SetValue(parameter, name);
            FindField(parameterType, "m_Exposed").SetValue(parameter, true);
            graph.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance)
                .Invoke(graph, new object[] { parameter, -1, false });
        }

        parameterType.GetProperty("value").SetValue(parameter, defaultValue);
        EditorUtility.SetDirty((UnityEngine.Object)parameter);
        graph.GetType().GetMethod("BuildParameterInfo", BindingFlags.Public | BindingFlags.Instance)?.Invoke(graph, null);
        return parameter;
    }

    private static void LinkParameterToSlot(object graph, string parameterName, object inputSlot)
    {
        if (inputSlot == null)
            throw new InvalidOperationException("Could not find the VFX input slot for '" + parameterName + "'.");
        Type slotType = GetSlotValueType(inputSlot);
        object defaultValue = slotType == typeof(float) ? (object)0f :
            slotType == typeof(uint) ? 0u :
            slotType == typeof(Vector2) ? (object)Vector2.zero :
            slotType == typeof(Vector3) || slotType.FullName == "UnityEditor.VFX.Vector" ? (object)Vector3.zero :
            slotType == typeof(Texture2D) ? (object)Texture2D.whiteTexture :
            slotType == typeof(Texture3D) ? GetDefaultSdfTexture() :
            slotType == typeof(Matrix4x4) || slotType.FullName == "UnityEditor.VFX.OrientedBox"
                ? (object)Matrix4x4.identity : null;
        if (defaultValue == null)
            throw new InvalidOperationException("Unsupported exposed VFX parameter type: " + slotType.FullName);
        Type parameterType = FindVfxEditorType(AppDomain.CurrentDomain.GetAssemblies(), "UnityEditor.VFX.VFXParameter");
        object parameter = (GetChildren(graph) ?? Enumerable.Empty<object>()).Cast<object>().FirstOrDefault(child =>
            parameterType.IsInstanceOfType(child) &&
            string.Equals(parameterType.GetProperty("exposedName")?.GetValue(child) as string,
                parameterName, StringComparison.Ordinal));
        if (parameter == null)
            parameter = EnsureParameter(graph, parameterName,
                slotType.FullName == "UnityEditor.VFX.Vector" ? typeof(Vector3) :
                slotType.FullName == "UnityEditor.VFX.OrientedBox" ? typeof(Matrix4x4) : slotType, defaultValue);
        object outputSlot = GetOutputSlots(parameter).Cast<object>().FirstOrDefault();
        MethodInfo link = inputSlot.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(method => method.Name == "Link" && method.GetParameters().Length == 2 &&
                method.GetParameters()[1].ParameterType == typeof(bool));
        if (outputSlot == null || link == null)
            throw new InvalidOperationException("Could not connect VFX property '" + parameterName + "'.");
        inputSlot.GetType().GetMethod("UnlinkAll", new[] { typeof(bool) })?.Invoke(inputSlot, new object[] { true });
        if (!(bool)link.Invoke(inputSlot, new object[] { outputSlot, true }))
            throw new InvalidOperationException("Could not connect VFX property '" + parameterName + "'.");
    }

    private static Texture3D GetDefaultSdfTexture()
    {
        Type resourcesType = FindVfxEditorType(AppDomain.CurrentDomain.GetAssemblies(), "UnityEditor.VFX.VFXResources");
        object defaults = resourcesType?.GetProperty("defaultResources", BindingFlags.Public | BindingFlags.Static)
            ?.GetValue(null);
        Texture3D texture = defaults?.GetType().GetProperty("signedDistanceField")?.GetValue(defaults) as Texture3D;
        if (texture == null)
            throw new InvalidOperationException("Unity VFX Graph has no default 3D SDF texture.");
        return texture;
    }

    private static object FindInputSlot(object target, string name)
    {
        return GetInputSlots(target).Cast<object>().FirstOrDefault(slot =>
            string.Equals(slot.GetType().GetProperty("name")?.GetValue(slot) as string, name, StringComparison.OrdinalIgnoreCase));
    }

    private static object FindNestedInputSlot(object target, string name)
    {
        foreach (object slot in GetInputSlots(target).Cast<object>())
        {
            object match = FindNestedInputSlotRecursive(slot, name);
            if (match != null)
                return match;
        }
        return null;
    }

    private static object FindNestedInputSlotRecursive(object slot, string name)
    {
        if (string.Equals(slot.GetType().GetProperty("name")?.GetValue(slot) as string,
            name, StringComparison.OrdinalIgnoreCase))
            return slot;

        foreach (object child in (GetChildren(slot) ?? Enumerable.Empty<object>()).Cast<object>())
        {
            object match = FindNestedInputSlotRecursive(child, name);
            if (match != null)
                return match;
        }
        return null;
    }

    private static object FindNamedInputSlot(object graph, string name)
    {
        foreach (object child in (GetChildren(graph) ?? Enumerable.Empty<object>()).Cast<object>())
        {
            object slot = FindNamedInputSlotRecursive(child, name);
            if (slot != null)
                return slot;
        }
        return null;
    }

    private static object FindNamedInputSlotRecursive(object node, string name)
    {
        object slot = FindInputSlot(node, name);
        if (slot != null)
            return slot;
        foreach (object child in (GetChildren(node) ?? Enumerable.Empty<object>()).Cast<object>())
        {
            slot = FindNamedInputSlotRecursive(child, name);
            if (slot != null)
                return slot;
        }
        return null;
    }

    private static object EnsureAttributeMultiplierBlock(object context, Type blockBaseType, string label,
        string attribute, Type valueType, object defaultValue)
    {
        const string blockTypeName = "UnityEditor.VFX.Block.SetAttribute";
        Type blockType = blockBaseType.Assembly.GetType(blockTypeName);
        object block = (GetChildren(context) ?? Enumerable.Empty<object>()).Cast<object>().FirstOrDefault(child =>
            child.GetType().FullName == blockTypeName &&
            string.Equals(((UnityEngine.Object)child).name, label, StringComparison.Ordinal));
        if (block == null)
        {
            block = ScriptableObject.CreateInstance(blockType);
            ((UnityEngine.Object)block).name = label;
            FindField(blockType, "attribute").SetValue(block, attribute);
            FieldInfo composition = FindField(blockType, "Composition");
            composition.SetValue(block, Enum.Parse(composition.FieldType, "Multiply"));
            FieldInfo random = FindField(blockType, "Random");
            random.SetValue(block, Enum.Parse(random.FieldType, "Off"));
            blockType.GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(block, new object[] { false });
            context.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance)
                .Invoke(context, new object[] { block, -1, true });
        }

        object valueSlot = FindInputSlot(block, char.ToUpperInvariant(attribute[0]) + attribute.Substring(1));
        if (valueSlot == null || GetSlotValueType(valueSlot) != valueType)
            throw new InvalidOperationException("VFX multiplier block has no supported value slot for " + attribute + ".");
        valueSlot.GetType().GetProperty("value").SetValue(valueSlot, defaultValue);
        EditorUtility.SetDirty((UnityEngine.Object)block);
        return valueSlot;
    }

    private static void EnsureAttributeVectorOffset(object graph, object context, Type blockBaseType,
        string label, string attribute, string parameterName, Vector3 defaultValue)
    {
        const string blockTypeName = "UnityEditor.VFX.Block.SetAttribute";
        Type blockType = blockBaseType.Assembly.GetType(blockTypeName);
        object block = (GetChildren(context) ?? Enumerable.Empty<object>()).Cast<object>().FirstOrDefault(child =>
            child.GetType().FullName == blockTypeName &&
            string.Equals(((UnityEngine.Object)child).name, label, StringComparison.Ordinal));
        if (block == null)
        {
            block = ScriptableObject.CreateInstance(blockType);
            ((UnityEngine.Object)block).name = label;
            FindField(blockType, "attribute").SetValue(block, attribute);
            FieldInfo composition = FindField(blockType, "Composition");
            composition.SetValue(block, Enum.Parse(composition.FieldType, "Add"));
            FieldInfo source = FindField(blockType, "Source");
            source.SetValue(block, Enum.Parse(source.FieldType, "Slot"));
            FieldInfo random = FindField(blockType, "Random");
            random.SetValue(block, Enum.Parse(random.FieldType, "Off"));
            blockType.GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(block, new object[] { false });
            context.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance)
                .Invoke(context, new object[] { block, -1, true });
        }

        object valueSlot = FindVectorInputSlot(block, char.ToUpperInvariant(attribute[0]) + attribute.Substring(1));
        Type valueType = valueSlot == null ? null : GetSlotValueType(valueSlot);
        if (valueType != typeof(Vector3) && valueType?.FullName != "UnityEditor.VFX.Vector")
        {
            string slots = string.Join(", ", GetInputSlots(block).Cast<object>().Select(DescribeSlotTree));
            throw new InvalidOperationException("VFX source position block has no Vector3 input slot. Inputs: " + slots);
        }
        EnsureVectorParameter(graph, parameterName, defaultValue);
        LinkParameterToSlot(graph, parameterName, valueSlot);
        EditorUtility.SetDirty((UnityEngine.Object)block);
    }

    private static object FindVectorInputSlot(object target, string name)
    {
        foreach (object slot in GetInputSlots(target).Cast<object>())
        {
            object match = FindVectorInputSlotRecursive(slot, name);
            if (match != null)
                return match;
        }
        return null;
    }

    private static object FindVectorInputSlotRecursive(object slot, string name)
    {
        if (string.Equals(slot.GetType().GetProperty("name")?.GetValue(slot) as string,
                name, StringComparison.OrdinalIgnoreCase))
        {
            Type valueType = GetSlotValueType(slot);
            if (valueType == typeof(Vector3) || valueType?.FullName == "UnityEditor.VFX.Vector")
                return slot;
        }

        foreach (object child in (GetChildren(slot) ?? Enumerable.Empty<object>()).Cast<object>())
        {
            object match = FindVectorInputSlotRecursive(child, name);
            if (match != null)
                return match;
        }
        return null;
    }

    private static string DescribeSlotTree(object slot)
    {
        string slotName = slot.GetType().GetProperty("name")?.GetValue(slot) as string ?? "?";
        Type slotValueType = GetSlotValueType(slot);
        string result = slotName + ":" + (slotValueType?.FullName ?? "?");
        object children = GetChildren(slot);
        if (children is IEnumerable enumerable)
        {
            string nested = string.Join(",", enumerable.Cast<object>().Select(DescribeSlotTree));
            if (!string.IsNullOrEmpty(nested))
                result += "[" + nested + "]";
        }
        return result;
    }

    private static object EnsureNamedBlock(object context, Type blockBaseType, string blockTypeName, string label)
    {
        Type blockType = blockBaseType.Assembly.GetType(blockTypeName);
        object block = (GetChildren(context) ?? Enumerable.Empty<object>()).Cast<object>()
            .FirstOrDefault(child => child.GetType() == blockType &&
                string.Equals(((UnityEngine.Object)child).name, label, StringComparison.Ordinal));
        if (block == null)
        {
            block = ScriptableObject.CreateInstance(blockType);
            blockType.GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(block, new object[] { false });
            context.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance)
                .Invoke(context, new object[] { block, -1, true });
        }
        ((UnityEngine.Object)block).name = label;
        return block;
    }

    private static void EnsureWindForceBlock(object graph, object updateContext, Type blockBaseType)
    {
        object block = EnsureNamedBlock(updateContext, blockBaseType, "UnityEditor.VFX.Block.Force", "fountain-wind-force");
        object forceSlot = GetInputSlots(block).Cast<object>().FirstOrDefault(slot =>
            string.Equals(slot.GetType().GetProperty("name")?.GetValue(slot) as string, "Force", StringComparison.OrdinalIgnoreCase));
        if (forceSlot == null)
            throw new InvalidOperationException("The VFX Force block has no Force input.");
        LinkParameterToSlot(graph, "FountainWindAcceleration", forceSlot);
        EditorUtility.SetDirty((UnityEngine.Object)block);
    }

    private static void ConfigureParticleBounds(object initialize, Vector3 center, Vector3 size)
    {
        object data = initialize.GetType().GetMethod("GetData", BindingFlags.Public | BindingFlags.Instance).Invoke(initialize, null);
        FieldInfo boundsMode = FindField(data.GetType(), "boundsMode");
        if (boundsMode == null || !boundsMode.FieldType.IsEnum)
            throw new InvalidOperationException("Could not set manual VFX particle bounds.");
        object manualBounds = Enum.ToObject(boundsMode.FieldType, 1);
        data.GetType().GetMethod("SetSettingValue", new[] { typeof(string), typeof(object) })
            ?.Invoke(data, new[] { (object)"boundsMode", manualBounds });
        boundsMode.SetValue(data, manualBounds); // Manual

        foreach (object slot in GetInputSlots(initialize))
        {
            if (!string.Equals(slot.GetType().GetProperty("name")?.GetValue(slot) as string, "bounds", StringComparison.Ordinal))
                continue;
            Type valueType = GetSlotValueType(slot);
            object value = Activator.CreateInstance(valueType);
            valueType.GetField("center").SetValue(value, center);
            valueType.GetField("size").SetValue(value, size);
            slot.GetType().GetProperty("value").SetValue(slot, value);
        }

        EditorUtility.SetDirty((UnityEngine.Object)data);
    }

    private static IEnumerable GetInputSlots(object block)
    {
        return block.GetType().GetProperty("inputSlots", BindingFlags.Public | BindingFlags.Instance).GetValue(block) as IEnumerable;
    }

    private static IEnumerable GetOutputSlots(object block)
    {
        return block.GetType().GetProperty("outputSlots", BindingFlags.Public | BindingFlags.Instance).GetValue(block) as IEnumerable;
    }

    private static void AddImpactRippleSystem()
    {
        Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
        Type resourceExtensions = FindVfxEditorType(assemblies, "UnityEditor.VFX.VisualEffectResourceExtensions");
        Type objectExtensions = FindVfxEditorType(assemblies, "UnityEditor.VFX.VisualEffectObjectExtensions");
        Type blockBaseType = FindVfxEditorType(assemblies, "UnityEditor.VFX.VFXBlock");
        Type contextBaseType = FindVfxEditorType(assemblies, "UnityEditor.VFX.VFXContext");
        object visualEffectAsset = AssetDatabase.LoadAssetAtPath<VisualEffectAsset>(AssetPath);
        object resource = objectExtensions?.GetMethod("GetResource", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?.Invoke(null, new[] { visualEffectAsset });
        object graph = resourceExtensions?.GetMethod("GetOrCreateGraph", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?.Invoke(null, new[] { resource });
        if (graph == null || blockBaseType == null || contextBaseType == null)
            throw new InvalidOperationException("Could not access the VFX graph to create impact ripples.");

        RemoveGraphParameter(graph, "FountainSplashCount");
        RemoveGraphParameter(graph, "FountainSplashSpeed");
        RemoveGraphParameter(graph, "FountainSplashConeAngle");
        RemoveGraphParameter(graph, "FountainDropletSpeed");
        RemoveGraphParameter(graph, "FountainDropletConeAngle");

        object[] contexts = GetChildren(graph).Cast<object>().Where(child => contextBaseType.IsInstanceOfType(child)).ToArray();
        RemoveDuplicateImpactContexts(graph, contexts);
        contexts = GetChildren(graph).Cast<object>().Where(child => contextBaseType.IsInstanceOfType(child)).ToArray();
        object[] mainContexts = contexts.Where(child => !(GetContextLabel(child) ?? string.Empty).StartsWith("fountain-impact-", StringComparison.Ordinal)).ToArray();
        object initialize = mainContexts.FirstOrDefault(child => child.GetType().Name == "VFXBasicInitialize");
        object update = mainContexts.FirstOrDefault(child => child.GetType().Name == "VFXBasicUpdate");
        object output = mainContexts.FirstOrDefault(child => child.GetType().Name.Contains("Output"));
        if (initialize == null || update == null || output == null)
            throw new InvalidOperationException("Could not find the fountain particle system contexts needed for impact ripples.");
        // The launch vector is built from independent azimuth/elevation angles
        // and a separately sampled speed. Keep the manual simulation bounds
        // above the full ballistic envelope: the UI allows 50 m/s and a source
        // offset up to 20 m, which reaches roughly 148 m at the apex.
        ConfigureParticleBounds(initialize, new Vector3(5f, 85f, 5f), new Vector3(600f, 200f, 600f));

        foreach (object oldEventContext in contexts.Where(child => (GetContextLabel(child) ?? string.Empty).EndsWith("-event", StringComparison.Ordinal)))
            oldEventContext.GetType().GetMethod("UnlinkAll", BindingFlags.Public | BindingFlags.Instance)?.Invoke(oldEventContext, null);

        object[] eventBlocks = EnsureGpuEventOnDieBlocks(graph, update, blockBaseType, 2);
        RemoveGraphChildrenByPrefix(graph, "fountain-ripple-event-surface-filter-");
        RemoveGraphChildrenByPrefix(graph, "fountain-spray-event-surface-filter-");
        object[] bubble = EnsureParticleSystem(graph, contexts, initialize, update, output, "bubble", "ripple");
        object[] spray = EnsureParticleSystem(graph, contexts, initialize, update, output, "spray", null);
        object foamOutput = contexts.FirstOrDefault(child => GetContextLabel(child) == "fountain-impact-foam-output" ||
            GetContextLabel(child) == "fountain-impact-ring-output");
        if (foamOutput == null)
        {
            object[] ring = EnsureParticleSystem(graph, contexts, initialize, update, output, "ring", null);
            ring[1].GetType().GetMethod("UnlinkAll", BindingFlags.Public | BindingFlags.Instance)?.Invoke(ring[1], null);
            ring[0].GetType().GetMethod("UnlinkAll", BindingFlags.Public | BindingFlags.Instance)?.Invoke(ring[0], null);
            RemoveGraphChild(graph, ring[1]);
            RemoveGraphChild(graph, ring[0]);
            foamOutput = ring[2];
        }
        foamOutput = EnsureUnlitFoamOutput(graph, bubble[1], foamOutput);
        object rippleEvent = FindOrCreateGpuEventContext(graph, contexts,
            "fountain-impact-ripple-event", "fountain-impact-bubble-event", "fountain-impact-surface-event");
        object sprayEvent = FindOrCreateGpuEventContext(graph, contexts, "fountain-impact-spray-event");
        object splashFoamEvent = FindOrCreateGpuEventContext(graph, contexts, "fountain-impact-splash-foam-event");
        ConnectGpuEventBlock(eventBlocks[0], rippleEvent);
        ConnectGpuEventBlock(eventBlocks[1], sprayEvent);
        EnsureContextLink(rippleEvent, bubble[0]);
        EnsureContextLink(sprayEvent, spray[0]);
        object splashFoamEventBlock = EnsureSingleGpuEventOnDieBlock(spray[1], "fountain-splash-foam-event-count", 1u);
        RemoveGraphChildrenByPrefix(graph, "fountain-splash-foam-event-surface-filter-");
        ConnectGpuEventBlock(splashFoamEventBlock, splashFoamEvent);
        foreach (object obsoleteEvent in contexts.Where(child => child != rippleEvent && child != sprayEvent &&
            (GetContextLabel(child) == "fountain-impact-ring-event" ||
             GetContextLabel(child) == "fountain-impact-bubble-event" ||
             GetContextLabel(child) == "fountain-impact-surface-event")))
        {
            foreach (object slot in GetInputSlots(obsoleteEvent).Cast<object>().Concat(GetOutputSlots(obsoleteEvent).Cast<object>()))
                slot.GetType().GetMethod("UnlinkAll", new[] { typeof(bool) })?.Invoke(slot, new object[] { true });
            RemoveGraphChild(graph, obsoleteEvent);
        }
        EditorUtility.SetDirty((UnityEngine.Object)rippleEvent);
        EditorUtility.SetDirty((UnityEngine.Object)sprayEvent);

        ConfigureImpactFoamSystem(graph, bubble, foamOutput, blockBaseType,
            impactPositionLabel: "fountain-bubble-impact-spawn-position");
        object[] splashFoam = EnsureParticleSystem(graph, contexts, bubble[0], bubble[1], foamOutput,
            "splash-foam", null);
        EnsureContextLink(splashFoamEvent, splashFoam[0]);
        ConfigureImpactFoamSystem(graph, splashFoam, splashFoam[2], blockBaseType,
            "FountainSplashFoamSizeMultiplier",
            impactPositionLabel: "fountain-splash-foam-impact-spawn-position");
        ConfigureImpactSystem(graph, spray, blockBaseType, "spray", 0f);
        ConfigurePerParticleConeVelocity(graph, spray[0], "fountain-spray", 45f, 0f, 1f,
            null, "FountainSplashConeWidth");
        ConfigureImpactSplashVelocity(graph, spray[0], "fountain-spray",
            "FountainSplashMomentumRetention");
        // Splash size uses the level-20 droplet size from settings. It is
        // deliberately independent of the current camera-driven particle LOD.
        MethodInfo addSprayBlock = spray[0].GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance);
        EnsureRandomAttribute(spray[0], blockBaseType, addSprayBlock, "size", 2,
            new Vector3(0.17f, 0f, 0f), new Vector3(0.27f, 0f, 0f));
        ConfigureRandomSizeRange(graph, spray[0], "fountain-splash-base-size", "size",
            0.17f, 0.27f, "FountainSplashBaseDropletSize");
        object splashSize = EnsureAttributeMultiplierBlock(spray[0], blockBaseType,
            "fountain-splash-size-multiplier", "size", typeof(float), 1f);
        EnsureFloatParameter(graph, "FountainSplashSizeMultiplier", 0.4f);
        LinkParameterToSlot(graph, "FountainSplashSizeMultiplier", splashSize);
        EnsureRandomAttribute(spray[0], blockBaseType, addSprayBlock, "texIndex", 2,
            Vector3.zero, new Vector3(19f, 0f, 0f));
        EnsureRandomAttribute(spray[0], blockBaseType, addSprayBlock, "lifetime", 2,
            new Vector3(0.8f, 0f, 0f), new Vector3(1f, 0f, 0f));
        RemoveBlocksWithAttribute(spray[0], "UnityEditor.VFX.Block.SetCustomAttribute", "fountainClearedImpactPlane");
        MethodInfo addSprayUpdateBlock = spray[1].GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance);
        object splashGravity = EnsureBlock("UnityEditor.VFX.Block.Gravity", spray[1], blockBaseType, addSprayUpdateBlock, gravity: true);
        LinkParameterToSlot(graph, "FountainGravityAcceleration", GetInputSlots(splashGravity).Cast<object>().First());
        RemoveContextBlocks(spray[1], "UnityEditor.VFX.Block.KillAABox");
        RemoveBlocksWithAttribute(spray[0], "UnityEditor.VFX.Block.SetCustomAttribute", "fountainWasAboveCutoff");
        EnsurePropMeshCollisionBlock(graph, spray[1], addSprayUpdateBlock, "fountain-splash-prop-collision");
        EnsurePlaneImpactKillBlock(graph, spray[1], "fountain-splash-plane-impact");
        RemoveObsoleteCutoffNodes(graph, spray[1], "fountain-splash-cutoff-kill");

        ConfigureParticleBounds(bubble[0], Vector3.zero, new Vector3(20f, 12f, 20f));
        ConfigureParticleBounds(spray[0], Vector3.zero, new Vector3(20f, 12f, 20f));
        ConfigureParticleBounds(splashFoam[0], Vector3.zero, new Vector3(20f, 12f, 20f));
        MoveGpuEventBlocksAfterCutoff(update);
        MoveGpuEventBlocksAfterCutoff(spray[1]);
        ValidatePlaneEventOrdering(update, "fountain-jet-plane-impact");
        ValidatePlaneEventOrdering(spray[1], "fountain-splash-plane-impact");
        EditorUtility.SetDirty((UnityEngine.Object)resource);
        EditorUtility.SetDirty((UnityEngine.Object)graph);
    }

    private static void MoveGpuEventBlocksAfterCutoff(object updateContext)
    {
        const string eventBlockType = "UnityEditor.VFX.Block.GPUEventOnDie";
        object[] eventBlocks = (GetChildren(updateContext) ?? Enumerable.Empty<object>()).Cast<object>()
            .Where(child => child.GetType().FullName == eventBlockType).ToArray();
        MethodInfo addChild = updateContext.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance);
        if (addChild == null)
            throw new InvalidOperationException("Unity VFX Graph cannot order impact events after the particle cutoff blocks.");

        // Update blocks execute in order. The cutoff writes alive=false, so the
        // GPUEventOnDie blocks must run afterwards to observe the death this frame.
        foreach (object block in eventBlocks)
            addChild.Invoke(updateContext, new[] { block, (object)-1, true });
    }

    private static void RemoveDuplicateImpactContexts(object graph, object[] contexts)
    {
        var seenLabels = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        foreach (object context in contexts)
        {
            string label = GetContextLabel(context);
            if (string.IsNullOrEmpty(label) || !label.StartsWith("fountain-impact-", StringComparison.Ordinal))
                continue;
            if (!seenLabels.Add(label))
            {
                context.GetType().GetMethod("UnlinkAll", BindingFlags.Public | BindingFlags.Instance)?.Invoke(context, null);
                RemoveGraphChild(graph, context);
            }
        }
    }

    private static object[] EnsureGpuEventOnDieBlocks(object graph, object updateContext, Type blockBaseType, int requiredCount)
    {
        const string blockTypeName = "UnityEditor.VFX.Block.GPUEventOnDie";
        Type blockType = blockBaseType.Assembly.GetType(blockTypeName);
        var existingBlocks = (GetChildren(updateContext) ?? Enumerable.Empty<object>()).Cast<object>()
            .Where(child => child.GetType().FullName == blockTypeName).ToList();
        string[] labels = { "fountain-ripple-event-count", "fountain-spray-event-count" };
        var blocks = new System.Collections.Generic.List<object>();
        var remaining = new System.Collections.Generic.List<object>(existingBlocks);
        for (int i = 0; i < requiredCount; i++)
        {
            object block = remaining.FirstOrDefault(candidate =>
                string.Equals(((UnityEngine.Object)candidate).name, labels[i], StringComparison.Ordinal));
            if (block == null)
                block = remaining.FirstOrDefault(candidate => string.IsNullOrEmpty(((UnityEngine.Object)candidate).name));
            if (block != null)
                remaining.Remove(block);
            blocks.Add(block);
        }
        MethodInfo addChild = updateContext.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance);
        for (int i = 0; i < requiredCount; i++)
        {
            if (blocks[i] == null)
            {
                object block = ScriptableObject.CreateInstance(blockType);
                blockType.GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(block, new object[] { false });
                addChild.Invoke(updateContext, new object[] { block, -1, true });
                blocks[i] = block;
            }
            ((UnityEngine.Object)blocks[i]).name = labels[i];
        }
        foreach (object extra in remaining)
        {
            foreach (object slot in GetOutputSlots(extra).Cast<object>())
                slot.GetType().GetMethod("UnlinkAll", new[] { typeof(bool) })?.Invoke(slot, new object[] { true });
            RemoveGraphChild(updateContext, extra);
        }

        // A single foam patch per impact keeps the configured 0.1 particle
        // opacity from stacking twelve identical-position instances.
        uint[] counts = { 1u, 12u };
        for (int i = 0; i < requiredCount; i++)
        {
            object countSlot = GetInputSlots(blocks[i]).Cast<object>().FirstOrDefault(slot =>
                string.Equals(slot.GetType().GetProperty("name")?.GetValue(slot) as string, "count", StringComparison.Ordinal));
            if (countSlot == null || GetSlotValueType(countSlot) != typeof(uint))
                throw new InvalidOperationException("GPU Event On Die has no uint count input.");
            countSlot.GetType().GetMethod("UnlinkAll", new[] { typeof(bool) })?.Invoke(countSlot, new object[] { true });
            countSlot.GetType().GetProperty("value").SetValue(countSlot, counts[i]);
            if (i == 1)
                LinkParameterToSlot(graph, "FountainDropletCount", countSlot);
        }
        EnsureUIntParameter(graph, "FountainDropletCount", counts[1]);
        return blocks.ToArray();
    }

    private static object EnsureSingleGpuEventOnDieBlock(object updateContext, string label, uint count)
    {
        const string blockTypeName = "UnityEditor.VFX.Block.GPUEventOnDie";
        Type blockType = FindVfxEditorType(AppDomain.CurrentDomain.GetAssemblies(), blockTypeName);
        object block = (GetChildren(updateContext) ?? Enumerable.Empty<object>()).Cast<object>()
            .FirstOrDefault(child => child.GetType().FullName == blockTypeName &&
                string.Equals(((UnityEngine.Object)child).name, label, StringComparison.Ordinal));
        if (block == null)
        {
            block = ScriptableObject.CreateInstance(blockType);
            blockType.GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(block, new object[] { false });
            updateContext.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance)
                .Invoke(updateContext, new object[] { block, -1, true });
        }
        ((UnityEngine.Object)block).name = label;
        object countSlot = GetInputSlots(block).Cast<object>().FirstOrDefault(slot =>
            string.Equals(slot.GetType().GetProperty("name")?.GetValue(slot) as string, "count", StringComparison.Ordinal));
        if (countSlot == null || GetSlotValueType(countSlot) != typeof(uint))
            throw new InvalidOperationException("GPU Event On Die has no uint count input for " + label + ".");
        countSlot.GetType().GetMethod("UnlinkAll", new[] { typeof(bool) })?.Invoke(countSlot, new object[] { true });
        countSlot.GetType().GetProperty("value").SetValue(countSlot, count);
        EditorUtility.SetDirty((UnityEngine.Object)block);
        return block;
    }

    private static object FindOrCreateGpuEventContext(object graph, object[] contexts, string label, params string[] oldLabels)
    {
        object context = contexts.FirstOrDefault(child => GetContextLabel(child) == label);
        if (context == null)
        {
            foreach (string oldLabel in oldLabels)
            {
                context = contexts.FirstOrDefault(child => GetContextLabel(child) == oldLabel);
                if (context != null)
                    break;
            }
        }
        if (context == null)
        {
            Type contextType = FindVfxEditorType(AppDomain.CurrentDomain.GetAssemblies(), "UnityEditor.VFX.VFXBasicGPUEvent");
            context = ScriptableObject.CreateInstance(contextType);
            graph.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance)
                .Invoke(graph, new object[] { context, -1, false });
        }
        SetContextLabel(context, label);
        return context;
    }

    private static object[] EnsureParticleSystem(object graph, object[] contexts, object sourceInitialize,
        object sourceUpdate, object sourceOutput, string kind, string legacyKind)
    {
        string prefix = "fountain-impact-" + kind;
        object init = contexts.FirstOrDefault(child => GetContextLabel(child) == prefix + "-init");
        object update = contexts.FirstOrDefault(child => GetContextLabel(child) == prefix + "-update");
        object output = contexts.FirstOrDefault(child => GetContextLabel(child) == prefix + "-output");
        if (init == null && !string.IsNullOrEmpty(legacyKind))
        {
            string oldPrefix = "fountain-impact-" + legacyKind;
            init = contexts.FirstOrDefault(child => GetContextLabel(child) == oldPrefix + "-init");
            update = contexts.FirstOrDefault(child => GetContextLabel(child) == oldPrefix + "-update");
            output = contexts.FirstOrDefault(child => GetContextLabel(child) == oldPrefix + "-output");
        }
        if (init == null || update == null || output == null)
        {
            if (init != null)
                RemoveGraphChild(graph, init);
            if (update != null)
                RemoveGraphChild(graph, update);
            object[] duplicates = DuplicateContexts(new[] { sourceInitialize, sourceUpdate, sourceOutput });
            init = duplicates.FirstOrDefault(item => item.GetType().Name == "VFXBasicInitialize");
            update = duplicates.FirstOrDefault(item => item.GetType().Name == "VFXBasicUpdate");
            output = duplicates.FirstOrDefault(item => item.GetType() == sourceOutput.GetType());
            if (init == null || update == null || output == null)
                throw new InvalidOperationException("Unity could not duplicate the fountain impact particle contexts.");
            foreach (object duplicate in duplicates.Where(IsContextModel))
            {
                duplicate.GetType().GetMethod("UnlinkAll", BindingFlags.Public | BindingFlags.Instance)?.Invoke(duplicate, null);
                FindField(duplicate.GetType(), "m_Parent")?.SetValue(duplicate, null);
                graph.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance)
                    .Invoke(graph, new object[] { duplicate, -1, false });
            }
            init.GetType().GetMethod("SetDefaultData", BindingFlags.Public | BindingFlags.Instance)?.Invoke(init, new object[] { false });
        }

        SetContextLabel(init, prefix + "-init");
        SetContextLabel(update, prefix + "-update");
        SetContextLabel(output, prefix + "-output");
        RemoveAllChildren(init);
        RemoveAllChildren(update);
        return new[] { init, update, output };
    }

    private static void RemoveGraphChild(object graph, object child)
    {
        MethodInfo removeChild = graph.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(method => method.Name == "RemoveChild" && method.GetParameters().Length == 2);
        if (removeChild == null)
            throw new InvalidOperationException("Unity VFX Graph does not expose RemoveChild for repairing an incomplete particle system.");
        removeChild.Invoke(graph, new object[] { child, false });
    }

    private static void ConfigureImpactSystem(object graph, object[] system, Type blockBaseType, string kind, float textureIndex)
    {
        object init = system[0];
        object update = system[1];
        object output = system[2];
        AddSetAttribute(init, blockBaseType, "position", 0, null, source: true);
        AddSetAttribute(init, blockBaseType, "position", 1, Vector3.zero);
        EnsureImpactSpawnPlanePosition(graph, init, "fountain-spray-impact-spawn-position");
        AddSetAttribute(init, blockBaseType, "velocity", 0, Vector3.zero);
        AddSetAttribute(init, blockBaseType, "size", 0, 0.16f);
        AddSetAttribute(init, blockBaseType, "lifetime", 0, kind == "bubble" ? 0.08f : 0.24f);
        object alphaSetter = AddSetAttribute(init, blockBaseType, "alpha", 0, 0.68f);
        if (kind == "spray")
        {
            EnsureFloatParameter(graph, "FountainSplashOpacity", 0.68f);
            LinkParameterToSlot(graph, "FountainSplashOpacity", FindInputSlot(alphaSetter, "Alpha"));
            EnsureOutputAlphaComposition(output, "splash particle");
        }
        AddSetAttribute(init, blockBaseType, "texIndex", 0, textureIndex);
        if (kind == "bubble")
        {
            AddCurveAttribute(update, blockBaseType, "alpha", "Multiply", new AnimationCurve(
                new Keyframe(0f, 1f), new Keyframe(0.62f, 0.9f), new Keyframe(1f, 0f)));
        }
        else if (kind == "ring")
        {
            AddCurveAttribute(update, blockBaseType, "size", "Overwrite", new AnimationCurve(
                new Keyframe(0f, 0.035f), new Keyframe(0.88f, 0.3f), new Keyframe(1f, 0.3f)));
            AddCurveAttribute(update, blockBaseType, "alpha", "Multiply", new AnimationCurve(
                new Keyframe(0f, 1f), new Keyframe(0.78f, 0.85f), new Keyframe(1f, 0f)));
        }
        else
        {
            AddCurveAttribute(update, blockBaseType, "alpha", "Overwrite", new AnimationCurve(
                new Keyframe(0f, 1f), new Keyframe(0.7f, 0.8f), new Keyframe(1f, 0f)));
            if (kind == "spray")
            {
                object opacity = EnsureAttributeMultiplierBlock(update, blockBaseType,
                    "fountain-splash-opacity-multiplier", "alpha", typeof(float), 1f);
                EnsureFloatParameter(graph, "FountainSplashOpacity", 0.68f);
                LinkParameterToSlot(graph, "FountainSplashOpacity", opacity);
            }
        }
        AddFixedHorizontalOrientation(output, blockBaseType);
        FieldInfo sortField = FindField(output.GetType(), "sort");
        if (sortField?.FieldType.IsEnum == true)
            sortField.SetValue(output, Enum.Parse(sortField.FieldType, "Off"));
        ConfigureFlipbookLayout(output, 5f, 5f);
        EnsureContextLink(init, update);
        EnsureContextLink(update, output);
        int capacity = kind == "bubble" ? 12800 : 51200;
        ConfigureParticleCapacity(init, capacity);
    }

    private static void ConfigureImpactFoamSystem(object graph, object[] foam, object foamOutput, Type blockBaseType,
        string sizeMultiplierParameter = null, string positionYParameter = null,
        string impactPositionLabel = "fountain-impact-foam-spawn-position")
    {
        object init = foam[0];
        object update = foam[1];
        if (string.IsNullOrEmpty(positionYParameter))
        {
            const string obsoletePlaneLabel = "fountain-splash-foam-plane-height";
            RemoveContextBlockByLabel(init, obsoletePlaneLabel);
            RemoveGraphParameter(graph, obsoletePlaneLabel + "-source-position");
            RemoveGraphChildrenByPrefix(graph, obsoletePlaneLabel + "-");
            AddSetAttribute(init, blockBaseType, "position", 0, null, source: true);
            AddSetAttribute(init, blockBaseType, "position", 1, Vector3.zero);
        }
        else
            EnsureFoamPositionOnPlane(graph, init, blockBaseType,
                "fountain-splash-foam-plane-height", positionYParameter);
        EnsureImpactSpawnPlanePosition(graph, init, impactPositionLabel);
        AddSetAttribute(init, blockBaseType, "velocity", 0, Vector3.zero);
        AddSetAttribute(init, blockBaseType, "size", 0, 0.5f);
        AddSetAttribute(init, blockBaseType, "scale", 0, Vector3.one);
        AddSetAttribute(init, blockBaseType, "lifetime", 0, 0.7f);
        AddSetAttribute(init, blockBaseType, "color", 0, Vector3.one);
        // The update alpha curve is normalized; the exposed opacity controls its peak.
        AddSetAttribute(init, blockBaseType, "alpha", 0, 0.1f);
        EnsureRandomAttribute(init, blockBaseType,
            init.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance),
            "size", 2, new Vector3(0.38f, 0f, 0f), new Vector3(0.68f, 0f, 0f));
        ConfigureRandomSizeRange(graph, init, "fountain-foam-maximum-size", "size",
            0.38f, 0.68f, "FountainDropletSize");
        if (!string.IsNullOrEmpty(sizeMultiplierParameter))
        {
            object sizeMultiplier = EnsureAttributeMultiplierBlock(init, blockBaseType,
                "fountain-splash-foam-size-multiplier", "size", typeof(float), 1f);
            EnsureFloatParameter(graph, sizeMultiplierParameter, 0.4f);
            LinkParameterToSlot(graph, sizeMultiplierParameter, sizeMultiplier);
        }
        EnsureRandomAttribute(init, blockBaseType,
            init.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance),
            "angleZ", 2, Vector3.zero, new Vector3(360f, 0f, 0f));
        EnsureRandomAttribute(init, blockBaseType,
            init.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance),
            "texIndex", 2, Vector3.zero, new Vector3(19f, 0f, 0f));

        AddCurveAttribute(update, blockBaseType, "alpha", "Overwrite", new AnimationCurve(
            new Keyframe(0f, 1f, -1f, -1f),
            new Keyframe(1f, 0f, -0.1f, -0.1f)));
        object opacity = EnsureAttributeMultiplierBlock(update, blockBaseType,
            "fountain-foam-opacity-multiplier", "alpha", typeof(float), 0.1f);
        LinkParameterToSlot(graph, "FountainFoamOpacity", opacity);
        EnsureFloatParameter(graph, "FountainFoamOpacity", 0.1f);
        AddCurveAttribute(update, blockBaseType, "scale", "Overwrite", new AnimationCurve(
            new Keyframe(0f, 1f, 0.3f, 0.3f),
            new Keyframe(1f, 1.3f, 0.3f, 0.3f)));
        RemoveFlipbookPlayer(update);

        SetContextTexture(foamOutput, AssetDatabase.LoadAssetAtPath<Texture2D>(FoamTexturePath), "mainTexture");
        ConfigureImpactOutput(foamOutput, blockBaseType, horizontalPlane: true, flipbookColumns: 5f, flipbookRows: 4f);
        EnsureContextLink(init, update);
        EnsureContextLink(update, foamOutput);
        ConfigureParticleCapacity(init, 51200);
    }

    private static void EnsureFoamPositionOnPlane(object graph, object context, Type blockBaseType,
        string label, string parameterName)
    {
        const string blockTypeName = "UnityEditor.VFX.Block.SetAttribute";
        Type blockType = blockBaseType.Assembly.GetType(blockTypeName);
        object block = (GetChildren(context) ?? Enumerable.Empty<object>()).Cast<object>().FirstOrDefault(child =>
            child.GetType().FullName == blockTypeName &&
            string.Equals(((UnityEngine.Object)child).name, label, StringComparison.Ordinal));
        if (block == null)
        {
            block = ScriptableObject.CreateInstance(blockType);
            ((UnityEngine.Object)block).name = label;
        }
        FindField(blockType, "attribute").SetValue(block, "position");
        FindField(blockType, "Composition").SetValue(block,
            Enum.Parse(FindField(blockType, "Composition").FieldType, "Overwrite"));
        FindField(blockType, "Source").SetValue(block,
            Enum.Parse(FindField(blockType, "Source").FieldType, "Slot"));
        FindField(blockType, "Random").SetValue(block,
            Enum.Parse(FindField(blockType, "Random").FieldType, "Off"));
        FindField(blockType, "channels").SetValue(block,
            Enum.Parse(FindField(blockType, "channels").FieldType, "XYZ"));
        blockType.GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(block, new object[] { false });
        if (!(GetChildren(context) ?? Enumerable.Empty<object>()).Cast<object>().Contains(block))
            context.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance)
                .Invoke(context, new object[] { block, -1, true });

        object sourcePosition = EnsureAttributeParameter(graph, label + "-source-position", "position", "xyz", "Source");
        object sourceVector4 = EnsureOperator(graph, "UnityEditor.VFX.Operator.AppendVector", label + "-source-vector4");
        MethodInfo setOperandType = sourceVector4.GetType().GetMethod("SetOperandType", new[] { typeof(int), typeof(Type) });
        setOperandType.Invoke(sourceVector4, new object[] { 0, GetSlotValueType(GetOutputSlot(sourcePosition)) });
        setOperandType.Invoke(sourceVector4, new object[] { 1, typeof(float) });
        sourceVector4.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(sourceVector4, new object[] { false });
        SetOperatorInputValue(sourceVector4, 1, 0f);
        LinkOperatorOutput(sourcePosition, sourceVector4, 0);
        object sourceX = EnsureOperator(graph, "UnityEditor.VFX.Operator.Swizzle", label + "-source-x");
        object sourceZ = EnsureOperator(graph, "UnityEditor.VFX.Operator.Swizzle", label + "-source-z");
        FindField(sourceX.GetType(), "mask").SetValue(sourceX, "x");
        FindField(sourceZ.GetType(), "mask").SetValue(sourceZ, "z");
        sourceX.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(sourceX, new object[] { false });
        sourceZ.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(sourceZ, new object[] { false });
        LinkOperatorOutput(sourceVector4, sourceX, 0);
        LinkOperatorOutput(sourceVector4, sourceZ, 0);

        object position = EnsureOperator(graph, "UnityEditor.VFX.Operator.AppendVector", label + "-position");
        ConfigureThreeFloatAppend(position);
        EnsureFloatParameter(graph, parameterName, 0.65f);
        LinkOperatorOutput(sourceX, position, 0);
        LinkParameterToSlot(graph, parameterName, GetInputSlots(position).Cast<object>().ElementAt(1));
        LinkOperatorOutput(sourceZ, position, 2);
        object positionSlot = FindInputSlot(block, "Position");
        if (positionSlot == null || GetSlotValueType(positionSlot).FullName != "UnityEditor.VFX.Position")
            throw new InvalidOperationException("The splash foam position block has no Position input.");
        LinkOperatorOutput(position, block, positionSlot);
        EditorUtility.SetDirty((UnityEngine.Object)block);
    }

    private static void EnsureImpactSpawnPlanePosition(object graph, object context, string label)
    {
        EnsureFloatParameter(graph, "FountainSafetyPlaneLocalY", SafetyPlaneLocalY);

        object sourceX = EnsureAttributeComponent(graph, label + "-source-x", "position", "x", "Source");
        object sourceY = EnsureAttributeComponent(graph, label + "-source-y", "position", "y", "Source");
        object sourceZ = EnsureAttributeComponent(graph, label + "-source-z", "position", "z", "Source");
        object sourceAge = EnsureAttributeParameter(graph, label + "-source-age", "age", "x", "Source");
        object sourceLifetime = EnsureAttributeParameter(graph, label + "-source-lifetime", "lifetime", "x", "Source");

        // Plane-killed particles have not reached their lifetime. Mesh collision
        // marks age as expired, so those child effects keep the SDF contact Y.
        object planeHeightHit = EnsureCompare(graph, label + "-source-below-plane", "LessOrEqual");
        LinkVfxSlots(GetOutputSlot(sourceY), FindInputSlot(planeHeightHit, "left"));
        LinkParameterToSlot(graph, "FountainSafetyPlaneLocalY", FindInputSlot(planeHeightHit, "right"));
        object sourceNotExpired = EnsureCompare(graph, label + "-source-not-expired", "Less");
        LinkVfxSlots(GetOutputSlot(sourceAge), FindInputSlot(sourceNotExpired, "left"));
        LinkVfxSlots(GetOutputSlot(sourceLifetime), FindInputSlot(sourceNotExpired, "right"));
        object planeImpact = EnsureOperator(graph, "UnityEditor.VFX.Operator.LogicalAnd", label + "-is-plane-impact");
        LinkVfxSlots(GetOutputSlot(planeHeightHit), FindInputSlot(planeImpact, "a"));
        LinkVfxSlots(GetOutputSlot(sourceNotExpired), FindInputSlot(planeImpact, "b"));

        object impactY = EnsureOperator(graph, "UnityEditor.VFX.Operator.Branch", label + "-impact-y");
        MethodInfo setOperandType = impactY.GetType().GetMethod("SetOperandType", new[] { typeof(Type) });
        if (setOperandType == null)
            throw new InvalidOperationException("Unity VFX Graph Branch operator cannot create a float impact position.");
        setOperandType.Invoke(impactY, new object[] { typeof(float) });
        impactY.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)
            ?.Invoke(impactY, new object[] { false });
        LinkVfxSlots(GetOutputSlot(planeImpact), FindInputSlot(impactY, "predicate"));
        LinkParameterToSlot(graph, "FountainSafetyPlaneLocalY", FindInputSlot(impactY, "True"));
        LinkVfxSlots(GetOutputSlot(sourceY), FindInputSlot(impactY, "False"));

        object impactPosition = EnsureOperator(graph, "UnityEditor.VFX.Operator.AppendVector", label + "-impact-position");
        ConfigureThreeFloatAppend(impactPosition);
        object[] positionInputs = GetInputSlots(impactPosition).Cast<object>().ToArray();
        LinkVfxSlots(GetOutputSlot(sourceX), positionInputs[0]);
        LinkVfxSlots(GetOutputSlot(impactY), positionInputs[1]);
        LinkVfxSlots(GetOutputSlot(sourceZ), positionInputs[2]);

        object positionSetter = EnsureAttributeSetterBlock(context, label + "-set-impact-position",
            "position", "Overwrite");
        Type setterType = positionSetter.GetType();
        FindField(setterType, "Source").SetValue(positionSetter,
            Enum.Parse(FindField(setterType, "Source").FieldType, "Slot"));
        FindField(setterType, "Random").SetValue(positionSetter,
            Enum.Parse(FindField(setterType, "Random").FieldType, "Off"));
        FindField(setterType, "channels").SetValue(positionSetter,
            Enum.Parse(FindField(setterType, "channels").FieldType, "XYZ"));
        setterType.GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)
            ?.Invoke(positionSetter, new object[] { false });
        LinkOperatorOutput(impactPosition, positionSetter, FindInputSlot(positionSetter, "Position"));
        EditorUtility.SetDirty((UnityEngine.Object)positionSetter);
    }

    private static object EnsureUnlitFoamOutput(object graph, object update, object existingOutput)
    {
        Type outputType = FindVfxEditorType(AppDomain.CurrentDomain.GetAssemblies(),
            "UnityEditor.VFX.VFXPlanarPrimitiveOutput");
        if (outputType == null)
            throw new InvalidOperationException("Unity VFX Graph does not provide a planar primitive output for the fountain foam.");

        object output = existingOutput != null && existingOutput.GetType() == outputType
            ? existingOutput
            : null;
        if (output == null)
        {
            if (existingOutput != null)
            {
                existingOutput.GetType().GetMethod("UnlinkAll", BindingFlags.Public | BindingFlags.Instance)?.Invoke(existingOutput, null);
                RemoveGraphChild(graph, existingOutput);
            }
            output = ScriptableObject.CreateInstance(outputType);
            graph.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance)
                .Invoke(graph, new object[] { output, -1, false });
        }

        SetContextLabel(output, "fountain-impact-foam-output");
        SetEnumField(output, "primitiveType", "Quad");
        SetEnumField(output, "uvMode", "Flipbook");
        SetEnumField(output, "flipbookLayout", "Texture2D");
        SetBooleanField(output, "useSoftParticle", false);
        output.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)
            ?.Invoke(output, new object[] { false });
        EnsureContextLink(update, output);
        EditorUtility.SetDirty((UnityEngine.Object)output);
        return output;
    }

    private static void EnsureDropletRefractionOutput()
    {
        Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
        Type resourceType = FindVfxEditorType(assemblies, "UnityEditor.VFX.VisualEffectResource");
        Type objectExtensions = FindVfxEditorType(assemblies, "UnityEditor.VFX.VisualEffectObjectExtensions");
        Type extensionType = FindVfxEditorType(assemblies, "UnityEditor.VFX.VisualEffectResourceExtensions");
        Type contextType = FindVfxEditorType(assemblies, "UnityEditor.VFX.VFXContext");
        Type distortionOutputType = FindVfxEditorType(assemblies,
            "UnityEditor.VFX.HDRP.VFXDistortionPlanarPrimitiveOutput");
        VisualEffectAsset asset = AssetDatabase.LoadAssetAtPath<VisualEffectAsset>(AssetPath);
        object resource = objectExtensions?.GetMethod("GetResource", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?.Invoke(null, new object[] { asset });
        object graph = extensionType?.GetMethod("GetOrCreateGraph", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?.Invoke(null, new[] { resource });
        object update = graph == null ? null : GetChildren(graph).Cast<object>()
            .FirstOrDefault(child => child.GetType().Name == "VFXBasicUpdate" &&
                !(GetContextLabel(child) ?? string.Empty).StartsWith("fountain-impact-", StringComparison.Ordinal));
        if (resourceType == null || contextType == null || distortionOutputType == null || graph == null || update == null)
            throw new InvalidOperationException("Could not access the main fountain update or HDRP particle distortion output.");

        object output = GetChildren(graph).Cast<object>()
            .FirstOrDefault(child => GetContextLabel(child) == "fountain-droplet-refraction-output");
        if (output != null && output.GetType() != distortionOutputType)
        {
            output.GetType().GetMethod("UnlinkAll", BindingFlags.Public | BindingFlags.Instance)?.Invoke(output, null);
            RemoveGraphChild(graph, output);
            output = null;
        }
        if (output == null)
        {
            output = ScriptableObject.CreateInstance(distortionOutputType);
            graph.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance)
                .Invoke(graph, new object[] { output, -1, false });
        }

        SetContextLabel(output, "fountain-droplet-refraction-output");
        SetEnumField(output, "primitiveType", "Quad");
        SetEnumField(output, "distortionMode", "ScreenSpace");
        SetEnumField(output, "uvMode", "Flipbook");
        SetEnumField(output, "flipbookLayout", "Texture2D");
        // HDRP applies distortion as an integer pixel offset. Dividing this
        // value by clip-space distance makes normal slider values truncate to 0.
        SetBooleanField(output, "scaleByDistance", false);
        SetBooleanField(output, "useSoftParticle", false);
        SetBooleanField(output, "useAlphaClipping", false);
        SetBooleanField(output, "frustumCulling", true);
        output.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)
            ?.Invoke(output, new object[] { false });

        RemoveGraphParameter(graph, "FountainDropletRefractionClipThreshold");
        EnsureVector2Parameter(graph, "FountainDropletRefractionScale", new Vector2(0.8f, 0.8f));

        object mapSlot = FindInputSlot(output, "distortionBlurMap");
        Texture2D fullMap = AssetDatabase.LoadAssetAtPath<Texture2D>(DropletRefractionFullTexturePath);
        if (mapSlot == null || fullMap == null || GetSlotValueType(mapSlot) != typeof(Texture2D))
            throw new InvalidOperationException("The HDRP distortion output has no compatible droplet refraction map input.");
        SetInputValue(mapSlot, fullMap);
        EnsureTextureParameter(graph, "FountainDropletRefractionMap", fullMap);
        LinkParameterToSlot(graph, "FountainDropletRefractionMap", mapSlot);
        LinkParameterToSlot(graph, "FountainDropletRefractionScale", FindInputSlot(output, "distortionScale"));
        SetInputValue(FindInputSlot(output, "blurScale"), 0f);
        ConfigureFlipbookLayout(output, 5f, 5f);
        EnsureContextLink(update, output);
        EditorUtility.SetDirty((UnityEngine.Object)output);
        EditorUtility.SetDirty((UnityEngine.Object)resource);
        EditorUtility.SetDirty((UnityEngine.Object)graph);
    }

    private static void SetEnumField(object target, string fieldName, string value)
    {
        FieldInfo field = FindField(target.GetType(), fieldName);
        if (field == null || !field.FieldType.IsEnum)
            throw new InvalidOperationException("The HDRP foam output has no " + fieldName + " setting.");
        field.SetValue(target, Enum.Parse(field.FieldType, value));
    }

    private static void SetBooleanField(object target, string fieldName, bool value)
    {
        FieldInfo field = FindField(target.GetType(), fieldName);
        if (field == null || field.FieldType != typeof(bool))
            throw new InvalidOperationException("The HDRP foam output has no " + fieldName + " setting.");
        field.SetValue(target, value);
    }

    private static void RemoveFlipbookPlayer(object update)
    {
        const string blockTypeName = "UnityEditor.VFX.Block.FlipbookPlay";
        foreach (object block in (GetChildren(update) ?? Enumerable.Empty<object>()).Cast<object>()
            .Where(child => child.GetType().FullName == blockTypeName).ToArray())
        {
            foreach (object slot in GetInputSlots(block).Cast<object>().Concat(GetOutputSlots(block).Cast<object>()))
                slot.GetType().GetMethod("UnlinkAll", new[] { typeof(bool) })?.Invoke(slot, new object[] { true });
            RemoveGraphChild(update, block);
        }
    }

    private static void ClearOutputBlocks(object output, Type blockBaseType)
    {
        Type orientationType = blockBaseType.Assembly.GetType("UnityEditor.VFX.Block.Orient");
        foreach (object child in (GetChildren(output) ?? Enumerable.Empty<object>()).Cast<object>()
            .Where(item => item.GetType() != orientationType).ToArray())
            RemoveGraphChild(output, child);
    }

    private static void ConfigureImpactOutput(object output, Type blockBaseType, bool horizontalPlane,
        float flipbookColumns = 5f, float flipbookRows = 5f)
    {
        if (horizontalPlane)
        {
            AddHorizontalPlaneOrientation(output, blockBaseType);
            FieldInfo cullField = FindField(output.GetType(), "cullMode");
            if (cullField?.FieldType.IsEnum == true)
                cullField.SetValue(output, Enum.Parse(cullField.FieldType, "Off"));
            FieldInfo zTestField = FindField(output.GetType(), "zTestMode");
            if (zTestField?.FieldType.IsEnum == true)
                zTestField.SetValue(output, Enum.Parse(zTestField.FieldType, "LEqual"));
            FieldInfo sortingPriorityField = FindField(output.GetType(), "sortingPriority");
            if (sortingPriorityField?.FieldType == typeof(int))
                // This shifts the transparent material render queue. Keep foam
                // after the water surface (queue 3000) but just before the jet
                // output (priority 50), so the jet particles blend over it.
                sortingPriorityField.SetValue(output, 49);
        }
        else
            AddFixedHorizontalOrientation(output, blockBaseType);
        FieldInfo sortField = FindField(output.GetType(), "sort");
        if (sortField?.FieldType.IsEnum == true)
            sortField.SetValue(output, Enum.Parse(sortField.FieldType, "Off"));
        ConfigureFlipbookLayout(output, flipbookColumns, flipbookRows);
        EditorUtility.SetDirty((UnityEngine.Object)output);
    }

    private static void SetContextTexture(object context, Texture2D texture, string textureSlotName = "mainTexture")
    {
        if (texture == null)
            throw new InvalidOperationException("A required fountain particle texture is missing.");
        object slot = GetInputSlots(context).Cast<object>().FirstOrDefault(candidate =>
            string.Equals(candidate.GetType().GetProperty("name")?.GetValue(candidate) as string, textureSlotName, StringComparison.Ordinal));
        if (slot == null || GetSlotValueType(slot) != typeof(Texture2D))
            throw new InvalidOperationException("The fountain foam output has no Texture2D " + textureSlotName + " slot.");
        slot.GetType().GetProperty("value").SetValue(slot, texture);
    }

    private static void ConfigureParticleCapacity(object initialize, int capacity)
    {
        object data = initialize.GetType().GetMethod("GetData", BindingFlags.Public | BindingFlags.Instance).Invoke(initialize, null);
        FieldInfo capacityField = FindField(data.GetType(), "capacity");
        if (capacityField == null || capacityField.FieldType != typeof(uint))
            throw new InvalidOperationException("Could not set the fountain impact VFX particle capacity.");
        capacityField.SetValue(data, (uint)capacity);
        EditorUtility.SetDirty((UnityEngine.Object)data);
    }

    private static void ConnectGpuEventBlock(object eventBlock, object eventContext)
    {
        object eventOutput = GetOutputSlots(eventBlock).Cast<object>().FirstOrDefault(slot =>
            string.Equals(slot.GetType().GetProperty("name")?.GetValue(slot) as string, "evt", StringComparison.Ordinal));
        object eventInput = GetInputSlots(eventContext).Cast<object>().FirstOrDefault(slot =>
            string.Equals(slot.GetType().GetProperty("name")?.GetValue(slot) as string, "evt", StringComparison.Ordinal));
        eventOutput?.GetType().GetMethod("UnlinkAll", new[] { typeof(bool) })?.Invoke(eventOutput, new object[] { true });
        MethodInfo link = eventOutput?.GetType().GetMethod("Link", BindingFlags.Public | BindingFlags.Instance);
        if (eventOutput == null || eventInput == null || link == null ||
            !(bool)link.Invoke(eventOutput, new object[] { eventInput, false }))
            throw new InvalidOperationException("Could not connect a particle death event to a fountain surface effect.");
    }

    private static object[] DuplicateContexts(object[] sourceContexts)
    {
        Type serializer = AppDomain.CurrentDomain.GetAssemblies()
            .Select(assembly => assembly.GetType("UnityEditor.VFX.VFXMemorySerializer"))
            .FirstOrDefault(type => type != null);
        MethodInfo duplicateMethod = serializer?.GetMethod("DuplicateObjects", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        if (duplicateMethod == null)
            throw new InvalidOperationException("The installed VFX Graph does not expose its model duplication API.");

        var dependencies = new System.Collections.Generic.HashSet<ScriptableObject>();
        foreach (object context in sourceContexts)
        {
            dependencies.Add((ScriptableObject)context);
            context.GetType().GetMethod("CollectDependencies", BindingFlags.Public | BindingFlags.Instance)
                .Invoke(context, new object[] { dependencies, true });
        }
        return (object[])duplicateMethod.Invoke(null, new object[] { dependencies.ToArray() });
    }

    private static void RemoveAllChildren(object model)
    {
        model.GetType().GetMethod("RemoveAllChildren", BindingFlags.Public | BindingFlags.Instance)
            ?.Invoke(model, new object[] { false });
    }

    private static void SetContextLabel(object context, string label)
    {
        context.GetType().GetProperty("label", BindingFlags.Public | BindingFlags.Instance)?.SetValue(context, label);
    }

    private static bool IsContextModel(object model)
    {
        for (Type type = model?.GetType(); type != null; type = type.BaseType)
        {
            if (type.Name == "VFXContext")
                return true;
        }
        return false;
    }

    private static string GetContextLabel(object context)
    {
        return context.GetType().GetProperty("label", BindingFlags.Public | BindingFlags.Instance)?.GetValue(context) as string;
    }

    private static void EnsureContextLink(object from, object to)
    {
        IEnumerable outputs = from.GetType().GetProperty("outputContexts", BindingFlags.Public | BindingFlags.Instance).GetValue(from) as IEnumerable;
        if (outputs == null || !outputs.Cast<object>().Contains(to))
            from.GetType().GetMethod("LinkTo", BindingFlags.Public | BindingFlags.Instance)
                .Invoke(from, new object[] { to, 0, 0 });
    }

    private static object AddSetAttribute(object context, Type blockBaseType, string attribute, int composition, object value, bool source = false)
    {
        Type blockType = blockBaseType.Assembly.GetType("UnityEditor.VFX.Block.SetAttribute");
        object block = ScriptableObject.CreateInstance(blockType);
        FindField(blockType, "attribute").SetValue(block, attribute);
        FieldInfo compositionField = FindField(blockType, "Composition");
        compositionField.SetValue(block, Enum.ToObject(compositionField.FieldType, composition));
        FieldInfo sourceField = FindField(blockType, "Source");
        sourceField.SetValue(block, Enum.ToObject(sourceField.FieldType, source ? 1 : 0));
        blockType.GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(block, new object[] { false });
        if (!source)
        {
            object valueSlot = GetInputSlots(block).Cast<object>().FirstOrDefault(slot =>
                string.Equals(slot.GetType().GetProperty("name")?.GetValue(slot) as string,
                    char.ToUpperInvariant(attribute[0]) + attribute.Substring(1), StringComparison.Ordinal));
            if (valueSlot == null)
                throw new InvalidOperationException("VFX Set Attribute has no value slot for " + attribute + ".");
            Type slotType = GetSlotValueType(valueSlot);
            object slotValue = value;
            if (slotType != value.GetType())
            {
                slotValue = Activator.CreateInstance(slotType);
                FieldInfo componentField = FindField(slotType, "vector") ?? FindField(slotType, "direction") ?? FindField(slotType, "position");
                if (componentField == null)
                    throw new InvalidOperationException("Unsupported Set Attribute value type for " + attribute + ": " + slotType.FullName);
                componentField.SetValue(slotValue, value);
            }
            valueSlot.GetType().GetProperty("value").SetValue(valueSlot, slotValue);
        }
        context.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance)
            .Invoke(context, new object[] { block, -1, true });
        return block;
    }

    private static void AddCurveAttribute(object context, Type blockBaseType, string attribute, string composition, AnimationCurve curve)
    {
        Type blockType = blockBaseType.Assembly.GetType("UnityEditor.VFX.Block.AttributeFromCurve");
        if (blockType == null)
            throw new InvalidOperationException("Unity VFX Graph has no Attribute From Curve block.");

        object block = ScriptableObject.CreateInstance(blockType);
        FindField(blockType, "attribute").SetValue(block, attribute);
        FindField(blockType, "Composition").SetValue(block,
            Enum.Parse(FindField(blockType, "Composition").FieldType, composition));
        FindField(blockType, "SampleMode").SetValue(block,
            Enum.Parse(FindField(blockType, "SampleMode").FieldType, "OverLife"));
        FindField(blockType, "Mode").SetValue(block,
            Enum.Parse(FindField(blockType, "Mode").FieldType, "Uniform"));
        blockType.GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(block, new object[] { false });
        string slotName = char.ToUpperInvariant(attribute[0]) + attribute.Substring(1);
        object curveSlot = GetInputSlots(block).Cast<object>().FirstOrDefault(slot =>
            string.Equals(slot.GetType().GetProperty("name")?.GetValue(slot) as string, slotName, StringComparison.Ordinal));
        if (curveSlot == null || GetSlotValueType(curveSlot) != typeof(AnimationCurve))
            throw new InvalidOperationException("VFX curve block has no AnimationCurve slot for " + attribute + ".");
        curveSlot.GetType().GetProperty("value").SetValue(curveSlot, curve);
        context.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance)
            .Invoke(context, new object[] { block, -1, true });
        EditorUtility.SetDirty((UnityEngine.Object)block);
    }

    private static void ConfigurePerParticleConeVelocity(object graph, object initialize, string labelPrefix,
        float coneAngleDegrees, float minimumSpeed, float maximumSpeed,
        string speedParameter = null, string coneParameter = null, float minimumSpeedRatio = 1f,
        string minimumConeParameter = null, string speedSpreadParameter = null)
    {
        object velocityBlock = (GetChildren(initialize) ?? Enumerable.Empty<object>()).Cast<object>()
            .FirstOrDefault(child => child.GetType().FullName == "UnityEditor.VFX.Block.SetAttribute" &&
                string.Equals(FindField(child.GetType(), "attribute")?.GetValue(child) as string, "velocity", StringComparison.Ordinal));
        if (velocityBlock == null)
            throw new InvalidOperationException("The splash Initialize context has no velocity attribute block.");

        FieldInfo randomField = FindField(velocityBlock.GetType(), "Random");
        randomField.SetValue(velocityBlock, Enum.Parse(randomField.FieldType, "Off"));
        velocityBlock.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(velocityBlock, new object[] { false });
        object velocitySlot = GetInputSlots(velocityBlock).Cast<object>().FirstOrDefault(slot =>
            string.Equals(slot.GetType().GetProperty("name")?.GetValue(slot) as string, "Velocity", StringComparison.Ordinal));
        if (velocitySlot == null)
            throw new InvalidOperationException("The splash velocity block has no Velocity input.");
        velocitySlot.GetType().GetMethod("UnlinkAll", new[] { typeof(bool) })?.Invoke(velocitySlot, new object[] { true });

        string azimuthLabel = labelPrefix + "-azimuth";
        string elevationLabel = labelPrefix + "-elevation";
        string sinElevationLabel = labelPrefix + "-sin-elevation";
        string cosElevationLabel = labelPrefix + "-cos-elevation";
        string cosAzimuthLabel = labelPrefix + "-cos-azimuth";
        string sinAzimuthLabel = labelPrefix + "-sin-azimuth";
        string directionXLabel = labelPrefix + "-direction-x";
        string directionZLabel = labelPrefix + "-direction-z";
        string randomSpeedLabel = labelPrefix + "-speed";
        string basisXLabel = labelPrefix + "-basis-x";
        string basisYLabel = labelPrefix + "-basis-y";
        string basisZLabel = labelPrefix + "-basis-z";
        string basisSumXYLabel = labelPrefix + "-basis-sum-xy";
        string basisSumXYZLabel = labelPrefix + "-basis-sum-xyz";
        string directionLabel = labelPrefix + "-direction";
        string velocityLabel = labelPrefix + "-velocity";
        RemoveLabeledOperator(graph, directionXLabel);
        RemoveLabeledOperator(graph, directionZLabel);
        RemoveLabeledOperator(graph, labelPrefix + "-normalize");
        RemoveLabeledOperator(graph, directionLabel);
        object azimuth = GetOrCreateLabeledOperator(graph, "UnityEditor.VFX.Operator.Random", azimuthLabel);
        object elevation = GetOrCreateLabeledOperator(graph, "UnityEditor.VFX.Operator.Random", elevationLabel);
        object sinElevation = GetOrCreateLabeledOperator(graph, "UnityEditor.VFX.Operator.Sine", sinElevationLabel);
        object cosElevation = GetOrCreateLabeledOperator(graph, "UnityEditor.VFX.Operator.Cosine", cosElevationLabel);
        object cosAzimuth = GetOrCreateLabeledOperator(graph, "UnityEditor.VFX.Operator.Cosine", cosAzimuthLabel);
        object sinAzimuth = GetOrCreateLabeledOperator(graph, "UnityEditor.VFX.Operator.Sine", sinAzimuthLabel);
        object directionX = GetOrCreateLabeledOperator(graph, "UnityEditor.VFX.Operator.Multiply", directionXLabel);
        object directionZ = GetOrCreateLabeledOperator(graph, "UnityEditor.VFX.Operator.Multiply", directionZLabel);
        object basisX = GetOrCreateLabeledOperator(graph, "UnityEditor.VFX.Operator.Multiply", basisXLabel);
        object basisY = GetOrCreateLabeledOperator(graph, "UnityEditor.VFX.Operator.Multiply", basisYLabel);
        object basisZ = GetOrCreateLabeledOperator(graph, "UnityEditor.VFX.Operator.Multiply", basisZLabel);
        object basisSumXY = GetOrCreateLabeledOperator(graph, "UnityEditor.VFX.Operator.Add", basisSumXYLabel);
        object basisSumXYZ = GetOrCreateLabeledOperator(graph, "UnityEditor.VFX.Operator.Add", basisSumXYZLabel);
        object randomSpeed = GetOrCreateLabeledOperator(graph, "UnityEditor.VFX.Operator.Random", randomSpeedLabel);
        object velocity = GetOrCreateLabeledOperator(graph, "UnityEditor.VFX.Operator.Multiply", velocityLabel);

        ConfigureParticleRandom(azimuth, 0f, 2f * Mathf.PI);
        ConfigureParticleRandom(elevation, 0f, coneAngleDegrees * Mathf.Deg2Rad);
        ConfigureParticleRandom(randomSpeed, minimumSpeed, maximumSpeed);
        if (!string.IsNullOrEmpty(minimumConeParameter))
        {
            EnsureFloatParameter(graph, minimumConeParameter, 0f);
            if (string.IsNullOrEmpty(coneParameter))
                throw new InvalidOperationException("A minimum cone angle requires a cone width parameter.");
            EnsureFloatParameter(graph, coneParameter, coneAngleDegrees * Mathf.Deg2Rad);
            LinkParameterToSlot(graph, minimumConeParameter, FindInputSlot(elevation, "min"));
            object maximumCone = GetOrCreateLabeledOperator(graph,
                "UnityEditor.VFX.Operator.Add", labelPrefix + "-cone-angle-maximum");
            ConfigureScalarOperator(maximumCone);
            LinkParameterToSlot(graph, minimumConeParameter, FindInputSlot(maximumCone, "a"));
            LinkParameterToSlot(graph, coneParameter, FindInputSlot(maximumCone, "b"));
            LinkOperatorOutput(maximumCone, elevation, FindInputSlot(elevation, "max"));
        }
        if (!string.IsNullOrEmpty(speedParameter))
        {
            EnsureFloatParameter(graph, speedParameter, maximumSpeed);
            if (!string.IsNullOrEmpty(speedSpreadParameter))
            {
                EnsureFloatParameter(graph, speedSpreadParameter, 0.42857143f);
                object remainingSpeedRatio = GetOrCreateLabeledOperator(graph,
                    "UnityEditor.VFX.Operator.Subtract", labelPrefix + "-remaining-speed-ratio");
                ConfigureScalarOperator(remainingSpeedRatio);
                SetOperatorInputValue(remainingSpeedRatio, "a", 1f);
                LinkParameterToSlot(graph, speedSpreadParameter,
                    FindInputSlot(remainingSpeedRatio, "b"));

                object minimumSpeedNode = GetOrCreateLabeledOperator(graph,
                    "UnityEditor.VFX.Operator.Multiply", labelPrefix + "-minimum-speed");
                ConfigureScalarOperator(minimumSpeedNode);
                LinkParameterToSlot(graph, speedParameter,
                    FindInputSlot(minimumSpeedNode, "a"));
                LinkOperatorOutput(remainingSpeedRatio, minimumSpeedNode,
                    FindInputSlot(minimumSpeedNode, "b"));
                LinkOperatorOutput(minimumSpeedNode, randomSpeed,
                    FindInputSlot(randomSpeed, "min"));
                EditorUtility.SetDirty((UnityEngine.Object)remainingSpeedRatio);
                EditorUtility.SetDirty((UnityEngine.Object)minimumSpeedNode);
            }
            else if (minimumSpeedRatio < 1f)
            {
                object minimumSpeedNode = GetOrCreateLabeledOperator(graph,
                    "UnityEditor.VFX.Operator.Multiply", labelPrefix + "-minimum-speed");
                ConfigureScalarOperator(minimumSpeedNode);
                LinkParameterToSlot(graph, speedParameter, FindInputSlot(minimumSpeedNode, "a"));
                SetOperatorInputValue(minimumSpeedNode, "b", minimumSpeedRatio);
                LinkOperatorOutput(minimumSpeedNode, randomSpeed, FindInputSlot(randomSpeed, "min"));
                EditorUtility.SetDirty((UnityEngine.Object)minimumSpeedNode);
            }
            else
            {
                LinkParameterToSlot(graph, speedParameter, FindInputSlot(randomSpeed, "min"));
            }
            LinkParameterToSlot(graph, speedParameter, FindInputSlot(randomSpeed, "max"));
        }
        if (!string.IsNullOrEmpty(coneParameter))
        {
            EnsureFloatParameter(graph, coneParameter, coneAngleDegrees);
            if (string.IsNullOrEmpty(minimumConeParameter))
                LinkParameterToSlot(graph, coneParameter, FindInputSlot(elevation, "max"));
        }
        ConfigureScalarOperator(directionX);
        ConfigureScalarOperator(directionZ);
        ConfigureVectorByScalarMultiply(basisX);
        ConfigureVectorByScalarMultiply(basisY);
        ConfigureVectorByScalarMultiply(basisZ);
        ConfigureVectorAdd(basisSumXY);
        ConfigureVectorAdd(basisSumXYZ);
        ConfigureVectorByScalarMultiply(velocity);
        EnsureVectorParameter(graph, "FountainJetBasisX", Vector3.right);
        EnsureVectorParameter(graph, "FountainJetBasisY", Vector3.up);
        EnsureVectorParameter(graph, "FountainJetBasisZ", Vector3.forward);
        LinkParameterToSlot(graph, "FountainJetBasisX", GetInputSlots(basisX).Cast<object>().First());
        LinkParameterToSlot(graph, "FountainJetBasisY", GetInputSlots(basisY).Cast<object>().First());
        LinkParameterToSlot(graph, "FountainJetBasisZ", GetInputSlots(basisZ).Cast<object>().First());

        LinkOperatorOutput(elevation, sinElevation, 0);
        LinkOperatorOutput(elevation, cosElevation, 0);
        LinkOperatorOutput(azimuth, cosAzimuth, 0);
        LinkOperatorOutput(azimuth, sinAzimuth, 0);
        LinkOperatorOutput(sinElevation, directionX, 0);
        LinkOperatorOutput(cosAzimuth, directionX, 1);
        LinkOperatorOutput(sinElevation, directionZ, 0);
        LinkOperatorOutput(sinAzimuth, directionZ, 1);
        LinkOperatorOutput(directionX, basisX, 1);
        LinkOperatorOutput(cosElevation, basisY, 1);
        LinkOperatorOutput(directionZ, basisZ, 1);
        LinkOperatorOutput(basisX, basisSumXY, FindInputSlot(basisSumXY, "a"));
        LinkOperatorOutput(basisY, basisSumXY, FindInputSlot(basisSumXY, "b"));
        LinkOperatorOutput(basisSumXY, basisSumXYZ, FindInputSlot(basisSumXYZ, "a"));
        LinkOperatorOutput(basisZ, basisSumXYZ, FindInputSlot(basisSumXYZ, "b"));
        LinkOperatorOutput(basisSumXYZ, velocity, 0);
        LinkOperatorOutput(randomSpeed, velocity, 1);
        LinkOperatorOutput(velocity, velocityBlock, velocitySlot);

        foreach (object node in new[] { azimuth, elevation, sinElevation, cosElevation, cosAzimuth, sinAzimuth,
            directionX, directionZ, basisX, basisY, basisZ, basisSumXY, basisSumXYZ,
            randomSpeed, velocity, velocityBlock })
            EditorUtility.SetDirty((UnityEngine.Object)node);
    }

    private static void EnsureExactFixedTimeStep(object resource)
    {
        var serializedResource = new SerializedObject((UnityEngine.Object)resource);
        SerializedProperty updateMode = serializedResource.FindProperty("m_Infos.m_UpdateMode");
        if (updateMode == null || !updateMode.propertyType.Equals(SerializedPropertyType.Enum) &&
            !updateMode.propertyType.Equals(SerializedPropertyType.Integer))
            throw new InvalidOperationException("The fountain VFX resource has no update mode setting.");

        const int deltaTimeFlag = 1;
        const int exactFixedTimeStepFlag = 4;
        updateMode.intValue = (updateMode.intValue & ~deltaTimeFlag) | exactFixedTimeStepFlag;
        serializedResource.ApplyModifiedPropertiesWithoutUndo();
        EditorUtility.SetDirty((UnityEngine.Object)resource);
    }

    private static void ConfigureImpactSplashVelocity(object graph, object initialize, string labelPrefix,
        string retentionParameter)
    {
        const string incomingVelocityAttribute = "direction";
        object sourceX = EnsureAttributeComponent(graph, labelPrefix + "-incoming-velocity-x",
            incomingVelocityAttribute, "x", "Source");
        object sourceY = EnsureAttributeComponent(graph, labelPrefix + "-incoming-velocity-y",
            incomingVelocityAttribute, "y", "Source");
        object sourceZ = EnsureAttributeComponent(graph, labelPrefix + "-incoming-velocity-z",
            incomingVelocityAttribute, "z", "Source");

        object negativeY = EnsureOperator(graph, "UnityEditor.VFX.Operator.Multiply", labelPrefix + "-incoming-velocity-negative-y");
        ConfigureScalarOperator(negativeY);
        LinkVfxSlots(GetOutputSlot(sourceY), GetInputSlots(negativeY).Cast<object>().ElementAt(0));
        SetOperatorInputValue(negativeY, 1, -1f);
        object reflectedVelocity = EnsureOperator(graph, "UnityEditor.VFX.Operator.AppendVector",
            labelPrefix + "-reflected-impact-velocity");
        ConfigureThreeFloatAppend(reflectedVelocity);
        object[] reflectedInputs = GetInputSlots(reflectedVelocity).Cast<object>().ToArray();
        LinkVfxSlots(GetOutputSlot(sourceX), reflectedInputs[0]);
        LinkVfxSlots(GetOutputSlot(negativeY), reflectedInputs[1]);
        LinkVfxSlots(GetOutputSlot(sourceZ), reflectedInputs[2]);

        object axis = EnsureOperator(graph, "UnityEditor.VFX.Operator.Normalize", labelPrefix + "-reflected-impact-axis");
        ConfigureSafeNormalize(axis);
        LinkVfxSlots(GetOutputSlot(reflectedVelocity), GetInputSlots(axis).Cast<object>().First());
        object axisY = EnsureVectorSwizzle(graph, labelPrefix + "-reflected-impact-axis-y",
            axis, "y");

        object verticalAxis = EnsureCompare(graph, labelPrefix + "-impact-axis-is-vertical", "Greater");
        LinkVfxSlots(GetOutputSlot(axisY), FindInputSlot(verticalAxis, "left"));
        SetInputValue(FindInputSlot(verticalAxis, "right"), 0.999f);
        object referenceAxis = EnsureVectorBranch(graph, labelPrefix + "-impact-reference-axis",
            GetOutputSlot(verticalAxis), Vector3.right, Vector3.up);
        object rightUnnormalized = EnsureCrossProduct(graph, labelPrefix + "-impact-right-unnormalized",
            GetOutputSlot(referenceAxis), GetOutputSlot(axis));
        object right = EnsureOperator(graph, "UnityEditor.VFX.Operator.Normalize", labelPrefix + "-impact-right");
        ConfigureSafeNormalize(right);
        LinkVfxSlots(GetOutputSlot(rightUnnormalized), GetInputSlots(right).Cast<object>().First());
        object forward = EnsureCrossProduct(graph, labelPrefix + "-impact-forward",
            GetOutputSlot(axis), GetOutputSlot(right));

        LinkVfxSlots(GetOutputSlot(right), GetInputSlots(FindOperatorByLabel(graph, labelPrefix + "-basis-x")).Cast<object>().First());
        LinkVfxSlots(GetOutputSlot(axis), GetInputSlots(FindOperatorByLabel(graph, labelPrefix + "-basis-y")).Cast<object>().First());
        LinkVfxSlots(GetOutputSlot(forward), GetInputSlots(FindOperatorByLabel(graph, labelPrefix + "-basis-z")).Cast<object>().First());

        object impactSpeed = EnsureOperator(graph, "UnityEditor.VFX.Operator.Length", labelPrefix + "-impact-speed");
        LinkVfxSlots(GetOutputSlot(reflectedVelocity), GetInputSlots(impactSpeed).Cast<object>().First());
        EnsureFloatParameter(graph, retentionParameter, 0.2f);
        object maximumSplashSpeed = EnsureOperator(graph, "UnityEditor.VFX.Operator.Multiply",
            labelPrefix + "-maximum-splash-speed");
        ConfigureScalarOperator(maximumSplashSpeed);
        LinkVfxSlots(GetOutputSlot(impactSpeed), GetInputSlots(maximumSplashSpeed).Cast<object>().ElementAt(0));
        LinkParameterToSlot(graph, retentionParameter, GetInputSlots(maximumSplashSpeed).Cast<object>().ElementAt(1));
        object minimumSplashSpeed = EnsureOperator(graph, "UnityEditor.VFX.Operator.Multiply",
            labelPrefix + "-minimum-splash-speed");
        ConfigureScalarOperator(minimumSplashSpeed);
        LinkVfxSlots(GetOutputSlot(maximumSplashSpeed), GetInputSlots(minimumSplashSpeed).Cast<object>().ElementAt(0));
        SetOperatorInputValue(minimumSplashSpeed, 1, 0.5f);

        object randomSpeed = FindOperatorByLabel(graph, labelPrefix + "-speed");
        LinkVfxSlots(GetOutputSlot(minimumSplashSpeed), FindInputSlot(randomSpeed, "min"));
        LinkVfxSlots(GetOutputSlot(maximumSplashSpeed), FindInputSlot(randomSpeed, "max"));
        EditorUtility.SetDirty((UnityEngine.Object)initialize);
    }

    private static object EnsureSwizzle(object graph, string label, object vectorOutput, string component)
    {
        object swizzle = EnsureOperator(graph, "UnityEditor.VFX.Operator.Swizzle", label);
        FindField(swizzle.GetType(), "mask").SetValue(swizzle, component);
        swizzle.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)
            ?.Invoke(swizzle, new object[] { false });
        LinkOperatorOutput(vectorOutput, swizzle, 0);
        return swizzle;
    }

    private static object EnsureVectorSwizzle(object graph, string label, object vectorSource, string component)
    {
        object vector4 = EnsureOperator(graph, "UnityEditor.VFX.Operator.AppendVector", label + "-vector4");
        MethodInfo setOperandType = vector4.GetType().GetMethod("SetOperandType", new[] { typeof(int), typeof(Type) });
        if (setOperandType == null)
            throw new InvalidOperationException("Unity VFX AppendVector cannot promote the impact axis for component selection.");
        setOperandType.Invoke(vector4, new[] { (object)0, GetSlotValueType(GetOutputSlot(vectorSource)) });
        setOperandType.Invoke(vector4, new object[] { 1, typeof(float) });
        vector4.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)
            ?.Invoke(vector4, new object[] { false });
        SetOperatorInputValue(vector4, 1, 0f);
        LinkOperatorOutput(vectorSource, vector4, 0);
        return EnsureSwizzle(graph, label, vector4, component);
    }

    private static object EnsureVectorBranch(object graph, string label, object predicateOutput,
        Vector3 trueValue, Vector3 falseValue)
    {
        object branch = EnsureOperator(graph, "UnityEditor.VFX.Operator.Branch", label);
        MethodInfo setOperandType = branch.GetType().GetMethod("SetOperandType", new[] { typeof(Type) });
        if (setOperandType == null)
            throw new InvalidOperationException("Unity VFX Graph Branch operator cannot create a Vector3 basis.");
        setOperandType.Invoke(branch, new object[] { typeof(Vector3) });
        branch.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)
            ?.Invoke(branch, new object[] { false });
        LinkVfxSlots(predicateOutput, FindInputSlot(branch, "predicate"));
        SetVectorInputValue(FindInputSlot(branch, "True"), trueValue);
        SetVectorInputValue(FindInputSlot(branch, "False"), falseValue);
        return branch;
    }

    private static void SetVectorInputValue(object slot, Vector3 value)
    {
        Type slotType = GetSlotValueType(slot);
        if (slotType == typeof(Vector3))
        {
            slot.GetType().GetProperty("value").SetValue(slot, value);
            return;
        }
        object wrappedValue = Activator.CreateInstance(slotType);
        FieldInfo vectorField = FindField(slotType, "vector");
        if (vectorField == null)
            throw new InvalidOperationException("Cannot assign a Vector3 to VFX slot type " + slotType.FullName + ".");
        vectorField.SetValue(wrappedValue, value);
        slot.GetType().GetProperty("value").SetValue(slot, wrappedValue);
    }

    private static object EnsureCrossProduct(object graph, string label, object left, object right)
    {
        object cross = EnsureOperator(graph, "UnityEditor.VFX.Operator.CrossProduct", label);
        object[] inputs = GetInputSlots(cross).Cast<object>().ToArray();
        if (inputs.Length < 2)
            throw new InvalidOperationException("Unity VFX Cross Product operator must have two vector inputs.");
        LinkVfxSlots(left, inputs[0]);
        LinkVfxSlots(right, inputs[1]);
        return cross;
    }

    private static object FindOperatorByLabel(object graph, string label)
    {
        object node = (GetChildren(graph) ?? Enumerable.Empty<object>()).Cast<object>().FirstOrDefault(child =>
            string.Equals(((UnityEngine.Object)child).name, label, StringComparison.Ordinal));
        if (node == null)
            throw new InvalidOperationException("Fountain impact velocity graph is missing operator '" + label + "'.");
        return node;
    }

    private static void RemoveLabeledOperator(object graph, string label)
    {
        object node = (GetChildren(graph) ?? Enumerable.Empty<object>()).Cast<object>().FirstOrDefault(child =>
            GetContextLabel(child) == label || string.Equals(((UnityEngine.Object)child).name, label, StringComparison.Ordinal));
        if (node == null)
            return;
        foreach (object slot in GetInputSlots(node).Cast<object>().Concat(GetOutputSlots(node).Cast<object>()))
            slot.GetType().GetMethod("UnlinkAll", new[] { typeof(bool) })?.Invoke(slot, new object[] { true });
        RemoveGraphChild(graph, node);
    }

    private static object GetOrCreateLabeledOperator(object graph, string typeName, string label)
    {
        object[] nodes = (GetChildren(graph) ?? Enumerable.Empty<object>()).Cast<object>().ToArray();
        object node = nodes.FirstOrDefault(child => GetContextLabel(child) == label ||
            string.Equals(((UnityEngine.Object)child).name, label, StringComparison.Ordinal));
        node ??= nodes.FirstOrDefault(child => child.GetType().FullName == typeName &&
            string.IsNullOrEmpty(((UnityEngine.Object)child).name));
        if (node == null)
        {
            Type nodeType = FindVfxEditorType(AppDomain.CurrentDomain.GetAssemblies(), typeName);
            if (nodeType == null)
                throw new InvalidOperationException("Could not find VFX operator " + typeName + ".");
            node = ScriptableObject.CreateInstance(nodeType);
            graph.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance)
                .Invoke(graph, new object[] { node, -1, false });
        }
        ((UnityEngine.Object)node).name = label;
        SetContextLabel(node, label);

        foreach (object slot in GetInputSlots(node))
            slot.GetType().GetMethod("UnlinkAll", new[] { typeof(bool) })?.Invoke(slot, new object[] { true });
        node.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(node, new object[] { false });
        return node;
    }

    private static void ConfigureParticleRandom(object node, float min, float max)
    {
        FieldInfo seedMode = FindField(node.GetType(), "seed");
        seedMode.SetValue(node, Enum.Parse(seedMode.FieldType, "PerParticle"));
        // A non-constant random operator derives its stream from the operator's
        // own RandId and particle ID. This avoids coupling azimuth, cone angle,
        // and speed through the same fixed per-particle seed input.
        FindField(node.GetType(), "constant")?.SetValue(node, false);
        node.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(node, new object[] { false });
        SetOperatorInputValue(node, "min", min);
        SetOperatorInputValue(node, "max", max);
    }

    private static void ConfigureThreeFloatAppend(object node)
    {
        MethodInfo addOperand = node.GetType().GetMethod("AddOperand", new[] { typeof(Type) });
        PropertyInfo operandCount = node.GetType().GetProperty("operandCount", BindingFlags.Public | BindingFlags.Instance);
        while (Convert.ToInt32(operandCount.GetValue(node)) < 3)
            addOperand.Invoke(node, new object[] { typeof(float) });
        node.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(node, new object[] { false });
    }

    private static void ConfigureSafeNormalize(object node)
    {
        FindField(node.GetType(), "safeNormalize")?.SetValue(node, true);
        node.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(node, new object[] { false });
    }

    private static void ConfigureVectorByScalarMultiply(object node)
    {
        MethodInfo setOperandType = node.GetType().GetMethod("SetOperandType", new[] { typeof(int), typeof(Type) });
        setOperandType.Invoke(node, new object[] { 0, typeof(Vector3) });
        setOperandType.Invoke(node, new object[] { 1, typeof(float) });
        node.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(node, new object[] { false });
    }

    private static void ConfigureVectorAdd(object node)
    {
        MethodInfo setOperandType = node.GetType().GetMethod("SetOperandType", new[] { typeof(int), typeof(Type) });
        setOperandType.Invoke(node, new object[] { 0, typeof(Vector3) });
        setOperandType.Invoke(node, new object[] { 1, typeof(Vector3) });
        node.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(node, new object[] { false });
    }

    private static void ConfigureScalarOperator(object node)
    {
        MethodInfo setOperandType = node.GetType().GetMethod("SetOperandType", new[] { typeof(int), typeof(Type) });
        setOperandType.Invoke(node, new object[] { 0, typeof(float) });
        setOperandType.Invoke(node, new object[] { 1, typeof(float) });
        node.GetType().GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(node, new object[] { false });
    }

    private static void SetOperatorInputValue(object node, string name, object value)
    {
        object slot = GetInputSlots(node).Cast<object>().FirstOrDefault(candidate =>
            string.Equals(candidate.GetType().GetProperty("name")?.GetValue(candidate) as string, name, StringComparison.OrdinalIgnoreCase));
        if (slot == null)
            throw new InvalidOperationException("VFX operator has no input named " + name + ".");
        slot.GetType().GetProperty("value").SetValue(slot, value);
    }

    private static void SetOperatorInputValue(object node, int index, object value)
    {
        object[] slots = GetInputSlots(node).Cast<object>().ToArray();
        if (index >= slots.Length)
            throw new InvalidOperationException("VFX vector operator has no input at index " + index + ".");
        slots[index].GetType().GetProperty("value").SetValue(slots[index], value);
    }

    private static void LinkOperatorOutput(object source, object destination, int inputIndex)
    {
        object[] inputs = GetInputSlots(destination).Cast<object>().ToArray();
        if (inputIndex >= inputs.Length)
            throw new InvalidOperationException("VFX operator has no input at index " + inputIndex + ".");
        LinkOperatorOutput(source, destination, inputs[inputIndex]);
    }

    private static void LinkOperatorOutput(object source, object destination, object inputSlot)
    {
        object outputSlot = GetOutputSlots(source).Cast<object>().FirstOrDefault();
        MethodInfo link = inputSlot.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(method => method.Name == "Link" && method.GetParameters().Length == 2 && method.GetParameters()[1].ParameterType == typeof(bool));
        inputSlot.GetType().GetMethod("UnlinkAll", new[] { typeof(bool) })?.Invoke(inputSlot, new object[] { true });
        if (outputSlot == null || link == null || !(bool)link.Invoke(inputSlot, new[] { outputSlot, (object)true }))
            throw new InvalidOperationException("Could not link the per-particle splash velocity graph.");
    }

    private static void AddFixedHorizontalOrientation(object output, Type blockBaseType)
    {
        Type orientType = blockBaseType.Assembly.GetType("UnityEditor.VFX.Block.Orient");
        object orient = (GetChildren(output) ?? Enumerable.Empty<object>()).Cast<object>()
            .FirstOrDefault(child => child.GetType() == orientType);
        if (orient == null)
        {
            orient = ScriptableObject.CreateInstance(orientType);
            orientType.GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(orient, new object[] { false });
            output.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance)
                .Invoke(output, new object[] { orient, -1, true });
        }

        FieldInfo modeField = FindField(orientType, "mode");
        modeField.SetValue(orient, Enum.Parse(modeField.FieldType, "FixedAxis"));
        orientType.GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(orient, new object[] { false });
        object upSlot = GetInputSlots(orient).Cast<object>().FirstOrDefault(slot =>
            string.Equals(slot.GetType().GetProperty("name")?.GetValue(slot) as string, "Up", StringComparison.Ordinal));
        if (upSlot != null)
        {
            Type slotType = GetSlotValueType(upSlot);
            object value = slotType == typeof(Vector3) ? (object)Vector3.up : Activator.CreateInstance(slotType);
            FieldInfo direction = FindField(slotType, "direction");
            if (direction != null)
                direction.SetValue(value, Vector3.up);
            upSlot.GetType().GetProperty("value").SetValue(upSlot, value);
        }
        EditorUtility.SetDirty((UnityEngine.Object)orient);
    }

    private static void AddHorizontalPlaneOrientation(object output, Type blockBaseType)
    {
        Type orientType = blockBaseType.Assembly.GetType("UnityEditor.VFX.Block.Orient");
        object orient = (GetChildren(output) ?? Enumerable.Empty<object>()).Cast<object>()
            .FirstOrDefault(child => child.GetType() == orientType);
        if (orient == null)
        {
            orient = ScriptableObject.CreateInstance(orientType);
            orientType.GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(orient, new object[] { false });
            output.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance)
                .Invoke(output, new object[] { orient, -1, true });
        }

        FieldInfo modeField = FindField(orientType, "mode");
        modeField.SetValue(orient, Enum.Parse(modeField.FieldType, "Advanced"));
        FieldInfo axesField = FindField(orientType, "axes");
        axesField.SetValue(orient, Enum.Parse(axesField.FieldType, "XY"));
        orientType.GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(orient, new object[] { false });
        SetOrientationVector(orient, "AxisX", Vector3.right);
        // right x back points upward in Unity coordinates, so the ripple quad's
        // front face points toward the camera above the water surface.
        SetOrientationVector(orient, "AxisY", Vector3.back);
        EditorUtility.SetDirty((UnityEngine.Object)orient);
    }

    private static void SetOrientationVector(object orient, string name, Vector3 direction)
    {
        object slot = GetInputSlots(orient).Cast<object>().FirstOrDefault(candidate =>
            string.Equals(candidate.GetType().GetProperty("name")?.GetValue(candidate) as string, name, StringComparison.Ordinal));
        if (slot == null)
            throw new InvalidOperationException("Horizontal ring orientation has no " + name + " slot.");
        Type slotType = GetSlotValueType(slot);
        object value = slotType == typeof(Vector3) ? (object)direction : Activator.CreateInstance(slotType);
        FieldInfo directionField = FindField(slotType, "direction");
        if (directionField != null)
            directionField.SetValue(value, direction);
        slot.GetType().GetProperty("value").SetValue(slot, value);
    }

    private static void ConfigureFlipbookLayout(object context, float columns, float rows)
    {
        FieldInfo uvMode = FindField(context.GetType(), "uvMode");
        if (uvMode == null || !uvMode.FieldType.IsEnum || Convert.ToInt32(uvMode.GetValue(context)) != 1)
            return;
        context.GetType().GetMethod("ResyncSlots", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?.Invoke(context, new object[] { false });
        foreach (object slot in GetInputSlots(context))
        {
            if (string.Equals(slot.GetType().GetProperty("name")?.GetValue(slot) as string, "flipBookSize", StringComparison.Ordinal))
                slot.GetType().GetProperty("value").SetValue(slot, new Vector2(columns, rows));
        }
    }

    private static IEnumerable GetChildren(object model)
    {
        PropertyInfo property = model.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(candidate => candidate.Name == "children" && candidate.GetIndexParameters().Length == 0)
            .OrderByDescending(candidate => GetTypeDepth(candidate.DeclaringType))
            .FirstOrDefault();
        return property?.GetValue(model) as IEnumerable;
    }

    private static int GetTypeDepth(Type type)
    {
        int depth = 0;
        while (type != null)
        {
            depth++;
            type = type.BaseType;
        }
        return depth;
    }

    private static Type GetSlotValueType(object slot)
    {
        object property = slot.GetType().GetProperty("property").GetValue(slot);
        return (Type)property.GetType().GetProperty("type").GetValue(property);
    }

    private static void TuneParticleAppearance()
    {
        // Graph values are serialized into the VFX asset by the editor. The size
        // and color slot edits are kept in YAML so they do not depend on editor UI state.
        string graphText = File.ReadAllText(AssetPath);
        if (graphText.Contains("\"value\":0.036,"))
            graphText = ReplaceSerializedValue(graphText, "\"value\":0.036,", "\"value\":0.144,");
        graphText = graphText.Replace("\"value\":0.15,", "\"value\":0.6,");
        const string oldWaterGradient = "\"colorKeys\":[{\"color\":{\"r\":0.98,\"g\":0.995,\"b\":1.0,\"a\":1.0},\"time\":0.0},{\"color\":{\"r\":1.0,\"g\":1.0,\"b\":1.0,\"a\":1.0},\"time\":1.0}],\"alphaKeys\":[{\"alpha\":0.0,\"time\":0.0},{\"alpha\":0.98,\"time\":0.10000763088464737},{\"alpha\":0.94,\"time\":0.800000011920929},{\"alpha\":0.0,\"time\":1.0}]";
        const string templateWaterGradient = "\"colorKeys\":[{\"color\":{\"r\":1.0,\"g\":1.0,\"b\":1.0,\"a\":1.0},\"time\":0.0},{\"color\":{\"r\":1.0,\"g\":1.0,\"b\":1.0,\"a\":1.0},\"time\":1.0}],\"alphaKeys\":[{\"alpha\":0.0,\"time\":0.0},{\"alpha\":1.0,\"time\":0.10000763088464737},{\"alpha\":1.0,\"time\":0.800000011920929},{\"alpha\":0.0,\"time\":1.0}]";
        const string previousWaterGradient = "\"colorKeys\":[{\"color\":{\"r\":0.76,\"g\":0.86,\"b\":0.92,\"a\":1.0},\"time\":0.0},{\"color\":{\"r\":0.88,\"g\":0.94,\"b\":0.98,\"a\":1.0},\"time\":1.0}],\"alphaKeys\":[{\"alpha\":0.0,\"time\":0.0},{\"alpha\":0.7,\"time\":0.10000763088464737},{\"alpha\":0.58,\"time\":0.800000011920929},{\"alpha\":0.0,\"time\":1.0}]";
        const string currentShadedWaterGradient = "\"colorKeys\":[{\"color\":{\"r\":0.84,\"g\":0.92,\"b\":0.96,\"a\":1.0},\"time\":0.0},{\"color\":{\"r\":0.9,\"g\":0.95,\"b\":0.98,\"a\":1.0},\"time\":1.0}],\"alphaKeys\":[{\"alpha\":0.0,\"time\":0.0},{\"alpha\":0.7,\"time\":0.10000763088464737},{\"alpha\":0.58,\"time\":0.800000011920929},{\"alpha\":0.0,\"time\":1.0}]";
        const string shadedWaterGradient = "\"colorKeys\":[{\"color\":{\"r\":0.84,\"g\":0.92,\"b\":0.96,\"a\":1.0},\"time\":0.0},{\"color\":{\"r\":0.9,\"g\":0.95,\"b\":0.98,\"a\":1.0},\"time\":1.0}],\"alphaKeys\":[{\"alpha\":0.0,\"time\":0.0},{\"alpha\":1.0,\"time\":0.10000763088464737},{\"alpha\":0.8285714387893677,\"time\":0.800000011920929},{\"alpha\":0.0,\"time\":1.0}]";
        if (graphText.Contains(previousWaterGradient))
            graphText = graphText.Replace(previousWaterGradient, shadedWaterGradient);
        else if (graphText.Contains(templateWaterGradient))
            graphText = graphText.Replace(templateWaterGradient, shadedWaterGradient);
        else if (graphText.Contains(currentShadedWaterGradient))
            graphText = graphText.Replace(currentShadedWaterGradient, shadedWaterGradient);
        else
            graphText = ReplaceSerializedValue(graphText, oldWaterGradient, shadedWaterGradient);
        graphText = Regex.Replace(graphText,
            @"m_SerializableObject: (?:90|180|360|720|1440)(?!\d)",
            "m_SerializableObject: 2880");
        graphText = graphText.Replace("m_SerializableObject: 1.8", "m_SerializableObject: 2.1")
            .Replace("m_SerializableObject: 2.2", "m_SerializableObject: 3.6")
            .Replace("\"x\":-0.65,\"y\":4.0,\"z\":-0.65", "\"x\":-0.6,\"y\":9.8,\"z\":-0.6")
            .Replace("\"x\":0.65,\"y\":7.0,\"z\":0.65", "\"x\":0.6,\"y\":17.15,\"z\":0.6");
        graphText = graphText.Replace("\"r\":0.92,\"g\":0.98,\"b\":1.0,\"a\":0.72", "\"r\":1.0,\"g\":1.0,\"b\":1.0,\"a\":1.0");
        graphText = graphText.Replace("\"value\":0.144,", "\"value\":0.48,")
            .Replace("\"value\":0.6,", "\"value\":0.8,")
            .Replace("\"value\":0.12,", "\"value\":0.48,")
            .Replace("\"value\":0.22,", "\"value\":0.8,")
            .Replace("\"value\":0.48,", "\"value\":0.96,")
            .Replace("\"value\":0.8,", "\"value\":1.6,")
            .Replace("  attribute: size\r\n  Composition: 0\r\n", "  attribute: size\r\n  Composition: 2\r\n")
            .Replace("  zTestMode: 0\r\n", "  zTestMode: 3\r\n")
            .Replace("  zTestMode: 7\r\n", "  zTestMode: 3\r\n")
            .Replace("  sortingPriority: 0\r\n", "  sortingPriority: 50\r\n");
        graphText = Regex.Replace(graphText,
            @"(?m)^(\s*capacity:\s*)(128|512|1024|2048)(\s*)$",
            match => match.Groups[1].Value + (int.Parse(match.Groups[2].Value) * 100) + match.Groups[3].Value);
        File.WriteAllText(AssetPath, graphText);

        AssetDatabase.ImportAsset(AssetPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
        AssetDatabase.SaveAssets();
    }

    private static string ReplaceSerializedValue(string source, string oldValue, string newValue)
    {
        if (source.Contains(newValue))
            return source;
        if (!source.Contains(oldValue))
            throw new InvalidOperationException("Could not find VFX graph value to update: " + oldValue);
        return source.Replace(oldValue, newValue);
    }

    private static void EnsureHdrpPipeline()
    {
        HDRenderPipelineAsset pipeline = AssetDatabase.LoadAssetAtPath<HDRenderPipelineAsset>(PipelineAssetPath);
        if (pipeline == null)
        {
            Directory.CreateDirectory("Assets/Settings");
            pipeline = ScriptableObject.CreateInstance<HDRenderPipelineAsset>();
            pipeline.name = "FountainAuthoringHDRP";
            AssetDatabase.CreateAsset(pipeline, PipelineAssetPath);
        }

        GraphicsSettings.defaultRenderPipeline = pipeline;
        QualitySettings.renderPipeline = pipeline;
        AssetDatabase.SaveAssets();
    }

    private static void BuildBundle()
    {
        VisualEffectAsset graph = AssetDatabase.LoadAssetAtPath<VisualEffectAsset>(AssetPath);
        if (graph == null)
            throw new InvalidOperationException("Unity imported the graph file but produced no VisualEffectAsset.");

        ExportCompiledShaderSources(graph);

        var properties = new System.Collections.Generic.List<VFXExposedProperty>();
        graph.GetExposedProperties(properties);

        string buildOutputPath = Path.GetFullPath("BuildOutput");
        Directory.CreateDirectory(buildOutputPath);

        AssetBundleBuild build = new AssetBundleBuild
        {
            assetBundleName = BundleName,
            assetNames = new[] { AssetPath, DropletTexturePath, DropletRefractionTexturePath,
                DropletRefractionFullTexturePath, FoamTexturePath },
        };
        AssetBundleManifest manifest = BuildPipeline.BuildAssetBundles(
            buildOutputPath,
            new[] { build },
            BuildAssetBundleOptions.ChunkBasedCompression,
            BuildTarget.StandaloneWindows64);

        string[] bundleNames = manifest == null ? Array.Empty<string>() : manifest.GetAllAssetBundles();
        string bundlePath = Path.Combine(buildOutputPath, BundleName);
        if (Array.IndexOf(bundleNames, BundleName) < 0 || !File.Exists(bundlePath))
            throw new InvalidOperationException("Unity did not produce the fountain VFX AssetBundle.");

        AssetBundle bundle = AssetBundle.LoadFromFile(bundlePath);
        if (bundle == null)
            throw new InvalidOperationException("The produced fountain VFX AssetBundle could not be opened.");

        try
        {
            string[] assetNames = bundle.GetAllAssetNames();
            VisualEffectAsset bundledGraph = bundle.LoadAsset<VisualEffectAsset>(AssetPath.ToLowerInvariant());
            if (bundledGraph == null)
                throw new InvalidOperationException("The bundle does not contain its VisualEffectAsset.");
            Texture2D bundledTexture = bundle.LoadAsset<Texture2D>(DropletTexturePath.ToLowerInvariant());
            if (bundledTexture == null)
                throw new InvalidOperationException("The bundle does not contain its custom water-droplet texture.");
            Texture2D bundledRefractionMap = bundle.LoadAsset<Texture2D>(DropletRefractionTexturePath.ToLowerInvariant());
            if (bundledRefractionMap == null)
                throw new InvalidOperationException("The bundle does not contain its droplet refraction map.");
            Texture2D bundledFullRefractionMap = bundle.LoadAsset<Texture2D>(DropletRefractionFullTexturePath.ToLowerInvariant());
            if (bundledFullRefractionMap == null)
                throw new InvalidOperationException("The bundle does not contain its full-sprite droplet refraction map.");
            Texture2D bundledFoamTexture = bundle.LoadAsset<Texture2D>(FoamTexturePath.ToLowerInvariant());
            if (bundledFoamTexture == null)
                throw new InvalidOperationException("The bundle does not contain its foam atlas.");
        }
        finally
        {
            bundle.Unload(false);
        }

        string modAssetsPath = Path.GetFullPath("../ReplacementSolutions/Assets");
        Directory.CreateDirectory(modAssetsPath);
        string modBundlePath = Path.Combine(modAssetsPath, BundleName);
        File.Copy(bundlePath, modBundlePath, true);
    }

    private static void ExportCompiledShaderSources(VisualEffectAsset graph)
    {
        Assembly editorAssembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(assembly =>
            assembly.GetType("UnityEditor.VFX.VisualEffectResourceExtensions") != null);
        Type extensions = editorAssembly?.GetType("UnityEditor.VFX.VisualEffectObjectExtensions");
        object resource = extensions?.GetMethod("GetResource", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?.Invoke(null, new object[] { graph });
        if (resource == null)
            throw new InvalidOperationException("Could not access the compiled VFX resource to export generated shader sources.");

        Type resourceType = resource.GetType();
        MethodInfo getCount = resourceType.GetMethod("GetShaderSourceCount", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        MethodInfo getName = resourceType.GetMethod("GetShaderSourceName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        MethodInfo getSource = resourceType.GetMethod("GetShaderSource", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (getCount == null || getName == null || getSource == null)
            throw new InvalidOperationException("The VFX resource does not expose generated shader source methods.");

        int count = (int)getCount.Invoke(resource, null);
        string outputDirectory = Path.GetFullPath(Path.Combine("..", "Logs", "FountainVfxCompiledShaders"));
        Directory.CreateDirectory(outputDirectory);
        foreach (string oldFile in Directory.GetFiles(outputDirectory, "*.txt"))
            File.Delete(oldFile);
        int exported = 0;
        bool validatedJetUpdate = false;
        for (int i = 0; i < count; i++)
        {
            string shaderName = getName.Invoke(resource, new object[] { i }) as string;
            string shaderSource = getSource.Invoke(resource, new object[] { i }) as string;
            if (string.IsNullOrEmpty(shaderName) || string.IsNullOrEmpty(shaderSource))
                continue;
            string fileName = Regex.Replace(shaderName, "[^A-Za-z0-9_.-]+", "_") + "_" + i + ".txt";
            File.WriteAllText(Path.Combine(outputDirectory, fileName), shaderSource);
            exported++;

            if (shaderName.Contains("System] Update Particle", StringComparison.Ordinal))
            {
                string positionRead = "attributes.position[1]";
                string velocityRead = "attributes.velocity[1]";
                if (!shaderSource.Contains(positionRead, StringComparison.Ordinal) ||
                    !shaderSource.Contains(velocityRead, StringComparison.Ordinal) ||
                    shaderSource.Contains("attributes.position[0] <= graphValues.uniform_", StringComparison.Ordinal))
                    throw new InvalidOperationException("Compiled fountain jet update shader does not read Y for the safety-plane position and velocity checks.");
                validatedJetUpdate = true;
                Debug.Log("Fountain VFX compiled graph validation passed: jet plane reads position.y and velocity.y in the generated update shader.");
            }
        }

        if (!validatedJetUpdate)
            throw new InvalidOperationException("Could not find the compiled fountain jet update shader to validate the safety-plane component reads.");
        Debug.LogFormat("Fountain VFX compiled shader source export: shaders={0}, directory={1}.", exported, outputDirectory);
    }
}
