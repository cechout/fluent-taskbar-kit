using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;


namespace FluentTaskbarKit
{
    // the pages of the flyout: the layers of the body, the page change, the footer, the dialog and the part slide
    public sealed partial class FlyoutWindow
    {
        // === constants ===

        // page change: the card height and the two pages together, ease-out cubic like the drawer of FluentSensors;
        // the new page slides in by the offset (from the right going in, from the left going back), the page that
        // leaves fades
        // (first cut)
        private const int PageTransitionMs = 250;
        private const int PageFadeOutMs = 100;
        private const float PageSlideOffsetDip = 40;


        // === fields ===

        // the root page first, the shown page last
        private readonly List<PageLayer> _layers = new();

        // the page change in flight: the page leaving, taken out of the body when it was popped; its batch completes
        // after the fade, a newer change replaces it and its completion is ignored
        private PageLayer? _leavingLayer;
        private bool _isLeavingRemoved;
        private CompositionScopedBatch? _pageBatch;

        private readonly UIElement? _rootFooter; // the footer of the root page, see ShowFooter
        private ContentDialog? _dialog; // the dialog that shows now


        // === public api ===

        // the shown page; null on the root
        public FlyoutPage? CurrentPage => _layers[^1].Page;

        // drills into a page over the shown one
        public void Navigate(FlyoutPage page)
        {
            CompletePageChange();

            var from = _layers[^1];
            from.ReturnFocus = Content.XamlRoot != null ? FocusManager.GetFocusedElement(Content.XamlRoot) as UIElement : null;

            var to = CreateLayer(page, page.Content);
            _layers.Add(to);
            PageHost.Children.Add(to.Root);

            from.Page?.RaiseShownChanged(false);
            page.RaiseShownChanged(true);
            ShowFooter(page.Footer ?? _rootFooter, animate: IsOpen);
            ChangePage(from, to, forward: true);

            // the focus moves into the page, as on a page of the Windows quick settings
            DispatcherQueue.TryEnqueue(() => to.Header?.FocusBackButton());
        }

        // back to the page below the shown one
        public void GoBack()
        {
            if (_layers.Count < 2) return;

            CompletePageChange();

            var from = _layers[^1];
            _layers.RemoveAt(_layers.Count - 1);
            var to = _layers[^1];

            from.Page?.RaiseShownChanged(false);
            to.Page?.RaiseShownChanged(true);
            ShowFooter(to.Page?.Footer ?? _rootFooter, animate: IsOpen);
            ChangePage(from, to, forward: false);

            var focus = to.ReturnFocus;
            to.ReturnFocus = null;
            if (focus != null) DispatcherQueue.TryEnqueue(() => focus.Focus(FocusState.Programmatic));
        }

        // a ContentDialog centered on the card, its smoke over the whole card: shown over the window it would center on
        // the window, which is taller than the card, and only the card shows; a hide of the flyout closes it
        public async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
        {
            _dialog?.Hide();
            _dialog = dialog;
            DialogHost.Children.Add(dialog);

            try
            {
                return await dialog.ShowAsync(ContentDialogPlacement.InPlace);
            }
            finally
            {
                DialogHost.Children.Remove(dialog);
                if (_dialog == dialog) _dialog = null;
            }
        }

        // a part of the shown page takes the place of another, a tab of the page: it slides in from the side of the
        // change as a page does, and the card moves to the new height; collapse the part it replaces first
        public void SlideInPart(UIElement element, bool forward)
        {
            if (!IsOpen || !_isPlaced || !_isPlacedAsCardWindow)
            {
                UpdateCardHeight(animate: false);
                return;
            }

            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var easing = EaseOutCubic(visual.Compositor);
            float direction = forward ? 1f : -1f;

            AnimateOpacity(visual, 0f, 1f, PageTransitionMs, easing);
            AnimateTranslation(visual, new Vector3(direction * PageSlideOffsetDip, 0, 0), Vector3.Zero, PageTransitionMs, easing);

            UpdateCardHeight(animate: true);
        }


        // === layers ===

        // one page in the body:
        // its page header (none on the root), its fixed top (if it has one) and its content, top aligned in a scroll
        // viewer of its own
        private sealed class PageLayer
        {
            public required FlyoutPage? Page { get; init; } // null on the root
            public required Grid Root { get; init; } // the whole layer, what slides and fades
            public required ContentPresenter Presenter { get; init; } // holds the content
            public required ScrollViewer Scroller { get; init; } // around the presenter
            public FlyoutPageHeader? Header { get; init; }
            public FrameworkElement? Top { get; init; } // the fixed top, FlyoutPage.Top
            public Border? TopLine { get; init; } // the line under the fixed top

            // what had the focus when the next page opened over this one, focused again on the way back
            public UIElement? ReturnFocus { get; set; }
        }

        // builds the layer of a page: the content in a scroll viewer, over it the page header and the fixed top
        private PageLayer CreateLayer(FlyoutPage? page, UIElement content)
        {
            var presenter = new ContentPresenter { Content = content, VerticalAlignment = VerticalAlignment.Top };
            var scroller = new ScrollViewer
            {
                Content = presenter,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollMode = ScrollMode.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                ZoomMode = ZoomMode.Disabled
            };

            // held at the body height of its card by UpdateCardHeight, top aligned while the card moves to it
            // rows: the page header, the fixed top of the page, the scrolling content
            var root = new Grid { VerticalAlignment = VerticalAlignment.Top };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Grid.SetRow(scroller, 2);
            root.Children.Add(scroller);

            // after the scroll viewer, so the line under the page header lies over the content
            FlyoutPageHeader? header = null;
            if (page != null)
            {
                header = new FlyoutPageHeader(page.Title);
                header.BackRequested += GoBack;
                root.Children.Add(header);
            }

            // the fixed top takes the scroll line from the page header, since the content scrolls under it
            Grid? top = null;
            Border? topLine = null;
            if (page?.Top is UIElement topContent)
            {
                topLine = FlyoutPageHeader.CreateLine();
                top = new Grid();
                top.Children.Add(topContent);
                top.Children.Add(topLine);
                Grid.SetRow(top, 1);
                root.Children.Add(top);
            }

            // the page slides and fades on its own visual
            ElementCompositionPreview.SetIsTranslationEnabled(root, true);

            var layer = new PageLayer
            {
                Page = page,
                Root = root,
                Presenter = presenter,
                Scroller = scroller,
                Header = header,
                Top = top,
                TopLine = topLine
            };

            // the content grew or shrank while shown (a section showed up, a label took a second line); the card
            // follows, unless the app sets its height
            presenter.SizeChanged += (s, e) =>
            {
                if (layer != _layers[^1] || !IsOpen || !_isPlaced || e.PreviousSize.Height == e.NewSize.Height) return;
                if (IsRequestedHeight(layer)) return;
                UpdateCardHeight(animate: _isHeightAnimating);
            };

            return layer;
        }

        // the root page of a card whose height the app sets fills the body: a scroll viewer with scrolling off
        // measures its content at the viewport height, so the content stretches over it
        private void ApplyRootFill(PageLayer layer)
        {
            bool fill = CardHeightRequest != null;
            layer.Root.VerticalAlignment = fill ? VerticalAlignment.Stretch : VerticalAlignment.Top;
            layer.Root.Height = double.NaN;
            layer.Presenter.VerticalAlignment = fill ? VerticalAlignment.Stretch : VerticalAlignment.Top;
            layer.Scroller.VerticalScrollMode = fill ? ScrollMode.Disabled : ScrollMode.Enabled;
            layer.Scroller.VerticalScrollBarVisibility = fill ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        }

        // true for the root page of a card whose height the app sets
        private bool IsRequestedHeight(PageLayer layer) => CardHeightRequest != null && layer == _layers[0];


        // === page change ===

        // the new page slides in and the page that leaves fades, while the card moves to the height of the new one;
        // without a shown card, or on the window level construction, the change is immediate
        private void ChangePage(PageLayer from, PageLayer to, bool forward)
        {
            bool removeFrom = !forward;
            to.Root.Visibility = Visibility.Visible;
            to.Root.IsHitTestVisible = true;

            if (!IsOpen || !_isPlaced || !_isPlacedAsCardWindow)
            {
                LeaveLayer(from, removeFrom);
                if (_isPlaced) UpdateCardHeight(animate: false);
                return;
            }

            from.Root.IsHitTestVisible = false;
            _leavingLayer = from;
            _isLeavingRemoved = removeFrom;

            var compositor = ElementCompositionPreview.GetElementVisual(PageHost).Compositor;
            var easing = EaseOutCubic(compositor);
            float direction = forward ? 1f : -1f;

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _pageBatch = batch;

            // the fade over its own time, the slide over the whole page change; the page that leaves starts where it is
            var leaving = ElementCompositionPreview.GetElementVisual(from.Root);
            AnimateOpacity(leaving, null, 0f, PageFadeOutMs, easing);
            AnimateTranslation(leaving, null, new Vector3(-direction * PageSlideOffsetDip, 0, 0), PageTransitionMs, easing);

            var entering = ElementCompositionPreview.GetElementVisual(to.Root);
            AnimateOpacity(entering, 0f, 1f, PageTransitionMs, easing);
            AnimateTranslation(entering, new Vector3(direction * PageSlideOffsetDip, 0, 0), Vector3.Zero, PageTransitionMs, easing);

            batch.End();
            batch.Completed += (s, e) => DispatcherQueue.TryEnqueue(() =>
            {
                if (_pageBatch != batch) return;
                CompletePageChange();
            });

            UpdateCardHeight(animate: true);
        }

        // ends a page change in flight at its end state: the page that left gone, the new one in place, the card at
        // its height
        private void CompletePageChange()
        {
            _pageBatch = null;

            if (_leavingLayer is PageLayer leaving)
            {
                _leavingLayer = null;
                LeaveLayer(leaving, _isLeavingRemoved);
            }

            ResetLayerVisual(_layers[^1]);

            if (_isHeightAnimating)
            {
                StopCardHeightAnimation();
                SetCardHeight(_heightToPx);
            }
        }

        // hides a layer that left; remove also takes it out of the body (on the way back)
        private void LeaveLayer(PageLayer layer, bool remove)
        {
            ResetLayerVisual(layer);
            layer.Root.Visibility = Visibility.Collapsed;
            if (!remove) return;

            PageHost.Children.Remove(layer.Root);
            ReleaseLayer(layer);
        }

        // a page keeps its content for the next visit, which puts it into a new layer; the dropped layer lets go of
        // it first, since an element under two parents hangs the app
        private static void ReleaseLayer(PageLayer layer)
        {
            layer.Presenter.Content = null;
            if (layer.Top is Panel top) top.Children.Clear();
        }

        // ends the animations of a layer and puts it in place, opaque and clickable
        private static void ResetLayerVisual(PageLayer layer)
        {
            var visual = ElementCompositionPreview.GetElementVisual(layer.Root);
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");
            visual.Opacity = 1f;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            layer.Root.IsHitTestVisible = true;
        }

        // the flyout opens on the root page again once it hid, as the Windows quick settings do
        private void ReturnToRoot()
        {
            _dialog?.Hide();
            CompletePageChange();
            if (_layers.Count < 2) return;

            var shown = _layers[^1];
            while (_layers.Count > 1)
            {
                PageHost.Children.Remove(_layers[^1].Root);
                ReleaseLayer(_layers[^1]);
                _layers.RemoveAt(_layers.Count - 1);
            }

            var root = _layers[0];
            root.ReturnFocus = null;
            root.Root.Visibility = Visibility.Visible;
            ResetLayerVisual(root);

            shown.Page?.RaiseShownChanged(false);
            ShowFooter(_rootFooter, animate: false);
        }


        // === footer ===

        // the footer of the shown page, else the one of the flyout; fades in with the page that brings it
        private void ShowFooter(UIElement? footer, bool animate)
        {
            if (ReferenceEquals(FooterPresenter.Content, footer)) return;

            FooterPresenter.Content = footer;
            FooterBorder.Visibility = footer != null ? Visibility.Visible : Visibility.Collapsed;

            // the body inside the card stroke; its lower corners are square over a footer
            double radius = CardCornerRadiusDip - CardBorderDip;
            BodySurface.CornerRadius = footer != null ? new CornerRadius(radius, radius, 0, 0) : new CornerRadius(radius);

            var visual = ElementCompositionPreview.GetElementVisual(FooterPresenter);
            visual.StopAnimation("Opacity");
            visual.Opacity = 1f;
            if (!animate || !_isPlacedAsCardWindow) return;

            AnimateOpacity(visual, 0f, 1f, PageTransitionMs, EaseOutCubic(visual.Compositor));
        }


        // === events ===

        // the body changed its size:
        // the pages slide inside it, never over the card edges
        private void PageHost_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            PageHost.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
        }
    }
}
