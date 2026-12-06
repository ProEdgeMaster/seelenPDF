# Enterprise Deployment: Active Directory GPO & App Control for Business

## 1. Active Directory Group Policy (ADMX / ADML)

### Import into PolicyDefinitions
Copy the templates to your Domain Controller Central Store (`\\<domain>\SYSVOL\<domain>\Policies\PolicyDefinitions`) or local `C:\Windows\PolicyDefinitions`:
- `deploy\admx\SeelenPrintSupport.admx` → `PolicyDefinitions\`
- `deploy\admx\en-US\SeelenPrintSupport.adml` → `PolicyDefinitions\en-US\`
- `deploy\admx\pt-PT\SeelenPrintSupport.adml` → `PolicyDefinitions\pt-PT\`

### Precedence Order
1. **Computer Configuration (HKLM):** `HKLM\SOFTWARE\Policies\Seelen\PrintSupport` *(highest)*
2. **User Configuration (HKCU):** `HKCU\SOFTWARE\Policies\Seelen\PrintSupport`
3. **User Preferences:** `ApplicationData.Current.LocalSettings`
4. **Application Defaults**

Policy-enforced settings are automatically locked in the UI (`IsEnabled = false`) and display the **"Some settings are managed by your organization"** banner.

---

## 2. App Control for Business (WDAC)

### Signing All Binaries & Ghostscript
Under **App Control for Business (WDAC)** in Enforced mode, every executable and DLL launched by the app—including `gs\bin\gswin64c.exe` and `gs\bin\gsdll64.dll`—must carry a trusted Authenticode signature.

Use the enterprise packaging script with your organization's Code Signing certificate thumbprint:
```powershell
.\deploy\Sign-EnterprisePackage.ps1 -CertThumbprint "<YOUR_CERT_SHA1>" -TimestampUrl "http://timestamp.digicert.com"
```

### Supplemental Policy Generation & Deployment
1. Generate a signer rule from your signed binaries or update `ID_SIGNER_SEELEN_ENTERPRISE` in `deploy\appcontrol\SeelenPrintSupport-AppControl.xml` using `New-CIPolicyRule` / **App Control Wizard** against your enterprise root/issuing CA TBS hash and Base Policy GUID.
2. Convert to binary and deploy:
   ```powershell
   ConvertFrom-CIPolicy .\deploy\appcontrol\SeelenPrintSupport-AppControl.xml .\SeelenPrintSupport-AppControl.cip
   CiTool --update-policy .\SeelenPrintSupport-AppControl.cip
   ```
3. Verify zero blocks in **Event Viewer** → `Applications and Services Logs\Microsoft\Windows\CodeIntegrity\Operational`.
