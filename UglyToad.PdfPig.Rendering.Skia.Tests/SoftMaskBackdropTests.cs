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

using SkiaSharp;
using Xunit;

namespace UglyToad.PdfPig.Rendering.Skia.Tests;

/// <summary>
/// PDF 32000-1 §11.6.5.2: a soft mask is its group composited onto the backdrop BC (a /Luminosity mask
/// takes the result's luminosity, an /Alpha mask its alpha). Where the group draws nothing, the mask is
/// therefore the backdrop's own value. Each case fills the whole 100×100 page blue through a mask whose
/// group draws a square, and checks the page inside and outside that square.
/// </summary>
public class SoftMaskBackdropTests
{
    // The page content: a masked fill (per-paint mask), or a masked transparency group (form-level mask).
    private const string MaskedFill = "/GS0 gs 0 0 1 rg 0 0 100 100 re f";
    private const string MaskedGroup = "/GS0 gs /Fm1 Do";

    public static readonly TheoryData<string, string, string, bool, bool> Cases = new()
    {
        // Mask entries, what the group draws, page content, square shows the fill, rest shows the fill.
        { "/S /Luminosity /BC [0]", "1 g", MaskedFill, true, false },  // black backdrop: masked out around the square
        { "/S /Luminosity /BC [1]", "0 g", MaskedFill, false, true },  // white backdrop: shows around the square
        { "/S /Alpha", "0 g", MaskedFill, true, false },               // nothing drawn: alpha 0
        { "/S /Luminosity /BC [0]", "1 g", MaskedGroup, true, false },
        { "/S /Luminosity /BC [1]", "0 g", MaskedGroup, false, true },
        { "/S /Alpha", "0 g", MaskedGroup, true, false },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MaskIsTheBackdropWhereItsGroupDrawsNothing(string maskEntries, string squareColour, string content,
        bool squareShowsFill, bool outsideShowsFill)
    {
        using SKBitmap bitmap = Render(maskEntries, "/BBox [0 0 100 100]", $"{squareColour} 10 10 30 30 re f", content);

        // The square spans x 10..40 and, with the y-axis flipped, rows 60..90.
        Assert.Equal(squareShowsFill ? SKColors.Blue : SKColors.White, bitmap.GetPixel(25, 75));
        Assert.Equal(outsideShowsFill ? SKColors.Blue : SKColors.White, bitmap.GetPixel(70, 25));
        Assert.Equal(outsideShowsFill ? SKColors.Blue : SKColors.White, bitmap.GetPixel(95, 95));
    }

    [Theory]
    [InlineData("[0 0 30 30]")]
    [InlineData("[0 30 30 0]")] // corners in either order, as PDF allows (GWG168's masks use [x1 y2 x2 y1])
    public void MaskGroupIsClippedToItsBBoxUnderItsMatrix(string bbox)
    {
        // The group's Matrix moves it to (50, 50). It draws a 60×60 white square, but a form is clipped to
        // its BBox (PDF 32000-1 §8.10.1), which keeps only the 30×30 at page 50..80.
        using SKBitmap bitmap = Render("/S /Luminosity /BC [0]", $"/BBox {bbox} /Matrix [1 0 0 1 50 50]",
            "1 g 0 0 60 60 re f", MaskedFill);

        Assert.Equal(SKColors.Blue, bitmap.GetPixel(65, 35));  // page (65, 65): inside the BBox
        Assert.Equal(SKColors.White, bitmap.GetPixel(95, 5));  // page (95, 95): in the square, outside the BBox
        Assert.Equal(SKColors.White, bitmap.GetPixel(25, 75)); // page (25, 25): outside both
    }

    private static SKBitmap Render(string maskEntries, string groupEntries, string groupContent, string content)
    {
        const string blueFill = "0 0 1 rg 0 0 100 100 re f";
        byte[] pdf = Helper.BuildPdf(
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 4 0 R" +
            " /Resources << /ExtGState << /GS0 5 0 R >> /XObject << /Fm1 7 0 R >> >> >>",
            $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
            $"<< /Type /ExtGState /SMask << /Type /Mask {maskEntries} /G 6 0 R >> >>",
            $"<< /Type /XObject /Subtype /Form {groupEntries} /Group << /S /Transparency /CS /DeviceGray >>" +
            $" /Length {groupContent.Length} >>\nstream\n{groupContent}\nendstream",
            "<< /Type /XObject /Subtype /Form /BBox [0 0 100 100] /Group << /S /Transparency >>" +
            $" /Length {blueFill.Length} >>\nstream\n{blueFill}\nendstream"
        ]);

        using var document = PdfDocument.Open(pdf, SkiaRenderingParsingOptions.Instance);
        document.AddSkiaPageFactory();
        return document.GetPageAsSKBitmap(1, 1, SKColors.White);
    }
}