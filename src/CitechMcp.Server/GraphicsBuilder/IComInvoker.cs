using System;
using System.Collections.Generic;

namespace CitechMcp.Server.GraphicsBuilder
{
    /// <summary>
    /// Injectable edge over raw <c>IDispatch</c> calls to the Graphics
    /// Builder COM server (<c>GraphicsBuilder.Application</c>, clsid
    /// <c>{EB087A43-4189-46A9-8819-F717B9963C31}</c>). The production
    /// implementation is <see cref="RawComDispatchInvoker"/> (manual
    /// late-bound <c>IDispatch::GetIDsOfNames</c>/<c>Invoke</c> with
    /// hand-marshaled <c>VARIANT</c>s — see docs/adr/0007). Unit tests
    /// substitute a scripted fake so no real Builder is launched.
    /// All calls must be made from the bridge's single STA thread.
    /// </summary>
    public interface IComInvoker
    {
        /// <summary>
        /// Bind to the already-running Graphics Builder instance
        /// (<c>Marshal.GetActiveObject</c>). Builder COM activation is
        /// single-instance: this returns the one running instance.
        /// Throws <see cref="ComInvocationException"/> when no instance
        /// is registered in the running-object table.
        /// </summary>
        object BindActiveApplication();

        /// <summary>
        /// Activate the Graphics Builder COM server, launching
        /// <c>CtDraw32.exe</c> when none is running. When an instance is
        /// already running, activation returns that same instance
        /// (single-instance behavior proven by the COM spike).
        /// </summary>
        object LaunchApplication();

        /// <summary>
        /// Invoke one dispatch member by name. Arguments are in declared
        /// order; <see cref="ComOut"/> markers declare by-reference out
        /// parameters. Throws <see cref="ComInvocationException"/> on a
        /// failed HRESULT.
        /// </summary>
        ComInvocationResult Invoke(object application, string member, object[] args);

        /// <summary>
        /// Write a single-value dispatch property by name
        /// (<c>DISPATCH_PROPERTYPUT</c> with the named argument
        /// <c>DISPID_PROPERTYPUT (-3)</c>), for the <c>Attribute*</c> /
        /// <c>PropertyVisibility</c> / <c>AlarmIndicatorSet*</c> members
        /// the TLB models as invkind-4 properties (ADR 0008). Throws
        /// <see cref="ComInvocationException"/> on a failed HRESULT.
        /// </summary>
        ComInvocationResult InvokePropertyPut(object application, string member, object value);

        /// <summary>
        /// Read a single-value dispatch property by name
        /// (<c>DISPATCH_PROPERTYGET</c>), for members the TLB models as
        /// true properties (invkind get) rather than methods —
        /// <c>OptionDisplayPropertiesOnNew</c> proved live to reject
        /// <c>DISPATCH_METHOD</c> reads with <c>0x80020003</c>
        /// (DISP_E_MEMBERNOTFOUND, ticket #17 Phase M). Throws
        /// <see cref="ComInvocationException"/> on a failed HRESULT.
        /// </summary>
        ComInvocationResult InvokePropertyGet(object application, string member);
    }

    /// <summary>
    /// Outcome of one <see cref="IComInvoker.Invoke"/> call: the return
    /// value plus out-parameter values aligned with the argument list
    /// (entry <c>i</c> is the value of out parameter <c>i</c>, or null
    /// when argument <c>i</c> was not an out parameter).
    /// </summary>
    public sealed class ComInvocationResult
    {
        public ComInvocationResult(object returnValue, IReadOnlyList<object> outValues)
        {
            ReturnValue = returnValue;
            OutValues = outValues ?? new object[0];
        }

        public object ReturnValue { get; }

        public IReadOnlyList<object> OutValues { get; }

        /// <summary>Out value for declared argument <paramref name="index"/>, or null.</summary>
        public object Out(int index)
        {
            return index >= 0 && index < OutValues.Count ? OutValues[index] : null;
        }

        public string OutString(int index)
        {
            return Out(index) as string;
        }

        /// <summary>Out value as Int16 (accepts boxed short/int/long), or null when absent.</summary>
        public short? OutInt16(int index)
        {
            object value = Out(index);
            if (value == null) return null;
            try { return Convert.ToInt16(value, System.Globalization.CultureInfo.InvariantCulture); }
            catch (Exception) { return null; }
        }

        /// <summary>Out value as Int32 (accepts boxed short/int/long), or null when absent.</summary>
        public int? OutInt32(int index)
        {
            object value = Out(index);
            if (value == null) return null;
            try { return Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture); }
            catch (Exception) { return null; }
        }

        /// <summary>Out value as Bool (accepts boxed bool/short/int), or null when absent.</summary>
        public bool? OutBool(int index)
        {
            object value = Out(index);
            if (value == null) return null;
            try { return Convert.ToBoolean(value, System.Globalization.CultureInfo.InvariantCulture); }
            catch (Exception) { return null; }
        }

        /// <summary>Out value as Double (VT_R8; accepts boxed double/float/int), or null when absent.</summary>
        public double? OutDouble(int index)
        {
            object value = Out(index);
            if (value == null) return null;
            try { return Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture); }
            catch (Exception) { return null; }
        }
    }

    /// <summary>Marker argument kinds for by-reference out parameters.</summary>
    public static class ComOut
    {
        public sealed class StringMarker { private StringMarker() { } internal static readonly StringMarker Instance = new StringMarker(); }
        public sealed class Int16Marker { private Int16Marker() { } internal static readonly Int16Marker Instance = new Int16Marker(); }
        public sealed class Int32Marker { private Int32Marker() { } internal static readonly Int32Marker Instance = new Int32Marker(); }
        public sealed class BoolMarker { private BoolMarker() { } internal static readonly BoolMarker Instance = new BoolMarker(); }
        public sealed class DoubleMarker { private DoubleMarker() { } internal static readonly DoubleMarker Instance = new DoubleMarker(); }

        public static object Str() { return StringMarker.Instance; }

        public static object Int16() { return Int16Marker.Instance; }

        public static object Int32() { return Int32Marker.Instance; }

        public static object Bool() { return BoolMarker.Instance; }

        /// <summary>VT_R8 [out] double parameter (ticket #44, ADR-0020 §7).</summary>
        public static object Double() { return DoubleMarker.Instance; }

        internal static bool IsOut(object arg)
        {
            return arg is StringMarker || arg is Int16Marker || arg is Int32Marker || arg is BoolMarker || arg is DoubleMarker;
        }
    }

    /// <summary>
    /// A failed COM call: member name, failing HRESULT, optional
    /// argument index, and the server's <c>EXCEPINFO</c> description
    /// when one was supplied.
    /// </summary>
    public sealed class ComInvocationException : Exception
    {
        public ComInvocationException(string member, int hresult, string description = null, uint? argErr = null)
            : base(BuildMessage(member, hresult, description))
        {
            Member = member;
            HResultCode = hresult;
            Description = description;
            ArgErr = argErr;
        }

        public string Member { get; }

        /// <summary>The failing HRESULT (for example <c>0x80020009</c> DISP_E_EXCEPTION).</summary>
        public int HResultCode { get; }

        public string Description { get; }

        public uint? ArgErr { get; }

        private static string BuildMessage(string member, int hresult, string description)
        {
            string text = "Graphics Builder COM call '" + (member ?? "?") + "' failed with HRESULT 0x" + hresult.ToString("X8") + ".";
            if (!string.IsNullOrEmpty(description))
            {
                text += " Server reported: " + description;
            }

            return text;
        }
    }

    /// <summary>
    /// A COM operation exceeded its allotted timeout on the STA queue.
    /// The Builder process is left running; the bridge marks its
    /// session unverified so the next call re-verifies the active
    /// <b>Project</b>/<b>Graphics Page</b>.
    /// </summary>
    public sealed class ComTimeoutException : Exception
    {
        public ComTimeoutException(string operation, TimeSpan timeout)
            : base("Graphics Builder COM operation '" + operation + "' timed out after " + timeout.TotalSeconds.ToString("0.#") + "s. The session is unverified; the next call re-verifies the active Project/Page.")
        {
            Operation = operation;
            Timeout = timeout;
        }

        public string Operation { get; }

        public TimeSpan Timeout { get; }
    }
}
