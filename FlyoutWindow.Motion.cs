using System;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Hosting;


namespace FluentTaskbarKit
{
    // the motion of the flyout: the card slide and the content fade of an open and a close, and the animation helpers
    // the page change shares
    public sealed partial class FlyoutWindow
    {
        // === constants ===

        // the card slides inside the still window as a composition translation, like the native flyouts, and the
        // window edge on the taskbar side clips it

        // open: ease-out cubic
        public const int SlideDistanceDip = 300;
        private const int EnterAnimationDurationMs = 240;
        private static readonly Vector2 EaseOutCubicControlPoint1 = new(1f / 3f, 1f);
        private static readonly Vector2 EaseOutCubicControlPoint2 = new(2f / 3f, 1f);

        // close: the Windows Quick Settings curve, measured; accelerating over 515 dip in 167 ms, hidden at its end
        private const int ExitAnimationDurationMs = 167;
        private const int ExitSlideDistanceDip = 515;
        private static readonly Vector2 ExitEasingControlPoint1 = new(0.751f, 0f);
        private static readonly Vector2 ExitEasingControlPoint2 = new(0.950f, 0.612f);

        // fade opacity; the content only, material, stroke and shadow do not fade
        private const float EnterFadeStartOpacity = 0.0f;
        private const float EnterFadeEndOpacity = 1.0f;
        private const float ExitFadeEndOpacity = 0.9f;


        // === fields ===

        // slide toward the taskbar edge, a unit vector in screen axes; set per placement
        private Vector3 _slideDirection = new(0, 1, 0);

        // the close in flight; its batch completes after the animations and hides the window, a newer slide replaces
        // it and its completion is ignored
        private CompositionScopedBatch? _exitBatch;
        private bool _isSlideTurningAround; // an open during the close: the card starts where it is


        // === card slide and content fade ===

        // the card at its start, translated toward the taskbar and the content faded out; a reopen during the close
        // turns around where the card is instead
        private void PrepareSlideIn()
        {
            CancelSlideOut();
            _isSlideTurningAround = _appWindow.IsVisible && _isPlaced;

            if (_isSlideTurningAround) return;

            ElementCompositionPreview.GetElementVisual(RootGrid).Opacity = EnterFadeStartOpacity;

            if (UsesCardWindow)
            {
                var visual = ElementCompositionPreview.GetElementVisual(FlyoutWindowRoot);
                visual.StopAnimation("Translation");
                visual.Properties.InsertVector3("Translation", _slideDirection * OpenSlideDistanceDip);
            }
        }

        // out from behind the taskbar edge, our ease-out cubic; the window level construction only fades, its
        // backdrop fills the window rect and would stay behind as a plate
        private void SlideIn()
        {
            CancelSlideOut();

            var easing = EaseOutCubic(ElementCompositionPreview.GetElementVisual(FlyoutWindowRoot).Compositor);

            PlayContentFade(_isSlideTurningAround ? null : EnterFadeStartOpacity, EnterFadeEndOpacity, EnterAnimationDurationMs, easing);

            if (_isPlacedAsCardWindow)
            {
                PlayCardSlide(_isSlideTurningAround ? null : _slideDirection * OpenSlideDistanceDip, Vector3.Zero, EnterAnimationDurationMs, easing);
            }
        }

        // back behind the taskbar edge on the Quick Settings curve, from wherever the open has got to; the window
        // hides once the batch completes
        private void SlideOut(Action onCompleted)
        {
            var compositor = ElementCompositionPreview.GetElementVisual(FlyoutWindowRoot).Compositor;
            var easing = compositor.CreateCubicBezierEasingFunction(ExitEasingControlPoint1, ExitEasingControlPoint2);

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _exitBatch = batch;

            PlayContentFade(null, ExitFadeEndOpacity, ExitAnimationDurationMs, easing);

            if (_isPlacedAsCardWindow)
            {
                PlayCardSlide(null, _slideDirection * ExitSlideDistanceDip, ExitAnimationDurationMs, easing);
            }

            batch.End();
            batch.Completed += (s, e) => DispatcherQueue.TryEnqueue(() =>
            {
                if (_exitBatch != batch) return;
                _exitBatch = null;
                onCompleted();
            });
        }

        // the open slide distance of this flyout
        private float OpenSlideDistanceDip => (float)(SlideDistanceDip * SlideDistanceScale);

        // drops a close in flight, so its completion does not hide the window (a reopen during the close)
        private void CancelSlideOut()
        {
            _exitBatch = null;
            _isHiding = false;
        }

        // opacity of the content only; from null starts at the current value, so a close can interrupt an open
        private void PlayContentFade(float? fromOpacity, float toOpacity, int durationMs, CompositionEasingFunction easing)
        {
            AnimateOpacity(ElementCompositionPreview.GetElementVisual(RootGrid), fromOpacity, toOpacity, durationMs, easing);
        }

        // the translation of the whole window content (shadow, material, card), in dip; from null as above
        // on the handoff visual only (start value included, see PrepareSlideIn); the XAML Translation property is
        // never set, a static value there wins against the animation and leaves the card at its start
        private void PlayCardSlide(Vector3? from, Vector3 to, int durationMs, CompositionEasingFunction easing)
        {
            AnimateTranslation(ElementCompositionPreview.GetElementVisual(FlyoutWindowRoot), from, to, durationMs, easing);
        }


        // === animation helpers ===

        // the curve of the open slide, of a page change and of everything that comes in with one
        private static CompositionEasingFunction EaseOutCubic(Compositor compositor) =>
            compositor.CreateCubicBezierEasingFunction(EaseOutCubicControlPoint1, EaseOutCubicControlPoint2);

        // the opacity of a visual to the target; from null starts at the current value
        private static void AnimateOpacity(Visual visual, float? from, float to, int durationMs, CompositionEasingFunction easing)
        {
            var animation = visual.Compositor.CreateScalarKeyFrameAnimation();
            if (from is float start)
            {
                animation.InsertKeyFrame(0f, start);
            }
            else
            {
                animation.InsertExpressionKeyFrame(0f, "this.StartingValue");
            }
            animation.InsertKeyFrame(1f, to, easing);
            animation.Duration = TimeSpan.FromMilliseconds(durationMs);
            visual.StartAnimation("Opacity", animation);
        }

        // the translation of a visual to the target, in dip; from null starts at the current value
        private static void AnimateTranslation(Visual visual, Vector3? from, Vector3 to, int durationMs, CompositionEasingFunction easing)
        {
            var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
            if (from is Vector3 start)
            {
                animation.InsertKeyFrame(0f, start);
            }
            else
            {
                animation.InsertExpressionKeyFrame(0f, "this.StartingValue");
            }
            animation.InsertKeyFrame(1f, to, easing);
            animation.Duration = TimeSpan.FromMilliseconds(durationMs);
            visual.StartAnimation("Translation", animation);
        }
    }
}
