# Ghostscript 10.08.0 (Local Dependency — Not Committed)

This folder holds the **Ghostscript 10.08.0** (and optional **GhostXPS 10.08.0**) binaries used at runtime as separate processes (`bin\gswin64c.exe` and `bin\gxpswin64.exe`) to convert PostScript/XPS/PDF documents and generate **PDF/A-2b** and **PDF/A-3b** files.

The binaries are **not included in Git** due to size and licensing (**AGPL-3.0**, see `doc\COPYING` after extraction). Follow the steps below to download, verify, and place them here before building for **x64**.

---

## 1. Download & SHA-256 Checksums

Download version **10.08.0** from the official Artifex release page:
- Release page: https://github.com/ArtifexSoftware/ghostpdl-downloads/releases/tag/gs10080

| File | Purpose | Expected SHA-256 |
| --- | --- | --- |
| `gs10080w64.exe` | Windows x64 installer (binaries) | `52a91b8bf09298788d7a57b9206127026c23eacd75405f0a131e26dc381dce50` |
| `ghostscript-10.08.0.tar.gz` | Source archive for this exact release | `caf199e3f233f1290b27d0972d636f66c303355f2353309b7bfddf1edda06b3d` |

---

## 2. Verify the SHA-256 Hash

Before extracting, confirm in PowerShell that the downloaded installer matches Artifex's SHA-256 hash:

```powershell
(Get-FileHash .\gs10080w64.exe -Algorithm SHA256).Hash -eq "52A91B8BF09298788D7A57B9206127026C23EACD75405F0A131E26DC381DCE50"
```

The command must return `True`.

---

## 3. Extract into This Folder

1. Open `gs10080w64.exe` with **7-Zip** (7-Zip can extract the NSIS installer directly without running it).
2. Extract the contents into `third_party\ghostscript\` so the folder layout looks like this:

```text
third_party/ghostscript/
├── bin/
│   ├── gswin64c.exe
│   ├── gsdll64.dll
│   ├── gxpswin64.exe      (optional, for GhostXPS fallback)
│   └── gxpsdll64.dll      (optional, for GhostXPS fallback)
├── doc/
│   └── COPYING            (AGPL-3.0 license)
├── iccprofiles/
├── lib/
├── Resource/
└── README.md
```

3. Build the solution for **x64** — MSBuild automatically packages these files into the `gs\` folder of the application output.
