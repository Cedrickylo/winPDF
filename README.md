<div align="center">
  <img src="assets/logo.png" alt="WinPDF logo" width="96" height="96" />
  <h1>WinPDF</h1>
  <p>
    A fast, lightweight, <strong>100% offline</strong> native <strong>Windows 11 WinUI 3 &amp; Win2D</strong> PDF reader, annotator, editor, organizer, and converter — powered by an out-of-process <strong>Native AOT PDFium</strong> worker with zero cloud uploads and zero telemetry.
  </p>

  <p>
    <a href="https://github.com/Cedrickylo/winPDF/releases/latest">
      <img src="https://img.shields.io/github/v/release/Cedrickylo/winPDF?style=flat-square&amp;label=Release&amp;color=C42B1C" alt="Latest Release" />
    </a>
    <img src="https://img.shields.io/badge/Windows-11%20%2F%2010%20(x64)-0078D4?style=flat-square&amp;logo=windows11&amp;logoColor=white" alt="Windows 11 / 10 x64" />
    <img src="https://img.shields.io/badge/.NET-11.0%20WinUI%203-512BD4?style=flat-square&amp;logo=dotnet&amp;logoColor=white" alt=".NET 11 WinUI 3" />
    <img src="https://img.shields.io/badge/Privacy-100%25%20Offline-10893E?style=flat-square" alt="100% Offline" />
    <a href="LICENSE">
      <img src="https://img.shields.io/github/license/Cedrickylo/winPDF?style=flat-square&amp;color=333333" alt="MIT License" />
    </a>
  </p>

  <p>
    <a href="#visual-tour">Visual Tour</a> •
    <a href="#features">Features</a> •
    <a href="#architecture">Architecture</a> •
    <a href="#installation">Installation</a> •
    <a href="#building-from-source">Build from Source</a> •
    <a href="#keyboard-shortcuts">Shortcuts</a>
  </p>

  <br />
  <img src="assets/screenshots/reader.png" alt="WinPDF Document Reader View" width="100%" />
</div>

---

## Visual Tour

<table>
  <tr>
    <td width="50%" valign="top">
      <img src="assets/screenshots/home.png" alt="WinPDF Home Workspace" width="100%" />
      <p align="center"><strong>Home Workspace</strong> — Quick-launch hero, recent files, shortcuts &amp; batch tools strip on native Mica.</p>
    </td>
    <td width="50%" valign="top">
      <img src="assets/screenshots/annotate.png" alt="WinPDF Annotate Mode" width="100%" />
      <p align="center"><strong>Annotate &amp; Review</strong> — Text highlights, shapes, freehand ink, sticky notes, stamps &amp; live inspector.</p>
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <img src="assets/screenshots/organize.png" alt="WinPDF Organize Pages View" width="100%" />
      <p align="center"><strong>Organize Pages</strong> — Marquee box-select, drag-to-reorder grid, rotate, extract, split, merge &amp; compress.</p>
    </td>
    <td width="50%" valign="top">
      <img src="assets/screenshots/batch-tools.png" alt="WinPDF Batch Tools View" width="100%" />
      <p align="center"><strong>Offline Batch Tools</strong> — Drag-and-drop queue for merging, splitting, compressing, protecting &amp; converting.</p>
    </td>
  </tr>
</table>

---

## Features

### Native Windows 11 Interface & Reading Engine
- **True Fluent Design & Backdrops:** Built natively on **WinUI 3** and **Win2D** with **Mica**, **Mica Alt**, **Acrylic**, or **Solid** backdrops, automatic Windows Light/Dark theme sync, and fluid tab drag-and-drop reordering and tear-off windows.
- **GPU-Accelerated Tiled Rendering:** Crisp high-DPI rendering up to `500%` zoom with smart tile caching, inertial touch panning, and touch pinch-to-zoom arbitration.
- **Flexible Page Layouts & Themes:** Switch instantaneously between **Single**, **Double**, **Cover**, and **Reflow** layouts, vertical or horizontal scrolling, and **Light**, **Dark**, **Sepia**, or **Custom** reading color themes (*Slate*, *Forest*, *Amber*, *High Contrast*).
- **Navigation, Search & Presentations:** Resizable left pane with **Pages** thumbnails, document **Outline**, persistent **User Bookmarks**, and **Annotations** list; floating in-document search (`Ctrl+F`); distraction-free **Full Screen** (`F11`); and dedicated **Slideshow** presentation mode (`F5`).
- **Native Text Selection & Context Menus:** Select, copy, and highlight PDF text directly on the page with accurate coordinate mapping across `0°`, `90°`, `180°`, and `270°` rotated pages.

### Annotate & Review
- **Text-Aware Markup:** **Highlight**, **Underline**, and **Strikethrough** snapped cleanly to text runs, plus free-region **Area Highlight**.
- **Direct2D Freehand Ink & Shapes:** Smooth pen/mouse/touch drawing with **Per-Stroke** and **Brush-Area** eraser modes, plus **Line**, **Rectangle**, **Oval**, and **Arrow** shapes.
- **Notes, Callouts & Stamps:** Pin **Sticky Notes**, add **Text Box** callouts, and place preset (`APPROVED`, `CONFIDENTIAL`, `DRAFT`, `FINAL`, `REVIEWED`, `VOID`) or **Custom Stamps**.
- **Non-Destructive & Archival Control:** Full **Undo / Redo** (`Ctrl+Z` / `Ctrl+Y`), one-click **Hide Annotations** toggle, and **Flatten PDF** export to burn annotations and forms permanently into page content.

### Edit, Fill Forms, Sign & Protect
- **Direct Content Editing:** Insert formatted text (`Add Text`), place images (`Add Image`), attach files (with executable attachment safety checks), add web/page **Links**, and apply **Watermarks**, **Page Numbers**, or **Headers & Footers**.
- **Interactive Forms & Signatures:** Fill interactive **AcroForm** fields (with field highlighting and next-field navigation), stamp quick form marks (`✓`, `✕`, `●`, `─`, `□`, `■`), and draw or reuse saved signatures with the **Direct2D Signature Pad**.
- **Permanent Redaction & Encryption:** Black-bar **Redact** sensitive areas permanently and protect PDFs with **AES-256 (PDF 2.0)** or **AES-128 (PDF 1.6)** encryption, granular permission presets (*Read-only*, *Allow printing only*, *Allow printing & forms*, *Open password only*, *Custom*), and a built-in strong permissions password generator.
- **Create PDFs from Scratch:** Generate blank, lined, grid, dotted, graph, isometric, or music-staff PDFs across 15 standard paper sizes (Letter, Legal, Folio, Tabloid, ISO A0–A6, B4/B5), or create PDFs from local images or your Windows camera.

### Page Organization & Offline Batch Tools
- **Visual Organize Grid:** Drag pages to reorder, rubber-band marquee box-select, quick-select (*All*, *Odd*, *Even*, *Invert*), rotate, insert blank/patterned/PDF pages, replace, duplicate, delete, extract, split, merge, crop margins, resize, and compress—with live `64%–200%` thumbnail scaling.
- **Dedicated Batch Tools Workspace:** Process multi-file queues completely offline:
  - **PDF Tools:** Merge PDF, Split PDF (every *N* pages or custom ranges), Compress PDF (Lossless / Medium 150 DPI / High 105 DPI), Protect PDF, Fill Form.
  - **Convert to PDF:** Word (`.docx`), Excel (`.xlsx`), PowerPoint (`.pptx`), Images (`jpg`, `png`, `gif`, `bmp`, `heic`), RTF, Text & Markdown.
  - **Convert from PDF:** Word (`.docx`), Excel (`.xlsx`), PowerPoint (`.pptx`), Images (`PNG`, `JPEG`, `TIFF`, `BMP`), HTML Web Pages, XML, RTF, Plain Text & Markdown.
- **Built-In Offline Windows OCR:** Extract text from scanned pages or embed an invisible searchable text layer directly into PDFs using Windows' native on-device OCR engine.

### Efficiency, Stability & Windows Integration
- **Crash Recovery:** Automatically snapshots unsaved annotation drafts and offers one-click recovery on the Home screen after an unexpected close.
- **Windows 11 EcoQoS & Tab Sleep:** Automatically activates **Efficiency Mode** under battery saver, high memory, or idle periods and sleeps background PDF tabs to release native handles and bitmap RAM.
- **File Explorer Integration:** Optional COM Shell Extension (`WinPdf.ShellExt`) renders crisp page-1 PDF thumbnails with a subtle WinPDF badge right inside Windows File Explorer, plus clean single-instance window reuse settings.

---

## Architecture

WinPDF isolates untrusted PDF parsing and heavy conversion jobs out of the UI process so malformed files cannot crash the interface and idle memory stays low.

```mermaid
flowchart LR
    UI["WinPdf.App<br/>(WinUI 3 + Win2D Tiled Canvas)"]
    CORE["WinPdf.Core<br/>(Models, Annotations, Policies)"]
    WORKER["WinPdf.Worker<br/>(Native AOT PDFium Sandbox)"]
    JOBS["WinPdf.JobWorker<br/>(Office Export, Compression &amp; OCR)"]
    SHELL["WinPdf.ShellExt<br/>(COM File Explorer Thumbnails)"]

    UI --> CORE
    UI -- "Named Pipe IPC<br/>(Win32 Job Object)" --> WORKER
    UI -- "Isolated Job IPC<br/>(Win32 Job Object)" --> JOBS
    WORKER --> CORE
    JOBS --> CORE
    SHELL -. "Page 1 Preview" .-> EXPLORER["Windows File Explorer"]
```

---

## Installation

### Recommended: Windows Installer
1. Download an installer from [**GitHub Releases**](https://github.com/Cedrickylo/winPDF/releases/latest):
   - **`WinPdf-Setup-*-x64.exe` *(Standard / Online — ~17 MB)*** — Recommended for most users. Automatically installs any missing shared Microsoft runtimes via `winget`.
   - **`WinPdf-Setup-Offline-*-x64.exe` *(Offline / All-in-One)*** — Recommended for offline or air-gapped PCs. Bundles Microsoft's `.NET 11 Desktop Runtime (x64)` and `Windows App Runtime 2.x (x64)` directly inside the installer with no internet connection required.
2. Run the installer—it installs per-user by default (**no admin UAC prompt required** once runtimes are present) and adapts automatically to Windows Dark/Light mode.
3. Choose optional tasks during setup:
   - Register WinPDF in Windows **Open with** & **Default apps**
   - Enable **File Explorer PDF thumbnails** (with the WinPDF badge)
   - Create a Desktop shortcut

> [!NOTE]
> **Shared Microsoft Runtimes:** To keep disk usage minimal (~70 MB on disk with zero duplicate runtime storage), both installers use the shared Microsoft **.NET 11 Desktop Runtime (x64)** and **Windows App Runtime 2.x (x64)**. The Standard installer fetches missing runtimes via `winget`, while the Offline installer installs them directly from its built-in bundle.

### System Requirements
- **OS:** Windows 10 (version 2004 / build `19041` or later) or Windows 11, 64-bit (`x64`)
- **Runtimes:** `.NET 11 Desktop Runtime (x64)` & `Windows App Runtime 2.x (x64)` (auto-checked and installed by Setup)

---

## Keyboard Shortcuts

| Action | Shortcut |
| :--- | :--- |
| Open PDF | `Ctrl + O` |
| Create new PDF | `Ctrl + N` |
| Save / Save As | `Ctrl + S` / `Ctrl + Shift + S` |
| Print document | `Ctrl + P` |
| Close active tab | `Ctrl + W` |
| Next / Previous tab | `Ctrl + Tab` / `Ctrl + Shift + Tab` |
| Find in document / Go to page | `Ctrl + F` / `Ctrl + G` |
| Undo / Redo | `Ctrl + Z` / `Ctrl + Y` |
| Zoom in / Zoom out / Reset | `Ctrl + +` / `Ctrl + -` / `Ctrl + 0` |
| Add bookmark | `Ctrl + B` |
| Document properties / Delete page | `Ctrl + D` / `Ctrl + Shift + D` |
| Extract pages | `Ctrl + Shift + E` |
| Slideshow / Full screen | `F5` / `F11` |
| Delete selected annotation | `Delete` |
| Settings | `Ctrl + ,` |

---

## Building from Source

### Prerequisites
- Windows 10 (`19041+`) or Windows 11 (`x64`)
- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) (`winget install Microsoft.DotNet.SDK.11`)
- Windows App SDK 2.x / Windows SDK Build Tools
- *(Optional, for publishing the Native AOT `WinPdf.Worker`)* Visual Studio Build Tools with **Desktop development with C++**
- *(Optional, for building the installer)* [Inno Setup 6.6+](https://jrsoftware.org/isinfo.php) (`winget install JRSoftware.InnoSetup`)

### Build & Run Tests
```powershell
# Clone the repository
git clone https://github.com/Cedrickylo/winPDF.git
cd winPDF

# Build solution (x64 Release)
dotnet build WinPdf.slnx -c Release -p:Platform=x64

# Run the xUnit test suite
dotnet test WinPdf.slnx -c Release -p:Platform=x64
```

### Build the Windows Installer
```powershell
# Standard (online) installer only — fast default for local development
.\installer\build-installer.ps1

# Both Standard (online) and Offline (bundled runtimes) installers
.\installer\build-installer.ps1 -Variant All

# Offline installer only (automatically fetches & verifies Microsoft prereqs into installer\prereqs\)
.\installer\build-installer.ps1 -Variant Offline
```

---

## Project Structure

```text
.
├── WinPdf.slnx
├── Directory.Build.props             # Shared .NET 11 settings, version & x64/ARM64 targeting
├── bitbucket-pipelines.yml           # Automated Bitbucket → GitHub mirror pipeline
├── .github/workflows/release.yml     # Automated Windows installer build & GitHub Release on v* tags
├── assets/
│   ├── logo.png                      # App icon for README & documentation
│   └── screenshots/                  # Clean showcase screenshots (zero personal data)
├── installer/
│   ├── WinPdf.iss                    # Inno Setup 6.6+ dark/light online & offline installer script
│   ├── build-installer.ps1           # End-to-end publish, Native AOT worker & installer build script
│   ├── fetch-prereqs.ps1             # Downloads & verifies official Microsoft x64 runtime installers
│   └── assets/                       # Installer wizard bitmaps
├── src/
│   ├── WinPdf.Core/                  # PDFium interop, annotations, OCR, export/import & policies
│   ├── WinPdf.App/                   # Native WinUI 3 + Win2D desktop UI & workspace views
│   ├── WinPdf.Worker/                # Native AOT isolated PDF rendering & search worker
│   ├── WinPdf.JobWorker/             # Isolated Office export, compression & OCR worker
│   └── WinPdf.ShellExt/              # Optional COM File Explorer PDF thumbnail provider
└── tests/
    └── WinPdf.Tests/                 # xUnit tests (core engine, protection, rotation, touch, workers)
```

---

## Troubleshooting

<details>
<summary><strong>File Explorer isn't showing PDF thumbnails after installation</strong></summary>

1. Open **Settings → System integration** in WinPDF and confirm **File Explorer PDF thumbnails** is toggled **On**.
2. In Windows File Explorer, verify **View → Options → View → Always show icons, never thumbnails** is unchecked.
3. Restart Windows Explorer (or sign out and back in) to refresh the Windows thumbnail cache.
</details>

<details>
<summary><strong>Installing on an offline / air-gapped Windows PC</strong></summary>

Download **`WinPdf-Setup-Offline-*-x64.exe`** from [**GitHub Releases**](https://github.com/Cedrickylo/winPDF/releases/latest). It already bundles Microsoft's `.NET 11 Desktop Runtime (x64)` and `Windows App Runtime 2.x (x64)` installers inside a single executable and installs any missing runtime silently with no internet access required. *(Alternatively, if using the standard installer, you can place those two Microsoft x64 redistributables in a `prereqs\` folder right next to `WinPdf-Setup-*-x64.exe`.)*
</details>

<details>
<summary><strong>How does WinPDF keep RAM usage low with many tabs open?</strong></summary>

Open **Settings → Performance & efficiency** to configure **Efficiency Mode (EcoQoS)**, **Sleep inactive PDF tabs** (defaults to 60 seconds), and the **Memory pressure threshold** (defaults to 512 MB). Sleeping tabs release page bitmaps and file handles automatically and wake seamlessly when selected.
</details>

---

## Contributing & Community

Contributions, bug reports, and feature suggestions are welcome! Please see:
- [Contributing Guide](CONTRIBUTING.md)
- [Code of Conduct](CODE_OF_CONDUCT.md)
- [Security Policy](SECURITY.md)
- [Changelog](CHANGELOG.md)

## Open-Source Libraries & Credits

WinPDF is built on top of outstanding open-source projects:
- [PDFium (`bblanchon.PDFium.Win32`)](https://github.com/bblanchon/pdfium-binaries)
- [PDFsharp](https://github.com/empira/PDFsharp)
- [PdfPig (`UglyToad.PdfPig`)](https://github.com/UglyToad/PdfPig)
- [Open XML SDK (`DocumentFormat.OpenXml`)](https://github.com/dotnet/Open-XML-SDK)
- [Windows App SDK & WinUI 3](https://github.com/microsoft/WindowsAppSDK)
- [Win2D (`Microsoft.Graphics.Win2D`)](https://github.com/microsoft/Win2D)
- [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet)
- [Inno Setup](https://jrsoftware.org/isinfo.php)

## License

Licensed under the [MIT License](LICENSE).
