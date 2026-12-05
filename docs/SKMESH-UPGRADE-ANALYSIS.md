# SkiaSharp 4.159 upgrade — what SKMesh (and the upgrade itself) can improve here

- **Date:** 2026-12-01 · **Tracks:** [BobLd/PdfPig.Rendering.Skia#132](https://github.com/BobLd/PdfPig.Rendering.Skia/issues/132) ("Improve shadings with new SKMesh API")
- **Scope:** improvements only. Breaking changes from the 3.119 → 4.159 bump are deliberately out of scope.
- **Baseline:** this repo is on SkiaSharp **3.119.4** (Skia m119). The target is SkiaSharp **4.159** (Skia m159). On NuGet, `4.159.0-rc.2.26576.7` already ships `SKMesh` and still targets `netstandard2.0` and `net462`.
- **Status (2026-12-03):** §2 is **implemented**, together with the bump to SkiaSharp **4.159.0**, which went stable after this analysis was written. See [§5](#5-implementation-2026-12-03). The bump on its own also shifts 158 unrelated goldens. They were reviewed and regenerated on Windows (§5.4); the Linux/macOS overrides are still pending.
- **SkSL (2026-12-05):** not adopted for the other shadings. It fixes one radial edge case that no test document has. See [§7](#7-sksl-runtime-effects-for-the-other-shadings-2026-12-05).
- **GPU-only SKMesh path (2026-12-05):** not done. The GPU path would gain almost nothing, and GPU-only code can't be tested here yet. [§8](#8-a-separate-gpu-path-for-skmesh-2026-12-05) also lists what testing it would need.

## TL;DR

1. **SKMesh cannot be used for this library's output.** Upstream `SkBitmapDevice::drawMesh` is an empty `// TODO` (in m159, and still in google/skia main at m160). So a mesh draws **nothing on a CPU raster canvas**. That is the path used by `GetPageAsSKBitmap`, `GetPageAsPng`, the golden-image tests and CI. A mesh recorded into an `SKPicture` is also **dropped by `SKPicture.Serialize()`**. All three behaviours were verified on the real 4.159 package (see [Probe results](#probe-results)).
2. **The same upgrade does bring the fix #132 actually needs.** google/skia [`fc0892a019`](https://github.com/google/skia/commit/fc0892a019b040b869a33ea5f72a0f0d894bb238), "On CPU, allow drawVertices with identical UVs across a triangle", lets raster `DrawVertices` draw triangles whose texture coordinates are collinear or identical. On 3.119 those triangles are **silently dropped** (verified).
   - With the fix, every function-based mesh shading (Types 4–7 with `/Function`) can sample **one shared 1‑D colour LUT** through per-vertex texture coordinates `(x(t), 0.5)`. That gives an exact per-pixel `f(t)` on CPU and GPU, and pictures stay serializable.
   - It removes the 128² sub-grid per Type 4 triangle (review #12) and the 1 MiB texture per Type 6/7 patch (review #14).
   - It also fixes Type 5 + `/Function`, which is rendered incorrectly today (a new finding, see §2.2).
3. **Recommendation.** Do §2 in the PR that bumps to 4.159. Update #132 to say SKMesh is not usable for CPU output and that the shading improvement comes from §2. Revisit SKMesh (§3) only if upstream implements raster `drawMesh` **and** picture serialization of meshes.

---

## Sources reviewed

| Item | What it is | Relevance here |
|---|---|---|
| [mono/SkiaSharp#3777](https://github.com/mono/SkiaSharp/issues/3777) | Issue: add the `SKMesh` API. Part of #3680, labelled `upgrading/4.x`, closed 2026‑11‑17. | The feature. Known issue: SkSL mesh compilation exhausts the WASM heap on Blazor. |
| [mono/skia#456](https://github.com/mono/skia/pull/456) | C API shim (`sk_mesh_*`, `sk_canvas_draw_mesh`). Merged 2026‑11‑17 as `5d226f638e`. Commits `641ae4a353`, `8917af43e1`, `eb6a8b5b93`, `8460f2581b`, `73d36efd28`. | Native surface for SKMesh. Creation goes through args structs to stay under Mono WASM's 12-parameter P/Invoke limit. Ganesh buffer variants included. |
| [mono/SkiaSharp#5760](https://github.com/mono/SkiaSharp/pull/5760) | Managed API: `SKMeshSpecification(Builder)`, `SKMesh`, `SKMeshBuilder`, `SKIndexedMeshBuilder`, vertex/index buffers, `SKCanvas.DrawMesh`. Merged 2026‑11‑17 as `b3d4aec93f`. | Merge message: *"draws only on GPU-backed surfaces (SkBitmapDevice::drawMesh is a no-op in upstream Skia)"*. Its test `SKMeshTest.DrawMeshOnRasterSurfaceIsNoOp` asserts the no-op. |
| mono/skia [#203](https://github.com/mono/skia/pull/203), [#297](https://github.com/mono/skia/pull/297); mono/SkiaSharp [#3779](https://github.com/mono/SkiaSharp/pull/3779), [#4553](https://github.com/mono/SkiaSharp/pull/4553) | Superseded drafts, closed unmerged. | #297 and #4553 state the raster no-op explicitly. #4553: *"construction-only tests passed even when nothing drew"*. |
| [mono/SkiaSharp#3680](https://github.com/mono/SkiaSharp/issues/3680) | Parent tracker, "Evaluate and wrap new Skia APIs". | Sibling sub-issues scanned: image-filter Empty/Crop, Overdraw colour filter, RuntimeShader image filter, variable fonts, `SKStream.GetData`, animated WebP. None touches this repo's rendering paths. |
| google/skia [`fc0892a019`](https://github.com/google/skia/commit/fc0892a019b040b869a33ea5f72a0f0d894bb238) (2024‑02‑14, b/40044794) | Raster `drawVertices` builds the positions→UV matrix directly instead of inverting a UV→positions matrix. Adds GM `vertices_collapsed`. | **The related commit that matters.** In m159, absent from m119. Enables §2. |

---

## 1. SKMesh: why it cannot replace `DrawVertices` here

**Evidence**

- `src/core/SkBitmapDevice.cpp:562` (mono/skia `skiasharp` at m159, and identical in google/skia main at m160):
  ```cpp
  void SkBitmapDevice::drawMesh(const SkMesh&, sk_sp<SkBlender>, const SkPaint&) {
      // TODO: Implement, maybe with a subclass of BitmapDevice that has SkSL support.
  }
  ```
- Recording works: `SkRecordCanvas::onDrawMesh` appends `SkRecords::DrawMesh`, and `SkRecordDraw` replays it.
- Serialization does not: `SkPictureRecord`, `SkPictureFlat.h`, `SkPicturePlayback` and `SkPictureData` have no mesh op. On serialize the call falls through to the no-pixels device and is lost (probe 6 below: 1 op becomes 0 ops).

**Consequences.** `SkiaPageFactory` returns one `SKPicture` for every consumer, and the library cannot know where that picture will be replayed. If shadings were recorded as meshes, they would come out blank in all of these places:
- `GetPageAsSKBitmap` and `GetPageAsPng`
- the golden-image suite and CI
- any consumer that rasterises on CPU (thumbnails, printing, export, software fallback)
- any picture that is serialized

Only a consumer that replays the picture on a Ganesh or Graphite canvas would see them.

**Rejected variants**

- *Opt-in "GPU replay" mode* (record `DrawMesh` when the caller promises GPU playback). Rejected because:
  - it silently produces blank output on any CPU replay of the same picture;
  - meshes are lost on serialization;
  - testing it needs a real GPU context, which neither the CI legs nor the golden harness set up today;
  - it gains little over §2, which works everywhere.
- *Deciding at playback time via `SKDrawable`* (check the playback canvas's context in `OnDraw`). This only works if the drawable survives recording, which requires `EndRecordingAsDrawable`. That would change the public return type from `SKPicture`.

---

## 2. The improvement the upgrade does unlock: a shared parametric LUT through `DrawVertices` UVs

### 2.1 Why the current code builds textures or subdivides

When a mesh shading has a `/Function`, each vertex carries a single parametric value `t`. The colour is `f(t)`, applied to the **interpolated** `t` (PDF 32000‑1 §8.7.4.5.5–8.7.4.5.8). The natural Skia mapping is to put `t` in the U coordinate (V constant) and sample a 1‑D LUT. On m119 that draws nothing:

| | m119 (SkiaSharp 3.119.4, today) | m159 (SkiaSharp 4.159) |
|---|---|---|
| `texture_to_matrix` in `SkDraw_vertices.cpp` | `setPolyToPoly(texs → verts)`, which needs a non-degenerate **UV** triangle | `PolyToPoly(verts → texs)`, which only needs a non-degenerate **position** triangle |
| `SkTransformShader::update` | inverts the matrix and fails if it is singular | stores it as is |
| Triangle with collinear or identical UVs | **dropped** | drawn |

That limitation explains today's workarounds:
- **Type 4:** a 128² Gouraud sub-grid per triangle.
- **Types 6/7:** a 512² per-patch texture addressed by `(u, v)`, which is never degenerate.
- **Type 5:** evaluates `f` per vertex and Gouraud-interpolates the resulting colours, which is wrong for non-linear functions (see §2.2).

### 2.2 What changes, per shading type

| Shading | Today | After the bump |
|---|---|---|
| **Type 4 + Function**: `EmitGouraudTriangle`, function branch (`Shading.GouraudFree.cs:313-365`) | Per stream triangle: **8,385** sub-vertices, each with a Function evaluation and a colour conversion, plus **16,384** sub-triangles. About **194 KiB** of positions, colours and indices is copied into the picture per triangle (`GouraudFunctionSubdivisions = 128`). | **3 vertices** with UV `(x(t), 0.5)`, batched like the no-function path (48 B per triangle). The colour is an exact per-pixel `f(t)` instead of colours interpolated over cells 1/128 of an edge wide. **Closes review #12**: no subdivision at all. |
| **Type 5 + Function**: `TryReadLatticeRow` (`Shading.GouraudLattice.cs:175-176`) | `f(t)` is evaluated **per lattice vertex**, then the RGB results are Gouraud-interpolated. This is **wrong for any non-linear function** (steps, stitching, sampled). It is not listed in `SHADING-CODE-REVIEW.md`. | One UV per lattice vertex, same index buffer. **Fidelity fix.** `P.pdf` contains one. |
| **Types 6/7 + Function**: `Draw{Coons,Tensor}PatchTextured`, then `BuildPatchTexture` and `ParametricShadingTexture.Fill` | A **512² × 4 B = 1 MiB** texture per patch, pinned by the cached mesh picture (review #14). Nearest-sampled texels turn blocky once a patch spans more than 512 device px (large patches at 2× or 4×). | `(n+1)²` UVs per patch, from the bilinear `t` at each grid vertex. **One** LUT image per shading: 1024 × 1 × 4 B = **4 KiB**. **Closes review #14**, and is resolution-independent. |
| Meshes without `/Function` | Vertex-colour Gouraud | Unchanged |

**Measured "before"** (3.119.4, Release, from a probe outside the repo):
- `P.pdf`'s six page pictures pin **≈ 14 MiB** of native memory while alive: process private bytes rise by 13.6–13.8 MiB, and fall back to 0.2–1.7 MiB after the pictures are disposed. P.pdf holds 10 function-based Type 6/7 shadings at 1 MiB per patch, so the textures plausibly account for most of that.
- Recording takes 4–11 ms per page.

The corpus pages are small, so on this corpus the payoff is **memory and fidelity, not speed**. The per-triangle and per-patch costs above scale linearly with the size of real-world meshes.

(`SKPicture.ApproximateBytesUsed` under-reports here. It counts only the record arena, not the ref-counted `SkVertices`, images and nested mesh pictures.)

### 2.3 Implementation notes

- **LUT:** reuse `BuildParametricColorLut` (1,024 entries, already shading-global) and make it a 1024×1 `SKImage`.
  - Sample with `SKFilterMode.Nearest`, the same choice as the texture path today.
  - Use `SKShaderTileMode.Clamp`. It clamps `t` outside the Domain, matching `ParametricShadingTexture.IndexOf`.
  - Compute the UV as `x = (t − lo) / (hi − lo) · (W − 1) + 0.5`, `y = 0.5`.
- **Draw call:** the same overload `DrawTexturedPatchVertices` uses today, `DrawVertices(Triangles, positions, uvs, null, …, indices, paint{Shader = lut})`.
- **Invariants that still hold:**
  - *Exact-size arrays.* 4.159 still has only `SKPoint[]`/`UInt16[]` overloads, so the vertex and index counts still come from `Array.Length`.
  - *Mesh-picture cache stays CTM-independent.* UVs live in LUT space and positions in pattern space, so the cache key is unchanged.
  - *Disposal order is unchanged.* There is now one LUT image per recorded mesh instead of one texture per patch, and `MeshShadingDisposalTests` still applies.
  - *Output stays deterministic*, so `ConcurrencyTests` still applies.
- **Coons/Tensor accuracy:** `t` becomes linear per grid triangle instead of bilinear per texel. The deviation in `t` is at most `|t00 − t10 − t01 + t11| / (4n²)`, using the patch's corner values. `PatchCellSize` can yield `n = 1` for tiny patches, so consider a small minimum `n` (e.g. 4) for function patches.
- **Edge look (Type 4):** step boundaries go from a ~1 px Gouraud smear to pixel-crisp. That matches what the Type 6/7 texture path already does. Use `SKFilterMode.Linear` on the LUT if softer steps are preferred.
- **Malformed streams** (a `/Function` with more than one component): send them to the no-function Gouraud path (per-vertex `Eval`) instead of the per-texel fallback in `BuildPatchTexture`.
- **Net deletion.** These go away:
  - `BuildPatchTexture`
  - `ParametricShadingTexture.Fill`
  - `PatchTextureSize`
  - `GetPatchTexCoords` and its cache
  - `GouraudFunctionSubdivisions`
  - `GetGouraudSubTriangleIndices`

  `ParametricShadingTextureTests` loses its `Fill` cases, which also exercise `BuildLut`. Rewrite them against the UV mapping; the `PackRgba` test stays.
- **Must ship with the bump, not before.** On m119 natives the collapsed UVs drop every function-mesh triangle. SkiaSharp's native-version check makes a managed/native milestone mismatch fail loudly, so no runtime guard is needed.
- **Goldens to regenerate** (Release; only the defaults in `ExpectedImages/pdfpig_skia/`, since there are no per-OS overrides):
  - `P_1` … `P_6`
  - `PDFBOX-2100-gouraud-RGB-function_1`

  These are the only regression documents with function-based meshes. P.pdf has 7× Type 4, 1× Type 5, 5× Type 6 and 5× Type 7 with `/Function`; PDFBOX‑2100 has 1× Type 4. The other mesh documents have no `/Function` and are unaffected: `ColorIssue`, `0000851`, `GHOSTSCRIPT-695241-0`, `GWG060_Shading_x1a`, `MOZILLA-3136-0`, `MOZILLA-LINK-6305-5`, `icc_mesh_shading_rendering_intent`, `2_shading_type{4,5}_h`, `2_shading_type_6_001`.
- **Docs to update:** the mesh section of `CLAUDE.md` (the texcoord-grid cache) and `SHADING-CODE-REVIEW.md` items #12 and #14.

---

## 3. What SKMesh would add on top, if it ever draws on CPU

Today all of this is GPU-only. Each item is measured against §2, not against today's code.

| SKMesh capability | Gain over §2 | Verdict |
|---|---|---|
| Per-fragment exact bilinear `t` in Coons/Tensor (corner `t` as attributes, `(u, v)` as a varying) | Removes the small per-cell error noted in §2.3 | Marginal |
| Interpolating in the shading's colour space for no-function meshes, then converting per fragment (up to 6 varyings × `float4` = 24 components) | Spec-exact Gouraud for DeviceN/CMYK. Today the converted sRGB is interpolated. | Conversions here run in managed code (PdfPig functions, Unicolour ICC, output intent). This would need SkSL ports or a 3‑D/4‑D LUT child shader. Over the complexity budget. |
| Float vertex colours (`SKColor` is 8-bit) | Endpoint quantisation only, since interpolation is already float | Negligible |
| Evaluating the patch surface in the vertex shader | CPU tessellation is already cached and cheap | Not needed |
| GPU-resident buffers (`GRContext` overloads) | No `GRContext` exists at record time | Not applicable |
| `Create(ReadOnlySpan<byte>)` plus explicit counts (pooled buffers) | Would lift the exact-size-array rule | GPU-only, so moot |

SKMesh does **not** help with:
- AA or patch seams (meshes are not anti-aliased either)
- review #4 (stroke shading patterns)
- soft masks
- blending in the group colour space

---

## 4. Recommendation

1. Bump SkiaSharp to 4.159 once it is stable, and implement §2 in the same PR. Regenerate the 7 goldens in Release.
2. Update #132: SKMesh is GPU-only (upstream raster no-op) and lost on picture serialization. The shading improvement it targeted comes from `fc0892a019` plus LUT UVs.
3. Watch upstream `SkBitmapDevice::drawMesh` (grep for the TODO) and picture serialization of `DrawMesh`. Reconsider §3 only if both land.

---

## 5. Implementation (2026-12-03)

### 5.1 What changed

**Packages**
- SkiaSharp and SkiaSharp.HarfBuzz: 3.119.4 → **4.159.0**.
- Test natives: SkiaSharp.NativeAssets.Linux.NoDependencies → 4.159.0, and HarfBuzzSharp.NativeAssets.Linux 8.3.1.5 → 15.0.0.100.
- Every TFM compiles without code changes. The bump only adds CS0618 obsolete warnings, which are left as they are:
  - `SKPath` mutators → `SKPathBuilder`
  - `SKTypeface.ContainsGlyph(s)` → `SKFont`
  - `DrawImage` without `SKSamplingOptions`

**Renderer**
- **`ParametricLut`** (`SkiaStreamProcessor.Shading.cs`), built once per mesh paint:
  - evaluates the 1,024-entry LUT (`BuildParametricColorLut`);
  - wraps it in a 1024×1 Rgba8888 image with a Nearest/Clamp image shader and a paint;
  - `TexCoord(t)` returns the centre of `t`'s texel;
  - `Subdivisions(...)` sizes Coons/Tensor grids (§5.2).
- **Type 4:** 3 vertices per triangle, carrying texture coordinates. They are batched like the colour path (4,096 triangles per `DrawVertices`).
- **Type 5:** lattice vertices carry texture coordinates and use the same row-pair index buffer. **This is the fidelity fix.**
- **Types 6/7:** `Draw{Coons,Tensor}PatchParametric` sample the surface on the usual adaptive grid. Each grid vertex gets the bilinear `t` as its texture coordinate.
- **Deleted:**
  - `BuildPatchTexture` and `DrawTexturedPatchVertices`
  - `PatchTextureSize`
  - `GetPatchTexCoords` and its cache
  - `GouraudFunctionSubdivisions`
  - `GetGouraudSubTriangleIndices` and its cache
  - `ParametricShadingTexture.Fill` and the private `IndexOf`
- ⚠️ `ParametricShadingTexture` is `public` only so that the tests can reach it. Removing `Fill` is therefore a public API removal. It ships with the SkiaSharp 4 bump, which breaks consumers anyway.

### 5.2 Decisions beyond §2.3

- **Coons/Tensor subdivision.** Instead of a fixed minimum `n`, `n = max(geometric n, ⌈√(|t00 − t10 + t11 − t01| · s / 4)⌉)`, capped at 32, where `s` is LUT entries per unit of `t`.
  - With that `n`, the error from linear-per-triangle `t` versus bilinear `t` stays within one LUT entry.
  - It uses patch data only, so the mesh-picture cache stays CTM-independent.
  - Smooth fields barely twist, so this adds nothing for them.
- **Reversed Decode ranges** (`[… 1 0]`) build the LUT over `[min, max]`. The old Coons/Tensor LUT painted a flat colour in this case: `IndexOf` returned 0 when `hi ≤ lo`.
- **Malformed Function streams:**
  - 0 values per corner: Coons/Tensor draw nothing, as before.
  - More than 1 value per corner: every type takes the per-vertex colour (Gouraud) path.
- **Type 4 batch size** is now `3 × clamp(V − 2, 1, 4096)` vertices, where `V` is the number of vertex records the stream holds. Each record after the first two adds at most one triangle. Before, every paint allocated the full 12,288-vertex batch, about 150 KiB for vertex colours and 200 KiB with texture coordinates. The same split into `DrawVertices` calls means output is unchanged.
- **LUT size stays 1,024.** Checked against a render of P.pdf with a temporary 8,192-entry LUT as a near-exact reference:
  - In smooth regions the new render is within **1 level** of the reference; the old render was up to 9 levels off.
  - Step edges move by less than half a LUT entry, i.e. single-pixel flips.
  - Over the six pages the new render differs from the reference on 0.24–0.68 % of pixels. The old render differed on 0.65–1.46 %.
  - A 1024-texel-wide image also fits every GPU's minimum maximum texture size.

### 5.3 Tests and verification

All runs are Windows x64, Release.

- **New `FunctionMeshShadingTests`** (Types 4–7). A 100×100 square mesh with `t = x/100` goes through a step function: red below 0.5, blue from 0.5. The test asserts a pure red/blue split with the edge between x = 49 and x = 50.
  - **RED on the old code:** Type 5 failed everywhere (a gradient: `#ffbe0041` at x = 25). Type 4 failed at the edge (a `#ffa3005c` smear at x = 49). Types 6 and 7 passed.
  - **GREEN** after the change.
- **`ParametricShadingTextureTests`:** the two `Fill` tests are replaced by a direct `BuildLut` test.
- **New `FreeFormGouraudAllocationTests`** (modern .NET only, because `GC.GetAllocatedBytesForCurrentThread` does not exist on .NET Framework).
  - It measures the managed bytes allocated by painting a 2-triangle Type 4 mesh: the page with `sh` minus the same page without it. The limit is 32 KiB.
  - **RED:** 145 KiB with vertex colours and 197 KiB with a Function.
  - **GREEN:** 1.4 KiB and 6.2 KiB. The LUT image accounts for 4 KiB of the latter.
  - After the fix, all 1,736 tests pass on net472, net8.0 and net10.0.
- **`MeshShadingDisposalTests`:** added PDFBOX-2100 page 1 and P.pdf pages 1–6, which are function meshes of all four types. The old list had no function mesh at all: `2_shading_type_6_001.pdf` has no `/Function`.
- `Helper.BuildPdf` moved out of `CancellationTests` so that both classes share it.
- **Goldens regenerated** (Windows, Release; no per-OS overrides exist): `P_1`…`P_6` and `PDFBOX-2100-gouraud-RGB-function_1`.
- **Isolating the change** (net10.0): plain 4.159 (bump only) versus 4.159 plus this change.
  - The failing set is identical: 165 in both.
  - 157 of the 165 failing renders are byte-identical.
  - 8 renders differ:
    - the 7 function-mesh pages;
    - `GHOSTSCRIPT-686749-1_1`, which differs by 5 glyph-edge pixels in one run. That file has no shadings, and rendered in isolation the two builds are pixel-identical.
- **Change against plain 4.159:**
  - PDFBOX-2100: at most 1 level of difference.
  - P.pdf: differences only on step edges, now pixel-sharp, plus the gradient corrections described in §5.2.
- **Memory:** P.pdf's six page pictures add **+1.6 MiB** of private bytes while alive (+1.2 MiB after dispose). Before the change they added +13.6–13.8 MiB (3.119.4, texture path).
- **All three CI frameworks** (`dotnet test` on net472, net8.0 and net10.0): 1,732 tests, 474 failures.
  - The failures are the same 158 golden comparisons on each framework, matched by name. That is exactly the plain-4.159 failure set minus the 7 regenerated goldens.
  - Every new or updated test passes on all three frameworks, as do `ConcurrencyTests` and `CancellationTests`.

### 5.4 The bump itself moves 158 more goldens (not caused by §2; regenerated after review)

- On 4.159 **without** the LUT change, 165 of 570 net10.0 tests fail. All are golden-image comparisons (134 `PdfPigSkiaTest`, 9 `…Icc`, 22 `…IccOutputIntent`); there are no exceptions.
- **Cause:** m159 anti-aliases glyph and path edges differently. The diffs sit on glyph edges, and per-pixel deltas are mostly 3–32 levels.
- **Share of differing pixels per test:**

  | Differing pixels | Tests |
  |---|---|
  | < 0.5 % | 36 |
  | 0.5–2 % | 34 |
  | 2–10 % | 87 |
  | ≥ 10 % | 8 |

- **Largest diffs:**
  - `GHOSTSCRIPT-692685-0_1`: 34 %, but visually identical (background speckle).
  - `11194059_2017-11_de_s_1`: 15 %.
  - `cat-genetics*`: 11.6 %.
  - `2108.11480_*`: 7–10 %.
- **Outliers reviewed** before regenerating (the pages with many pixels at Δ > 128):
  - `0000190_cropped_1` (~500 px, plus its `_icc_intent` twin): **font fallback improved.**
    - The heading uses the embedded subset `FreebornSB-Bold`, which is drawn through a system-font fallback (hence this page's per-OS goldens).
    - On 3.119 the fallback was a regular weight with gapped letter spacing ("Sie w ohnen:"), on Windows, Linux and macOS alike.
    - 4.159 picks a bold face with correct spacing, and the clipped top of the bold "Preise:" label at the page edge now shows.
  - `GWG090_Font-Support_x3_1` (340 px, plus `_icc_intent`): **ligatures improved.** The old golden left gaps around `ﬁ`/`ﬂ` ("à ﬁ ﬂ©"). The new render sets them tight, matching the reference row directly below.
  - `annots_rotated_1` (67 px): **anti-aliasing only**, on thin rotated red text and a dashed line.
  - The largest diff by area, `GHOSTSCRIPT-692685-0_1` (34 % of pixels), is only background speckle.
- **Regenerated** (2026-12-03, Windows, Release):
  - 151 default goldens in `ExpectedImages/pdfpig_skia/`, plus the 7 from §5.3. Seven of the 158 failing tests share a golden with their sibling ICC theory.
  - Each one was written by `TestSinglePage` itself, to the path it resolves, through a temporary hook that was reverted afterwards.
  - Result: **1,732 / 1,732 tests pass** on net472, net8.0 and net10.0.
- **Still to do: per-OS overrides** (`ExpectedImages/linux`: 15 files, `ExpectedImages/macos`: 17).
  - They are 3.119 renders and will likely fail on CI with 4.159.
  - CI uploads `error-images-<os>-<arch>-<framework>` artifacts on failure. Their `*_rendered.png` files are the replacements.

### 5.5 Benchmarks (2026-12-03)

**Builds compared**
- **A:** HEAD (SkiaSharp 3.119.4, texture and subdivision path).
- **B:** HEAD with only the package bump (4.159.0).
- **C:** the working tree (4.159.0 plus the LUT change).

**Setup.** BenchmarkDotNet 0.15.8, in-process, 3 warm-ups and 8 iterations, on an i9-14900HX under Windows 11 with .NET 11.
- *Record* is `GetPageAsSKPicture` on an already-open document.
- *Raster* replays the recorded picture onto a 2× CPU surface.
- Every difference quoted is several times the 99.9 % error bar.

**Function meshes (the LUT change).** B is within a few percent of A on these pages, so the gain comes from the LUT change, not the bump.

| Page | Record, A → C | Raster 2×, A → C |
|---|---|---|
| P.pdf p1 | 4.34 → 1.31 ms (3.3×) | 30.6 → 3.2 ms (**9.7×**) |
| P.pdf p2 | 4.35 → 0.91 ms (4.8×) | 7.0 → 6.8 ms (=) |
| P.pdf p3 | 1.85 → 0.73 ms (2.5×) | 7.4 → 1.1 ms (7.0×) |
| P.pdf p4 | 2.63 → 0.47 ms (5.6×) | 2.6 → 2.6 ms (=) |
| P.pdf p5 | 2.62 → 0.47 ms (5.6×) | 2.9 → 2.8 ms (=) |
| P.pdf p6 | 3.99 → 0.83 ms (4.8×) | 3.8 → 3.6 ms (=) |
| PDFBOX-2100 p1 | 0.35 → 0.11 ms (3.2×) | 2.56 → 0.73 ms (3.5×) |
| **P.pdf, all six pages** | **19.8 → 4.7 ms (4.2×)** | **54.3 → 20.0 ms (2.7×)** |

The raster gains come from the Type 4 pages: one triangle instead of 16,384 sub-triangles.

**Memory**
- **Native memory held by P.pdf's six page pictures** (private bytes with 10 copies alive, per copy): A 15.9 MiB, B 15.4 MiB, **C 1.6–1.9 MiB** across two runs. That is about 8–10× less, from the 1 MiB per-patch textures disappearing.
- **Managed allocation per record is now below the old code's.**
  - All of P.pdf: A 4.69 → **C 3.89 MiB** (−17 %). PDFBOX-2100: 0.32 → **0.09 MiB** (−72 %).
  - The first version of C was *above* A: 5.48 MiB and 0.42 MiB. Type 4 allocated two fixed 12,288-entry batch buffers (about 196 KB) on every paint, even for a 2-triangle mesh.
  - The batch is now sized from the stream (§5.2). That also cut recording time on the Type 4 pages: P.pdf p1 1.86 → 1.31 ms, p3 1.07 → 0.73 ms, PDFBOX-2100 0.24 → 0.11 ms.

**What the bump alone does (B against A)**, on pages the LUT change does not touch:
- **Recording is 10–18 % faster.**
  - 0000851 p1: 214 → 175 ms
  - 2108.11480 p1: 3.31 → 2.79 ms
  - cat-genetics p1: 6.19 → 5.54 ms
- **Rasterising text-heavy pages is 12–19 % slower.**
  - cat-genetics p1: 12.5 → 14.0 ms
  - 2108.11480 p1: 12.9 → 15.1 ms
  - An interleaved A/B/A/B rerun confirmed it: +15 % and +19 %.
  - The mesh page 0000851 rasterises at the same speed.
  - This is probably the same m159 edge anti-aliasing change that moved the goldens (not verified).
- **Recorded text pages hold about 25 % less native memory.** Freed on dispose: 2108.11480 5.7 → 4.2 MiB, cat-genetics 4.4 → 3.3 MiB.

**Side observation, unrelated to this change.** 0000851's five page pictures hold about **560 MiB** of native memory in all three builds, roughly 112 MiB per page. The cause turned out to be its soft masks; it is fixed in §6.

---

## 6. Soft-mask memory (0000851, 2026-12-04)

### 6.1 Cause

- Every painting operation under a soft mask (and every masked transparency group) rendered the mask group into a fresh **full-page, 2×, RGBA** image. The page picture keeps each such image alive.
- 0000851 has 13–14 luminosity masks per A4 page at about 7.6 MiB each, which is the ~112 MiB per page.
- It has no images at all. Most of its masks have a `BBox` of 1–16 % of the page.

### 6.2 Approaches measured

Same BenchmarkDotNet harness as §5.5, comparing against the committed raster masks:

| | Raster (before) | Vector masks | Crop to drawn area + A8 | **Crop to `BBox` + A8 (kept)** |
|---|---|---|---|---|
| 0000851, native memory held (5 pages) | 551 MiB | 38 MiB | 168 MiB | **62 MiB** |
| 0000851 p1 record | 180 ms | 110 ms | 309 ms | **167 ms** |
| 0000851 p1 redraw at 2× | 33.2 ms | **102.4 ms** | 32.7 ms | **32.9 ms** |
| 0000851 p1 record + one draw | 210 ms | 199 ms | 332 ms | **193 ms** |
| GWG1610 record / redraw / record + one draw | 12.3 / 1.8 / 13.3 ms | 8.9 / 2.9 / 14.2 ms | 11.1 / 1.5 / 12.5 ms | 11.1 / 1.5 / 12.8 ms |
| GWG168 record / redraw / record + one draw | 7.9 / 1.0 / 9.0 ms | 6.1 / 1.3 / 9.4 ms | 7.1 / 1.0 / 8.3 ms | 7.0 / 1.0 / 8.0 ms |
| GWG166 record / redraw / record + one draw | 12.5 / 0.74 / 13.3 ms | 12.4 / 0.73 / 13.4 ms | 14.0 / 0.82 / 14.9 ms | 13.8 / 0.80 / 14.5 ms |

- **Vector masks** record the group into an `SKPicture` and composite it through a picture shader.
  - Memory and recording improve a lot.
  - But Skia re-rasterises the mask tiles on every redraw: 0000851's 14 × 8 MB tiles don't fit its tile cache. Redrawing an existing picture gets up to **3.2× slower**.
  - Rejected: viewers redraw pictures while scrolling and zooming. The patch is kept locally, untracked, as `docs/vector-soft-masks.patch`.
- **Crop to the drawn area** records the group with an R-tree and uses the trimmed cull rect.
  - It didn't shrink 0000851's masks, because they paint with `sh`, which Skia treats as unbounded.
  - The extra record/replay pass made recording 72 % slower.
- **Crop to the `BBox`**, the version kept:
  - The group is a form XObject, clipped to its `BBox` (§8.10.1). Only the `BBox` mapped through the group's `/Matrix`, the CTM at the `gs` and the Y-flip gets pixels, and the group is clipped to it.
  - Outside it the layer is multiplied by the backdrop's own value: the luminosity of `BC`, or 0 for `/Alpha`. This is skipped when `BC` is white.
  - The mask is stored as **8-bit alpha**: luminosity, or the group's alpha.
  - 0000851 gets 8.9× less memory and is faster on every measure. GWG166 (image masks, which don't shrink) is about 1 ms (~10 %) slower to record, from the one-off alpha conversion.

### 6.3 Bugs found and fixed on the way

- **Form-level `/Alpha` masks were applied as luminosity.**
  - A mask on a transparency-group form used the luma filter unconditionally, so a black but opaque `/Alpha` mask hid everything.
  - The per-paint path already respected the subtype; both paths now do.
- **`SkiaExtensions.ToSKRect(PdfRectangle)` built the rect from `BottomLeft.Y`.**
  - `PdfRectangle(x1, y1, x2, y2)` keeps the corners as given, and PDF allows `[x1 y2 x2 y1]`; GWG168's mask groups use it. So a reversed rectangle landed one height away.
  - It now uses `Bottom`, which gives the same result for normal rectangles. This also fixes reversed annotation `/Rect` and `/BBox` arrays, which go through the same helper.
- **`SKPaintCache` handed out wrong paints on .NET Framework.**
  - It was keyed by a bare `int` hash with no equality check. On netfx, `RGBColor(0, 0, v)` hashes like `GrayColor(v)`, because netfx's `ValueTuple` hashing isn't randomised. A white gray fill on a page that had used blue therefore drew blue.
  - Found because `SoftMaskBackdropTests` failed on net472 only, on HEAD too.
  - The key is now the inputs themselves, as a tuple compared by value. The dash array is compared by reference, which strokes under one `d` operator share.

### 6.4 Output and tests

- **Goldens.** Nine soft-mask goldens moved slightly and were regenerated:
  - GWG1610, GWG1611, GWG168 and GWG169, each with its `_icc_intent` twin;
  - Pig Production Handbook p1.
- **Why the change is an improvement.** The A8 luminosity is rounded once at record time. On the four GWG pages the result is **closer to the pages' own reference images**:

  | Page | Before | After |
  |---|---|---|
  | GWG168 | 2.25 | 1.82 |
  | GWG169 | 3.15 | 2.96 |
  | GWG1610 | 5.65 | 5.21 |
  | GWG1611 | 2.87 | 2.86 |

  The figures are the mean absolute error between each page's masked test row and its reference row.
- **New `SoftMaskBackdropTests`** (8 cases):
  - the backdrop's value outside the group, for black and white `BC` and `/Alpha`, on both paths;
  - `BBox` clipping under `/Matrix`, with corners in either order.
  - RED on the old code: the form-level `/Alpha` case.
  - A mutation check (dropping the outside pass) makes the black-backdrop and `/Alpha` cases fail.

---

## 7. SkSL runtime effects for the other shadings (2026-12-05)

**Verdict: not adopted.** SkSL fixes one real radial-shading bug, but no test document has it, and 4.159 adds nothing new for SkSL.

### 7.1 What 4.159 changes for SkSL

- **API.** A reflection diff of the public API of 3.119.4 against 4.159.0 shows the runtime-effect API unchanged. Runtime shaders, colour filters and blenders, with their builders, were all in 3.119 already.
  - The only new SkSL-related type is `SKMesh`, which is GPU-only (§1).
  - The other additions are `SKMaskFilter.CreateShader`, `SKImageFilter.CreateCrop` and `SKColorFilter.CreateOverdraw`. None of them helps shadings.
- **`DrawVertices` still takes only an `SKBlendMode`, not an `SKBlender`.** SkSL therefore cannot change how mesh colours are interpolated on the CPU.
- **Speed.** The radial shader in §7.3 runs about 13 % faster on 4.159: 154 ms against 176 ms per 2000×2000 CPU fill.
- **Serialisation.** A picture holding a runtime shader serialises, deserialises and draws correctly on both versions.

### 7.2 Per shading type

| Shading | Today | What SkSL would add | Verdict |
|---|---|---|---|
| Axial (Type 2) | Skia's linear gradient, about one colour stop per device pixel | `Extend [true false]` or `[false true]` draws as if neither side extends (`GetSKShaderTileMode` picks `Decal`). A transparent hard stop at the non-extended end with `Clamp` fixes that **without SkSL**. | No SkSL needed |
| Radial (Type 3) | Skia's two-point conical gradient | **Fixes a real bug** (§7.3), and mixed `Extend` too | Correct, but about 9× slower on the CPU. Only worth it for the affected cases. |
| Function-based (Type 1) | Rasterised up front into a bitmap sized to the page at recording time (64² to 2048²) | Exact colour per pixel at any zoom, with no bitmap. It would need the PDF functions and the colour conversion ported to SkSL. ICC and output-intent conversion run in managed code (Unicolour), which SkSL can't replicate without lookup images. | Over the complexity budget |
| Meshes (Types 4–7) | `DrawVertices`. Meshes with a `/Function` are already exact per pixel through `ParametricLut`. | No way in on the CPU: `SKMesh` is GPU-only and `DrawVertices` takes no blender | Not possible |

### 7.3 The radial bug

- **The rule.** A point's colour comes from the largest circle parameter `s` whose circle passes through it, with `r(s) ≥ 0`. If an `Extend` flag is false, values beyond that end don't count, so the smaller solution is used instead.
- **What Skia does.** Its two-point conical gradient only ever takes the larger solution, then applies the tile mode.
- **When they differ.** The circles are not nested (`|c1 − c0|² > (r1 − r0)²`) and `Extend[1]` is false. The far half of the end circle then has its larger solution above 1, and Skia leaves it unpainted. Mixed `Extend` is wrong for any geometry, because `Decal` also drops the extended side.
- **Verified** (probe 8 below):

  | Case | Point | Skia gradient | SkSL | Expected |
  |---|---|---|---|---|
  | Equal circles, no `Extend` | (170, 100) | unpainted | `#1e00e0` | `s = 0.875` → `#1e00e0` |
  | Growing non-nested circles, no `Extend` | (190, 100) | unpainted | `#1f00df` | painted |
  | Nested circles, no `Extend` | (190, 100) | `#860078` | `#860078` | same |
  | Nested circles, `Extend [true false]` | centre | unpainted | `#ff0000` | start colour |
  | Nested circles, both extended | whole image | — | 0 of 60,000 pixels differ by > 2 levels | same |

- **Cost.** 154 ms per 2000×2000 fill for SkSL plus a 1,024-entry lookup image, against 17 ms for Skia's gradient with 1,024 stops (4.159, CPU). Not measured on GPU.
- **The shader.** Its input coordinates are in shading space, so the pattern matrix goes in as the shader's local matrix. `lut` is a 1024×1 Nearest/Clamp image shader, like `ParametricLut`.

  ```glsl
  uniform float2 c0; uniform float r0; uniform float2 c1; uniform float r1;
  uniform float ext0; uniform float ext1; uniform float lutWidth;
  uniform shader lut;
  bool ok(float s) { return r0 + s * (r1 - r0) >= 0 && (s >= 0 || ext0 > 0.5) && (s <= 1 || ext1 > 0.5); }
  half4 main(float2 p) {
      float2 cd = c1 - c0; float dr = r1 - r0; float2 pd = p - c0;
      float a = dot(cd, cd) - dr * dr;
      float b = dot(pd, cd) + r0 * dr;
      float c = dot(pd, pd) - r0 * r0;
      float s;
      if (abs(a) < 1e-6) {
          s = c / (2 * b);
          if (!ok(s)) { return half4(0); }
      } else {
          float disc = b * b - a * c;
          if (disc < 0) { return half4(0); }
          float sq = sqrt(disc);
          float hi = max((b + sq) / a, (b - sq) / a);
          float lo = min((b + sq) / a, (b - sq) / a);
          if (ok(hi)) { s = hi; } else if (ok(lo)) { s = lo; } else { return half4(0); }
      }
      return lut.eval(float2(clamp(s, 0, 1) * (lutWidth - 1) + 0.5, 0.5));
  }
  ```

### 7.4 Test corpus

All 173 PDFs in `Documents/` were scanned for shading dictionaries:

| Shading | Count | `Extend` | Geometry |
|---|---|---|---|
| Axial | 403 | 400 `[true true]`, 3 `[false false]` | — |
| Radial | 40 | 39 `[true true]`, 1 `[false false]` | all nested |
| Function-based | 2 files | — | PDFBOX-1869-4 and its rotated copy: a sampled (Type 0) function in DeviceRGB |

Skia's own gradients are therefore exact for every axial and radial shading in the suite, and an SkSL radial path would move no golden.

### 7.5 If the edge cases are ever wanted

The smallest version is:
- the SkSL shader above, used only for radial shadings with non-nested circles and `Extend[1]` false, or with mixed `Extend`, keeping Skia's gradient everywhere else;
- the transparent hard-stop fix for axial mixed `Extend`;
- a synthetic-PDF test, like `SoftMaskBackdropTests`, since no test document exercises either case.

---

## 8. A separate GPU path for SKMesh (2026-12-05)

**Verdict: not done.** CPU output would indeed stay unchanged. But the GPU path would have almost nothing to improve, and nothing in the test suite or CI can test GPU-only code today (§8.3).

### 8.1 How a GPU-only path could be wired

The page is recorded once, as an `SKPicture`, before the library knows whether it will be drawn on a CPU or a GPU canvas. There are two ways to make the choice anyway:

| | Opt-in when rendering | Both versions in one picture |
|---|---|---|
| **How** | The caller tells `GetPageAsSKPicture` that the picture will be drawn on a GPU. Meshes are then recorded with `DrawMesh` instead of `DrawVertices`. | `DrawVertices` first, then `DrawMesh` over it with `Src` blending, inside a layer. |
| **Drawn on CPU** | Blank wherever there are meshes: software fallback, thumbnails, printing | Today's output, because `DrawMesh` does nothing on the CPU |
| **After `Serialize`** | Meshes lost | Today's output: `DrawMesh` is dropped, `DrawVertices` is kept |
| **Drawn on GPU** | The mesh | The mesh overwrites the vertices. **Unverified:** this assumes both draw exactly the same pixels, which should hold for non-anti-aliased triangles with identical geometry. |
| **Cost** | A new public option; a wrong promise gives blank shadings | Every mesh drawn twice on GPU, plus a layer; pictures hold both copies |

The opt-in variant is the one already rejected in §1.

### 8.2 What the GPU path would gain over §2

- **Meshes with a `/Function`: nothing.** `ParametricLut` already gives the exact colour per pixel on GPU too: `DrawVertices` with texture coordinates is GPU-accelerated, and the collinear-coordinate bug fixed by `fc0892a019` only ever affected the CPU.
- **Exact bilinear parameter in Coons/Tensor patches: invisible.** It is already within one lookup entry (§5.2).
- **Meshes without a function in CMYK/DeviceN: the only visible gain.** Colours would be interpolated in the shading's colour space instead of after conversion to sRGB (§3).
  - It needs the colour conversion in SkSL. ICC and output-intent conversion run in Unicolour (managed code), so this would need 4-D lookup images.
  - The CPU would stay approximate, so CPU and GPU would render differently. A viewer's thumbnails (CPU) would no longer match its main view (GPU).
- **Speed: none expected.** GPU-resident buffers need a GPU context at recording time, which doesn't exist then, and the triangle counts stay the same.

### 8.3 What testing GPU-only code needs

Nothing in this repo draws on a GPU today: the goldens, CI and the probes above all rasterise on the CPU. That already applies to today's output. GPU replay of the page pictures, for example in a GPU-backed viewer, is untested and relies on Skia's GPU backend matching its CPU one.

Testing a GPU path would need all of the following:

1. **A GPU context created inside the test process, without a window.** SkiaSharp wraps a GPU device; it doesn't create one.
   - 4.159 offers Ganesh contexts (`GRContext.CreateGl`, `CreateVulkan`, `CreateDirect3D`, `CreateMetal`) and Graphite contexts (`SKGraphiteContext.CreateVulkan`, `CreateMetal`, `CreateDawn`). Each needs a device the test creates first.
   - **Windows:** a Direct3D 12 device on the WARP adapter, Windows' built-in software rasteriser. It goes through `SkiaSharp.Direct3D.Vortice` (4.159.0 is on NuGet) and Vortice's D3D12/DXGI bindings.
   - **Linux:** Mesa's software drivers. Either llvmpipe (OpenGL, through a headless EGL context created by P/Invoke, after which `GRGlInterface.Create()` picks it up) or lavapipe (Vulkan, through `SkiaSharp.Vulkan.SharpVk`, 4.159.0).
   - **macOS:** Metal. Whether GitHub's Apple-silicon runners expose a Metal device to tests is unverified.
2. **Software rasterisers in CI.**
   - The hosted runners in `unit-tests-*.yml` (`windows-2022`, `windows-11-arm`, `ubuntu-latest`, `ubuntu-24.04-arm`, `macos-latest`) have no GPU. GitHub only offers GPUs on paid larger runners.
   - WARP ships with Windows. Mesa has to be installed in the Linux jobs (`mesa-vulkan-drivers` for lavapipe, `libegl1` and `libgl1-mesa-dri` for llvmpipe).
   - Real GPUs render differently by vendor and driver, so pixel goldens only make sense on software rasterisers, with their versions pinned.
3. **Native libraries built with the backend.** On Linux the tests use `SkiaSharp.NativeAssets.Linux.NoDependencies`. Whether that build includes GL or Vulkan support is not checked.
4. **A separate golden set per backend.**
   - GPU rasterisation differs from the CPU's: anti-aliasing, triangle coverage and floating-point precision. GPU renders therefore can't reuse `ExpectedImages/`.
   - Each backend (WARP, llvmpipe or lavapipe, Metal) needs its own goldens, or a much looser tolerance, which then proves less.
5. **Tests that read pixels back.** Draw to a GPU `SKSurface`, flush and submit, then `Snapshot()` or `ReadPixels()` and assert on pixels. Checking that a mesh was *built* proves nothing: SkiaSharp's draft #4553 notes that construction-only tests passed even when nothing drew.
6. **A way to tell which path drew.**
   - In the "both in one picture" variant the two paths are meant to look the same. A test therefore needs either a case where they differ, such as a CMYK Gouraud mesh, or a test-only switch that makes the mesh path paint a marker colour.
   - It must cover the same picture drawn on CPU, drawn on GPU, and drawn after `Serialize`/`Deserialize`.
7. **Gating that can't skip forever without anyone noticing.**
   - GPU tests should skip when no GPU context can be created, like the Release-only gate on `PdfPigSkiaTest`.
   - At least one CI leg must set a flag that turns "no GPU context" into a failure. Otherwise a broken driver install makes every GPU test skip while CI stays green.

That is a new test harness per OS, new CI setup, and a second set of goldens to maintain. It is the main cost of any GPU-only code here, before the GPU path itself is even written.

---

## Probe results

Probes were file-based C# apps on SDK 11.0.100, Windows x64, with the real NuGet packages.

| # | Probe | 3.119.4 (m119) | 4.159.0‑rc.2 (m159) |
|---|---|---|---|
| 1 | `DrawVertices`, all UVs `(0,0)`, onto a 1×1 Lime image shader (upstream GM `vertices_collapsed`) | **dropped** (white) | drawn (`#ff00ff00`) |
| 2 | `DrawVertices`, UV `(t·255 + 0.5, 0.5)` into a 256×1 LUT, `t` varying along x | **dropped** | drawn. R = 27 / 129 / 218 at x = 10 / 50 / 85, exactly the texels the pixel-centre `t` maps to |
| 3 | Same as 2 with constant `t = 0.5` | **dropped** | drawn (`#ff7f0080`) |
| 5 | `DrawMesh` on a raster surface (valid spec and mesh) | — | **not drawn** |
| 6 | `DrawMesh` recorded into an `SKPicture`, then `Serialize`/`Deserialize` | — | ops **1 → 0** |
| 7 | That recorded picture replayed on raster | — | **not drawn** |
| 8 | §7.3 radial SkSL shader against `CreateTwoPointConicalGradient` (run on 4.159.0 stable) | same results as 4.159; 176 ms vs 17.0 ms per 2000×2000 fill | Skia's gradient leaves the non-nested end cap unpainted, SkSL paints it; 154 ms vs 16.6 ms |

The core of probe 2, which is the whole §2 technique:

```csharp
using var lut = new SKBitmap(256, 1, SKColorType.Rgba8888, SKAlphaType.Unpremul);
for (int i = 0; i < 256; i++) lut.SetPixel(i, 0, new SKColor((byte)i, 0, (byte)(255 - i)));
using SKImage img = SKImage.FromBitmap(lut);
using SKShader shader = img.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp,
    new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None));
using var paint = new SKPaint { Shader = shader };
static SKPoint Uv(double t) => new((float)(t * 255 + 0.5), 0.5f);
canvas.DrawVertices(SKVertexMode.Triangles,
    new SKPoint[] { new(0, 0), new(100, 0), new(0, 100) },
    new[] { Uv(0), Uv(1), Uv(0) }, null, SKBlendMode.SrcOver, null, paint);
// 3.119.4: nothing drawn.  4.159: exact per-pixel LUT lookup.
```
