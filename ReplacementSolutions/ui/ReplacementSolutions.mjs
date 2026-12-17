/*!
 * Cities: Skylines II UI Module
 *
 * Id: ReplacementSolutions
 * Version: 0.1.0
 * Dependencies:
 */
const register = (moduleRegistry) => {
  const React = window.React;
  const api = window["cs2/api"];
  const ui = window["cs2/ui"] || {};
  if (!React || !api) {
    /* console.log("[ReplacementSolutions] UI globals are unavailable"); */;
    return;
  }

  const { bindValue, trigger, useValue } = api;
  const h = React.createElement;
  const BUTTON_STYLE = Object.freeze({
    standard: "standard",
    pickerGlobal: "pickerGlobal",
    scope: "scope",
  });
  const BUTTON_STYLE_DEFINITIONS = Object.freeze({
    [BUTTON_STYLE.standard]: ({ fontSize }) => ({
      outer: { margin: "8rem" },
      button: { fontSize, padding: "6rem 14rem" },
    }),
    [BUTTON_STYLE.pickerGlobal]: ({ fontSize, scale }) => ({
      outer: { margin: `${3 * scale}rem` },
      button: { fontSize, padding: `${6 * scale}rem ${14 * scale}rem` },
    }),
    [BUTTON_STYLE.scope]: ({ fontSize }) => ({
      outer: { margin: "2rem" },
      button: { fontSize, padding: "4rem 12rem" },
    }),
  });
  const createButton = (label, onSelect, options = {}) => {
    const {
      variant = "flat",
      title,
      className,
      outerClassName: customOuterClassName,
      buttonProps = {},
      fontSize,
      style = BUTTON_STYLE.standard,
      scale = 1,
    } = options;
    const buttonClassName = ["atrGameButton", className].filter(Boolean).join(" ");
    const outerClassName = ["atrButtonOuter", customOuterClassName].filter(Boolean).join(" ");
    const styleDefinition = BUTTON_STYLE_DEFINITIONS[style] || BUTTON_STYLE_DEFINITIONS[BUTTON_STYLE.standard];
    const resolvedStyle = styleDefinition({ fontSize, scale });
    const outerStyle = resolvedStyle.outer;
    const buttonStyle = resolvedStyle.button;
    const button = ui.Button
      ? h(ui.Button, {
        ...buttonProps,
        variant,
        focusKey: FocusDisabled,
        title,
        tooltipLabel: title,
        onSelect,
        className: buttonClassName,
        style: buttonStyle,
      }, label)
      : h("button", {
        ...buttonProps,
        type: "button",
        title,
        onClick: onSelect,
        className: buttonClassName,
        style: buttonStyle,
      }, label);
    return h("div", { className: outerClassName, style: outerStyle }, button);
  };
  const createSliderControl = (label, sliderElement, valueElement, valueClassName = "atrScaleCurrentValue") => h("div", { className: "atrScaleControlRow", "data-dialog-min-width": true },
    h("span", { className: "atrScaleControlLabel" }, label),
    h("div", { className: "atrScaleSliderHost", "data-dialog-use-min-width": true }, sliderElement),
    typeof valueElement === "string" || typeof valueElement === "number"
      ? h("strong", { className: valueClassName }, valueElement)
      : h("div", { className: valueClassName }, valueElement));
  const createDialogHeader = (title, onMouseDownCapture, className = "", alignmentTarget = "[data-dialog-title-align]") => h("div", {
    className: ["atrDialogHeader", className].filter(Boolean).join(" "),
    "data-dialog-header": true,
    "data-dialog-title-target": alignmentTarget,
    onMouseDownCapture,
  }, h("span", { className: "atrDialogHeaderTitle" }, title));
  const useDialogTitleAlignment = (open, frameRef) => {
    React.useEffect(() => {
      const root = frameRef.current;
      if (!open || !root) return undefined;
      const header = root.querySelector("[data-dialog-header]");
      const title = header?.querySelector(".atrDialogHeaderTitle");
      const selector = header?.getAttribute("data-dialog-title-target");
      const target = selector ? root.querySelector(selector) : null;
      if (!title || !target) return undefined;
      let animationFrame = 0;
      const align = () => {
        title.style.transform = "";
        const offset = target.getBoundingClientRect().left - title.getBoundingClientRect().left;
        title.style.transform = `translateX(${offset}px)`;
      };
      const schedule = () => {
        cancelAnimationFrame(animationFrame);
        animationFrame = requestAnimationFrame(align);
      };
      schedule();
      const observer = typeof ResizeObserver !== "undefined" ? new ResizeObserver(schedule) : null;
      observer?.observe(root);
      observer?.observe(header);
      observer?.observe(target);
      window.addEventListener("resize", schedule);
      return () => {
        cancelAnimationFrame(animationFrame);
        observer?.disconnect();
        window.removeEventListener("resize", schedule);
        title.style.transform = "";
      };
    }, [open, frameRef]);
  };
  const measureMinimumDialogWidth = (root) => {
    if (!root) return 0;
    const body = root.querySelector("[data-dialog-body]");
    if (!body) return 0;
    const widthOfRow = (row) => {
      const style = window.getComputedStyle(row);
      const children = [...row.children].filter((child) => child.tagName !== "LEGEND" && window.getComputedStyle(child).display !== "none");
      const gap = parseFloat(style.columnGap || style.gap) || 0;
      const horizontalInsets = [style.paddingLeft, style.paddingRight, style.borderLeftWidth, style.borderRightWidth]
        .reduce((sum, value) => sum + (parseFloat(value) || 0), 0);
      const childrenWidth = children.reduce((sum, child) => {
        const childStyle = window.getComputedStyle(child);
        const childWidth = child.hasAttribute("data-dialog-use-min-width")
          ? (parseFloat(childStyle.minWidth) || 0)
          : child.scrollWidth;
        return sum + childWidth +
          (parseFloat(childStyle.marginLeft) || 0) + (parseFloat(childStyle.marginRight) || 0);
      }, 0);
      return horizontalInsets + childrenWidth + gap * Math.max(0, children.length - 1);
    };
    const rowWidth = Math.max(0, ...[...root.querySelectorAll("[data-dialog-min-width]")].map(widthOfRow));
    const bodyStyle = window.getComputedStyle(body);
    const bodyInsets = [bodyStyle.paddingLeft, bodyStyle.paddingRight, bodyStyle.borderLeftWidth, bodyStyle.borderRightWidth]
      .reduce((sum, value) => sum + (parseFloat(value) || 0), 0);
    const panel = root.firstElementChild;
    const panelStyle = panel ? window.getComputedStyle(panel) : null;
    const panelInsets = panelStyle
      ? [panelStyle.borderLeftWidth, panelStyle.borderRightWidth].reduce((sum, value) => sum + (parseFloat(value) || 0), 0)
      : 0;
    return Math.ceil(rowWidth + bodyInsets + panelInsets);
  };
  const measureMinimumDialogHeight = (root) => {
    if (!root) return 0;
    const body = root.querySelector("[data-dialog-body]");
    const footer = root.querySelector("[data-dialog-footer]");
    const header = root.querySelector("[data-dialog-header]");
    if (!body) return 0;
    const bodyStyle = window.getComputedStyle(body);
    const gap = parseFloat(bodyStyle.rowGap || bodyStyle.gap) || 0;
    const rows = [...body.children].filter((row) => row.hasAttribute("data-dialog-min-height"));
    const rowsHeight = rows.reduce((sum, row) => {
      const style = window.getComputedStyle(row);
      return sum + row.scrollHeight + (parseFloat(style.marginTop) || 0) + (parseFloat(style.marginBottom) || 0);
    }, 0) + gap * Math.max(0, rows.length - 1);
    const bodyInsets = [bodyStyle.paddingTop, bodyStyle.paddingBottom, bodyStyle.borderTopWidth, bodyStyle.borderBottomWidth]
      .reduce((sum, value) => sum + (parseFloat(value) || 0), 0);
    const headerHeight = header ? header.scrollHeight : 0;
    const panel = root.firstElementChild;
    const panelStyle = panel ? window.getComputedStyle(panel) : null;
    const panelInsets = panelStyle
      ? [panelStyle.borderTopWidth, panelStyle.borderBottomWidth].reduce((sum, value) => sum + (parseFloat(value) || 0), 0)
      : 0;
    const footerHeight = footer ? footer.scrollHeight : 0;
    const gapCount = Math.max(0, rows.length + (footer ? 1 : 0) - 1);
    return Math.ceil(rowsHeight + footerHeight + gap * gapCount + bodyInsets + headerHeight + panelInsets);
  };
  const useManagedDialogFrame = (open, frameRef, savedGeometry, savePosition, saveSize) => {
    const [frameSize, setFrameSize] = React.useState(null);
    const [framePosition, setFramePosition] = React.useState(null);
    const [contentMinimumWidth, setContentMinimumWidth] = React.useState(0);
    const [contentMinimumHeight, setContentMinimumHeight] = React.useState(0);
    const defaultWidth = Math.round(window.innerWidth / 3);
    const maxWidth = Math.max(0, window.innerWidth - 16);
    const minimumWidth = Math.min(maxWidth, contentMinimumWidth || defaultWidth);
    const width = Math.min(maxWidth, Math.max(minimumWidth, frameSize?.width ?? defaultWidth));
    const maxHeight = Math.max(0, window.innerHeight - 16);
    const defaultHeight = Math.min(760, Math.max(320, Math.round(window.innerHeight * 0.84)));
    const minimumHeight = Math.min(maxHeight, contentMinimumHeight);
    const height = Math.min(maxHeight, Math.max(minimumHeight, frameSize?.height ?? defaultHeight));
    const rawPosition = framePosition || {
      x: Math.round((window.innerWidth - width) / 2),
      y: Math.round(window.innerHeight * 0.08),
    };
    const position = {
      x: Math.max(8, Math.min(Math.max(8, window.innerWidth - width - 8), rawPosition.x)),
      y: Math.max(8, Math.min(Math.max(8, window.innerHeight - height - 8), rawPosition.y)),
    };
    React.useEffect(() => {
      if (!open) return undefined;
      const savedWidth = Number(savedGeometry?.width);
      const savedHeight = Number(savedGeometry?.height);
      const savedX = Number(savedGeometry?.x);
      const savedY = Number(savedGeometry?.y);
      const measure = () => {
        const measured = measureMinimumDialogWidth(frameRef.current);
        setContentMinimumWidth((current) => Math.abs(current - measured) < 1 ? current : measured);
        const measuredHeight = measureMinimumDialogHeight(frameRef.current);
        setContentMinimumHeight((current) => Math.abs(current - measuredHeight) < 1 ? current : measuredHeight);
      };
      measure();
      const measuredWidth = measureMinimumDialogWidth(frameRef.current);
      const measuredHeight = measureMinimumDialogHeight(frameRef.current);
      const viewportWidth = Math.max(0, window.innerWidth - 16);
      const viewportHeight = Math.max(0, window.innerHeight - 16);
      const minWidth = Math.min(viewportWidth, measuredWidth || defaultWidth);
      const minHeight = Math.min(viewportHeight, measuredHeight);
      const nextWidth = Math.min(viewportWidth, Math.max(minWidth, savedWidth > 0 ? savedWidth : defaultWidth));
      const nextHeight = Math.min(viewportHeight, Math.max(minHeight, savedHeight > 0 ? savedHeight : defaultHeight));
      const rawX = savedX >= 0 ? savedX : Math.round((window.innerWidth - nextWidth) / 2);
      const rawY = savedY >= 0 ? savedY : Math.round(window.innerHeight * 0.08);
      const nextX = Math.max(8, Math.min(Math.max(8, window.innerWidth - nextWidth - 8), rawX));
      const nextY = Math.max(8, Math.min(Math.max(8, window.innerHeight - nextHeight - 8), rawY));
      setFrameSize({ width: nextWidth, height: nextHeight });
      setFramePosition({ x: nextX, y: nextY });
      if (savedWidth !== Math.round(nextWidth) || savedHeight !== Math.round(nextHeight))
        saveSize?.(nextWidth, nextHeight);
      if (savedX !== Math.round(nextX) || savedY !== Math.round(nextY))
        savePosition?.(nextX, nextY);
      const observer = typeof ResizeObserver !== "undefined" && frameRef.current
        ? new ResizeObserver(measure)
        : null;
      if (observer && frameRef.current) {
        observer.observe(frameRef.current);
        frameRef.current.querySelectorAll("[data-dialog-min-width]").forEach((row) => observer.observe(row));
        frameRef.current.querySelectorAll("[data-dialog-min-height]").forEach((row) => observer.observe(row));
      }
      window.addEventListener("resize", measure);
      return () => {
        observer?.disconnect();
        window.removeEventListener("resize", measure);
      };
    }, [open, frameRef]);
    const beginDrag = (event) => {
      if (event.button !== 0 || event.target.closest("button")) return;
      const rect = frameRef.current?.getBoundingClientRect();
      if (!rect) return;
      const startX = event.clientX;
      const startY = event.clientY;
      const move = (e) => setFramePosition({
        x: Math.max(8, Math.min(window.innerWidth - rect.width - 8, rect.left + e.clientX - startX)),
        y: Math.max(8, Math.min(window.innerHeight - rect.height - 8, rect.top + e.clientY - startY)),
      });
      const end = (e) => {
        window.removeEventListener("mousemove", move);
        window.removeEventListener("mouseup", end);
        const x = Math.max(8, Math.min(window.innerWidth - rect.width - 8, rect.left + e.clientX - startX));
        const y = Math.max(8, Math.min(window.innerHeight - rect.height - 8, rect.top + e.clientY - startY));
        setFramePosition({ x, y });
        savePosition?.(x, y);
      };
      window.addEventListener("mousemove", move);
      window.addEventListener("mouseup", end);
    };
    const beginResize = (event, fromLeft = false) => {
      event.preventDefault();
      event.stopPropagation();
      const startX = event.clientX;
      const startY = event.clientY;
      const startWidth = width;
      const startHeight = height;
      const startXPosition = position.x;
      const move = (e) => {
        const nextWidth = Math.max(minimumWidth, Math.min(maxWidth, startWidth + (e.clientX - startX) * (fromLeft ? -1 : 1)));
        const nextHeight = Math.max(minimumHeight, Math.min(maxHeight, startHeight + e.clientY - startY));
        setFrameSize({ width: nextWidth, height: nextHeight });
        if (fromLeft) setFramePosition({ x: startXPosition + startWidth - nextWidth, y: position.y });
      };
      const end = (e) => {
        window.removeEventListener("mousemove", move);
        window.removeEventListener("mouseup", end);
        const nextWidth = Math.max(minimumWidth, Math.min(maxWidth, startWidth + (e.clientX - startX) * (fromLeft ? -1 : 1)));
        const nextHeight = Math.max(minimumHeight, Math.min(maxHeight, startHeight + e.clientY - startY));
        const nextX = fromLeft ? startXPosition + startWidth - nextWidth : position.x;
        setFrameSize({ width: nextWidth, height: nextHeight });
        saveSize?.(nextWidth, nextHeight);
        if (fromLeft) {
          setFramePosition({ x: nextX, y: position.y });
          savePosition?.(nextX, position.y);
        }
      };
      window.addEventListener("mousemove", move);
      window.addEventListener("mouseup", end);
    };
    return {
      position,
      style: { display: open ? "block" : "none", left: `${position.x}px`, top: `${position.y}px`, width: `${width}px`, height: `${height}px` },
      beginDrag,
      beginResize,
    };
  };
  const NumericEditBox = ({ value, onValueChange, formatValue = (number) => String(number), ...inputProps }) => {
    const inputType = inputProps.type;
    const editableInputProps = { ...inputProps };
    delete editableInputProps.type;
    const [draft, setDraft] = React.useState(() => formatValue(Number(value)));
    const focused = React.useRef(false);
    const currentValue = React.useRef(Number(value));
    currentValue.current = Number(value);
    React.useEffect(() => {
      if (!focused.current) setDraft(formatValue(Number(value)));
    }, [value, formatValue]);
    return h("input", {
      ...editableInputProps,
      type: inputType === "number" ? "text" : inputType,
      inputMode: inputType === "number" ? "decimal" : inputProps.inputMode,
      value: draft,
      onFocus: (event) => {
        focused.current = true;
        inputProps.onFocus?.(event);
      },
      onDoubleClick: (event) => {
        event.currentTarget.select();
        inputProps.onDoubleClick?.(event);
      },
      onChange: (event) => {
        const text = event.target.value;
        setDraft(text);
        if (text.trim() === "") return;
        const parsed = Number(text);
        if (Number.isFinite(parsed) && parsed !== currentValue.current)
          onValueChange(parsed);
      },
      onBlur: (event) => {
        focused.current = false;
        const parsed = Number(draft);
        const resolved = draft.trim() !== "" && Number.isFinite(parsed) ? parsed : currentValue.current;
        if (resolved !== currentValue.current) onValueChange(resolved);
        setDraft(formatValue(resolved));
        inputProps.onBlur?.(event);
      },
    });
  };
  const createTintedPrimaryButton = (label, onSelect, options = {}) => {
    const { tone = "blue", className, ...buttonOptions } = options;
    return createButton(label, onSelect, {
      ...buttonOptions,
      variant: "primary",
      className: ["atrTintedPrimaryButton", `atrTintedPrimaryButton-${tone}`, className].filter(Boolean).join(" "),
    });
  };
  const GameCheckbox = moduleRegistry.get("game-ui/common/input/toggle/checkbox/checkbox.tsx", "Checkbox");
  const GameSlider = moduleRegistry.get("game-ui/common/input/slider/slider.tsx", "Slider");
  const GameDraggableValue = moduleRegistry.get("game-ui/common/input/draggable-value/draggable-value.tsx", "DraggableValue");
  const GameColorPicker = moduleRegistry.get("game-ui/common/input/color-picker/color-picker/color-picker.tsx", "ColorPicker");
  const useSliderStepTransformer = moduleRegistry.get("game-ui/common/input/slider/slider.tsx", "useStepTransformer");
  const gameItemGridClasses = moduleRegistry.get("game-ui/game/components/item-grid/item-grid.module.scss", "classes") || {};

  // Gameface slider versions have used both onChange(value) and
  // onChange(event, value). Normalize both forms before updating bindings.
  const readSliderNumber = (...args) => {
    const inspect = (candidate, depth = 0) => {
      if (depth > 3 || candidate == null) return null;
      if (typeof candidate === "number" && Number.isFinite(candidate)) return candidate;
      if (typeof candidate === "string" && candidate.trim() !== "") {
        const parsed = Number(candidate);
        return Number.isFinite(parsed) ? parsed : null;
      }
      if (typeof candidate !== "object") return null;
      for (const key of ["value", "detail", "target", "currentTarget"]) {
        const result = inspect(candidate[key], depth + 1);
        if (result != null) return result;
      }
      return null;
    };
    // Some game versions call onChange(event, value). Prefer the last
    // argument so an event's stale `target.value` cannot mask the new value.
    for (let index = args.length - 1; index >= 0; index--) {
      const result = inspect(args[index]);
      if (result != null) return result;
    }
    return 0;
  };
  const readSliderRangeValue = (maximum, ...args) => {
    const raw = readSliderNumber(...args);
    // Keep the native scale slider's normalized position conversion. The
    // appearance sliders below intentionally use the raw value directly.
    return GameSlider && raw >= 0 && raw <= 1 ? raw * maximum : raw;
  };
  const readSliderDirectValue = (...args) => readSliderNumber(...args);
  const roundSliderDisplayValue = (value) => {
    const numeric = Number(value || 0);
    const step = numeric <= 1 ? 0.05 : 0.5;
    return Math.round(numeric / step) * step;
  };
  const FocusDisabled = moduleRegistry.get("game-ui/common/focus/focus-key.ts", "FOCUS_DISABLED");
  const surfaceCatalog$ = bindValue("replacementsolutions", "surfaceCatalog", "[]");
  const areaCatalog$ = bindValue("replacementsolutions", "areaCatalog", "[]");
  const roadCatalog$ = bindValue("replacementsolutions", "roadCatalog", "[]");
  const roadRulesJson$ = bindValue("replacementsolutions", "roadRulesJson", "[]");
  const roadReplacementPhase$ = bindValue("replacementsolutions", "roadReplacementPhase", "Replace");
  const roadPickerOpen$ = bindValue("replacementsolutions", "roadPickerOpen", false);
  const roadPickerContext$ = bindValue("replacementsolutions", "roadPickerContext", "{}");
  const rulesScrollY$ = bindValue("replacementsolutions", "rulesScrollY", 0);
  const roadPickerX$ = bindValue("replacementsolutions", "roadPickerX", -1);
  const roadPickerY$ = bindValue("replacementsolutions", "roadPickerY", -1);
  const roadPickerWidth$ = bindValue("replacementsolutions", "roadPickerWidth", -1);
  const roadPickerHeight$ = bindValue("replacementsolutions", "roadPickerHeight", -1);
  const roadPickerCollapsedGroups$ = bindValue("replacementsolutions", "roadPickerCollapsedGroups", "{}");
  const surfacePickerOpen$ = bindValue("replacementsolutions", "surfacePickerOpen", false);
  const surfacePickerCollapsedGroups$ = bindValue("replacementsolutions", "surfacePickerCollapsedGroups", "{}");
  const surfacePickerX$ = bindValue("replacementsolutions", "surfacePickerX", -1);
  const surfacePickerY$ = bindValue("replacementsolutions", "surfacePickerY", -1);
  const surfacePickerWidth$ = bindValue("replacementsolutions", "surfacePickerWidth", -1);
  const surfacePickerHeight$ = bindValue("replacementsolutions", "surfacePickerHeight", -1);
  const surfacePickerContext$ = bindValue("replacementsolutions", "surfacePickerContext", "");
  const dialogFontSize$ = bindValue("replacementsolutions", "dialogFontSize", 100);
  const replacementScope$ = bindValue("replacementsolutions", "replacementScope", "assets");
  const activeMainTab$ = bindValue("replacementsolutions", "activeMainTab", "surfaces");
  const alsoNewSurfaceBuildings$ = bindValue("replacementsolutions", "alsoNewSurfaceBuildings", false);
  const alsoNewIndustryAreas$ = bindValue("replacementsolutions", "alsoNewIndustryAreas", false);
  const alsoNewRoads$ = bindValue("replacementsolutions", "alsoNewRoads", false);
  const showInGameSurfacesAsTargets$ = bindValue("replacementsolutions", "showInGameSurfacesAsTargets", false);
  const showSpecialIndustrySurfacesAsTargets$ = bindValue("replacementsolutions", "showSpecialIndustrySurfacesAsTargets", false);
  const showModSurfacesAsSources$ = bindValue("replacementsolutions", "showModSurfacesAsSources", false);
  const showRevertAllButton$ = bindValue("replacementsolutions", "showRevertAllButton", false);
  const showSurfaceBaseColorSettings$ = bindValue("replacementsolutions", "showSurfaceBaseColorSettings", false);
  const rulesJson$ = bindValue("replacementsolutions", "rulesJson", "[]");
  const areaRulesJson$ = bindValue("replacementsolutions", "areaRulesJson", "[]");
  const surfaceScalesJson$ = bindValue("replacementsolutions", "surfaceScalesJson", "{}");
  const surfaceEdgeFadesJson$ = bindValue("replacementsolutions", "surfaceEdgeFadesJson", "{}");
  const surfaceEdgeFadeEndsJson$ = bindValue("replacementsolutions", "surfaceEdgeFadeEndsJson", "{}");
  const surfaceEdgeNoisesJson$ = bindValue("replacementsolutions", "surfaceEdgeNoisesJson", "{}");
  const surfaceEdgeNoiseScalesJson$ = bindValue("replacementsolutions", "surfaceEdgeNoiseScalesJson", "{}");
  const surfaceBaseColorsJson$ = bindValue("replacementsolutions", "surfaceBaseColorsJson", "{}");
  const surfaceScaleEditorOpen$ = bindValue("replacementsolutions", "surfaceScaleEditorOpen", false);
  const surfaceScaleSurfaceId$ = bindValue("replacementsolutions", "surfaceScaleSurfaceId", "");
  const surfaceScaleSurfaceName$ = bindValue("replacementsolutions", "surfaceScaleSurfaceName", "");
  const surfaceScaleHundredths$ = bindValue("replacementsolutions", "surfaceScaleHundredths", 100);
  const surfaceScaleDefault$ = bindValue("replacementsolutions", "surfaceScaleDefault", 1);
  const surfaceEdgeFadePercent$ = bindValue("replacementsolutions", "surfaceEdgeFadePercent", 0);
  const surfaceEdgeFadeEndPercent$ = bindValue("replacementsolutions", "surfaceEdgeFadeEndPercent", 0);
  const surfaceEdgeNoisePercent$ = bindValue("replacementsolutions", "surfaceEdgeNoisePercent", 0);
  const surfaceEdgeNoiseScale$ = bindValue("replacementsolutions", "surfaceEdgeNoiseScale", 0.2);
  const surfaceEdgeFadeDefault$ = bindValue("replacementsolutions", "surfaceEdgeFadeDefault", 0);
  const surfaceEdgeNoiseDefault$ = bindValue("replacementsolutions", "surfaceEdgeNoiseDefault", 0);
  const surfaceEdgeNoiseScaleDefault$ = bindValue("replacementsolutions", "surfaceEdgeNoiseScaleDefault", 0.2);
  const surfaceBaseColorHue$ = bindValue("replacementsolutions", "surfaceBaseColorHue", 0);
  const surfaceBaseColorSaturation$ = bindValue("replacementsolutions", "surfaceBaseColorSaturation", 0);
  const surfaceBaseColorBrightness$ = bindValue("replacementsolutions", "surfaceBaseColorBrightness", 1);
  const surfaceBaseColorAlpha$ = bindValue("replacementsolutions", "surfaceBaseColorAlpha", 1);
  const surfaceScaleRevertVersion$ = bindValue("replacementsolutions", "surfaceScaleRevertVersion", 0);
  const surfaceScaleEditorX$ = bindValue("replacementsolutions", "surfaceScaleEditorX", -1);
  const surfaceScaleEditorY$ = bindValue("replacementsolutions", "surfaceScaleEditorY", -1);
  const surfaceScaleEditorOrigin$ = bindValue("replacementsolutions", "surfaceScaleEditorOrigin", "picker");

  const GameSurfaceMenuContextMenuBridge = () => {
    const catalogJson = useValue(surfaceCatalog$);
    React.useEffect(() => {
      let catalog;
      try {
        catalog = JSON.parse(catalogJson || "[]");
      } catch (error) {
        /* console.error("[ReplacementSolutions] Could not read surface catalog for game-menu context clicks", error); */
        return undefined;
      }

      const itemClass = (gameItemGridClasses.item || "").split(/\s+/).find(Boolean);
      const thumbnailClass = (gameItemGridClasses.thumbnail || "").split(/\s+/).find(Boolean);
      if (!itemClass || !thumbnailClass || !Array.isArray(catalog) || catalog.length === 0) return undefined;

      const normalizeMenuIcon = (value) => {
        const raw = String(value || "").trim();
        if (raw.startsWith("data:")) return raw;
        const normalized = raw.replace(/\\/g, "/").toLowerCase();
        const mediaIndex = normalized.lastIndexOf("media/");
        return mediaIndex >= 0 ? normalized.slice(mediaIndex) : normalized;
      };
      const byMenuIcon = new Map();
      const byEntity = new Map();
      const byPrefabName = new Map();
      for (const surface of catalog) {
        byEntity.set(`${surface.entityIndex}:${surface.entityVersion}`, surface);
        const prefabName = String(surface.id || "").replace(/^SurfacePrefab:/, "");
        if (prefabName) {
          const matches = byPrefabName.get(prefabName) || [];
          matches.push(surface);
          byPrefabName.set(prefabName, matches);
        }
        for (const icon of new Set([surface.menuIcon, surface.thumbnail].filter(Boolean))) {
          const key = normalizeMenuIcon(icon);
          const entries = byMenuIcon.get(key) || [];
          entries.push(surface);
          byMenuIcon.set(key, entries);
        }
      }
      const getTileLabels = (tile) => {
        const labels = new Set();
        const add = (value) => {
          const label = String(value || "").trim().replace(/\s+/g, " ").toLocaleLowerCase();
          if (label) labels.add(label);
        };
        add(tile.innerText);
        for (const element of [tile, ...tile.querySelectorAll("[title], [aria-label], img[alt]")]) {
          add(element.getAttribute("title"));
          add(element.getAttribute("aria-label"));
          add(element.getAttribute("alt"));
        }
        return labels;
      };

      let lastHandledTile = null;
      let lastHandledTime = 0;
      const onContextMenu = (event) => {
        if (event.type === "mousedown" && event.button !== 2) return;
        const target = event.target instanceof Element ? event.target : null;
        const tile = target?.closest(`.${itemClass}`);
        if (!tile) return;
        if (event.type === "contextmenu" && tile === lastHandledTile && Date.now() - lastHandledTime < 2000) {
          event.preventDefault();
          event.stopPropagation();
          return;
        }
        // The clicked menu item identifies its prefab even when different items share an icon.
        const fiberKey = Object.keys(tile).find((key) => key.startsWith("__reactFiber$"));
        let fiber = fiberKey ? tile[fiberKey] : null;
        let item = null;
        while (fiber && !item) {
          item = fiber.memoizedProps?.item || fiber.pendingProps?.item;
          fiber = fiber.return;
        }
        const entity = item?.entity;
        const entityIndex = entity?.index ?? entity?.Index;
        const entityVersion = entity?.version ?? entity?.Version;
        let exact = entityIndex != null && entityVersion != null
          ? byEntity.get(`${entityIndex}:${entityVersion}`) : null;
        if (!exact && typeof item?.name === "string") {
          const matches = byPrefabName.get(item.name) || [];
          if (matches.length === 1) exact = matches[0];
        }
        if (entityIndex != null && entityVersion != null && !exact) {
          /* console.warn("[ReplacementSolutions] Menu item absent from surface catalog", JSON.stringify({ entity, name: item?.name, iconMatches: (byMenuIcon.get(normalizeMenuIcon(tile.querySelector(`img.${thumbnailClass}`)?.getAttribute("src"))) || []).map((surface) => ({ id: surface.id, name: surface.name, group: surface.group })) })); */
        }
        const image = tile.querySelector(`img.${thumbnailClass}`);
        const icon = normalizeMenuIcon(image?.getAttribute("src") || image?.currentSrc);
        let candidates = entityIndex != null && entityVersion != null
          ? (exact ? [exact] : []) : byMenuIcon.get(icon);
        if (!candidates || candidates.length === 0) return;
        if (candidates.length > 1) {
          const labels = getTileLabels(tile);
          const namedMatches = candidates.filter((candidate) => {
            const names = [candidate.name, candidate.menuName].filter(Boolean)
              .map((name) => String(name).trim().replace(/\s+/g, " ").toLocaleLowerCase());
            return names.some((name) => labels.has(name) || [...labels].some((label) => label.includes(name)));
          });
          if (namedMatches.length !== 1) return;
          candidates = namedMatches;
        }

        const surface = candidates[0];
        lastHandledTile = tile;
        lastHandledTime = Date.now();
        event.preventDefault();
        event.stopPropagation();
        trigger("replacementsolutions", "openSurfaceScaleEditor",
          `${surface.id},${Math.round(event.clientX)},${Math.round(event.clientY)},game-menu`);
      };

      // Capture before the game's menu suppresses the browser context menu. Unmatched
      // items are left untouched; only a unique surface-icon match is intercepted.
      document.addEventListener("contextmenu", onContextMenu, true);
      document.addEventListener("mousedown", onContextMenu, true);
      return () => {
        document.removeEventListener("contextmenu", onContextMenu, true);
        document.removeEventListener("mousedown", onContextMenu, true);
      };
    }, [catalogJson]);

    return null;
  };
  const readSurfaceScales = (json) => {
    try { return JSON.parse(json || "{}"); } catch (_) { return {}; }
  };
  const scaleBadge = (hasCustomParameters) => hasCustomParameters
    ? h("span", { className: "atrScaleBadge" }, "*")
    : null;
  const readParameterMap = (json) => readSurfaceScales(json);
  const hasCustomSurfaceParameters = (surfaceId, parameters) => {
    if (!surfaceId || !parameters) return false;
    return Object.prototype.hasOwnProperty.call(parameters.scales || {}, surfaceId) ||
      Object.prototype.hasOwnProperty.call(parameters.edgeFades || {}, surfaceId) ||
      Object.prototype.hasOwnProperty.call(parameters.edgeFadeEnds || {}, surfaceId) ||
      Object.prototype.hasOwnProperty.call(parameters.edgeNoises || {}, surfaceId) ||
      Object.prototype.hasOwnProperty.call(parameters.edgeNoiseScales || {}, surfaceId) ||
      Object.prototype.hasOwnProperty.call(parameters.baseColors || {}, surfaceId);
  };
  // COUI's Scrollable keeps the root element (the one we get a ref to) at
  // overflow:hidden and scrolls an inner "content" child instead, so writing
  // scrollTop on the root does nothing. Find that inner scroller; fall back to
  // the root if COUI's markup ever changes.
  const findScrollContainer = (scrollArea) => {
    if (!scrollArea) return null;
    const candidates = scrollArea.querySelectorAll("[class*='content']");
    for (const candidate of candidates) {
      const style = window.getComputedStyle(candidate);
      const overflowY = style.overflowY;
      if ((overflowY === "auto" || overflowY === "scroll") && candidate.scrollHeight > candidate.clientHeight + 1) {
        return candidate;
      }
    }
    return scrollArea;
  };
  // COUI's scrollable does not expose scrollIntoView on the rows it renders,
  // so the offset is computed by hand from the two client rectangles, applied
  // to the inner scroller rather than to the overflow:hidden root.
  const scrollRowIntoView = (scrollArea, row) => {
    const container = findScrollContainer(scrollArea);
    if (!container || !row) return;
    const areaRect = scrollArea.getBoundingClientRect();
    const rowRect = row.getBoundingClientRect();
    const margin = 12;
    let delta = 0;
    if (rowRect.top < areaRect.top + margin) delta = rowRect.top - areaRect.top - margin;
    else if (rowRect.bottom > areaRect.bottom - margin) delta = rowRect.bottom - areaRect.bottom + margin;
    if (delta !== 0) container.scrollTop += delta;
  };
  const flashRuleRow = (row) => {
    row.classList.remove("atrRuleRowFlash");
    // Restarting the animation needs a reflow between removing and adding it.
    void row.offsetWidth;
    row.classList.add("atrRuleRowFlash");
    window.setTimeout(() => row.classList.remove("atrRuleRowFlash"), 1400);
  };
  const edgeNoiseClipPath = (percent) => {
    const strength = Math.max(0, Math.min(10, Number(percent) || 0)) / 10;
    if (strength <= 0) return "none";
    const points = [];
    const segments = 12;
    const jitter = strength * 3.2;
    const noise = (index, salt) => {
      const value = Math.sin(index * 127.1 + salt * 311.7) * 43758.5453;
      return (value - Math.floor(value)) * 2 - 1;
    };
    for (let i = 0; i <= segments; i++) points.push(`${(i / segments) * 100}% ${Math.max(0, Math.min(100, noise(i, 1) * jitter))}%`);
    for (let i = 1; i <= segments; i++) points.push(`${Math.max(0, Math.min(100, 100 + noise(i, 2) * jitter))}% ${(i / segments) * 100}%`);
    for (let i = segments - 1; i >= 0; i--) points.push(`${(i / segments) * 100}% ${Math.max(0, Math.min(100, 100 + noise(i, 3) * jitter))}%`);
    for (let i = segments - 1; i > 0; i--) points.push(`${Math.max(0, Math.min(100, noise(i, 4) * jitter))}% ${(i / segments) * 100}%`);
    return `polygon(${points.join(",")})`;
  };
  const hsbaToCss = (hue, saturation, brightness, alpha) => {
    const h = ((Number(hue) || 0) % 1 + 1) % 1;
    const s = Math.max(0, Math.min(1, Number(saturation) || 0));
    const v = Math.max(0, Math.min(1, Number(brightness) || 0));
    const i = Math.floor(h * 6);
    const f = h * 6 - i;
    const p = v * (1 - s);
    const q = v * (1 - f * s);
    const t = v * (1 - (1 - f) * s);
    const rgb = [[v, t, p], [q, v, p], [p, v, t], [p, q, v], [t, p, v], [v, p, q]][i % 6];
    return `rgba(${Math.round(rgb[0] * 255)},${Math.round(rgb[1] * 255)},${Math.round(rgb[2] * 255)},${Math.max(0, Math.min(1, Number(alpha) || 0))})`;
  };
  const makeSurfacePreviewImage = (surface, appearancePreview = null) => {
    const image = surface.tooltipThumbnail || surface.thumbnail;
    let preview = h("img", { className: "atrSurfaceTooltipImage", src: image, alt: surface.name });
    const tooltipColorOnly = appearancePreview &&
      appearancePreview.scale == null && appearancePreview.edgeFadePercent == null && appearancePreview.edgeNoisePercent == null;
    if (tooltipColorOnly) {
      if (!appearancePreview.baseColorCss) return preview;
      return h("div", { className: "atrSurfaceTooltipColorPreview" },
        h("img", { className: "atrSurfaceTooltipImage", src: image, alt: surface.name }),
        h("div", { className: "atrBaseColorOverlay", style: { backgroundColor: appearancePreview.baseColorCss } }));
    }
    if (appearancePreview) {
      const scale = Math.max(1, Math.min(50, Number(appearancePreview.scale) || 1));
      const fade = Math.max(0, Math.min(10, Number(appearancePreview.edgeFadePercent) || 0)) / 10;
      const edgeNoise = Math.max(0, Math.min(10, Number(appearancePreview.edgeNoisePercent) || 0));
      const horizontalMask = "linear-gradient(to right, transparent 0%, #000 " + fade + "%, #000 calc(100% - " + fade + "%), transparent 100%)";
      const verticalMask = "linear-gradient(to bottom, transparent 0%, #000 " + fade + "%, #000 calc(100% - " + fade + "%), transparent 100%)";
      const imageStyle = {
        transform: appearancePreview.applyScale === false ? "none" : "scale(" + scale + ")",
        clipPath: edgeNoiseClipPath(edgeNoise),
        maskImage: fade > 0 ? horizontalMask : "none",
        WebkitMaskImage: fade > 0 ? horizontalMask : "none",
      };
      const imageElement = h("img", {
            className: "atrScaleTexturePreviewImage",
            src: image,
            alt: surface.name,
            onError: (event) => {
              if (surface.thumbnail && event.currentTarget.src !== surface.thumbnail) {
                event.currentTarget.src = surface.thumbnail;
              }
            },
            style: imageStyle,
          });
      preview = appearancePreview.applyScale === false
        ? h("div", { className: "atrScaleDialogTextureImage" }, imageElement, (appearancePreview.baseColor || appearancePreview.baseColorCss) ? h("div", { className: "atrBaseColorOverlay", style: { backgroundColor: appearancePreview.baseColorCss || hsbaToCss(appearancePreview.baseColor.h, appearancePreview.baseColor.s, appearancePreview.baseColor.b, appearancePreview.baseColor.a) } }) : null)
        : h("div", { className: "atrScaleTexturePreview" }, imageElement, appearancePreview.baseColor || appearancePreview.baseColorCss ? h("div", { className: "atrBaseColorOverlay", style: { backgroundColor: appearancePreview.baseColorCss || hsbaToCss(appearancePreview.baseColor.h, appearancePreview.baseColor.s, appearancePreview.baseColor.b, appearancePreview.baseColor.a) } }) : null);
    }

    return preview;
  };

  // Shared body only: the tooltip and the scale dialog each provide their own
  // container, so this function never creates a floating Tooltip component.
  const makeSurfaceTooltipContent = (surface, includeGroup, appearancePreview = null, prefixTitle = null) => {
    return h(React.Fragment, null,
      prefixTitle ? h("strong", null, prefixTitle) : null,
      h("strong", null, surface.name),
      includeGroup ? h("span", null, surface.group || "In-game") : null,
      h("span", { className: "atrSurfaceTooltipPath" }, surface.menuPath || "In-game asset"),
      makeSurfacePreviewImage(surface, appearancePreview));
  };
  const makeSurfaceTooltip = (surface, includeGroup, scaledFontSize, appearancePreview = null, prefixTitle = null) => h("div", {
    className: "atrSurfaceTooltip",
    style: { fontSize: scaledFontSize },
  }, makeSurfaceTooltipContent(surface, includeGroup, appearancePreview, prefixTitle));
  const colorStringToCss = (value) => {
    const parts = String(value || "").split(",").map(Number);
    return parts.length === 4 && parts.every(Number.isFinite)
      ? `rgba(${Math.round(parts[0] * 255)},${Math.round(parts[1] * 255)},${Math.round(parts[2] * 255)},${Math.max(0, Math.min(1, parts[3]))})`
      : null;
  };

  const makeSurfaceScaleDetails = (surface, appearancePreview) => h("div", { className: "atrScaleSurfaceInfo" },
    makeSurfaceTooltipContent(surface, true, { ...appearancePreview, applyScale: false }));

  const RuleRow = React.memo(({ rule, ruleKind, deleteRule, setRuleEnabled, openSurfacePicker, surfaceCatalogById, areaCatalogById, surfaceParameters, scaledFontSize, rowIndex }) => {
    const scaleEditorOpen = useValue(surfaceScaleEditorOpen$);
    const lastPickerOpenAt = React.useRef(0);
    const openPickerOnce = (side) => {
      const now = Date.now();
      if (now - lastPickerOpenAt.current < 250) return;
      lastPickerOpenAt.current = now;
      openSurfacePicker(rule, side, ruleKind);
    };
    const checkbox = GameCheckbox
      ? h(GameCheckbox, { checked: rule.enabled, focusKey: FocusDisabled, className: "atrRuleCheckbox", style: { width: "38rem", height: "38rem" }, onChange: (enabled) => setRuleEnabled(rule.id, enabled) })
      : h("span", null, rule.enabled ? "✓" : "");
    const surfaces = (title, side) => {
      const sourceIsArea = ruleKind === "areas" && side === "source";
      const idsKey = side === "target" ? "targetSurfaceIds" : sourceIsArea ? "sourceAreaIds" : "sourceSurfaceIds";
      const catalogById = sourceIsArea ? areaCatalogById : surfaceCatalogById;
      const ids = rule[idsKey] || [];
      const icons = ids.map((id) => catalogById.get(id)).filter(Boolean).map((surface) => {
        const openScaleEditor = (event) => {
          if (sourceIsArea || event.button !== 2) return;
          event.preventDefault();
          event.stopPropagation();
          trigger("replacementsolutions", "openSurfaceScaleEditor", `${surface.id},${Math.round(event.clientX)},${Math.round(event.clientY)},main`);
        };
        const icon = h("img", {
          className: "atrRuleSurfaceIcon",
          src: surface.thumbnail,
          alt: surface.name,
        });
        const framedIcon = h("div", {
          className: "atrRuleSurfaceIconFrame",
          onMouseDown: openScaleEditor,
          onContextMenu: (event) => event.preventDefault(),
        }, icon, colorStringToCss(surfaceParameters.baseColors?.[surface.id]) ? h("div", { className: "atrBaseColorOverlay", style: { backgroundColor: colorStringToCss(surfaceParameters.baseColors?.[surface.id]) } }) : null, !sourceIsArea && hasCustomSurfaceParameters(surface.id, surfaceParameters) ? scaleBadge(true) : null);
        return ui.Tooltip && !scaleEditorOpen
          ? h(ui.Tooltip, { key: surface.id, tooltip: makeSurfaceTooltip(surface, true, scaledFontSize, { baseColorCss: colorStringToCss(surfaceParameters.baseColors?.[surface.id]) }), delayTime: 0, hideOnInteraction: false }, framedIcon)
          : h("span", { key: surface.id, title: `${surface.name} — ${surface.group || "In-game"}` }, framedIcon);
      });
      const editButton = createButton("Edit", () => openPickerOnce(side), {
        variant: "primary",
        title,
        className: "atrEditButton",
        fontSize: scaledFontSize,
        style: BUTTON_STYLE.standard,
      });
      return h("div", {
        className: "atrSurfaceGroup atrRuleSurfaceCell",
        onMouseDownCapture: (event) => {
          if (event.button === 0 && event.target.closest(".atrEditButton")) openPickerOnce(side);
        },
      },
      h("div", { className: "atrRuleEditCell" }, editButton),
      h("div", { className: "atrRuleTileCell" }, h("div", { className: "atrRuleSurfaceIcons" }, icons)));
    };
    const actions = h("div", { className: "atrRuleActions" },
      createButton("Replace", () => trigger("replacementsolutions", ruleKind === "areas" ? "replaceAreas" : "replaceSurfaces", String(rule.id)), {
        variant: "primary",
        title: ruleKind === "areas" ? "Replace this industry area" : "Replace rule",
        className: "atrReplaceButton",
        fontSize: scaledFontSize,
        style: BUTTON_STYLE.standard,
      }),
      createButton("×", () => deleteRule(rule.id), {
        variant: "primary",
        title: "Delete rule",
        className: "atrDeleteRuleButton",
        fontSize: scaledFontSize,
        style: BUTTON_STYLE.standard,
      }));

    return h("div", {
      className: "atrRuleRow" + (rowIndex % 2 ? " atrRuleRowAlternate" : ""),
      "data-rule-id": rule.id,
    },
    h("div", { className: "atrRuleLeftCell" }, checkbox, surfaces(ruleKind === "areas" ? "Edit source industries" : "Edit source surfaces", "source")),
    surfaces("Edit replacement surfaces", "target"),
    actions);
  });
  const dialogOpen$ = bindValue("replacementsolutions", "dialogOpen", false);
  const dialogX$ = bindValue("replacementsolutions", "dialogX", -1);
  const dialogY$ = bindValue("replacementsolutions", "dialogY", -1);
  const dialogWidth$ = bindValue("replacementsolutions", "dialogWidth", -1);
  const dialogHeight$ = bindValue("replacementsolutions", "dialogHeight", -1);
  const fountainJetDialogX$ = bindValue("replacementsolutions", "fountainJetDialogX", -1);
  const fountainJetDialogY$ = bindValue("replacementsolutions", "fountainJetDialogY", -1);
  const fountainJetDialogWidth$ = bindValue("replacementsolutions", "fountainJetDialogWidth", -1);
  const fountainJetDialogHeight$ = bindValue("replacementsolutions", "fountainJetDialogHeight", -1);
  const toolbarPickerOpen$ = bindValue("replacementsolutions", "surfacePickerOpen", false);
  const toolbarScaleEditorOpen$ = bindValue("replacementsolutions", "surfaceScaleEditorOpen", false);
  const ToolbarButton = () => {
    const open = useValue(dialogOpen$);
    const pickerOpen = useValue(toolbarPickerOpen$);
    const scaleEditorOpen = useValue(toolbarScaleEditorOpen$);
    const toggle = () => trigger("replacementsolutions", "toggleDialog");
    const props = {
      variant: "floating",
      src: "coui://replacementsolutions/images/ReplacementSolutions_Icon.svg",
      selected: open || pickerOpen || scaleEditorOpen,
      tooltipLabel: "Replacement Solutions",
      onSelect: toggle,
    };
    return ui.Button
      ? h(ui.Button, props)
      : h("button", { className: "atrToolbarFallback", onClick: toggle, title: "Replacement Solutions" }, "ATR");
  };

  const fountainJetDialogOpen$ = bindValue("replacementsolutions", "fountainJetDialogOpen", false);
  const fountainJetParametersJson$ = bindValue("replacementsolutions", "fountainJetParametersJson", "{}");
  const FountainJetToolbarButton = () => {
    const open = useValue(fountainJetDialogOpen$);
    const props = {
      variant: "floating",
      src: "coui://replacementsolutions/images/FountainJet_Icon.svg",
      selected: open,
      tooltipLabel: "Fountain jet parameters",
      onSelect: () => trigger("replacementsolutions", "toggleFountainJetDialog"),
    };
    return ui.Button
      ? h(ui.Button, props)
      : h("button", { className: "atrToolbarFallback", onClick: props.onSelect, title: props.tooltipLabel }, "F");
  };

  const FountainJetDialog = () => {
    const open = useValue(fountainJetDialogOpen$);
    const parametersJson = useValue(fountainJetParametersJson$);
    const savedX = useValue(fountainJetDialogX$);
    const savedY = useValue(fountainJetDialogY$);
    const savedWidth = useValue(fountainJetDialogWidth$);
    const savedHeight = useValue(fountainJetDialogHeight$);
    let parameters;
    try { parameters = JSON.parse(parametersJson || "{}"); } catch (error) { parameters = {}; }
    const update = (name, value) => {
      if (Number(parameters[name]) === Number(value)) return;
      const next = { ...parameters, [name]: value };
      trigger("replacementsolutions", "setFountainJetParameters", JSON.stringify(next));
    };
    const dialogRef = React.useRef(null);
    const dialogFrame = useManagedDialogFrame(open, dialogRef,
      { x: savedX, y: savedY, width: savedWidth, height: savedHeight },
      (x, y) => trigger("replacementsolutions", "setFountainJetDialogPosition", `${Math.round(x)},${Math.round(y)}`),
      (width, height) => trigger("replacementsolutions", "setFountainJetDialogSize", `${Math.round(width)},${Math.round(height)}`));
    useDialogTitleAlignment(open, dialogRef);
    const scalar = (label, name, minimum, maximum, step, digits = 2, integer = false) => {
      const value = Number(parameters[name] ?? minimum);
      const onChange = (...args) => {
        const raw = readSliderDirectValue(...args);
        update(name, integer ? Math.round(raw) : raw);
      };
      const slider = GameSlider
        ? h(GameSlider, { focusKey: FocusDisabled, value, start: minimum, end: maximum, step, onChange, className: "atrFountainSlider" })
        : h("input", { className: "atrFountainRange", type: "range", min: minimum, max: maximum, step, value, onChange: (event) => onChange(Number(event.target.value)) });
      return h("div", { key: name, "data-dialog-min-height": true, ...(name === "InitialSpeed" ? { "data-dialog-title-align": true } : {}) }, createSliderControl(label, slider, h(NumericEditBox, {
          id: `atr-fountain-${name}`,
          className: "atrFountainNumber",
          type: "number",
          min: minimum,
          max: maximum,
          step,
          value: integer ? Math.round(value) : value,
          formatValue: (number) => integer ? String(Math.round(number)) : number.toFixed(digits),
          onValueChange: (newValue) => update(name, integer ? Math.round(newValue) : newValue),
        }), "atrFountainNumberSlot"));
    };
    const vector = (title, names, values, min, max) => h("fieldset", { className: "atrFountainVector", key: title, "data-dialog-min-width": true, "data-dialog-min-height": true },
      h("legend", null, title),
      ...names.map((name, axis) => {
        const value = Number(parameters[name] ?? values[axis]);
        const change = (newValue) => update(name, Number(newValue));
        const drag = (current, delta) => Math.max(min, Math.min(max, current + 60 * delta));
        return h("div", { className: "atrFountainVectorRow", key: name },
          h("span", { className: "atrFountainAxisLabel" }, name.slice(-1)),
          GameDraggableValue
            ? h(GameDraggableValue, { value, disabled: false, className: "atrFountainDragValue", dragTransformation: drag, onChange: change }, "↔")
            : h("span", { className: "atrFountainDragFallback" }, "↔"),
          h(NumericEditBox, { className: "atrFountainVectorInput", type: "number", min, max, step: 0.01, value,
            formatValue: (number) => number.toFixed(2), onValueChange: change }));
      }));
    const controls = [
      vector("Source position", ["PositionX", "PositionY", "PositionZ"], [0, 0.65, 0], -10, 20),
      vector("Rotation", ["RotationX", "RotationY", "RotationZ"], [0, 0, 0], -180, 180),
      scalar("Initial speed", "InitialSpeed", 0, 50, 0.1),
      scalar("Initial speed spread", "InitialSpeedSpread", 0, 1, 0.01),
      scalar("Jet cone min angle", "JetConeMinAngle", 0, 90, 0.1),
      scalar("Jet cone width", "JetConeWidth", 0, 90, 0.1),
      scalar("Distance detail", "DetailDistanceSlider", 1, 3, 1, 0, true),
      scalar("Droplet size multiplier", "ParticleSize", 0.1, 5, 0.01),
      scalar("Maximum angular speed", "MaxAngularSpeed", 0, 1440, 1, 0),
      scalar("Jet density", "Density", 0, 10, 0.01),
      scalar("Droplet opacity", "DropletOpacity", 0, 1, 0.01),
      h("label", { className: "atrFountainRefractionMode", "data-dialog-min-width": true, "data-dialog-min-height": true },
        GameCheckbox
          ? h(GameCheckbox, { checked: Boolean(parameters.DropletRefractionAlphaMask), focusKey: FocusDisabled,
            className: "atrRuleCheckbox", style: { width: "38rem", height: "38rem" },
            onChange: (checked) => update("DropletRefractionAlphaMask", Boolean(checked)) })
          : h("input", { type: "checkbox", checked: Boolean(parameters.DropletRefractionAlphaMask),
            onChange: (event) => update("DropletRefractionAlphaMask", event.target.checked) }),
        h("span", null, "Use droplet alpha mask")),
      scalar("Droplet refraction strength", "DropletRefractionStrength", 0, 20, 0.01),
      scalar("Splash opacity", "SplashOpacity", 0, 1, 0.01),
      scalar("Foam opacity", "FoamOpacity", 0, 1, 0.01),
      scalar("Droplet count", "DropletCount", 0, 100, 1, 0, true),
      scalar("Momentum retention coefficient", "MomentumRetentionCoefficient", 0, 1, 0.01),
      scalar("Splash cone width", "SplashConeWidth", 0, 90, 0.1),
      scalar("Splash size / droplet size", "SplashSizeMultiplier", 0, 1, 0.01),
    ];
    const footer = h("div", { className: "atrFountainDialogFooter", "data-dialog-min-width": true, "data-dialog-footer": true },
        createButton("Log", () => trigger("replacementsolutions", "logFountainJetParameters"), { variant: "primary" }),
        createButton("Camera Distance", () => trigger("replacementsolutions", "logFountainCameraDistance"), { variant: "primary" }));
    const content = h("div", { className: "atrScaleDialogBody atrFountainDialogBody", "data-dialog-body": true }, ...controls, footer);
    const header = createDialogHeader("Fountain Water Jet", dialogFrame.beginDrag, "atrFountainDialogHeader");
    return h("div", { className: "atrFountainDialogPositioner", ref: dialogRef,
      style: dialogFrame.style,
      "aria-hidden": !open },
      ui.Panel
        ? h(ui.Panel, { className: "atrFountainDialogPanel", contentClassName: "atrScaleDialogPanelContent", header,
          onClose: () => trigger("replacementsolutions", "toggleFountainJetDialog") }, content)
        : h("section", { className: "atrFallbackPanel atrFountainDialogPanel" },
          h("header", { className: "atrFountainDialogFallbackHeader" }, header,
            h("button", { className: "atrCloseButton", onClick: () => trigger("replacementsolutions", "toggleFountainJetDialog"), title: "Close" }, "×")), content),
      h("div", { className: "atrFountainResizeCorner atrFountainResizeLeft", onMouseDown: (event) => dialogFrame.beginResize(event, true), title: "Drag to resize" }),
      h("div", { className: "atrFountainResizeCorner atrFountainResizeRight", onMouseDown: (event) => dialogFrame.beginResize(event), title: "Drag to resize" }));
  };

  const SurfaceThumbnailPreloader = () => {
    const catalogJson = useValue(surfaceCatalog$);
    const thumbnails = React.useMemo(() => {
      try {
        return JSON.parse(catalogJson || "[]")
          .flatMap((surface) => [surface.thumbnail, surface.tooltipThumbnail])
          .filter((src) => src && !src.startsWith("thumbnail://"));
      } catch (error) {
        /* console.error("[ReplacementSolutions] Invalid surface catalog while warming thumbnails", error); */
        return [];
      }
    }, [catalogJson]);

    return h("div", { className: "atrSurfaceThumbnailPreloader", "aria-hidden": true },
      thumbnails.map((src, index) => h("img", { key: `${index}-${src}`, src, loading: "eager", alt: "" })));
  };

  const RoadRuleRow = React.memo(({ rule, deleteRule, setRuleEnabled, roadCatalogById, surfaceCatalogById, surfaceParameters, openSurfacePicker, scaledFontSize, rowIndex, vanillaRule }) => {
    // const replacementPhase = useValue(roadReplacementPhase$);
    const openRoadPicker = (side) => trigger("replacementsolutions", "openRoadPicker", JSON.stringify({
      rowId: rule.id,
      side,
      kind: "roads",
      selectionMode: "single",
      selectedIds: (rule.sourceRoadIds || []).slice(0, 1),
    }));
    const roadIcons = () => {
      const ids = (rule.sourceRoadIds || []).slice(0, 1);
      return h("div", { className: "atrSurfaceGroup atrRuleSurfaceCell" },
        h("div", { className: "atrRuleEditCell" }, createButton("Edit", () => openRoadPicker("source"), {
          variant: "primary", className: "atrEditButton", fontSize: scaledFontSize, style: BUTTON_STYLE.standard,
          title: "Edit source roads",
        })),
        h("div", { className: "atrRuleTileCell" }, h("div", { className: "atrRuleSurfaceIcons" }, ids.map((id) => {
          const road = roadCatalogById.get(id);
          return road ? h("div", { key: id, className: "atrRuleSurfaceIconFrame", title: road.name },
            h("img", { className: "atrRuleSurfaceIcon", src: road.thumbnail, alt: road.name })) : null;
        }))));
    };
    const checkbox = GameCheckbox
      ? h(GameCheckbox, { checked: rule.enabled, focusKey: FocusDisabled, className: "atrRuleCheckbox", style: { width: "38rem", height: "38rem" }, onChange: (enabled) => setRuleEnabled(rule.id, enabled) })
      : h("span", null, rule.enabled ? "✓" : "");
    const road = roadCatalogById.get((rule.sourceRoadIds || [])[0]);
    const roadTypeName = road?.roadType || road?.name || "Roads";
    let areas = [];
    try { areas = JSON.parse(road?.areasJson || "[]"); }
    catch (error) { /* console.error("[ReplacementSolutions] Invalid road area catalog", error); */ }
    const areaReplacements = rule.roadAreaReplacements || {};
    const areaTiles = areas.map((area) => {
      const replacementId = areaReplacements[area.id];
      const replacement = replacementId ? surfaceCatalogById.get(replacementId) : null;
      const src = replacement?.thumbnail || area.thumbnail || road?.thumbnail;
      const selectAreaReplacement = () => openSurfacePicker(rule, "target", "roads", "single", area.id, area.name);
      const tileContents = h("img", { src, alt: replacement?.name || area.name });
      const tile = ui.Button
        ? h(ui.Button, { variant: "flat", className: "atrRoadAreaTile", focusKey: FocusDisabled, onSelect: selectAreaReplacement, "aria-label": area.name }, tileContents)
        : h("button", { type: "button", className: "atrRoadAreaTile", onClick: selectAreaReplacement, title: area.name }, tileContents);
      const tooltip = replacement
        ? makeSurfaceTooltip(replacement, true, scaledFontSize,
          { baseColorCss: colorStringToCss(surfaceParameters?.baseColors?.[replacement.id]) }, `Road area: ${area.name}`)
        : h("div", { className: "atrSurfaceTooltip", style: { fontSize: scaledFontSize } },
          h("strong", null, `Road area: ${area.name}`),
          h("span", null, roadTypeName),
          h("img", { className: "atrSurfaceTooltipImage", src: area.tooltipThumbnail || area.thumbnail || road?.thumbnail, alt: `${area.name} — ${roadTypeName}` }));
      const tooltipTile = ui.Tooltip
        ? h(ui.Tooltip, { key: area.id, tooltip, delayTime: 0, hideOnInteraction: false }, tile)
        : h("div", { key: area.id, title: replacement ? `Road area: ${area.name} — ${replacement.name}` : `Road area: ${area.name} — ${roadTypeName}` }, tile);
      return h("div", { key: area.id, className: "atrRoadAreaSlot" }, tooltipTile,
        h("span", { className: "atrRoadAreaLabel" }, area.name));
    });
    return h("div", { className: "atrRuleRow atrRoadRuleRow" + (rowIndex % 2 ? " atrRuleRowAlternate" : ""), "data-rule-id": rule.id },
      h("div", { className: "atrRuleLeftCell" }, checkbox, roadIcons()),
      h("div", { className: "atrRoadAreaSlots" }, areaTiles),
      h("div", { className: "atrRuleActions" },
        createButton("Replace", () => trigger("replacementsolutions", "replaceRoads", String(rule.id)), {
          variant: "primary", title: "Replace roads", className: "atrReplaceButton", fontSize: scaledFontSize, style: BUTTON_STYLE.standard,
        }),
        createButton("Revert", () => trigger("replacementsolutions", "revertRoadRule", String(rule.id)), {
          variant: "primary", title: "Revert roads changed by this rule", className: "atrRevertRuleButton", fontSize: scaledFontSize, style: BUTTON_STYLE.standard,
        }),
        createButton("Vanilla", () => vanillaRule(rule.id), {
          variant: "primary", title: "Reset this rule's textures to the game defaults", className: "atrVanillaButton", fontSize: scaledFontSize, style: BUTTON_STYLE.standard,
        }),
        createButton("×", () => deleteRule(rule.id), {
          variant: "primary", title: "Delete rule", className: "atrDeleteRuleButton", fontSize: scaledFontSize, style: BUTTON_STYLE.standard,
        })));
  });

  const SurfacePicker = () => {
    const surfaceOpen = useValue(surfacePickerOpen$);
    const roadsOpen = useValue(roadPickerOpen$);
    const open = surfaceOpen || roadsOpen;
    const isRoadPicker = roadsOpen;
    const scaleEditorOpen = useValue(surfaceScaleEditorOpen$);
    const scaleEditorOrigin = useValue(surfaceScaleEditorOrigin$);
    const surfaceParameters = {
      scales: readParameterMap(useValue(surfaceScalesJson$)),
      edgeFades: readParameterMap(useValue(surfaceEdgeFadesJson$)),
      edgeFadeEnds: readParameterMap(useValue(surfaceEdgeFadeEndsJson$)),
      edgeNoises: readParameterMap(useValue(surfaceEdgeNoisesJson$)),
      edgeNoiseScales: readParameterMap(useValue(surfaceEdgeNoiseScalesJson$)),
      baseColors: readParameterMap(useValue(surfaceBaseColorsJson$)),
    };
    const surfaceCollapsedGroupsJson = useValue(surfacePickerCollapsedGroups$);
    const surfaceX = useValue(surfacePickerX$);
    const surfaceY = useValue(surfacePickerY$);
    const surfaceWidth = useValue(surfacePickerWidth$);
    const surfaceHeight = useValue(surfacePickerHeight$);
    const roadX = useValue(roadPickerX$);
    const roadY = useValue(roadPickerY$);
    const roadWidth = useValue(roadPickerWidth$);
    const roadHeight = useValue(roadPickerHeight$);
    // Only the surface picker has collapsible groups: the road type picker is a
    // flat grid, so its collapsed state always comes from the surface picker
    // settings (ReplacementSolutions.coc).
    const collapsedGroupsJson = surfaceCollapsedGroupsJson;
    const savedX = isRoadPicker ? roadX : surfaceX;
    const savedY = isRoadPicker ? roadY : surfaceY;
    const savedWidth = isRoadPicker ? roadWidth : surfaceWidth;
    const savedHeight = isRoadPicker ? roadHeight : surfaceHeight;
    const fontSize = useValue(dialogFontSize$);
    const showInGameSurfacesAsTargets = useValue(showInGameSurfacesAsTargets$);
    const showSpecialIndustrySurfacesAsTargets = useValue(showSpecialIndustrySurfacesAsTargets$);
    const showModSurfacesAsSources = useValue(showModSurfacesAsSources$);
    const catalogJson = useValue(surfaceCatalog$);
    const roadCatalogJson = useValue(roadCatalog$);
    const areaCatalogJson = useValue(areaCatalog$);
    const surfaceContextJson = useValue(surfacePickerContext$);
    const roadContextJson = useValue(roadPickerContext$);
    const contextJson = isRoadPicker ? roadContextJson : surfaceContextJson;
    const rulesJson = useValue(rulesJson$);
    const areaRulesJson = useValue(areaRulesJson$);
    const roadsRulesJson = useValue(roadRulesJson$);
    const [selectedIds, setSelectedIds] = React.useState(() => new Set());
    const [collapsedGroups, setCollapsedGroups] = React.useState({});
    // Set once the player toggles a group themselves, so the value echoed back
    // by the save trigger cannot overwrite the state they just changed.
    const groupsToggledByPlayer = React.useRef(false);
    const [filterText, setFilterText] = React.useState("");
    const lastSelection = React.useRef(null);
    const pendingShiftClick = React.useRef(false);
    const [dragPosition, setDragPosition] = React.useState(null);
    const [size, setSize] = React.useState(null);
    const dialogRef = React.useRef(null);
    useDialogTitleAlignment(open && !(scaleEditorOpen && (scaleEditorOrigin === "picker" || scaleEditorOrigin === "game-menu")), dialogRef);
    const catalog = React.useMemo(() => {
      try {
        return JSON.parse(catalogJson || "[]");
      } catch (error) {
        /* console.error("[ReplacementSolutions] Invalid surface catalog", error); */
        return [];
      }
    }, [catalogJson]);
    const roadCatalog = React.useMemo(() => {
      try { return JSON.parse(roadCatalogJson || "[]"); }
      catch (error) { /* console.error("[ReplacementSolutions] Invalid road catalog", error); */; return []; }
    }, [roadCatalogJson]);
    const areaCatalog = React.useMemo(() => {
      try {
        return JSON.parse(areaCatalogJson || "[]");
      } catch (error) {
        /* console.error("[ReplacementSolutions] Invalid special industry catalog", error); */
        return [];
      }
    }, [areaCatalogJson]);
    const pickerContext = React.useMemo(() => {
      try {
        return JSON.parse(contextJson || "{}");
      } catch (error) {
        /* console.error("[ReplacementSolutions] Invalid surface picker context", error); */
        return {};
      }
    }, [contextJson]);
    const targetPicker = pickerContext.side === "target";
    const pickerCatalog = React.useMemo(() => {
      if (isRoadPicker && pickerContext.side === "source") return roadCatalog;
      if (pickerContext.kind === "areas" && !targetPicker) return areaCatalog;
      if (targetPicker) {
        return catalog.filter((surface) => {
          if (surface.sourceOnly === true || surface.sourceOnly === "True") return false;
          if (surface.customTexture === true || surface.customTexture === "True") return true;
          const groupName = surface.group || "In-game asset";
          if (groupName === "In-game" && !showInGameSurfacesAsTargets) return selectedIds.has(surface.id);
          if (groupName === "Special Industries" && !showSpecialIndustrySurfacesAsTargets) return selectedIds.has(surface.id);
          return true;
        });
      }

      if (!showModSurfacesAsSources) {
        return catalog.filter((surface) =>
          (surface.isMod !== true && surface.isMod !== "True") || selectedIds.has(surface.id));
      }
      return catalog;
    }, [catalog, roadCatalog, areaCatalog, isRoadPicker, pickerContext.kind, pickerContext.side, targetPicker, showInGameSurfacesAsTargets, showSpecialIndustrySurfacesAsTargets, showModSurfacesAsSources, selectedIds]);
    const groups = React.useMemo(() => {
      const grouped = new Map();
      pickerCatalog.forEach((surface) => {
        const query = filterText.trim().toLocaleLowerCase();
        if (query) {
          const searchableText = [surface.name, surface.group, surface.menuPath]
            .filter(Boolean)
            .join(" ")
            .toLocaleLowerCase();
          if (!searchableText.includes(query)) return;
        }
        const name = surface.group || "In-game asset";
        if (!grouped.has(name)) grouped.set(name, []);
        grouped.get(name).push(surface);
      });
      const orderedGroups = Array.from(grouped, ([name, surfaces]) => ({ name, surfaces }));
      if (pickerContext.kind === "areas" && !targetPicker) return orderedGroups;
      return orderedGroups.sort((first, second) => {
          const priority = (name) => name === "In-game" ? 0 : name === "Special Industries" ? 1 : 2;
          const order = priority(first.name) - priority(second.name);
          return order || first.name.localeCompare(second.name, undefined, { sensitivity: "base" });
        });
    }, [pickerCatalog, pickerContext.kind, targetPicker, filterText]);
    React.useEffect(() => {
      if (!open) {
        groupsToggledByPlayer.current = false;
        return;
      }
      // Keep selections that are currently filtered out. They remain part of the rule
      // and can be removed later by enabling their category in mod settings.
      setSelectedIds(new Set(pickerContext.selectedIds || []));
      groupsToggledByPlayer.current = false;
      lastSelection.current = null;
    }, [open, contextJson, pickerContext]);
    React.useEffect(() => {
      if (!open) return;
      // The collapsed groups live in the mod settings file
      // (ReplacementSolutions.coc). Load them when the dialog opens, and keep
      // loading them until the player toggles a group, so a value arriving
      // just after the dialog is shown is not missed.
      if (groupsToggledByPlayer.current) return;
      try {
        setCollapsedGroups(JSON.parse(collapsedGroupsJson || "{}"));
      } catch (error) {
        /* console.error("[ReplacementSolutions] Invalid collapsed groups state", error); */;
        setCollapsedGroups({});
      }
    }, [open, collapsedGroupsJson]);
    // When the picker closes, dismiss any tooltip still showing for the tile
    // that was hovered. The picker stays mounted (display:none), so COUI keeps
    // the tooltip until the pointer moves; a synthetic pointer move clears it.
    React.useEffect(() => {
      if (open) return;
      const dismiss = () => {
        try {
          document.dispatchEvent(new MouseEvent("mousemove", { bubbles: true }));
          window.dispatchEvent(new MouseEvent("mousemove", { bubbles: true }));
        } catch (error) {
          /* console.error("[ReplacementSolutions] Failed to dismiss lingering tooltip", error); */
        }
      };
      const frame = window.requestAnimationFrame(dismiss);
      const timer = window.setTimeout(dismiss, 60);
      return () => {
        window.cancelAnimationFrame(frame);
        window.clearTimeout(timer);
      };
    }, [open]);

    const initialWidth = savedWidth < 0 ? Math.round(window.innerWidth * 0.5) : savedWidth;
    const defaultTopMargin = Math.round(window.innerHeight * 0.05);
    const defaultBottomMargin = Math.round(window.innerHeight * 0.15);
    const initialHeight = savedHeight < 0
      ? window.innerHeight - defaultTopMargin - defaultBottomMargin
      : savedHeight;
    const initialX = savedX < 0 ? 0 : savedX;
    const initialY = savedY < 0 ? defaultTopMargin : savedY;
    const position = dragPosition || { x: initialX, y: initialY };
    const dimensions = size || { width: initialWidth, height: initialHeight };

    const beginDrag = (event) => {
      if (event.button !== 0 || event.target.closest("button")) return;
      const rect = dialogRef.current.getBoundingClientRect();
      const startX = event.clientX;
      const startY = event.clientY;
      const move = (e) => setDragPosition({ x: rect.left + e.clientX - startX, y: rect.top + e.clientY - startY });
      const end = (e) => {
        window.removeEventListener("mousemove", move);
        window.removeEventListener("mouseup", end);
        const x = Math.max(0, Math.round(rect.left + e.clientX - startX));
        const y = Math.max(0, Math.round(rect.top + e.clientY - startY));
        setDragPosition({ x, y });
        trigger("replacementsolutions", isRoadPicker ? "setRoadPickerPosition" : "setSurfacePickerPosition", x + "," + y);
      };
      window.addEventListener("mousemove", move);
      window.addEventListener("mouseup", end);
    };

    const beginResize = (event, fromLeft = false) => {
      event.preventDefault();
      event.stopPropagation();
      const startX = event.clientX;
      const startY = event.clientY;
      const startWidth = dimensions.width;
      const startHeight = dimensions.height;
      const startLeft = position.x;
      const horizontalDelta = (e) => (e.clientX - startX) * (fromLeft ? -1 : 1);
      const move = (e) => {
        const width = Math.max(520, startWidth + horizontalDelta(e));
        setSize({ width, height: Math.max(360, startHeight + e.clientY - startY) });
        if (fromLeft) setDragPosition((current) => ({ ...(current || position), x: startLeft + startWidth - width }));
      };
      const end = (e) => {
        window.removeEventListener("mousemove", move);
        window.removeEventListener("mouseup", end);
        const width = Math.max(520, Math.min(1800, Math.round(startWidth + horizontalDelta(e))));
        const height = Math.max(360, Math.min(1300, Math.round(startHeight + e.clientY - startY)));
        setSize({ width, height });
        if (fromLeft) {
          const x = Math.max(0, Math.round(startLeft + startWidth - width));
          setDragPosition((current) => ({ ...(current || position), x }));
          trigger("replacementsolutions", isRoadPicker ? "setRoadPickerPosition" : "setSurfacePickerPosition", x + "," + position.y);
        }
        trigger("replacementsolutions", isRoadPicker ? "setRoadPickerSize" : "setSurfacePickerSize", width + "," + height);
      };
      window.addEventListener("mousemove", move);
      window.addEventListener("mouseup", end);
    };

    const scaledFontSize = Math.round(13 * fontSize) / 100 + "rem";
    const spacingScale = fontSize / 100;
    const button = (label, onSelect, variant = "flat", className, style = BUTTON_STYLE.standard) => {
      const options = { className, fontSize: scaledFontSize, style, scale: spacingScale };
      return variant === "primary"
        ? createButton(label, onSelect, { ...options, variant })
        : createTintedPrimaryButton(label, onSelect, options);
    };
    const closePicker = () => trigger("replacementsolutions", isRoadPicker ? "closeRoadPicker" : "closeSurfacePicker");
    const singleSelection = pickerContext.selectionMode === "single";
    // The road type picker and the road area texture picker confirm on click:
    // choosing an entry applies it immediately and closes the dialog.
    const pickOnTileClick = isRoadPicker
      || (pickerContext.kind === "roads" && pickerContext.side === "target" && !!pickerContext.areaId);
    const cancelPicker = () => {
      // A rule created just now is dropped again when the player cancels the
      // picker that opened for it, instead of being kept with an empty source.
      if (pickerContext.pendingRuleId != null) {
        const kind = pickerContext.kind;
        const json = kind === "roads" ? roadsRulesJson : (kind === "areas" ? areaRulesJson : rulesJson);
        const saveTrigger = kind === "roads" ? "saveRoadRules" : (kind === "areas" ? "saveAreaRules" : "saveRules");
        try {
          const rules = JSON.parse(json || "[]");
          trigger("replacementsolutions", saveTrigger, JSON.stringify(
            rules.filter((rule) => String(rule.id) !== String(pickerContext.pendingRuleId))));
        } catch (error) {
          /* console.error("[ReplacementSolutions] Failed to cancel pending rule", error); */
        }
      }
      closePicker();
    };
    const applySelection = (explicitSelection) => {
      const selectedIdsArray = explicitSelection instanceof Set
        ? Array.from(explicitSelection)
        : Array.from(selectedIds);
      const isRoadRulesContext = pickerContext.kind === "roads";
      if (isRoadRulesContext && pickerContext.side === "target" && pickerContext.areaId) {
        try {
          const rules = JSON.parse(roadsRulesJson || "[]");
          const updatedRules = rules.map((rule) => {
            if (String(rule.id) !== String(pickerContext.rowId)) return rule;
            const replacements = { ...(rule.roadAreaReplacements || {}) };
            if (selectedIdsArray.length) replacements[pickerContext.areaId] = selectedIdsArray[0];
            else delete replacements[pickerContext.areaId];
            return { ...rule, roadAreaReplacements: replacements };
          });
          trigger("replacementsolutions", "saveRoadRules", JSON.stringify(updatedRules));
        } catch (error) {
          /* console.error("[ReplacementSolutions] Failed to apply road area surface selection", error); */
        }
        closePicker();
        return;
      }
      const sideProperty = pickerContext.side === "target"
        ? "targetSurfaceIds"
        : isRoadRulesContext ? "sourceRoadIds" : pickerContext.kind === "areas" ? "sourceAreaIds" : "sourceSurfaceIds";
      const sourceJson = isRoadRulesContext ? roadsRulesJson : pickerContext.kind === "areas" ? areaRulesJson : rulesJson;
      try {
        const rules = JSON.parse(sourceJson || "[]");
        const updatedRules = rules.map((rule) => String(rule.id) === String(pickerContext.rowId)
          ? { ...rule, [sideProperty]: selectedIdsArray }
          : rule);
        const saveTrigger = isRoadRulesContext ? "saveRoadRules" : pickerContext.kind === "areas" ? "saveAreaRules" : "saveRules";
        trigger("replacementsolutions", saveTrigger, JSON.stringify(updatedRules));
      } catch (error) {
        /* console.error("[ReplacementSolutions] Failed to apply picker selection", error); */;
      }
      closePicker();
    };
    const selectSurface = (group, index, surface, shiftKey) => {
      if (singleSelection) {
        const shouldSelect = !selectedIds.has(surface.id);
        setSelectedIds(shouldSelect ? new Set([surface.id]) : new Set());
        lastSelection.current = { groupName: group.name, index, select: shouldSelect };
        return;
      }
      const anchor = lastSelection.current;
      if (shiftKey && anchor?.groupName === group.name) {
        const start = Math.min(anchor.index, index);
        const end = Math.max(anchor.index, index);
        setSelectedIds((current) => {
          const next = new Set(current);
          for (let i = start; i <= end; i++) {
            if (anchor.select) next.add(group.surfaces[i].id);
            else next.delete(group.surfaces[i].id);
          }
          return next;
        });
        return;
      }

      const shouldSelect = !selectedIds.has(surface.id);
      lastSelection.current = { groupName: group.name, index, select: shouldSelect };
      setSelectedIds((current) => {
        const next = new Set(current);
        if (shouldSelect) next.add(surface.id);
        else next.delete(surface.id);
        return next;
      });
    };
    const selectGroup = (group, shouldSelect) => {
      setSelectedIds((current) => {
        const next = new Set(current);
        group.surfaces.forEach((surface) => shouldSelect ? next.add(surface.id) : next.delete(surface.id));
        return next;
      });
      if (group.surfaces.length) {
        lastSelection.current = { groupName: group.name, index: group.surfaces.length - 1, select: shouldSelect };
      } else if (lastSelection.current?.groupName === group.name) {
        lastSelection.current = null;
      }
    };
    const setAllGroupsCollapsed = (collapsed) => {
      const next = {};
      groups.forEach((group) => { next[group.name] = collapsed; });
      groupsToggledByPlayer.current = true;
      setCollapsedGroups(next);
      trigger("replacementsolutions", "saveSurfacePickerCollapsedGroups", JSON.stringify(next));
    };
    const renderTile = (group, surface, index) => {
      const selected = selectedIds.has(surface.id);
      const roadAreaTooltipTitle = !isRoadPicker && pickerContext.kind === "roads" &&
        pickerContext.side === "target" && pickerContext.areaId
        ? `Road area: ${pickerContext.areaName || pickerContext.areaId}`
        : null;
      const tooltip = isRoadPicker
        ? h("div", { className: "atrSurfaceTooltip" }, h("strong", null, surface.name))
        : makeSurfaceTooltip(surface, false, scaledFontSize,
          { baseColorCss: colorStringToCss(surfaceParameters.baseColors?.[surface.id]) }, roadAreaTooltipTitle);
      const tileContents = h(React.Fragment, null,
        h("img", { src: surface.thumbnail, alt: surface.name }),
        !isRoadPicker && colorStringToCss(surfaceParameters.baseColors?.[surface.id]) ? h("div", { className: "atrBaseColorOverlay", style: { backgroundColor: colorStringToCss(surfaceParameters.baseColors?.[surface.id]) } }) : null,
        !isRoadPicker && hasCustomSurfaceParameters(surface.id, surfaceParameters) ? scaleBadge(true) : null);
      const handleScale = (event) => {
        if (isRoadPicker) return;
        event.preventDefault();
        event.stopPropagation();
        trigger("replacementsolutions", "openSurfaceScaleEditor", `${surface.id},${Math.round(event.clientX)},${Math.round(event.clientY)},picker`);
      };
      const handleTileMouseDown = (event) => {
        if (event.button === 2) {
          handleScale(event);
          return;
        }
        if (event.button === 0) pendingShiftClick.current = event.shiftKey;
      };
      const suppressBrowserContextMenu = (event) => event.preventDefault();
      const handleSelect = () => {
        if (pickOnTileClick) {
          applySelection(new Set([surface.id]));
          return;
        }
        selectSurface(group, index, surface, pendingShiftClick.current);
      };
      const tileClassName = "atrSurfaceTile" + (selected ? " atrSurfaceTileSelected" : "");
      const tile = ui.Button
        ? h(ui.Button, {
          variant: "flat",
          className: tileClassName,
          focusKey: FocusDisabled,
          onMouseDown: handleTileMouseDown,
          onContextMenu: suppressBrowserContextMenu,
          onSelect: handleSelect,
          "aria-label": surface.name,
        }, tileContents)
        : h("button", {
          className: tileClassName,
          onMouseDown: handleTileMouseDown,
          onContextMenu: suppressBrowserContextMenu,
          onClick: handleSelect,
          title: surface.name,
        },
          tileContents);
      // The picker stays mounted (display:none) when closed, so the tooltip
      // wrapper must be dropped as soon as it closes; otherwise the tooltip of
      // the tile that was hovered lingers until the mouse moves again.
      return ui.Tooltip && !scaleEditorOpen && open
        ? h(ui.Tooltip, { key: surface.id, tooltip, delayTime: 0, hideOnInteraction: false }, tile)
        : h("div", { key: surface.id, title: surface.name }, tile);
    };
    const groupedSections = groups.map((group) => {
      const collapsed = !!collapsedGroups[group.name];
      const toggle = () => {
        const next = { ...collapsedGroups, [group.name]: !collapsedGroups[group.name] };
        groupsToggledByPlayer.current = true;
        setCollapsedGroups(next);
        trigger("replacementsolutions", "saveSurfacePickerCollapsedGroups", JSON.stringify(next));
      };
      const groupToggle = h("div", {
        className: "atrPickerGroupToggle",
        onClick: toggle,
      },
        h("span", { className: "atrPickerGroupArrow", "aria-hidden": true }, collapsed ? "▲" : "▼"),
        h("strong", null, group.name),
        h("span", { className: "atrPickerGroupCount" }, String(group.surfaces.length)));
      const groupButtons = singleSelection ? null : h("div", { className: "atrPickerGroupActions" },
        button("Select all", () => selectGroup(group, true), "flat"),
        button("Deselect all", () => selectGroup(group, false), "flat"));
      const header = h("div", { className: "atrPickerGroupHeader" }, groupToggle, groupButtons);
      return h("section", { key: group.name, className: "atrPickerGroupSection" },
        header,
        collapsed ? null : h("div", { className: "atrSurfaceGrid" }, group.surfaces.map((surface, index) => renderTile(group, surface, index))));
    });
    // The special industry picker is a flat list too: no groups, no
    // expand/collapse controls (multi-select stays, so Deselect all remains).
    const isAreaSourcePicker = pickerContext.kind === "areas" && pickerContext.side === "source";
    const sections = (isRoadPicker || isAreaSourcePicker)
      ? h("div", { className: "atrSurfaceGrid atrRoadPickerFlatGrid" },
        groups.flatMap((group) => group.surfaces.map((surface, index) => renderTile(group, surface, index))))
      : groupedSections;

    const style = {
      left: Math.max(0, Math.min(position.x, window.innerWidth - 100)) + "px",
      top: Math.max(0, Math.min(position.y, window.innerHeight - 80)) + "px",
      width: dimensions.width + "px",
      height: dimensions.height + "px",
    };
    // The road type picker has no groups and no deselect: clicking a road applies
    // it and closes the dialog, so the whole top control row is hidden there.
    const groupControls = isRoadPicker ? null : h("div", {
      className: "atrPickerGlobalActions",
      style: { gap: `${8 * spacingScale}rem` },
    },
    isAreaSourcePicker ? null : button("Expand all", () => setAllGroupsCollapsed(false), "flat", "atrPickerGlobalButton", BUTTON_STYLE.pickerGlobal),
    isAreaSourcePicker ? null : button("Collapse all", () => setAllGroupsCollapsed(true), "flat", "atrPickerGlobalButton", BUTTON_STYLE.pickerGlobal),
    button(singleSelection ? "Deselect" : "Deselect all", () => {
      if (singleSelection) {
        setSelectedIds(new Set());
        lastSelection.current = null;
        // In the road area texture picker, deselecting means the default texture:
        // apply the empty selection and close the dialog right away.
        if (pickOnTileClick) applySelection(new Set());
        return;
      }
      setSelectedIds((current) => {
        const next = new Set(current);
        pickerCatalog.forEach((surface) => next.delete(surface.id));
        return next;
      });
      lastSelection.current = null;
    }, "flat", "atrPickerGlobalButton", BUTTON_STYLE.pickerGlobal));
    const filterControl = h("div", { className: "atrPickerFilter" },
      h("input", {
        className: "atrPickerFilterInput",
        "data-dialog-title-align": true,
        type: "text",
        value: filterText,
        placeholder: "Filter surfaces…",
        "aria-label": "Filter surfaces",
        onChange: (event) => setFilterText(event.currentTarget.value),
      }),
      h("button", {
        className: "atrPickerFilterClear",
        type: "button",
        title: "Clear filter",
        "aria-label": "Clear filter",
        onClick: () => setFilterText(""),
      }, "×"));
    const footer = h("div", { className: "atrPickerFooter" },
      button("Apply", () => applySelection(), "primary"),
      button("Cancel", cancelPicker, "flat"));
    const body = h("div", { className: "atrPickerBody", style: { fontSize: scaledFontSize } },
      groupControls,
      filterControl,
      groups.length === 0
        ? h("div", { className: "atrPickerEmpty" }, isRoadPicker ? "No roads found." : pickerContext.kind === "areas" && pickerContext.side === "source" ? "No special industries found." : "No surfaces found.")
        : h(ui.Scrollable || "div", { className: "atrPickerScroll", vertical: true, useNewStyle: true },
          h("div", { className: "atrPickerGroups" }, sections)),
      footer);
    const resizeCorners = h(React.Fragment, null,
      h("div", { className: "atrPickerResizeCorner atrResizeLeft", onMouseDown: (event) => beginResize(event, true), title: "Drag this corner to resize" }),
      h("div", { className: "atrPickerResizeCorner atrResizeRight", onMouseDown: (event) => beginResize(event), title: "Drag this corner to resize" }));

    const hideForScaleEditor = scaleEditorOpen && (scaleEditorOrigin === "picker" || scaleEditorOrigin === "game-menu");
    return h("div", { className: "atrDialogPositioner atrPickerPositioner", style: { ...style, display: open && !hideForScaleEditor ? "block" : "none" }, ref: dialogRef, "aria-hidden": !open || hideForScaleEditor },
      h(ui.Panel, {
        className: "atrPickerPanel",
        contentClassName: "atrPickerPanelContent",
      header: createDialogHeader(
        isRoadPicker ? "Select a road" : pickerContext.kind === "areas" && pickerContext.side === "source" ? "Select a special industry" : "Select a surface",
        beginDrag,
        "atrPickerHeader",
        "[data-dialog-title-align]"),
        onClose: cancelPicker,
      }, body), resizeCorners);
  };

  const Dialog = () => {
    const open = useValue(dialogOpen$);
    const scaleEditorOpen = useValue(surfaceScaleEditorOpen$);
    const scaleEditorOrigin = useValue(surfaceScaleEditorOrigin$);
    const savedX = useValue(dialogX$);
    const savedY = useValue(dialogY$);
    const savedWidth = useValue(dialogWidth$);
    const savedHeight = useValue(dialogHeight$);
    const fontSize = useValue(dialogFontSize$);
    const showRevertAllButton = useValue(showRevertAllButton$);
    const alsoNewRoads = useValue(alsoNewRoads$);
    const replacementScope = useValue(replacementScope$);
    // Both useValue calls must run on every render: with `a() || b()` the
    // second hook is skipped whenever the first is true, which changes the
    // hook count and crashes React (minified error #311).
    const surfacePickerIsOpen = useValue(surfacePickerOpen$);
    const roadPickerIsOpen = useValue(roadPickerOpen$);
    const pickerIsOpen = surfacePickerIsOpen || roadPickerIsOpen;
    const savedActiveTab = useValue(activeMainTab$);
    const savedRulesScrollY = useValue(rulesScrollY$);
    const alsoNewSurfaceBuildings = useValue(alsoNewSurfaceBuildings$);
    const alsoNewIndustryAreas = useValue(alsoNewIndustryAreas$);
    // const roadReplacementPhase = useValue(roadReplacementPhase$);
    const rulesJson = useValue(rulesJson$);
    const areaRulesJson = useValue(areaRulesJson$);
    const roadsRulesJson = useValue(roadRulesJson$);
    const roadCatalogJson = useValue(roadCatalog$);
    const catalogJson = useValue(surfaceCatalog$);
    const areaCatalogJson = useValue(areaCatalog$);
    const surfaceParameters = {
      scales: readParameterMap(useValue(surfaceScalesJson$)),
      edgeFades: readParameterMap(useValue(surfaceEdgeFadesJson$)),
      edgeFadeEnds: readParameterMap(useValue(surfaceEdgeFadeEndsJson$)),
      edgeNoises: readParameterMap(useValue(surfaceEdgeNoisesJson$)),
      edgeNoiseScales: readParameterMap(useValue(surfaceEdgeNoiseScalesJson$)),
      baseColors: readParameterMap(useValue(surfaceBaseColorsJson$)),
    };
    const dialogRef = React.useRef(null);
    useDialogTitleAlignment(open && !(scaleEditorOpen && (scaleEditorOrigin === "main" || scaleEditorOrigin === "picker" || scaleEditorOrigin === "game-menu")), dialogRef);
    const rulesScrollRef = React.useRef(null);
    const nextRuleId = React.useRef(1);
    const nextAreaRuleId = React.useRef(1);
    const rulesRef = React.useRef([]);
    const areaRulesRef = React.useRef([]);
    const [dragPosition, setDragPosition] = React.useState(null);
    const [size, setSize] = React.useState(null);
    const [rules, setRules] = React.useState([]);
    const [areaRules, setAreaRules] = React.useState([]);
    const [roadRules, setRoadRules] = React.useState([]);
    const [collapsedRoadRuleGroups, setCollapsedRoadRuleGroups] = React.useState({});
    const savedRoadGroupsJson = useValue(roadPickerCollapsedGroups$);
    // Set once the player toggles a road rule group themselves, so the value
    // echoed back by the save trigger cannot overwrite the state they changed.
    const roadGroupsToggledByPlayer = React.useRef(false);
    const roadRulesRef = React.useRef([]);
    const [activeTab, setActiveTab] = React.useState(["areas", "roads"].includes(savedActiveTab) ? savedActiveTab : "surfaces");
    React.useEffect(() => {
      setActiveTab(["areas", "roads"].includes(savedActiveTab) ? savedActiveTab : "surfaces");
    }, [savedActiveTab]);
    // Remember the rules list scroll position: restore it when the dialog
    // opens (also after a game restart) and save it while the user scrolls.
    const savedRulesScrollYRef = React.useRef(savedRulesScrollY);
    savedRulesScrollYRef.current = savedRulesScrollY;
    React.useEffect(() => {
      if (!open) return undefined;
      const scrollArea = rulesScrollRef.current;
      if (!scrollArea) return undefined;
      // COUI renders the real scroller as an inner child, so resolve it lazily
      // for writing; scroll events do not bubble, so listen in capture phase on
      // the root to catch them from whichever inner element actually scrolls.
      let saveTimer = 0;
      let lastScrollTop = Math.max(0, savedRulesScrollYRef.current || 0);
      const saveScroll = () => {
        const source = findScrollContainer(scrollArea);
        lastScrollTop = Math.max(0, Math.round((source && source.scrollTop) || 0));
        if (saveTimer) window.clearTimeout(saveTimer);
        saveTimer = window.setTimeout(() => trigger("replacementsolutions", "setRulesScrollY", String(lastScrollTop)), 400);
      };
      const applyRestore = () => {
        const container = findScrollContainer(scrollArea);
        const target = Math.max(0, savedRulesScrollYRef.current || 0);
        if (target > 0 && container) container.scrollTop = target;
      };
      const restoreFrame = window.requestAnimationFrame(applyRestore);
      const restoreTimer = window.setTimeout(applyRestore, 250);
      scrollArea.addEventListener("scroll", saveScroll, true);
      return () => {
        window.cancelAnimationFrame(restoreFrame);
        window.clearTimeout(restoreTimer);
        scrollArea.removeEventListener("scroll", saveScroll, true);
        if (saveTimer) window.clearTimeout(saveTimer);
        if (lastScrollTop > 0) trigger("replacementsolutions", "setRulesScrollY", String(lastScrollTop));
      };
    }, [open]);
    // When the picker that opened for a freshly added rule closes, scroll the
    // rules list to that rule and flash its row so it is easy to spot. A rule
    // dropped through Cancel has no row and is simply skipped. The row's final
    // place is only known once the applied selection arrives through the
    // binding (a road rule joins the group of its road type), so retry until
    // it shows up, expanding the group first if the player had it collapsed.
    const pendingScrollRuleId = React.useRef(null);
    const pendingScrollRuleIsRoad = React.useRef(false);
    const prevPickerIsOpen = React.useRef(pickerIsOpen);
    React.useEffect(() => {
      const wasOpen = prevPickerIsOpen.current;
      prevPickerIsOpen.current = pickerIsOpen;
      if (!wasOpen || pickerIsOpen || !open) return;
      const ruleId = pendingScrollRuleId.current;
      const isRoadRule = pendingScrollRuleIsRoad.current;
      pendingScrollRuleId.current = null;
      pendingScrollRuleIsRoad.current = false;
      if (ruleId == null) return;
      const timers = [];
      // A road rule first appears under its placeholder group (its row is at a
      // provisional spot in the list); only when the picker's selection arrives
      // through the binding does it join the group of its road type. Wait until
      // the rule's group stops changing, then scroll to where it really landed.
      let lastGroupName = null;
      const attempt = (remaining) => {
        const scrollArea = rulesScrollRef.current;
        const group = roadRuleGroupsRef.current.find((entry) =>
          entry.entries.some((item) => String(item.rule.id) === String(ruleId)));
        if (group && collapsedRoadRuleGroupsRef.current[group.name]) {
          persistCollapsedRoadGroups({ ...collapsedRoadRuleGroupsRef.current, [group.name]: false });
        }
        const row = scrollArea && scrollArea.querySelector('[data-rule-id="' + ruleId + '"]');
        if (row) {
          const groupName = group ? group.name : null;
          // A road rule sits in the placeholder group until the picker's
          // selection arrives; wait for it to leave. Surface and area rules
          // never move, and a road rule also stops once its group has been the
          // same across two checks (in case the type never resolves).
          const stillPlaceholder = isRoadRule && groupName === "Unselected road type";
          if ((!stillPlaceholder && (!group || groupName === lastGroupName)) || remaining <= 0) {
            scrollRowIntoView(scrollArea, row);
            flashRuleRow(row);
            return;
          }
          lastGroupName = groupName;
        }
        if (remaining <= 0) return;
        timers.push(window.setTimeout(() => attempt(remaining - 1), 250));
      };
      attempt(14);
      return () => timers.forEach((timer) => window.clearTimeout(timer));
    }, [pickerIsOpen, open]);
    // Restore collapsed road rule groups from the settings when the dialog
    // opens, until the player toggles a group in this session.
    React.useEffect(() => {
      if (!open || roadGroupsToggledByPlayer.current) return;
      try {
        const parsed = JSON.parse(savedRoadGroupsJson || "{}");
        setCollapsedRoadRuleGroups(parsed && typeof parsed === "object" ? parsed : {});
      } catch (error) {
        /* console.error("[ReplacementSolutions] Invalid road rule groups state", error); */
      }
    }, [open, savedRoadGroupsJson]);
    const persistCollapsedRoadGroups = React.useCallback((next) => {
      roadGroupsToggledByPlayer.current = true;
      setCollapsedRoadRuleGroups(next);
      try {
        trigger("replacementsolutions", "saveRoadPickerCollapsedGroups", JSON.stringify(next));
      } catch (error) {
        /* console.error("[ReplacementSolutions] Failed to save road rule groups state", error); */
      }
    }, []);
    const catalog = React.useMemo(() => {
      try {
        return JSON.parse(catalogJson || "[]");
      } catch (error) {
        /* console.error("[ReplacementSolutions] Invalid surface catalog", error); */
        return [];
      }
    }, [catalogJson]);
    const catalogById = React.useMemo(() => new Map(catalog.map((surface) => [surface.id, surface])), [catalog]);
    const areaCatalog = React.useMemo(() => {
      try {
        return JSON.parse(areaCatalogJson || "[]");
      } catch (error) {
        /* console.error("[ReplacementSolutions] Invalid special industry catalog", error); */
        return [];
      }
    }, [areaCatalogJson]);
    const areaCatalogById = React.useMemo(() => new Map(areaCatalog.map((industry) => [industry.id, industry])), [areaCatalog]);
    const roadCatalog = React.useMemo(() => {
      try { return JSON.parse(roadCatalogJson || "[]"); }
      catch (error) { /* console.error("[ReplacementSolutions] Invalid road catalog", error); */; return []; }
    }, [roadCatalogJson]);
    const roadCatalogById = React.useMemo(() => new Map(roadCatalog.map((road) => [road.id, road])), [roadCatalog]);
    const roadRuleGroups = React.useMemo(() => {
      const grouped = new Map();
      roadRules.forEach((rule, index) => {
        const road = roadCatalogById.get((rule.sourceRoadIds || [])[0]);
        const name = road?.roadType || road?.name || "Unselected road type";
        if (!grouped.has(name)) grouped.set(name, []);
        grouped.get(name).push({ rule, index });
      });
      return Array.from(grouped, ([name, entries]) => ({ name, entries }));
    }, [roadRules, roadCatalogById]);
    // Mirrored into refs so the scroll-to-rule effect (which runs outside
    // render) can find a freshly added rule's group without re-subscribing.
    const roadRuleGroupsRef = React.useRef(roadRuleGroups);
    roadRuleGroupsRef.current = roadRuleGroups;
    const collapsedRoadRuleGroupsRef = React.useRef(collapsedRoadRuleGroups);
    collapsedRoadRuleGroupsRef.current = collapsedRoadRuleGroups;
    const setAllRoadGroupsCollapsed = (collapsed) => {
      const next = {};
      roadRuleGroups.forEach((group) => { next[group.name] = collapsed; });
      persistCollapsedRoadGroups(next);
    };
    React.useEffect(() => {
      try {
        const loaded = JSON.parse(rulesJson || "[]");
        const normalized = Array.isArray(loaded) ? loaded.map((rule, index) => ({
          id: rule.id ?? index + 1,
          enabled: rule.enabled !== false,
          sourceSurfaceIds: Array.isArray(rule.sourceSurfaceIds) ? rule.sourceSurfaceIds : [],
          targetSurfaceIds: Array.isArray(rule.targetSurfaceIds) ? rule.targetSurfaceIds : [],
        })) : [];
        rulesRef.current = normalized;
        setRules(normalized);
        const highestNumericId = normalized.reduce((highest, rule) =>
          Number.isFinite(Number(rule.id)) ? Math.max(highest, Number(rule.id)) : highest, 0);
        nextRuleId.current = Math.max(nextRuleId.current, highestNumericId + 1);
      } catch (error) {
        /* console.error("[ReplacementSolutions] Invalid saved rules", error); */;
        rulesRef.current = [];
        setRules([]);
      }
    }, [rulesJson]);
    React.useEffect(() => {
      try {
        const loaded = JSON.parse(areaRulesJson || "[]");
        const normalized = Array.isArray(loaded) ? loaded.map((rule, index) => ({
          id: rule.id ?? index + 1,
          enabled: rule.enabled !== false,
          sourceAreaIds: Array.isArray(rule.sourceAreaIds) ? rule.sourceAreaIds : [],
          targetSurfaceIds: Array.isArray(rule.targetSurfaceIds) ? rule.targetSurfaceIds : [],
        })) : [];
        areaRulesRef.current = normalized;
        setAreaRules(normalized);
        const highestNumericId = normalized.reduce((highest, rule) =>
          Number.isFinite(Number(rule.id)) ? Math.max(highest, Number(rule.id)) : highest, 0);
        nextAreaRuleId.current = Math.max(nextAreaRuleId.current, highestNumericId + 1);
      } catch (error) {
        /* console.error("[ReplacementSolutions] Invalid saved area rules", error); */
        areaRulesRef.current = [];
        setAreaRules([]);
      }
    }, [areaRulesJson]);
    React.useEffect(() => {
      try {
        const loaded = JSON.parse(roadsRulesJson || "[]");
        let migrated = false;
        const normalized = Array.isArray(loaded) ? loaded.map((rule, index) => ({
          id: rule.id ?? index + 1,
          enabled: rule.enabled !== false,
          sourceRoadIds: (Array.isArray(rule.sourceRoadIds) ? rule.sourceRoadIds : []).map((id) => {
            if (id === "RoadPrefab:Small Road") { migrated = true; return "RoadAreaSet:RoadEU"; }
            return id;
          }).slice(0, 1),
          targetSurfaceIds: Array.isArray(rule.targetSurfaceIds) ? rule.targetSurfaceIds : [],
          roadAreaReplacements: rule.roadAreaReplacements && typeof rule.roadAreaReplacements === "object" ? rule.roadAreaReplacements : {},
        })) : [];
        roadRulesRef.current = normalized;
        setRoadRules(normalized);
        if (migrated) trigger("replacementsolutions", "saveRoadRules", JSON.stringify(normalized));
        nextRuleId.current = Math.max(nextRuleId.current, normalized.reduce((highest, rule) => Number.isFinite(Number(rule.id)) ? Math.max(highest, Number(rule.id)) : highest, 0) + 1);
      } catch (error) { /* console.error("[ReplacementSolutions] Invalid saved road rules", error); */; roadRulesRef.current = []; setRoadRules([]); }
    }, [roadsRulesJson]);
    const persistRules = React.useCallback((nextRules) => {
      rulesRef.current = nextRules;
      setRules(nextRules);
      trigger("replacementsolutions", "saveRules", JSON.stringify(nextRules));
    }, []);
    const persistAreaRules = React.useCallback((nextRules) => {
      areaRulesRef.current = nextRules;
      setAreaRules(nextRules);
      trigger("replacementsolutions", "saveAreaRules", JSON.stringify(nextRules));
    }, []);
    const persistRoadRules = React.useCallback((nextRules) => {
      roadRulesRef.current = nextRules;
      setRoadRules(nextRules);
      trigger("replacementsolutions", "saveRoadRules", JSON.stringify(nextRules));
    }, []);
    const deleteRule = React.useCallback((id, kind) => {
      if (kind === "roads") {
        persistRoadRules(roadRulesRef.current.filter((item) => String(item.id) !== String(id)));
      } else if (kind === "areas") {
        persistAreaRules(areaRulesRef.current.filter((item) => String(item.id) !== String(id)));
      } else {
        persistRules(rulesRef.current.filter((item) => String(item.id) !== String(id)));
      }
    }, [persistAreaRules, persistRoadRules, persistRules]);
    const setRuleEnabled = React.useCallback((id, enabled, kind) => {
      if (kind === "roads") {
        persistRoadRules(roadRulesRef.current.map((item) => String(item.id) === String(id) ? { ...item, enabled } : item));
      } else if (kind === "areas") {
        persistAreaRules(areaRulesRef.current.map((item) => String(item.id) === String(id) ? { ...item, enabled } : item));
      } else {
        persistRules(rulesRef.current.map((item) => String(item.id) === String(id) ? { ...item, enabled } : item));
      }
    }, [persistAreaRules, persistRoadRules, persistRules]);
    const vanillaRoadRule = React.useCallback((id) => {
      // Reset the rule's area textures to the game defaults and restore the
      // roads it had changed, so vanilla textures show again.
      persistRoadRules(roadRulesRef.current.map((item) =>
        String(item.id) === String(id) ? { ...item, roadAreaReplacements: {} } : item));
      trigger("replacementsolutions", "revertRoadRule", String(id));
    }, [persistRoadRules]);
    const openSurfacePicker = React.useCallback((rule, side, kind, selectionMode = "multiple", areaId = null, areaName = null) => {
      const selectedIds = areaId
        ? [rule.roadAreaReplacements?.[areaId]].filter(Boolean)
        : side === "target"
        ? rule.targetSurfaceIds
        : kind === "areas" ? rule.sourceAreaIds : kind === "roads" ? rule.sourceRoadIds : rule.sourceSurfaceIds;
      trigger("replacementsolutions", "openSurfacePicker", JSON.stringify({
        rowId: rule.id,
        side,
        kind,
        selectionMode,
        areaId,
        areaName,
        selectedIds: selectedIds || [],
      }));
    }, []);

    if (!open) return null;

    const minimumDialogWidth = Math.round(760 * fontSize / 100);
    const defaultWidth = Math.round(window.innerWidth * 0.5);
    const defaultTopMargin = Math.round(window.innerHeight * 0.05);
    const defaultBottomMargin = Math.round(window.innerHeight * 0.15);
    const defaultHeight = window.innerHeight - defaultTopMargin - defaultBottomMargin;
    const initialWidth = Math.max(minimumDialogWidth, savedWidth < 0 ? defaultWidth : savedWidth);
    const initialHeight = savedHeight < 0 ? defaultHeight : savedHeight;
    const initialX = savedX < 0 ? Math.round(window.innerWidth - initialWidth) : savedX;
    const initialY = savedY < 0 ? defaultTopMargin : savedY;
    const position = dragPosition || { x: initialX, y: initialY };
    const dimensions = { width: Math.max(minimumDialogWidth, size?.width ?? initialWidth), height: size?.height ?? initialHeight };

    const beginDrag = (event) => {
      if (event.button !== 0 || event.target.closest("button")) return;
      const rect = dialogRef.current.getBoundingClientRect();
      const startX = event.clientX;
      const startY = event.clientY;
      const move = (e) => setDragPosition({ x: rect.left + e.clientX - startX, y: rect.top + e.clientY - startY });
      const end = (e) => {
        window.removeEventListener("mousemove", move);
        window.removeEventListener("mouseup", end);
        const x = Math.max(0, Math.round(rect.left + e.clientX - startX));
        const y = Math.max(0, Math.round(rect.top + e.clientY - startY));
        setDragPosition({ x, y });
        trigger("replacementsolutions", "setDialogPosition", x + "," + y);
      };
      window.addEventListener("mousemove", move);
      window.addEventListener("mouseup", end);
    };

    const beginResize = (event, fromLeft = false) => {
      event.preventDefault();
      event.stopPropagation();
      const startX = event.clientX;
      const startY = event.clientY;
      const startWidth = dimensions.width;
      const startHeight = dimensions.height;
      const startLeft = position.x;
      const horizontalDelta = (e) => (e.clientX - startX) * (fromLeft ? -1 : 1);
      const move = (e) => {
        const width = Math.max(minimumDialogWidth, startWidth + horizontalDelta(e));
        setSize({ width, height: Math.max(200, startHeight + e.clientY - startY) });
        if (fromLeft) setDragPosition((current) => ({ ...(current || position), x: startLeft + startWidth - width }));
      };
      const end = (e) => {
        window.removeEventListener("mousemove", move);
        window.removeEventListener("mouseup", end);
        const width = Math.max(minimumDialogWidth, Math.min(1600, Math.round(startWidth + horizontalDelta(e))));
        const height = Math.max(200, Math.round(startHeight + e.clientY - startY));
        setSize({ width, height });
        if (fromLeft) {
          const x = Math.max(0, Math.round(startLeft + startWidth - width));
          setDragPosition((current) => ({ ...(current || position), x }));
          trigger("replacementsolutions", "setDialogPosition", x + "," + position.y);
        }
        trigger("replacementsolutions", "setDialogSize", width + "," + height);
      };
      window.addEventListener("mousemove", move);
      window.addEventListener("mouseup", end);
    };

    const addRule = () => {
      const isAreas = activeTab === "areas";
      const isRoads = activeTab === "roads";
      const newRule = {
        id: isAreas ? nextAreaRuleId.current++ : nextRuleId.current++,
        enabled: true,
        ...(isRoads ? { sourceRoadIds: [], targetSurfaceIds: [], roadAreaReplacements: {} } : isAreas ? { sourceAreaIds: [], targetSurfaceIds: [] } : { sourceSurfaceIds: [], targetSurfaceIds: [] }),
      };
      const nextRules = isRoads ? [...roadRulesRef.current, newRule] : isAreas ? [...areaRulesRef.current, newRule] : [...rulesRef.current, newRule];
      if (isRoads) persistRoadRules(nextRules);
      else if (isAreas) persistAreaRules(nextRules);
      else persistRules(nextRules);
      pendingScrollRuleId.current = newRule.id;
      pendingScrollRuleIsRoad.current = isRoads;
      // The row's final position is not known yet: a road rule lands in the
      // group of its road type, which is only picked in the picker that opens
      // below. Scrolling happens once the picker closes and the row exists.
      // A freshly added rule is meaningless without a source: open the matching
      // picker right away and drop the rule again if the player cancels it.
      if (isRoads) {
        trigger("replacementsolutions", "openRoadPicker", JSON.stringify({
          rowId: newRule.id,
          side: "source",
          kind: "roads",
          selectionMode: "single",
          selectedIds: [],
          pendingRuleId: newRule.id,
        }));
      } else {
        trigger("replacementsolutions", "openSurfacePicker", JSON.stringify({
          rowId: newRule.id,
          side: "source",
          kind: isAreas ? "areas" : "surfaces",
          selectionMode: "multiple",
          selectedIds: [],
          pendingRuleId: newRule.id,
        }));
      }
    };

    const activeRules = activeTab === "areas" ? areaRules : rules;
    const rows = activeRules.map((rule, index) => h(RuleRow, {
      key: `${activeTab}-${rule.id}`, rule, ruleKind: activeTab, rowIndex: index,
      deleteRule: (id) => deleteRule(id, activeTab),
      setRuleEnabled: (id, enabled) => setRuleEnabled(id, enabled, activeTab),
      openSurfacePicker, surfaceCatalogById: catalogById, areaCatalogById, surfaceParameters,
      scaledFontSize: Math.round(13 * fontSize) / 100 + "rem",
    }));
    const roadRows = roadRuleGroups.map((group) => {
      const collapsed = !!collapsedRoadRuleGroups[group.name];
      const toggle = () => persistCollapsedRoadGroups({
        ...collapsedRoadRuleGroups,
        [group.name]: !collapsed,
      });
      const header = h("div", {
        className: "atrRuleGroupHeader",
        onClick: toggle,
        role: "button",
        tabIndex: 0,
        "aria-expanded": !collapsed,
        onKeyDown: (event) => {
          if (event.key === "Enter" || event.key === " ") {
            event.preventDefault();
            toggle();
          }
        },
      },
        h("span", { className: "atrPickerGroupArrow", "aria-hidden": true }, collapsed ? "▲" : "▼"),
        h("strong", null, group.name),
        h("span", { className: "atrPickerGroupCount" }, String(group.entries.length)));
      return h("section", { key: group.name, className: "atrRuleGroupSection" },
        header,
        collapsed ? null : group.entries.map(({ rule, index }) => h(RoadRuleRow, {
          key: `roads-${rule.id}`, rule, rowIndex: index,
          deleteRule: (id) => deleteRule(id, "roads"),
          setRuleEnabled: (id, enabled) => setRuleEnabled(id, enabled, "roads"),
          roadCatalogById,
          surfaceCatalogById: catalogById,
          surfaceParameters,
          openSurfacePicker,
          vanillaRule: vanillaRoadRule,
          scaledFontSize: Math.round(13 * fontSize) / 100 + "rem",
        })));
    });
    const renderedRows = activeTab === "roads" ? roadRows : rows;

    const style = {
      left: Math.max(0, Math.min(position.x, window.innerWidth - 80)) + "px",
      top: Math.max(0, Math.min(position.y, window.innerHeight - 50)) + "px",
      width: dimensions.width + "px",
      height: dimensions.height + "px",
      minWidth: minimumDialogWidth + "px",
    };

    const scaledFontSize = Math.round(13 * fontSize) / 100 + "rem";
    const scopeOptions = [
      ["assets", "Assets"],
      ["hand-drawn-surfaces", "Hand-drawn surfaces"],
      ["all", "All"],
    ];
    const scopeOptionsGroup = h("div", {
      className: "atrReplacementScopeGroup",
      role: "radiogroup",
      "aria-label": "Surface replacement scope",
    }, scopeOptions.map(([value, label]) => {
      const selected = replacementScope === value;
      return createButton(label, () => trigger("replacementsolutions", "setReplacementScope", value), {
        variant: "primary",
        className: "atrReplacementScopeOption" + (selected ? " atrReplacementScopeOptionSelected" : ""),
        buttonProps: { role: "radio", "aria-checked": selected, tabIndex: selected ? 0 : -1 },
        fontSize: scaledFontSize,
        style: BUTTON_STYLE.scope,
      });
    }));
    const isAreasTab = activeTab === "areas";
    const isRoadsTab = activeTab === "roads";
    const alsoNewEnabled = isRoadsTab ? alsoNewRoads : isAreasTab ? alsoNewIndustryAreas : alsoNewSurfaceBuildings;
    const alsoNewTrigger = isRoadsTab ? "setAlsoNewRoads" : isAreasTab ? "setAlsoNewIndustryAreas" : "setAlsoNewSurfaceBuildings";
    const alsoNewLabel = isRoadsTab ? "Also new roads" : isAreasTab ? "Also new industry areas" : "Also new buildings";
    const alsoNewBuildingsCheckbox = GameCheckbox
      ? h(GameCheckbox, {
        checked: alsoNewEnabled,
        focusKey: FocusDisabled,
        className: "atrAlsoNewBuildingsCheckbox",
        onChange: (checked) => trigger("replacementsolutions", alsoNewTrigger, checked),
      })
      : h("input", {
        type: "checkbox",
        checked: alsoNewEnabled,
        onChange: (event) => trigger("replacementsolutions", alsoNewTrigger, event.target.checked),
      });
    const alsoNewBuildingsControl = h("div", { className: "atrAlsoNewBuildingsControl" },
      h("span", null, alsoNewLabel),
      alsoNewBuildingsCheckbox);
    const alsoNewBuildingsTooltip = ui.Tooltip
      ? h(ui.Tooltip, {
        tooltip: "Automatic replacement applies only to rules with the checkbox enabled.",
        delayTime: 0,
        hideOnInteraction: false,
      }, alsoNewBuildingsControl)
      : alsoNewBuildingsControl;
    const scopeSelector = h("div", { className: "atrScopeToolbar" + (activeTab !== "surfaces" ? " atrScopeToolbarAreas" : "") },
      activeTab === "surfaces" ? scopeOptionsGroup : null,
      // "Also new roads" is intentionally hidden on the Roads tab.
      isRoadsTab ? null : alsoNewBuildingsTooltip);
    const tabs = h("div", { className: "atrMainTabs", role: "tablist", "aria-label": "Replacement category" },
      [["surfaces", "Surfaces"], ["areas", "Areas"], ["roads", "Roads"]].map(([tab, label]) => createButton(label, () => {
        setActiveTab(tab);
        trigger("replacementsolutions", "setActiveMainTab", tab);
      }, {
        variant: "primary",
        className: "atrMainTab" + (activeTab === tab ? " atrMainTabSelected" : ""),
        buttonProps: { role: "tab", "aria-selected": activeTab === tab },
        fontSize: scaledFontSize,
        style: BUTTON_STYLE.standard,
      })));
    const replacementTrigger = activeTab === "roads" ? "replaceRoads" : activeTab === "areas" ? "replaceAreas" : "replaceSurfaces";
    const revertTrigger = activeTab === "roads" ? "revertAllRoads" : activeTab === "areas" ? "revertAllAreas" : "revertAllSurfaces";
    const showActiveRevertAllButton = activeTab === "roads" || showRevertAllButton;
    const body = h("div", { className: "atrDialogBody", style: { fontSize: scaledFontSize } },
      h("div", { className: "atrActiveArea" },
      tabs,
      h("div", { className: "atrRulesToolbar" },
        h("div", { className: "atrRulesToolbarLeft" },
          !isRoadsTab && createButton("Replace All", () => trigger("replacementsolutions", replacementTrigger, ""), {
            variant: "primary",
            fontSize: scaledFontSize,
            style: BUTTON_STYLE.standard,
          }),
          isRoadsTab && createButton("Expand all", () => setAllRoadGroupsCollapsed(false), {
            variant: "primary",
            fontSize: scaledFontSize,
            style: BUTTON_STYLE.standard,
          }),
          isRoadsTab && createButton("Collapse all", () => setAllRoadGroupsCollapsed(true), {
            variant: "primary",
            fontSize: scaledFontSize,
            style: BUTTON_STYLE.standard,
          }),
          showActiveRevertAllButton && createButton("Revert All", () => trigger("replacementsolutions", revertTrigger), {
            variant: "primary",
            className: "atrRevertAllButton",
            fontSize: scaledFontSize,
            style: BUTTON_STYLE.standard,
          })),
        createButton("Add", addRule, {
          variant: "primary",
          outerClassName: "atrAddRuleButton",
          fontSize: scaledFontSize,
          style: BUTTON_STYLE.standard,
        })),
      scopeSelector,
      h(ui.PanelSectionRow, {
        disableFocus: true,
        className: "atrRulesHeader",
        left: h("div", { className: "atrHeaderSource" },
          h("span", { className: "atrCheckboxSpacer" }),
          h("strong", { style: { fontSize: scaledFontSize } }, activeTab === "roads" ? "Roads to replace" : activeTab === "areas" ? "Special industries to replace" : "Surfaces to replace")),
        center: h("strong", { style: { fontSize: scaledFontSize } }, "Replacement surfaces"),
        right: null,
      }),
      h(ui.Scrollable || "div", {
        className: "atrRulesScroll",
        ref: rulesScrollRef,
        vertical: true,
        horizontal: false,
        useNewStyle: true,
      }, renderedRows)));
    const resizeCorners = h(React.Fragment, null,
      h("div", { className: "atrResizeCorner atrResizeLeft", onMouseDown: (event) => beginResize(event, true), title: "Drag this corner to resize" }),
      h("div", { className: "atrResizeCorner atrResizeRight", onMouseDown: (event) => beginResize(event), title: "Drag this corner to resize" }));

    if (ui.Panel) {
      const hideForScaleEditor = scaleEditorOpen && (scaleEditorOrigin === "main" || scaleEditorOrigin === "picker" || scaleEditorOrigin === "game-menu");
      return h("div", { className: "atrDialogPositioner", style: { ...style, display: open && !hideForScaleEditor ? "block" : "none" }, ref: dialogRef },
        h(ui.Panel, {
          className: "atrNativePanel",
        header: createDialogHeader("Replacement Solutions", beginDrag, "", ".atrRulesHeader"),
          onClose: () => trigger("replacementsolutions", "closeDialog"),
        }, body), resizeCorners);
    }

    const hideForScaleEditor = scaleEditorOpen && (scaleEditorOrigin === "main" || scaleEditorOrigin === "picker" || scaleEditorOrigin === "game-menu");
    return h("div", { className: "atrDialogPositioner", style: { ...style, display: open && !hideForScaleEditor ? "block" : "none" }, ref: dialogRef },
      h("section", { className: "atrFallbackPanel" },
        h("header", { className: "atrDialogFallbackHeader" },
          createDialogHeader("Replacement Solutions", beginDrag, "", ".atrRulesHeader"),
          h("button", { className: "atrCloseButton", onMouseDown: (e) => e.stopPropagation(), onClick: () => trigger("replacementsolutions", "closeDialog"), title: "Close" }, "×")),
      body), resizeCorners);
  };

  const SurfaceScaleDialog = () => {
    const open = useValue(surfaceScaleEditorOpen$);
    const surfaceId = useValue(surfaceScaleSurfaceId$);
    const surfaceName = useValue(surfaceScaleSurfaceName$);
    const hundredths = useValue(surfaceScaleHundredths$);
    const scaleDefault = useValue(surfaceScaleDefault$);
    const edgeFadePercent = useValue(surfaceEdgeFadePercent$);
    const edgeNoisePercent = useValue(surfaceEdgeNoisePercent$);
    const edgeNoiseScale = useValue(surfaceEdgeNoiseScale$);
    const edgeFadeDefault = useValue(surfaceEdgeFadeDefault$);
    const edgeNoiseDefault = useValue(surfaceEdgeNoiseDefault$);
    const edgeNoiseScaleDefault = useValue(surfaceEdgeNoiseScaleDefault$);
    const baseColorHue = useValue(surfaceBaseColorHue$);
    const baseColorSaturation = useValue(surfaceBaseColorSaturation$);
    const baseColorBrightness = useValue(surfaceBaseColorBrightness$);
    const baseColorAlpha = useValue(surfaceBaseColorAlpha$);
    const showSurfaceBaseColorSettings = useValue(showSurfaceBaseColorSettings$);
    const revertVersion = useValue(surfaceScaleRevertVersion$);
    const cursorX = useValue(surfaceScaleEditorX$);
    const cursorY = useValue(surfaceScaleEditorY$);
    const catalogJson = useValue(surfaceCatalog$);
    const fontSize = useValue(dialogFontSize$);
    const scaledFontSize = Math.round(13 * fontSize) / 100 + "rem";
    const [dragPosition, setDragPosition] = React.useState(null);
    const dialogRef = React.useRef(null);
    useDialogTitleAlignment(open, dialogRef);
    const catalog = React.useMemo(() => {
      try { return JSON.parse(catalogJson || "[]"); } catch (_) { return []; }
    }, [catalogJson]);
    const surface = catalog.find((entry) => entry.id === surfaceId) || {
      id: surfaceId,
      name: surfaceName,
      group: "In-game",
      menuPath: "In-game asset",
      thumbnail: "",
    };
    const previewScale = 1;
    const previewEdgeFade = Number(edgeFadePercent) || 0;
    const previewEdgeNoise = Number(edgeNoisePercent) || 0;
    const close = () => trigger("replacementsolutions", "cancelSurfaceScale");
    const onChange = (value) => trigger("replacementsolutions", "setSurfaceScalePreview", String(Math.round(roundSliderDisplayValue(value) * 100)));
    const onScaleSliderChange = (...args) => {
      const rawValue = readSliderNumber(...args);
      const numericPosition = Math.max(1, Math.min(50, readSliderDirectValue(...args)));
      /* console.info("[Replacement Solutions] Slider value: Scale", { raw: rawValue, position: numericPosition, maximum: 50 }); */;
      setSliderPosition(numericPosition);
      onChange(numericPosition);
    };
    const resetScaleSlider = () => {
      const value = Number.isFinite(Number(scaleDefault)) ? Math.max(1, Math.min(50, Number(scaleDefault))) : 1;
      setSliderPosition(value);
      onChange(value);
    };
    const onEdgeFadeChange = (...args) => {
      const rawValue = readSliderNumber(...args);
      const numericValue = Math.max(0, Math.min(10, readSliderDirectValue(...args)));
      const appliedValue = roundSliderDisplayValue(numericValue);
      /* console.info("[Replacement Solutions] Slider value: Edge fade", { raw: rawValue, applied: appliedValue, maximum: 10 }); */;
      setEdgeFadePosition(numericValue);
      trigger("replacementsolutions", "setSurfaceEdgeFadePreview", String(appliedValue));
    };
    const onEdgeNoiseChange = (...args) => {
      const rawValue = readSliderNumber(...args);
      const numericValue = Math.max(0, Math.min(10, readSliderDirectValue(...args)));
      const appliedValue = roundSliderDisplayValue(numericValue);
      /* console.info("[Replacement Solutions] Slider value: Edge noise", { raw: rawValue, applied: appliedValue, maximum: 10 }); */;
      setEdgeNoisePosition(numericValue);
      trigger("replacementsolutions", "setSurfaceEdgeNoisePreview", String(appliedValue));
    };
    const onEdgeNoiseScaleChange = (...args) => {
      const numericValue = Math.max(0.01, Math.min(10, readSliderDirectValue(...args)));
      const appliedValue = roundSliderDisplayValue(numericValue);
      setEdgeNoiseScalePosition(numericValue);
      trigger("replacementsolutions", "setSurfaceEdgeNoiseScalePreview", String(appliedValue));
    };
    const [baseColorHuePosition, setBaseColorHuePosition] = React.useState(Number.isFinite(Number(baseColorHue)) ? Number(baseColorHue) : 0);
    const [baseColorSaturationPosition, setBaseColorSaturationPosition] = React.useState(Number.isFinite(Number(baseColorSaturation)) ? Number(baseColorSaturation) : 0);
    const [baseColorBrightnessPosition, setBaseColorBrightnessPosition] = React.useState(Number(baseColorBrightness) || 1);
    const [baseColorAlphaPosition, setBaseColorAlphaPosition] = React.useState(Number.isFinite(Number(baseColorAlpha)) ? Number(baseColorAlpha) : 1);
    // Use the picker's local React state for its preview. The C# trigger updates the
    // live prefab, while its ValueBindings arrive on a separate UI update cycle.
    const previewBaseColor = {
      h: baseColorHuePosition,
      s: baseColorSaturationPosition,
      b: baseColorBrightnessPosition,
      a: baseColorAlphaPosition,
    };
    const onBaseColorChange = (setter, kind, ...args) => {
      const value = Math.max(0, Math.min(1, readSliderDirectValue(...args)));
      setter(value);
      const values = {
        hue: kind === "hue" ? value : baseColorHuePosition,
        saturation: kind === "saturation" ? value : baseColorSaturationPosition,
        brightness: kind === "brightness" ? value : baseColorBrightnessPosition,
        alpha: kind === "alpha" ? value : baseColorAlphaPosition,
      };
      trigger("replacementsolutions", "setSurfaceBaseColorPreview", `${values.hue},${values.saturation},${values.brightness},${values.alpha}`);
    };
    const currentScale = Math.max(1, Math.min(50, Number(hundredths) / 100 || 1));
    const selectedScaleIndex = currentScale;
    const [sliderPosition, setSliderPosition] = React.useState(selectedScaleIndex);
    const [edgeFadePosition, setEdgeFadePosition] = React.useState(Number(edgeFadePercent) || 0);
    const [edgeNoisePosition, setEdgeNoisePosition] = React.useState(Number(edgeNoisePercent) || 0);
    const [edgeNoiseScalePosition, setEdgeNoiseScalePosition] = React.useState(Number.isFinite(Number(edgeNoiseScale)) ? Number(edgeNoiseScale) : 0.2);
    React.useEffect(() => {
      if (open) {
        setSliderPosition(selectedScaleIndex);
        setEdgeFadePosition(Number(edgeFadePercent) || 0);
        setEdgeNoisePosition(Number(edgeNoisePercent) || 0);
        setEdgeNoiseScalePosition(Number.isFinite(Number(edgeNoiseScale)) ? Number(edgeNoiseScale) : 0.2);
        setBaseColorHuePosition(Number.isFinite(Number(baseColorHue)) ? Number(baseColorHue) : 0);
        setBaseColorSaturationPosition(Number.isFinite(Number(baseColorSaturation)) ? Number(baseColorSaturation) : 0);
        setBaseColorBrightnessPosition(Number(baseColorBrightness) || 1);
        setBaseColorAlphaPosition(Number.isFinite(Number(baseColorAlpha)) ? Number(baseColorAlpha) : 1);
      }
    }, [open, surfaceId]);
    React.useEffect(() => {
      if (!open || !revertVersion) return;
      setSliderPosition(currentScale);
      setEdgeFadePosition(Number(edgeFadePercent) || 0);
      setEdgeNoisePosition(Number(edgeNoisePercent) || 0);
      setEdgeNoiseScalePosition(Number.isFinite(Number(edgeNoiseScale)) ? Number(edgeNoiseScale) : 0.2);
      setBaseColorHuePosition(Number.isFinite(Number(baseColorHue)) ? Number(baseColorHue) : 0);
      setBaseColorSaturationPosition(Number.isFinite(Number(baseColorSaturation)) ? Number(baseColorSaturation) : 0);
      setBaseColorBrightnessPosition(Number(baseColorBrightness) || 1);
      setBaseColorAlphaPosition(Number.isFinite(Number(baseColorAlpha)) ? Number(baseColorAlpha) : 1);
    }, [revertVersion]);
    const panelWidth = Math.min(900, window.innerWidth - 32);
    const panelHeight = Math.min(720, window.innerHeight - 32);
    const left = cursorX < 0
      ? 8
      : cursorX + 14 + panelWidth <= window.innerWidth - 8 ? cursorX + 14 : Math.max(8, cursorX - panelWidth - 14);
    const top = cursorY < 0
      ? Math.round((window.innerHeight - panelHeight) / 2)
      : cursorY + 14 + panelHeight <= window.innerHeight - 8 ? cursorY + 14 : Math.max(8, cursorY - panelHeight - 14);
    React.useEffect(() => {
      if (open) setDragPosition({ x: left, y: top });
    }, [open, cursorX, cursorY]);
    React.useEffect(() => {
      if (!open) return undefined;
      const clampToViewport = () => {
        const rect = dialogRef.current?.getBoundingClientRect();
        if (!rect) return;
        const maxX = Math.max(8, window.innerWidth - rect.width - 8);
        const maxY = Math.max(8, window.innerHeight - rect.height - 8);
        setDragPosition((current) => {
          const candidate = current || { x: left, y: top };
          const x = Math.max(8, Math.min(maxX, candidate.x));
          const y = Math.max(8, Math.min(maxY, candidate.y));
          return x === candidate.x && y === candidate.y ? candidate : { x, y };
        });
      };
      const frame = requestAnimationFrame(() => {
        clampToViewport();
        requestAnimationFrame(clampToViewport);
      });
      const observer = typeof ResizeObserver !== "undefined" && dialogRef.current
        ? new ResizeObserver(clampToViewport)
        : null;
      observer?.observe(dialogRef.current);
      window.addEventListener("resize", clampToViewport);
      return () => {
        cancelAnimationFrame(frame);
        observer?.disconnect();
        window.removeEventListener("resize", clampToViewport);
      };
    }, [open, cursorX, cursorY, panelWidth]);
    const position = dragPosition || { x: left, y: top };
    const beginDrag = (event) => {
      if (event.button !== 0) return;
      const positioner = event.currentTarget.closest(".atrScaleDialogPositioner");
      if (!positioner) return;
      const rect = positioner.getBoundingClientRect();
      const startX = event.clientX;
      const startY = event.clientY;
      const move = (e) => setDragPosition({
        x: Math.max(8, Math.min(window.innerWidth - rect.width - 8, rect.left + e.clientX - startX)),
        y: Math.max(8, Math.min(window.innerHeight - rect.height - 8, rect.top + e.clientY - startY)),
      });
      const end = () => {
        window.removeEventListener("mousemove", move);
        window.removeEventListener("mouseup", end);
        const current = dialogRef.current?.getBoundingClientRect();
        if (current) trigger("replacementsolutions", "setSurfaceScaleEditorPosition", `${Math.round(current.left)},${Math.round(current.top)}`);
      };
      window.addEventListener("mousemove", move);
      window.addEventListener("mouseup", end);
    };
    const positionerStyle = {
      left: position.x + "px",
      top: position.y + "px",
      width: panelWidth + "px",
      height: "auto",
      display: open ? "block" : "none",
    };
    const slider = GameSlider
      ? h(GameSlider, {
        focusKey: FocusDisabled,
        value: sliderPosition,
        start: 1,
        end: 50,
        step: 0.01,
        onChange: onScaleSliderChange,
        onDoubleClick: resetScaleSlider,
        className: "atrScaleGameSlider",
      })
      : h("input", { className: "atrScaleSlider", type: "range", min: 1, max: 50, step: 0.01, value: sliderPosition, onChange: (event) => onScaleSliderChange(Number(event.target.value)), onDoubleClick: resetScaleSlider });
    const edgeFadeSlider = GameSlider
      ? h(GameSlider, {
        focusKey: FocusDisabled,
        value: edgeFadePosition,
        start: 0,
        end: 10,
        step: 0.01,
        onChange: onEdgeFadeChange,
        onDoubleClick: () => { setEdgeFadePosition(Number(edgeFadeDefault) || 0); onEdgeFadeChange(Number(edgeFadeDefault) || 0); },
        className: "atrScaleGameSlider",
      })
      : h("input", { className: "atrScaleSlider", type: "range", min: 0, max: 10, step: 0.01, value: edgeFadePosition, onChange: (event) => onEdgeFadeChange(Number(event.target.value)), onDoubleClick: () => { setEdgeFadePosition(Number(edgeFadeDefault) || 0); onEdgeFadeChange(Number(edgeFadeDefault) || 0); } });
    const edgeNoiseSlider = GameSlider
      ? h(GameSlider, {
        focusKey: FocusDisabled,
        value: edgeNoisePosition,
        start: 0,
        end: 10,
        step: 0.01,
        onChange: onEdgeNoiseChange,
        onDoubleClick: () => { setEdgeNoisePosition(Number(edgeNoiseDefault) || 0); onEdgeNoiseChange(Number(edgeNoiseDefault) || 0); },
        className: "atrScaleGameSlider",
      })
      : h("input", { className: "atrScaleSlider", type: "range", min: 0, max: 10, step: 0.01, value: edgeNoisePosition, onChange: (event) => onEdgeNoiseChange(Number(event.target.value)), onDoubleClick: () => { setEdgeNoisePosition(Number(edgeNoiseDefault) || 0); onEdgeNoiseChange(Number(edgeNoiseDefault) || 0); } });
    const edgeNoiseScaleSlider = GameSlider
      ? h(GameSlider, { focusKey: FocusDisabled, value: edgeNoiseScalePosition, start: 0.01, end: 10, step: 0.05, onChange: onEdgeNoiseScaleChange, onDoubleClick: () => { const value = Number.isFinite(Number(edgeNoiseScaleDefault)) ? Number(edgeNoiseScaleDefault) : 0.2; setEdgeNoiseScalePosition(value); onEdgeNoiseScaleChange(value); }, className: "atrScaleGameSlider" })
      : h("input", { className: "atrScaleSlider", type: "range", min: 0.01, max: 10, step: 0.05, value: edgeNoiseScalePosition, onChange: (event) => onEdgeNoiseScaleChange(Number(event.target.value)), onDoubleClick: () => { const value = Number.isFinite(Number(edgeNoiseScaleDefault)) ? Number(edgeNoiseScaleDefault) : 0.2; setEdgeNoiseScalePosition(value); onEdgeNoiseScaleChange(value); } });
    const scaleSlider = h("div", {
      onMouseDown: (event) => {
        if (event.detail >= 2) resetScaleSlider();
      },
      onDoubleClick: resetScaleSlider,
    }, slider);
    const createColorSlider = (label, value, setter, kind) => {
      const colorSliderStyle = {
        "--backgroundColor": "transparent",
        "--sliderRangeColor": "transparent",
        "--sliderRangeColorFocused": "transparent",
        "--sliderThumbColor": "rgba(235,237,239,1)",
        "--sliderThumbColorFocused": "rgba(255,255,255,1)",
        "--trackSize": "8rem",
        "--focusedColor": "transparent",
      };
      // The vanilla slider paints an opaque base behind its internal track.  For
      // colour controls use a native range input so the custom track remains the
      // only painted surface and the thumb still reflects the current value.
      const element = h("input", { className: `atrScaleSlider atrColorSlider atrColorSlider-${kind}`, type: "range", min: 0, max: 1, step: 0.01, value, style: colorSliderStyle, onChange: (event) => onBaseColorChange(setter, kind, Number(event.target.value)) });
      const trackStyle = kind === "alpha" ? { "--atr-alpha-color": hsbaToCss(baseColorHuePosition, baseColorSaturationPosition, baseColorBrightnessPosition, 1) } : undefined;
      return createSliderControl(label, h("div", { className: `atrColorSliderVisual atrColorSliderVisual-${kind}`, style: trackStyle }, element), Number(value).toFixed(2));
    };
    const scaleDisplayValue = roundSliderDisplayValue(sliderPosition).toFixed(2);
    const content = h("div", { className: "atrScaleDialogBody", style: { fontSize: scaledFontSize } },
      showSurfaceBaseColorSettings && GameColorPicker ? h(GameColorPicker, {
        focusKey: FocusDisabled,
        color: { h: baseColorHuePosition, s: baseColorSaturationPosition, v: baseColorBrightnessPosition, a: baseColorAlphaPosition },
        alpha: true,
        colorWheel: false,
        sliderTextInput: false,
        hexInput: false,
        mode: "Hsv",
        onChange: (color) => {
          setBaseColorHuePosition(color.h);
          setBaseColorSaturationPosition(color.s);
          setBaseColorBrightnessPosition(color.v);
          setBaseColorAlphaPosition(color.a);
          trigger("replacementsolutions", "setSurfaceBaseColorPreview", `${color.h},${color.s},${color.v},${color.a}`);
        },
      }) : null,
      h("div", { className: "atrScaleSurfaceDetails", "data-dialog-title-align": true },
        makeSurfaceScaleDetails(surface, {
            scale: previewScale,
            edgeFadePercent: previewEdgeFade,
            edgeNoisePercent: previewEdgeNoise,
            baseColor: previewBaseColor,
          })),
      createSliderControl("Scale", scaleSlider, scaleDisplayValue),
      createSliderControl("Edge fade", edgeFadeSlider, `${roundSliderDisplayValue(edgeFadePosition).toFixed(2)}`),
      createSliderControl("Edge noise", edgeNoiseSlider, `${roundSliderDisplayValue(edgeNoisePosition).toFixed(2)}`),
      createSliderControl("Noise scale", edgeNoiseScaleSlider, `${roundSliderDisplayValue(edgeNoiseScalePosition || 0.1).toFixed(2)}`),
      h("div", { className: "atrScaleDialogFooter" },
        createTintedPrimaryButton("Revert", () => trigger("replacementsolutions", "revertSurfaceScale"), {
          fontSize: scaledFontSize,
          tone: "red",
        }),
        createTintedPrimaryButton("OK", () => trigger("replacementsolutions", "applySurfaceScale"), {
          fontSize: scaledFontSize,
          tone: "green",
        }),
        createTintedPrimaryButton("Cancel", close, {
          fontSize: scaledFontSize,
          tone: "blue",
        })));
    const header = createDialogHeader("Surface Parameters", beginDrag, "atrScaleDialogHeader");
    return h("div", { className: "atrDialogPositioner atrScaleDialogPositioner", style: positionerStyle, ref: dialogRef, "aria-hidden": !open },
      ui.Panel
        ? h(ui.Panel, {
          className: "atrScaleDialogPanel",
          contentClassName: "atrScaleDialogPanelContent",
          header,
          onClose: close,
        }, content)
        : h("section", { className: "atrFallbackPanel atrScaleDialogPanel" },
          header,
          content));
  };

  moduleRegistry.append("GameTopLeft", ToolbarButton);
  moduleRegistry.append("GameTopLeft", FountainJetToolbarButton);
  moduleRegistry.append("Game", Dialog);
  moduleRegistry.append("Game", FountainJetDialog);
  moduleRegistry.append("Game", SurfacePicker);
  moduleRegistry.append("Game", SurfaceScaleDialog);
  moduleRegistry.append("Game", GameSurfaceMenuContextMenuBridge);
  moduleRegistry.append("Game", SurfaceThumbnailPreloader);
};

const hasCSS = true;
export { register as default, hasCSS };
