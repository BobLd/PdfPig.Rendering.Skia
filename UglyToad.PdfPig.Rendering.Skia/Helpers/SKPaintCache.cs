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
using System.Collections.Generic;
using SkiaSharp;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Graphics.Colors;
using UglyToad.PdfPig.Graphics.Core;

namespace UglyToad.PdfPig.Rendering.Skia.Helpers
{
    internal sealed class SKPaintCache : IDisposable
    {
        private readonly bool _isAntialias;

        // Keyed by the paint's inputs, compared by value. A bare hash key handed out the wrong paint
        // whenever two of them collided: on .NET Framework GrayColor(v) and RGBColor(0, 0, v) always do.
        // The dash array is compared by reference: strokes under one `d` operator share it.
        private readonly Dictionary<(IColor Color, double Alpha, bool Stroke, float? StrokeWidth, LineJoinStyle? Join,
            LineCapStyle? Cap, int DashPhase, IReadOnlyList<double>? DashArray, BlendMode Blend, SKBlendMode? BlendOverride),
            SKPaint> _cache = new();
        private readonly Dictionary<(bool, BlendMode, byte), SKPaint> _imagePaintCache = new();

#if DEBUG
        private readonly SKPaint _imageDebugPaint;
#endif

        public SKPaintCache(bool isAntialias, float minimumLineWidth)
        {
            _isAntialias = isAntialias;
            // minimumLineWidth not in use

#if DEBUG
            _imageDebugPaint = new SKPaint()
            {
                Style = SKPaintStyle.StrokeAndFill,
                Color = new SKColor(SKColors.IndianRed.Red, SKColors.IndianRed.Green, SKColors.IndianRed.Blue, 150),
                IsAntialias = _isAntialias,
                StrokeWidth = 2
            };
#endif
        }

        public SKPaint GetPaint(IColor? color, double alpha, bool stroke, float? strokeWidth, LineJoinStyle? joinStyle,
            LineCapStyle? capStyle, LineDashPattern? dashPattern, BlendMode blendMode, SKBlendMode? skBlendModeOverride = null)
        {
            color ??= RGBColor.Black;

            // The override is a raw Skia blend mode that has no PDF BlendMode equivalent (e.g.
            // SKBlendMode.Src for the knockout stroke of an atomic fill+stroke); it is part of the
            // key so it never aliases a normal cached paint.
            var key = (color, alpha, stroke, strokeWidth, joinStyle, capStyle,
                dashPattern?.Phase ?? 0, dashPattern?.Array, blendMode, skBlendModeOverride);

            if (_cache.TryGetValue(key, out var paint))
            {
                return paint;
            }

            paint = new SKPaint()
            {
                IsAntialias = _isAntialias,
                Color = color.ToSKColor(alpha),
                Style = stroke ? SKPaintStyle.Stroke : SKPaintStyle.Fill,
                BlendMode = skBlendModeOverride ?? blendMode.ToSKBlendMode()
            };
            
            if (stroke)
            {
                // Careful - we assume they all have values if stroke!
                paint.StrokeWidth = strokeWidth.Value;
                paint.StrokeJoin = joinStyle.Value.ToSKStrokeJoin();
                paint.StrokeCap = capStyle.Value.ToSKStrokeCap();
                paint.PathEffect = dashPattern.Value.ToSKPathEffect();
            }

            _cache[key] = paint;

            return paint;
        }

        public SKPaint GetPaint(IPdfImage pdfImage, BlendMode blendMode, double alpha)
        {
            byte alphaByte = (alpha * 255.0).ToByte();

            // For non-Normal blend modes, use general cache with ValueTuple key
            var key = (pdfImage.Interpolate, blendMode, alphaByte);

            if (_imagePaintCache.TryGetValue(key, out var paint))
            {
                return paint;
            }

            paint = new SKPaint
            {
                IsAntialias = pdfImage.Interpolate,
                BlendMode = blendMode.ToSKBlendMode(),
                Color = SKColors.Black.WithAlpha(alphaByte)
            };
            
            _imagePaintCache[key] = paint;

            return paint;
        }

#if DEBUG
        public SKPaint GetImageDebug()
        {
            return _imageDebugPaint;
        }
#endif

        public void Dispose()
        {
#if DEBUG
            _imageDebugPaint.Dispose();
#endif
            foreach (var pair in _cache)
            {
                pair.Value.PathEffect?.Dispose();
                pair.Value.Dispose();
            }
            _cache.Clear();

            foreach (var pair in _imagePaintCache)
            {
                pair.Value.Dispose();
            }
            _imagePaintCache.Clear();
        }
    }
}
