// Copyright BobLd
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
using System.IO;
using System.Linq;
using SkiaSharp;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Rendering.Skia.Helpers;
using UglyToad.PdfPig.Tokens;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace UglyToad.PdfPig.Rendering.Skia.Tests;

/// <summary>
/// A filter that throws must not prevent the fallback to the raw bytes, Skia may be able to read them.
/// </summary>
public class ImageDecodeFallbackTests
{
    private static readonly ParsingOptions Options = new ParsingOptions { FilterProvider = new ThrowingDctFilterProvider() };

    [Fact]
    public void RendersJpegFromRawBytesWhenFilterThrows()
    {
        using (var document = PdfDocument.Open(CreatePdfWithRedJpeg(), Options))
        {
            document.AddSkiaPageFactory();

            using (SKBitmap bitmap = document.GetPageAsSKBitmap(1))
            {
                AssertRed(bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2));
            }
        }
    }

    [Fact]
    public void GetSKBitmapReturnsJpegFromRawBytesWhenFilterThrows()
    {
        using (var document = PdfDocument.Open(CreatePdfWithRedJpeg(), Options))
        {
            IPdfImage image = document.GetPage(1).GetImages().Single();
            Assert.Throws<InvalidDataException>(() => image.TryGetBytesAsMemory(out _));

            using (SKBitmap? bitmap = image.GetSKBitmap())
            {
                Assert.NotNull(bitmap);
                Assert.Equal(32, bitmap!.Width);
                Assert.Equal(32, bitmap.Height);
                AssertRed(bitmap.GetPixel(16, 16));
            }
        }
    }

    private static void AssertRed(SKColor colour)
    {
        Assert.True(colour.Alpha == 255 && colour.Red > 240 && colour.Green < 15 && colour.Blue < 15, colour.ToString());
    }

    private static byte[] CreatePdfWithRedJpeg()
    {
        byte[] jpeg;
        using (var bitmap = new SKBitmap(32, 32))
        {
            bitmap.Erase(SKColors.Red);
            using (SKImage image = SKImage.FromBitmap(bitmap))
            using (SKData data = image.Encode(SKEncodedImageFormat.Jpeg, 95))
            {
                jpeg = data.ToArray();
            }
        }

        using (var builder = new PdfDocumentBuilder())
        {
            builder.AddPage(100, 100).AddJpeg(jpeg, new PdfRectangle(0, 0, 100, 100));
            return builder.Build();
        }
    }

    private sealed class ThrowingDctFilterProvider : BaseFilterProvider
    {
        public ThrowingDctFilterProvider() : base(new Dictionary<string, IFilter>
        {
            { NameToken.DctDecode.Data, new ThrowingFilter() },
            { NameToken.FlateDecode.Data, new FlateFilter() }
        })
        {
        }
    }

    private sealed class ThrowingFilter : IFilter
    {
        public bool IsSupported => true;

        public Memory<byte> Decode(Memory<byte> input, DictionaryToken streamDictionary, IFilterProvider filterProvider, int filterIndex)
        {
            throw new InvalidDataException("Cannot decode.");
        }
    }
}