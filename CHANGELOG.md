# Changelog

All notable changes to **WinPDF** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.0.7] - 2026-12-31

### Added
- **In-App Background Update Checker & Auto-Updater:** Automatically checks GitHub Releases (`Cedrickylo/winPDF`) in the background off the UI thread without blocking startup or PDF rendering, and silently skips checking when offline.
- **Native WinUI 3 Update Notification & Release Notes:** Displays a non-intrusive Fluent notification card with formatted release notes, live download progress, and a full **Update available** dialog (`UpdateAvailableDialog`) with version comparison, SHA-256 checksum verification against `SHA256SUMS.txt`, and **Skip this version** support.
- **One-Click Silent Auto-Update & Relaunch:** Clicking **Download & update** downloads and verifies the installer directly inside WinPDF, prompts to save any unsaved open PDFs first, runs the silent Inno Setup upgrade (`/AUTOUPDATE=1`), and automatically relaunches WinPDF when finished.
- **Configurable Update Schedule in Settings:** Added an **Updates** section in Settings to enable/disable automatic update checks, choose between **Every app launch** or **Every specified days** (`1–365` days), or trigger a manual **Check for updates** anytime.

## [1.0.6] - 2026-12-30

### Added
- Inline editable numeric zoom input (`InlineNumericValue`) for precise Organize Pages thumbnail scaling (`64%–200%`).
- Expanded editable annotation round-tripping and rotation coordinate handling across `0°`, `90°`, `180°`, and `270°` pages.

### Fixed
- Fixed Organize Pages thumbnail layout, marquee selection, and display-scale edge cases.
- Fixed sticky note rotation flags (`/F` `Print | NoZoom | NoRotate`) and popup pruning on re-save.

## [1.0.5] - 2026-12-30

### Added
- Touch pinch-to-zoom arbitration (`TouchPinchArbitration`) and improved touchscreen panning/scrolling behavior.
- Adaptive power budget policy (`PowerBudgetPolicy`) with Windows 11 EcoQoS Efficiency Mode and background tab sleeping.

### Fixed
- Improved custom WinUI 3 title bar drag region and responsive tab strip handling across display DPI scales.
- Fixed tiled page surface rendering and system animation/transparency effect synchronization.

## [1.0.4] - 2026-12-29

### Added
- Refined selection UI and streamlined toolbar controls for Annotate, Edit, Convert, and Organize modes.
- Enhanced Protect PDF dialog with presets (*Read-only*, *Allow printing only*, *Allow printing & forms*, *Open password only*, *Custom*), AES-256 / AES-128 selection, and strong owner password generator.

### Fixed
- Resolved QA/QC audit findings across forms, comments, printing options, attachment security, and crash recovery.

## [1.0.2] - 2026-12-29

### Added
- Native text selection and context menu actions directly in the PDF viewport with optimized text highlighting.
- Single-instance external file opening behavior (`Open in running window`, `Reuse when no PDF is open`, or `Always open in new window`).
- Automatic shared runtime detection and `winget` / offline `prereqs\` installation in the Inno Setup installer.

## [1.0.0] - 2026-12-28

### Added
- Initial release of **WinPDF**: native Windows 10/11 WinUI 3 + Win2D offline PDF reader, annotator, editor, organizer, and converter.
- Multi-tab Fluent interface with Mica/Mica Alt/Acrylic backdrops, drag-and-drop tab tear-off/reordering, Light/Dark/Sepia/Custom reading themes, and Full Screen (`F11`) / Slideshow (`F5`) modes.
- Out-of-process **Native AOT** PDFium worker (`WinPdf.Worker`), isolated batch/OCR worker (`WinPdf.JobWorker`), and optional File Explorer PDF thumbnail shell extension (`WinPdf.ShellExt`).
- Full offline toolset: Annotations, Freehand Ink, Shapes, Sticky Notes, Stamps, AcroForm filling, Signature Pad, Redaction, Watermarks, Headers & Footers, Page Organization, Windows OCR, Office/Image/Text conversions, and Batch Tools.
- Modern dark/light Inno Setup Windows installer (`WinPdf-Setup-*-x64.exe`).
