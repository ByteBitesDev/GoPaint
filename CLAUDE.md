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
| M3 | Layers: blend modes, clipping, alpha lock, layer commands, merge down + temporary panel (drag-reorder) | done |
| M4 | Timeline / onion skin: layer × frame grid panel, playback, FPS/length, new/duplicate drawing, insert/delete frame, remove key, tinted onion skin | done |
| M5 | Fill / colour: fill bucket (picture/layer borders, tolerance, expand, close gaps), eyedropper (I / hold Alt), FG/BG colours (X), colour panel, top tool bar | done |
| M6 | Dock shell: dock areas + tabs, menu bar + action registry, shortcut/button rebinding, Tree layer panel (thumbnails, multi-select, inline toggles), saved settings | done |
| M6b | Layer groups (pass-through default) | |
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
timeout 60 "<godot>_console.exe" --path . -- --screenshot=<abs path>.png [--zoom=4] [--rot=30] [--demo-layers] [--demo-merge[=N]] [--demo-drag] [--demo-strokes] [--demo-timeline] [--perf-play] [--demo-fill] [--demo-dock] [--demo-multi] [--demo-shortcuts] [--keep-settings] [--undo]
```

`--demo-layers` sets "Shapes" to Multiply, adds a layer clipped to it and paints a band that must show only inside the discs. `--demo-merge[=N]` then merges the active layer down N times (after `--demo-layers`: 1 bakes the band into Shapes; 2 also merges Shapes into the bottom Paper layer, which must not change the canvas, so `=1` and `=2` screenshots match pixel-for-pixel left of the panel). `--demo-drag` drags the bottom layer row to the top through Godot's GUI drag-and-drop (it warps the real OS cursor, since Godot takes drop positions from it). The dev script waits a few frames before any demo: positions measured before the first layout pass are wrong. `--demo-dock` drags the Layers tab onto the hidden lower-left section (it appears during the drag) and docks Timeline in the upper-left section via the Window-menu path (`dock: after tab drag layers in left.1, colour in right.0 · timeline in left.0`). `--demo-multi` multi-selects Shapes + Ink, hides/shows them and merges them (`layers Paper,Shapes`). `--demo-shortcuts` rebinds Undo to F2 and Redo to the mouse forward button through the Shortcuts dialog's capture path, presses both, and leaves the dialog and Edit menu open. Dev runs never read or write the user's `settings.json` (`AppSettings.Ephemeral`) unless `--keep-settings` is given — delete the file afterwards. `--perf [--perf-size=800]` draws big brush + eraser strokes, then toggles layer opacity/clipping, and prints a per-stage timing table (`app/dev/DevStats.cs`; wrap new hot paths in `DevStats.Start/Stop`). Measure before optimizing. `--demo-strokes` feeds synthetic pen events (pressure-ramped brush stroke, eraser cut, stabilized line) through the real input path via `Input.ParseInputEvent`; `--undo` then undoes the last one. `--demo-timeline` paints a 5-drawing ball flipbook on Ink (F7 between drawings), a stroke on a keyless layer (must print `keys 3 · +1 undo step`), lengthens drawing 2's hold, and ends on frame 4 with red/green onion skins visible; it prints the keys. `--perf-play` gives every layer a distinct drawing on 24 frames and times frame switches (`frame.show`; ~7 ms at 1080p, worst case). `--demo-fill` draws a closed ring and a ring with a ~9 px gap on Ink, fills them on a new "Colour" layer under Ink from the visible picture (must print `gap leaks without closing: True · with close gaps 12: leaks False, inside filled True`), then Alt+clicks the yellow (`Alt-pick → #FFCD28`) and right-clicks (pen barrel button) the blue (`pen-button pick → #468CFF`). Perf smoke tests are tagged `Category=Perf` (run with `-c Release --filter "Category=Perf"`; Godot runs Debug builds, which are slower).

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
- Actions: `Shortcuts` (`app/input/Shortcuts.cs`) holds the `gp_*` Input Map ids and default bindings (keys, or mouse/pen buttons right/middle/X1/X2, with modifiers); user overrides from `AppSettings` replace whole actions. `ActionRegistry` holds what each action does (name, category, menu group, enabled/checked) — `Main.RegisterActions` fills it. `ActionRegistry.Dispatch` is the only key dispatcher (`Main._UnhandledKeyInput`) and matches with `exactMatch: true` so Ctrl+Z doesn't also fire on Ctrl+Shift+Z; the canvas routes non-left buttons through `HoldFor`/`Dispatch`. Menus display bindings with `SetItemShortcutDisabled` so nothing fires twice. To add a command: an id + default in `Shortcuts`, one `Add(...)` in `Main.RegisterActions`. Don't name a namespace `Gopaint.App.Input` — it would shadow `Godot.Input`.
- `AppState` (autoload, `AppState.Instance`) owns the document, `CommandHistory`, active layer/frame, tool and brush; it exposes C# events because Core types can't go through Godot signals.
- Stroke flow: `CanvasView` → `BrushTool` → Core `StrokeSession`; the live stroke is shown by passing `StrokePreview` to `FrameCompositor`, and on pen-up a `StrokeCommand` goes through the history, whose `Document.TilesChanged` event refreshes the display. Mouse-button events have no pressure, so the press point is emitted with the first motion's pressure.
- Low-processor mode is switched off during a stroke and restored to its previous value afterwards. `AppState.IsStroking` is set meanwhile; undo/redo and layer edits are ignored until pen-up.
- Timeline: keys are edited only through `TrackEditCommand` factories (`NewDrawing`, `DrawingForStroke`, `RemoveKey`, `InsertFrame`, `DeleteFrame`; null = no-op) and `SetTimingCommand`; they raise `Document.TimelineChanged` (layer, or null for fps/length). A track's library holds only cels some key shows — commands retire the rest and undo restores them. New/duplicate never replace a drawing: on a drawing's own key frame they go to the next frame (shifting later keys only if that frame is a key). A stroke where the layer shows nothing first executes `DrawingForStroke` at pen-down (so the preview sees the cel); `CanvasView` merges the stroke into it (`mergeWithPrevious`) or `History.Rollback()`s it if the stroke changed nothing. `AppState.FrameChanged` is separate from `StateChanged` so playback doesn't refresh every panel.
- Frame display: `CanvasView` keeps an `ExposureSnapshot` of what each layer shows and on a frame/key change re-composites only `ChangedTiles` (union of old/new grids of layers whose exposure changed; nothing across holds; null = stack changed → all). Re-capture it after any other refresh. Onion skin (`OnionDisplay`) draws the active layer's neighbouring cels' raw tiles above the composite with `onion.gdshader` (tint + fade), textures cached by frozen `Tile` reference; `OnionSkin.Neighbours` steps by drawing (holds, blanks and repeated cels skipped).
- Fill: `FloodFill.Create` builds a canvas-sized mask (reference = frame composite or the active cel; scanline fill; gap closing = dilate borders by `CloseGapRadius`, flood, grow back; expand grows into border pixels) and commits it through a `StrokeBuffer` as a `StrokeCommand` named "Fill" — so alpha lock, undo and the blank-frame merge are the stroke paths. `AppState.FillAt` does the `DrawingForStroke` → fill → merge/rollback dance. The eyedropper uses `FrameCompositor.SamplePixel`. Foreground colour lives in `AppState.Brush.Color`.
- Shell (`app/shell/DockShell.cs`, built in code; `Main.tscn` is just the root): menu bar, tool bar, canvas with left/right/bottom dock areas, each a split of two sections (`left.0`/`left.1`…; top/bottom, or left/right for the bottom area). Sections are `TabContainer`s sharing a tabs rearrange group. Panels are registered in `DockShell.PanelDefs`; empty sections and areas hide, and every section shows a "Drop here" tab while a tab is dragged (Godot 4.7 tab drag data is `{type: "tab", tab_type: "tab_container_tab"}`). Node names can't contain `.`, so look sections up in `DockShell._areas`, not by node name. Panels get **reparented** when docked elsewhere, so they subscribe in `_Ready` and unsubscribe on `NotificationPredelete` — never in `_EnterTree`/`_ExitTree`. Toolbars use `HFlowContainer` so a long one wraps instead of pushing docks off-screen. Layout + bindings persist in `user://settings.json` (`AppSettings`, versioned, only differences from defaults; layout saves are debounced and flushed on window close).
- Layers: `FrameStack.Resolve` decides per frame which cel each layer shows; both compositors use it. A hidden layer stays in the stack as an empty entry so a hidden clip base hides its clipped layers. Clipping = masked by the alpha of the nearest non-clipping layer below (the base, even at opacity 0); a clipped layer with no base draws unclipped. `Document.LayersChanged` carries a `LayerChangeKind`: `Appearance` re-composites only that layer's tiles, `Structure` the whole canvas, `Metadata` nothing.
- Layer edits go through `AppState` helpers (`AddLayer`, `SetLayerProperties`, …), which build `AddLayerCommand` / `RemoveLayerCommand` / `MoveLayerCommand` / `SetLayerPropertiesCommand`. Slider drags pass `mergeWithPrevious` after the first value so a drag is one undo step (`IMergeableCommand`). Panel widgets use `FocusMode.None` so the canvas keeps the keyboard. Several layers at once go through `MultiLayerEdits` (Core), which return an already-applied `MacroCommand` (its first `Do` is a no-op) — one undo step.
- Merge down (`MergeDownCommand`, Ctrl+E) bakes the upper layer's opacity/blend mode against the lower layer's pixels only and keeps the lower layer's settings, so the picture is unchanged only when lower is the bottom layer at Normal/100% (a test checks every mode). It does all pixel work when the command is built and never writes an existing grid: new cels per distinct (upper, lower) cel pair over the union of key frames, sharing untouched tiles. Unavailable for the bottom layer, hidden layers, or a clipped lower under an unclipped upper (`MergeDownCommand.Check`).
- Layer panel (`LayersPanel`) is a `Tree` (multi-select; the cursor row is the active layer; `AppState.SelectedLayers` always contains it). TreeItems aren't ref-counted: `Free()` them, never just remove. Drag-reorder uses `SetDragForwarding` on the tree with `DropModeFlags = Inbetween` during a drag; the selection moves as a block (`MultiLayerEdits.MoveBlock`). Thumbnails (`Thumbnail.Render`, box filter) re-render on a short timer, never during strokes or playback. Rows are top-first; Document index 0 is bottom.

## Performance invariants (paint loop)

- `Gopaint.Core.csproj` sets `<Optimize>true</Optimize>` in every configuration because Godot runs Debug builds (unoptimized Core was ~5–19× slower). Hot kernels also use `[MethodImpl(AggressiveOptimization)]`, and `Warmup.Run` JITs the pipeline on a background thread at startup.
- Live preview uses `PreviewCompositor`: it caches the composite of layers *below* the active one per tile and recomposites only the `StrokeBuffer`'s per-tile dirty rectangles. Layers above are blended one at a time (no pre-combining) so the preview stays **bit-identical** to `FrameCompositor` + commit — `FastPathEquivalenceTests` enforces this, and `CanvasView` relies on it to skip re-compositing on pen-up. It covers every blend mode and the clipping setups (active layer as base, active clipped, hidden/zero-opacity base) — add a setup there for any new layer feature. Blend modes are generic kernels over `IBlendOp` structs (JIT-specialized); Normal keeps its own kernel.
- `TileDisplay` keeps each tile's composite on the CPU; bulk refreshes (undo, rebuild) composite tiles with `Parallel.For` and upload on the main thread. Godot 4 has no partial texture update, so each refresh uploads a whole 256² tile (~0.13 ms).
- Large dabs use a squared-distance lookup table with linear interpolation for the soft interior and the exact formula for the 1px antialiasing rim.
- LF line endings, UTF-8.
