using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using Seelen.PrintSupport.Core.Contracts;

namespace Seelen.PrintSupport.Core.Diagnostics;

/// <summary>
/// Open-protocol Syslog RFC 5424 formatter and fail-open TCP/TLS (RFC 5425 / RFC 6587) emitter
/// compatible with ManageEngine Log360 and standard enterprise SIEM collectors.
/// </summary>
public static class SyslogClient
{
    private const int FacilityLocal0 = 16; // RFC 5424 local0
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromMilliseconds(2000);

    public static int SeverityFor(LogLevel level) => level switch
    {
        LogLevel.Error => 3, // Error
        LogLevel.Warn => 4,  // Warning
        LogLevel.Audit => 5, // Notice (audit)
        LogLevel.Info => 6,  // Informational
        _ => 7,              // Debug
    };

    public static string FormatRfc5424(
        LogLevel level,
        string msgId,
        string jsonPayload,
        DateTimeOffset? utcNow = null,
        string? hostName = null)
    {
        int pri = FacilityLocal0 * 8 + SeverityFor(level);
        var ts = (utcNow ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var host = SanitizeHeaderToken(string.IsNullOrWhiteSpace(hostName) ? Environment.MachineName : hostName, "-");
        var proc = Environment.ProcessId;
        var id = SanitizeHeaderToken(msgId, "-");
        return $"<{pri}>1 {ts} {host} Seelen.PrintSupport {proc} {id} - {jsonPayload}";
    }

    private static string SanitizeHeaderToken(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        Span<char> buf = stackalloc char[Math.Min(raw.Length, 255)];
        int len = 0;
        foreach (var ch in raw.Trim())
        {
            if (len >= buf.Length) break;
            // RFC 5424 NILVALUE/PRINTUSASCII without SP (33..126)
            buf[len++] = ch is >= '!' and <= '~' ? ch : '_';
        }
        return len == 0 ? fallback : new string(buf[..len]);
    }

    public static async Task EmitAuditAsync(
        AuditEvent evt,
        bool syslogEnabled,
        string? host,
        int port,
        bool useTls,
        CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(evt, SeelenJson.Default.AuditEvent);
        FileLog.Audit($"{evt.EventId} job={evt.JobId} profile={evt.ProfileId} outcome={evt.Outcome} pdfa={evt.PdfA} ocr={evt.OcrApplied} enc={evt.Encryption} sha256={evt.OutputSha256 ?? "-"} ms={evt.DurationMs}");

        if (!syslogEnabled || string.IsNullOrWhiteSpace(host) || port is <= 0 or > 65535)
            return;

        var message = FormatRfc5424(LogLevel.Audit, evt.EventId, json);
        await SendAsync(host.Trim(), port, useTls, message, ct).ConfigureAwait(false);
    }

    public static async Task<bool> SendAsync(string host, int port, bool useTls, string rfc5424Message, CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(NetworkTimeout);
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);

            Stream stream = tcp.GetStream();
            SslStream? ssl = null;
            if (useTls)
            {
                ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                }, cts.Token).ConfigureAwait(false);
                stream = ssl;
            }

            try
            {
                // RFC 6587 / RFC 5425 octet-counting framing: "<byte-count> <message>"
                var payloadBytes = Encoding.UTF8.GetBytes(rfc5424Message);
                var prefixBytes = Encoding.ASCII.GetBytes(payloadBytes.Length + " ");
                await stream.WriteAsync(prefixBytes, cts.Token).ConfigureAwait(false);
                await stream.WriteAsync(payloadBytes, cts.Token).ConfigureAwait(false);
                await stream.FlushAsync(cts.Token).ConfigureAwait(false);
                return true;
            }
            finally
            {
                if (ssl is not null) await ssl.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            FileLog.Warn($"syslog: delivery failed ({ex.GetType().Name})");
            return false;
        }
        catch (OperationCanceledException)
        {
            FileLog.Warn("syslog: delivery timed out");
            return false;
        }
    }
}
