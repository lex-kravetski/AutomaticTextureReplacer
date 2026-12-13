using Colossal;
using Colossal.IO.AssetDatabase;
using Game.Modding;
using Game.Settings;
using System.Collections.Generic;

namespace AutomaticTextureReplacer
{
    [FileLocation("ReplacementSolutions")]
    public sealed class ReplacementSolutionsSettings : ModSetting
    {
        public const string kMainSection = "Main";

        public ReplacementSolutionsSettings(IMod mod) : base(mod)
        {
        }

        [SettingsUISection(kMainSection)]
        [SettingsUISlider(min = 80, max = 200, step = 5)]
        public int DialogFontSize { get; set; } = 100;

        [SettingsUISection(kMainSection)]
        public bool ShowInGameSurfacesAsTargets { get; set; }

        [SettingsUISection(kMainSection)]
        public bool ShowSpecialIndustrySurfacesAsTargets { get; set; }

        [SettingsUISection(kMainSection)]
        public bool ShowModSurfacesAsSources { get; set; }

        [SettingsUISection(kMainSection)]
        public bool ShowRevertAllButton { get; set; }

        [SettingsUISection(kMainSection)]
        public bool ShowSurfaceBaseColorSettings { get; set; }

        // Experimental fountain water jet toggle; attached effects are updated live.
        [SettingsUISection("Fountain water")]
        public bool FountainWaterVfxInject { get; set; } = true;

        [SettingsUIHidden]
        public bool DialogOpen { get; set; }

        [SettingsUIHidden]
        public string ReplacementScope { get; set; } = "assets";

        [SettingsUIHidden]
        public string ActiveMainTab { get; set; } = "surfaces";

        [SettingsUIHidden]
        public bool AlsoNewSurfaceBuildings { get; set; }

        [SettingsUIHidden]
        public bool AlsoNewIndustryAreas { get; set; }

        [SettingsUIHidden]
        public bool AlsoNewRoads { get; set; }

        [SettingsUIHidden]
        public string RoadRulesJson { get; set; } = "[]";

        [SettingsUIHidden]
        public bool RoadPickerOpen { get; set; }

        [SettingsUIHidden]
        public string RoadPickerContextJson { get; set; } = "{}";

        [SettingsUIHidden]
        public string RoadPickerCollapsedGroupsJson { get; set; } = "{}";

        // Scroll position of the rules list in the main dialog, remembered
        // between openings of the dialog and across game restarts.
        [SettingsUIHidden]
        public int RulesScrollY { get; set; } = 0;

        [SettingsUIHidden]
        public int RoadPickerX { get; set; } = -1;

        [SettingsUIHidden]
        public int RoadPickerY { get; set; } = -1;

        [SettingsUIHidden]
        public int RoadPickerWidth { get; set; } = -1;

        [SettingsUIHidden]
        public int RoadPickerHeight { get; set; } = -1;

        // Kept to migrate saves written before the automatic setting was split by tab.
        [SettingsUIHidden]
        public bool AlsoNewBuildings { get; set; }

        // -1 means that the dialog has not been positioned by the player yet.
        [SettingsUIHidden]
        public int DialogX { get; set; } = -1;

        [SettingsUIHidden]
        public int DialogY { get; set; } = -1;

        [SettingsUIHidden]
        public int DialogWidth { get; set; } = -1;

        [SettingsUIHidden]
        public int DialogHeight { get; set; } = -1;

        [SettingsUIHidden]
        public int FountainJetDialogX { get; set; } = -1;

        [SettingsUIHidden]
        public int FountainJetDialogY { get; set; } = -1;

        [SettingsUIHidden]
        public int FountainJetDialogWidth { get; set; } = -1;

        [SettingsUIHidden]
        public int FountainJetDialogHeight { get; set; } = -1;

        [SettingsUIHidden]
        public int SurfacePickerX { get; set; } = -1;

        [SettingsUIHidden]
        public int SurfacePickerY { get; set; } = -1;

        [SettingsUIHidden]
        public int SurfacePickerWidth { get; set; } = -1;

        [SettingsUIHidden]
        public int SurfacePickerHeight { get; set; } = -1;

        [SettingsUIHidden]
        public int SurfaceParametersX { get; set; } = -1;

        [SettingsUIHidden]
        public int SurfaceParametersY { get; set; } = -1;

        [SettingsUIHidden]
        public bool SurfacePickerOpen { get; set; }

        [SettingsUIHidden]
        public string SurfacePickerContextJson { get; set; } = "";

        [SettingsUIHidden]
        public string SurfacePickerCollapsedGroupsJson { get; set; } = "{}";

        [SettingsUIHidden]
        public string RulesJson { get; set; } = "[]";

        [SettingsUIHidden]
        public string AreaRulesJson { get; set; } = "[]";

        [SettingsUIHidden]
        public string SurfaceScalesJson { get; set; } = "{}";

        [SettingsUIHidden]
        public string SurfaceEdgeFadesJson { get; set; } = "{}";

        [SettingsUIHidden]
        public string SurfaceEdgeFadeEndsJson { get; set; } = "{}";

        [SettingsUIHidden]
        public string SurfaceEdgeNoisesJson { get; set; } = "{}";

        [SettingsUIHidden]
        public string SurfaceEdgeNoiseScalesJson { get; set; } = "{}";

        [SettingsUIHidden]
        public string SurfaceBaseColorsJson { get; set; } = "{}";


        public override void SetDefaults()
        {
            DialogOpen = false;
            DialogX = -1;
            DialogY = -1;
            DialogWidth = -1;
            DialogHeight = -1;
            FountainJetDialogX = -1;
            FountainJetDialogY = -1;
            FountainJetDialogWidth = -1;
            FountainJetDialogHeight = -1;
            SurfacePickerX = -1;
            SurfacePickerY = -1;
            SurfacePickerWidth = -1;
            SurfacePickerHeight = -1;
            SurfaceParametersX = -1;
            SurfaceParametersY = -1;
            SurfacePickerOpen = false;
            SurfacePickerContextJson = "";
            SurfacePickerCollapsedGroupsJson = "{}";
            RulesJson = "[]";
            AreaRulesJson = "[]";
            SurfaceScalesJson = "{}";
            SurfaceEdgeFadesJson = "{}";
            SurfaceEdgeFadeEndsJson = "{}";
            SurfaceEdgeNoisesJson = "{}";
            SurfaceEdgeNoiseScalesJson = "{}";
            SurfaceBaseColorsJson = "{}";
            DialogFontSize = 100;
            ShowInGameSurfacesAsTargets = false;
            ShowSpecialIndustrySurfacesAsTargets = false;
            ShowModSurfacesAsSources = false;
            ShowRevertAllButton = false;
            ShowSurfaceBaseColorSettings = false;
            FountainWaterVfxInject = true;
            ReplacementScope = "assets";
            ActiveMainTab = "surfaces";
            AlsoNewSurfaceBuildings = false;
            AlsoNewIndustryAreas = false;
            AlsoNewRoads = false;
            RoadRulesJson = "[]";
            RoadPickerOpen = false;
            RoadPickerContextJson = "{}";
            RoadPickerCollapsedGroupsJson = "{}";
            RulesScrollY = 0;
            RoadPickerX = -1;
            RoadPickerY = -1;
            RoadPickerWidth = -1;
            RoadPickerHeight = -1;
            AlsoNewBuildings = false;
        }
    }

    public sealed class LocaleEN : IDictionarySource
    {
        private readonly ReplacementSolutionsSettings m_Settings;

        public LocaleEN(ReplacementSolutionsSettings settings)
        {
            m_Settings = settings;
        }

        public IEnumerable<KeyValuePair<string, string>> ReadEntries(
            IList<IDictionaryEntryError> errors,
            Dictionary<string, int> indexCounts)
        {
            return new Dictionary<string, string>
            {
                { m_Settings.GetSettingsLocaleID(), "Replacement Solutions" },
                { m_Settings.GetOptionTabLocaleID(ReplacementSolutionsSettings.kMainSection), "Main" },
                { m_Settings.GetOptionLabelLocaleID(nameof(ReplacementSolutionsSettings.DialogFontSize)), "Dialog content font size (%)" },
                { m_Settings.GetOptionDescLocaleID(nameof(ReplacementSolutionsSettings.DialogFontSize)), "Text size inside the dialog. The dialog title is not affected." },
                { m_Settings.GetOptionLabelLocaleID(nameof(ReplacementSolutionsSettings.ShowInGameSurfacesAsTargets)), "Show in-game surfaces as replacement targets" },
                { m_Settings.GetOptionDescLocaleID(nameof(ReplacementSolutionsSettings.ShowInGameSurfacesAsTargets)), "Include built-in in-game surfaces in the target surface picker." },
                { m_Settings.GetOptionLabelLocaleID(nameof(ReplacementSolutionsSettings.ShowSpecialIndustrySurfacesAsTargets)), "Show special industry surfaces as replacement targets" },
                { m_Settings.GetOptionDescLocaleID(nameof(ReplacementSolutionsSettings.ShowSpecialIndustrySurfacesAsTargets)), "Include special industry surfaces in the target surface picker." },
                { m_Settings.GetOptionLabelLocaleID(nameof(ReplacementSolutionsSettings.ShowModSurfacesAsSources)), "Show mod surfaces as replacement sources" },
                { m_Settings.GetOptionDescLocaleID(nameof(ReplacementSolutionsSettings.ShowModSurfacesAsSources)), "Include mod-provided surfaces in the source surface picker." },
                { m_Settings.GetOptionLabelLocaleID(nameof(ReplacementSolutionsSettings.ShowRevertAllButton)), "Show Revert All button" },
                { m_Settings.GetOptionDescLocaleID(nameof(ReplacementSolutionsSettings.ShowRevertAllButton)), "Show the button that restores surface prefabs from their default assets." },
                { m_Settings.GetOptionLabelLocaleID(nameof(ReplacementSolutionsSettings.ShowSurfaceBaseColorSettings)), "Show texture base color settings" },
                { m_Settings.GetOptionDescLocaleID(nameof(ReplacementSolutionsSettings.ShowSurfaceBaseColorSettings)), "Show Hue, Saturation, Brightness, and Alpha controls in Surface Parameters." },
                { m_Settings.GetOptionLabelLocaleID(nameof(ReplacementSolutionsSettings.FountainWaterVfxInject)), "Add water jet to Large Fountain 01" },
                { m_Settings.GetOptionDescLocaleID(nameof(ReplacementSolutionsSettings.FountainWaterVfxInject)), "Attaches the custom water-jet graph to each built-in Large Fountain 01 prop. Applies immediately." },
            };
        }

        public void Unload()
        {
        }
    }
}
