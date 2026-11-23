using Game;
using Game.Modding;
using Game.SceneFlow;
using Colossal.IO.AssetDatabase;
using Colossal.Logging;
using Colossal.UI;
using Game.Tools;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Rendering;
using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;

namespace AutomaticTextureReplacer
{
    /// <summary>
    /// Entry point for the Replacement Solutions mod.
    /// Register systems and other game integrations in <see cref="OnLoad"/>.
    /// </summary>
    public sealed class Mod : IMod
    {
        public static ILog Log { get; } = LogManager.GetLogger("ReplacementSolutions").SetShowsErrorsInUI(false);
        public static ReplacementSolutionsSettings Settings { get; private set; }

        public void OnLoad(UpdateSystem updateSystem)
        {
            ClearDiagnosticLog();
            Log.Info("=== Replacement Solutions session started ===");
            Log.InfoFormat("Replacement Solutions loaded assembly: location='{0}', version='{1}'", Assembly.GetExecutingAssembly().Location, Assembly.GetExecutingAssembly().GetName().Version);

            bool migratedSettings = MigrateLegacySettingsFile();
            Settings = new ReplacementSolutionsSettings(this);
            Settings.RegisterInOptionsUI();
            GameManager.instance.localizationManager.AddSource("en-US", new LocaleEN(Settings));
            AssetDatabase.global.LoadSettings(
                "ReplacementSolutions",
                Settings,
                new ReplacementSolutionsSettings(this));
            if (Settings.AlsoNewBuildings)
            {
                // Older saves had one switch for both tabs. Preserve that choice
                // once, then let the two new switches evolve independently.
                Settings.AlsoNewSurfaceBuildings = true;
                Settings.AlsoNewIndustryAreas = true;
                Settings.AlsoNewBuildings = false;
                Settings.ApplyAndSave();
            }
            if (migratedSettings)
            {
                Settings.RulesJson = "[]";
                Settings.AreaRulesJson = "[]";
                Settings.ApplyAndSave();
            }

            string modPath = GetAssemblyDirectory();
            if (modPath != null)
            {
                UIManager.defaultUISystem.AddHostLocation("replacementsolutions", modPath);
            }

            updateSystem.UpdateAt<ReplacementSolutionsUISystem>(SystemUpdatePhase.UIUpdate);
            // TEMP diagnostic: Small Road texture-layer inventory, re-enable only when needed.
            // updateSystem.UpdateAt<SmallRoadPrefabDumpSystem>(SystemUpdatePhase.UIUpdate);
            updateSystem.UpdateBefore<SurfaceReplacementSystem, ToolOutputBarrier>(SystemUpdatePhase.ToolUpdate);
            updateSystem.UpdateBefore<RoadReplacementCommitSystem, ToolOutputSystem>(SystemUpdatePhase.ToolUpdate);
            updateSystem.UpdateBefore<RoadReplacementSystem, PrefabInitializeSystem>(SystemUpdatePhase.PrefabUpdate);
            // Road replacement changes the network prefab before the normal
            // composition/lane pipeline.  Reassert the road update before
            // CompositionSelectSystem.  Tire-mark upload is registered in
            // Rendering, after the native lane batches have been rebuilt.
            updateSystem.UpdateBefore<RoadWearRefreshSystem, CompositionSelectSystem>(SystemUpdatePhase.Modification3);
            // Modification4B and Modification5 can still replace/recreate
            // lane entities. Mark the final lane set only after the last
            // network modification barrier, otherwise the markers land on
            // lanes that are discarded before PreCulling.
            updateSystem.UpdateAfter<RoadWearFinalizeSystem, ModificationBarrier5>(SystemUpdatePhase.Modification5);
            // ManagedBatchSystem and BatchManagerSystem can create or replace
            // the renderer material groups for the new road prefabs. The
            // final wear-property refresh must come after that work too.
            updateSystem.UpdateAfter<RoadWearBatchUploadSystem, BatchManagerSystem>(SystemUpdatePhase.Rendering);
            updateSystem.UpdateBefore<RoadWearBatchUploadSystem, BatchDataSystem>(SystemUpdatePhase.Rendering);
            updateSystem.UpdateBefore<NewBuildingSurfaceReplacementSystem, GenerateAreasSystem>(SystemUpdatePhase.Modification1);
        }

        public void OnDispose()
        {
            if (Settings != null)
            {
                Settings.ApplyAndSave();
                Settings.UnregisterInOptionsUI();
                Settings = null;
            }
        }

        private static string GetAssemblyDirectory()
        {
            string assemblyName = Assembly.GetExecutingAssembly().FullName;
            ExecutableAsset modAsset = AssetDatabase.global.GetAsset(
                SearchFilter<ExecutableAsset>.ByCondition(x => x.definition?.FullName == assemblyName));
            return modAsset == null ? null : Path.GetDirectoryName(modAsset.GetMeta().path);
        }

        private static void ClearDiagnosticLog()
        {
            string logPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AppData",
                "LocalLow",
                "Colossal Order",
                "Cities Skylines II",
                "Logs",
                "ReplacementSolutions.log");

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(logPath));
                File.WriteAllText(logPath, string.Empty);
            }
            catch (Exception exception)
            {
                Log.Warn(exception, "Could not clear the mod diagnostic log at startup");
            }
        }

        private static bool MigrateLegacySettingsFile()
        {
            string settingsDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AppData", "LocalLow", "Colossal Order", "Cities Skylines II");
            string oldPath = Path.Combine(settingsDirectory, "AutomaticTextureReplacer.coc");
            string newPath = Path.Combine(settingsDirectory, "ReplacementSolutions.coc");
            if (!File.Exists(oldPath) || File.Exists(newPath))
            {
                return false;
            }

            try
            {
                string contents = File.ReadAllText(oldPath);
                int headerEnd = contents.IndexOfAny(new[] { '\r', '\n' });
                if (headerEnd < 0 ||
                    !string.Equals(contents.Substring(0, headerEnd), "AutomaticTextureReplacer", StringComparison.Ordinal))
                {
                    Log.Warn("Legacy settings file has an unexpected header; migration skipped");
                    return false;
                }

                File.WriteAllText(newPath, "ReplacementSolutions" + contents.Substring(headerEnd));
                Log.Info("Legacy settings copied to ReplacementSolutions.coc");
                return true;
            }
            catch (Exception exception)
            {
                Log.Warn(exception, "Could not migrate legacy mod settings");
                return false;
            }
        }
    }
}
