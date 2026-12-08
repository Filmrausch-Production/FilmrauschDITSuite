using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace FilmrauschDITSuite.IO
{
    public enum VerificationMode
    {
        None,
        SHA1,
        MD5
    }

    public record TransferTelemetry(long BytesTransferred, long TotalBytes);

    public class TransferEngine
    {
        // 8MB buffer for maximum NVMe/SSD throughput
        private const int BufferSize = 8 * 1024 * 1024;

        public async Task CopyAndVerifyAsync(
            string sourcePath,
            string destinationPath,
            VerificationMode mode,
            IProgress<TransferTelemetry>? progress = null,
            CancellationToken cancellationToken = default)
        {
            string tempPath = destinationPath + ".pingpong-temp";
            bool transferFailed = false;

            try
            {
                // 1. Initialize the correct hashing algorithm
                using HashAlgorithm? hasher = mode switch
                {
                    VerificationMode.SHA1 => SHA1.Create(),
                    VerificationMode.MD5 => MD5.Create(),
                    _ => null
                };

                byte[] sourceHashBytes = Array.Empty<byte>();

                // 2. Open streams with Asynchronous flags for true non-blocking I/O
                using (var sourceStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous))
                using (var destStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous))
                {
                    long totalBytes = sourceStream.Length;
                    long bytesTransferred = 0;
                    byte[] buffer = new byte[BufferSize];
                    int bytesRead;

                    // 3. The main transfer and in-flight hashing loop
                    while ((bytesRead = await sourceStream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
                    {
                        // Write the chunk to the target drive
                        await destStream.WriteAsync(buffer, 0, bytesRead, cancellationToken);

                        // Hash the chunk in memory without re-reading from disk
                        hasher?.TransformBlock(buffer, 0, bytesRead, buffer, 0);

                        bytesTransferred += bytesRead;
                        progress?.Report(new TransferTelemetry(bytesTransferred, totalBytes));
                    }

                    // Finalize the source hash
                    if (hasher != null)
                    {
                        hasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                        sourceHashBytes = hasher.Hash ?? Array.Empty<byte>();
                    }
                }

                // 4. Verify Destination Hash (If requested)
                if (mode != VerificationMode.None && hasher != null)
                {
                    using HashAlgorithm destHasher = mode == VerificationMode.SHA1 ? SHA1.Create() : MD5.Create();
                    using var verifyStream = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous);

                    byte[] destHashBytes = await destHasher.ComputeHashAsync(verifyStream, cancellationToken);

                    // FixedTimeEquals prevents timing attacks, though standard SequenceEqual works too
                    if (!CryptographicOperations.FixedTimeEquals(sourceHashBytes, destHashBytes))
                    {
                        throw new IOException("HASH_MISMATCH: Destination file integrity verification failed.");
                    }
                }

                // 5. Finalize Transfer (Rename and preserve timestamps)
                if (File.Exists(destinationPath))
                {
                    File.Delete(destinationPath);
                }
                File.Move(tempPath, destinationPath);

                File.SetLastWriteTimeUtc(destinationPath, File.GetLastWriteTimeUtc(sourcePath));
                File.SetCreationTimeUtc(destinationPath, File.GetCreationTimeUtc(sourcePath));
            }
            catch
            {
                transferFailed = true;
                throw; // Throw the error up to the Pipeline Manager to handle retries
            }
            finally
            {
                // 6. Partial Cleanup
                if (transferFailed && File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { /* Best effort cleanup */ }
                }
            }
        }
    }
}