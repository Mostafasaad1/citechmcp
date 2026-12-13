using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using CitechMcp.Core.Tools;

namespace CitechMcp.Core.Graphics
{
    /// <summary>One structured validation finding from the #54 parsers (ticket #54, ADR-0021 §§7–9).</summary>
    public sealed class LayoutValidationIssue
    {
        public LayoutValidationIssue(string field, string message)
        {
            Field = field;
            Message = message;
        }

        public string Field { get; }

        public string Message { get; }
    }

    /// <summary>Non-blocking warning texts shared by the service, bridge, and fake (#54, ADR-0021 §7).</summary>
    public static class LayoutWarningMessages
    {
        /// <summary>Unlock is impossible through COM after <c>LockObject</c> (spike §7 one-way caveat).</summary>
        public const string LockObjectOneWay =
            "arrange_objects lock: LockObject() was applied, but Citect COM LockObject is one-way (ADR-0021 §7) — "
            + "COM cannot unlock a locked object; unlocking requires the Graphics Builder UI Break-Lock-Mode path.";

        /// <summary>Pre-validation message for <c>lock: false</c> (COM cannot unlock a locked object).</summary>
        public const string LockFalseUnsupported =
            "lock:false is not supported: Citect COM LockObject is one-way and cannot unlock a locked object "
            + "(ADR-0021 §7); unlocking requires the Graphics Builder UI Break-Lock-Mode path. "
            + "Omit 'lock' or pass lock:true to lock the target object(s).";
    }

    /// <summary>
    /// Anchor-preserving affine request from <c>set_properties</c> /
    /// inline placement <c>properties</c> (<c>scale_x</c>, <c>scale_y</c>,
    /// <c>rotate_deg</c>; ADR-0021 §8). Nullable members mean "not supplied"
    /// (defaults scale 1.0 / rotate 0.0).
    /// </summary>
    public sealed class AffineScaleProperties
    {
        public double? ScaleX { get; set; }

        public double? ScaleY { get; set; }

        public double? RotateDeg { get; set; }

        public double EffectiveScaleX
        {
            get { return ScaleX ?? 1.0; }
        }

        public double EffectiveScaleY
        {
            get { return ScaleY ?? 1.0; }
        }

        public double EffectiveRotateDeg
        {
            get { return RotateDeg ?? 0.0; }
        }

        public bool HasAny
        {
            get { return ScaleX.HasValue || ScaleY.HasValue || RotateDeg.HasValue; }
        }
    }

    /// <summary>Row-vector affine matrix <c>x' = A·x + C·y + H</c>, <c>y' = B·x + D·y + K</c> (ADR-0021 §8).</summary>
    public sealed class AffineMatrix
    {
        public AffineMatrix(double a, double b, double c, double d, double h, double k)
        {
            A = a;
            B = b;
            C = c;
            D = d;
            H = h;
            K = k;
        }

        public double A { get; }

        public double B { get; }

        public double C { get; }

        public double D { get; }

        public double H { get; }

        public double K { get; }
    }

    /// <summary>
    /// Pure spike-locked affine math (ADR-0021 §8). The requested transform
    /// is <c>Rotate(rotate_deg) * Scale(scale_x, scale_y)</c> in the
    /// row-vector convention: for clockwise screen rotation
    /// <c>A = cos·sx</c>, <c>B = sin·sx</c>, <c>C = -sin·sy</c>,
    /// <c>D = cos·sy</c> (90° CW → <c>(0, 1, -1, 0)</c>). Translation keeps
    /// the page anchor fixed via the <b>local</b> anchor
    /// <c>lx = ax - h0</c>, <c>ly = ay - k0</c> read from the pre-Put matrix,
    /// so composite <c>Symbol</c>/<c>Group</c> objects (whose default matrix
    /// carries a placement offset) never jump to negative coordinates:
    /// <c>H = ax - (A·lx + C·ly)</c>, <c>K = ay - (B·lx + D·ly)</c>.
    /// </summary>
    public static class AffineTransformMath
    {
        public const double MinScale = 0.05;
        public const double MaxScale = 20.0;
        public const double MinRotateDeg = -360.0;
        public const double MaxRotateDeg = 360.0;

        public static bool IsValidScale(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value) && value >= MinScale && value <= MaxScale;
        }

        public static bool IsValidRotateDeg(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value) && value >= MinRotateDeg && value <= MaxRotateDeg;
        }

        /// <summary>Accepts integral/floating numerics and invariant numeric strings; finite only.</summary>
        public static bool TryParseDoubleValue(object value, out double result)
        {
            result = 0.0;
            if (value == null) return false;
            if (value is double) { result = (double)value; return IsFinite(result); }
            if (value is float) { result = (float)value; return IsFinite(result); }
            if (value is int) { result = (int)value; return true; }
            if (value is long) { result = (long)value; return IsFinite(result); }
            if (value is short) { result = (short)value; return true; }
            if (value is byte) { result = (byte)value; return true; }
            if (value is uint) { result = (uint)value; return IsFinite(result); }
            if (value is decimal) { result = (double)(decimal)value; return IsFinite(result); }
            string text = value as string;
            if (text != null)
            {
                return double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out result)
                    && IsFinite(result);
            }

            return false;
        }

        private static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        /// <summary>
        /// Compute the anchor-preserving Put matrix. Inverts the pre-Put
        /// linear part <paramref name="a0"/>..<paramref name="d0"/> (row-vector
        /// convention <c>x' = a0*lx + c0*ly + h0</c>, <c>y' = b0*lx + d0*ly + k0</c>)
        /// so both fresh/reopened objects (<c>M0 = I</c>) and chained unsaved
        /// same-batch transforms recover the exact local anchor <c>(lx, ly)</c>.
        /// </summary>
        public static AffineMatrix ComputeAnchorPreserving(
            double scaleX, double scaleY, double rotateDeg,
            double a0, double b0, double c0, double d0, double h0, double k0,
            double anchorX, double anchorY)
        {
            double dx = anchorX - h0;
            double dy = anchorY - k0;
            double det = a0 * d0 - b0 * c0;
            double lx;
            double ly;
            if (Math.Abs(det) > 1e-9)
            {
                lx = (d0 * dx - c0 * dy) / det;
                ly = (-b0 * dx + a0 * dy) / det;
            }
            else
            {
                lx = dx;
                ly = dy;
            }

            return ComputeRequested(scaleX, scaleY, rotateDeg, lx, ly, anchorX, anchorY);
        }

        /// <summary>Spec overload of <see cref="ComputeAnchorPreserving(double,double,double,double,double,double,double,double,double,double,double)"/>.</summary>
        public static AffineMatrix ComputeAnchorPreserving(
            AffineScaleProperties spec,
            double a0, double b0, double c0, double d0, double h0, double k0,
            double anchorX, double anchorY)
        {
            if (spec == null) throw new ArgumentNullException("spec");
            return ComputeAnchorPreserving(
                spec.EffectiveScaleX, spec.EffectiveScaleY, spec.EffectiveRotateDeg,
                a0, b0, c0, d0, h0, k0, anchorX, anchorY);
        }

        /// <summary>Build <c>M = Rotate · Scale</c> translation anchored so local <c>(lx, ly)</c> maps to page <c>(ax, ay)</c>.</summary>
        public static AffineMatrix ComputeRequested(
            double scaleX, double scaleY, double rotateDeg,
            double localX, double localY, double anchorX, double anchorY)
        {
            double theta = rotateDeg * Math.PI / 180.0;
            double cos = Math.Cos(theta);
            double sin = Math.Sin(theta);
            double a = cos * scaleX;
            double b = sin * scaleX;
            double c = -sin * scaleY;
            double d = cos * scaleY;
            double h = anchorX - (a * localX + c * localY);
            double k = anchorY - (b * localX + d * localY);
            return new AffineMatrix(a, b, c, d, h, k);
        }

        /// <summary>Parse + validate a <c>scale_x</c>/<c>scale_y</c> bag value (0.05..20.0).</summary>
        public static bool TryParseScaleValue(object value, out double result, out string error)
        {
            error = null;
            if (!TryParseDoubleValue(value, out result) || !IsValidScale(result))
            {
                error = "must be a finite number between 0.05 and 20.0.";
                return false;
            }

            return true;
        }

        /// <summary>Parse + validate a <c>rotate_deg</c> bag value (finite -360..360).</summary>
        public static bool TryParseRotateValue(object value, out double result, out string error)
        {
            error = null;
            if (!TryParseDoubleValue(value, out result) || !IsValidRotateDeg(result))
            {
                error = "must be a finite number between -360 and 360.";
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// <c>arrange_objects</c> action block (ADR-0021 §7): z-order, 90° rotates,
    /// mirrors, and the one-way COM lock. At least one action must be supplied;
    /// <c>Lock == false</c> is rejected at validation (COM cannot unlock).
    /// </summary>
    public sealed class ArrangeObjectsSpec
    {
        private bool? _lock;

        /// <summary>One of <c>front</c>, <c>back</c>, <c>forward</c>, <c>backward</c> (normalized lowercase), or null.</summary>
        public string ZOrder { get; set; }

        /// <summary>Number of clockwise 90° <c>PositionRotate</c> calls (1..3), or null.</summary>
        public int? Rotate90 { get; set; }

        public bool? MirrorHorizontal { get; set; }

        public bool? MirrorVertical { get; set; }

        /// <summary>True to <c>LockObject()</c>; false is rejected (one-way COM lock, §7).</summary>
        public bool? Lock
        {
            get { return _lock; }
            set { _lock = value; }
        }

        /// <summary>Alias of <see cref="Lock"/> named after the COM member.</summary>
        public bool? LockObject
        {
            get { return _lock; }
            set { _lock = value; }
        }

        public bool HasAnyAction
        {
            get
            {
                return ZOrder != null || Rotate90.HasValue || MirrorHorizontal.HasValue
                    || MirrorVertical.HasValue || _lock.HasValue;
            }
        }

        public static bool IsValidZOrder(string value)
        {
            string normalized;
            return TryNormalizeZOrder(value, out normalized);
        }

        public static bool TryNormalizeZOrder(string value, out string normalized)
        {
            normalized = null;
            if (string.IsNullOrWhiteSpace(value)) return false;
            switch (value.Trim().ToLowerInvariant())
            {
                case "front":
                case "back":
                case "forward":
                case "backward":
                    normalized = value.Trim().ToLowerInvariant();
                    return true;
                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// The six <c>PageEventsGetEx</c>/<c>PageEventsPutEx</c> BSTRs (ADR-0021 §9).
    /// Setting a property marks it supplied (<c>Has*</c>); an explicit null marks
    /// it supplied-and-clear (merged to <c>""</c>), while an untouched property
    /// preserves the current page value during a merge.
    /// </summary>
    public sealed class PageEventsProperties
    {
        private string _onEntry;
        private string _onExit;
        private string _whileShown;
        private string _onShown;
        private string _onActivate;
        private string _onDeactivate;

        public string OnEntry
        {
            get { return _onEntry; }
            set { _onEntry = value; HasOnEntry = true; }
        }

        public bool HasOnEntry { get; private set; }

        public string OnExit
        {
            get { return _onExit; }
            set { _onExit = value; HasOnExit = true; }
        }

        public bool HasOnExit { get; private set; }

        public string WhileShown
        {
            get { return _whileShown; }
            set { _whileShown = value; HasWhileShown = true; }
        }

        public bool HasWhileShown { get; private set; }

        public string OnShown
        {
            get { return _onShown; }
            set { _onShown = value; HasOnShown = true; }
        }

        public bool HasOnShown { get; private set; }

        public string OnActivate
        {
            get { return _onActivate; }
            set { _onActivate = value; HasOnActivate = true; }
        }

        public bool HasOnActivate { get; private set; }

        public string OnDeactivate
        {
            get { return _onDeactivate; }
            set { _onDeactivate = value; HasOnDeactivate = true; }
        }

        public bool HasOnDeactivate { get; private set; }

        public bool HasAnySupplied
        {
            get
            {
                return HasOnEntry || HasOnExit || HasWhileShown || HasOnShown || HasOnActivate || HasOnDeactivate;
            }
        }

        public bool HasAnyNonEmpty
        {
            get
            {
                return !string.IsNullOrEmpty(_onEntry) || !string.IsNullOrEmpty(_onExit)
                    || !string.IsNullOrEmpty(_whileShown) || !string.IsNullOrEmpty(_onShown)
                    || !string.IsNullOrEmpty(_onActivate) || !string.IsNullOrEmpty(_onDeactivate);
            }
        }

        /// <summary>Value for a wire event name (<c>on_entry</c>, …), or null when unknown/unsupplied.</summary>
        public string ValueFor(string wireName)
        {
            switch ((wireName ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "on_entry": return _onEntry;
                case "on_exit": return _onExit;
                case "while_shown": return _whileShown;
                case "on_shown": return _onShown;
                case "on_activate": return _onActivate;
                case "on_deactivate": return _onDeactivate;
                default: return null;
            }
        }

        /// <summary>All six values in <c>PageEventsPutEx</c> declared order (null → <c>""</c>).</summary>
        public string[] OrderedValues()
        {
            return new[] { _onEntry ?? string.Empty, _onExit ?? string.Empty, _whileShown ?? string.Empty, _onShown ?? string.Empty, _onActivate ?? string.Empty, _onDeactivate ?? string.Empty };
        }
    }

    /// <summary>
    /// Merge-safe <c>set_page_properties</c> write spec (ADR-0021 §9). Only
    /// supplied members are written: appearance fields merge through
    /// <c>PageAppearanceGetEx</c> → <c>PageAppearanceSetEx</c>, metadata fields
    /// write individually, and <see cref="PageEvents"/> merges through
    /// <c>PageEventsGetEx</c> → <c>PageEventsPutEx</c>. String setters mark the
    /// field supplied so an explicit <c>""</c> clears it.
    /// </summary>
    public sealed class PagePropertiesSpec
    {
        private GraphicsColorValue _backgroundColor;
        private string _title;
        private string _description;
        private string _area;
        private string _scanTime;
        private string _logDevice;
        private string _previousPage;
        private string _nextPage;

        public GraphicsColorValue BackgroundColor
        {
            get { return _backgroundColor; }
            set { _backgroundColor = value; HasBackgroundColor = true; }
        }

        public bool HasBackgroundColor { get; private set; }

        public int? Width { get; set; }

        public int? Height { get; set; }

        public int? Resolution { get; set; }

        public bool? Titlebar { get; set; }

        public string Title
        {
            get { return _title; }
            set { _title = value; HasTitle = true; }
        }

        public bool HasTitle { get; private set; }

        public string Description
        {
            get { return _description; }
            set { _description = value; HasDescription = true; }
        }

        public bool HasDescription { get; private set; }

        /// <summary>Page area as canonical decimal string ("" clears); wire accepts int 1..255 or "".</summary>
        public string Area
        {
            get { return _area; }
            set { _area = value; HasArea = true; }
        }

        public bool HasArea { get; private set; }

        /// <summary>Page scan time as canonical decimal string ("" clears); wire accepts int 1..60000 or "".</summary>
        public string ScanTime
        {
            get { return _scanTime; }
            set { _scanTime = value; HasScanTime = true; }
        }

        public bool HasScanTime { get; private set; }

        public string LogDevice
        {
            get { return _logDevice; }
            set { _logDevice = value; HasLogDevice = true; }
        }

        public bool HasLogDevice { get; private set; }

        public string PreviousPage
        {
            get { return _previousPage; }
            set { _previousPage = value; HasPreviousPage = true; }
        }

        public bool HasPreviousPage { get; private set; }

        public string NextPage
        {
            get { return _nextPage; }
            set { _nextPage = value; HasNextPage = true; }
        }

        public bool HasNextPage { get; private set; }

        /// <summary><c>PageClusterName</c> value; the <see cref="ClusterName"/> alias shares this storage.</summary>
        public string Cluster
        {
            get { return _cluster; }
            set { _cluster = value; HasCluster = true; }
        }

        private string _cluster;

        /// <summary>Alias of <see cref="Cluster"/> matching the COM member name.</summary>
        public string ClusterName
        {
            get { return _cluster; }
            set { Cluster = value; }
        }

        public bool HasCluster { get; private set; }

        public bool? ClusterInherit { get; set; }

        // COM-member-named aliases delegating to the wire-named fields above.
        public string PageTitle { get { return Title; } set { Title = value; } }

        public string PageDescription { get { return Description; } set { Description = value; } }

        public string PageArea { get { return Area; } set { Area = value; } }

        public string PageScanTime { get { return ScanTime; } set { ScanTime = value; } }

        public string PageLogDevice { get { return LogDevice; } set { LogDevice = value; } }

        public string PagePrevious { get { return PreviousPage; } set { PreviousPage = value; } }

        public string PageNext { get { return NextPage; } set { NextPage = value; } }

        public bool? PageClusterInherit { get { return ClusterInherit; } set { ClusterInherit = value; } }

        public PageEventsProperties PageEvents { get; set; }

        /// <summary>True when any of background/width/height/titlebar/resolution was supplied (triggers GetEx merge).</summary>
        public bool HasAnyAppearance
        {
            get { return _backgroundColor != null || Width.HasValue || Height.HasValue || Titlebar.HasValue || Resolution.HasValue; }
        }

        public bool HasAny
        {
            get
            {
                return HasAnyAppearance || HasTitle || HasDescription || HasArea || HasScanTime
                    || HasLogDevice || HasPreviousPage || HasNextPage || HasCluster
                    || ClusterInherit.HasValue || PageEvents != null;
            }
        }
    }

    /// <summary>
    /// Page appearance/metadata/events read-back DTO returned by
    /// <c>IGraphicsBuilderBridge.ReadPageAppearance</c> (ADR-0021 §9). Null
    /// members mean the read was unavailable for that field.
    /// </summary>
    public sealed class PageAppearanceInfo
    {
        private string _cluster;
        private PageEventsProperties _pageEvents;

        public string ProjectName { get; set; }

        public string Style { get; set; }

        public string Template { get; set; }

        /// <summary>Resolution enum code 0..7 (0=Default, 1=VGA, 2=SVGA, 3=XGA, 4=SXGA, 5=User, 6=WUXGA, 7=HD1080).</summary>
        public int? Resolution { get; set; }

        public string ResolutionName
        {
            get { return PagePropertiesParser.NameForResolution(Resolution); }
        }

        public bool? Titlebar { get; set; }

        public int? Width { get; set; }

        public int? Height { get; set; }

        /// <summary>Direct-RGB background on colour (0x00RRGGBB) from <c>PageAppearanceGetEx</c>.</summary>
        public int? BackOn { get; set; }

        /// <summary>Direct-RGB background off/flash colour from <c>PageAppearanceGetEx</c>.</summary>
        public int? BackOff { get; set; }

        /// <summary>Structured TrueColor background decoded from <see cref="BackOn"/>/<see cref="BackOff"/>.</summary>
        public GraphicsColorValue BackgroundColor { get; set; }

        public string Title { get; set; }

        public string Description { get; set; }

        public string Area { get; set; }

        public string ScanTime { get; set; }

        public string LogDevice { get; set; }

        public string PreviousPage { get; set; }

        public string NextPage { get; set; }

        public string Cluster
        {
            get { return _cluster; }
            set { _cluster = value; }
        }

        /// <summary>Alias of <see cref="Cluster"/> matching the COM member name.</summary>
        public string ClusterName
        {
            get { return _cluster; }
            set { _cluster = value; }
        }

        public bool? ClusterInherit { get; set; }

        // COM-member-named aliases delegating to the wire-named fields above.
        public string PageTitle { get { return Title; } set { Title = value; } }

        public string PageDescription { get { return Description; } set { Description = value; } }

        public string PageArea { get { return Area; } set { Area = value; } }

        public string PageScanTime { get { return ScanTime; } set { ScanTime = value; } }

        public string PageLogDevice { get { return LogDevice; } set { LogDevice = value; } }

        public string PagePrevious { get { return PreviousPage; } set { PreviousPage = value; } }

        public string PageNext { get { return NextPage; } set { NextPage = value; } }

        public bool? PageClusterInherit { get { return ClusterInherit; } set { ClusterInherit = value; } }

        public int? PageWidth { get { return Width; } set { Width = value; } }

        public int? PageHeight { get { return Height; } set { Height = value; } }

        public PageEventsProperties PageEvents
        {
            get { return _pageEvents; }
            set { _pageEvents = value; }
        }

        /// <summary>Alias of <see cref="PageEvents"/>.</summary>
        public PageEventsProperties Events
        {
            get { return _pageEvents; }
            set { _pageEvents = value; }
        }
    }

    /// <summary>
    /// Parsers/normalizers for <c>set_page_properties</c> fields, affine bag
    /// values, and arrange bag values (ADR-0021 §§7–9). The mutation service
    /// uses <see cref="TryParse"/> for structured OpIssue reporting; the bridge
    /// uses the <c>TryParse*Bag</c> helpers for direct-DTO callers.
    /// </summary>
    public static class PagePropertiesParser
    {
        private static readonly string[] ResolutionNames =
        {
            "default", "vga", "svga", "xga", "sxga", "user", "wuxga", "hd1080"
        };

        public static string NameForResolution(int code)
        {
            return code >= 0 && code < ResolutionNames.Length ? ResolutionNames[code] : null;
        }

        public static string NameForResolution(int? code)
        {
            return code.HasValue ? NameForResolution(code.Value) : null;
        }

        public static bool TryParseResolution(object value, out int code, out string error)
        {
            code = 0;
            error = null;
            if (value == null)
            {
                error = "must not be null.";
                return false;
            }

            string text = value as string;
            if (text != null)
            {
                string trimmed = text.Trim().ToLowerInvariant();
                for (int i = 0; i < ResolutionNames.Length; i++)
                {
                    if (string.Equals(trimmed, ResolutionNames[i], StringComparison.Ordinal))
                    {
                        code = i;
                        return true;
                    }
                }

                int numeric;
                if (!TopologyToolArguments.TryToInt(text, out numeric) || numeric < 0 || numeric > 7)
                {
                    error = "must be an integer between 0 and 7 or one of: " + string.Join(", ", ResolutionNames) + ".";
                    return false;
                }

                code = numeric;
                return true;
            }

            int parsed;
            if (!TopologyToolArguments.TryToInt(value, out parsed) || parsed < 0 || parsed > 7)
            {
                error = "must be an integer between 0 and 7 or one of: " + string.Join(", ", ResolutionNames) + ".";
                return false;
            }

            code = parsed;
            return true;
        }

        /// <summary>
        /// Parse a <c>background_color</c> value. Only TrueColor is accepted
        /// (PageAppearanceSetEx takes direct RGB): "#RRGGBB" strings, the
        /// {color, flash_color} object, or an unambiguous integral RGB value
        /// &gt; 255. Legacy palette integers (0..255) are rejected because a
        /// palette index has no RGB equivalent for the page canvas.
        /// </summary>
        public static bool TryParseBackgroundColor(object value, out GraphicsColorValue color, out string error)
        {
            color = null;
            error = null;
            if (value == null)
            {
                error = "must not be null; pass a TrueColor \"#RRGGBB\" string or { color, flash_color } object.";
                return false;
            }

            long integral;
            if (TryParseIntegralValue(value, out integral))
            {
                if (integral < 0 || integral > 0xFFFFFF)
                {
                    error = "RGB integer " + integral.ToString(CultureInfo.InvariantCulture)
                        + " is out of range; background_color must be a TrueColor \"#RRGGBB\" string or { color, flash_color } object.";
                    return false;
                }

                if (integral <= 255)
                {
                    error = "legacy palette index " + integral.ToString(CultureInfo.InvariantCulture)
                        + " is not accepted for background_color: PageAppearanceSetEx takes direct RGB (0x00RRGGBB), "
                        + "so pass a TrueColor \"#RRGGBB\" string (e.g. \"#0F172A\") or a { color, flash_color } object.";
                    return false;
                }

                color = GraphicsColorValue.FromRgb((int)integral, (int)integral);
                return true;
            }

            string codecError;
            GraphicsColorValue parsed;
            if (!GraphicsColorCodec.TryParse(value, out parsed, out codecError))
            {
                error = codecError;
                return false;
            }

            if (parsed.IsPalette)
            {
                error = "legacy palette colours are not accepted for background_color: PageAppearanceSetEx takes "
                    + "direct RGB (0x00RRGGBB), so pass a TrueColor \"#RRGGBB\" string or a { color, flash_color } object.";
                return false;
            }

            color = parsed;
            return true;
        }

        /// <summary>
        /// Parse an <c>area</c> (1..255) or <c>scan_time</c> (1..60000) value:
        /// an int in range or <c>""</c> (also accepted as numeric strings),
        /// normalized to a canonical decimal string.
        /// </summary>
        public static bool TryParseBoundedDecimalOrEmpty(object value, int max, out string normalized, out string error)
        {
            normalized = null;
            error = null;
            if (value == null)
            {
                error = "must be an integer between 1 and " + max.ToString(CultureInfo.InvariantCulture) + " or \"\".";
                return false;
            }

            string text = value as string;
            if (text != null && string.IsNullOrWhiteSpace(text))
            {
                normalized = string.Empty;
                return true;
            }

            if (text != null) text = text.Trim();
            int parsed;
            bool ok = text != null
                ? int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)
                : TopologyToolArguments.TryToInt(value, out parsed);
            if (!ok || parsed < 1 || parsed > max)
            {
                error = "must be an integer between 1 and " + max.ToString(CultureInfo.InvariantCulture) + " or \"\".";
                return false;
            }

            normalized = parsed.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        public static bool TryParseBoolValue(object value, out bool result)
        {
            result = false;
            if (value is bool)
            {
                result = (bool)value;
                return true;
            }

            string text = value as string;
            return text != null && bool.TryParse(text.Trim(), out result);
        }

        /// <summary>
        /// Parse a <c>page_events</c> object. Each known key accepts a string
        /// or explicit null (clear); unknown keys and non-string values fail.
        /// </summary>
        public static bool TryParsePageEvents(object value, string prefix, out PageEventsProperties events, List<LayoutValidationIssue> issues)
        {
            events = null;
            if (value == null)
            {
                issues.Add(new LayoutValidationIssue(prefix, prefix + " must be an object with page-event fields."));
                return false;
            }

            Dictionary<string, object> dict = TopologyToolArguments.AsDictionary(value);
            if (dict == null)
            {
                issues.Add(new LayoutValidationIssue(prefix, prefix + " must be an object with page-event fields."));
                return false;
            }

            if (dict.Count == 0)
            {
                issues.Add(new LayoutValidationIssue(prefix,
                    prefix + " must contain at least one event field (on_entry, on_exit, while_shown, on_shown, on_activate, on_deactivate)."));
                return false;
            }

            var parsed = new PageEventsProperties();
            bool ok = true;
            foreach (KeyValuePair<string, object> pair in dict)
            {
                string key = (pair.Key ?? string.Empty).Trim().ToLowerInvariant();
                string field = prefix + "." + key;
                switch (key)
                {
                    case "on_entry":
                        if (!AssignEventValue(parsed, 0, pair.Value, field, issues)) ok = false;
                        break;
                    case "on_exit":
                        if (!AssignEventValue(parsed, 1, pair.Value, field, issues)) ok = false;
                        break;
                    case "while_shown":
                        if (!AssignEventValue(parsed, 2, pair.Value, field, issues)) ok = false;
                        break;
                    case "on_shown":
                        if (!AssignEventValue(parsed, 3, pair.Value, field, issues)) ok = false;
                        break;
                    case "on_activate":
                        if (!AssignEventValue(parsed, 4, pair.Value, field, issues)) ok = false;
                        break;
                    case "on_deactivate":
                        if (!AssignEventValue(parsed, 5, pair.Value, field, issues)) ok = false;
                        break;
                    default:
                        issues.Add(new LayoutValidationIssue(field,
                            prefix + " contains unknown event '" + pair.Key
                            + "'; allowed events are: on_entry, on_exit, while_shown, on_shown, on_activate, on_deactivate."));
                        ok = false;
                        break;
                }
            }

            events = parsed;
            return ok;
        }

        private static bool AssignEventValue(PageEventsProperties events, int slot, object value, string field, List<LayoutValidationIssue> issues)
        {
            if (value != null && !(value is string))
            {
                issues.Add(new LayoutValidationIssue(field, field + " must be a string or null (null clears the event)."));
                return false;
            }

            string text = value as string;
            switch (slot)
            {
                case 0: events.OnEntry = text; break;
                case 1: events.OnExit = text; break;
                case 2: events.WhileShown = text; break;
                case 3: events.OnShown = text; break;
                case 4: events.OnActivate = text; break;
                default: events.OnDeactivate = text; break;
            }

            return true;
        }

        /// <summary>
        /// Parse the top-level fields of a <c>set_page_properties</c> operation
        /// (the raw op dictionary, whose <c>kind</c> key is ignored). Unknown-key
        /// rejection is the caller's job (<c>RejectUnknownKeys</c>).
        /// </summary>
        public static bool TryParse(IReadOnlyDictionary<string, object> raw, string operationPrefix, out PagePropertiesSpec spec, List<LayoutValidationIssue> issues)
        {
            spec = new PagePropertiesSpec();
            string prefix = string.IsNullOrWhiteSpace(operationPrefix) ? "operations[]" : operationPrefix.Trim();
            bool ok = true;

            object value;
            if (HasField(raw, "background_color", out value))
            {
                GraphicsColorValue color; string error;
                if (TryParseBackgroundColor(value, out color, out error))
                {
                    spec.BackgroundColor = color;
                }
                else
                {
                    issues.Add(new LayoutValidationIssue("background_color", prefix + ".background_color " + error));
                    ok = false;
                }
            }

            int intValue;
            if (HasField(raw, "width", out value))
            {
                if (TopologyToolArguments.TryToInt(value, out intValue) && intValue >= 1 && intValue <= 32767)
                {
                    spec.Width = intValue;
                }
                else
                {
                    issues.Add(new LayoutValidationIssue("width", prefix + ".width must be an integer between 1 and 32767."));
                    ok = false;
                }
            }

            if (HasField(raw, "height", out value))
            {
                if (TopologyToolArguments.TryToInt(value, out intValue) && intValue >= 1 && intValue <= 32767)
                {
                    spec.Height = intValue;
                }
                else
                {
                    issues.Add(new LayoutValidationIssue("height", prefix + ".height must be an integer between 1 and 32767."));
                    ok = false;
                }
            }

            bool boolValue;
            if (HasField(raw, "titlebar", out value))
            {
                if (TryParseBoolValue(value, out boolValue))
                {
                    spec.Titlebar = boolValue;
                }
                else
                {
                    issues.Add(new LayoutValidationIssue("titlebar", prefix + ".titlebar must be a boolean."));
                    ok = false;
                }
            }

            if (HasField(raw, "resolution", out value))
            {
                int code; string error;
                if (TryParseResolution(value, out code, out error))
                {
                    spec.Resolution = code;
                }
                else
                {
                    issues.Add(new LayoutValidationIssue("resolution", prefix + ".resolution " + error));
                    ok = false;
                }
            }

            PagePropertiesSpec parsedSpec = spec;
            if (!AssignStringField(raw, "title", prefix, delegate(string v) { parsedSpec.Title = v; }, issues)) ok = false;
            if (!AssignStringField(raw, "description", prefix, delegate(string v) { parsedSpec.Description = v; }, issues)) ok = false;

            string normalized; string boundedError;
            if (HasField(raw, "area", out value))
            {
                if (TryParseBoundedDecimalOrEmpty(value, 255, out normalized, out boundedError))
                {
                    spec.Area = normalized;
                }
                else
                {
                    issues.Add(new LayoutValidationIssue("area", prefix + ".area " + boundedError));
                    ok = false;
                }
            }

            if (HasField(raw, "scan_time", out value))
            {
                if (TryParseBoundedDecimalOrEmpty(value, 60000, out normalized, out boundedError))
                {
                    spec.ScanTime = normalized;
                }
                else
                {
                    issues.Add(new LayoutValidationIssue("scan_time", prefix + ".scan_time " + boundedError));
                    ok = false;
                }
            }

            if (!AssignStringField(raw, "log_device", prefix, delegate(string v) { parsedSpec.LogDevice = v; }, issues)) ok = false;
            if (!AssignStringField(raw, "previous_page", prefix, delegate(string v) { parsedSpec.PreviousPage = v; }, issues)) ok = false;
            if (!AssignStringField(raw, "next_page", prefix, delegate(string v) { parsedSpec.NextPage = v; }, issues)) ok = false;
            if (!AssignStringField(raw, "cluster", prefix, delegate(string v) { parsedSpec.Cluster = v; }, issues)) ok = false;

            if (HasField(raw, "cluster_inherit", out value))
            {
                if (TryParseBoolValue(value, out boolValue))
                {
                    spec.ClusterInherit = boolValue;
                }
                else
                {
                    issues.Add(new LayoutValidationIssue("cluster_inherit", prefix + ".cluster_inherit must be a boolean."));
                    ok = false;
                }
            }

            if (HasField(raw, "page_events", out value))
            {
                PageEventsProperties events;
                if (TryParsePageEvents(value, prefix + ".page_events", out events, issues))
                {
                    spec.PageEvents = events;
                }
                else
                {
                    ok = false;
                }
            }

            if (ok && !spec.HasAny)
            {
                issues.Add(new LayoutValidationIssue("set_page_properties",
                    prefix + " requires at least one field (background_color, width, height, titlebar, resolution, title, description, area, scan_time, log_device, previous_page, next_page, cluster, cluster_inherit, page_events)."));
                ok = false;
            }

            return ok;
        }

        /// <summary>Bag-shaped variant for direct-DTO bridge callers (keys mirror the wire fields).</summary>
        public static bool TryParseBag(IReadOnlyDictionary<string, object> bag, out PagePropertiesSpec spec, out string error)
        {
            spec = null;
            error = null;
            if (bag == null || bag.Count == 0)
            {
                error = "set_page_properties requires at least one field.";
                return false;
            }

            var issues = new List<LayoutValidationIssue>();
            PagePropertiesSpec parsed;
            if (!TryParse(bag, "properties", out parsed, issues))
            {
                error = issues.Count > 0 ? issues[0].Message : "invalid page properties.";
                return false;
            }

            spec = parsed;
            return true;
        }

        /// <summary>Bag-shaped affine parse (<c>scale_x</c>/<c>scale_y</c>/<c>rotate_deg</c>) with range validation.</summary>
        public static bool TryParseAffineBag(IReadOnlyDictionary<string, object> bag, out AffineScaleProperties spec, out string error)
        {
            spec = null;
            error = null;
            if (bag == null) return false;

            var parsed = new AffineScaleProperties();
            object value;
            double number;
            string parseError;
            if (TryGetBagValue(bag, "scale_x", out value))
            {
                if (!AffineTransformMath.TryParseScaleValue(value, out number, out parseError))
                {
                    error = "Property 'scale_x' " + parseError;
                    return false;
                }

                parsed.ScaleX = number;
            }

            if (TryGetBagValue(bag, "scale_y", out value))
            {
                if (!AffineTransformMath.TryParseScaleValue(value, out number, out parseError))
                {
                    error = "Property 'scale_y' " + parseError;
                    return false;
                }

                parsed.ScaleY = number;
            }

            if (TryGetBagValue(bag, "rotate_deg", out value))
            {
                if (!AffineTransformMath.TryParseRotateValue(value, out number, out parseError))
                {
                    error = "Property 'rotate_deg' " + parseError;
                    return false;
                }

                parsed.RotateDeg = number;
            }

            if (!parsed.HasAny) return false;
            spec = parsed;
            return true;
        }

        /// <summary>Bag-shaped arrange parse with validation (lock:false rejected with the one-way message).</summary>
        public static bool TryParseArrangeBag(IReadOnlyDictionary<string, object> bag, out ArrangeObjectsSpec spec, out string error)
        {
            spec = null;
            error = null;
            if (bag == null) return false;

            var parsed = new ArrangeObjectsSpec();
            object value;
            if (TryGetBagValue(bag, "z_order", out value) && value != null)
            {
                string normalized;
                string text = value as string;
                if (text == null || !ArrangeObjectsSpec.TryNormalizeZOrder(text, out normalized))
                {
                    error = "Property 'z_order' must be one of: front, back, forward, backward.";
                    return false;
                }

                parsed.ZOrder = normalized;
            }

            int intValue;
            if (TryGetBagValue(bag, "rotate_90", out value) && value != null)
            {
                if (!TopologyToolArguments.TryToInt(value, out intValue) || intValue < 1 || intValue > 3)
                {
                    error = "Property 'rotate_90' must be an integer between 1 and 3.";
                    return false;
                }

                parsed.Rotate90 = intValue;
            }

            bool boolValue;
            if (TryGetBagValue(bag, "mirror_horizontal", out value) && value != null)
            {
                if (!TryParseBoolValue(value, out boolValue))
                {
                    error = "Property 'mirror_horizontal' must be a boolean.";
                    return false;
                }

                parsed.MirrorHorizontal = boolValue;
            }

            if (TryGetBagValue(bag, "mirror_vertical", out value) && value != null)
            {
                if (!TryParseBoolValue(value, out boolValue))
                {
                    error = "Property 'mirror_vertical' must be a boolean.";
                    return false;
                }

                parsed.MirrorVertical = boolValue;
            }

            if (TryGetBagValue(bag, "lock", out value) && value != null)
            {
                if (!TryParseBoolValue(value, out boolValue))
                {
                    error = "Property 'lock' must be a boolean.";
                    return false;
                }

                if (!boolValue)
                {
                    error = LayoutWarningMessages.LockFalseUnsupported;
                    return false;
                }

                parsed.Lock = boolValue;
            }

            if (!parsed.HasAnyAction)
            {
                error = "arrange_objects requires at least one action field (z_order, rotate_90, mirror_horizontal, mirror_vertical, lock).";
                return false;
            }

            spec = parsed;
            return true;
        }

        private static bool AssignStringField(IReadOnlyDictionary<string, object> raw, string field, string prefix, Action<string> assign, List<LayoutValidationIssue> issues)
        {
            object value;
            if (!HasField(raw, field, out value)) return true;
            string text = value as string;
            if (text == null)
            {
                issues.Add(new LayoutValidationIssue(field, prefix + "." + field + " must be a string."));
                return false;
            }

            assign(text);
            return true;
        }

        private static bool HasField(IReadOnlyDictionary<string, object> raw, string field, out object value)
        {
            return TryGetBagValue(raw, field, out value);
        }

        internal static bool TryGetBagValue(IReadOnlyDictionary<string, object> bag, string key, out object value)
        {
            value = null;
            if (bag == null) return false;
            foreach (KeyValuePair<string, object> pair in bag)
            {
                if (string.Equals((pair.Key ?? string.Empty).Trim(), key, StringComparison.OrdinalIgnoreCase))
                {
                    value = pair.Value;
                    return true;
                }
            }

            return false;
        }

        private static bool TryParseIntegralValue(object value, out long result)
        {
            result = 0;
            if (value is int) { result = (int)value; return true; }
            if (value is long) { result = (long)value; return true; }
            if (value is short) { result = (short)value; return true; }
            if (value is byte) { result = (byte)value; return true; }
            if (value is uint) { result = (uint)value; return true; }
            if (value is double)
            {
                double d = (double)value;
                if (double.IsNaN(d) || double.IsInfinity(d) || d != Math.Truncate(d)) return false;
                result = (long)d;
                return true;
            }

            if (value is float)
            {
                float f = (float)value;
                if (float.IsNaN(f) || float.IsInfinity(f) || f != Math.Truncate(f)) return false;
                result = (long)f;
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Pure merge logic for merge-safe page updates (ADR-0021 §9): supplied
    /// fields win, everything else (linked style/template, resolution,
    /// unrelated events, …) is preserved byte-for-byte from the GetEx read.
    /// </summary>
    public static class PageAppearanceMerger
    {
        public static PageAppearanceInfo MergeAppearance(PageAppearanceInfo current, PagePropertiesSpec spec)
        {
            var merged = new PageAppearanceInfo();
            if (current != null)
            {
                merged.ProjectName = current.ProjectName;
                merged.Style = current.Style;
                merged.Template = current.Template;
                merged.Resolution = current.Resolution;
                merged.Titlebar = current.Titlebar;
                merged.Width = current.Width;
                merged.Height = current.Height;
                merged.BackOn = current.BackOn;
                merged.BackOff = current.BackOff;
                merged.BackgroundColor = current.BackgroundColor;
                merged.Title = current.Title;
                merged.Description = current.Description;
                merged.Area = current.Area;
                merged.ScanTime = current.ScanTime;
                merged.LogDevice = current.LogDevice;
                merged.PreviousPage = current.PreviousPage;
                merged.NextPage = current.NextPage;
                merged.Cluster = current.Cluster;
                merged.ClusterInherit = current.ClusterInherit;
                merged.PageEvents = current.PageEvents;
            }

            if (spec != null)
            {
                if (spec.BackgroundColor != null)
                {
                    merged.BackgroundColor = spec.BackgroundColor;
                    merged.BackOn = spec.BackgroundColor.OnRgb;
                    merged.BackOff = spec.BackgroundColor.OffRgb;
                }

                if (spec.Width.HasValue) merged.Width = spec.Width;
                if (spec.Height.HasValue) merged.Height = spec.Height;
                if (spec.Titlebar.HasValue) merged.Titlebar = spec.Titlebar;
                if (spec.Resolution.HasValue) merged.Resolution = spec.Resolution;
            }

            if (merged.BackgroundColor == null && merged.BackOn.HasValue)
            {
                merged.BackgroundColor = GraphicsColorValue.FromRgb(
                    merged.BackOn.Value, merged.BackOff ?? merged.BackOn.Value);
            }

            return merged;
        }

        public static PageEventsProperties MergeEvents(PageEventsProperties current, PageEventsProperties supplied)
        {
            var merged = new PageEventsProperties
            {
                OnEntry = Pick(current != null ? current.OnEntry : null, supplied, 0),
                OnExit = Pick(current != null ? current.OnExit : null, supplied, 1),
                WhileShown = Pick(current != null ? current.WhileShown : null, supplied, 2),
                OnShown = Pick(current != null ? current.OnShown : null, supplied, 3),
                OnActivate = Pick(current != null ? current.OnActivate : null, supplied, 4),
                OnDeactivate = Pick(current != null ? current.OnDeactivate : null, supplied, 5)
            };
            return merged;
        }

        private static string Pick(string currentValue, PageEventsProperties supplied, int slot)
        {
            if (supplied == null) return currentValue ?? string.Empty;
            bool suppliedFlag;
            string suppliedValue;
            switch (slot)
            {
                case 0: suppliedFlag = supplied.HasOnEntry; suppliedValue = supplied.OnEntry; break;
                case 1: suppliedFlag = supplied.HasOnExit; suppliedValue = supplied.OnExit; break;
                case 2: suppliedFlag = supplied.HasWhileShown; suppliedValue = supplied.WhileShown; break;
                case 3: suppliedFlag = supplied.HasOnShown; suppliedValue = supplied.OnShown; break;
                case 4: suppliedFlag = supplied.HasOnActivate; suppliedValue = supplied.OnActivate; break;
                default: suppliedFlag = supplied.HasOnDeactivate; suppliedValue = supplied.OnDeactivate; break;
            }

            return suppliedFlag ? (suppliedValue ?? string.Empty) : (currentValue ?? string.Empty);
        }
    }

    /// <summary>
    /// Compact additive <c>page_appearance</c> wire mapping for
    /// <c>inspect_graphics_page</c> (ADR-0021 §9): TrueColor background hex
    /// (+ flash hex when flashing), dimensions/resolution/titlebar/style/
    /// template, non-empty metadata, and non-empty page events only.
    /// </summary>
    public static class PageAppearanceWire
    {
        public static Dictionary<string, object> ToDictionary(PageAppearanceInfo info)
        {
            if (info == null) return null;
            var entry = new Dictionary<string, object>();

            GraphicsColorValue background = info.BackgroundColor;
            if (background == null && info.BackOn.HasValue)
            {
                background = GraphicsColorValue.FromRgb(info.BackOn.Value, info.BackOff ?? info.BackOn.Value);
            }

            if (background != null && !background.IsPalette)
            {
                entry["background_color"] = background.Hex;
                entry["background_color_hex"] = background.Hex;
                if (background.IsFlashing)
                {
                    entry["background_flash_color_hex"] = background.FlashHex;
                    entry["background_flash_color"] = background.FlashHex;
                    entry["flash_color"] = background.FlashHex;
                }
            }

            if (info.Width.HasValue) entry["width"] = info.Width.Value;
            if (info.Height.HasValue) entry["height"] = info.Height.Value;
            if (info.Resolution.HasValue)
            {
                entry["resolution"] = info.Resolution.Value;
                entry["resolution_code"] = info.Resolution.Value;
                string name = PagePropertiesParser.NameForResolution(info.Resolution);
                if (name != null) entry["resolution_name"] = name;
            }

            if (info.Titlebar.HasValue) entry["titlebar"] = info.Titlebar.Value;
            if (!string.IsNullOrEmpty(info.Style)) entry["style"] = info.Style;
            if (!string.IsNullOrEmpty(info.Template)) entry["template"] = info.Template;

            AddIfNonEmpty(entry, "title", info.Title);
            AddIfNonEmpty(entry, "description", info.Description);
            AddIfNonEmpty(entry, "area", info.Area);
            AddIfNonEmpty(entry, "scan_time", info.ScanTime);
            AddIfNonEmpty(entry, "log_device", info.LogDevice);
            AddIfNonEmpty(entry, "previous_page", info.PreviousPage);
            AddIfNonEmpty(entry, "next_page", info.NextPage);
            AddIfNonEmpty(entry, "cluster", info.Cluster);
            if (info.ClusterInherit.HasValue) entry["cluster_inherit"] = info.ClusterInherit.Value;

            PageEventsProperties events = info.PageEvents;
            if (events != null && events.HasAnyNonEmpty)
            {
                var eventEntry = new Dictionary<string, object>();
                AddIfNonEmpty(eventEntry, "on_entry", events.OnEntry);
                AddIfNonEmpty(eventEntry, "on_exit", events.OnExit);
                AddIfNonEmpty(eventEntry, "while_shown", events.WhileShown);
                AddIfNonEmpty(eventEntry, "on_shown", events.OnShown);
                AddIfNonEmpty(eventEntry, "on_activate", events.OnActivate);
                AddIfNonEmpty(eventEntry, "on_deactivate", events.OnDeactivate);
                if (eventEntry.Count > 0) entry["page_events"] = eventEntry;
            }

            return entry;
        }

        private static void AddIfNonEmpty(Dictionary<string, object> entry, string key, string value)
        {
            if (!string.IsNullOrEmpty(value)) entry[key] = value;
        }
    }
}
