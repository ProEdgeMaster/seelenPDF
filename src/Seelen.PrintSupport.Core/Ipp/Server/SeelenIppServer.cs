using System.Collections.Concurrent;
using System.Net;
using Seelen.PrintSupport.Core.Contracts;
using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Settings;
using Seelen.PrintSupport.Core.Workflow;

namespace Seelen.PrintSupport.Core.Ipp.Server;

/// <summary>
/// Minimal IPP/2.0 printer bound to loopback. Windows adds it with the inbox Microsoft IPP Class Driver;
/// every Print-Job body is staged to disk, verified as PDF and handed to the Seelen dispatcher.
/// </summary>
public sealed class SeelenIppServer(
    IppPrinterOptions options,
    ISettingsStore settings,
    ISeelenWorkflowDispatcher dispatcher,
    string stagingDir) : IAsyncDisposable
{
    private const string Op = nameof(SeelenIppServer);

    // IPP status codes (RFC 8011 section 5.2.2).
    private const ushort Ok = 0x0000;
    private const ushort ErrDocumentFormat = 0x040A;
    private const ushort ErrOperationNotSupported = 0x0501;
    private const ushort ErrInternal = 0x0500;

    private const int MaxConcurrentRequests = 16;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(2);

    private readonly HttpListener _listener = new();
    private readonly SemaphoreSlim _concurrency = new(MaxConcurrentRequests, MaxConcurrentRequests);
    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private int _jobCounter;

    /// <summary>Optional trace sink (operation, format, status), used for field diagnostics.</summary>
    public Action<string>? Trace { get; init; }

    public Uri PrinterUri { get; } = new($"ipp://localhost:{options.Port}{options.Path}");

    public void Start()
    {
        if (_loop is not null) return;
        // Both loopback host names; no URL ACL (and so no elevation) is needed for these prefixes.
        _listener.Prefixes.Add($"http://localhost:{options.Port}/");
        _listener.Prefixes.Add($"http://127.0.0.1:{options.Port}/");
        _listener.Start();
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        SeelenPsaEventSource.Log.TaskStarted(Op);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().WaitAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpListenerException or ObjectDisposedException)
            {
                break;
            }
            try
            {
                await _concurrency.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { ctx.Response.Abort(); } catch (Exception) { }
                break;
            }
            var task = HandleWithConcurrencyReleaseAsync(ctx, ct);
            _inFlight[task] = 0;
            _ = task.ContinueWith(
                static (completed, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(completed, out _),
                _inFlight,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task HandleWithConcurrencyReleaseAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            await HandleAsync(ctx, ct).ConfigureAwait(false);
        }
        finally
        {
            try { _concurrency.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(RequestTimeout);
        var reqCt = reqCts.Token;
        try
        {
            if (!IsLoopbackHost(ctx.Request.UserHostName))
            {
                ctx.Response.StatusCode = 403;
                return;
            }

            if (ctx.Request.HttpMethod != "POST" || ctx.Request.ContentType?.StartsWith("application/ipp", StringComparison.OrdinalIgnoreCase) != true)
            {
                // Browsers and probes: a short status page instead of an error.
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/plain; charset=utf-8";
                await using var w = new StreamWriter(ctx.Response.OutputStream);
                await w.WriteAsync($"{options.PrinterName}: IPP printer ready at {PrinterUri}").ConfigureAwait(false);
                return;
            }

            var request = await IppWire.ReadAsync(ctx.Request.InputStream, reqCt).ConfigureAwait(false);
            var response = await DispatchAsync(request, ctx.Request.InputStream, reqCt).ConfigureAwait(false);
            Trace?.Invoke($"op=0x{request.Code:X4} ipp={request.Major}.{request.Minor} format={request.GetString(IppTag.OperationAttributes, "document-format")} -> status=0x{response.Code:X4}");

            var bytes = IppWire.Write(response);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/ipp";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes, reqCt).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SeelenPsaEventSource.Log.Error(Op, "Request failed: " + ex.GetType().Name);
            Trace?.Invoke("request failed: " + ex.GetType().Name + " " + ex.Message);
            try { ctx.Response.StatusCode = 400; } catch (Exception) { /* connection already gone */ }
        }
        finally
        {
            try { ctx.Response.Close(); } catch (Exception) { /* connection already gone */ }
        }
    }

    private async Task<IppMessage> DispatchAsync(IppMessage req, Stream body, CancellationToken ct)
    {
        switch (req.Code)
        {
            case IppPrinterDescription.OpGetPrinterAttributes:
                {
                    var r = NewResponse(req, Ok);
                    var g = r.AddGroup(IppTag.PrinterAttributes);
                    g.Attributes.AddRange(IppPrinterDescription.Build(PrinterUri, options, 0, DateTimeOffset.UtcNow - _started));
                    return r;
                }
            case IppPrinterDescription.OpValidateJob:
                return NewResponse(req, Ok);

            case IppPrinterDescription.OpPrintJob:
                return await PrintJobAsync(req, body, ct).ConfigureAwait(false);

            case IppPrinterDescription.OpGetJobs:
                {
                    var r = NewResponse(req, Ok);
                    return r;
                }
            case IppPrinterDescription.OpGetJobAttributes:
            case IppPrinterDescription.OpCancelJob:
                {
                    // Jobs complete synchronously, so there is never anything left to cancel or poll.
                    var r = NewResponse(req, Ok);
                    var g = r.AddGroup(IppTag.JobAttributes);
                    g.Attributes.Add(new IppAttribute("job-state", IppValues.Enum(9)));
                    g.Attributes.Add(new IppAttribute("job-state-reasons", IppValues.Keyword("job-completed-successfully")));
                    return r;
                }
            default:
                return NewResponse(req, ErrOperationNotSupported);
        }
    }

    private async Task<IppMessage> PrintJobAsync(IppMessage req, Stream body, CancellationToken ct)
    {
        string? title = req.GetString(IppTag.OperationAttributes, "job-name");
        string? user = req.GetString(IppTag.OperationAttributes, "requesting-user-name");
        string? declared = req.GetString(IppTag.OperationAttributes, "document-format");
        int jobId = Interlocked.Increment(ref _jobCounter);

        StagedInput raw;
        try
        {
            var s = settings.Load();
            raw = await PdfStager.StageAsync(body, stagingDir, s.MaxPayloadBytes, ct).ConfigureAwait(false);
        }
        catch (UnsupportedPayloadException ex)
        {
            SeelenPsaEventSource.Log.Error(Op, "Rejected payload: " + ex.Detected + " (declared " + declared + ")");
            return NewResponse(req, ErrDocumentFormat);
        }

        StagedPayload? staged = null;
        try
        {
            if (!raw.IsPdf)
            {
                SeelenPsaEventSource.Log.Error(Op, "Rejected non-PDF payload: " + raw.ContentType);
                return NewResponse(req, ErrDocumentFormat);
            }

            staged = await PdfStager.SealPdfAsync(raw.Path, ct).ConfigureAwait(false);
            var s = settings.Load();
            var routing = new SeelenRouting(s.AutoRoute, s.PdfA, s.SilentExport, s.Watermark, s.Watermark ? s.WatermarkText : null);
            var envelope = new SeelenJobEnvelope(
                SeelenJobEnvelope.CurrentProtocolVersion,
                Guid.NewGuid().ToString("N"),
                Clean(title, 256),
                Clean(user, 128),
                options.PrinterName,
                PdfStager.Pdf,
                staged.Length,
                staged.Sha256Hex,
                DateTimeOffset.UtcNow,
                routing);

            var result = await dispatcher.DispatchAsync(envelope, staged, ct).ConfigureAwait(false);
            SeelenPsaEventSource.Log.IpcHandoff(envelope.JobId, result.Transport.ToString(), staged.Length);

            var r = NewResponse(req, Ok);
            var g = r.AddGroup(IppTag.JobAttributes);
            g.Attributes.Add(new IppAttribute("job-id", IppValues.Integer(jobId)));
            g.Attributes.Add(new IppAttribute("job-uri", IppValues.Uri($"{PrinterUri}/{jobId}")));
            g.Attributes.Add(new IppAttribute("job-state", IppValues.Enum(9)));
            g.Attributes.Add(new IppAttribute("job-state-reasons", IppValues.Keyword("job-completed-successfully")));
            return r;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SeelenPsaEventSource.Log.Error(Op, "Job failed: " + ex.GetType().Name);
            return NewResponse(req, ErrInternal);
        }
        finally
        {
            PdfStager.TryDelete(raw.Path);
            if (staged is not null) PdfStager.TryDelete(staged.Path);
        }
    }

    private static IppMessage NewResponse(IppMessage req, ushort status)
    {
        var r = new IppMessage { Major = req.Major == 0 ? (byte)2 : req.Major, Minor = req.Minor, Code = status, RequestId = req.RequestId };
        var g = r.AddGroup(IppTag.OperationAttributes);
        g.Attributes.Add(new IppAttribute("attributes-charset", IppValues.Charset("utf-8")));
        g.Attributes.Add(new IppAttribute("attributes-natural-language", IppValues.NaturalLanguage("en")));
        return r;
    }

    private static string? Clean(string? v, int max)
    {
        if (string.IsNullOrEmpty(v)) return null;
        var t = v.Length > max ? v[..max] : v;
        return string.Create(t.Length, t, static (span, src) =>
        {
            for (int i = 0; i < span.Length; i++) span[i] = char.IsControl(src[i]) ? ' ' : src[i];
        });
    }

    private static bool IsLoopbackHost(string? userHostName)
    {
        if (string.IsNullOrWhiteSpace(userHostName)) return false;
        if (!Uri.TryCreate("http://" + userHostName, UriKind.Absolute, out var uri)) return false;
        if (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip);
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null) await _cts.CancelAsync().ConfigureAwait(false);
        if (_listener.IsListening) _listener.Stop();
        _listener.Close();
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        var active = _inFlight.Keys.ToArray();
        if (active.Length > 0)
        {
            try { await Task.WhenAll(active).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch (Exception) { }
        }
        _concurrency.Dispose();
        _cts?.Dispose();
    }
}
