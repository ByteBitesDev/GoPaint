# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

Gopaint is a painting + 2D animation app (Krita/CSP-style) built on Godot 4.7.1 (mono) in C#, targeting Windows desktop with a pen tablet first. Research behind it: `docs/research/blueprint.md`. Settled decisions (and what would reopen them): `docs/decisions/2026-11-30-architecture.md` — read it before changing architecture, and add a row there when a new decision is made.

Roadmap: Tier 1 flipbook MVP, then Tier 2 (vector, selection, audio, exposure sheet), Tier 3 (rigging, camera, cutters). Tier 1 milestones:

| | Milestone | Status |
|---|---|---|
| M0 | Scaffolding (Core/App split, tests) | done |
| M1 | Tiles + canvas view (pan/zoom/rotate) | done |
| M2 | Strokes + undo (pressure, stabilizers, eraser) | done |
| M3 | Layers: blend modes, clipping, alpha lock, layer commands + temporary panel | in progress (merge down, drag-reorder left) |
| M4 | Timeline / onion skin | |
| M5 | Fill / colour (flood fill, eyedropper, colour picker) | |
| M6 | Dock shell (replaces the temporary layer panel; shortcut rebinding) | |
| M7 | `.gopaint` save/load | |
| M8 | PNG / GIF / MP4 export | |

## Commands

```sh
dotnet build Gopaint.sln                                   # builds Core, tests, and the Godot assembly
dotnet test tests/Gopaint.Core.Tests                       # Core unit tests (xUnit, headless)
dotnet test tests/Gopaint.Core.Tests --filter "FullyQualifiedName~SparseTileGridTests"   # single class/test
```

Godot is not on PATH. The editor is at `C:/Users/Permutable/sorted stuff/Godot/GodotEngines/4.7.1-stable-mono/Godot_v4.7.1-stable_mono_win64/Godot_v4.7.1-stable_mono_win64.exe` (use the `_console.exe` sibling from a shell to see output); the `mcp__godot__*` tools (`run_project`, `get_debug_output`, `launch_editor`) can also run the app. Build with `dotnet build` before running — Godot loads the assembly from `.godot/mono/temp/bin`.

Visual check without a human: the app accepts a dev flag that renders, saves a PNG and quits (always wrap in `timeout`):

```sh
timeout 60 "<godot>_console.exe" --path . -- --screenshot=<abs path>.png [--zoom=4] [--rot=30] [--demo-strokes] [--undo]
```

`--demo-layers` sets "Shapes" to Multiply, adds a layer clipped to it and paints a band that must show only inside the discs. `--perf [--perf-size=800]` draws big brush + eraser strokes, then toggles layer opacity/clipping, and prints a per-stage timing table (`app/dev/DevStats.cs`; wrap new hot paths in `DevStats.Start/Stop`). Measure before optimizing. `--demo-strokes` feeds synthetic pen events (pressure-ramped brush stroke, eraser cut, stabilized line) through the real input path via `Input.ParseInputEvent`; `--undo` then undoes the last one. Perf smoke tests are tagged `Category=Perf` (run with `-c Release --filter "Category=Perf"`; Godot runs Debug builds, which are slower).

## Architecture

Two layers, strictly separated:

- **`src/Gopaint.Core`** — plain .NET 8 library with **no Godot dependency** (a test enforces this). Owns the document model, tiles, brush/stroke math, compositor, undo, and file I/O. Mutators are `internal`; tests see them via `InternalsVisibleTo`.
- **Godot project (`Gopaint.csproj`, scenes/scripts under `app/`)** — thin shell: stylus input, display, dock UI, export process I/O. `Gopaint.csproj` excludes `src/**` and `tests/**` from compilation and references Core as a project; `src/` and `tests/` contain `.gdignore` so the Godot editor skips them.

Key design rules (rationale in the decision record):

- **Pixels are CPU-authoritative.** Canvas data is sparse 256×256 RGBA8 *premultiplied* tiles (`CoreInfo.TileSize`), copy-on-write so undo snapshots and duplicated cels share references. Compositing (blend modes, clipping) runs on the CPU per dirty tile; the GPU only displays composite tiles via `RenderingServer` textures/canvas items. Don't create a node per tile or per stroke, and don't move painting to GPU readback paths — a GPU path would go behind an `IDabRasterizer`-style interface.
- **Stroke pipeline:** input samples (pressure/tilt/pen_inverted, `Input.UseAccumulatedInput = false`) → stabilizer → dab spacer → per-stroke buffer (max-alpha "wash") → commit into the cel as a command.
- **Timeline is cel-decoupled:** each layer has a `Track` = cel library + keys (`frame → CelId?`); a key holds until the next key, null = blank, cycles reuse a CelId. The MVP UI presents it as a simple flipbook. Layers/cels are polymorphic so vector layers (Tier 2) slot in without format changes.
- **Every edit is an `ICommand`** run through `CommandHistory` (undo/redo). Core reports changes with plain C# events; App views subscribe. App-side session state lives in a single `AppState` autoload.
- **Project files** are `.gopaint` zips (versioned `manifest.json` + raw tiles, `CoreInfo.FileFormatVersion`), never Godot `.tres`.

## Conventions & gotchas

- Godot C# classes must be `partial`; Core classes must not use any `Godot.*` type.
- `.godot/` is editor cache — never edit. `*.import` files are generated. `project.godot` is normally edited via the editor; keep its format if editing by hand.
- `project.godot` uses low-processor mode (idle app); toggle it off at runtime during strokes/playback for input latency. While it's on, an idle app draws no frames, so awaiting `FramePostDraw` hangs.
- Raw `RenderingServer` canvas items: siblings are sorted by draw index with an **unstable** sort, so overlapping sibling RIDs need explicit `CanvasItemSetDrawIndex` (nodes do this for you). `CanvasView` keeps the checkerboard and the tiles under separate parents for this reason.
- Shortcuts are Input Map actions registered from code in `app/input/Shortcuts.cs` (`gp_*` names); match them with `IsActionPressed(..., exactMatch: true)` so Ctrl+Z doesn't also fire on Ctrl+Shift+Z. Don't name a namespace `Gopaint.App.Input` — it would shadow `Godot.Input`.
- `AppState` (autoload, `AppState.Instance`) owns the document, `CommandHistory`, active layer/frame, tool and brush; it exposes C# events because Core types can't go through Godot signals.
- Stroke flow: `CanvasView` → `BrushTool` → Core `StrokeSession`; the live stroke is shown by passing `StrokePreview` to `FrameCompositor`, and on pen-up a `StrokeCommand` goes through the history, whose `Document.TilesChanged` event refreshes the display. Mouse-button events have no pressure, so the press point is emitted with the first motion's pressure.
- Low-processor mode is switched off during a stroke and restored to its previous value afterwards. `AppState.IsStroking` is set meanwhile; undo/redo and layer edits are ignored until pen-up.
- Layers: `FrameStack.Resolve` decides per frame which cel each layer shows; both compositors use it. A hidden layer stays in the stack as an empty entry so a hidden clip base hides its clipped layers. Clipping = masked by the alpha of the nearest non-clipping layer below (the base, even at opacity 0); a clipped layer with no base draws unclipped. `Document.LayersChanged` carries a `LayerChangeKind`: `Appearance` re-composites only that layer's tiles, `Structure` the whole canvas, `Metadata` nothing.
- Layer edits go through `AppState` helpers (`AddLayer`, `SetLayerProperties`, …), which build `AddLayerCommand` / `RemoveLayerCommand` / `MoveLayerCommand` / `SetLayerPropertiesCommand`. Slider drags pass `mergeWithPrevious` after the first value so a drag is one undo step (`IMergeableCommand`). Layer panel widgets use `FocusMode.None` so the canvas keeps the keyboard.

## Performance invariants (paint loop)

- `Gopaint.Core.csproj` sets `<Optimize>true</Optimize>` in every configuration because Godot runs Debug builds (unoptimized Core was ~5–19× slower). Hot kernels also use `[MethodImpl(AggressiveOptimization)]`, and `Warmup.Run` JITs the pipeline on a background thread at startup.
- Live preview uses `PreviewCompositor`: it caches the composite of layers *below* the active one per tile and recomposites only the `StrokeBuffer`'s per-tile dirty rectangles. Layers above are blended one at a time (no pre-combining) so the preview stays **bit-identical** to `FrameCompositor` + commit — `FastPathEquivalenceTests` enforces this, and `CanvasView` relies on it to skip re-compositing on pen-up. It covers every blend mode and the clipping setups (active layer as base, active clipped, hidden/zero-opacity base) — add a setup there for any new layer feature. Blend modes are generic kernels over `IBlendOp` structs (JIT-specialized); Normal keeps its own kernel.
- `TileDisplay` keeps each tile's composite on the CPU; bulk refreshes (undo, rebuild) composite tiles with `Parallel.For` and upload on the main thread. Godot 4 has no partial texture update, so each refresh uploads a whole 256² tile (~0.13 ms).
- Large dabs use a squared-distance lookup table with linear interpolation for the soft interior and the exact formula for the 1px antialiasing rim.
- LF line endings, UTF-8.
