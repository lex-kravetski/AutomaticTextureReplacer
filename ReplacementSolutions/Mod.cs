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
        public static ILog Log { get; } = CreateSessionLogger();
        public static ReplacementSolutionsSettings Settings { get; private set; }

        public void OnLoad(UpdateSystem updateSystem)
        {
            /* Log.Info("=== Replacement Solutions session started ==="); */
            /* Log.InfoFormat("Replacement Solutions loaded assembly: location='{0}', version='{1}'", Assembly.GetExecutingAssembly().Location, Assembly.GetExecutingAssembly().GetName().Version); */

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
            updateSystem.UpdateBefore<SurfaceReplacementSystem, ToolOutputBarrier>(SystemUpdatePhase.ToolUpdate);
            // GenerateEdgesSystem creates the temporary network before the
            // tool lifecycle clears it. Commit it in ToolUpdate, before
            // ToolOutputSystem consumes the preview.
            updateSystem.UpdateAfter<RoadReplacementCommitSystem, GenerateEdgesSystem>(SystemUpdatePhase.ToolUpdate);
            updateSystem.UpdateBefore<RoadReplacementCommitSystem, ToolOutputSystem>(SystemUpdatePhase.ToolUpdate);
            // LaneSystem rebuilds live sublane references and render batches.
            // Patch replacement lanes immediately before it so the game's
            // refresh cannot put the original rut material back afterward.
            updateSystem.UpdateBefore<RoadTransitionCompositionLaneSystem, LaneSystem>(SystemUpdatePhase.PreCulling);
            updateSystem.UpdateBefore<RoadTransitionCompositionLaneSystem, PreCullingSystem>(SystemUpdatePhase.PreCulling);
            // LaneSystem can rebuild the live sublane once more during its
            // update. Re-assert the replacement after that rebuild and before
            // rendering consumes the batches.
            updateSystem.UpdateAfter<RoadTransitionCompositionLaneAfterSystem, LaneSystem>(SystemUpdatePhase.PreCulling);
            updateSystem.UpdateBefore<RoadTransitionCompositionLaneAfterSystem, PreCullingSystem>(SystemUpdatePhase.PreCulling);
            updateSystem.UpdateBefore<RoadReplacementVisibilitySystem, PreCullingSystem>(SystemUpdatePhase.PreCulling);
            updateSystem.UpdateBefore<RoadReplacementSystem, PrefabInitializeSystem>(SystemUpdatePhase.PrefabUpdate);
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

        private static ILog CreateSessionLogger()
        {
            ILog logger = LogManager.GetLogger("ReplacementSolutions").SetShowsErrorsInUI(false);
            return logger;
        }

        // Shared main-thread stopwatch used to attribute frame stalls to a
        // specific mod system. Only one system's OnUpdate runs at a time, so a
        // single static instance is safe. Logs any system whose OnUpdate blocks
        // the main thread longer than the threshold.
        private static readonly System.Diagnostics.Stopwatch s_SystemWatch = new System.Diagnostics.Stopwatch();
        private const double k_SystemOnUpdateLogThresholdMs = 50.0;

        internal static void TimeSystem(string systemName, Action body)
        {
            s_SystemWatch.Restart();
            try
            {
                body();
            }
            finally
            {
                double elapsedMs = s_SystemWatch.Elapsed.TotalMilliseconds;
                if (elapsedMs >= k_SystemOnUpdateLogThresholdMs)
                {
                    Log.WarnFormat("System {0} OnUpdate took {1} ms", systemName, elapsedMs.ToString("F1"));
                }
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
                    /* Log.Warn("Legacy settings file has an unexpected header; migration skipped"); */
                    return false;
                }

                File.WriteAllText(newPath, "ReplacementSolutions" + contents.Substring(headerEnd));
                /* Log.Info("Legacy settings copied to ReplacementSolutions.coc"); */
                return true;
            }
            catch (Exception /* exception */)
            {
                /* Log.Warn(exception, "Could not migrate legacy mod settings"); */
                return false;
            }
        }
    }
}
