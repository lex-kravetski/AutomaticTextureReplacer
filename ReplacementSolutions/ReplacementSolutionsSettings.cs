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

        // Position and rotation are in the fountain's local coordinates and update live.
        [SettingsUISection("Fountain water")]
        [SettingsUISlider(min = -5f, max = 5f, step = 0.05f, unit = "floatSingleFraction")]
        public float FountainWaterVfxPositionX { get; set; }

        [SettingsUISection("Fountain water")]
        [SettingsUISlider(min = -5f, max = 12f, step = 0.01f, unit = "floatSingleFraction")]
        public float FountainWaterVfxPositionY { get; set; } = 0.51f;

        [SettingsUISection("Fountain water")]
        [SettingsUISlider(min = -5f, max = 5f, step = 0.05f, unit = "floatSingleFraction")]
        public float FountainWaterVfxPositionZ { get; set; }

        [SettingsUISection("Fountain water")]
        [SettingsUISlider(min = -180f, max = 180f, step = 1f, unit = "degreeInteger")]
        public float FountainWaterVfxRotationX { get; set; }

        [SettingsUISection("Fountain water")]
        [SettingsUISlider(min = -180f, max = 180f, step = 1f, unit = "degreeInteger")]
        public float FountainWaterVfxRotationY { get; set; }

        [SettingsUISection("Fountain water")]
        [SettingsUISlider(min = -180f, max = 180f, step = 1f, unit = "degreeInteger")]
        public float FountainWaterVfxRotationZ { get; set; }

        [SettingsUISection("Fountain water")]
        [SettingsUISlider(min = 0.25f, max = 4f, step = 0.05f, unit = "floatSingleFraction")]
        public float FountainWaterVfxHeight { get; set; } = 1f;

        [SettingsUISection("Fountain water")]
        [SettingsUISlider(min = 0.1f, max = 4f, step = 0.05f, unit = "floatSingleFraction")]
        public float FountainWaterVfxSpread { get; set; } = 1f;

        [SettingsUISection("Fountain water")]
        [SettingsUISlider(min = 0.1f, max = 3f, step = 0.05f, unit = "floatSingleFraction")]
        public float FountainWaterVfxIntensity { get; set; } = 1f;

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
            FountainWaterVfxPositionX = 0f;
            FountainWaterVfxPositionY = 0.51f;
            FountainWaterVfxPositionZ = 0f;
            FountainWaterVfxRotationX = 0f;
            FountainWaterVfxRotationY = 0f;
            FountainWaterVfxRotationZ = 0f;
            FountainWaterVfxHeight = 1f;
            FountainWaterVfxSpread = 1f;
            FountainWaterVfxIntensity = 1f;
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
                { m_Settings.GetOptionLabelLocaleID(nameof(ReplacementSolutionsSettings.FountainWaterVfxPositionX)), "Emitter local position X (m)" },
                { m_Settings.GetOptionDescLocaleID(nameof(ReplacementSolutionsSettings.FountainWaterVfxPositionX)), "Places the emitter on the fountain's local X axis. Applies immediately." },
                { m_Settings.GetOptionLabelLocaleID(nameof(ReplacementSolutionsSettings.FountainWaterVfxPositionY)), "Emitter local position Y (m)" },
                { m_Settings.GetOptionDescLocaleID(nameof(ReplacementSolutionsSettings.FountainWaterVfxPositionY)), "Places the emitter on the fountain's local Y axis. Applies immediately." },
                { m_Settings.GetOptionLabelLocaleID(nameof(ReplacementSolutionsSettings.FountainWaterVfxPositionZ)), "Emitter local position Z (m)" },
                { m_Settings.GetOptionDescLocaleID(nameof(ReplacementSolutionsSettings.FountainWaterVfxPositionZ)), "Places the emitter on the fountain's local Z axis. Applies immediately." },
                { m_Settings.GetOptionLabelLocaleID(nameof(ReplacementSolutionsSettings.FountainWaterVfxRotationX)), "Jet tilt X (degrees)" },
                { m_Settings.GetOptionDescLocaleID(nameof(ReplacementSolutionsSettings.FountainWaterVfxRotationX)), "Rotates the effect around the fountain's local X axis. Applies immediately." },
                { m_Settings.GetOptionLabelLocaleID(nameof(ReplacementSolutionsSettings.FountainWaterVfxRotationY)), "Jet rotation Y (degrees)" },
                { m_Settings.GetOptionDescLocaleID(nameof(ReplacementSolutionsSettings.FountainWaterVfxRotationY)), "Rotates the effect around the fountain's local Y axis. Applies immediately." },
                { m_Settings.GetOptionLabelLocaleID(nameof(ReplacementSolutionsSettings.FountainWaterVfxRotationZ)), "Jet tilt Z (degrees)" },
                { m_Settings.GetOptionDescLocaleID(nameof(ReplacementSolutionsSettings.FountainWaterVfxRotationZ)), "Rotates the effect around the fountain's local Z axis. Applies immediately." },
                { m_Settings.GetOptionLabelLocaleID(nameof(ReplacementSolutionsSettings.FountainWaterVfxHeight)), "Jet height scale" },
                { m_Settings.GetOptionDescLocaleID(nameof(ReplacementSolutionsSettings.FountainWaterVfxHeight)), "Scales the effect along its local vertical axis. Applies immediately." },
                { m_Settings.GetOptionLabelLocaleID(nameof(ReplacementSolutionsSettings.FountainWaterVfxSpread)), "Jet width / cone scale" },
                { m_Settings.GetOptionDescLocaleID(nameof(ReplacementSolutionsSettings.FountainWaterVfxSpread)), "Scales the spray horizontally to adjust its apparent width. Applies immediately." },
                { m_Settings.GetOptionLabelLocaleID(nameof(ReplacementSolutionsSettings.FountainWaterVfxIntensity)), "Jet force" },
                { m_Settings.GetOptionDescLocaleID(nameof(ReplacementSolutionsSettings.FountainWaterVfxIntensity)), "Scales the particle simulation rate and motion to adjust the apparent force. Applies immediately." },
            };
        }

        public void Unload()
        {
        }
    }
}
