# Decouple Strokes from Timeline Exposure to Build Animation Software in Godot

A technical breakdown of Krita, FlipaClip, Clip Studio Paint, ibisPaint, and Toon Boom Harmony, translated into an actionable Godot 4 architecture and feature roadmap.

## Core Architectural Thesis

Across the five leading 2D tools, the defining engineering divide is not brush count—it is how **canvas pixels**, **vector curves**, and **timeline exposure** are separated in memory. Beginner flipbooks like FlipaClip bind each drawing directly to a frame slot, whereas studio tools like Clip Studio Paint and Toon Boom Harmony store drawings in an asset pool and reference them on an exposure timeline. To build responsive drawing and animation software in Godot 4, pair raw unaccumulated stylus input with chunked `ImageTexture` or `Mesh2D` stroke rendering, and keep timeline cels decoupled from drawing buffers.

---

## Five Archetypes of 2D Drawing and Animation

Each of the five reference applications optimizes for a different point on the speed-versus-control spectrum. Studying them side by side clarifies which mechanics are universal baseline expectations and which belong in advanced milestones.

| Application | Primary Focus | Stroke & Layer Model | Animation Paradigm | Rigging & Deformers | Audio & Camera |
| :--- | :--- | :--- | :--- | :--- | :--- |
| [Krita](https://krita.org/en/features/) | Open-source digital painting & traditional 2D animation | 9+ specialized raster brush engines (Color Smudge, Particle, Filter) plus SVG vector layers and transform masks | Frame-by-frame timeline with animated paint layers, onion skinning, and Animation Curves for opacity/transform | Keyframeable Transform Masks for position, rotation, and scale | Audio import on timeline; video and image-sequence export |
| [FlipaClip](https://support.flipaclip.com/article/113-newversion) | Mobile-first frame-by-frame flipbook animation | Lightweight raster brushes, fill bucket, lasso transform, shapes, and text; 3 free layers (unlimited in Plus) | Direct frame-by-frame flipbook timeline with configurable onion skinning and video/photo rotoscoping | None (pure frame-by-frame redraw or lasso cut-and-move) | Up to 6 separate audio tracks (music, SFX, voice-over); MP4, GIF, PNG sequence export |
| [Clip Studio Paint](https://www.clipstudio.net/en/animation/) | Illustration, comics, and commercial 2D anime/cartoon production | Pressure-sensitive raster brushes plus editable vector layers (control points, line-width adjustment, vector eraser) | Animation Folders holding numbered cels assigned to Timeline frames; digital exposure sheet (`.xdts`) support | 2D Camera Folders for pans, zooms, and rotations; keyframeable layer transforms | Audio track scrubbing; 2D camera export; OpenToonz scene & movie export |
| [ibisPaint](https://ibispaint.com/newFeature.jsp?lang=en) | High-speed mobile & desktop illustration with light animation | Customizable raster brushes with per-brush Stabilizer and Fade, clipping masks, alpha lock, screen tones, and rulers | Dedicated Animation Mode with frame-based canvas playback and layer solo/clipping workflows | 3D material pose/object placement and canvas transform undo/redo | Multi-source audio mixing (BGM, voice, SFX) in animation; video export |
| [Toon Boom Harmony](https://helpcentre.toonboom.com/hc/en-ca/articles/45860292946835-About-bitmap-and-vector-in-Harmony) | Studio-grade paperless & cut-out rigged 2D production | Vector, bitmap, and hybrid Textured Vector Brush (bitmap texture inside vector envelopes) with 4 art layers per drawing | Exposure-based timeline with Drawing Substitutions, Peg hierarchies, and automated lip-sync mapping | Bone, Curve, Envelope, and Shape-Aware Deformers; Node View compositing | Multi-plane Z-depth 2D/3D camera parallax, Cutter masks, and full audio lip-sync |

---

## Brush Engines, Stabilization, and Layer Mechanics

Raw pointer coordinates from a mouse or stylus are noisy and unevenly spaced. Every serious drawing app inserts a smoothing and interpolation stage before pixels hit the canvas:

- **Input Stabilization:** [Krita](https://krita.org/en/features/) offers three distinct brush stabilizers alongside a Dynamic Brush tool that simulates drag and mass, while [ibisPaint](https://ibispaint.com/newFeature.jsp?lang=en) lets artists tune Stabilizer and Fade-in/out parameters independently per brush.
- **Raster vs. Vector vs. Hybrid Strokes:** [Clip Studio Paint](https://www.clipstudio.net/en/functional_list/) lets artists draw on vector layers using the same pen feel as raster layers, then retroactively simplify curves, connect lines, or thicken strokes via control points. [Toon Boom Harmony](https://helpcentre.toonboom.com/hc/en-ca/articles/45860292946835-About-bitmap-and-vector-in-Harmony) goes further with its Textured Vector Brush, wrapping a bitmap texture inside a vector envelope so animators can recolor and reshape textured ink lines without redrawing—though Harmony notes that overlapping hybrid strokes increase file size and memory load.
- **Layer Compositing:** [ibisPaint's layer system](https://ibispaint.com/lecture/index.jsp?no=83&lang=en) demonstrates the non-negotiable baseline: Clipping Masks (constraining upper shading layers to the alpha silhouette of a base layer), Alpha Lock (painting only existing non-transparent pixels), and standard blend modes such as Multiply for shadows, Add for highlights, and Overlay for color grading.

---

## Timeline Paradigms, Onion Skinning, and Rigging

Animation workflows split into three distinct architectural models:

1. **Direct Flipbook Frames:** In [FlipaClip](https://support.flipaclip.com/article/17-onion-skinning), every frame is a self-contained canvas state, making it immediately intuitive for beginners while onion skinning overlays tinted previous and next frames—a convention [Krita](https://docs.krita.org/en/user_manual/animation.html) refines with configurable red/green past-and-future tints in its Onion Skin docker.
2. **Cel-Decoupled Exposure Timelines:** [Clip Studio Paint](https://tips.clip-studio.com/en-us/articles/2047) groups cels inside an Animation Folder and assigns them to specific frame numbers on the Timeline, letting a single drawing hold for 2, 4, or 12 frames or repeat in a cycle without duplicating pixel data.
3. **Node-Based Puppet Rigging:** [Toon Boom Harmony](https://learn.toonboom.com/courses/rigging-1) extends cel decoupling into Drawing Substitutions and Peg hierarchies: drawing layers hold swappable mouth, hand, or eye shapes, while parent Pegs store position, rotation, scale, and pivot transforms, and [Bone, Curve, Envelope, and Shape-Aware Deformers](https://docs.toonboom.com/help/harmony-24/premium/deformation/shape-aware-deformation-types.html) bend artwork smoothly across keyframes.

### Feature Coverage Matrix

| Mechanic | FlipaClip | ibisPaint | Krita | Clip Studio Paint | Toon Boom Harmony |
| :--- | :---: | :---: | :---: | :---: | :---: |
| Raster Brush Engine | Yes | Yes | Yes | Yes | Yes |
| Onion Skinning | Yes | Yes | Yes | Yes | Yes |
| Audio Tracks | Yes | Yes | Yes | Yes | Yes |
| Vector Stroke Editing | No | No | Yes | Yes | Yes |
| Cel / Exposure Decoupling | No | No | Yes | Yes | Yes |
| 2D Camera Keyframing | No | No | No | Yes | Yes |
| Bone & Mesh Deformers | No | No | No | No | Yes |
| Node Graph Compositing | No | No | No | No | Yes |

---

## Essential Feature Roadmap for a Godot 4 Application

Rather than trying to match Harmony's node graph on day one, structure your Godot 4 roadmap into three progressive tiers. Each tier delivers a complete, usable tool while laying the data structures needed for the next.

### Tier 1 · Core Drawing & Flipbook MVP
- **Canvas & Viewport:** Pan, zoom, and canvas rotation with crisp nearest/linear filtering.
- **Stylus Capture:** Pressure, tilt, and pen-eraser inversion with a configurable stroke stabilizer.
- **Raster Brush & Fill:** Stamp-based brush engine (size, opacity, spacing) plus flood fill and eraser.
- **Layer Stack:** Visibility, opacity, alpha lock, clipping masks, and core blend modes.
- **Basic Timeline:** Frame-by-frame playback, FPS selector, and tinted past/future onion skinning.
- **Command History:** Undo/redo stack backed by dirty-tile snapshots rather than full-canvas copies.

### Tier 2 · Production Animation & Vector
- **Cel Decoupling:** Separate Drawing Library from Timeline Exposure so cels hold or loop without duplication.
- **Vector Layers:** Editable Bezier/polyline strokes with post-draw width tapering and simplification.
- **Selection & Transform:** Lasso/marquee selection, free transform, and keyframeable layer transforms.
- **Drawing Aids:** Symmetry mirrors, perspective grids, and snap-to-ruler guides.
- **Audio Scrubbing:** Multi-track WAV/OGG waveform display synced to timeline frame ticks.
- **Export Pipeline:** PNG image sequences, animated GIF, and FFmpeg-piped MP4 video export.

### Tier 3 · Studio Rigging & Compositing
- **Peg & Bone Rigging:** Hierarchical transform pivots with forward/inverse kinematics and mesh deformers.
- **Drawing Substitutions:** Fast cel-swapping picker for hands, eyes, and phoneme mouth shapes.
- **2D Camera & Parallax:** Keyframeable camera bounds with Z-depth parallax across background planes.
- **Masking & Cutters:** Non-destructive invert-cutters and live shader filter layers (blur, glow, color grade).
- **Custom Brush Creator:** Shareable brush preset format with custom tip textures and dynamics curves.

### Mapping Features to Godot 4 Engine Primitives

| Feature Domain | Godot 4 Engine Primitives | Implementation Notes & Tradeoffs |
| :--- | :--- | :--- |
| Stylus Input | [`InputEventMouseMotion`](https://docs.godotengine.org/en/4.4/classes/class_inputeventmousemotion.html) | Read `pressure` (0.0–1.0), `tilt` (-1.0 to 1.0 on X/Y), and `pen_inverted` for hardware eraser support. |
| Raster Canvas | `Image`, `ImageTexture`, `SubViewport`, or Compute Shaders | Split large canvases (e.g., 4K) into 256×256 or 512×512 tile chunks so brush stamps and undo snapshots only touch dirty tiles. |
| Vector Strokes | `Line2D`, `Polygon2D`, or custom `ArrayMesh` | The official [Graphics Tablet Input Demo](https://store.godotengine.org/asset/godot-foundation/graphics-tablet-input-demo/) uses `Line2D` with 2D MSAA for quick prototypes, but long sessions should bake older strokes into chunks or custom meshes to avoid node-tree overhead. |
| Layer Compositing | [`CanvasItem`](https://docs.godotengine.org/en/stable/classes/class_canvasitem.html) shaders & `CanvasGroup` | Implement blend modes (Multiply, Add, Overlay), alpha lock, and clipping masks via fragment shaders or nested `SubViewport` passes. |
| Timeline & Cels | Custom `Resource` data model (not `AnimationPlayer` alone) | Build a lightweight frame-index array mapping frame numbers to Cel IDs so holding or swapping drawings mirrors CSP and Harmony. |
| Rigging & Deformers | `Skeleton2D`, `Bone2D`, `Polygon2D` | Map character parts to weighted `Polygon2D` meshes driven by `Skeleton2D` bones for Harmony-style cut-out deformation. |
| Audio & Export | `AudioStreamPlayer`, `Viewport.get_texture()`, external FFmpeg | Render frames headlessly or via `SubViewport` to PNGs, then pipe to FFmpeg (or a GDExtension) for MP4/GIF muxing with audio. |

---

## Godot 4 Performance and Input Gotchas

Godot's default game-loop settings prioritize smooth frame pacing over raw pointer fidelity, which causes sluggish or faceted brush lines unless tuned explicitly. According to the [Godot Graphics Tablet Input Demo](https://store.godotengine.org/asset/godot-foundation/graphics-tablet-input-demo/), these adjustments are critical for crisp drawing:

- **Disable Input Accumulation & V-Sync:** Turning off input accumulation (`Input.use_accumulated_input = false`) and disabling V-Sync on desktop platforms eliminates pointer batching lag and captures high-frequency stylus samples cleanly, even if the UI frame rate dips.
- **Handle Windows Tablet Drivers:** If pen pressure or cursor alignment misbehaves on Windows, switch the Project Settings tablet driver from the default `winink` to `wintab` and verify the tablet is set to absolute positioning rather than relative mouse mode.
- **Guard Against Node Bloat:** Spawning a new `Line2D` node per stroke works for quick tests, but thousands of strokes will stall scene-tree traversal. Periodically rasterize committed vector strokes into tile chunks or merge them into batched `RenderingServer` canvas items.
- **Watch Platform V-Sync Constraints:** On Android, iOS, and Web exports, V-Sync is enforced at the OS level, so mobile builds rely heavily on predictive stroke smoothing and lightweight shader stamping to stay responsive.

---

## Sources

1. [Features | Krita](https://krita.org/en/features/)
2. [Animation with Krita — Krita Manual](https://docs.krita.org/en/user_manual/animation.html)
3. [Animation Curves Docker — Krita Manual](https://docs.krita.org/sl/reference_manual/dockers/animation_curves.html)
4. [Getting around the new version — FlipaClip Knowledge Base](https://support.flipaclip.com/article/113-newversion)
5. [Onion Skinning — FlipaClip Knowledge Base](https://support.flipaclip.com/article/17-onion-skinning)
6. [Adding Audio to your Animation — FlipaClip Knowledge Base](https://support.flipaclip.com/article/58-adding-audio-to-your-animation)
7. [Lasso Tool — FlipaClip Knowledge Base](https://support.flipaclip.com/article/82-lasso-tool)
8. [2D Animation App for All Levels | Clip Studio Paint](https://www.clipstudio.net/en/animation/)
9. [Basics of the Animation Feature — Clip Studio TIPS](https://tips.clip-studio.com/en-us/articles/2047)
10. [List of Functions (Detailed) — Clip Studio Paint](https://www.clipstudio.net/en/functional_list/)
11. [New Feature — ibisPaint](https://ibispaint.com/newFeature.jsp?lang=en)
12. [190. Blend mode details — How to use ibisPaint](https://ibispaint.com/lecture/index.jsp?no=83&lang=en)
13. [About bitmap and vector in Harmony — Toon Boom Help Centre](https://helpcentre.toonboom.com/hc/en-ca/articles/45860292946835-About-bitmap-and-vector-in-Harmony)
14. [Rigging 1 with Harmony Premium — Toon Boom Learn](https://learn.toonboom.com/courses/rigging-1)
15. [Shape-Aware Deformation Types — Toon Boom Documentation](https://docs.toonboom.com/help/harmony-24/premium/deformation/shape-aware-deformation-types.html)
16. [InputEventMouseMotion — Godot Engine 4.4 Documentation](https://docs.godotengine.org/en/4.4/classes/class_inputeventmousemotion.html)
17. [CanvasItem — Godot Engine Documentation](https://docs.godotengine.org/en/stable/classes/class_canvasitem.html)
18. [Graphics Tablet Input Demo — Godot Asset Store](https://store.godotengine.org/asset/godot-foundation/graphics-tablet-input-demo/)
