using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT;
using WinUIEx;


namespace FluentTaskbarKit
{
    // the material of the card: theme, system backdrop, backdrop link and grain
    public sealed partial class FlyoutWindow
    {
        // === constants ===

        // --- system acrylic preset (FlyoutMaterial.SystemAcrylic with Windows transparency on) ---
        // over a flat backdrop the controller resolves to lerp(backdrop, tint, luminosity); the native shell flyouts
        // measure as 4 percent backdrop transmission in dark and 9.4 in light (their bottom bar, the bare material)
        //
        // TintOpacity:
        // - the tint blend carries hue and saturation only, so a gray tint leaves every gray value alone and only takes
        //   the color out of what shows through
        // - set so a flat colored backdrop comes through as saturated as in the native flyouts; a small spot still
        //   shows brighter there, since their blur is wider and the radius is no controller parameter
        // - the source names its BlendEffectMode swapped, the tint layer reads as Luminosity there:
        //   https://github.com/microsoft/microsoft-ui-xaml/blob/6aed8d97fdecfe9b19d70c36bd1dacd9c6add7c1/dev/Materials/Acrylic/AcrylicBrush.cpp
        //
        // tints are the Fluent acrylic base tones, AcrylicBackgroundFillColorBaseBrush, not pre-compensated (the
        // render shift applies once to the finished composite):
        // https://github.com/microsoft/microsoft-ui-xaml/blob/6aed8d97fdecfe9b19d70c36bd1dacd9c6add7c1/dev/Materials/Acrylic/AcrylicBrush_19h1_themeresources.xaml
        private static readonly Windows.UI.Color AcrylicDarkTintColor = Windows.UI.Color.FromArgb(255, 0x20, 0x20, 0x20);
        private const float AcrylicDarkLuminosity = 0.96f;
        private const float AcrylicDarkTintOpacity = 0.5f;

        private static readonly Windows.UI.Color AcrylicLightTintColor = Windows.UI.Color.FromArgb(255, 0xF3, 0xF3, 0xF3);
        private const float AcrylicLightLuminosity = 0.902f;
        private const float AcrylicLightTintOpacity = 0f;

        // edge treatment of the link material and of the placement visual (its rounded clip)
        private const CompositionBorderMode BackdropLinkBorderMode = CompositionBorderMode.Hard;
        private const CompositionBorderMode BackdropPlacementBorderMode = CompositionBorderMode.Soft;


        // === fields ===

        // system backdrop; one of the two at a time, both null while Windows transparency is off or on Solid
        private DesktopAcrylicController? _acrylicController;
        private MicaController? _micaController;
        private SystemBackdropConfiguration? _configurationSource;

        // the material and the tint values, see Material
        private FlyoutMaterial _material = FlyoutMaterial.SystemAcrylic;
        private Windows.UI.Color _tintColor = Windows.UI.Color.FromArgb(255, 0x19, 0x19, 0x19);
        private float _tintOpacity = 0.4f;
        private float _luminosityOpacity = 0.2f;

        // the backdrop link the card material rides on, one per window (the flyouts are never closed); closing it off
        // the UI thread kills the process, so a retired one is closed here and parked in _retiredBackdropLinks, out
        // of reach of the finalizer
        private WinBackdropLink? _backdropLink;
        private static readonly List<WinBackdropLink> _retiredBackdropLinks = new();

        // the grain, created on first use; the first SetBackdrop runs from the constructor
        private AcrylicGrain? _grain;


        // === theme and backdrop ===

        // an in-app theme switch is a plain repaint, never a rebuild
        private void ApplyTheme()
        {
            if (this.Content is FrameworkElement rootElement)
            {
                rootElement.RequestedTheme = _theme;
            }

            FlyoutRootBorder.RequestedTheme = _theme;

            SetConfigurationSourceTheme();
            UpdateAcrylicProperties();
            UpdateSolidBackground();
        }

        // true while the flyout shows light: the app theme, or with Default the theme the content got from Windows
        private bool IsCurrentThemeLight()
        {
            if (_theme == ElementTheme.Light) return true;
            if (_theme == ElementTheme.Dark) return false;

            try
            {
                return this.Content is FrameworkElement fe && fe.ActualTheme == ElementTheme.Light;
            }
            catch
            {
                // no theme to read while the content is torn down; dark, the default of the flyout
                return false;
            }
        }

        // system acrylic: the preset of the theme, its fallback (what shows with Windows transparency off) the preset
        // tint, the plain window color; custom acrylic: the tint values, the tint as the fallback
        private void UpdateAcrylicProperties()
        {
            if (_acrylicController == null) return;

            if (_material == FlyoutMaterial.SystemAcrylic)
            {
                bool isLight = IsCurrentThemeLight();
                var tint = isLight ? AcrylicLightTintColor : AcrylicDarkTintColor;
                _acrylicController.TintColor = tint;
                _acrylicController.TintOpacity = isLight ? AcrylicLightTintOpacity : AcrylicDarkTintOpacity;
                _acrylicController.LuminosityOpacity = isLight ? AcrylicLightLuminosity : AcrylicDarkLuminosity;
                _acrylicController.FallbackColor = tint;
            }
            else
            {
                _acrylicController.TintColor = _tintColor;
                _acrylicController.TintOpacity = _tintOpacity;
                _acrylicController.LuminosityOpacity = _luminosityOpacity;
                _acrylicController.FallbackColor = _tintColor;
            }
        }

        // paints the surfaces for the current backdrop, three exclusive cases in this order:
        // 1. a backdrop controller is attached; root and footer transparent, the body keeps its translucent lift
        // 2. Solid, or Custom Acrylic with Windows transparency off; the root takes the tint color, the body the same
        //    lift
        // 3. otherwise (Mica or System Acrylic with Windows transparency off); every surface its own flat opaque color,
        //    no overlay, so each one can be calibrated on its own
        // colors come from the theme dictionary of the window; (the XAML {ThemeResource} is only the first paint, a
        // local value from here outranks it)
        private void UpdateSolidBackground()
        {
            bool isLight = IsCurrentThemeLight();
            var themeDictionary = (ResourceDictionary)FlyoutWindowRoot.Resources
                .ThemeDictionaries[isLight ? "Light" : "Default"];

            var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            var bodyOverlay = (Brush)themeDictionary["FlyoutBodyBackground"];
            bool onGlass = _acrylicController != null || _micaController != null;

            if (onGlass)
            {
                FlyoutRootBorder.Background = transparent;
                FooterBorder.Background = transparent;
                BodySurface.Background = bodyOverlay;
            }
            else if (_material is FlyoutMaterial.Solid or FlyoutMaterial.CustomAcrylic)
            {
                FlyoutRootBorder.Background = new SolidColorBrush(_tintColor);
                FooterBorder.Background = transparent;
                BodySurface.Background = bodyOverlay;
            }
            else
            {
                FlyoutRootBorder.Background = (Brush)themeDictionary["FlyoutWindowBackground"];
                FooterBorder.Background = (Brush)themeDictionary["FlyoutFooterBackground"];
                BodySurface.Background = transparent;
            }

            // both strokes are translucent: the card stroke the same in every mode, the separator with its own alpha
            // on glass, tuned against the material instead of the opaque surfaces
            FlyoutRootBorder.BorderBrush = (Brush)themeDictionary["FlyoutWindowBorderBrush"];
            FooterBorder.BorderBrush = (Brush)themeDictionary[
                onGlass ? "FlyoutFooterSeparatorOnGlassBrush" : "FlyoutFooterSeparatorBrush"];

            // the grain belongs to the system acrylic look, so it shows there only (a controller means Windows
            // transparency is on)
            Grain.Show(_acrylicController != null && _material == FlyoutMaterial.SystemAcrylic,
                FlyoutRootBorder.ActualWidth, GrainHeightDip(FlyoutRootBorder.ActualHeight));
            AnchorGrain(_shadowCardRectPx);

            // the shadow opacities follow the theme
            RenderCardShadow();
        }

        // the backdrop for the material and the Windows transparency state; without transparency no controller,
        // UpdateSolidBackground paints the flat surfaces instead
        // Mica only samples the wallpaper and shows next to nothing on a small flyout; System Acrylic is the look of
        // the Windows flyouts
        private void SetBackdrop()
        {
            DispatcherQueue.EnsureSystemDispatcherQueue();

            if (_configurationSource == null)
            {
                _configurationSource = new SystemBackdropConfiguration { IsInputActive = true };
            }

            SetConfigurationSourceTheme();

            _acrylicController?.Dispose();
            _acrylicController = null;
            _micaController?.Dispose();
            _micaController = null;
            this.SystemBackdrop = null;

            bool isAcrylic = _material is FlyoutMaterial.SystemAcrylic or FlyoutMaterial.CustomAcrylic;
            if (IsTransparencyEnabled && isAcrylic && DesktopAcrylicController.IsSupported())
            {
                _acrylicController = new DesktopAcrylicController();
                // Base is the variant the Windows 11 shell surfaces use:
                // https://learn.microsoft.com/windows/windows-app-sdk/api/winrt/microsoft.ui.composition.systembackdrops.desktopacrylickind
                _acrylicController.Kind = DesktopAcrylicKind.Base;
                AddBackdropTarget(_acrylicController);
                _acrylicController.SetSystemBackdropConfiguration(_configurationSource);

                UpdateAcrylicProperties();
            }
            else if (IsTransparencyEnabled && _material == FlyoutMaterial.Mica && MicaController.IsSupported())
            {
                _micaController = new MicaController();
                AddBackdropTarget(_micaController);
                _micaController.SetSystemBackdropConfiguration(_configurationSource);
            }

            // the card window stays transparent under the link material, the window level one only without a
            // controller
            if (UsesCardWindow || (_acrylicController == null && _micaController == null))
            {
                this.SystemBackdrop = new TransparentTintBackdrop();
            }

            UpdateSolidBackground();

            // a retired link switches the construction, which moves the window around the card
            if (_isPlaced && _isPlacedAsCardWindow != UsesCardWindow)
            {
                ApplyPlacement(ComputePlacement());
            }
            else
            {
                UpdateShadowPolicy();
            }
        }

        // the link when there is one, the window otherwise; a link the controller refuses is retired, so the flyout
        // falls back to the window level construction for good (SetBackdrop then re-places the window)
        private void AddBackdropTarget(ISystemBackdropControllerWithTargets controller)
        {
            if (_backdropLink != null)
            {
                try
                {
                    controller.AddSystemBackdropTarget(_backdropLink.Target);
                    return;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[BackdropLink] target refused: 0x{ex.HResult:X8} {ex.Message}");
                    RetireBackdropLink();
                }
            }

            controller.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
        }

        // the backdrop controller takes the theme of the flyout, which need not be the one of Windows
        private void SetConfigurationSourceTheme()
        {
            if (_configurationSource == null) return;

            _configurationSource.Theme = IsCurrentThemeLight()
                ? SystemBackdropTheme.Light
                : SystemBackdropTheme.Dark;
        }


        // === backdrop link ===

        // creates the link and hangs its visual behind the card; without it the flyout keeps the window level
        // construction
        private void EnsureBackdropLink()
        {
            if (_backdropLink != null) return;

            WinBackdropLink? link = null;
            try
            {
                var compositor = ElementCompositionPreview.GetElementVisual(FlyoutBackdropHost).Compositor;
                link = WinBackdropLink.Create(compositor);
                link.BorderMode = BackdropLinkBorderMode;
                link.PlacementVisual.BorderMode = BackdropPlacementBorderMode;

                ElementCompositionPreview.SetElementChildVisual(FlyoutBackdropHost, link.PlacementVisual);
                FlyoutBackdropHost.SizeChanged += FlyoutBackdropHost_SizeChanged;

                _backdropLink = link;
                Debug.WriteLine($"[BackdropLink] created via {link.ActivationRoute}");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[BackdropLink] failed: 0x{ex.HResult:X8} {ex.GetType().Name}: {ex.Message}");
                if (link != null) RetireLink(link);
            }
        }

        // the material stops inside the card stroke, so the stroke lies over the backdrop and the shadow like the
        // native one; sizes are in dip, the inset follows the pixel snapped stroke (a scale change resizes the host)
        private void FlyoutBackdropHost_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_backdropLink == null) return;

            var visual = _backdropLink.PlacementVisual;
            float width = (float)e.NewSize.Width;
            float height = (float)e.NewSize.Height;
            visual.Size = new Vector2(width, height);

            double scale = FlyoutBackdropHost.XamlRoot?.RasterizationScale ?? 1.0;
            float inset = (float)(CardStrokePx(scale) / scale);
            // the corners 1 px tighter: clip and stroke antialias the same corner pixels, and their partial coverages
            // left a hairline of backdrop between them; this way the material reaches under the stroke edge there
            var radius = new Vector2(CardCornerRadiusDip - inset - (float)(1.0 / scale));
            visual.Clip = visual.Compositor.CreateRectangleClip(
                inset, inset, width - inset, height - inset, radius, radius, radius, radius);
        }

        // the card stroke in physical px; layout rounding snaps the 1 dip stroke to whole pixels (2 at 175 percent),
        // so material and shadow cut-out start behind that
        private static double CardStrokePx(double scale) => Math.Max(1.0, Math.Round(CardBorderDip * scale));

        // drops the link for good: no controller may target it from here on (UI thread only, see _backdropLink)
        private void RetireBackdropLink()
        {
            if (_backdropLink == null) return;

            var link = _backdropLink;
            _backdropLink = null;
            FlyoutBackdropHost.SizeChanged -= FlyoutBackdropHost_SizeChanged;

            try
            {
                ElementCompositionPreview.SetElementChildVisual(FlyoutBackdropHost, null);
            }
            catch
            {
                // the visual stays under its host; the link is retired all the same
            }

            RetireLink(link);
        }

        // parks a link and closes it, see _backdropLink
        private static void RetireLink(WinBackdropLink link)
        {
            _retiredBackdropLinks.Add(link);
            try
            {
                link.Close();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[BackdropLink] close failed: 0x{ex.HResult:X8} {ex.Message}");
            }
        }

        // the card construction, whenever the link exists: the window is transparent, the material rides the card
        private bool UsesCardWindow => _backdropLink != null;


        // === acrylic grain ===

        // the grain of the card
        private AcrylicGrain Grain => _grain ??= new AcrylicGrain(FlyoutNoiseHost, FlyoutNoiseOverlay, FlyoutRootBorder);

        // the grain is sized for the tallest card at once, so a height change does not grow a new bitmap on every
        // frame
        private void FlyoutRootBorder_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!Grain.IsVisible) return;

            Grain.Ensure(e.NewSize.Width, GrainHeightDip(e.NewSize.Height));
            AnchorGrain(_shadowCardRectPx);
        }

        // the height the grain is drawn for: the tallest card of the placement, at least the card now
        private double GrainHeightDip(double cardHeightDip) =>
            _shadowScale > 0 ? Math.Max(cardHeightDip, _placement.TallestCardHeightPx / _shadowScale) : cardHeightDip;

        // the grain sits on the fixed card edge, the one a height change never moves, so it stands still while the
        // card grows; (the bitmap is larger than the card, the rounded card clips it)
        private void AnchorGrain(RectInt32 card)
        {
            if (_shadowScale <= 0 || double.IsNaN(FlyoutNoiseOverlay.Height)) return;

            double top = !_placement.GrowsDown
                ? ((card.Height - FlyoutNoiseOverlay.Height) / _shadowScale) - (2 * CardBorderDip)
                : 0;
            Canvas.SetTop(FlyoutNoiseOverlay, top);
        }
    }
}
