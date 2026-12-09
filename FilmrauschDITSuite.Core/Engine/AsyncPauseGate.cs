using System.Threading;
using System.Threading.Tasks;

namespace FilmrauschDITSuite.Core.Engine
{
    /// <summary>
    /// Cooperative async pause/resume primitive for halting chunked file I/O
    /// without blocking ThreadPool threads or dropping open file streams.
    /// </summary>
    public sealed class AsyncPauseGate
    {
        private readonly object _lock = new();
        private TaskCompletionSource<bool>? _pauseTcs;

        public event System.Action<bool>? PauseStateChanged;

        public bool IsPaused
        {
            get
            {
                lock (_lock)
                {
                    return _pauseTcs != null;
                }
            }
        }

        public void Pause()
        {
            bool changed = false;
            lock (_lock)
            {
                if (_pauseTcs == null)
                {
                    _pauseTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    changed = true;
                }
            }
            if (changed) PauseStateChanged?.Invoke(true);
        }

        public void Resume()
        {
            TaskCompletionSource<bool>? toRelease;
            lock (_lock)
            {
                toRelease = _pauseTcs;
                _pauseTcs = null;
            }
            if (toRelease != null)
            {
                toRelease.TrySetResult(true);
                PauseStateChanged?.Invoke(false);
            }
        }

        public Task WaitWhilePausedAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            TaskCompletionSource<bool>? activePause;
            lock (_lock)
            {
                activePause = _pauseTcs;
            }

            return activePause == null
                ? Task.CompletedTask
                : activePause.Task.WaitAsync(cancellationToken);
        }
    }
}
