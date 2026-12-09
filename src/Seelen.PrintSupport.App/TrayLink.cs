using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Seelen.PrintSupport.Core.Workflow;

namespace Seelen.PrintSupport.App;

/// <summary>Outcome of saving one pending PDF.</summary>
public sealed record SaveOutcome(bool Saved, string? Location, string? Error, string? Notice = null);

/// <summary>
/// Hand-off from the short-lived job UI instance to the resident tray instance.
/// Request: two UTF-8 lines (document title, claimed PDF path). Reply: one line, OK:&lt;path&gt;, CANCEL or ERR:&lt;text&gt;.
/// </summary>
internal static class TrayLink
{
    private const string PipePrefix = "Seelen.PrintSupport.Tray";

    internal static string GetCurrentSessionPipeName()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return BuildSessionPipeName(identity.User, Process.GetCurrentProcess().SessionId);
    }

    internal static string BuildSessionPipeName(SecurityIdentifier? userSid, int sessionId)
    {
        var sid = userSid?.Value ?? "unknown";
        return $"{PipePrefix}.{sid}.{sessionId}";
    }

    internal static PipeSecurity CreateSessionPipeSecurity(SecurityIdentifier? userSid)
    {
        var security = new PipeSecurity();
        if (userSid is not null)
            security.AddAccessRule(new PipeAccessRule(userSid, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        return security;
    }

    /// <summary>Asks the tray to save the PDF. Returns null when no tray is listening (caller falls back).</summary>
    public static async Task<SaveOutcome?> TrySaveViaTrayAsync(string title, string claimedPath, CancellationToken ct)
    {
        try
        {
            var pipeName = GetCurrentSessionPipeName();
            await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connect.CancelAfter(TimeSpan.FromMilliseconds(800));
                await client.ConnectAsync(connect.Token).ConfigureAwait(false);
            }
            var enc = new UTF8Encoding(false);
            await using var writer = new StreamWriter(client, enc, 1024, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, enc, false, 1024, leaveOpen: true);
            await writer.WriteLineAsync(Clean(title)).ConfigureAwait(false);
            await writer.WriteLineAsync(claimedPath).ConfigureAwait(false);
            var reply = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            return Parse(reply);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Serves save requests until cancelled. <paramref name="save"/> runs the dialog on the UI thread.</summary>
    public static async Task ServeAsync(Func<string, StagedPayload, Task<SaveOutcome>> save, CancellationToken ct)
    {
        var pendingRoot = Path.GetFullPath(PendingSaveStore.DefaultDir) + Path.DirectorySeparatorChar;
        using var identity = WindowsIdentity.GetCurrent();
        var pipeName = BuildSessionPipeName(identity.User, Process.GetCurrentProcess().SessionId);
        var pipeSecurity = CreateSessionPipeSecurity(identity.User);
        using var concurrency = new SemaphoreSlim(16, 16);
        while (!ct.IsCancellationRequested)
        {
            var server = NamedPipeServerStreamAcl.Create(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                inBufferSize: 0,
                outBufferSize: 0,
                pipeSecurity);
            try
            {
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                await concurrency.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { await server.DisposeAsync(); return; }
            catch (IOException) { await server.DisposeAsync(); continue; }
            _ = HandleWithReleaseAsync(server, pendingRoot, save, concurrency, ct);
        }
    }

    private static async Task HandleWithReleaseAsync(NamedPipeServerStream server, string pendingRoot,
        Func<string, StagedPayload, Task<SaveOutcome>> save, SemaphoreSlim concurrency, CancellationToken ct)
    {
        try { await HandleAsync(server, pendingRoot, save, ct).ConfigureAwait(false); }
        finally { try { concurrency.Release(); } catch (ObjectDisposedException) { } }
    }

    private static async Task HandleAsync(NamedPipeServerStream server, string pendingRoot,
        Func<string, StagedPayload, Task<SaveOutcome>> save, CancellationToken ct)
    {
        await using (server)
        {
            try
            {
                var enc = new UTF8Encoding(false);
                using var reader = new StreamReader(server, enc, false, 1024, leaveOpen: true);
                await using var writer = new StreamWriter(server, enc, 1024, leaveOpen: true) { AutoFlush = true };
                var title = await reader.ReadLineAsync(ct).ConfigureAwait(false) ?? "";
                var path = await reader.ReadLineAsync(ct).ConfigureAwait(false) ?? "";

                // Only files this package parked in its own pending folder may be saved.
                var full = Path.GetFullPath(path);
                if (!full.StartsWith(pendingRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                {
                    await writer.WriteLineAsync("ERR:invalid path").ConfigureAwait(false);
                    return;
                }

                var outcome = await save(title, new StagedPayload(full, new FileInfo(full).Length, "")).ConfigureAwait(false);
                await writer.WriteLineAsync(outcome.Saved ? "OK:" + outcome.Location
                    : outcome.Error is null ? "CANCEL" : "ERR:" + Clean(outcome.Error)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    private static SaveOutcome? Parse(string? reply) => reply switch
    {
        null => null,
        "CANCEL" => new SaveOutcome(false, null, null),
        _ when reply.StartsWith("OK:", StringComparison.Ordinal) => new SaveOutcome(true, reply[3..], null),
        _ when reply.StartsWith("ERR:", StringComparison.Ordinal) => new SaveOutcome(false, null, reply[4..]),
        _ => null,
    };

    private static string Clean(string s) => string.Create(s.Length, s, static (span, src) =>
    {
        for (int i = 0; i < span.Length; i++) span[i] = char.IsControl(src[i]) ? ' ' : src[i];
    });
}
