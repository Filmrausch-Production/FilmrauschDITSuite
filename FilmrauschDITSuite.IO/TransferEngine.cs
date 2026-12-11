using System;
using System.IO;
using System.IO.Hashing;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using FilmrauschDITSuite.Core.Engine;

namespace FilmrauschDITSuite.IO
{
    public enum VerificationMode
    {
        None,
        XxHash64,
        XxHash3_64,
        XxHash3_128,
        SHA1,
        SHA256,
        MD5
    }

    public enum TransferStage
    {
        Copying,
        Verifying
    }

    public record TransferTelemetry(
        long BytesProcessed,
        long TotalBytes,
        TransferStage Stage = TransferStage.Copying);

    public record TransferResult(
        string HashHex,
        string MhlHashFormat,
        long BytesTransferred);

    /// <summary>
    /// Unified streaming hasher supporting xxHash64, xxHash3-64, xxHash3-128, SHA-1, SHA-256, and MD5
    /// with canonical ASC-MHL v2.0 lowercase big-endian hex formatting.
    /// </summary>
    public sealed class StreamingHasher : IDisposable
    {
        public VerificationMode Mode { get; }
        private readonly NonCryptographicHashAlgorithm? _nonCrypto;
        private readonly IncrementalHash? _crypto;

        public StreamingHasher(VerificationMode mode)
        {
            Mode = mode;
            _nonCrypto = mode switch
            {
                VerificationMode.XxHash64 => new XxHash64(),
                VerificationMode.XxHash3_64 => new XxHash3(),
                VerificationMode.XxHash3_128 => new XxHash128(),
                _ => null
            };
            _crypto = mode switch
            {
                VerificationMode.SHA1 => IncrementalHash.CreateHash(HashAlgorithmName.SHA1),
                VerificationMode.SHA256 => IncrementalHash.CreateHash(HashAlgorithmName.SHA256),
                VerificationMode.MD5 => IncrementalHash.CreateHash(HashAlgorithmName.MD5),
                _ => null
            };
        }

        public void Append(ReadOnlySpan<byte> data)
        {
            if (_nonCrypto != null) _nonCrypto.Append(data);
            else _crypto?.AppendData(data);
        }

        public (string Hex, string MhlFormat) FinalizeHash()
        {
            return Mode switch
            {
                VerificationMode.XxHash64 => (((XxHash64)_nonCrypto!).GetCurrentHashAsUInt64().ToString("x16"), "xxh64"),
                VerificationMode.XxHash3_64 => (((XxHash3)_nonCrypto!).GetCurrentHashAsUInt64().ToString("x16"), "xxh3"),
                VerificationMode.XxHash3_128 => (((XxHash128)_nonCrypto!).GetCurrentHashAsUInt128().ToString("x32"), "xxh128"),
                VerificationMode.SHA1 => (Convert.ToHexString(_crypto!.GetHashAndReset()).ToLowerInvariant(), "sha1"),
                VerificationMode.SHA256 => (Convert.ToHexString(_crypto!.GetHashAndReset()).ToLowerInvariant(), "sha256"),
                VerificationMode.MD5 => (Convert.ToHexString(_crypto!.GetHashAndReset()).ToLowerInvariant(), "md5"),
                _ => (string.Empty, "none")
            };
        }

        public void Dispose()
        {
            _crypto?.Dispose();
        }
    }

    public class TransferEngine
    {
        // 8MB buffer for maximum NVMe/CFexpress/SSD throughput
        private const int BufferSize = 8 * 1024 * 1024;

        public async Task<TransferResult> CopyAndVerifyAsync(
            string sourcePath,
            string destinationPath,
            VerificationMode mode,
            IProgress<TransferTelemetry>? progress = null,
            CancellationToken cancellationToken = default,
            AsyncPauseGate? pauseGate = null)
        {
            string tempPath = destinationPath + ".pingpong-temp";
            bool transferFailed = false;

            try
            {
                using var sourceHasher = new StreamingHasher(mode);
                long totalBytes;
                byte[] buffer = new byte[BufferSize];

                // 1. Stream source -> .pingpong-temp with in-flight RAM hashing & cooperative pause
                using (var sourceStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                using (var destStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous))
                {
                    totalBytes = sourceStream.Length;
                    long bytesTransferred = 0;
                    int bytesRead;

                    while ((bytesRead = await sourceStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
                    {
                        if (pauseGate != null)
                            await pauseGate.WaitWhilePausedAsync(cancellationToken);

                        await destStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                        if (mode != VerificationMode.None)
                            sourceHasher.Append(buffer.AsSpan(0, bytesRead));

                        bytesTransferred += bytesRead;
                        progress?.Report(new TransferTelemetry(bytesTransferred, totalBytes, TransferStage.Copying));
                    }

                    await destStream.FlushAsync(cancellationToken);
                }

                var (sourceHex, mhlFormat) = sourceHasher.FinalizeHash();

                // 2. Read back destination .pingpong-temp to verify physical media integrity
                if (mode != VerificationMode.None)
                {
                    using var destHasher = new StreamingHasher(mode);
                    using (var verifyStream = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        long bytesVerified = 0;
                        int bytesRead;

                        while ((bytesRead = await verifyStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
                        {
                            if (pauseGate != null)
                                await pauseGate.WaitWhilePausedAsync(cancellationToken);

                            destHasher.Append(buffer.AsSpan(0, bytesRead));
                            bytesVerified += bytesRead;
                            progress?.Report(new TransferTelemetry(bytesVerified, totalBytes, TransferStage.Verifying));
                        }
                    }

                    var (destHex, _) = destHasher.FinalizeHash();
                    if (!string.Equals(sourceHex, destHex, StringComparison.Ordinal))
                    {
                        throw new IOException($"HASH_MISMATCH: Destination {mode} integrity verification failed.");
                    }
                }

                // 3. Atomic finalize & timestamp preservation
                File.Move(tempPath, destinationPath, overwrite: true);

                File.SetLastWriteTimeUtc(destinationPath, File.GetLastWriteTimeUtc(sourcePath));
                File.SetCreationTimeUtc(destinationPath, File.GetCreationTimeUtc(sourcePath));

                return new TransferResult(sourceHex, mhlFormat, totalBytes);
            }
            catch
            {
                transferFailed = true;
                throw;
            }
            finally
            {
                if (transferFailed && File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { /* Best effort cleanup */ }
                }
            }
        }
    }
}
