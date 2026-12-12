using System;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace CitechMcp.Server.Runtime
{
    /// <summary>
    /// Single dedicated <b>MTA</b> worker thread with a work queue for
    /// CtAPI calls (ticket #29, ADR 0016 seam design): every
    /// <c>ctapi.dll</c> call for the adapter executes sequentially on
    /// this worker — never on MCP dispatch threads (which synchronous
    /// CtAPI calls would block for seconds) and never on the Graphics
    /// STA thread. Lane D proved the connected lane entirely on an MTA
    /// worker; the disconnected lane is apartment-identical.
    ///
    /// Each item has a per-call timeout: on expiry the caller gets
    /// <see cref="TimeoutException"/> and the queue is marked faulted —
    /// the worker may be wedged inside a native call and cannot be
    /// aborted safely, so the next <see cref="Invoke{T}"/> abandons
    /// that thread/collection (background thread, never reused) and
    /// starts a fresh MTA worker. Per-call connect/disconnect in the
    /// adapter means no cached native handle survives a wedge.
    /// </summary>
    internal sealed class MtaWorkerQueue : IDisposable
    {
        private readonly object _gate = new object();
        private BlockingCollection<Action> _work;
        private Thread _thread;
        private bool _faulted;
        private volatile bool _disposed;

        public MtaWorkerQueue()
        {
            StartWorkerLocked();
        }

        /// <summary>Managed thread id of the current MTA worker (diagnostics/tests); 0 before the worker starts.</summary>
        public int WorkerThreadId { get; private set; }

        public T Invoke<T>(Func<T> work, TimeSpan timeout, string operation)
        {
            if (work == null) throw new ArgumentNullException("work");
            if (_disposed) throw new ObjectDisposedException("MtaWorkerQueue");

            T result = default(T);
            Exception failure = null;
            using (var done = new ManualResetEventSlim(false))
            {
                lock (_gate)
                {
                    if (_disposed) throw new ObjectDisposedException("MtaWorkerQueue");
                    if (_faulted)
                    {
                        // Previous worker wedged in a native call: abandon
                        // it (background thread, never reused) and rebuild.
                        StartWorkerLocked();
                        _faulted = false;
                    }

                    _work.Add(delegate
                    {
                        try { result = work(); }
                        catch (Exception ex) { failure = ex; }
                        finally
                        {
                            // After a caller timeout the done event may
                            // already be disposed by the abandoned call;
                            // a wedged-then-released worker must never
                            // fault the process from its finally.
                            try { done.Set(); }
                            catch (ObjectDisposedException) { }
                        }
                    });
                }

                if (!done.Wait(timeout))
                {
                    lock (_gate)
                    {
                        _faulted = true;
                    }

                    throw new TimeoutException(
                        "CtAPI operation '" + (operation ?? "runtime") + "' timed out after "
                        + timeout.TotalSeconds.ToString("0") + "s on the MTA worker; the worker was marked faulted and will be rebuilt on the next call.");
                }
            }

            if (failure != null)
            {
                ExceptionDispatchInfo.Capture(failure).Throw();
            }

            return result;
        }

        public void Invoke(Action work, TimeSpan timeout, string operation)
        {
            Invoke<object>(delegate { work(); return null; }, timeout, operation);
        }

        private void StartWorkerLocked()
        {
            BlockingCollection<Action> work = new BlockingCollection<Action>();
            Thread thread = new Thread((ThreadStart)delegate { Run(work); });
            thread.Name = "CitechMcp CtAPI runtime (MTA)";
            thread.SetApartmentState(ApartmentState.MTA);
            thread.IsBackground = true;
            _work = work;
            _thread = thread;
            thread.Start();
        }

        private void Run(BlockingCollection<Action> work)
        {
            WorkerThreadId = Thread.CurrentThread.ManagedThreadId;
            foreach (Action item in work.GetConsumingEnumerable())
            {
                item();
            }
        }

        public void Dispose()
        {
            Thread thread;
            BlockingCollection<Action> work;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                thread = _thread;
                work = _work;
            }

            try { work.CompleteAdding(); }
            catch (InvalidOperationException)
            {
                // Already completed/abandoned collection; shutdown is best-effort.
            }

            // Best-effort stop: never block process shutdown on a stuck native call.
            if (thread != null)
            {
                thread.Join(TimeSpan.FromSeconds(2));
            }
        }
    }
}
