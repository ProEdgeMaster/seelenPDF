using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using Seelen.PrintSupport.Core.Contracts;

namespace Seelen.PrintSupport.Core.Workflow;

/// <summary>
/// Protocol SPB1: "SPB1" | int32 LE header length | int64 LE payload length | JSON header | payload | server ACK (0x06).
/// </summary>
public sealed class NamedPipeSeelenDispatcher(
    string pipeName = "SeelenPrintBridge",
    TimeSpan? connectTimeout = null,
    TimeSpan? ackTimeout = null) : ISeelenWorkflowDispatcher
{
    private const int MaxHeaderBytes = 64 * 1024;
    private const byte Ack = 0x06;
    private readonly TimeSpan _connect = connectTimeout ?? TimeSpan.FromSeconds(2);
    private readonly TimeSpan _ack = ackTimeout ?? TimeSpan.FromSeconds(30);

    public async ValueTask<DispatchResult> DispatchAsync(SeelenJobEnvelope envelope, StagedPayload payload, CancellationToken ct)
    {
        // CurrentUserOnly: the server must run as the same user, so another account cannot impersonate Seelen.
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);

        await pipe.ConnectAsync((int)_connect.TotalMilliseconds, ct).ConfigureAwait(false);

        var header = JsonSerializer.SerializeToUtf8Bytes(envelope, SeelenJson.Default.SeelenJobEnvelope);
        if (header.Length > MaxHeaderBytes) throw new InvalidOperationException("Envelope header too large.");

        var prefix = new byte[16];
        "SPB1"u8.CopyTo(prefix);
        BinaryPrimitives.WriteInt32LittleEndian(prefix.AsSpan(4), header.Length);
        BinaryPrimitives.WriteInt64LittleEndian(prefix.AsSpan(8), payload.Length);

        await pipe.WriteAsync(prefix, ct).ConfigureAwait(false);
        await pipe.WriteAsync(header, ct).ConfigureAwait(false);
        await using (var file = payload.OpenRead())
            await file.CopyToAsync(pipe, 64 * 1024, ct).ConfigureAwait(false);
        await pipe.FlushAsync(ct).ConfigureAwait(false);

        using var ackCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ackCts.CancelAfter(_ack);
        var ack = new byte[1];
        int read;
        try
        {
            read = await pipe.ReadAsync(ack, ackCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Seelen did not acknowledge the payload in time.");
        }
        if (read != 1 || ack[0] != Ack) throw new IOException("Seelen rejected the payload.");

        return new DispatchResult(DispatchTransport.NamedPipe, @"\\.\pipe\" + pipeName);
    }
}
