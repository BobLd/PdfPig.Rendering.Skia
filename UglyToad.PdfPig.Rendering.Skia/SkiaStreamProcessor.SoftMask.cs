// Copyright 2024 BobLd
//
// Licensed under the Apache License, Version 2.0 (the "License").
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
// http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using System;
using SkiaSharp;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics;
using UglyToad.PdfPig.Graphics.Core;
using UglyToad.PdfPig.Rendering.Skia.Helpers;
using UglyToad.PdfPig.Tokens;

namespace UglyToad.PdfPig.Rendering.Skia
{
    internal partial class SkiaStreamProcessor
    {
        /// <summary>
        /// A soft mask ready to be applied by <see cref="CompositeSoftMask"/>: an alpha-only
        /// <see cref="Image"/> of the mask over <see cref="Bounds"/> (page units: the area its group
        /// draws; no image when it draws nothing), and the <see cref="Backdrop"/> that is the mask's
        /// value everywhere else.
        /// </summary>
        private readonly struct SoftMaskImage
        {
            public readonly SKImage? Image;
            public readonly SKRect Bounds;
            public readonly SKColor Backdrop;
            public readonly bool Luminosity;

            public SoftMaskImage(SKImage? image, SKRect bounds, SKColor backdrop, bool luminosity)
            {
                Image = image;
                Bounds = bounds;
                Backdrop = backdrop;
                Luminosity = luminosity;
            }
        }

        /// <summary>
        /// Renders a soft mask's transparency group into an alpha-only <see cref="SKImage"/>, ready
        /// to be applied via DstIn by <see cref="CompositeSoftMask"/>. Returns <see langword="null"/>
        /// when no raster surface can be created.
        /// <para>
        /// The mask is rasterised at 2× page resolution to keep luminosity edges sharp once
        /// the host SKPicture is later played back to a higher-DPI surface. The rendering CTM
        /// matches the main canvas (Y-flip + soft mask's captured initial CTM) so that the
        /// mask's shape lands at the same device pixels as the layer it will mask.
        /// </para>
        /// <para>
        /// The page picture keeps every mask image alive, so only what is needed is kept. The group
        /// is a form XObject, clipped to its BBox (PDF 32000-1 §8.10.1), so only that part of the page
        /// gets pixels; outside it the mask is just its backdrop, see <see cref="CompositeSoftMask"/>.
        /// And only the 8-bit alpha that DstIn consumes is kept. A full-page RGBA mask cost 7.6 MiB
        /// per masked paint on an A4 page.
        /// </para>
        /// <para>
        /// For /Luminosity masks the group is composited onto the mask's BC (back-drop) colour,
        /// typically black, as the spec requires, and <see cref="SKColorFilter.CreateLumaColor"/>
        /// turns the result into alpha. /Alpha masks keep the group's own alpha.
        /// </para>
        /// </summary>
        private SoftMaskImage? RenderSoftMaskToImage(SoftMask softMask)
        {
            const int superSample = 2;
            SKColor backdrop = softMask.GetSoftMaskBackdrop();
            bool luminosity = softMask.Subtype == SoftMaskType.Luminosity;
            SKRect area = SKRect.Create(0, 0, _width, _height);

            // The group's BBox in page coordinates: form space → form Matrix → CTM at the gs → Y-flip.
            SKMatrix formMatrix = PdfPigExtensions.ReadFormMatrix(softMask.TransparencyGroup, PdfScanner).ToSkMatrix();
            SKRect? bbox = TryGetRectangle(softMask.TransparencyGroup.StreamDictionary, NameToken.Bbox, out PdfRectangle b)
                ? b.ToSKRect().Standardized
                : null;
            if (bbox.HasValue)
            {
                SKRect bboxOnPage = _yAxisInvertMatrix.PreConcat(_softMaskMatrix).PreConcat(formMatrix).MapRect(bbox.Value);
                if (!bboxOnPage.IntersectsWith(area))
                {
                    return new SoftMaskImage(null, SKRect.Empty, backdrop, luminosity);
                }

                area.Intersect(bboxOnPage);
            }

            // Pixels on the full-page 2× grid, trimmed to that area.
            var pixels = new SKRectI(
                (int)Math.Floor(area.Left * superSample), (int)Math.Floor(area.Top * superSample),
                (int)Math.Ceiling(area.Right * superSample), (int)Math.Ceiling(area.Bottom * superSample));

            using var surface = SKSurface.Create(new SKImageInfo(pixels.Width, pixels.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
            using var alphaSurface = SKSurface.Create(new SKImageInfo(pixels.Width, pixels.Height, SKColorType.Alpha8, SKAlphaType.Premul));
            if (surface is null || alphaSurface is null)
            {
                return null;
            }

            var maskCanvas = surface.Canvas;

            // Backdrop — for /Luminosity masks the source group is composited over an opaque
            // backdrop (BC entry, defaulting to black in the group's colour space). For /Alpha
            // masks the colour is irrelevant since only the alpha channel is consumed.
            maskCanvas.Clear(backdrop);

            // Match the main canvas: 2× supersample (offset to the trimmed area), then PDF Y-flip,
            // then the CTM captured at the moment /gs activated this soft mask. The mask form's
            // content stream then runs as if it were drawing on the main canvas at the time of
            // activation, clipped to its BBox.
            maskCanvas.Translate(-pixels.Left, -pixels.Top);
            maskCanvas.Scale(superSample, superSample);
            maskCanvas.Concat(in _yAxisInvertMatrix);
            maskCanvas.Concat(in _softMaskMatrix);
            if (bbox.HasValue)
            {
                SKMatrix groupSpace = maskCanvas.TotalMatrix;
                maskCanvas.Concat(in formMatrix);
                maskCanvas.ClipRect(bbox.Value, SKClipOperation.Intersect, true);
                maskCanvas.SetMatrix(in groupSpace);
            }

            var savedCanvas = _canvas;
            _canvas = maskCanvas;
            bool savedFlag = _isRenderingSoftMask;
            _isRenderingSoftMask = true;

            // A soft mask is an alpha/luminosity computation, not final output-device colour, so the
            // output intent must not be applied to its device colours (otherwise black no longer has
            // luminosity 0 and the mask's transparent regions become a visible square). Clearing the
            // output intent profile on the graphics state achieves this; it propagates to the group's
            // nested states (via DeepClone) and is restored below.
            var maskState = GetCurrentState();
            var savedOutputIntentProfile = maskState.OutputIntentProfile;
            maskState.OutputIntentProfile = null;

            try
            {
                // Drive the form processor through the mask's transparency group exactly as
                // any other form XObject. The flag above prevents re-entry into the SMask path
                // for the (always transparency-group) mask form itself.
                ProcessFormXObject(softMask.TransparencyGroup, null!);
            }
            finally
            {
                _canvas = savedCanvas;
                _isRenderingSoftMask = savedFlag;
                maskState.OutputIntentProfile = savedOutputIntentProfile;
            }

            // Keep only what DstIn consumes: the luminosity (or alpha), as 8-bit alpha.
            using SKImage rgba = surface.Snapshot();
            using SKColorFilter? luma = luminosity ? SKColorFilter.CreateLumaColor() : null;
            using var toAlpha = new SKPaint();
            toAlpha.BlendMode = SKBlendMode.Src;
            toAlpha.ColorFilter = luma;
            alphaSurface.Canvas.DrawImage(rgba, 0, 0, SKSamplingOptions.Default, toAlpha);

            var bounds = new SKRect(pixels.Left / (float)superSample, pixels.Top / (float)superSample,
                pixels.Right / (float)superSample, pixels.Bottom / (float)superSample);
            return new SoftMaskImage(alphaSurface.Snapshot(), bounds, backdrop, luminosity);
        }

        /// <summary>
        /// Multiplies the current layer by the soft mask (DstIn): by its image over its bounds,
        /// and by its backdrop's value everywhere else.
        /// </summary>
        private void CompositeSoftMask(in SoftMaskImage mask)
        {
            int saveCount = _canvas.Save();
            try
            {
                // The mask was rendered in page coordinates; clear the CTM so it lands 1:1 on
                // them regardless of any transforms applied while drawing what it masks.
                _canvas.SetMatrix(SKMatrix.Identity);

                using var maskPaint = new SKPaint();
                maskPaint.BlendMode = SKBlendMode.DstIn;
                if (mask.Image is not null)
                {
                    _canvas.DrawImage(mask.Image, mask.Bounds, maskPaint);
                    _canvas.ClipRect(mask.Bounds, SKClipOperation.Difference);
                }

                // Elsewhere the mask is the backdrop: the luminosity of BC, or nothing for /Alpha.
                // A white luminosity backdrop is 1 there, which leaves the layer as it is.
                if (!mask.Luminosity || mask.Backdrop != SKColors.White)
                {
                    using SKColorFilter? luma = mask.Luminosity ? SKColorFilter.CreateLumaColor() : null;
                    maskPaint.Color = mask.Backdrop;
                    maskPaint.ColorFilter = luma;
                    _canvas.DrawPaint(maskPaint);
                }
            }
            finally
            {
                _canvas.RestoreToCount(saveCount);
            }
        }

        /// <summary>
        /// Returns true (and the captured <see cref="SoftMask"/>) when the current graphics state
        /// has an active soft mask that must be applied to a per-paint operation.
        /// <para>
        /// Per PDF 1.7 §11.6.5.2, a soft mask in the graphics state shall be applied to every
        /// painting operation while it is in scope - not just to whole transparency groups.
        /// Form-level soft mask handling (see <see cref="ProcessFormXObject"/>) covers the case
        /// where a soft mask wraps a /Form Do invocation; this helper covers the per-paint case
        /// where a <c>gs</c> activates an SMask inside a form (or at top level) and subsequent
        /// fills/strokes/glyphs/images must each be composited through the mask.
        /// </para>
        /// </summary>
        private bool TryGetActiveSoftMask(out SoftMask? softMask)
        {
            var currentState = GetCurrentState();
            if (_isRenderingSoftMask)
            {
                softMask = null;
                return false;
            }

            softMask = currentState.SoftMask;
            return softMask is not null;
        }

        /// <summary>
        /// Wraps a single paint operation so that the active soft mask multiplies its source
        /// alpha and the gs blend mode applies between the masked source and the backdrop.
        /// <para>
        /// Mechanism: open an offscreen <c>SaveLayer</c> tagged with the gs <paramref name="blendMode"/>
        /// (and full alpha tint), let the caller draw into that layer with a Normal-blend paint,
        /// composite the rendered mask into the layer with <see cref="SKBlendMode.DstIn"/> (using
        /// <see cref="SKColorFilter.CreateLumaColor"/> for /Luminosity masks), then restore - the
        /// restore is what performs the blend onto the backdrop.
        /// </para>
        /// <para>
        /// The constant alpha (ca/CA) must already be baked into the inner paint's color so we
        /// avoid double-multiplying it via the layer paint. Callers therefore use the regular
        /// paint-cache call but pass <see cref="BlendMode.Normal"/> so the gs blend mode is
        /// applied here at composite-back time rather than during the inner draw.
        /// </para>
        /// </summary>
        private void DrawWithSoftMask(SoftMask softMask, BlendMode blendMode, Action draw)
        {
            // Render the mask offscreen. RenderSoftMaskToImage drives a recursive
            // ProcessFormXObject through the mask's transparency group, which goes through
            // PushState/PopState. Our PushState calls EndPath() (PDF spec: q ends the
            // current path) — that will dispose any path the caller built up to this point
            // (e.g. the rect for the very fill we are about to draw). Snapshot the field
            // and restore it so the caller's draw still sees a live path. Cloning would be
            // safer but allocates per paint; the snapshot/restore is enough because EndPath
            // only nulls the field, it does not also dispose the SKPath inside the closure.
            SKPath? savedPath = _currentPath;
            _currentPath = null;
            SoftMaskImage? rendered;
            try
            {
                rendered = RenderSoftMaskToImage(softMask);
            }
            finally
            {
                _currentPath = savedPath;
            }

            if (rendered is not { } mask)
            {
                draw();
                return;
            }

            try
            {
                using var compositePaint = new SKPaint();
                compositePaint.BlendMode = blendMode.ToSKBlendMode();
                compositePaint.Color = SKColors.White;

                _canvas.SaveLayer(compositePaint);
                try
                {
                    draw();
                    CompositeSoftMask(in mask);
                }
                finally
                {
                    _canvas.Restore();
                }
            }
            finally
            {
                mask.Image?.Dispose();
            }
        }
    }
}
