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

using System.Collections.Generic;
using SkiaSharp;
using Xunit;

namespace UglyToad.PdfPig.Rendering.Skia.Tests;

/// <summary>
/// PDF 32000-1 §8.7.4.5.5–8.7.4.5.8: when a Type 4–7 mesh shading has a Function, each vertex carries one
/// parametric value t, t is interpolated across the mesh, and the Function is applied to the interpolated t.
/// Each case paints the whole 100×100 page with a square mesh on which t = x / 100, through a step Function
/// (red below t = 0.5, blue from 0.5), so the page must split into a pure red and a pure blue half with a
/// sharp edge. Interpolating the vertex colours f(t) instead gives a red-to-blue gradient.
/// </summary>
public class FunctionMeshShadingTests
{
    private const string StepFunction =
        "<< /FunctionType 3 /Domain [0 1] /Bounds [0.5] /Encode [0 1 0 1] /Functions [" +
        " << /FunctionType 2 /Domain [0 1] /C0 [1 0 0] /C1 [1 0 0] /N 1 >>" +
        " << /FunctionType 2 /Domain [0 1] /C0 [0 0 1] /C1 [0 0 1] /N 1 >> ] >>";

    // Vertex data as hex, 8 bits per field: coordinates 00-FF map to 0-100 and t 00-FF to 0-1 through the
    // Decode array. Patch points run along the bottom edge, up the right edge, back along the top and down
    // the left, followed by the corner values of t.
    public static readonly TheoryData<int, string, string> Meshes = new()
    {
        // Two free triangles: three flag-0 vertices, then a flag-1 vertex that shares the diagonal.
        { 4, "/BitsPerFlag 8", "00000000 00FF00FF 0000FF00 01FFFFFF" },
        // A 2×2 lattice.
        { 5, "/VerticesPerRow 2", "000000 FF00FF 00FF00 FFFFFF" },
        // One Coons patch with straight edges; t = 0, 1, 1, 0 at the corners.
        { 6, "/BitsPerFlag 8", "00 0000 5500 AA00 FF00 FF55 FFAA FFFF AAFF 55FF 00FF 00AA 0055 00FFFF00" },
        // The same patch as a tensor-product patch, with its interior control points at the thirds.
        { 7, "/BitsPerFlag 8", "00 0000 5500 AA00 FF00 FF55 FFAA FFFF AAFF 55FF 00FF 00AA 0055 5555 AA55 AAAA 55AA 00FFFF00" },
    };

    [Theory]
    [MemberData(nameof(Meshes))]
    public void FunctionAppliesToInterpolatedParameter(int shadingType, string typeEntries, string vertexData)
    {
        byte[] pdf = Helper.BuildShadingPdf(
            $"/ShadingType {shadingType} /ColorSpace /DeviceRGB /BitsPerCoordinate 8 /BitsPerComponent 8 {typeEntries}" +
            $" /Decode [0 100 0 100 0 1] /Function {StepFunction}",
            vertexData);

        using var document = PdfDocument.Open(pdf, SkiaRenderingParsingOptions.Instance);
        document.AddSkiaPageFactory();
        using SKBitmap bitmap = document.GetPageAsSKBitmap(1, 1, SKColors.White);

        // Pixel centres sit at x + 0.5, so t is 0.495 at x = 49 and 0.505 at x = 50.
        var wrong = new List<string>();
        foreach (int y in new[] { 10, 50, 90 })
        {
            foreach (int x in new[] { 1, 25, 49, 50, 75, 98 })
            {
                SKColor expected = x < 50 ? SKColors.Red : SKColors.Blue;
                SKColor actual = bitmap.GetPixel(x, y);
                if (actual != expected)
                {
                    wrong.Add($"({x},{y}) is {actual}, expected {expected}");
                }
            }
        }

        Assert.Empty(wrong);
    }
}