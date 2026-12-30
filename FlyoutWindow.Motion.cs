using System;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Hosting;


namespace FluentTaskbarKit
{
    // the card slide and the content fade of an open and a close
    public sealed partial class FlyoutWindow
    {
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

            var compositor = ElementCompositionPreview.GetElementVisual(FlyoutWindowRoot).Compositor;
            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(1f / 3f, 1f), new Vector2(2f / 3f, 1f));

            PlayContentFade(_isSlideTurningAround ? null : EnterFadeStartOpacity, EnterFadeEndOpacity, EnterAnimationDurationMs, easing);

            if (_isCardWindow)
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

            if (_isCardWindow)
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
            var visual = ElementCompositionPreview.GetElementVisual(RootGrid);

            var opacityAnim = visual.Compositor.CreateScalarKeyFrameAnimation();
            if (fromOpacity is float from)
            {
                opacityAnim.InsertKeyFrame(0.0f, from);
            }
            else
            {
                opacityAnim.InsertExpressionKeyFrame(0.0f, "this.StartingValue");
            }
            opacityAnim.InsertKeyFrame(1.0f, toOpacity, easing);
            opacityAnim.Duration = TimeSpan.FromMilliseconds(durationMs);
            visual.StartAnimation("Opacity", opacityAnim);
        }

        // the translation of the whole window content (shadow, material, card), in dip; from null as above
        // on the handoff visual only (start value included, see PrepareSlideIn); the XAML Translation property is
        // never set, a static value there wins against the animation and leaves the card at its start
        private void PlayCardSlide(Vector3? from, Vector3 to, int durationMs, CompositionEasingFunction easing)
        {
            var visual = ElementCompositionPreview.GetElementVisual(FlyoutWindowRoot);

            var slideAnim = visual.Compositor.CreateVector3KeyFrameAnimation();
            if (from is Vector3 start)
            {
                slideAnim.InsertKeyFrame(0.0f, start);
            }
            else
            {
                slideAnim.InsertExpressionKeyFrame(0.0f, "this.StartingValue");
            }
            slideAnim.InsertKeyFrame(1.0f, to, easing);
            slideAnim.Duration = TimeSpan.FromMilliseconds(durationMs);
            visual.StartAnimation("Translation", slideAnim);
        }
    }
}
