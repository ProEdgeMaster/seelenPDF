using System.Globalization;
using Seelen.PrintSupport.Core.Diagnostics;
using Windows.Devices.Printers;

namespace Seelen.PrintSupport.App;

public sealed record InstallOutcome(bool Success, string Message);

/// <summary>
/// Installs the "Seelen Print" virtual printer for the current user via VirtualPrinterManager.
/// The manifest alone does not create the queue on current Windows builds.
/// </summary>
public static class VirtualPrinterInstaller
{
    public const string PrinterName = "Seelen Print";
    private const string EntryPoint = "Seelen.PrintSupport.BackgroundTasks.PrintSupportWorkflowTask";

    /// <summary>Appends a line to LocalState\diagnostics.log (using rolling FileLog).</summary>
    public static void Diag(string message) => FileLog.Info(message);

    public static IReadOnlyList<string> ListInstalledPrinters()
    {
        try
        {
            return VirtualPrinterManager.FindAllVirtualPrinters()
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            return [];
        }
    }

    private const string ProvisionedKey = "seelen.printerProvisioned";

    /// <summary>
    /// True once the queue has existed (or been installed) for this user. After that it is never recreated
    /// automatically, so a printer the user removed on purpose stays removed until they press Install.
    /// </summary>
    public static bool IsProvisioned
    {
        get => Windows.Storage.ApplicationData.Current.LocalSettings.Values[ProvisionedKey] is true;
        set => Windows.Storage.ApplicationData.Current.LocalSettings.Values[ProvisionedKey] = value;
    }

    public static bool IsInstalled()
    {
        try
        {
            return VirtualPrinterManager.FindAllVirtualPrinters()
                .Any(n => n.Contains(PrinterName, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            return false;
        }
    }

    // Diagnostic matrix: tries PostScript first (fast vector spooling like ButeoPDF), falling back to OpenXps.
    private sealed record Variant(string Name, VirtualPrinterPreferredInputFormat Format, bool Uri, string PdcPath, string? Extension, bool Formats);

    private static readonly Variant[] Variants =
    [
        new("ps-default",  VirtualPrinterPreferredInputFormat.PostScript, true, @"Config\SeelenPdc.xml", null,  true),
        new("ps-no-fmt",   VirtualPrinterPreferredInputFormat.PostScript, true, @"Config\SeelenPdc.xml", null,  false),
        new("default",     VirtualPrinterPreferredInputFormat.OpenXps,    true, @"Config\SeelenPdc.xml", null,  true),
        new("file-output", VirtualPrinterPreferredInputFormat.OpenXps,    true, @"Config\SeelenPdc.xml", "pdf", true),
        new("no-formats",  VirtualPrinterPreferredInputFormat.OpenXps,    true, @"Config\SeelenPdc.xml", null,  false),
    ];

    private static VirtualPrinterInstallationParameters Build(Variant v, string printerName)
    {
        var uri = string.Equals(printerName, PrinterName, StringComparison.OrdinalIgnoreCase)
            ? new Uri("seelen-psa:print")
            : new Uri("seelen-psa:print/" + Uri.EscapeDataString(printerName));
        var p = new VirtualPrinterInstallationParameters
        {
            PrinterName = printerName,
            EntryPoint = EntryPoint,
            PreferredInputFormat = v.Format,
            PrintDeviceCapabilitiesPackageRelativeFilePath = v.PdcPath,
        };
        if (v.Uri) p.PrinterUri = uri;
        if (v.Extension is not null) p.OutputFileExtensions.Add(v.Extension);
        if (v.Formats) p.SupportedInputFormats.Add(new VirtualPrinterSupportedFormat("application/pdf", "1.7"));
        return p;
    }

    private static readonly SemaphoreSlim InstallGate = new(1, 1);

    /// <summary>True only for the default "Seelen Print" queue or Windows "(copy n)" / "(cópia n)" leftovers — never custom named printers.</summary>
    public static bool IsStaleDefaultQueueName(string name)
    {
        var trimmed = (name ?? "").Trim();
        return string.Equals(trimmed, PrinterName, StringComparison.OrdinalIgnoreCase)
               || trimmed.StartsWith(PrinterName + " (copy", StringComparison.OrdinalIgnoreCase)
               || trimmed.StartsWith(PrinterName + " (cópia", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Removes every queue called "Seelen Print" (including "(copy n)" leftovers from older package versions).</summary>
    private static async Task RemoveStaleAsync(CancellationToken ct)
    {
        IReadOnlyList<string> names;
        try { names = VirtualPrinterManager.FindAllVirtualPrinters().ToList(); }
        catch (Exception ex) { Diag("FindAllVirtualPrinters failed: " + ex.Message); return; }
        Diag("Existing virtual printers: " + string.Join(" | ", names));
        foreach (var n in names.Where(IsStaleDefaultQueueName))
        {
            try { Diag($"Removing '{n}': {await VirtualPrinterManager.RemoveVirtualPrinterAsync(n).AsTask(ct)}"); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Diag($"Remove '{n}' threw {ex.Message}"); }
        }
    }

    private const string FormatKey = "seelen.printerFormat";
    private const string DesiredFormatToken = "PostScript-v3";

    public static async Task EnsurePostScriptUpgradedAsync(CancellationToken ct)
    {
        try
        {
            var values = Windows.Storage.ApplicationData.Current.LocalSettings.Values;
            if (Equals(values[FormatKey], DesiredFormatToken)) return;
            if (IsInstalled())
            {
                var r = await InstallAsync(ct);
                if (r.Success) values[FormatKey] = DesiredFormatToken;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Diag("EnsurePostScriptUpgradedAsync failed: " + ex.Message);
        }
    }

    public static Task<InstallOutcome> InstallAsync(CancellationToken ct)
        => InstallNamedAsync(PrinterName, removeStale: true, ct);

    public static Task<InstallOutcome> InstallNamedAsync(string printerName, CancellationToken ct)
        => InstallNamedAsync(printerName, removeStale: false, ct);

    private static async Task<InstallOutcome> InstallNamedAsync(string printerName, bool removeStale, CancellationToken ct)
    {
        var cleanName = (printerName ?? "").Trim();
        if (cleanName.Length == 0) return new InstallOutcome(false, "Printer name is required.");

        await InstallGate.WaitAsync(ct);
        try
        {
            // A queue installed by another package version is not recognised as "already installed",
            // so a plain install would add "Seelen Print (copy n)" each time.
            if (removeStale) await RemoveStaleAsync(ct);
            VirtualPrinterInstallationResult? result = null;
            foreach (var variant in Variants)
            {
                result = await VirtualPrinterManager.InstallVirtualPrinterAsync(Build(variant, cleanName)).AsTask(ct);
                Diag($"Variant '{variant.Name}' ({cleanName}): {result.Status}; extendedError=0x{(result.ExtendedError?.HResult ?? 0).ToString("X8", CultureInfo.InvariantCulture)}");
                if (result.Status is VirtualPrinterInstallationStatus.InstallationSucceeded
                                  or VirtualPrinterInstallationStatus.PrinterAlreadyInstalled) break;
            }
            if (result is null) throw new InvalidOperationException("No installation variant was attempted.");
            var outcome = result.Status switch
            {
                VirtualPrinterInstallationStatus.InstallationSucceeded => new InstallOutcome(true, $"Virtual printer '{cleanName}' installed."),
                VirtualPrinterInstallationStatus.PrinterAlreadyInstalled => new InstallOutcome(true, $"Virtual printer '{cleanName}' already installed."),
                VirtualPrinterInstallationStatus.PrinterInstallationAccessDenied => new InstallOutcome(false, "Windows denied the installation (access denied)."),
                _ => new InstallOutcome(false, "Installation failed" +
                        (result.ExtendedError is { } e ? $" (0x{e.HResult.ToString("X8", CultureInfo.InvariantCulture)})." : ".")),
            };
            SeelenPsaEventSource.Log.Error("VirtualPrinterInstall", result.Status + ": " + outcome.Message);
            if (outcome.Success) IsProvisioned = true;
            Diag($"Install result: {result.Status}; extendedError=0x{(result.ExtendedError?.HResult ?? 0).ToString("X8", CultureInfo.InvariantCulture)}; {outcome.Message}");
            return outcome;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Diag($"Install threw {ex.GetType().FullName} 0x{ex.HResult.ToString("X8", CultureInfo.InvariantCulture)}: {ex.Message}");
            SeelenPsaEventSource.Log.Error("VirtualPrinterInstall", ex.GetType().Name + " 0x" + ex.HResult.ToString("X8", CultureInfo.InvariantCulture));
            return new InstallOutcome(false, $"Installation threw {ex.GetType().Name} (0x{ex.HResult.ToString("X8", CultureInfo.InvariantCulture)}).");
        }
        finally { InstallGate.Release(); }
    }

    public static Task<InstallOutcome> RemoveAsync(CancellationToken ct)
        => RemoveNamedAsync(PrinterName, ct);

    public static async Task<InstallOutcome> RemoveNamedAsync(string printerName, CancellationToken ct)
    {
        await InstallGate.WaitAsync(ct);
        try
        {
            var ok = await VirtualPrinterManager.RemoveVirtualPrinterAsync(printerName).AsTask(ct);
            return new InstallOutcome(ok, ok ? $"Virtual printer '{printerName}' removed." : "Nothing was removed.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new InstallOutcome(false, $"Removal threw {ex.GetType().Name} (0x{ex.HResult.ToString("X8", CultureInfo.InvariantCulture)}).");
        }
        finally { InstallGate.Release(); }
    }
}
