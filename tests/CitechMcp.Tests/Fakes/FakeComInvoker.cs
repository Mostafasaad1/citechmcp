using System;
using System.Collections.Generic;
using System.Threading;
using CitechMcp.Server.GraphicsBuilder;

namespace CitechMcp.Tests.Fakes
{
    /// <summary>
    /// Scripted <see cref="IComInvoker"/> for bridge unit tests: handlers
    /// per dispatch member name, call/thread recording, and optional
    /// bind-throws (no running Builder) behavior. No real COMobject is
    /// ever created; the "application" is a plain sentinel object.
    /// </summary>
    public sealed class FakeComInvoker : IComInvoker
    {
        private readonly object _gate = new object();
        private readonly Dictionary<string, Queue<Func<object[], ComInvocationResult>>> _sequences =
            new Dictionary<string, Queue<Func<object[], ComInvocationResult>>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Func<object[], ComInvocationResult>> _handlers =
            new Dictionary<string, Func<object[], ComInvocationResult>>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _calls = new List<string>();
        private readonly List<int> _threadIds = new List<int>();

        public FakeComInvoker()
        {
            Application = new object();
        }

        public object Application { get; }

        public bool BindThrows { get; set; }

        public bool Launched { get; private set; }

        public IReadOnlyList<string> Calls
        {
            get { lock (_gate) { return new List<string>(_calls); } }
        }

        public IReadOnlyList<int> ThreadIds
        {
            get { lock (_gate) { return new List<int>(_threadIds); } }
        }

        public int CallCount(string member)
        {
            lock (_gate)
            {
                int count = 0;
                foreach (string call in _calls)
                {
                    if (string.Equals(call, member, StringComparison.OrdinalIgnoreCase)) count++;
                }

                return count;
            }
        }

        public void On(string member, Func<object[], ComInvocationResult> handler)
        {
            lock (_gate) { _handlers[member] = handler; }
        }

        public void OnReturns(string member, object returnValue, params object[] outs)
        {
            On(member, delegate { return new ComInvocationResult(returnValue, outs); });
        }

        public void OnSequence(string member, params Func<object[], ComInvocationResult>[] steps)
        {
            lock (_gate)
            {
                _sequences[member] = new Queue<Func<object[], ComInvocationResult>>(steps);
            }
        }

        public void OnThrows(string member, int hresult, string description = null)
        {
            On(member, delegate { throw new ComInvocationException(member, hresult, description); });
        }

        public static Func<object[], ComInvocationResult> Returns(object returnValue, params object[] outs)
        {
            return delegate { return new ComInvocationResult(returnValue, outs); };
        }

        public static Func<object[], ComInvocationResult> Throws(int hresult, string description = null)
        {
            return delegate { throw new ComInvocationException("scripted", hresult, description); };
        }

        public object BindActiveApplication()
        {
            Record("BindActiveApplication");
            if (BindThrows)
            {
                throw new ComInvocationException("GetActiveObject(GraphicsBuilder.Application)", unchecked((int)0x800401E3), "Operation unavailable (MK_E_UNAVAILABLE).");
            }

            return Application;
        }

        public object LaunchApplication()
        {
            Record("LaunchApplication");
            Launched = true;
            return Application;
        }

        /// <summary>Recorded property-put writes as <c>(member, value)</c> pairs, in call order.</summary>
        public List<object[]> PropertyPuts { get; } = new List<object[]>();

        public ComInvocationResult InvokePropertyPut(object application, string member, object value)
        {
            Record(member);
            lock (_gate)
            {
                PropertyPuts.Add(new object[] { member, value });
            }

            Func<object[], ComInvocationResult> handler;
            lock (_gate)
            {
                Queue<Func<object[], ComInvocationResult>> sequence;
                if (_sequences.TryGetValue(member, out sequence) && sequence.Count > 0)
                {
                    handler = sequence.Dequeue();
                }
                else if (!_handlers.TryGetValue(member, out handler))
                {
                    handler = null;
                }
            }

            if (handler == null)
            {
                return new ComInvocationResult(null, null);
            }

            return handler(new object[] { value });
        }

        public ComInvocationResult InvokePropertyGet(object application, string member)
        {
            Record(member);
            Func<object[], ComInvocationResult> handler;
            lock (_gate)
            {
                Queue<Func<object[], ComInvocationResult>> sequence;
                if (_sequences.TryGetValue(member, out sequence) && sequence.Count > 0)
                {
                    handler = sequence.Dequeue();
                }
                else if (!_handlers.TryGetValue(member, out handler))
                {
                    handler = null;
                }
            }

            if (handler == null)
            {
                return new ComInvocationResult(null, null);
            }

            return handler(null);
        }

        public ComInvocationResult Invoke(object application, string member, object[] args)
        {
            Record(member);
            Func<object[], ComInvocationResult> handler;
            lock (_gate)
            {
                Queue<Func<object[], ComInvocationResult>> sequence;
                if (_sequences.TryGetValue(member, out sequence) && sequence.Count > 0)
                {
                    handler = sequence.Dequeue();
                }
                else if (!_handlers.TryGetValue(member, out handler))
                {
                    handler = null;
                }
            }

            if (handler == null)
            {
                throw new ComInvocationException(member, unchecked((int)0x80020009), "FakeComInvoker: no script for '" + member + "'.");
            }

            return handler(args);
        }

        private void Record(string member)
        {
            lock (_gate)
            {
                _calls.Add(member);
                _threadIds.Add(Thread.CurrentThread.ManagedThreadId);
            }
        }
    }
}
