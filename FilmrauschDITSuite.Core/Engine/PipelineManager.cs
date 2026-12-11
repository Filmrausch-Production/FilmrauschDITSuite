using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FilmrauschDITSuite.Core.Models;

namespace FilmrauschDITSuite.Core.Engine
{
    public class PipelineManager
    {
        private readonly object _queueLock = new object();
        private readonly List<SyncJob> _queue = new List<SyncJob>();

        public IReadOnlyList<SyncJob> Queue => GetQueueSnapshot();
        public SyncJob? CurrentJob { get; private set; }
        public event Action? QueueChanged;

        public SyncJob[] GetQueueSnapshot()
        {
            lock (_queueLock)
            {
                return _queue.ToArray();
            }
        }

        public void Enqueue(SyncJob job)
        {
            if (job == null) return;

            bool added = false;
            lock (_queueLock)
            {
                if (!IsSameTargetPair(CurrentJob, job) && !_queue.Any(q => IsSameTargetPair(q, job)))
                {
                    _queue.Add(job);
                    added = true;
                }
            }

            if (added)
            {
                QueueChanged?.Invoke();
            }
        }

        public void MoveUp(string jobId)
        {
            lock (_queueLock)
            {
                int index = _queue.FindIndex(j => j.Id == jobId);
                if (index > 0)
                {
                    var item = _queue[index];
                    _queue.RemoveAt(index);
                    _queue.Insert(index - 1, item);
                }
            }
            QueueChanged?.Invoke();
        }

        public void MoveDown(string jobId)
        {
            lock (_queueLock)
            {
                int index = _queue.FindIndex(j => j.Id == jobId);
                if (index >= 0 && index < _queue.Count - 1)
                {
                    var item = _queue[index];
                    _queue.RemoveAt(index);
                    _queue.Insert(index + 1, item);
                }
            }
            QueueChanged?.Invoke();
        }

        public void Cancel(string jobId)
        {
            lock (_queueLock)
            {
                var job = _queue.FirstOrDefault(j => j.Id == jobId);
                if (job != null)
                {
                    _queue.Remove(job);
                }
            }
            QueueChanged?.Invoke();
        }

        public SyncJob? GetNextJob()
        {
            SyncJob? selected;
            lock (_queueLock)
            {
                var nextJob = _queue.FirstOrDefault(j => j.Status != SyncJobStatus.Hardware_Wait);

                if (nextJob != null)
                {
                    _queue.Remove(nextJob);
                    CurrentJob = nextJob;
                    CurrentJob.Status = SyncJobStatus.Running;
                }
                else
                {
                    CurrentJob = null;
                }

                selected = CurrentJob;
            }

            if (selected != null)
            {
                QueueChanged?.Invoke();
            }

            return selected;
        }

        public void ClearCurrentJob()
        {
            lock (_queueLock)
            {
                CurrentJob = null;
            }
            QueueChanged?.Invoke();
        }

        public void MarkCurrentJobHardwareWait()
        {
            lock (_queueLock)
            {
                if (CurrentJob != null)
                {
                    CurrentJob.Status = SyncJobStatus.Hardware_Wait;
                    _queue.Insert(0, CurrentJob);
                    CurrentJob = null;
                }
            }
            QueueChanged?.Invoke();
        }

        public int ResumeHardwareWaitJobs(Func<SyncJob, bool> tryResolveAndCheckOnline)
        {
            if (tryResolveAndCheckOnline == null) return 0;

            int resumed = 0;
            lock (_queueLock)
            {
                foreach (var job in _queue.Where(j => j.Status == SyncJobStatus.Hardware_Wait))
                {
                    if (tryResolveAndCheckOnline(job))
                    {
                        job.Status = SyncJobStatus.Queued;
                        resumed++;
                    }
                }
            }

            if (resumed > 0)
            {
                QueueChanged?.Invoke();
            }

            return resumed;
        }

        public bool IsDriveRootInUse(string driveRoot)
        {
            if (string.IsNullOrWhiteSpace(driveRoot)) return false;
            string normRoot = driveRoot.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;

            lock (_queueLock)
            {
                if (CurrentJob != null && JobTouchesRoot(CurrentJob, normRoot))
                    return true;

                return _queue.Any(j => j.Status != SyncJobStatus.Hardware_Wait && JobTouchesRoot(j, normRoot));
            }
        }

        private static bool JobTouchesRoot(SyncJob job, string normalizedDriveRoot)
        {
            if (job.OffloadRequest != null)
            {
                if (!string.IsNullOrWhiteSpace(job.OffloadRequest.SourcePath) &&
                    job.OffloadRequest.SourcePath.StartsWith(normalizedDriveRoot, StringComparison.OrdinalIgnoreCase))
                    return true;

                return job.OffloadRequest.DestinationRoots.Any(d =>
                    !string.IsNullOrWhiteSpace(d) &&
                    d.StartsWith(normalizedDriveRoot, StringComparison.OrdinalIgnoreCase));
            }

            if (job.MultiPeerProfile != null)
            {
                return job.MultiPeerProfile.PeerFolders.Any(p =>
                    !string.IsNullOrWhiteSpace(p) &&
                    p.StartsWith(normalizedDriveRoot, StringComparison.OrdinalIgnoreCase));
            }

            return (!string.IsNullOrWhiteSpace(job.SideA) && job.SideA.StartsWith(normalizedDriveRoot, StringComparison.OrdinalIgnoreCase)) ||
                   (!string.IsNullOrWhiteSpace(job.SideB) && job.SideB.StartsWith(normalizedDriveRoot, StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsSameTargetPair(SyncJob? existing, SyncJob incoming)
        {
            if (existing == null) return false;
            if (existing.MultiPeerProfile != null && incoming.MultiPeerProfile != null)
            {
                return string.Equals(existing.MultiPeerProfile.SyncID, incoming.MultiPeerProfile.SyncID, StringComparison.OrdinalIgnoreCase);
            }

            if (string.Equals(existing.Name, incoming.Name, StringComparison.OrdinalIgnoreCase))
                return true;

            if (string.IsNullOrWhiteSpace(existing.SideA) || string.IsNullOrWhiteSpace(incoming.SideA))
                return false;

            try
            {
                string existA = NormalizePath(existing.SideA);
                string existB = NormalizePath(existing.SideB);
                string incA = NormalizePath(incoming.SideA);
                string incB = NormalizePath(incoming.SideB);
                return string.Equals(existA, incA, StringComparison.OrdinalIgnoreCase) &&
                       string.Equals(existB, incB, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
    }
}
