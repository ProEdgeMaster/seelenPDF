# Third-party notices

Seelen Print is licensed under the **GNU Affero General Public License v3.0** (see `LICENSE`).
It includes or runs the following components.

| Component | Version | License | Use | Source |
|---|---|---|---|---|
| iText Core | 9.8.1.1 | AGPL-3.0 | Runs in-process: reads PDFs, adds PDF/A identification and output intent | https://github.com/itext/itext-dotnet |
| Ghostscript | 10.08.0 | AGPL-3.0 | Separate process (`gs\bin\gswin64c.exe`): rewrites PDFs as PDF/A-2b / 3b | https://github.com/ArtifexSoftware/ghostpdl-downloads/releases/tag/gs10080 |
| sRGB ICC profile (`srgb.icc`) | from Ghostscript 10.08.0 | as Ghostscript (see `gs\COPYING`) | PDF/A output intent | same as Ghostscript |
| BouncyCastle (via iText) | transitive | MIT-style | Cryptography used by iText | https://www.bouncycastle.org/ |

Exact corresponding source for the Ghostscript version shipped: `ghostscript-10.08.0.tar.gz`,
SHA-256 `caf199e3f233f1290b27d0972d636f66c303355f2353309b7bfddf1edda06b3d`, from the release page above.

veraPDF 1.30.4 is used only in development to check test output; it is not shipped.

> Maintainers: regenerate this list (including all NuGet transitive licenses) as part of each release.
