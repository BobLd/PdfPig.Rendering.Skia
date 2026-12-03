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
    /// Renders a Type 5 Lattice-form Gouraud-shaded triangle mesh.
    /// Vertices are arranged in a row-major lattice, <paramref name="VerticesPerRow"/> wide;
    /// each pair of adjacent rows is triangulated into 2·(VerticesPerRow − 1) triangles.
    /// No edge-flag bits are present in the stream.
    /// </summary>
    private void RenderLatticeFormGouraudShading(LatticeFormGouraudShading shading,
        in SKMatrix patternTransformMatrix, SKPath? path = null)
    {
        if (shading.Data.IsEmpty)
        {
            return;
        }

        int verticesPerRow = shading.VerticesPerRow;
        if (verticesPerRow < 2)
        {
            return;
        }

        // UInt16 indices bound a row pair at 2 × 32 768 vertices. A wider lattice would be
        // megabytes per row — treat it as malformed rather than overflow the index space.
        if (verticesPerRow > short.MaxValue + 1)
        {
            return;
        }

        var currentState = GetCurrentState();
        int bitsPerCoordinate = shading.BitsPerCoordinate;
        int bitsPerComponent = shading.BitsPerComponent;
        var decode = shading.Decode;

        int numStreamColorComponents = (decode.Length - 4) / 2;
        double maxCoordRaw = (1L << bitsPerCoordinate) - 1.0;
        double maxColorRaw = (1L << bitsPerComponent) - 1.0;
        double xMin = decode[0], xMax = decode[1];
        double yMin = decode[2], yMax = decode[3];

        // With a Function the Function applies to the parameter interpolated across each
        // triangle, so the vertices carry LUT coordinates instead of colours; see ParametricLut.
        // A Function stream with more than one value per vertex is malformed and is drawn
        // from per-vertex colours instead.
        using ParametricLut? lut = shading.Functions is { Length: > 0 } && numStreamColorComponents == 1
            ? new ParametricLut(shading, currentState, decode[4], decode[5])
            : null;

        // Stream the lattice row by row: hold only the previous and current row of
        // vertices, and submit each row-pair (2·(verticesPerRow − 1) indexed triangles)
        // via its own DrawVertices call. Peak memory stays bounded — no full-mesh
        // accumulation.
        var rowA = new GouraudVertex[verticesPerRow];
        var rowB = new GouraudVertex[verticesPerRow];

        // Row-pair vertex arrays (rowA at [0, vpr), rowB at [vpr, 2·vpr)) plus the index
        // buffer triangulating them. All depend only on verticesPerRow, so they are
        // built once and reused for every row pair; DrawVertices takes the vertex and
        // index counts from Array.Length, so the arrays are exact-size. The vertices carry
        // either texture coordinates (function path) or colours, never both.
        var pairPositions = new SKPoint[2 * verticesPerRow];
        SKPoint[]? pairTexCoords = lut is null ? null : new SKPoint[2 * verticesPerRow];
        SKColor[]? pairColors = lut is null ? new SKColor[2 * verticesPerRow] : null;
        ushort[] pairIndices = BuildRowPairIndices(verticesPerRow);

        // Reusable per-vertex component buffer. Eval reads it and writes its (converted)
        // output into a separate buffer without retaining the input span, so one buffer
        // safely serves every vertex in the lattice.
        Span<double> colorBuffer = new double[numStreamColorComponents];
        var bitReader = new GouraudBitReader(shading.Data.Span);

        // No first row means no triangles can ever be produced — bail before allocating
        // the paint or touching canvas clipping state.
        if (!TryReadLatticeRow(ref bitReader, rowA, bitsPerCoordinate, bitsPerComponent,
                maxCoordRaw, maxColorRaw, decode, numStreamColorComponents,
                xMin, xMax, yMin, yMax, in patternTransformMatrix,
                shading, currentState, lut, colorBuffer))
        {
            return;
        }

        using var colorPaint = new SKPaint();
        colorPaint.IsAntialias = shading.AntiAlias;
        colorPaint.BlendMode = currentState.BlendMode.ToSKBlendMode();
        colorPaint.Color = SKColors.White;
        SKPaint paint = lut?.Paint ?? colorPaint;

        if (path is not null)
        {
            _canvas.Save();
            _canvas.ClipPath(path);
        }

        try
        {
            while (TryReadLatticeRow(ref bitReader, rowB, bitsPerCoordinate, bitsPerComponent,
                       maxCoordRaw, maxColorRaw, decode, numStreamColorComponents,
                       xMin, xMax, yMin, yMax, in patternTransformMatrix,
                       shading, currentState, lut, colorBuffer))
            {
                FillRowPairVertices(rowA, rowB, pairPositions, pairTexCoords, pairColors);
                _canvas.DrawVertices(SKVertexMode.Triangles, pairPositions, pairTexCoords, pairColors,
                    SKBlendMode.Modulate, pairIndices, paint);

                (rowA, rowB) = (rowB, rowA);
            }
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
    /// Reads <paramref name="row"/>.Length consecutive vertex records (coordinates +
    /// decoded colour, byte-aligned per record) from a Type 5 lattice-form stream into
    /// <paramref name="row"/>, each with its colour or, when <paramref name="lut"/> is set,
    /// its LUT coordinate. Returns false if the stream ends mid-record so the
    /// caller can stop without producing a partial row of triangles.
    /// </summary>
    private static bool TryReadLatticeRow(ref GouraudBitReader bitReader,
        GouraudVertex[] row,
        int bitsPerCoordinate, int bitsPerComponent,
        double maxCoordRaw, double maxColorRaw,
        ReadOnlySpan<double> decode, int numStreamColorComponents,
        double xMin, double xMax, double yMin, double yMax,
        in SKMatrix patternTransformMatrix,
        Shading shading, CurrentGraphicsState currentState, ParametricLut? lut,
        Span<double> colorBuffer)
    {
        double alpha = currentState.AlphaConstantNonStroking;
        ColorSpaceDetails colorSpace = shading.ColorSpace;
        double invMaxColorRaw = 1.0 / maxColorRaw;
        Span<double> evalOut = stackalloc double[ShadingEvalBufferSize];
        for (int c = 0; c < row.Length; c++)
        {
            if (!bitReader.HasData)
            {
                return false;
            }

            long rawX, rawY;
            try
            {
                rawX = bitReader.ReadBits(bitsPerCoordinate);
                rawY = bitReader.ReadBits(bitsPerCoordinate);
                for (int i = 0; i < numStreamColorComponents; i++)
                {
                    long raw = bitReader.ReadBits(bitsPerComponent);
                    colorBuffer[i] = DecodeComponent(raw, invMaxColorRaw, decode[4 + i * 2], decode[5 + i * 2]);
                }
                bitReader.AlignToByte();
            }
            catch
            {
                return false;
            }

            double x = xMin + (rawX / maxCoordRaw) * (xMax - xMin);
            double y = yMin + (rawY / maxCoordRaw) * (yMax - yMin);

            SKPoint pt = MapPointAffine(in patternTransformMatrix, (float)x, (float)y);
            if (lut is not null)
            {
                row[c] = new GouraudVertex(pt, default, lut.TexCoord(colorBuffer[0]));
                continue;
            }

            int written = shading.Eval(colorBuffer.Slice(0, numStreamColorComponents), evalOut);
            SKColor skColor = colorSpace.GetSKColor(evalOut.Slice(0, written), alpha, currentState.RenderingIntent);
            row[c] = new GouraudVertex(pt, skColor, default);
        }

        return true;
    }

    /// <summary>
    /// Copies the row-pair vertices into the flat arrays DrawVertices consumes:
    /// <paramref name="rowA"/> at [0, verticesPerRow), <paramref name="rowB"/> at
    /// [verticesPerRow, 2·verticesPerRow). Fills <paramref name="texCoords"/> when it is set,
    /// <paramref name="colors"/> otherwise.
    /// </summary>
    private static void FillRowPairVertices(GouraudVertex[] rowA, GouraudVertex[] rowB,
        SKPoint[] positions, SKPoint[]? texCoords, SKColor[]? colors)
    {
        int verticesPerRow = rowA.Length;
        for (int c = 0; c < verticesPerRow; c++)
        {
            positions[c] = rowA[c].Pt;
            positions[verticesPerRow + c] = rowB[c].Pt;
            if (texCoords is not null)
            {
                texCoords[c] = rowA[c].Tex;
                texCoords[verticesPerRow + c] = rowB[c].Tex;
            }
            else
            {
                colors![c] = rowA[c].Col;
                colors[verticesPerRow + c] = rowB[c].Col;
            }
        }
    }

    /// <summary>
    /// Builds the index buffer triangulating a row pair laid out as in
    /// <see cref="FillRowPairVertices"/>: cell c connects rowA[c], rowA[c+1], rowB[c],
    /// rowB[c+1] into two triangles, with rowB offset by verticesPerRow in the combined
    /// vertex array. Winding matches the expanded triangle list this replaces.
    /// </summary>
    private static ushort[] BuildRowPairIndices(int verticesPerRow)
    {
        var indices = new ushort[(verticesPerRow - 1) * 6];
        int w = 0;
        for (int c = 0; c < verticesPerRow - 1; c++)
        {
            indices[w++] = (ushort)c;
            indices[w++] = (ushort)(c + 1);
            indices[w++] = (ushort)(verticesPerRow + c);

            indices[w++] = (ushort)(c + 1);
            indices[w++] = (ushort)(verticesPerRow + c + 1);
            indices[w++] = (ushort)(verticesPerRow + c);
        }

        return indices;
    }
}
