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
using System.Runtime.CompilerServices;
using SkiaSharp;

namespace UglyToad.PdfPig.Rendering.Skia.Helpers
{
    /// <summary>
    /// Builds the 1-D parametric colour lookup table of a function-based mesh shading
    /// (Types 4–7 with a Function present).
    /// <para>
    /// When a Function is present the per-vertex stream carries a single parametric value
    /// <c>t</c>; the final colour is <c>ColorSpace.GetSKColor(Function.Eval(t))</c>, a mapping
    /// that depends only on <c>t</c> and is therefore identical for every vertex and every pixel
    /// of a given shading. This type pre-evaluates that mapping once into a LUT, which the
    /// renderer draws as a 1-pixel-high image sampled per pixel through the vertices' texture
    /// coordinates, instead of evaluating the Function and converting the colour per pixel.
    /// </para>
    /// </summary>
    public static class ParametricShadingTexture
    {
        /// <summary>
        /// Packs an <see cref="SKColor"/> into a little-endian <see cref="uint"/> whose bytes are,
        /// in ascending memory order, R, G, B, A — matching an <see cref="SKColorType.Rgba8888"/>
        /// pixel so the packed value can be written straight into the bitmap backing buffer.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint PackRgba(SKColor c)
        {
            return (uint)(c.Red | (c.Green << 8) | (c.Blue << 16) | (c.Alpha << 24));
        }

        /// <summary>
        /// Fills <paramref name="lut"/> with <c><paramref name="lut"/>.Length</c> packed-RGBA colour
        /// entries sampled uniformly across <c>[<paramref name="lo"/>, <paramref name="hi"/>]</c>,
        /// evaluating <paramref name="eval"/> once per entry.
        /// </summary>
        public static void BuildLut(Func<double, SKColor> eval, double lo, double hi, Span<uint> lut)
        {
            int n = lut.Length;
            if (n == 0)
            {
                return;
            }

            if (n == 1 || hi <= lo)
            {
                lut[0] = PackRgba(eval(lo));
                for (int k = 1; k < n; k++)
                {
                    lut[k] = lut[0];
                }
                return;
            }

            double step = (hi - lo) / (n - 1);
            for (int k = 0; k < n; k++)
            {
                lut[k] = PackRgba(eval(lo + k * step));
            }
        }
    }
}
