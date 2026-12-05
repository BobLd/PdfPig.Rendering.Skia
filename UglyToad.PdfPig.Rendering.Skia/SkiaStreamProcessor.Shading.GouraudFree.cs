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
using SkiaSharp;
using UglyToad.PdfPig.Graphics;
using UglyToad.PdfPig.Graphics.Colors;
using UglyToad.PdfPig.Rendering.Skia.Helpers;

namespace UglyToad.PdfPig.Rendering.Skia;

internal partial class SkiaStreamProcessor
{
    /// <summary>
    /// Renders a Type 4 Free-Form Gouraud-Shaded Triangle Mesh.
    /// <para>
    /// Parses vertex records from the shading stream (each record: BitsPerFlag flag bits,
    /// BitsPerCoordinate x bits, BitsPerCoordinate y bits, BitsPerComponent × n colour bits,
    /// padded to a byte boundary), decodes coordinates and colours using the Decode array,
    /// builds triangles according to the edge-flag rules (0 = new free triangle; 1 = share
    /// edge v[−2]–v[−1]; 2 = share edge v[−3]–v[−1]), and draws them via
    /// <see cref="SKCanvas.DrawVertices"/> for hardware-accelerated Gouraud interpolation.
    /// </para>
    /// Based on https://github.com/apache/pdfbox/blob/trunk/pdfbox/src/main/java/org/apache/pdfbox/pdmodel/graphics/shading/GouraudShadingContext.java
    /// and https://github.com/apache/pdfbox/blob/trunk/pdfbox/src/main/java/org/apache/pdfbox/pdmodel/graphics/shading/TriangleBasedShadingContext.java
    /// </summary>
    private void RenderFreeFormGouraudShading(FreeFormGouraudShading shading, in SKMatrix patternTransformMatrix,
        bool isStroke = false, SKPath? path = null)
    {
        if (shading.Data.IsEmpty)
        {
            return;
        }

        var currentState = GetCurrentState();

        int bitsPerFlag = shading.BitsPerFlag;
        int bitsPerCoordinate = shading.BitsPerCoordinate;
        int bitsPerComponent = shading.BitsPerComponent;
        var decode = shading.Decode;

        // Number of colour components encoded per vertex in the stream:
        // 1 if a Function is present (parametric variable), otherwise n = colour-space components.
        // Derived from the Decode array: [xmin xmax ymin ymax c1min c1max … cnmin cnmax]
        int numStreamColorComponents = (decode.Length - 4) / 2;

        double maxCoordRaw = (1L << bitsPerCoordinate) - 1.0;
        double maxColorRaw = (1L << bitsPerComponent) - 1.0;
        double invMaxColorRaw = 1.0 / maxColorRaw;

        double xMin = decode[0], xMax = decode[1];
        double yMin = decode[2], yMax = decode[3];

        // When a Function is present, the colour is non-linear in the interpolated parametric
        // variable (rainbow gradients via stitched Type-3 functions, step gradients via Type-2
        // N=0 sub-functions), which interpolated vertex colours cannot follow. The vertices carry
        // LUT coordinates instead and the Function is applied per pixel; see ParametricLut. A
        // Function stream with more than one value per vertex is malformed and is drawn from
        // per-vertex colours instead.
        using ParametricLut? lut = shading.Functions is { Length: > 0 } && numStreamColorComponents == 1
            ? new ParametricLut(shading, currentState, decode[4], decode[5])
            : null;

        // Output buffers for batched DrawVertices calls: 3-vertex triangles are packed in and
        // flushed when the buffers fill or the loop ends. The vertices carry either texture
        // coordinates (function path) or colours, never both. A batch holds up to 4 096
        // triangles, but no more than the stream can encode: each vertex record after the
        // first two adds at most one triangle, so a small mesh doesn't allocate a full batch.
        int recordBytes = Math.Max(1, (bitsPerFlag + 2 * bitsPerCoordinate + numStreamColorComponents * bitsPerComponent + 7) / 8);
        int gouraudBatchVerts = 3 * Math.Max(1, Math.Min(4096, shading.Data.Length / recordBytes - 2));
        var outPositions = new SKPoint[gouraudBatchVerts];
        SKPoint[]? outTexCoords = lut is null ? null : new SKPoint[gouraudBatchVerts];
        SKColor[]? outColors = lut is null ? new SKColor[gouraudBatchVerts] : null;
        int outCount = 0;

        // Each vertex is consumed as soon as it is read, so one component buffer serves them all.
        double[] colorComponents = new double[numStreamColorComponents];

        // The three corners of the most-recently completed triangle.
        // Required for edge-sharing flags 1 and 2.
        var prevTri = new GouraudVertex[3];
        bool hasPrevTri = false;

        // Accumulator for consecutive flag-0 vertices (need 3 to form a free triangle).
        var flag0Buf = new GouraudVertex[3];
        int flag0Count = 0;

        var bitReader = new GouraudBitReader(shading.Data.Span);

        using var colorPaint = new SKPaint();
        colorPaint.IsAntialias = shading.AntiAlias;
        colorPaint.BlendMode = currentState.BlendMode.ToSKBlendMode(); // White paint + Modulate: vertex_colour × (1,1,1,1) = vertex_colour.
                                                                       // Preserves the Gouraud-interpolated colours regardless of which role
                                                                       // (src / dst) SkiaSharp assigns to the vertex vs. paint colour.
        colorPaint.Color = SKColors.White;
        SKPaint paint = lut?.Paint ?? colorPaint;

        if (path is not null)
        {
            _canvas.Save();
            _canvas.ClipPath(path);
        }

        Span<double> vertexEvalOut = stackalloc double[ShadingEvalBufferSize];
        double vertexAlpha = currentState.AlphaConstantNonStroking;
        ColorSpaceDetails freeFormColorSpace = shading.ColorSpace;

        try
        {
            while (bitReader.HasData)
            {
                int flag;
                long rawX, rawY;

                try
                {
                    flag = (int)(bitReader.ReadBits(bitsPerFlag) & 3);
                    rawX = bitReader.ReadBits(bitsPerCoordinate);
                    rawY = bitReader.ReadBits(bitsPerCoordinate);
                    for (int i = 0; i < numStreamColorComponents; i++)
                    {
                        long raw = bitReader.ReadBits(bitsPerComponent);
                        colorComponents[i] = DecodeComponent(raw, invMaxColorRaw, decode[4 + i * 2], decode[5 + i * 2]);
                    }

                    // PDF spec: each vertex record occupies a whole number of bytes.
                    bitReader.AlignToByte();
                }
                catch
                {
                    break;
                }

                // Decode coordinates via linear interpolation from raw integer range to Decode range.
                double x = xMin + (rawX / maxCoordRaw) * (xMax - xMin);
                double y = yMin + (rawY / maxCoordRaw) * (yMax - yMin);

                // Transform the vertex from shading/pattern space to canvas space.
                SKPoint pt = MapPointAffine(in patternTransformMatrix, (float)x, (float)y);

                GouraudVertex vertex;
                if (lut is not null)
                {
                    vertex = new GouraudVertex(pt, default, lut.TexCoord(colorComponents[0]));
                }
                else
                {
                    int vertexWritten = shading.Eval(colorComponents, vertexEvalOut);
                    SKColor skColor = freeFormColorSpace.GetSKColor(vertexEvalOut.Slice(0, vertexWritten), vertexAlpha,
                        currentState.RenderingIntent);
                    vertex = new GouraudVertex(pt, skColor, default);
                }

                // Build triangles according to the edge-flag value (PDF spec Table 92).
                switch (flag)
                {
                    case 0:
                        // Accumulate free vertices; emit a triangle once three are collected.
                        flag0Buf[flag0Count] = vertex;
                        flag0Count++;

                        if (flag0Count == 3)
                        {
                            EmitGouraudTriangle(flag0Buf[0], flag0Buf[1], flag0Buf[2],
                                outPositions, outTexCoords, outColors, ref outCount, paint);
                            for (int i = 0; i < 3; i++)
                            {
                                prevTri[i] = flag0Buf[i];
                            }
                            hasPrevTri = true;
                            flag0Count = 0;
                        }
                        break;

                    case 1:
                        // New triangle shares edge prevTri[1]–prevTri[2] with the previous triangle.
                        if (hasPrevTri)
                        {
                            EmitGouraudTriangle(prevTri[1], prevTri[2], vertex,
                                outPositions, outTexCoords, outColors, ref outCount, paint);

                            // Slide the window: new prevTri = [prevTri[1], prevTri[2], newVertex]
                            prevTri[0] = prevTri[1];
                            prevTri[1] = prevTri[2];
                            prevTri[2] = vertex;
                            flag0Count = 0;
                        }
                        break;

                    case 2:
                        // New triangle shares edge prevTri[0]–prevTri[2] with the previous triangle.
                        if (hasPrevTri)
                        {
                            EmitGouraudTriangle(prevTri[0], prevTri[2], vertex,
                                outPositions, outTexCoords, outColors, ref outCount, paint);

                            // Slide the window: new prevTri = [prevTri[0], prevTri[2], newVertex]
                            prevTri[1] = prevTri[2];
                            prevTri[2] = vertex;
                            flag0Count = 0;
                        }
                        break;
                }
            }

            FlushGouraudBatch(outPositions, outTexCoords, outColors, outCount, paint);
        }
        finally
        {
            if (path is not null)
            {
                _canvas.Restore();
            }
        }
    }

    /// <summary>
    /// Appends one triangle to the batch: its points to <paramref name="outPositions"/>, and its
    /// texture coordinates to <paramref name="outTexCoords"/> or else its colours to
    /// <paramref name="outColors"/> (exactly one of the two is used). When the next 3-vertex
    /// append would overflow the batch it is first flushed via DrawVertices (the capacity is a
    /// multiple of 3, so this means the buffers are exactly full).
    /// </summary>
    private void EmitGouraudTriangle(in GouraudVertex a, in GouraudVertex b, in GouraudVertex c,
        SKPoint[] outPositions, SKPoint[]? outTexCoords, SKColor[]? outColors, ref int outCount, SKPaint paint)
    {
        if (outCount + 3 > outPositions.Length)
        {
            FlushGouraudBatch(outPositions, outTexCoords, outColors, outCount, paint);
            outCount = 0;
        }

        outPositions[outCount] = a.Pt;
        outPositions[outCount + 1] = b.Pt;
        outPositions[outCount + 2] = c.Pt;
        if (outTexCoords is not null)
        {
            outTexCoords[outCount] = a.Tex;
            outTexCoords[outCount + 1] = b.Tex;
            outTexCoords[outCount + 2] = c.Tex;
        }
        else
        {
            outColors![outCount] = a.Col;
            outColors[outCount + 1] = b.Col;
            outColors[outCount + 2] = c.Col;
        }

        outCount += 3;
    }

    /// <summary>
    /// Submits the batched triangles to the canvas; a no-op when <paramref name="outCount"/> is 0.
    /// DrawVertices takes the vertex count from Array.Length, so a partial batch is submitted
    /// through exact-size copies, while a full one passes the buffers through unchanged.
    /// </summary>
    private void FlushGouraudBatch(SKPoint[] outPositions, SKPoint[]? outTexCoords, SKColor[]? outColors,
        int outCount, SKPaint paint)
    {
        if (outCount == 0)
        {
            return;
        }

        if (outCount < outPositions.Length)
        {
            Array.Resize(ref outPositions, outCount);
            if (outTexCoords is not null)
            {
                Array.Resize(ref outTexCoords, outCount);
            }
            else
            {
                Array.Resize(ref outColors, outCount);
            }
        }

        _canvas.DrawVertices(SKVertexMode.Triangles, outPositions, outTexCoords, outColors,
            SKBlendMode.Modulate, null, paint);
    }

    /// <summary>
    /// One vertex of a Type 4 / Type 5 Gouraud triangle: its point in canvas space, plus either its
    /// colour or, for a function-based shading, its LUT coordinate (see <see cref="ParametricLut"/>).
    /// </summary>
    private readonly struct GouraudVertex
    {
        public readonly SKPoint Pt;
        public readonly SKColor Col;
        public readonly SKPoint Tex;

        public GouraudVertex(SKPoint pt, SKColor col, SKPoint tex)
        {
            Pt = pt;
            Col = col;
            Tex = tex;
        }
    }
}
