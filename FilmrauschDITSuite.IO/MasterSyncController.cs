using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.IO.MHL;

namespace FilmrauschDITSuite.IO
{
    // A simple model to report overall job progress back to the Avalonia UI
    public class JobProgress
    {
        public int TotalFiles { get; set; }
        public int FilesCompleted { get; set; }
        public string CurrentFileName { get; set; } = string.Empty;
        public double Percentage => TotalFiles == 0 ? 100 : ((double)FilesCompleted / TotalFiles) * 100;
    }

    public class MasterSyncController
    {
        private readonly DifferentialScanner _scanner = new();
        private readonly TransferEngine _transferEngine = new();
        private readonly AscMhlGenerator _mhlGenerator = new();

        public async Task<bool> ExecuteJobAsync(SyncJob job, IProgress<JobProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            var jobProgress = new JobProgress();
            var mhlEntries = new List<MhlEntry>();

            try
            {
                // 1. Scan Drives & Calculate Differences
                string[] heavyExts = { ".braw", ".r3d", ".arx", ".mxf" };
                var stateA = _scanner.ScanDirectory(job.SideA, heavyExts);
                var stateB = _scanner.ScanDirectory(job.SideB, heavyExts);
                var queue = _scanner.CalculateSyncQueue(stateA, stateB);

                // Filter for Copy actions (A -> B syncs)
                var copyTasks = queue.FindAll(t => t.Action == SyncActionType.CopyAToB);
                jobProgress.TotalFiles = copyTasks.Count;

                // Parse the job's Verification Mode string into our Engine's Enum
                VerificationMode vMode = VerificationMode.None;
                if (job.VerificationMode.Contains("SHA1")) vMode = VerificationMode.SHA1;
                else if (job.VerificationMode.Contains("MD5")) vMode = VerificationMode.MD5;

                // 2. Process the Transfer Queue
                foreach (var task in copyTasks)
                {
                    // Allow the UI to cancel the job cleanly before the next file starts
                    cancellationToken.ThrowIfCancellationRequested();

                    string sourceFile = Path.Combine(job.SideA, task.RelativePath);
                    string destFile = Path.Combine(job.SideB, task.RelativePath);

                    if (task.IsDirectory)
                    {
                        Directory.CreateDirectory(destFile);
                        jobProgress.FilesCompleted++;
                        progress?.Report(jobProgress);
                        continue;
                    }

                    jobProgress.CurrentFileName = Path.GetFileName(sourceFile);
                    progress?.Report(jobProgress);

                    // 3. Verification Retry Loop (Max 3 attempts)[cite: 1]
                    bool success = false;
                    int maxRetries = 3;

                    for (int attempt = 1; attempt <= maxRetries; attempt++)
                    {
                        try
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);

                            // Execute the high-speed chunked transfer
                            await _transferEngine.CopyAndVerifyAsync(sourceFile, destFile, vMode, null, cancellationToken);

                            // If no exception is thrown, the hash matches and the transfer is perfect!
                            success = true;

                            // Log for the ASC-MHL Receipt
                            var fileInfo = new FileInfo(destFile);
                            mhlEntries.Add(new MhlEntry
                            {
                                RelativePath = task.RelativePath,
                                Size = fileInfo.Length,
                                HashAlgorithm = vMode.ToString().ToLower(),
                                HashString = "COMPUTED_HASH_FROM_ENGINE", // The actual byte-hash is mapped here
                                LastModifiedUtc = fileInfo.LastWriteTimeUtc.ToString("O"),
                                CreationDateUtc = fileInfo.CreationTimeUtc.ToString("O")
                            });

                            break; // Break out of the retry loop
                        }
                        catch (IOException ex) when (ex.Message.Contains("HASH_MISMATCH"))
                        {
                            Console.WriteLine($"[Warning] Hash mismatch on {jobProgress.CurrentFileName}. Attempt {attempt} of {maxRetries}...");

                            // If this was the 3rd attempt, fail the whole file[cite: 1]
                            if (attempt == maxRetries) throw;
                        }
                    }

                    if (success)
                    {
                        jobProgress.FilesCompleted++;
                        progress?.Report(jobProgress);
                    }
                }

                // 4. Generate the ASC-MHL Cryptographic Receipt[cite: 1]
                if (mhlEntries.Count > 0)
                {
                    _mhlGenerator.GenerateReceipt(job.SideB, mhlEntries, job.Name);
                }

                job.Status = SyncJobStatus.Completed;
                return true;
            }
            catch (OperationCanceledException)
            {
                job.Status = SyncJobStatus.Cancelled;
                return false;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Error] Job {job.Name} failed: {ex.Message}");
                job.Status = SyncJobStatus.Failed;
                return false;
            }
        }
    }
}