# Privacy Policy — Seelen Print Support

**Last updated:** 2026-12-07

## In Short

- **Your documents never leave your computer.** Everything—printing, PDF/A conversion, text recognition (OCR), watermarks, and security—runs locally on your Windows device.
- **No tracking or ads.** Seelen Print Support has no analytics, no advertising, and no telemetry.
- **You stay in control.** Settings and temporary files stay on your device, and nothing is sent over the network unless an administrator explicitly turns on enterprise audit logging.

---

## 1. What Happens to Your Documents

When you print to **Seelen Print**:
1. Windows passes the print job locally to Seelen Print Support on your own computer.
2. Any conversion (PDF, PDF/A, color profile, OCR, watermark, or password/permissions) is performed offline on your device.
3. Temporary working files are automatically deleted as soon as your PDF is saved (and stale temporary files are cleaned up automatically).

We do not have access to your documents, their titles, or their contents.

---

## 2. Information Stored on Your Device

To remember your preferences, the application stores only what you configure locally in your Windows user profile:
- **Your settings and profiles** (such as language, theme, default save behavior, and output profiles).
- **Diagnostic logs** (technical error/status logs saved locally in your app data folder to help troubleshoot issues, with automatic size rotation).

If your computer is managed by an organization (such as a company or school), your IT administrator may apply standard Windows Group Policy settings for the app.

---

## 3. Network Access

By default, Seelen Print Support **does not send any data to the internet or external servers**:
- **Local printing:** The app only listens on your own computer's private loopback address so Windows can deliver local print jobs to it. It does not accept connections from other computers.
- **Optional enterprise audit logging (off by default):** If you or your IT administrator explicitly enable Syslog audit forwarding in Application Options (or via Group Policy), job audit records are sent **only** to the audit server address configured by your organization.

---

## 4. Third-Party Tools

Seelen Print Support uses **Ghostscript / GhostXPS** (open-source, AGPL-3.0) locally on your device to convert documents. It runs offline and does not collect or transmit data.

---

## 5. Questions or Concerns

If you have any questions about this Privacy Policy or how your data is handled, please open an issue on GitHub:
- https://github.com/ProEdgeMaster/SeelenPDF/issues
