# Gopaint architecture — decisions

Source research: [`docs/research/blueprint.md`](../research/blueprint.md).

| Decision | Choice | Why | Revisit when |
|---|---|---|---|
| Ambition | Real app; ship Tier 1 MVP first; data models built for Tier 2/3 | User goal | — |
| Platforms | Windows desktop + pen tablet first | Lowest input latency, simplest UI | Android/mobile wanted |
| Language | C# (.NET 8, Godot.NET.Sdk 4.7.1) | User choice; fast CPU pixel loops | — |
| Timeline model | Drawing library (cels) + exposure keys from day 1; MVP UI feels like a flipbook | Avoids a Tier 2 data/file migration | — |
| Canvas sizes | ≤1080p–4K, RGBA8 premultiplied | Animation-sized frames | 8K illustration wanted |
| MVP export | PNG sequence (native) + GIF + MP4 via external ffmpeg | Shareable from day 1 | Bundling ffmpeg |
| UI | Dockable panels (Krita/CSP style) | Scales to Tier 2/3 features | — |
| Vector layers | Tier 2; layer/cel types polymorphic now | Keeps MVP scope tight | — |
| Core/App split | `Gopaint.Core` = plain .NET lib, no Godot dependency; Godot project is a thin shell | Headless unit tests; model isolated from nodes | — |
| Pixel authority | CPU tiles (256×256, copy-on-write, sparse); CPU compositor per dirty tile (Parallel + SIMD); GPU only displays composite tiles | Undo/fill/save/alpha-lock without GPU readbacks; export == display | Profiling shows big-brush stamping over frame budget → GPU `IDabRasterizer` backend |
| Mutation & events | All edits are `ICommand`s via `CommandHistory`; Core raises plain C# events; App has one `AppState` autoload | No Godot types in Core | — |
| Blend modes (M3) | Normal, Multiply, Screen, Overlay, Darken, Lighten, Add, Difference — W3C separable formulas on premultiplied RGBA8 | Integer-exact in premultiplied form, cheap; covers common painting use | Color Dodge/Burn/Soft Light wanted (need division / straight alpha) |
| Clipping (M3) | CSP/Procreate style: clipped layer masked by base alpha; keeps its own opacity + blend mode against everything below; hidden base hides clipped layers; base opacity doesn't affect the mask | Matches what CSP/Procreate painters expect | Photoshop-style "group takes base opacity/mode" requested |
| Project file | `.gopaint` = zip: versioned `manifest.json` + deflated raw tiles | Safe to load (no `.tres` script embedding), inspectable | ORA/PSD interop wanted |

## Open / deferred
- MVP brushes **assumed**: round + textured-tip stamp, eraser, flood fill, eyedropper. Smudge, selection/lasso → Tier 2.
- ffmpeg **assumed** user-configured path with PATH auto-detect; bundling deferred.
- Tile compression / paging over memory budget → Tier 2.
