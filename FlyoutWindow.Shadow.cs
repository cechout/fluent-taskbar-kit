using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.UI.ViewManagement;


namespace FluentTaskbarKit
{
    // the shadow of the card: the DWM shadow policy and the drawn shadow in the window margin
    public sealed partial class FlyoutWindow
    {
        // === constants ===

        // the Windows shell shadow (Quick Settings), fitted over every margin pixel of a 1022 px card at 175 percent:
        // - three layers composed as 1 - (1 - a1)(1 - a2)(1 - a3), each a box around the card with Gaussian blurred
        //   edges
        // - same geometry in both themes, light about half as strong
        // - only with Windows transparency on, the shell draws none without it
        //
        // the third layer fades the sides out toward the top, over a stretch that grows with the card height, so its
        // top edge scales
        private const double ShadowFitScale = 1.75;
        private const double ShadowFitCardHeightPx = 1022;
        private static readonly ShadowLayer[] CardShadowLayers =
        [
            // tight
            new(SigmaXPx: 5.91, SpreadXPx: -5.76, TopPx: 8.80, TopSigmaPx: 5.91, BottomPx: -2.72, BottomSigmaPx: 5.91,
                TopScalesWithHeight: false, DarkOpacity: 0.685, LightOpacity: 0.277),
            // wide, further down
            new(SigmaXPx: 13.08, SpreadXPx: -9.60, TopPx: 30.32, TopSigmaPx: 13.08, BottomPx: 11.12, BottomSigmaPx: 13.08,
                TopScalesWithHeight: false, DarkOpacity: 0.314, LightOpacity: 0.151),
            // side ramp
            new(SigmaXPx: 10.35, SpreadXPx: 1.25, TopPx: 185.16, TopSigmaPx: 78.09, BottomPx: 8.40, BottomSigmaPx: 14.94,
                TopScalesWithHeight: true, DarkOpacity: 0.150, LightOpacity: 0.080),
        ];

        // one layer, in px at ShadowFitScale: the card rect grown sideways by SpreadXPx, its top edge moved down by
        // TopPx and its bottom edge by BottomPx, each edge blurred with its own sigma
        private readonly record struct ShadowLayer(
            double SigmaXPx, double SpreadXPx, double TopPx, double TopSigmaPx, double BottomPx, double BottomSigmaPx,
            bool TopScalesWithHeight, double DarkOpacity, double LightOpacity);


        // === fields ===

        // geometry from SetCardHeight, in physical px; the card rect is window local
        private SizeInt32 _shadowWindowSizePx;
        private RectInt32 _shadowCardRectPx;
        private double _shadowScale;

        // what the current bitmap was rendered for, so an unchanged open does not render again
        private (SizeInt32 Window, RectInt32 Card, double Scale, bool IsLight) _shadowRenderedFor;


        // === shadow policy ===

        // reads the Windows transparency state and follows its changes
        private void InitializeShadowPolicy()
        {
            try
            {
                _uiSettings = new UISettings();
                _uiSettings.AdvancedEffectsEnabledChanged += OnTransparencyChanged;
                UpdateShadowPolicy();
            }
            catch
            {
                // UISettings unavailable; no shadow policy
            }
        }

        // Windows transparency switched; the material comes and goes with it (raised off the ui thread)
        private void OnTransparencyChanged(UISettings sender, object args)
        {
            if (!FollowsTransparency) return;
            this.DispatcherQueue.TryEnqueue(SetBackdrop);
        }

        // true while Windows transparency is on
        private bool IsTransparencyEnabled => _uiSettings != null && _uiSettings.AdvancedEffectsEnabled;

        // the DWM corners, frame and shadow of the window, for the construction and the transparency state now
        private void UpdateShadowPolicy()
        {
            if (_hwnd == IntPtr.Zero) return;

            // rounded: Windows transparency on, DWM rounds the corners and clips the acrylic
            // flat: transparency off or the card window, in both states; no DWM rounding, the XAML border draws the
            // 8px corners and the card its border
            bool isRounded = IsTransparencyEnabled && !UsesCardWindow;

            int cornerPreference = isRounded ? DWMWCP_ROUND : DWMWCP_DONOTROUND;
            DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPreference, sizeof(int));

            var margins = new MARGINS { cxLeftWidth = 0, cxRightWidth = 0, cyTopHeight = isRounded ? 1 : 0, cyBottomHeight = 0 };
            DwmExtendFrameIntoClientArea(_hwnd, ref margins);

            // no DWM shadow in either state
            int policy = DWMNCRP_DISABLED;
            DwmSetWindowAttribute(_hwnd, DWMWA_NCRENDERING_POLICY, ref policy, sizeof(int));

            if (!isRounded)
            {
                int borderColor = DWMWA_COLOR_NONE;
                DwmSetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
            }

            SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }


        // === card shadow ===

        // draws the shadow bitmap for the window size, the card rect, the scale and the theme now;
        // hidden on the window level construction and with Windows transparency off
        private void RenderCardShadow()
        {
            bool show = UsesCardWindow && IsTransparencyEnabled && _shadowWindowSizePx.Width > 0 && _shadowScale > 0;
            FlyoutShadowImage.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) return;

            bool isLight = IsCurrentThemeLight();
            var renderFor = (_shadowWindowSizePx, _shadowCardRectPx, _shadowScale, isLight);
            if (FlyoutShadowImage.Source != null && renderFor == _shadowRenderedFor) return;

            int width = _shadowWindowSizePx.Width;
            int height = _shadowWindowSizePx.Height;
            var card = _shadowCardRectPx;
            double fitToWindow = _shadowScale / ShadowFitScale;

            // transmission per pixel, multiplied up layer by layer; a blurred rect is separable, so each layer is one
            // profile across and one down
            var transmission = new double[width * height];
            Array.Fill(transmission, 1.0);

            double heightScale = card.Height / (ShadowFitCardHeightPx * fitToWindow);

            // the rows the window region shows, the card and its margins; the rest of the strip stays clear
            int firstRow = Math.Max(0, card.Y - _cardShadowMarginPx);
            int lastRow = Math.Min(height, card.Y + card.Height + _cardShadowBottomPx);

            foreach (var layer in CardShadowLayers)
            {
                double topScale = layer.TopScalesWithHeight ? fitToWindow * heightScale : fitToWindow;
                double spreadX = layer.SpreadXPx * fitToWindow;
                double sigmaX = layer.SigmaXPx * fitToWindow;
                double opacity = isLight ? layer.LightOpacity : layer.DarkOpacity;

                var across = BlurredEdgeProfile(width,
                    card.X - spreadX, sigmaX,
                    card.X + card.Width + spreadX, sigmaX);
                var down = BlurredEdgeProfile(height,
                    card.Y + (layer.TopPx * topScale), layer.TopSigmaPx * topScale,
                    card.Y + card.Height + (layer.BottomPx * fitToWindow), layer.BottomSigmaPx * fitToWindow);

                for (int y = firstRow; y < lastRow; y++)
                {
                    double row = opacity * down[y];
                    if (row <= 0) continue;

                    int offset = y * width;
                    for (int x = 0; x < width; x++)
                    {
                        transmission[offset + x] *= 1.0 - (row * across[x]);
                    }
                }
            }

            // black with alpha, premultiplied; cut out under the material, inside the card stroke (the stroke lies
            // over the shadow, as on the native flyouts), antialiased along the rounded edge
            double inset = CardStrokePx(_shadowScale);
            double radius = (CardCornerRadiusDip * _shadowScale) - inset;
            var pixels = new byte[width * height * 4];
            for (int y = firstRow; y < lastRow; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    double alpha = 1.0 - transmission[(y * width) + x];
                    alpha *= 1.0 - RoundedRectCoverage(x + 0.5, y + 0.5, card, inset, radius);
                    pixels[(((y * width) + x) * 4) + 3] = (byte)Math.Round(Math.Clamp(alpha, 0.0, 1.0) * 255.0);
                }
            }

            var bitmap = new WriteableBitmap(width, height);
            using (var stream = bitmap.PixelBuffer.AsStream())
            {
                stream.Write(pixels, 0, pixels.Length);
            }
            bitmap.Invalidate();

            // one bitmap pixel per physical pixel: sized in bitmap pixels, scaled to dip by the transform
            FlyoutShadowImage.Width = width;
            FlyoutShadowImage.Height = height;
            FlyoutShadowImage.RenderTransform = new ScaleTransform { ScaleX = 1.0 / _shadowScale, ScaleY = 1.0 / _shadowScale };
            FlyoutShadowImage.Source = bitmap;
            _shadowRenderedFor = renderFor;
        }

        // during a height change the last shadow bitmap follows the card edges, a render per frame is too slow; a
        // nine grid keeps the shadow above and below the card with its corners unscaled and stretches only the sides
        // between (grid and image in bitmap pixels, scaled down by its transform; a grid in pixels on an image in dip
        // is too large by the scale, and the stretched shadow fades)
        private void StretchCardShadow()
        {
            var rendered = _shadowRenderedFor.Card;
            if (FlyoutShadowImage.Source == null || rendered.Height <= 0) return;

            double scale = _shadowScale;
            int capPx = (int)Math.Ceiling(CardCornerRadiusDip * scale) + 2;
            FlyoutShadowImage.NineGrid = new Thickness(
                0, rendered.Y + capPx, 0, _shadowWindowSizePx.Height - (rendered.Y + rendered.Height) + capPx);

            int topDeltaPx = _shadowCardRectPx.Y - rendered.Y;
            int bottomDeltaPx = (_shadowCardRectPx.Y + _shadowCardRectPx.Height) - (rendered.Y + rendered.Height);
            Canvas.SetTop(FlyoutShadowImage, topDeltaPx / scale);
            FlyoutShadowImage.Height = _shadowWindowSizePx.Height - topDeltaPx + bottomDeltaPx;
        }


        // === shadow math ===

        // a box from start to end, each edge blurred with its own Gaussian, sampled at the pixel centers
        private static double[] BlurredEdgeProfile(int length, double start, double startSigma, double end, double endSigma)
        {
            var profile = new double[length];
            for (int i = 0; i < length; i++)
            {
                double center = i + 0.5;
                profile[i] = Math.Max(0.0, NormalCdf((center - start) / startSigma) - NormalCdf((center - end) / endSigma));
            }
            return profile;
        }

        // how much of the pixel at the point the rect, shrunk by inset, covers, from the signed distance to its
        // rounded outline
        private static double RoundedRectCoverage(double px, double py, RectInt32 rect, double inset, double radius)
        {
            double centerX = rect.X + (rect.Width / 2.0);
            double centerY = rect.Y + (rect.Height / 2.0);
            double halfWidth = (rect.Width / 2.0) - inset;
            double halfHeight = (rect.Height / 2.0) - inset;
            double qx = Math.Abs(px - centerX) - (halfWidth - radius);
            double qy = Math.Abs(py - centerY) - (halfHeight - radius);
            double outside = Math.Sqrt(Math.Pow(Math.Max(qx, 0), 2) + Math.Pow(Math.Max(qy, 0), 2));
            double distance = outside + Math.Min(Math.Max(qx, qy), 0) - radius;
            return Math.Clamp(0.5 - distance, 0.0, 1.0);
        }

        // standard normal cumulative distribution; Abramowitz and Stegun 7.1.26 for erf, error below 1.5e-7
        private static double NormalCdf(double z)
        {
            double x = Math.Abs(z) / Math.Sqrt(2.0);
            double t = 1.0 / (1.0 + (0.3275911 * x));
            double polynomial = t * (0.254829592 + (t * (-0.284496736 + (t * (1.421413741 + (t * (-1.453152027 + (t * 1.061405429))))))));
            double erf = 1.0 - (polynomial * Math.Exp(-x * x));
            return z >= 0 ? 0.5 * (1.0 + erf) : 0.5 * (1.0 - erf);
        }
    }
}
