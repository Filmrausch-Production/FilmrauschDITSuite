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
        SHA1,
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
                using HashAlgorithm? cryptoHasher = mode switch
                {
                    VerificationMode.SHA1 => SHA1.Create(),
                    VerificationMode.MD5 => MD5.Create(),
                    _ => null
                };

                XxHash64? xxHasher = mode == VerificationMode.XxHash64 ? new XxHash64() : null;

                byte[] sourceCryptoBytes = Array.Empty<byte>();
                ulong sourceXxHash = 0;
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
                        {
                            await pauseGate.WaitWhilePausedAsync(cancellationToken);
                        }

                        await destStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);

                        if (xxHasher != null)
                        {
                            xxHasher.Append(buffer.AsSpan(0, bytesRead));
                        }
                        else
                        {
                            cryptoHasher?.TransformBlock(buffer, 0, bytesRead, buffer, 0);
                        }

                        bytesTransferred += bytesRead;
                        progress?.Report(new TransferTelemetry(bytesTransferred, totalBytes, TransferStage.Copying));
                    }

                    await destStream.FlushAsync(cancellationToken);

                    if (xxHasher != null)
                    {
                        sourceXxHash = xxHasher.GetCurrentHashAsUInt64();
                    }
                    else if (cryptoHasher != null)
                    {
                        cryptoHasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                        sourceCryptoBytes = cryptoHasher.Hash ?? Array.Empty<byte>();
                    }
                }

                string hashHex = string.Empty;
                string mhlFormat = "none";

                // 2. Read back destination .pingpong-temp to verify physical media integrity
                if (mode != VerificationMode.None)
                {
                    using HashAlgorithm? destCryptoHasher = mode switch
                    {
                        VerificationMode.SHA1 => SHA1.Create(),
                        VerificationMode.MD5 => MD5.Create(),
                        _ => null
                    };
                    XxHash64? destXxHasher = mode == VerificationMode.XxHash64 ? new XxHash64() : null;

                    using (var verifyStream = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        long bytesVerified = 0;
                        int bytesRead;

                        while ((bytesRead = await verifyStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
                        {
                            if (pauseGate != null)
                            {
                                await pauseGate.WaitWhilePausedAsync(cancellationToken);
                            }

                            if (destXxHasher != null)
                            {
                                destXxHasher.Append(buffer.AsSpan(0, bytesRead));
                            }
                            else
                            {
                                destCryptoHasher?.TransformBlock(buffer, 0, bytesRead, buffer, 0);
                            }

                            bytesVerified += bytesRead;
                            progress?.Report(new TransferTelemetry(bytesVerified, totalBytes, TransferStage.Verifying));
                        }
                    }

                    if (destXxHasher != null)
                    {
                        ulong destXxHash = destXxHasher.GetCurrentHashAsUInt64();
                        if (sourceXxHash != destXxHash)
                        {
                            throw new IOException("HASH_MISMATCH: Destination xxHash64 integrity verification failed.");
                        }

                        // Canonical big-endian 16-character lowercase hex per xxHash / ASC-MHL v2.0 spec
                        hashHex = sourceXxHash.ToString("x16");
                        mhlFormat = "xxh64";
                    }
                    else if (destCryptoHasher != null)
                    {
                        destCryptoHasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                        byte[] destCryptoBytes = destCryptoHasher.Hash ?? Array.Empty<byte>();

                        if (!CryptographicOperations.FixedTimeEquals(sourceCryptoBytes, destCryptoBytes))
                        {
                            throw new IOException($"HASH_MISMATCH: Destination {mode} integrity verification failed.");
                        }

                        hashHex = Convert.ToHexString(sourceCryptoBytes).ToLowerInvariant();
                        mhlFormat = mode == VerificationMode.SHA1 ? "sha1" : "md5";
                    }
                }

                // 3. Atomic finalize & timestamp preservation
                File.Move(tempPath, destinationPath, overwrite: true);

                File.SetLastWriteTimeUtc(destinationPath, File.GetLastWriteTimeUtc(sourcePath));
                File.SetCreationTimeUtc(destinationPath, File.GetCreationTimeUtc(sourcePath));

                return new TransferResult(hashHex, mhlFormat, totalBytes);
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
