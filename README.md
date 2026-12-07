# Seelen Print Support

[![Build & Test](https://github.com/ProEdgeMaster/seelenPDF/actions/workflows/build.yml/badge.svg)](https://github.com/ProEdgeMaster/seelenPDF/actions/workflows/build.yml)
[![License: AGPL-3.0](https://img.shields.io/badge/License-AGPL--3.0-blue.svg)](LICENSE)
[![Platform: Windows 11 24H2+](https://img.shields.io/badge/Windows%2011-24H2%2B%20(Build%2026100%2B)-0078D4?logo=windows)](https://learn.microsoft.com/en-us/windows-hardware/drivers/print/)

**Seelen Print Support** is a modern virtual PDF printer and **Print Support App (PSA)** for Windows, built with WinUI 3 (.NET 10) and packaged as MSIX.

It captures print jobs from any Windows application and produces clean, compliant PDF or **PDF/A** documents—with optional OCR, metadata editing, watermarks, security permissions, and enterprise policy enforcement.

---

## Platform & Microsoft Printer Driver Policy

> **Minimum OS Requirement:** **Windows 11 24H2 (Build 26100) or later** (`x64`).

Seelen Print Support is designed from the ground up to comply with **Microsoft's Modern Printer Driver Policy** (the phase-out of legacy third-party v3/v4 kernel-mode printer drivers in favor of **IPP** and **Print Support Apps**):

- **No legacy kernel or third-party printer drivers:** Uses Windows' built-in **Microsoft IPP Class Driver** and the official **Print Support Virtual Printer (`windows.printSupportVirtualPrinterWorkflow`)** APIs introduced in Windows 11 24H2.
- **AppContainer & MSIX isolation:** Background workflow tasks run inside the Windows Print Support sandbox, while the desktop UI handles user interaction, file saving, and post-processing.
- **Clean deployment:** Installs and registers its virtual printer queue directly through the MSIX manifest without custom driver INF hacks or kernel-mode components.

---

## Key Features

### 1. Print Capture & Single-Pass Conversion
- **PostScript & OpenXPS / PDF spooling:** Accepts vector PostScript and OpenXPS/PDF input and converts cleanly via Ghostscript / GhostXPS.
- **Single-pass PostScript → PDF/A:** When OCR or archiving is not required, converts PostScript directly to PDF/A-2b/3b in a single pass.
- **Color profiles:** Supports `RGB`, `CMYK`, and `Grayscale` output, including Print Ticket (`psk:Monochrome`) synchronization with printing preferences.

### 2. Document Details & PDF Post-Processing
- **Pre-conversion details prompt:** Opens the Document Details window immediately so you can set title, author, subject, keywords, and save location without waiting for conversion.
- **PDF/A archival compliance:** Generates **PDF/A-2b** and **PDF/A-3b** (and embeds original source files as attachments when configured).
- **OCR (Optical Character Recognition):** Optional searchable text layer powered by Windows OCR.
- **Watermarks & Security:** Configurable text watermarks, PDF encryption, and permission controls.
- **Profiles & Multi-Printer Mapping:** Save reusable output profiles and map specific virtual printer queues to default profiles.

### 3. Enterprise & Security Ready
- **Active Directory GPO (ADMX/ADML):** Included templates in [`deploy/admx/`](deploy/admx/) enforce computer (`HKLM`) and user (`HKCU`) policies, automatically locking managed options in the UI.
- **App Control for Business (WDAC):** [`deploy/Sign-EnterprisePackage.ps1`](deploy/Sign-EnterprisePackage.ps1) Authenticode-signs all app binaries, Ghostscript/GhostXPS executables, and the MSIX package.
- **SIEM Audit Logging (RFC 5424):** Optional Syslog forwarding alongside local rotating diagnostics logs.
- **Hardened Local IPP Server:** Loopback-only (`localhost` / `127.0.0.1`) IPP/2.0 listener with `Host` validation, request concurrency limits, per-request timeouts, bounded attribute parsing, and SHA-256 payload staging.
- **Accessibility:** Keyboard-navigable Hub and Options windows designed around WCAG 2.2 AA contrast and DPI scaling.

---

## Repository Structure

```text
Seelen.PrintSupport/
├── src/
│   ├── Seelen.PrintSupport.App/              # WinUI 3 tray host, Hub, Preferences, Details & Save UI
│   ├── Seelen.PrintSupport.BackgroundTasks/  # PrintSupportWorkflow & PrintSupportExtension tasks
│   └── Seelen.PrintSupport.Core/             # IPP server, PDF/A, OCR, layout, profiles, GPO & Syslog
├── tests/
│   └── Seelen.PrintSupport.Tests/            # Unit & integration test suite
├── deploy/
│   ├── admx/                                 # Group Policy ADMX & ADML templates (en-US, pt-PT)
│   ├── appcontrol/                           # WDAC / App Control supplemental policy XML
│   ├── Sign-EnterprisePackage.ps1            # Build, Authenticode-sign & pack MSIX
│   ├── Install-AllUsers.ps1                  # Provision MSIX for all users on a machine
│   └── ENTERPRISE_DEPLOYMENT.md              # GPO & WDAC deployment guide
└── third_party/
    └── ghostscript/                          # Local Ghostscript/GhostXPS setup & SHA-256 checksums
```

---

## Building from Source

### Prerequisites
- **Windows 11 24H2 (Build 26100+)**, x64
- **.NET 10 SDK** and **Windows SDK 10.0.26100.0+**
- **Ghostscript 10.08.0** placed in [`third_party/ghostscript/`](third_party/ghostscript/README.md) (see its README for official download links and SHA-256 verification)

### Run Tests
```powershell
dotnet test tests/Seelen.PrintSupport.Tests/Seelen.PrintSupport.Tests.csproj
```

### Build, Sign & Pack MSIX
```powershell
.\deploy\Sign-EnterprisePackage.ps1 -PfxPath ".\your-codesign-cert.pfx" -PfxPassword "<password>"
```
Or using a certificate already installed in your Windows certificate store:
```powershell
.\deploy\Sign-EnterprisePackage.ps1 -CertThumbprint "<SHA1_THUMBPRINT>"
```

---

## Deployment

- **Single user:** Double-click `dist\Seelen.PrintSupport.msix` (the signing certificate's CA must be trusted by Windows).
- **All users on a machine (Administrator):**
  ```powershell
  .\deploy\Install-AllUsers.ps1
  ```
- **Enterprise (GPO & WDAC):** See [`deploy/ENTERPRISE_DEPLOYMENT.md`](deploy/ENTERPRISE_DEPLOYMENT.md).

---

## Third-Party Notice

- **Ghostscript 10.08.0 (AGPL-3.0):** Used as an external process for PostScript/XPS rendering and PDF/A conversion. Binaries are not committed to this repository; follow [`third_party/ghostscript/README.md`](third_party/ghostscript/README.md) to fetch and verify them locally.
- **iText 9 (AGPL-3.0):** Used via NuGet (`itext` and `itext.bouncy-castle-adapter`) for PDF metadata, compression, security/encryption, watermarks, and preflight inspection.

---

## Privacy Policy

See [`PRIVACY.md`](PRIVACY.md) for full details on local-only processing and optional enterprise Syslog configuration.
