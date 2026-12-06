# Ghostscript 10.08.0 (not committed)

Run as a separate process (`bin\gswin64c.exe`) to produce PDF/A-2b and PDF/A-3b. License: **AGPL-3.0** (`doc\COPYING`).
Source for this exact version: https://github.com/ArtifexSoftware/ghostpdl-downloads/releases/tag/gs10080
(`ghostscript-10.08.0.tar.gz`, SHA-256 `caf199e3f233f1290b27d0972d636f66c303355f2353309b7bfddf1edda06b3d`).

## Fetch
Installer: `gs10080w64.exe`, SHA-256 `52a91b8bf09298788d7a57b9206127026c23eacd75405f0a131e26dc381dce50`
(published by Artifex on the release page). Verify the hash, then extract (7-Zip reads the NSIS installer) so that this
folder contains `bin\`, `lib\`, `Resource\`, `iccprofiles\` and `doc\COPYING`. The build packages them as `gs\` for x64 only.
