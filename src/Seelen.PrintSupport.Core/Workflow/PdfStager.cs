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
        Options = FileOptions.Asynchronous | FileOptions.SequentialScan, BufferSize = 131072,
    });
}

/// <summary>Raw spooled input (PDF passthrough or OXPS) as received from the platform.</summary>
public sealed record StagedInput(string Path, long Length, string ContentType, string? Sha256Hex = null)
{
    public bool IsPdf => ContentType == PdfStager.Pdf;
    public bool IsPostScript => ContentType == PdfStager.PostScript;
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
    public const string PostScript = "application/postscript";
    private const int SniffLength = 5;
    private const int MaxSniffWindow = 512;

    /// <summary>Identifies the payload from its first bytes (including PJL-wrapped or Ctrl-D prefixed PostScript).</summary>
    public static string Sniff(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith("%PDF-"u8)) return Pdf;
        if (head.StartsWith("PK\u0003\u0004"u8)) return Oxps;
        if (head.StartsWith("%!PS"u8) || head.StartsWith("\u0004%!PS"u8)) return PostScript;
        if (head.Length > 0 && head[0] == 0x1B)
        {
            if (head.IndexOf("%!PS"u8) >= 0 || head.IndexOf("LANGUAGE=POSTSCRIPT"u8) >= 0 || head.IndexOf("LANGUAGE = POSTSCRIPT"u8) >= 0)
                return PostScript;
            return "application/vnd.hp-pjl";
        }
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

        var reader = PipeReader.Create(input, new StreamPipeReaderOptions(bufferSize: 131072, leaveOpen: true));
        long total = 0;
        double lastReported = -1.0;
        string? contentType = null;
        var head = new byte[MaxSniffWindow];
        using var incrementalHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            await using (var file = new FileStream(partPath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan, BufferSize = 131072,
            }))
            {
                while (true)
                {
                    var result = await reader.ReadAsync(ct).ConfigureAwait(false);
                    var buffer = result.Buffer;

                    if (contentType is null)
                    {
                        if (buffer.Length < MaxSniffWindow && !result.IsCompleted)
                        {
                            // If already clearly PDF, OXPS, or PostScript without PJL, proceed immediately; otherwise wait up to 512 bytes for PJL->PS.
                            int quickLen = (int)Math.Min(buffer.Length, SniffLength);
                            if (quickLen < SniffLength)
                            {
                                reader.AdvanceTo(buffer.Start, buffer.End);
                                continue;
                            }
                            buffer.Slice(0, quickLen).CopyTo(head);
                            var quick = Sniff(head.AsSpan(0, quickLen));
                            if (quick is not (Pdf or Oxps or PostScript))
                            {
                                reader.AdvanceTo(buffer.Start, buffer.End);
                                continue;
                            }
                        }
                        int n = (int)Math.Min(buffer.Length, MaxSniffWindow);
                        buffer.Slice(0, n).CopyTo(head);
                        var sniffed = Sniff(head.AsSpan(0, n));
                        if (sniffed is not (Pdf or Oxps or PostScript)) throw new UnsupportedPayloadException(n == 0 ? "empty" : sniffed);
                        contentType = sniffed;
                    }

                    foreach (var segment in buffer)
                    {
                        await file.WriteAsync(segment, ct).ConfigureAwait(false);
                        incrementalHash.AppendData(segment.Span);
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
            var ext = contentType switch
            {
                Pdf => ".pdf",
                PostScript => ".ps",
                _ => ".oxps",
            };
            var finalPath = Path.Combine(stagingDir, id + ext);
            File.Move(partPath, finalPath, overwrite: false);
            var shaHex = contentType == Pdf ? Convert.ToHexString(incrementalHash.GetCurrentHash()) : null;
            return new StagedInput(finalPath, total, contentType, shaHex);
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

    /// <summary>Checks the %PDF- header of a produced file and computes its SHA-256 (or reuses a streaming hash).</summary>
    public static Task<StagedPayload> SealPdfAsync(string path, CancellationToken ct)
        => SealPdfAsync(path, precomputedSha256: null, ct);

    public static async Task<StagedPayload> SealPdfAsync(string path, string? precomputedSha256, CancellationToken ct)
    {
        await using var fs = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan, BufferSize = 131072,
        });
        var head = new byte[SniffLength];
        int read = await fs.ReadAtLeastAsync(head, SniffLength, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        var sniffed = Sniff(head.AsSpan(0, read));
        if (sniffed != Pdf) throw new UnsupportedPayloadException(read == 0 ? "empty" : sniffed);

        if (!string.IsNullOrEmpty(precomputedSha256))
            return new StagedPayload(path, fs.Length, precomputedSha256);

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
