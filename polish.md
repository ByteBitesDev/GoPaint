# Polish list

Small follow-ups left open after M6b (layer groups) and M8 (export). Tick them off as they land. First pass done 2026-12-02.

## Export (M8)

- [x] **Test MP4 with a real ffmpeg.** ffmpeg 9.1 (winget): frames match the PNG sequence (PSNR 42–44 dB), soundtrack muxed (AAC, same 2.00 s as the video).
- [x] **MP4 quality / codec options:** Quality (Best/High/Medium/Small) and Encoding speed (Fast/Medium/Slow) presets; added WebM (VP9, alpha) and ProRes 4444 .mov (alpha).
- [x] **GIF dithering option:** None / Pattern (ordered, stable across frames) / Diffusion (Floyd–Steinberg); ignored when the palette is exact.
- [x] **Offer to download ffmpeg:** "Set up ffmpeg" dialog with *Install with winget* + *Locate ffmpeg…*, from the export dialog and video import (which resumes). Not bundled: see the decision record.
- [x] **APNG / animated WebP:** native APNG writer (lossless, alpha, exact delays); animated WebP through ffmpeg.

## Layers / groups (M6b)

- [x] **Wider layer panel and smaller thumbnails on nested rows:** right dock 290 px, thumbnails one step smaller per level, tighter indent and check columns, no "▣" prefix.
- [x] **Flatten group:** Layer → Flatten group, or the Merge button with a group active (`FlattenGroupCommand`).
- [x] **Group thumbnails:** the members' composite (`FrameCompositor.GroupContent`); a member's edit refreshes its groups' thumbnails.
- [x] **Save group fold state** in the `.gopaint` file (view state: no undo step, doesn't mark the document unsaved).
- [x] **Perf check for painting inside groups:** `--perf-group` (two groups deep, inner one isolated at 80%): preview refresh 1.29 ms/frame vs 0.94 at the top level, region composite 0.20 vs 0.11 ms; frame time unchanged (8.3 ms). No work needed.

## Misc

- [x] **Layer thumbnails missing right after opening a file:** rows without a thumbnail (opened file, new layer) render it at once, in parallel; edits still refresh on the timer.
- [ ] **`--demo-autokey` prints `copy keeps held pixels False · blank cel only stroke False · off keys unchanged False`** (CLAUDE.md documents `True`); already the case at `bb4b117`, before this polish pass. Check whether auto-key or the demo's check broke.
