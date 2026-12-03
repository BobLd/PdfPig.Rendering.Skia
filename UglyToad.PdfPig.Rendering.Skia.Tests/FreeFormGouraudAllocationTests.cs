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

#if NET // GC.GetAllocatedBytesForCurrentThread is not available on .NET Framework.
using System;
using Xunit;

namespace UglyToad.PdfPig.Rendering.Skia.Tests;

/// <summary>
/// A Type 4 mesh is drawn in batches of up to 4 096 triangles. The batch buffers must be sized to what
/// the shading stream can hold, or every paint of even a 2-triangle mesh allocates the full batch
/// (12 288 vertices: ~150 KiB with vertex colours, ~200 KiB with a Function's texture coordinates).
/// </summary>
public class FreeFormGouraudAllocationTests
{
    private const string Coordinates = "/ShadingType 4 /ColorSpace /DeviceRGB /BitsPerCoordinate 8 /BitsPerComponent 8 /BitsPerFlag 8";

    [Theory]
    // Vertex colours: flag, x, y, r, g, b per vertex.
    [InlineData("/Decode [0 100 0 100 0 1 0 1 0 1]", "000000FF0000 00FF000000FF 0000FFFF0000 01FFFF0000FF")]
    // A Function: flag, x, y, t per vertex.
    [InlineData("/Decode [0 100 0 100 0 1] /Function << /FunctionType 2 /Domain [0 1] /C0 [1 0 0] /C1 [0 0 1] /N 1 >>",
        "00000000 00FF00FF 0000FF00 01FFFFFF")]
    public void PaintingASmallMeshAllocatesLittle(string entries, string vertexData)
    {
        // The same page with and without the `sh`, so only the cost of painting the shading remains.
        long paint = AllocatedByRender($"{Coordinates} {entries}", vertexData, "/Sh0 sh");
        long noPaint = AllocatedByRender($"{Coordinates} {entries}", vertexData, " ");

        long allocated = paint - noPaint;
        Assert.True(allocated < 32 * 1024, $"Painting a 2-triangle mesh allocated {allocated / 1024} KiB.");
    }

    private static long AllocatedByRender(string shadingEntries, string vertexData, string content)
    {
        using var document = PdfDocument.Open(Helper.BuildShadingPdf(shadingEntries, vertexData, content),
            SkiaRenderingParsingOptions.Instance);
        document.AddSkiaPageFactory();

        // Warm-up: JIT and the document's caches.
        document.GetPageAsSKPicture(1).Dispose();

        long before = GC.GetAllocatedBytesForCurrentThread();
        document.GetPageAsSKPicture(1).Dispose();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }
}
#endif