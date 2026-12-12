using System;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace CitechMcp.Server.GraphicsBuilder
{
    /// <summary>
    /// Single dedicated STA thread with a work queue. Every Graphics
    /// Builder COM call runs here (COM apartment discipline; modal
    /// dialogs and the selection-cursor model make concurrent or
    /// wrong-apartment calls unsafe). Each item has a per-call
    /// timeout: on expiry the caller gets <see cref="ComTimeoutException"/>
    /// while the STA thread may remain blocked inside the server call —
    /// the bridge reacts by marking its session unverified so the next
    /// call re-verifies the active <b>Project</b>/<b>Graphics Page</b>.
    /// The Builder process is never terminated by this queue.
    /// </summary>
    public sealed class StaComQueue : IDisposable
    {
        private readonly BlockingCollection<Action> _work = new BlockingCollection<Action>();
        private readonly Thread _thread;
        private volatile bool _disposed;

        public StaComQueue()
        {
            _thread = new Thread(Run);
            _thread.Name = "CitechMcp GraphicsBuilder COM (STA)";
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.IsBackground = true;
            _thread.Start();
        }

        /// <summary>Managed thread id of the STA worker (diagnostics/tests).</summary>
        public int WorkerThreadId { get; private set; }

        public T Invoke<T>(Func<T> work, TimeSpan timeout, string operation)
        {
            if (work == null) throw new ArgumentNullException("work");
            if (_disposed) throw new ObjectDisposedException("StaComQueue");

            T result = default(T);
            Exception failure = null;
            using (var done = new ManualResetEventSlim(false))
            {
                _work.Add(delegate
                {
                    try { result = work(); }
                    catch (Exception ex) { failure = ex; }
                    finally
                    {
                        // After a caller timeout the done event may
                        // already be disposed by the abandoned Invoke;
                        // a late-completing STA item must never fault
                        // (and kill) the STA worker thread from its finally.
                        try { done.Set(); }
                        catch (ObjectDisposedException) { }
                    }
                });

                if (!done.Wait(timeout))
                {
                    throw new ComTimeoutException(operation ?? "COM operation", timeout);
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

        private void Run()
        {
            WorkerThreadId = Thread.CurrentThread.ManagedThreadId;
            foreach (Action item in _work.GetConsumingEnumerable())
            {
                item();
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _work.CompleteAdding();
            // Best-effort stop: never block process shutdown on a stuck COM call.
            _thread.Join(TimeSpan.FromSeconds(2));
            _work.Dispose();
        }
    }
}
