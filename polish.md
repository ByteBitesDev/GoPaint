# Polish list

Small follow-ups left open after M6b (layer groups) and M8 (export). Tick them off as they land.

## Export (M8)

- [ ] **Test MP4 with a real ffmpeg.** Only the failure path has been checked so far (no ffmpeg on this machine). Install it (`winget install Gyan.FFmpeg`), then run `--demo-timeline --demo-fill --demo-export=<dir>`.
- [ ] **MP4 quality / codec options:** CRF and preset in the dialog (fixed at CRF 18, `medium` now); maybe WebM or ProRes.
- [ ] **GIF dithering option** for gradient-heavy art: the median-cut palette can band soft shading.
- [ ] **Bundle ffmpeg, or offer to download it**, so MP4 works without a manual install.
- [ ] **APNG / animated WebP**, if wanted: full-colour animations with transparency.

## Layers / groups (M6b)

- [ ] **Wider layer panel, or smaller thumbnails on nested rows:** layer names get cut off inside groups ("Lay", "Shap").
- [ ] **Flatten group:** turn a group into one raster layer (merge down refuses groups today).
- [ ] **Group thumbnails:** show the members' composite on group rows (currently none).
- [ ] **Save group fold state** in the `.gopaint` file (it's view state only now, reset on open).
- [ ] **Perf check for painting inside groups:** `--perf` only paints at the top level.

## Misc

- [ ] **Layer thumbnails missing right after opening a file:** they appear once the thumbnail timer fires; render them on open instead.
