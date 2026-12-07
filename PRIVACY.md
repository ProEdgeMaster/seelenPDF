# Privacy Policy — Seelen Print Support

**Last updated:** 2026-12-07

**Seelen Print Support** is designed to process documents locally on your Windows device without collecting or transmitting personal data to third parties.

---

## 1. Data We Do Not Collect
- **No cloud processing:** All print capture, PostScript/XPS conversion, PDF/A generation, OCR (via Windows local OCR APIs), watermarks, and PDF security operations run **100% locally** on your machine.
- **No telemetry or tracking:** The application does not include advertising SDKs, analytics, or usage telemetry.

---

## 2. Data Stored Locally on Your Device
To provide virtual printing and save your preferences, the application stores the following data **only on your device** (inside your Windows user profile / app data folder):
- **Application preferences & output profiles:** Theme, language, save behavior, PDF/A, OCR, and printer-to-profile mappings (`ApplicationData.Current.LocalSettings` / `LocalFolder`).
- **Temporary print spool files:** Created during job processing and automatically deleted once the PDF is saved (with automatic stale-file cleanup).
- **Local diagnostics logs (`diagnostics.log`):** Stored locally in the app's `LocalFolder` with configurable size/rotation limits.

In managed enterprise environments, administrators may also configure settings via Windows Group Policy (`HKLM\SOFTWARE\Policies\Seelen\PrintSupport` or `HKCU\SOFTWARE\Policies\Seelen\PrintSupport`).

---

## 3. Optional Network Features (Disabled by Default)
- **Local IPP Loopback Listener:** The application listens only on `localhost` / `127.0.0.1` to receive local print jobs from Windows. It does not accept external network connections.
- **Optional SIEM Syslog Forwarding (Opt-in):** If you or your organization's administrator explicitly enable Syslog audit logging (RFC 5424) in Application Options or via Group Policy, audit events are sent **only** to the Syslog server address and port configured by you or your organization.

---

## 4. Third-Party Components
- **Ghostscript / GhostXPS (AGPL-3.0):** Executed locally as a separate offline process for document conversion; it makes no network calls.

---

## 5. Contact
If you have questions about this Privacy Policy or how data is handled, please open an issue on the project repository:
- https://github.com/ProEdgeMaster/SeelenPDF/issues
