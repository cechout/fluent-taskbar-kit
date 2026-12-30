using System;
using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Windows.Graphics;


namespace FluentTaskbarKit
{
    // where the window and the card go: the placement at the anchor, the card height and its change
    public sealed partial class FlyoutWindow
    {
        // === constants ===

        // in dip
        private const int FlyoutMarginDip = 12; // to the taskbar and to the screen edges
        public const int BesideGapDip = 12; // between a flyout opened beside another one and that one (first cut)

        // the window is the card plus a transparent margin the shadow falls into, on every side; larger below the
        // card when no taskbar is there to cut the shadow, so it fades out in full
        private const int CardShadowMarginDip = 12;
        private const int CardShadowFalloffMarginDip = 32;

        // where the window lies while it builds and measures its content before the first placement, off every screen;
        // in px
        private static readonly RectInt32 OffScreenRect = new(-32000, -32000, 400, 400);


        // === fields ===

        private bool _isPlaced; // set once ApplyPlacement has placed the window

        // the placement the window was sized for and the card height inside it, in px
        private Placement _placement;
        private int _cardHeightPx;

        // the window margins around the card, in px: above and beside it, and below it; (they bound the window region)
        private int _cardShadowMarginPx;
        private int _cardShadowBottomPx;

        // the card height change in flight, in px; one step per rendered frame
        private int _heightFromPx;
        private int _heightToPx;
        private bool _isHeightAnimating;
        private readonly Stopwatch _heightClock = new();

        // the step of a height change the app drives (see AnimateHeight); null while the card interpolates on its own
        private Action<double>? _heightFrame;

        // the construction the current geometry was placed for, see UsesCardWindow
        private bool _isPlacedAsCardWindow;

        // the window on screen, in px; set by MoveWindow
        private RectInt32 _windowRect;
        private bool _hasWindowRect;


        // === placement ===

        // the strip of screen the card can take, in px: the window is this strip grown by the shadow margins; the
        // card sits on its fixed edge at AnchorPx (strip local) and grows away from it, down or up, by at most
        // MaxCardHeightPx; set per placement
        private readonly record struct Placement(
            RectInt32 Strip, FlyoutEdge Edge, double Scale, IntPtr TaskbarHwnd,
            int AnchorPx, bool GrowsDown, int MaxCardHeightPx, int TallestCardHeightPx);

        // the card next to its anchor, on the desktop side of the taskbar edge (the taskbar flyout of FluentSensors):
        // - along the taskbar per Alignment, FlyoutMarginDip off the taskbar, clamped to the work area
        // - capped at the work area less the margin at both ends, floored at MinCardHeightDip
        // - beside a vertical taskbar the card grows away from the anchored end, or to the other side when the tallest
        //   card would leave the work area there
        //
        // the strip spans the whole height the card can take under the cap, so a new card height while open only
        // moves XAML margins (a window resized while shown draws each new frame at the content position of the frame
        // before for a moment, which reads as a jitter)
        private Placement ComputePlacement()
        {
            if (Beside != null) return ComputeBesidePlacement(Beside);

            var anchor = AnchorProvider?.Invoke() ?? DefaultAnchor();
            var bar = anchor.Taskbar;
            var edge = anchor.Edge;
            var target = anchor.Target;
            double scale = anchor.Scale;
            var work = DisplayArea.GetFromRect(bar, DisplayAreaFallback.Primary).WorkArea;

            int margin = Px(FlyoutMarginDip, scale);
            int width = Px(_widthDip, scale);

            int available = edge switch
            {
                FlyoutEdge.Top => (work.Y + work.Height - margin) - (bar.Y + bar.Height + margin),
                FlyoutEdge.Left or FlyoutEdge.Right => work.Height - (2 * margin),
                _ => (bar.Y - margin) - (work.Y + margin)
            };
            int maxHeight = Math.Max(Px(MinCardHeightDip, scale), available);

            // the card at its shortest, the one anchored, and at its tallest; without a range the cap for both
            int tallest = maxHeight;
            int current = maxHeight;
            if (CardHeightRange?.Invoke(scale) is var (shortestPx, tallestPx))
            {
                tallest = Math.Min(maxHeight, tallestPx);
                current = Math.Min(tallest, shortestPx);
            }

            int x;
            int cardTop; // of the tallest card
            int stripTop;
            bool growsDown;

            if (edge is FlyoutEdge.Left or FlyoutEdge.Right)
            {
                x = edge == FlyoutEdge.Left ? bar.X + bar.Width + margin : bar.X - margin - width;

                // the current card is anchored, the tallest extends from it toward the side it grows into
                int closedTop = Alignment switch
                {
                    FlyoutAlignment.Left => target.Y,
                    FlyoutAlignment.Right => target.Y + target.Height - current,
                    _ => (target.Y + (target.Y + target.Height)) / 2 - (current / 2)
                };

                // inside the work area; the top edge wins when both do not fit
                int topLimit = work.Y + margin;
                int bottomLimit = work.Y + work.Height - margin;
                closedTop = Math.Max(topLimit, Math.Min(closedTop, bottomLimit - current));

                // away from the anchored target end (up from the bottom one, down otherwise), and to the other side
                // when the tallest card would leave the work area there
                int growUpTop = closedTop + current - tallest;
                bool fitsUp = growUpTop >= topLimit;
                bool fitsDown = closedTop + tallest <= bottomLimit;
                bool growsUp = Alignment == FlyoutAlignment.Right ? fitsUp || !fitsDown : !fitsDown && fitsUp;

                growsDown = !growsUp;
                cardTop = growsUp ? growUpTop : closedTop;
                cardTop = Math.Max(topLimit, Math.Min(cardTop, bottomLimit - tallest));
                stripTop = work.Y + margin;
            }
            else
            {
                // Left and Right line up with the matching target edge, Center lines up the centers
                x = Alignment switch
                {
                    FlyoutAlignment.Left => target.X,
                    FlyoutAlignment.Right => target.X + target.Width - width,
                    _ => (target.X + (target.X + target.Width)) / 2 - (width / 2)
                };

                // inside the work area; the left edge wins when both do not fit, the cap already keeps the far edge
                int rightLimit = work.X + work.Width - width - margin;
                int leftLimit = work.X + margin;
                x = Math.Max(leftLimit, Math.Min(x, rightLimit));

                growsDown = edge == FlyoutEdge.Top;
                cardTop = growsDown ? bar.Y + bar.Height + margin : bar.Y - margin - tallest;
                stripTop = growsDown ? bar.Y + bar.Height + margin : bar.Y - margin - maxHeight;
            }

            stripTop = Math.Min(stripTop, cardTop);
            int stripBottom = Math.Max(stripTop + maxHeight, cardTop + tallest);
            int anchorPx = (growsDown ? cardTop : cardTop + tallest) - stripTop;
            int room = growsDown ? stripBottom - stripTop - anchorPx : anchorPx;

            return new Placement(
                new RectInt32(x, stripTop, width, stripBottom - stripTop), edge, scale, anchor.TaskbarHwnd,
                anchorPx, growsDown, Math.Min(maxHeight, room), tallest);
        }

        // beside the card of the other flyout, see Beside: the bottom edges in line (inside the work area), the card
        // growing up by at most the work area; the edge is the side of the other card, so the card slides out from
        // under it
        private Placement ComputeBesidePlacement(FlyoutWindow other)
        {
            var card = other.CardScreenRect;
            double scale = other.Scale;
            var work = DisplayArea.GetFromRect(card, DisplayAreaFallback.Primary).WorkArea;

            int margin = Px(FlyoutMarginDip, scale);
            int gap = Px(BesideGapDip, scale);
            int width = Px(_widthDip, scale);

            bool isLeft = card.X - gap - width >= work.X + margin;
            int x = isLeft ? card.X - gap - width : card.X + card.Width + gap;
            int top = work.Y + margin;
            int bottom = Math.Min(work.Y + work.Height - margin, card.Y + card.Height);
            int maxHeight = Math.Max(Px(MinCardHeightDip, scale), bottom - top);

            return new Placement(
                new RectInt32(x, bottom - maxHeight, width, maxHeight), isLeft ? FlyoutEdge.Right : FlyoutEdge.Left, scale,
                other._placement.TaskbarHwnd, maxHeight, false, maxHeight, maxHeight);
        }

        // the notification area end of the primary taskbar; the taskbar is the side the work area is inset from (an
        // auto hidden one insets nothing and counts as the bottom, a bar of no depth)
        private static FlyoutAnchor DefaultAnchor()
        {
            var display = DisplayArea.Primary;
            var work = display.WorkArea;
            var outer = display.OuterBounds;
            var edge = TaskbarEdgeOf(work, outer);
            int workRight = work.X + work.Width;
            int workBottom = work.Y + work.Height;

            var bar = edge switch
            {
                FlyoutEdge.Top => new RectInt32(outer.X, outer.Y, outer.Width, work.Y - outer.Y),
                FlyoutEdge.Left => new RectInt32(outer.X, outer.Y, work.X - outer.X, outer.Height),
                FlyoutEdge.Right => new RectInt32(workRight, outer.Y, outer.X + outer.Width - workRight, outer.Height),
                _ => new RectInt32(outer.X, workBottom, outer.Width, outer.Y + outer.Height - workBottom)
            };

            // the far end of the taskbar, where the notification area is
            var target = edge is FlyoutEdge.Left or FlyoutEdge.Right
                ? new RectInt32(bar.X, workBottom, bar.Width, 0)
                : new RectInt32(workRight, bar.Y, 0, bar.Height);

            return new FlyoutAnchor(FindWindow(TaskbarClassName, null), bar, edge, target, ScaleAt(work));
        }

        // places the window for the anchor now; the card slides toward the taskbar edge of that placement
        private void PlaceAtAnchor()
        {
            var placement = ComputePlacement();
            _slideDirection = SlideDirectionOf(placement.Edge);
            ApplyPlacement(placement);
        }

        // the window around the card: on the card construction the strip, grown by the shadow margin, the larger one
        // below unless the taskbar sits there and cuts the shadow at its edge; the window level construction is the
        // card itself
        private void ApplyPlacement(Placement placement)
        {
            double scale = placement.Scale;
            var strip = placement.Strip;

            _placement = placement;
            _isPlacedAsCardWindow = UsesCardWindow;
            _cardShadowMarginPx = _isPlacedAsCardWindow ? Px(CardShadowMarginDip, scale) : 0;
            _cardShadowBottomPx = !_isPlacedAsCardWindow ? 0 : Px(
                placement.Edge == FlyoutEdge.Bottom ? CardShadowMarginDip : CardShadowFalloffMarginDip, scale);
            _shadowScale = scale;
            _isPlaced = true;

            PlacementChanged?.Invoke();

            if (_isPlacedAsCardWindow)
            {
                MoveWindow(new RectInt32(
                    strip.X - _cardShadowMarginPx,
                    strip.Y - _cardShadowMarginPx,
                    strip.Width + (2 * _cardShadowMarginPx),
                    strip.Height + _cardShadowMarginPx + _cardShadowBottomPx));
            }

            UpdateShadowPolicy();
            if (_isHeightAnimating) StopCardHeightAnimation();
            UpdateCardHeight(animate: false);
        }

        // moves the window only when its rect changes, a reopen at the same place leaves it alone
        private void MoveWindow(RectInt32 rect)
        {
            if (_hasWindowRect && rect == _windowRect) return;

            _windowRect = rect;
            _hasWindowRect = true;
            _shadowWindowSizePx = new SizeInt32(rect.Width, rect.Height);
            _appWindow.MoveAndResize(rect);
        }

        // clips the window to the card and its shadow margin, so the rest of the strip lets clicks through to the
        // desktop; null lifts it while the card changes its height
        private void SetCardWindowRegion(RectInt32? card)
        {
            if (card is not RectInt32 rect)
            {
                SetWindowRgn(_hwnd, IntPtr.Zero, true);
                return;
            }

            int top = Math.Max(0, rect.Y - _cardShadowMarginPx);
            int bottom = Math.Min(_windowRect.Height, rect.Y + rect.Height + _cardShadowBottomPx);

            // the window owns the region from here on
            SetWindowRgn(_hwnd, CreateRectRgn(0, top, _windowRect.Width, bottom), true);
        }


        // === card height ===

        // the card at the given height inside the still window, on its fixed edge; the window level construction
        // moves the window instead
        private void SetCardHeight(int heightPx)
        {
            _cardHeightPx = heightPx;
            double scale = _placement.Scale;
            var strip = _placement.Strip;
            int cardY = _placement.GrowsDown ? _placement.AnchorPx : _placement.AnchorPx - heightPx;

            if (!_isPlacedAsCardWindow)
            {
                MoveWindow(new RectInt32(strip.X, strip.Y + cardY, strip.Width, heightPx));
                FlyoutRootBorder.Margin = new Thickness(0);
                FlyoutBackdropHost.Margin = new Thickness(0);
                _shadowCardRectPx = new RectInt32(0, 0, strip.Width, heightPx);
                AnchorGrain(_shadowCardRectPx);
                RenderCardShadow();
                return;
            }

            // the same pixels as XAML margin, so the card lands on exactly this rect
            var card = new RectInt32(_cardShadowMarginPx, _cardShadowMarginPx + cardY, strip.Width, heightPx);
            var cardMargin = new Thickness(
                card.X / scale,
                card.Y / scale,
                (_windowRect.Width - card.X - card.Width) / scale,
                (_windowRect.Height - card.Y - card.Height) / scale);
            FlyoutRootBorder.Margin = cardMargin;
            FlyoutBackdropHost.Margin = cardMargin;
            _shadowCardRectPx = card;
            AnchorGrain(card);

            if (_isHeightAnimating)
            {
                StretchCardShadow();
                return;
            }

            Canvas.SetTop(FlyoutShadowImage, 0);
            FlyoutShadowImage.NineGrid = new Thickness(0);
            FlyoutShadowImage.Height = _shadowWindowSizePx.Height;
            RenderCardShadow();
            SetCardWindowRegion(card);
        }

        // the card height the shown page asks for, capped at the tallest card; a measured page is held at the body
        // height of that card, so its layout stays put while the card moves to it
        private void UpdateCardHeight(bool animate)
        {
            if (!_isPlaced) return;

            var layer = _layers[^1];
            int heightPx;

            if (IsRequestedHeight(layer))
            {
                heightPx = Math.Min(CurrentCardHeightPx(_placement.Scale) ?? 0, _placement.MaxCardHeightPx);
            }
            else
            {
                double scale = _placement.Scale;
                int strokePx = (int)CardStrokePx(scale);

                // rounded up and with the stroke in whole pixels, as layout rounding draws it, so the body never
                // falls a pixel short and scrolls
                double naturalDip = MeasureLayerHeightDip(layer);
                double footerDip = MeasureFooterHeightDip() + MeasureShelfHeightDip();
                heightPx = (int)Math.Ceiling((naturalDip + footerDip) * scale) + (2 * strokePx);
                heightPx = Math.Min(heightPx, _placement.MaxCardHeightPx);

                double bodyDip = ((heightPx - (2 * strokePx)) / scale) - footerDip;
                layer.Root.Height = Math.Max(0, bodyDip);
                bool isScrolling = naturalDip > bodyDip + 0.5;
                if (layer.TopLine != null) layer.TopLine.Visibility = isScrolling ? Visibility.Visible : Visibility.Collapsed;
                else layer.Header?.ShowLine(isScrolling);
            }

            if (animate && _isPlacedAsCardWindow && heightPx != _cardHeightPx)
            {
                AnimateCardHeight(heightPx);
                return;
            }

            StopCardHeightAnimation();
            SetCardHeight(heightPx);
        }

        // the card height the root page asks for in px, see CardHeightRequest; null when it is measured
        private int? CurrentCardHeightPx(double scale)
        {
            if (_layers[^1] != _layers[0]) return null;
            return CardHeightRequest?.Invoke(scale);
        }

        // the height a page asks for at the card width: page header, fixed top and content
        private double MeasureLayerHeightDip(PageLayer layer)
        {
            double height = MeasureHeightDip(layer.Presenter);
            if (layer.Header != null) height += MeasureHeightDip(layer.Header);
            if (layer.Top != null) height += MeasureHeightDip(layer.Top);
            return height;
        }

        // the height of the shelf at the card width; 0 without one
        private double MeasureShelfHeightDip() =>
            ShelfPresenter.Visibility == Visibility.Visible ? MeasureHeightDip(ShelfPresenter) : 0;

        // the height of the footer at the card width, its line included; 0 without one
        private double MeasureFooterHeightDip() =>
            FooterBorder.Visibility == Visibility.Visible ? MeasureHeightDip(FooterBorder) : 0;

        // the height an element asks for inside the card stroke
        private double MeasureHeightDip(UIElement element)
        {
            element.Measure(new Size(_widthDip - (2 * CardBorderDip), double.PositiveInfinity));
            return element.DesiredSize.Height;
        }

        // the card from its height now to the new one, ease-out cubic like the drawer of FluentSensors; the window
        // region is lifted meanwhile and the shadow stretched, see SetCardHeight
        private void AnimateCardHeight(int heightPx)
        {
            if (_isHeightAnimating && _heightFrame == null && heightPx == _heightToPx) return;

            _heightFrame = null;
            _heightFromPx = _cardHeightPx;
            _heightToPx = heightPx;
            _heightClock.Restart();
            StartCardHeightAnimation();
        }

        // starts the frame steps of a height change, unless one runs; the window region is lifted meanwhile
        private void StartCardHeightAnimation()
        {
            if (_isHeightAnimating) return;

            _isHeightAnimating = true;
            SetCardWindowRegion(null);
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += OnCardHeightFrame;
        }

        // one step per rendered frame: the interpolated height, or the step of the app and the height it asks for
        // then; the last one renders the shadow and sets the region again
        private void OnCardHeightFrame(object? sender, object e)
        {
            double t = Math.Min(1.0, _heightClock.Elapsed.TotalMilliseconds / PageTransitionMs);
            double eased = 1.0 - Math.Pow(1.0 - t, 3);
            var step = _heightFrame;

            if (t >= 1.0) StopCardHeightAnimation();

            if (step != null)
            {
                step(eased);
                SetCardHeight(Math.Min(CurrentCardHeightPx(_placement.Scale) ?? _cardHeightPx, _placement.MaxCardHeightPx));
                return;
            }

            SetCardHeight(_heightFromPx + (int)Math.Round((_heightToPx - _heightFromPx) * eased));
        }

        // ends the height change in flight where the card is
        private void StopCardHeightAnimation()
        {
            if (!_isHeightAnimating) return;

            _isHeightAnimating = false;
            _heightFrame = null;
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnCardHeightFrame;
        }


        // === private helpers ===

        // the side the work area is inset from; an auto hidden taskbar insets nothing and counts as the bottom
        private static FlyoutEdge TaskbarEdgeOf(RectInt32 work, RectInt32 outer)
        {
            if (work.Y > outer.Y) return FlyoutEdge.Top;
            if (work.X > outer.X) return FlyoutEdge.Left;
            if (work.X + work.Width < outer.X + outer.Width) return FlyoutEdge.Right;
            return FlyoutEdge.Bottom;
        }

        // the unit vector toward the taskbar edge, the way the card slides out
        private static Vector3 SlideDirectionOf(FlyoutEdge edge) => edge switch
        {
            FlyoutEdge.Top => new Vector3(0, -1, 0),
            FlyoutEdge.Left => new Vector3(-1, 0, 0),
            FlyoutEdge.Right => new Vector3(1, 0, 0),
            _ => new Vector3(0, 1, 0)
        };

        // the scale of the monitor the work area is on, which need not be the one the window is on yet
        private static double ScaleAt(RectInt32 work)
        {
            var monitor = MonitorFromPoint(new POINT { X = work.X + 1, Y = work.Y + 1 }, MONITOR_DEFAULTTONEAREST);
            return GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out uint dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 1.0;
        }

        // dip to whole px
        private static int Px(double dip, double scale) => (int)Math.Round(dip * scale);
    }
}
