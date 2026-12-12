using System;
using System.Collections;
using System.Linq;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using UnityEngine.VFX;

public static class FountainVfxBundleBuilder
{
    private const string AssetPath = "Assets/Effects/FountainWaterJet.vfx";
    private const string DropletTexturePath = "Assets/Effects/WaterDroplet.png";
    private const string PipelineAssetPath = "Assets/Settings/FountainAuthoringHDRP.asset";
    private const string BundleName = "fountainwaterjet";
    private const string DefaultParticleTextureGuid = "276d9e395ae18fe40a9b4988549f2349";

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
        AssetDatabase.SaveAssets();
    }

    private static void EnsureDropletTexture()
    {
        Directory.CreateDirectory("Assets/Effects");
        const int tileSize = 256;
        const int columns = 5;
        const int rows = 4;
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
                int row = y / tileSize;
                int spriteIndex = row * columns + column;
                float u = ((x % tileSize) + 0.5f) * 2f / tileSize - 1f;
                float v = ((y % tileSize) + 0.5f) * 2f / tileSize - 1f;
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
        var trunk = new Vector2[6];
        trunk[0] = new Vector2((float)(random.NextDouble() * 0.16 - 0.08), -0.88f);
        for (int i = 1; i < trunk.Length; i++)
        {
            float y = Mathf.Lerp(-0.88f, 0.84f, i / (float)(trunk.Length - 1));
            float x = Mathf.Clamp(trunk[i - 1].x + (float)(random.NextDouble() * 0.34 - 0.17), -0.42f, 0.42f);
            trunk[i] = new Vector2(x, y);
            segments.Add(new SplashSegment(trunk[i - 1], trunk[i], Mathf.Lerp(0.075f, 0.15f, (float)random.NextDouble())));
        }

        for (int branch = 0; branch < 7; branch++)
        {
            int rootIndex = random.Next(1, trunk.Length - 1);
            Vector2 root = trunk[rootIndex];
            float side = random.Next(0, 2) == 0 ? -1f : 1f;
            float reach = Mathf.Lerp(0.28f, 0.72f, (float)random.NextDouble());
            float endY = Mathf.Clamp(root.y + (float)(random.NextDouble() * 0.46 - 0.23), -0.78f, 0.82f);
            var joint = new Vector2(Mathf.Clamp(root.x + side * reach * 0.48f, -0.82f, 0.82f), Mathf.Lerp(root.y, endY, 0.55f));
            var tip = new Vector2(Mathf.Clamp(root.x + side * reach, -0.9f, 0.9f), endY);
            float radius = Mathf.Lerp(0.045f, 0.105f, (float)random.NextDouble());
            segments.Add(new SplashSegment(root, joint, radius));
            segments.Add(new SplashSegment(joint, tip, radius * Mathf.Lerp(0.72f, 1.25f, (float)random.NextDouble())));
        }
        return segments.ToArray();
    }

    private static float SplashDistance(float x, float y, SplashSegment[] segments, out Vector2 surfaceNormal)
    {
        float distance = float.MaxValue;
        surfaceNormal = Vector2.up;
        Vector2 normalSum = Vector2.zero;
        float normalWeightSum = 0f;
        foreach (SplashSegment segment in segments)
        {
            float candidateDistance = DistanceToSegment(x, y, segment, out Vector2 candidateNormal);
            if (candidateDistance < distance)
            {
                if (distance < float.MaxValue)
                {
                    float rescale = Mathf.Exp((candidateDistance - distance) * 6f);
                    normalSum *= rescale;
                    normalWeightSum *= rescale;
                }
                distance = candidateDistance;
                normalSum += candidateNormal;
                normalWeightSum += 1f;
            }
            else
            {
                float weight = Mathf.Exp((distance - candidateDistance) * 6f);
                normalSum += candidateNormal * weight;
                normalWeightSum += weight;
            }
        }
        if (normalWeightSum > 1e-5f && normalSum.sqrMagnitude > 1e-5f)
            surfaceNormal = normalSum.normalized;
        return distance;
    }

    private static float DistanceToSegment(float x, float y, SplashSegment segment, out Vector2 surfaceNormal)
    {
        float dx = segment.end.x - segment.start.x;
        float dy = segment.end.y - segment.start.y;
        float lengthSquared = dx * dx + dy * dy;
        float t = Mathf.Clamp01(((x - segment.start.x) * dx + (y - segment.start.y) * dy) / lengthSquared);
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

        MethodInfo addChild = updateContext.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance);
        EnsureBlock("UnityEditor.VFX.Block.Gravity", updateContext, blockBaseType, addChild, gravity: true);
        EnsureBlock("UnityEditor.VFX.Block.KillAABox", updateContext, blockBaseType, addChild, gravity: false);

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

        object initialize = GetChildren(graph)?.Cast<object>().FirstOrDefault(child => child.GetType().Name == "VFXBasicInitialize");
        if (initialize == null)
            throw new InvalidOperationException("The fountain graph has no particle Initialize context.");

        MethodInfo addChild = initialize.GetType().GetMethod("AddChild", BindingFlags.Public | BindingFlags.Instance);
        EnsureRandomAttribute(initialize, blockBaseType, addChild, "size", 2,
            new Vector3(0.85f, 0f, 0f), new Vector3(1.35f, 0f, 0f));
        EnsureRandomAttribute(initialize, blockBaseType, addChild, "scale", 2,
            new Vector3(0.8f, 0.72f, 1f), new Vector3(1.35f, 1.5f, 1f));
        EnsureRandomAttribute(initialize, blockBaseType, addChild, "angle", 1,
            new Vector3(-3.14159f, 0f, 0f), new Vector3(3.14159f, 0f, 0f));
        EnsureRandomAttribute(initialize, blockBaseType, addChild, "texIndex", 2,
            Vector3.zero, new Vector3(19f, 0f, 0f));
        EnsureRandomAttribute(initialize, blockBaseType, addChild, "angularVelocityZ", 2,
            new Vector3(-7.5f, 0f, 0f), new Vector3(7.5f, 0f, 0f));

        foreach (object context in GetChildren(graph).Cast<object>())
        {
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
                        slot.GetType().GetProperty("value").SetValue(slot, new Vector2(5f, 4f));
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

    private static void EnsureRandomAttribute(object context, Type blockBaseType, MethodInfo addChild, string attribute, int randomMode, Vector3 min, Vector3 max)
    {
        IEnumerable children = GetChildren(context);
        object block = children?.Cast<object>().FirstOrDefault(child =>
        {
            if (child.GetType().FullName != "UnityEditor.VFX.Block.SetAttribute")
                return false;
            string existingAttribute = FindField(child.GetType(), "attribute")?.GetValue(child) as string;
            return string.Equals(existingAttribute, attribute, StringComparison.Ordinal) ||
                (attribute == "angularVelocityZ" && existingAttribute == "angularVelocity");
        });
        bool created = block == null;
        if (created)
        {
            Type blockType = blockBaseType.Assembly.GetType("UnityEditor.VFX.Block.SetAttribute");
            block = ScriptableObject.CreateInstance(blockType);
            FindField(blockType, "attribute").SetValue(block, attribute);
            blockType.GetMethod("ResyncSlots", BindingFlags.Public | BindingFlags.Instance)?.Invoke(block, new object[] { false });
        }

        FieldInfo randomField = FindField(block.GetType(), "Random");
        if (randomField != null && randomField.FieldType.IsEnum)
            randomField.SetValue(block, Enum.ToObject(randomField.FieldType, randomMode));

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
            Debug.Log("Added per-particle fountain variation for " + attribute);
        }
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

    private static void EnsureBlock(string blockTypeName, object context, Type blockBaseType, MethodInfo addChild, bool gravity)
    {
        IEnumerable children = GetChildren(context);
        if (children?.Cast<object>().Any(child => child.GetType().FullName == blockTypeName) == true)
            return;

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
        else
        {
            valueType.GetField("center").SetValue(value, new Vector3(0f, -10.15f, 0f));
            valueType.GetField("size").SetValue(value, new Vector3(1000f, 20f, 1000f));
        }

        slot.GetType().GetProperty("value").SetValue(slot, value);
        addChild.Invoke(context, new object[] { block, -1, true });
        Debug.Log("Added fountain VFX block: " + blockTypeName);
    }

    private static IEnumerable GetInputSlots(object block)
    {
        return block.GetType().GetProperty("inputSlots", BindingFlags.Public | BindingFlags.Instance).GetValue(block) as IEnumerable;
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
        const string shadedWaterGradient = "\"colorKeys\":[{\"color\":{\"r\":0.84,\"g\":0.92,\"b\":0.96,\"a\":1.0},\"time\":0.0},{\"color\":{\"r\":0.9,\"g\":0.95,\"b\":0.98,\"a\":1.0},\"time\":1.0}],\"alphaKeys\":[{\"alpha\":0.0,\"time\":0.0},{\"alpha\":0.7,\"time\":0.10000763088464737},{\"alpha\":0.58,\"time\":0.800000011920929},{\"alpha\":0.0,\"time\":1.0}]";
        if (graphText.Contains(previousWaterGradient))
            graphText = graphText.Replace(previousWaterGradient, shadedWaterGradient);
        else if (graphText.Contains(templateWaterGradient))
            graphText = graphText.Replace(templateWaterGradient, shadedWaterGradient);
        else
            graphText = ReplaceSerializedValue(graphText, oldWaterGradient, shadedWaterGradient);
        if (graphText.Contains("m_SerializableObject: 90"))
            graphText = ReplaceSerializedValue(graphText, "m_SerializableObject: 90", "m_SerializableObject: 1440");
        graphText = graphText.Replace("m_SerializableObject: 360", "m_SerializableObject: 1440")
            .Replace("m_SerializableObject: 720", "m_SerializableObject: 1440")
            .Replace("capacity: 512", "capacity: 2048")
            .Replace("m_SerializableObject: 1.8", "m_SerializableObject: 2.1")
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

        var properties = new System.Collections.Generic.List<VFXExposedProperty>();
        graph.GetExposedProperties(properties);
        Debug.Log("Fountain graph imported: " + graph.name + "; exposed properties=" + properties.Count);

        string buildOutputPath = Path.GetFullPath("BuildOutput");
        Directory.CreateDirectory(buildOutputPath);

        AssetBundleBuild build = new AssetBundleBuild
        {
            assetBundleName = BundleName,
            assetNames = new[] { AssetPath, DropletTexturePath },
        };
        Debug.Log("Asset bundle assignments: " + string.Join(", ", AssetDatabase.GetAllAssetBundleNames()));
        AssetBundleManifest manifest = BuildPipeline.BuildAssetBundles(
            buildOutputPath,
            new[] { build },
            BuildAssetBundleOptions.ChunkBasedCompression,
            BuildTarget.StandaloneWindows64);

        string[] bundleNames = manifest == null ? Array.Empty<string>() : manifest.GetAllAssetBundles();
        Debug.Log("Built bundle names: " + string.Join(", ", bundleNames));
        string bundlePath = Path.Combine(buildOutputPath, BundleName);
        if (Array.IndexOf(bundleNames, BundleName) < 0 || !File.Exists(bundlePath))
            throw new InvalidOperationException("Unity did not produce the fountain VFX AssetBundle.");

        AssetBundle bundle = AssetBundle.LoadFromFile(bundlePath);
        if (bundle == null)
            throw new InvalidOperationException("The produced fountain VFX AssetBundle could not be opened.");

        try
        {
            string[] assetNames = bundle.GetAllAssetNames();
            Debug.Log("Bundle contents: " + string.Join(", ", assetNames));
            VisualEffectAsset bundledGraph = bundle.LoadAsset<VisualEffectAsset>(AssetPath.ToLowerInvariant());
            if (bundledGraph == null)
                throw new InvalidOperationException("The bundle does not contain its VisualEffectAsset.");
            Texture2D bundledTexture = bundle.LoadAsset<Texture2D>(DropletTexturePath.ToLowerInvariant());
            if (bundledTexture == null)
                throw new InvalidOperationException("The bundle does not contain its custom water-droplet texture.");
        }
        finally
        {
            bundle.Unload(false);
        }

        string modAssetsPath = Path.GetFullPath("../ReplacementSolutions/Assets");
        Directory.CreateDirectory(modAssetsPath);
        string modBundlePath = Path.Combine(modAssetsPath, BundleName);
        File.Copy(bundlePath, modBundlePath, true);
        Debug.Log("Built fountain VFX AssetBundle at " + modBundlePath);
    }
}
