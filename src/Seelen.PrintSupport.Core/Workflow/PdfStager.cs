using System.Buffers;
using System.IO.Pipelines;
using System.Security.Cryptography;

namespace Seelen.PrintSupport.Core.Workflow;

/// <summary>A fully staged PDF ready for hand-off.</summary>
public sealed record StagedPayload(string Path, long Length, string Sha256Hex)
{
    public FileStream OpenRead() => new(Path, new FileStreamOptions
    {
        Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read,
        Options = FileOptions.Asynchronous | FileOptions.SequentialScan, BufferSize = 0,
    });
}

/// <summary>Raw spooled input (PDF passthrough or OXPS) as received from the platform.</summary>
public sealed record StagedInput(string Path, long Length, string ContentType)
{
    public bool IsPdf => ContentType == PdfStager.Pdf;
}

/// <summary>Thrown when the delivered payload is neither PDF nor OXPS. <see cref="Detected"/> is the sniffed format.</summary>
public sealed class UnsupportedPayloadException(string detected)
    : IOException($"Unsupported payload format '{detected}'; only PDF and OXPS are accepted.")
{
    public string Detected { get; } = detected;
}

public static class PdfStager
{
    public const string Pdf = "application/pdf";
    public const string Oxps = "application/oxps";
    private const int SniffLength = 5;

    /// <summary>Identifies the payload from its first bytes.</summary>
    public static string Sniff(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith("%PDF-"u8)) return Pdf;
        if (head.StartsWith("PK\u0003\u0004"u8)) return Oxps;
        if (head.StartsWith("%!PS"u8)) return "application/postscript";
        if (head.Length > 0 && head[0] == 0x1B) return "application/vnd.hp-pjl";
        return "unknown";
    }

    /// <summary>Streams the input to disk through a PipeReader (no whole-file buffering), sniffing the format.</summary>
    public static Task<StagedInput> StageAsync(Stream input, string stagingDir, long maxBytes, CancellationToken ct)
        => StageAsync(input, stagingDir, maxBytes, progress: null, ct);

    /// <summary>Streams the input to disk through a PipeReader, optionally reporting 0..1 fraction when total length is known.</summary>
    public static async Task<StagedInput> StageAsync(
        Stream input, string stagingDir, long maxBytes, IProgress<double?>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        Directory.CreateDirectory(stagingDir);
        var id = Guid.NewGuid().ToString("N");
        var partPath = Path.Combine(stagingDir, id + ".part");

        long? knownLength = null;
        if (input.CanSeek)
        {
            try { if (input.Length > 0) knownLength = input.Length; }
            catch (NotSupportedException) { }
        }
        progress?.Report(knownLength.HasValue ? 0.0 : null);

        var reader = PipeReader.Create(input, new StreamPipeReaderOptions(bufferSize: 64 * 1024, leaveOpen: true));
        long total = 0;
        double lastReported = -1.0;
        string? contentType = null;
        var head = new byte[SniffLength];
        try
        {
            await using (var file = new FileStream(partPath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan, BufferSize = 0,
            }))
            {
                while (true)
                {
                    var result = await reader.ReadAsync(ct).ConfigureAwait(false);
                    var buffer = result.Buffer;

                    if (contentType is null)
                    {
                        if (buffer.Length < SniffLength && !result.IsCompleted)
                        {
                            reader.AdvanceTo(buffer.Start, buffer.End); // need more bytes, consume none
                            continue;
                        }
                        int n = (int)Math.Min(buffer.Length, SniffLength);
                        buffer.Slice(0, n).CopyTo(head);
                        var sniffed = Sniff(head.AsSpan(0, n));
                        if (sniffed is not (Pdf or Oxps)) throw new UnsupportedPayloadException(n == 0 ? "empty" : sniffed);
                        contentType = sniffed;
                    }

                    foreach (var segment in buffer)
                    {
                        await file.WriteAsync(segment, ct).ConfigureAwait(false);
                        total += segment.Length;
                    }
                    if (total > maxBytes)
                        throw new InvalidDataException($"Payload exceeds the {maxBytes} byte limit.");

                    if (knownLength is > 0 && progress is not null)
                    {
                        var frac = Math.Clamp((double)total / knownLength.Value, 0.0, 1.0);
                        if (frac - lastReported >= 0.01 || (frac >= 1.0 && lastReported < 1.0))
                        {
                            lastReported = frac;
                            progress.Report(frac);
                        }
                    }

                    reader.AdvanceTo(buffer.End);
                    if (result.IsCompleted) break;
                }
                if (contentType is null) throw new UnsupportedPayloadException("empty");
                await file.FlushAsync(ct).ConfigureAwait(false);
                if (knownLength is > 0 && lastReported < 1.0) progress?.Report(1.0);
            }
            var finalPath = Path.Combine(stagingDir, id + (contentType == Pdf ? ".pdf" : ".oxps"));
            File.Move(partPath, finalPath, overwrite: false);
            return new StagedInput(finalPath, total, contentType);
        }
        catch
        {
            TryDelete(partPath);
            throw;
        }
        finally
        {
            await reader.CompleteAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Checks the %PDF- header of a produced file and computes its SHA-256.</summary>
    public static async Task<StagedPayload> SealPdfAsync(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan, BufferSize = 0,
        });
        var head = new byte[SniffLength];
        int read = await fs.ReadAtLeastAsync(head, SniffLength, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        var sniffed = Sniff(head.AsSpan(0, read));
        if (sniffed != Pdf) throw new UnsupportedPayloadException(read == 0 ? "empty" : sniffed);

        fs.Position = 0;
        var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return new StagedPayload(path, fs.Length, Convert.ToHexString(hash));
    }

    public static void PurgeStale(string stagingDir, TimeSpan maxAge)
    {
        try
        {
            if (!Directory.Exists(stagingDir)) return;
            var cutoff = DateTime.UtcNow - maxAge;
            foreach (var f in Directory.EnumerateFiles(stagingDir))
                if (File.GetLastWriteTimeUtc(f) < cutoff) TryDelete(f);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
