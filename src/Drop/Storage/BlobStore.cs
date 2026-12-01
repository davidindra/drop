using System.Security.Cryptography;
using Drop.Config;

namespace Drop.Storage;

/// <summary>Content-addressed files on disk: <c>blobs/ab/cd/abcd…</c> (SHA-256).</summary>
public sealed class BlobStore
{
    private readonly string _blobDir;
    private readonly string _tmpDir;

    public BlobStore(DropOptions options)
    {
        _blobDir = Path.Combine(options.DataDir, "blobs");
        _tmpDir = Path.Combine(options.DataDir, "tmp");
        Directory.CreateDirectory(_blobDir);
        Directory.CreateDirectory(_tmpDir);
        foreach (var stale in Directory.EnumerateFiles(_tmpDir))
        {
            TryDelete(stale);
        }
    }

    public string PathFor(string sha256) => Path.Combine(_blobDir, sha256[..2], sha256[2..4], sha256);

    public string NewTempPath() => Path.Combine(_tmpDir, Guid.NewGuid().ToString("N"));

    /// <summary>Copy a stream to a temporary file, calculate the SHA-256 and monitor the size budget.</summary>
    public async Task<TempBlob> WriteTempAsync(Stream source, UploadBudget budget, CancellationToken ct)
    {
        var path = NewTempPath();
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long size = 0;
            await using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    size += read;
                    budget.Consume(read);
                    hash.AppendData(buffer, 0, read);
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }

            return new TempBlob(path, size, Convert.ToHexStringLower(hash.GetHashAndReset()));
        }
        catch
        {
            TryDelete(path);
            throw;
        }
    }

    /// <summary>Move a temporary file into the blob store. If the blob exists, delete the temporary file.</summary>
    public void Commit(TempBlob blob)
    {
        var target = PathFor(blob.Sha256);
        if (File.Exists(target))
        {
            TryDelete(blob.TempPath);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        try
        {
            File.Move(blob.TempPath, target);
        }
        catch (IOException) when (File.Exists(target))
        {
            TryDelete(blob.TempPath);
        }
    }

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

public sealed record TempBlob(string TempPath, long Size, string Sha256);

/// <summary>The remaining permitted size and number of files of one upload.</summary>
public sealed class UploadBudget(long bytes, int files)
{
    public long RemainingBytes { get; private set; } = bytes;
    public int RemainingFiles { get; private set; } = files;

    public void Consume(long n)
    {
        RemainingBytes -= n;
        if (RemainingBytes < 0)
        {
            throw new DropException(StatusCodes.Status413PayloadTooLarge, "The upload is larger than the server permits.");
        }
    }

    public void ConsumeFile()
    {
        if (--RemainingFiles < 0)
        {
            throw new DropException(StatusCodes.Status413PayloadTooLarge, "The upload contains too many files.");
        }
    }
}

/// <summary>
/// An error that the user gets with the given HTTP status. The message is an English template
/// with <c>{0}</c> placeholders; the error middleware translates it to the language of the request.
/// </summary>
public sealed class DropException(int status, string template, params object?[] args)
    : Exception(string.Format(System.Globalization.CultureInfo.InvariantCulture, template, args))
{
    public int Status { get; } = status;
    public string Template { get; } = template;
    public object?[] Args { get; } = args;
}
