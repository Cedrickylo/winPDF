# Contributing to WinPDF

Thank you for your interest in contributing to **WinPDF**!

## Development Setup

1. Install **Windows 10 (build 19041+)** or **Windows 11 (x64)**.
2. Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) and the **Windows App SDK 2.x** runtime / Windows 10/11 SDK build tools.
3. *(Optional, for Native AOT worker publishing)* Install the **Desktop development with C++** workload in Visual Studio Build Tools.
4. *(Optional, for building the installer)* Install [Inno Setup 6.6+](https://jrsoftware.org/isinfo.php).
5. Clone the repository:
   ```powershell
   git clone https://github.com/Cedrickylo/winPDF.git
   cd winPDF
   ```
6. Build and run the test suite:
   ```powershell
   dotnet build WinPdf.slnx -c Release -p:Platform=x64
   dotnet test WinPdf.slnx -c Release -p:Platform=x64
   ```

## Repository Architecture

| Project | Responsibility |
| :--- | :--- |
| `src/WinPdf.Core` | Shared PDF engine abstractions, PDFium interop, annotation models/persistence, conversion, OCR, protection, and power/memory policies |
| `src/WinPdf.App` | Native WinUI 3 + Win2D desktop UI, multi-tab shell, tiled viewport, Organize Pages grid, Batch Tools, and Settings |
| `src/WinPdf.Worker` | Native AOT out-of-process PDFium rendering & text-extraction worker |
| `src/WinPdf.JobWorker` | Isolated worker process for Office conversions, compression, and offline Windows OCR |
| `src/WinPdf.ShellExt` | Optional COM Shell Extension providing PDF page-1 thumbnails in File Explorer |
| `tests/WinPdf.Tests` | xUnit automated test suite covering rendering math, rotation/edits, protection, power budgets, touch/scrollbar behavior, and worker isolation |

## Pull Request Guidelines

- Keep `dotnet build WinPdf.slnx -c Release -p:Platform=x64` clean and ensure `dotnet test WinPdf.slnx -c Release -p:Platform=x64` passes completely.
- Add or update unit tests in `tests/WinPdf.Tests` for any core engine, annotation, rotation, security, or worker changes.
- Preserve WinPDF's **100% offline, zero-telemetry** design—do not introduce cloud dependencies or outbound analytics.
- Verify UI changes in both **Light** and **Dark** themes, across **Mica / Solid** backdrops, and at narrow/wide window sizes and high-DPI scaling.
- Never commit personal documents, screenshots containing personal usernames/paths, or build outputs (`bin/`, `obj/`, `publish/`, `installer/output/`).
- Focus each PR on one well-scoped feature or bug fix.
