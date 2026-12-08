using System;
using System.Collections.Generic;
using System.Linq;
using FilmrauschDITSuite.Core.Models;

namespace FilmrauschDITSuite.Core.Engine
{
    public class PipelineManager
    {
        private readonly object _queueLock = new object();
        public List<SyncJob> Queue { get; private set; } = new List<SyncJob>();
        public SyncJob? CurrentJob { get; private set; }
        public event Action? QueueChanged;
        public void Enqueue(SyncJob job)
        {
            lock (_queueLock)
            {
                // Prevent duplicate queuing of the exact same job
                if (CurrentJob?.Name == job.Name || Queue.Any(q => q.Name == job.Name))
                {
                    return;
                }

                Queue.Add(job);
            }
            QueueChanged?.Invoke();
        }
        public void MoveUp(string jobId)
        {
            lock (_queueLock)
            {
                int index = Queue.FindIndex(j => j.Id == jobId);
                if (index > 0)
                {
                    var item = Queue[index];
                    Queue.RemoveAt(index);
                    Queue.Insert(index - 1, item);
                }
            }
            QueueChanged?.Invoke();
        }
        public void MoveDown(string jobId)
        {
            lock (_queueLock)
            {
                int index = Queue.FindIndex(j => j.Id == jobId);
                if (index >= 0 && index < Queue.Count - 1)
                {
                    var item = Queue[index];
                    Queue.RemoveAt(index);
                    Queue.Insert(index + 1, item);
                }
            }
            QueueChanged?.Invoke();
        }
        public void Cancel(string jobId)
        {
            lock (_queueLock)
            {
                var job = Queue.FirstOrDefault(j => j.Id == jobId);
                if (job != null)
                {
                    Queue.Remove(job);
                }
                // If it's the currently running job, the actual cancellation 
                // is handled via a CancellationToken in the UI/ViewModel layer.
            }
            QueueChanged?.Invoke();
        }
        public SyncJob? GetNextJob()
        {
            lock (_queueLock)
            {
                // Find the first job that isn't stuck waiting for hardware
                var nextJob = Queue.FirstOrDefault(j => j.Status != SyncJobStatus.Hardware_Wait);

                if (nextJob != null)
                {
                    Queue.Remove(nextJob);
                    CurrentJob = nextJob;
                    CurrentJob.Status = SyncJobStatus.Running;
                }
                else
                {
                    CurrentJob = null;
                }

                return CurrentJob;
            }
        }
        public void MarkCurrentJobHardwareWait()
        {
            lock (_queueLock)
            {
                if (CurrentJob != null)
                {
                    CurrentJob.Status = SyncJobStatus.Hardware_Wait;
                    // Push it back to the front of the queue, but it won't be picked up 
                    // again until its status is cleared when the drive is plugged back in.
                    Queue.Insert(0, CurrentJob);
                    CurrentJob = null;
                }
            }
            QueueChanged?.Invoke();
        }
    }
}