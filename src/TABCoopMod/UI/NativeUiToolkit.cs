using System;
using System.Collections.Generic;
using System.Drawing;
using DXVision;
using DXVision.GUI;
using TABCoopMod.Core;

namespace TABCoopMod.UI
{
    public enum NativeButtonStyle
    {
        BarSmall,
        Bar,
        RectangularSmall,
        SquareSmall,
        BarBackground
    }

    /// <summary>
    /// Shared helper library rendering They Are Billions native steampunk sprites
    /// (atlas-backed DXProjectImage + DXShaderEffect_Border + transparent crisp labels)
    /// for both non-modal Screen-Pixel HUD overlays and parent-relative DXWindow controls.
    /// Safe against missing sprites or headless contexts with deterministic crystal/brass fallbacks.
    /// </summary>
    public static class NativeUiToolkit
    {
        public static readonly Color GoldText = Color.FromArgb(255, 246, 224, 152);
        public static readonly Color IvoryText = Color.FromArgb(255, 242, 235, 217);
        public static readonly Color MintText = Color.FromArgb(255, 214, 255, 198);
        public static readonly Color WarnText = Color.FromArgb(255, 255, 212, 160);
        public static readonly Color MutedText = Color.FromArgb(255, 178, 184, 174);

        public static readonly Color CrystalDarkBg = Color.FromArgb(238, 10, 26, 20);
        public static readonly Color CrystalRowTint = Color.FromArgb(255, 200, 230, 214);
        public static readonly Color CrystalPanelTint = Color.FromArgb(255, 155, 195, 176);
        public static readonly Color CrystalWarnTint = Color.FromArgb(255, 224, 138, 122);
        public static readonly Color BrassBorder = Color.FromArgb(245, 146, 108, 46);
        public static readonly Color GoldBorder = Color.FromArgb(255, 207, 160, 78);
        public static readonly Color WarnBorder = Color.FromArgb(255, 214, 104, 62);
        public static readonly Color DimBrassBorder = Color.FromArgb(200, 114, 90, 52);

        private static readonly Dictionary<string, DXProjectImage> _imageCache = new Dictionary<string, DXProjectImage>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Font> _fontCache = new Dictionary<string, Font>(StringComparer.Ordinal);
        private static readonly object _cacheLock = new object();

        public static Font GetCachedUiFont(float fontSize, FontStyle style)
        {
            float clamped = Math.Max(6.5f, fontSize);
            int halfPts = (int)Math.Round(clamped * 2f);
            float quantized = halfPts * 0.5f;
            string family = ResolveUiFontFamily();
            string key = family + "|" + halfPts + "|" + ((int)style);
            lock (_cacheLock)
            {
                if (_fontCache.TryGetValue(key, out Font cached) && cached != null)
                    return cached;
                var created = new Font(family, quantized, style);
                _fontCache[key] = created;
                return created;
            }
        }

        public sealed class NativeProgressBar
        {
            public DXObject Frame;
            public DXObject Fill;
            public float FillLeft;
            public float FillTop;
            public float FillMaxWidth;
            public float FillHeight;
            private float _lastFillWidth = -1f;

            public void SetVisible(bool visible)
            {
                if (Frame != null) Frame.Visible = visible;
                if (!visible && Fill != null) Fill.Visible = false;
            }

            public void SetProgress(float progress01, float minVisibleWidthPx = 2f)
            {
                if (Fill == null) return;
                float clamped = Math.Max(0f, Math.Min(1f, progress01));
                if (clamped <= 0.004f)
                {
                    Fill.Visible = false;
                    _lastFillWidth = 0f;
                    return;
                }

                float w = Math.Max(minVisibleWidthPx, FillMaxWidth * clamped);
                Fill.Visible = true;
                if (Math.Abs(w - _lastFillWidth) >= 0.8f)
                {
                    _lastFillWidth = w;
                    Fill.Area = new RectangleF(FillLeft, FillTop, w, FillHeight);
                }
            }

            public void DisposeAndClear()
            {
                SafeRemove(ref Fill);
                SafeRemove(ref Frame);
                _lastFillWidth = -1f;
            }
        }

        public sealed class NativeActionButton : DXButton
        {
            public DXObject BgSprite;
            public DXObject IconSprite;
            public DXTextObject Label;
            public Action OnClick;

            private NativeButtonStyle _style;
            private float _baseHueRotation;
            private Color _baseColorHue = Color.White;
            private bool _customTint;

            internal void SetupVisuals(
                NativeButtonStyle style,
                float w,
                float h,
                float fontSize,
                Color textColor,
                string text,
                float hueRotation,
                Color? colorHue,
                string iconCategory,
                string iconName,
                Color? iconTint,
                float iconSizePx)
            {
                _style = style;
                _baseHueRotation = hueRotation;
                _baseColorHue = colorHue ?? Color.White;
                _customTint = true;

                // Ensure DXButton default solid blue background/white border are disabled cleanly.
                Image = null;
                Border = null;
                PixelVisibilityMode = TPixelVisibilityMode.ObjectArea;

                BgSprite = new DXObject
                {
                    Z = 0,
                    MouseClickInteractionEnabled = false,
                    PixelVisibilityMode = TPixelVisibilityMode.Invisible,
                    InheritImageAttributes = false
                };
                BgSprite.State.AreaStyle = DXObjectState.TAreaStyle.AreaInParentCoordinates;
                BgSprite.State.Area = new RectangleF(0f, 0f, w, h);

                string spriteName = GetButtonSpriteName(style);
                if (!ApplySprite(BgSprite, "Interface", spriteName))
                {
                    BgSprite.Image = DXImage.FromColor(Color.FromArgb(232, 26, 48, 36));
                    BgSprite.ShaderEffect = new DXShaderEffect_Border(GoldBorder, 1, DXShaderEffect_Border.TBorderUnit.InPixels, DXShaderEffect_Border.TBorderType.Inside);
                }
                BgSprite.HueRotation = hueRotation;
                BgSprite.ColorHue = _baseColorHue;
                AddObject(BgSprite);

                bool hasIcon = !string.IsNullOrEmpty(iconName) && iconSizePx > 0f;
                float textLeft = 4f;
                float textTop = style == NativeButtonStyle.BarSmall ? h * 0.16f : 0f;
                float textH = Math.Max(8f, h - textTop);

                if (hasIcon)
                {
                    float iy = textTop + (textH - iconSizePx) * 0.5f;
                    float ix = Math.Max(6f, h * 0.28f);
                    IconSprite = new DXObject
                    {
                        Z = 1,
                        MouseClickInteractionEnabled = false,
                        PixelVisibilityMode = TPixelVisibilityMode.Invisible,
                        InheritImageAttributes = false
                    };
                    IconSprite.State.AreaStyle = DXObjectState.TAreaStyle.AreaInParentCoordinates;
                    IconSprite.State.Area = new RectangleF(ix, iy, iconSizePx, iconSizePx);
                    if (ApplySprite(IconSprite, iconCategory ?? "Icons", iconName))
                    {
                        if (iconTint.HasValue)
                            IconSprite.ColorHue = iconTint.Value;
                        AddObject(IconSprite);
                        // Keep label clear of left icon unless very narrow
                        if (w >= iconSizePx * 3.5f)
                            textLeft = ix + iconSizePx + 2f;
                    }
                    else
                    {
                        IconSprite = null;
                    }
                }

                Label = new DXTextObject
                {
                    Z = 2,
                    MouseClickInteractionEnabled = false,
                    PixelVisibilityMode = TPixelVisibilityMode.Invisible,
                    InheritImageAttributes = false
                };
                Label.State.AreaStyle = DXObjectState.TAreaStyle.AreaInParentCoordinates;
                Label.State.Area = new RectangleF(textLeft, textTop, Math.Max(10f, w - textLeft - 4f), textH);
                Label.TextRenderer.Font = GetCachedUiFont(fontSize, FontStyle.Bold);
                Label.TextRenderer.TextAlign = ContentAlignment.MiddleCenter;
                Label.TextRenderer.ColorText = textColor;
                Label.TextRenderer.ColorBackground = Color.Transparent;
                Label.TextRenderer.ColorAreaBorder = Color.Transparent;
                Label.TextRenderer.AreaBorderWidth = 0f;
                Label.TextRenderer.MakeTransparent = true;
                Label.TextRenderer.SizeBottomShadow = new SizeF(1f, 1f);
                Label.TextRenderer.ColorBottomShadow = Color.FromArgb(200, 0, 0, 0);
                Label.Text = text ?? string.Empty;
                AddObject(Label);
            }

            public void UpdateState(
                string text,
                Color? textColor = null,
                float? hueRotation = null,
                Color? colorHue = null,
                string iconCategory = null,
                string iconName = null,
                Color? iconTint = null)
            {
                if (hueRotation.HasValue) _baseHueRotation = hueRotation.Value;
                if (colorHue.HasValue) _baseColorHue = colorHue.Value;
                if (BgSprite != null)
                {
                    BgSprite.HueRotation = _baseHueRotation;
                    BgSprite.ColorHue = _baseColorHue;
                }
                if (IconSprite != null && !string.IsNullOrEmpty(iconName))
                {
                    ApplySprite(IconSprite, iconCategory ?? "Icons", iconName);
                    if (iconTint.HasValue) IconSprite.ColorHue = iconTint.Value;
                }
                if (Label != null)
                {
                    SetLabelText(Label, text, textColor);
                }
            }

            protected override void OnSetStyle()
            {
                if (!_customTint || BgSprite == null)
                {
                    base.OnSetStyle();
                    return;
                }

                Image = null;
                Border = null;

                if (!Enabled)
                {
                    BgSprite.Saturation = 0.25f;
                    BgSprite.Contrast = 0.82f;
                    BgSprite.Brightness = 0.85f;
                    if (Label != null) Label.Opacity = 0.6f;
                    if (IconSprite != null) IconSprite.Saturation = 0.25f;
                    return;
                }

                BgSprite.Saturation = 1f;
                BgSprite.HueRotation = _baseHueRotation;
                BgSprite.ColorHue = _baseColorHue;
                if (Label != null) Label.Opacity = 1f;
                if (IconSprite != null) IconSprite.Saturation = 1f;

                if (Pressed)
                {
                    BgSprite.Contrast = 1.95f;
                    BgSprite.Brightness = 1.10f;
                }
                else if (Iluminated)
                {
                    BgSprite.Contrast = 1.42f;
                    BgSprite.Brightness = 1.07f;
                }
                else
                {
                    BgSprite.Contrast = _style == NativeButtonStyle.RectangularSmall ? 1.0f : 0.96f;
                    BgSprite.Brightness = 1.0f;
                }
            }

            protected override void OnActivated()
            {
                base.OnActivated();
                try
                {
                    OnClick?.Invoke();
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[NativeActionButton] Click error: {ex.Message}");
                }
            }
        }

        public static DXProjectImage FindProjectImage(string category, string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            string key = (category ?? string.Empty) + "/" + name;
            lock (_cacheLock)
            {
                if (_imageCache.TryGetValue(key, out var cached) && cached != null)
                    return cached;
            }

            DXProject prj = DXProject.Current;
            if (prj == null) return null;

            DXProjectImage found = null;
            try
            {
                if (prj.ImageGallery != null)
                {
                    if (!string.IsNullOrEmpty(category))
                    {
                        foreach (var img in prj.ImageGallery.Values)
                        {
                            if (img != null
                                && string.Equals(img.Name, name, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(img.CategoryName, category, StringComparison.OrdinalIgnoreCase))
                            {
                                found = img;
                                break;
                            }
                        }
                    }
                    if (found == null)
                        found = prj.ProjectImageFromName(name);
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[NativeUiToolkit] Sprite lookup failed for {key}: {ex.Message}");
            }

            if (found != null)
            {
                lock (_cacheLock)
                {
                    _imageCache[key] = found;
                }
            }
            return found;
        }

        public static bool ApplySprite(DXObject target, string category, string name, bool preserveTrim = false)
        {
            if (target == null || string.IsNullOrEmpty(name)) return false;
            var pImg = FindProjectImage(category, name);
            if (pImg == null) return false;
            try
            {
                pImg.SetImageFor(target);
                if (!preserveTrim)
                    target.ImageAreaFactor = null;
                return target.Image != null;
            }
            catch
            {
                return false;
            }
        }

        public static DXObject CreateSprite(
            float x,
            float y,
            float w,
            float h,
            string category,
            string name,
            int z,
            bool areaInPixels = false,
            Color? colorHue = null,
            Color? fallbackBg = null,
            Color? fallbackBorder = null,
            int fallbackBorderPx = 1,
            bool preserveTrim = false)
        {
            var obj = new DXObject
            {
                Z = z,
                InheritImageAttributes = false,
                MouseClickInteractionEnabled = false,
                PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible
            };
            obj.State.AreaStyle = areaInPixels
                ? DXObjectState.TAreaStyle.AreaInPixels
                : DXObjectState.TAreaStyle.AreaInParentCoordinates;
            obj.State.Area = new RectangleF(x, y, w, h);

            bool ok = ApplySprite(obj, category, name, preserveTrim);
            if (ok)
            {
                if (colorHue.HasValue) obj.ColorHue = colorHue.Value;
                if (fallbackBorder.HasValue && fallbackBorderPx > 0)
                {
                    obj.ShaderEffect = new DXShaderEffect_Border(
                        fallbackBorder.Value, fallbackBorderPx,
                        DXShaderEffect_Border.TBorderUnit.InPixels,
                        DXShaderEffect_Border.TBorderType.Inside);
                }
            }
            else if (fallbackBg.HasValue)
            {
                obj.Image = DXImage.FromColor(fallbackBg.Value);
                if (fallbackBorder.HasValue && fallbackBorderPx > 0)
                {
                    obj.ShaderEffect = new DXShaderEffect_Border(
                        fallbackBorder.Value, fallbackBorderPx,
                        DXShaderEffect_Border.TBorderUnit.InPixels,
                        DXShaderEffect_Border.TBorderType.Inside);
                }
            }
            return obj;
        }

        public static DXObject CreateCrystalBackdrop(
            float x,
            float y,
            float w,
            float h,
            int z,
            bool areaInPixels = false,
            Color? tint = null,
            Color? borderColor = null,
            int borderPx = 1)
        {
            var obj = CreateSprite(
                x, y, w, h,
                "Interface", "PanelCrystalBackground",
                z, areaInPixels,
                colorHue: tint ?? CrystalPanelTint,
                fallbackBg: CrystalDarkBg,
                fallbackBorder: borderColor ?? BrassBorder,
                fallbackBorderPx: borderPx);
            obj.Brightness = 0.94f;
            return obj;
        }

        public static NativeActionButton CreateButton(
            NativeButtonStyle style,
            float x,
            float y,
            float w,
            float h,
            float fontSize,
            string text,
            Color textColor,
            Action onClick,
            int z = 0,
            bool areaInPixels = false,
            float hueRotation = 0f,
            Color? colorHue = null,
            string iconCategory = null,
            string iconName = null,
            Color? iconTint = null,
            float iconSizePx = 0f)
        {
            var btn = new NativeActionButton
            {
                Z = z,
                InheritImageAttributes = false,
                OnClick = onClick
            };
            btn.State.AreaStyle = areaInPixels
                ? DXObjectState.TAreaStyle.AreaInPixels
                : DXObjectState.TAreaStyle.AreaInParentCoordinates;
            btn.State.Area = new RectangleF(x, y, w, h);
            btn.SetupVisuals(
                style, w, h, fontSize, textColor, text,
                hueRotation, colorHue,
                iconCategory, iconName, iconTint, iconSizePx);
            return btn;
        }

        public static NativeProgressBar CreateProgressBar(
            float x,
            float y,
            float w,
            float h,
            int z,
            bool areaInPixels = false)
        {
            var bar = new NativeProgressBar();
            bar.Frame = CreateSprite(
                x, y, w, h,
                "Interface", "ResearchBar",
                z, areaInPixels,
                fallbackBg: Color.FromArgb(240, 12, 24, 30),
                fallbackBorder: BrassBorder,
                fallbackBorderPx: 1);

            bool hasNativeTrack = bar.Frame != null && FindProjectImage("Interface", "ResearchBar") != null;
            if (hasNativeTrack)
            {
                // Matches the inner octagonal emerald glass tube of ResearchBar.png (1168x217).
                bar.FillLeft = x + w * 0.165f;
                bar.FillTop = y + h * 0.24f;
                bar.FillMaxWidth = Math.Max(8f, w * 0.67f);
                bar.FillHeight = Math.Max(4f, h * 0.52f);
            }
            else
            {
                bar.FillLeft = x + 2f;
                bar.FillTop = y + 2f;
                bar.FillMaxWidth = Math.Max(8f, w - 4f);
                bar.FillHeight = Math.Max(4f, h - 4f);
            }

            bar.Fill = CreateSprite(
                bar.FillLeft, bar.FillTop, 4f, bar.FillHeight,
                "Interface", "GradientGreen",
                z + 1, areaInPixels,
                colorHue: Color.FromArgb(255, 165, 255, 192),
                fallbackBg: Color.FromArgb(245, 58, 212, 118));
            bar.Fill.Brightness = 1.18f;
            bar.Fill.Visible = false;
            return bar;
        }

        public static DXTextObject CreateTransparentLabel(
            float x,
            float y,
            float w,
            float h,
            float fontSize,
            FontStyle style,
            Color fg,
            ContentAlignment align,
            int z = 0,
            bool areaInPixels = false,
            string initialText = "")
        {
            var t = new DXTextObject
            {
                Z = z,
                InheritImageAttributes = false,
                MouseClickInteractionEnabled = false,
                PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible
            };
            t.State.AreaStyle = areaInPixels
                ? DXObjectState.TAreaStyle.AreaInPixels
                : DXObjectState.TAreaStyle.AreaInParentCoordinates;
            t.State.Area = new RectangleF(x, y, w, h);
            t.TextRenderer.Font = GetCachedUiFont(fontSize, style);
            t.TextRenderer.ColorText = fg;
            t.TextRenderer.TextAlign = align;
            t.TextRenderer.ColorBackground = Color.Transparent;
            t.TextRenderer.ColorAreaBorder = Color.Transparent;
            t.TextRenderer.AreaBorderWidth = 0f;
            t.TextRenderer.MakeTransparent = true;
            t.TextRenderer.SizeBottomShadow = new SizeF(1f, 1f);
            t.TextRenderer.ColorBottomShadow = Color.FromArgb(200, 0, 0, 0);
            t.Text = initialText ?? string.Empty;
            return t;
        }

        public static void SetLabelText(DXTextObject obj, string text, Color? textColor = null)
        {
            if (obj == null) return;
            string desired = text ?? string.Empty;
            bool colorChanged = textColor.HasValue && obj.TextRenderer.ColorText.ToArgb() != textColor.Value.ToArgb();
            bool textChanged = !string.Equals(obj.Text, desired, StringComparison.Ordinal);
            if (!colorChanged && !textChanged) return;

            if (textColor.HasValue) obj.TextRenderer.ColorText = textColor.Value;

            // Dispose and clear cached GPU texture before text mutation to prevent Direct3DEx skewing.
            if (!textChanged)
            {
                ResetTextSurface(obj);
                obj.Text = desired == " " ? "  " : desired + " ";
            }
            ResetTextSurface(obj);
            obj.Text = desired;
        }

        private static string _resolvedUiFontFamily;

        /// <summary>
        /// Resolves a crisp UI font that supports both Latin and CJK glyphs (for mixed-language
        /// player/lobby names) while falling back gracefully on minimal Windows installs.
        /// </summary>
        public static string ResolveUiFontFamily()
        {
            if (_resolvedUiFontFamily != null) return _resolvedUiFontFamily;
            string[] candidates = { "Microsoft YaHei", "Segoe UI", "Arial" };
            for (int i = 0; i < candidates.Length; i++)
            {
                try
                {
                    using (var f = new Font(candidates[i], 10f))
                    {
                        if (string.Equals(f.Name, candidates[i], StringComparison.OrdinalIgnoreCase))
                        {
                            _resolvedUiFontFamily = candidates[i];
                            return _resolvedUiFontFamily;
                        }
                    }
                }
                catch { }
            }
            _resolvedUiFontFamily = FontFamily.GenericSansSerif.Name;
            return _resolvedUiFontFamily;
        }

        public static void ResetTextSurface(DXTextObject obj)
        {
            if (obj == null || obj.Image == null) return;
            try { obj.Image.Dispose(); } catch { }
            obj.Image = null;
        }

        public static void SafeRemove<T>(ref T obj) where T : DXObject
        {
            if (obj == null) return;
            try
            {
                obj.Visible = false;
                if (obj is DXTextObject txt && txt.Image != null)
                {
                    try { txt.Image.Dispose(); } catch { }
                    txt.Image = null;
                }
                else if (obj is NativeActionButton btn)
                {
                    if (btn.Label != null && btn.Label.Image != null)
                    {
                        try { btn.Label.Image.Dispose(); } catch { }
                        btn.Label.Image = null;
                    }
                    btn.Image = null;
                }
                else
                {
                    // Never dispose shared atlas or DXImageColor textures on sprite DXObjects.
                    obj.Image = null;
                }
                obj.RemoveFromParent();
            }
            catch { }
            obj = null;
        }

        private static string GetButtonSpriteName(NativeButtonStyle style)
        {
            switch (style)
            {
                case NativeButtonStyle.Bar: return "ButtonBar";
                case NativeButtonStyle.RectangularSmall: return "ButtonRectangularSmall";
                case NativeButtonStyle.SquareSmall: return "ButtonSquareSmall";
                case NativeButtonStyle.BarBackground: return "ButtonBarBackground";
                default: return "ButtonBarSmall";
            }
        }
    }
}
