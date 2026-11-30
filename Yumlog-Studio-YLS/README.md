# Yumlog Studio | YLS logo assets

**Scope:** Logo assets only. No application source, layout, styling, behavior, manifests, build configuration, or GitHub files were changed.

## Design
The logo is a geometric, OCR-A-inspired custom vector reconstruction of the approved YLS concept, not an exact rendering of a licensed OCR-A font. It preserves chamfered letter contours, a blackgrid fill, and a flat lime-green outline. All YLS letter shapes are paths; no font installation is needed. Exterior backgrounds are transparent. The black app tile provides contrast on light and dark desktop surfaces. At small sizes the lettering is optically simplified to solid green; the 16, 20, and 24 px marks have size-specific geometry. Detailed blackgrid outlines are retained at 64 px and larger. No glow, shadows or gradient.

| Color | Value |
|---|---|
| Studio green (existing theme accent) | #B8F381 |
| Blackgrid base (proposed logo color) | #080A0B |
| Grid line (proposed logo color) | #202627 |

## Files
- `masters/yls-wordmark.svg`: primary outlined YLS mark, transparent exterior.
- `masters/yls-app-icon.svg`: detailed square tile, transparent corners.
- `masters/yls-compact-icon.svg`: small-size tile and 32 px header master.
- `masters/yls-micro-{16,20,24}.svg`: pixel-specific shell variants.
- `masters/yumlog-studio-header.svg`: standalone, outlined-vector header lockup; the existing app wordmark need not be replaced.
- `masters/yls-wordmark-{mono-dark,mono-light,solid-green}.svg`: additional monochrome masters.
- `png/`: transparent PNG exports of icons, wordmark and header lockup (16–1024 px square icons, wordmark up to 2048 px wide).
- `repo-overlay/`: logo files arranged relative to the Yumlog repository root; contains only brand assets, not code or configuration changes.
- `qa/`: visual contact sheets and machine-readable validation.

## Repository mapping (reference only)
Reviewed `DarbotLM/yumlog` main commit `374de16d296aab4b0409c15ff720927e85505465`.

- The native Windows icon is `repo-overlay/apps/Yumlog.Native/Assets/Yumlog.ico` (15 independently rendered resolutions, 16–256 px).
- The existing package manifest names `Square44x44Logo.png`, `Square150x150Logo.png`, and `StoreLogo.png` under `apps/Yumlog.Native/Assets/`. Matching base and DPI-qualified logo files are provided, as are target-size variants for the 44 px logo. The qualified variants are candidate assets, not a certified Microsoft Store package.
- The header icon is `repo-overlay/apps/Yumlog.Native/Studio/branding/yls-header-icon.svg`. The existing header uses a 32 px CSS mark, so the compact icon is the intended replacement, with the existing Yumlog Studio text and UI unchanged.
- The existing project file currently overwrites the three manifest logos from generic Windows App SDK assets during `PackageMsix`; copying these files alone is therefore not sufficient to change a packaged release. The current executable and header do not reference the new icon files. Wiring those references is outside this asset-only delivery.

## Validation and limitations
PNG files were decoded and checked for dimensions and RGBA; SVG masters parsed; ICO entries were independently decoded and compared against their source PNGs. Visual previews cover light and dark shell backgrounds and small raster sizes. Windows runtime rendering, MSIX build/signing, Store certification and installation were not tested. The repository was inspected read-only; nothing was committed or deployed.
