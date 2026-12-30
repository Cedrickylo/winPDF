# Security Policy

## Architecture & Privacy Model

**WinPDF** is designed as a **100% offline, local-first** PDF workspace for Windows:
- **Zero Cloud Uploads & Zero Telemetry:** All PDF rendering, editing, OCR, conversion, encryption, and compression happen locally on your device. WinPDF makes no telemetry or analytics requests at runtime. *(During installation, the setup wizard may invoke `winget` only if the shared Microsoft `.NET 11 Desktop Runtime` or `Windows App Runtime 2.x` is not yet installed, or it can install offline redistributables placed in a local `prereqs\` folder.)*
- **Out-of-Process PDF Isolation:** Native PDFium parsing and rendering run in an isolated **Native AOT** worker process (`WinPdf.Worker`), and heavy conversion/OCR jobs run in a separate job worker (`WinPdf.JobWorker`) bound to Win32 Job Objects—preventing malformed PDFs from crashing the main UI process or leaving orphaned child processes.
- **Attachment & Link Safety:** Embedded PDF file attachments are screened against executable/script extensions (`AttachmentSecurityHelper`) before extraction or launch.
- **Standards-Compliant Protection:** Supports PDF 2.0 **AES-256** and PDF 1.6 **AES-128** encryption with separate open and owner/permissions passwords, plus permanent visual redaction.
- **Least-Privilege Installation:** Installs per-user by default without requiring administrator elevation.

## Supported Versions

| Version | Supported |
| :--- | :---: |
| `1.0.x` (.NET 11 / WinUI 3) | Yes |

## Reporting a Vulnerability

If you discover a security vulnerability—such as a parser crash/memory corruption triggered by a crafted PDF, attachment handling bypass, encryption/redaction flaw, or installer privilege issue—please **do not** open a public GitHub issue with exploit details.

Instead, report it privately via GitHub Security Advisories at [Cedrickylo/winPDF/security/advisories](https://github.com/Cedrickylo/winPDF/security/advisories). Please include:
- A clear description of the vulnerability and affected component/version
- Minimal reproduction steps (and a sanitized sample PDF if applicable)
- Any suggested fix or mitigation
