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
using UglyToad.PdfPig.Rendering.Skia.Helpers;
using Xunit;

namespace UglyToad.PdfPig.Rendering.Skia.Tests
{
    public class ParametricShadingTextureTests
    {
        private static byte ToByteLevel(double t)
        {
            double v = t < 0 ? 0 : (t > 1 ? 1 : t);
            return (byte)Math.Round(v * 255.0);
        }

        // Smooth evaluator: grey ramp directly proportional to t.
        private static SKColor Grey(double t)
        {
            byte g = ToByteLevel(t);
            return new SKColor(g, g, g, 255);
        }

        [Fact]
        public void PackRgba_PlacesChannelsInRgbaLittleEndianByteOrder()
        {
            uint packed = ParametricShadingTexture.PackRgba(new SKColor(10, 20, 30, 40));

            Assert.Equal(10u, packed & 0xFF);
            Assert.Equal(20u, (packed >> 8) & 0xFF);
            Assert.Equal(30u, (packed >> 16) & 0xFF);
            Assert.Equal(40u, (packed >> 24) & 0xFF);
        }

        [Fact]
        public void BuildLut_SamplesTheRangeUniformlyIncludingBothEnds()
        {
            uint[] lut = new uint[5];
            ParametricShadingTexture.BuildLut(Grey, 0.0, 1.0, lut);

            // Entries at t = 0, 0.25, 0.5, 0.75 and 1.
            byte[] expected = [0, 64, 128, 191, 255];
            for (int k = 0; k < lut.Length; k++)
            {
                Assert.Equal(expected[k], (byte)lut[k]);
                Assert.Equal(255u, lut[k] >> 24);
            }
        }
    }
}
