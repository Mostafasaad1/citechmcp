using System;
using System.Collections.Generic;
using System.Globalization;
using CitechMcp.Core.Tools;

namespace CitechMcp.Core.Graphics
{
    /// <summary>
    /// Locked <c>PropertiesTransformationPut.nAction</c> codes (ticket #47,
    /// ADR-0020 Phase-0 Addendum §1): 0=MovementHorizontal,
    /// 1=MovementVertical, 2=MovementRotational (rotation),
    /// 3=ScalingHorizontal, 4=ScalingVertical, 5=SliderHorizontal,
    /// 6=SliderVertical, 7=SliderRotational. Action 8 fails live.
    /// </summary>
    public static class TransformationActions
    {
        public const int MovementHorizontal = 0;
        public const int MovementVertical = 1;
        public const int MovementRotational = 2;
        public const int ScalingHorizontal = 3;
        public const int ScalingVertical = 4;
        public const int SliderHorizontal = 5;
        public const int SliderVertical = 6;
        public const int SliderRotational = 7;
    }

    /// <summary>Locked <c>PropertiesInputTouchPut.nAction</c> codes (ADR-0020 §1): 0=Up, 1=Down, 2=Repeat.</summary>
    public static class TouchActions
    {
        public const int Up = 0;
        public const int Down = 1;
        public const int Repeat = 2;
    }

    /// <summary>Locked <c>PropertiesAccessDisablePut.nDisableStyle</c> codes (ADR-0020 §1): 0=Embossed, 1=Grayed, 2=Hidden.</summary>
    public static class AccessDisableStyles
    {
        public const int Embossed = 0;
        public const int Grayed = 1;
        public const int Hidden = 2;

        public static bool TryParseStyle(string style, out int code)
        {
            code = Embossed;
            if (string.IsNullOrWhiteSpace(style)) return false;
            switch (style.Trim().ToLowerInvariant())
            {
                case "embossed": code = Embossed; return true;
                case "grayed": code = Grayed; return true;
                case "hidden": code = Hidden; return true;
                default: return false;
            }
        }

        public static string StyleName(int code)
        {
            switch (code)
            {
                case Grayed: return "grayed";
                case Hidden: return "hidden";
                case Embossed: return "embossed";
                default: return null;
            }
        }

        public static int CodeForStyle(string style)
        {
            int code;
            return TryParseStyle(style, out code) ? code : Embossed;
        }
    }

    /// <summary>
    /// One transformation axis (ticket #47). Shared shape for movement,
    /// scaling, rotation, and slider axes: Citect stores every axis through
    /// the single <c>PropertiesTransformationPut</c> member, so the wire
    /// field that feeds the COM <c>bRangeOrUpdate</c> argument is
    /// <c>range_enabled</c> for movement/scaling/rotation and
    /// <c>continuous_update</c> for sliders (both land in
    /// <see cref="RangeEnabled"/>/<see cref="ContinuousUpdate"/> here and are
    /// read back under the category-appropriate wire name). Centre fields
    /// are authorised only via this spec's centre parameters (ADR-0020 §5:
    /// never <c>PropertiesTransCentreOffsetExpressPut</c> with non-zero
    /// values). Nullable members mean "not supplied" on write and
    /// "not read" on inspect.
    /// </summary>
    public sealed class TransformationAxisSpec
    {
        public string Expression { get; set; }

        /// <summary><c>bRangeOrUpdate</c> for movement/scaling/rotation axes (<c>range_enabled</c>).</summary>
        public bool? RangeEnabled { get; set; }

        /// <summary><c>bRangeOrUpdate</c> for slider axes (<c>continuous_update</c>).</summary>
        public bool? ContinuousUpdate { get; set; }

        public double? RangeMin { get; set; }

        public double? RangeMax { get; set; }

        public int? OffsetMin { get; set; }

        public int? OffsetMax { get; set; }

        public bool? CustomCentre { get; set; }

        public int? CentreOffsetRight { get; set; }

        public int? CentreOffsetDown { get; set; }

        /// <summary>Effective COM <c>bRangeOrUpdate</c> value (slider flag wins, then range flag, else false).</summary>
        public bool EffectiveRangeOrUpdate
        {
            get { return ContinuousUpdate ?? RangeEnabled ?? false; }
        }
    }

    /// <summary><c>movement</c> block (actions 0/1); a null axis plus its Cleared flag means explicit per-axis clear.</summary>
    public sealed class MovementAnimationSpec
    {
        public TransformationAxisSpec Horizontal { get; set; }

        public TransformationAxisSpec Vertical { get; set; }

        public bool HorizontalCleared { get; set; }

        public bool VerticalCleared { get; set; }
    }

    /// <summary><c>scaling</c> block (actions 3/4, centre-capable axes), with per-axis clear flags.</summary>
    public sealed class ScalingAnimationSpec
    {
        public TransformationAxisSpec Horizontal { get; set; }

        public TransformationAxisSpec Vertical { get; set; }

        public bool HorizontalCleared { get; set; }

        public bool VerticalCleared { get; set; }
    }

    /// <summary><c>slider</c> block (actions 5/6/7; only rotational is centre-capable), with per-axis clear flags.</summary>
    public sealed class SliderAnimationSpec
    {
        public TransformationAxisSpec Horizontal { get; set; }

        public TransformationAxisSpec Vertical { get; set; }

        public TransformationAxisSpec Rotational { get; set; }

        public bool HorizontalCleared { get; set; }

        public bool VerticalCleared { get; set; }

        public bool RotationalCleared { get; set; }
    }

    /// <summary>One multi-action touch binding (<c>down</c>/<c>up</c>/<c>repeat</c>).</summary>
    public sealed class TouchActionSpec
    {
        public string Expression { get; set; }

        public string LogMessage { get; set; }

        /// <summary>Validated 1..32000 when supplied; COM always reads back 0 (ADR-0020 §1), so inspect omits 0.</summary>
        public int? RepeatRate { get; set; }

        public int EffectiveRepeatRate
        {
            get { return RepeatRate ?? 1000; }
        }
    }

    /// <summary><c>touch</c> block (actions Down=1, Up=0, Repeat=2), with per-action clear flags.</summary>
    public sealed class MultiTouchSpec
    {
        public TouchActionSpec Down { get; set; }

        public TouchActionSpec Up { get; set; }

        public TouchActionSpec Repeat { get; set; }

        public bool DownCleared { get; set; }

        public bool UpCleared { get; set; }

        public bool RepeatCleared { get; set; }

        public bool HasAnyExpression
        {
            get
            {
                return HasExpression(Down) || HasExpression(Up) || HasExpression(Repeat);
            }
        }

        private static bool HasExpression(TouchActionSpec action)
        {
            return action != null && !string.IsNullOrEmpty(action.Expression);
        }
    }

    /// <summary>Conditional-disable block inside <c>access</c> (<c>PropertiesAccessDisablePut</c>).</summary>
    public sealed class AccessDisableSpec
    {
        public string Expression { get; set; }

        public bool? InsufficientPrivilege { get; set; }

        /// <summary>Normalized style name: <c>embossed</c> (0), <c>grayed</c> (1), or <c>hidden</c> (2).</summary>
        public string Style { get; set; }
    }

    /// <summary>
    /// <c>access</c> block (ticket #47): general metadata via
    /// <c>PropertiesAccessGeneralPutEx</c> (six BSTR args) plus optional
    /// conditional disable. On write, a general field set to null means
    /// "not supplied" (only call PutEx when at least one general field is
    /// supplied; missing fields pass <c>""</c>); <see cref="DisableCleared"/>
    /// records an explicit <c>disable: null</c>.
    /// </summary>
    public sealed class AccessSpec
    {
        public string Name { get; set; }

        public string Description { get; set; }

        public string Tooltip { get; set; }

        /// <summary>Area as the Ex string form (an integer input is normalized to its invariant string).</summary>
        public string Area { get; set; }

        /// <summary>Privilege as the Ex string form (an integer input is normalized to its invariant string).</summary>
        public string Privilege { get; set; }

        public string LogDevice { get; set; }

        public AccessDisableSpec Disable { get; set; }

        public bool DisableCleared { get; set; }

        public bool HasGeneralFields
        {
            get
            {
                return Name != null || Description != null || Tooltip != null
                    || Area != null || Privilege != null || LogDevice != null;
            }
        }

        public bool HasDisable
        {
            get { return Disable != null || DisableCleared; }
        }
    }

    /// <summary>
    /// Wire parsers/validators for the #47 <c>set_properties</c> blocks
    /// (movement, scaling, rotation, slider, touch, access). Pure offline
    /// validation (Int16 bounds, non-empty expressions, repeat-rate range,
    /// disable-style allow-list, unknown-key rejection) so the mutation
    /// service can fail fast with zero Builder calls. Explicit nested
    /// <c>null</c> axes/actions record per-entry clear flags; a top-level
    /// explicit <c>null</c> block is handled by the service's
    /// ClearedProperties tracking before these parsers run.
    /// </summary>
    public static class TransformTouchAccessParser
    {
        private const int Int16Min = -32768;
        private const int Int16Max = 32767;

        public static bool TryParseMovement(object value, out MovementAnimationSpec spec, out string error)
        {
            spec = null;
            error = null;
            Dictionary<string, object> dict = TopologyToolArguments.AsDictionary(value);
            if (dict == null)
            {
                error = "movement must be an object with 'horizontal' and/or 'vertical' axes (or null to clear both).";
                return false;
            }

            var result = new MovementAnimationSpec();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, object> pair in dict)
            {
                string key = (pair.Key ?? string.Empty).Trim().ToLowerInvariant();
                if (key != "horizontal" && key != "vertical")
                {
                    error = "movement contains unknown key '" + pair.Key + "'; allowed keys are: horizontal, vertical.";
                    return false;
                }

                if (!seen.Add(key))
                {
                    error = "movement supplies '" + key + "' more than once.";
                    return false;
                }

                if (pair.Value == null)
                {
                    if (key == "horizontal") result.HorizontalCleared = true;
                    else result.VerticalCleared = true;
                    continue;
                }

                TransformationAxisSpec axis;
                string axisError;
                if (!TryParseAxis(pair.Value, "movement." + key, allowCentre: false, sliderStyle: false, out axis, out axisError))
                {
                    error = axisError;
                    return false;
                }

                if (key == "horizontal") result.Horizontal = axis;
                else result.Vertical = axis;
            }

            if (seen.Count == 0)
            {
                error = "movement requires at least one of 'horizontal' or 'vertical'.";
                return false;
            }

            spec = result;
            return true;
        }

        public static bool TryParseScaling(object value, out ScalingAnimationSpec spec, out string error)
        {
            spec = null;
            error = null;
            Dictionary<string, object> dict = TopologyToolArguments.AsDictionary(value);
            if (dict == null)
            {
                error = "scaling must be an object with 'horizontal' and/or 'vertical' axes (or null to clear both).";
                return false;
            }

            var result = new ScalingAnimationSpec();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, object> pair in dict)
            {
                string key = (pair.Key ?? string.Empty).Trim().ToLowerInvariant();
                if (key != "horizontal" && key != "vertical")
                {
                    error = "scaling contains unknown key '" + pair.Key + "'; allowed keys are: horizontal, vertical.";
                    return false;
                }

                if (!seen.Add(key))
                {
                    error = "scaling supplies '" + key + "' more than once.";
                    return false;
                }

                if (pair.Value == null)
                {
                    if (key == "horizontal") result.HorizontalCleared = true;
                    else result.VerticalCleared = true;
                    continue;
                }

                TransformationAxisSpec axis;
                string axisError;
                if (!TryParseAxis(pair.Value, "scaling." + key, allowCentre: true, sliderStyle: false, out axis, out axisError))
                {
                    error = axisError;
                    return false;
                }

                if (key == "horizontal") result.Horizontal = axis;
                else result.Vertical = axis;
            }

            if (seen.Count == 0)
            {
                error = "scaling requires at least one of 'horizontal' or 'vertical'.";
                return false;
            }

            spec = result;
            return true;
        }

        public static bool TryParseRotation(object value, out TransformationAxisSpec spec, out string error)
        {
            spec = null;
            error = null;
            return TryParseAxis(value, "rotation", allowCentre: true, sliderStyle: false, out spec, out error);
        }

        public static bool TryParseSlider(object value, out SliderAnimationSpec spec, out string error)
        {
            spec = null;
            error = null;
            Dictionary<string, object> dict = TopologyToolArguments.AsDictionary(value);
            if (dict == null)
            {
                error = "slider must be an object with 'horizontal', 'vertical', and/or 'rotational' axes (or null to clear all).";
                return false;
            }

            var result = new SliderAnimationSpec();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, object> pair in dict)
            {
                string key = (pair.Key ?? string.Empty).Trim().ToLowerInvariant();
                if (key != "horizontal" && key != "vertical" && key != "rotational")
                {
                    error = "slider contains unknown key '" + pair.Key + "'; allowed keys are: horizontal, vertical, rotational.";
                    return false;
                }

                if (!seen.Add(key))
                {
                    error = "slider supplies '" + key + "' more than once.";
                    return false;
                }

                if (pair.Value == null)
                {
                    if (key == "horizontal") result.HorizontalCleared = true;
                    else if (key == "vertical") result.VerticalCleared = true;
                    else result.RotationalCleared = true;
                    continue;
                }

                TransformationAxisSpec axis;
                string axisError;
                bool allowCentre = key == "rotational";
                if (!TryParseAxis(pair.Value, "slider." + key, allowCentre, sliderStyle: true, out axis, out axisError))
                {
                    error = axisError;
                    return false;
                }

                if (key == "horizontal") result.Horizontal = axis;
                else if (key == "vertical") result.Vertical = axis;
                else result.Rotational = axis;
            }

            if (seen.Count == 0)
            {
                error = "slider requires at least one of 'horizontal', 'vertical', or 'rotational'.";
                return false;
            }

            spec = result;
            return true;
        }

        public static bool TryParseTouch(object value, out MultiTouchSpec spec, out string error)
        {
            spec = null;
            error = null;
            Dictionary<string, object> dict = TopologyToolArguments.AsDictionary(value);
            if (dict == null)
            {
                error = "touch must be an object with 'down', 'up', and/or 'repeat' actions (or null to clear all).";
                return false;
            }

            var result = new MultiTouchSpec();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, object> pair in dict)
            {
                string key = (pair.Key ?? string.Empty).Trim().ToLowerInvariant();
                if (key != "down" && key != "up" && key != "repeat")
                {
                    error = "touch contains unknown key '" + pair.Key + "'; allowed keys are: down, up, repeat.";
                    return false;
                }

                if (!seen.Add(key))
                {
                    error = "touch supplies '" + key + "' more than once.";
                    return false;
                }

                if (pair.Value == null)
                {
                    if (key == "down") result.DownCleared = true;
                    else if (key == "up") result.UpCleared = true;
                    else result.RepeatCleared = true;
                    continue;
                }

                TouchActionSpec action;
                string actionError;
                if (!TryParseTouchAction(pair.Value, "touch." + key, out action, out actionError))
                {
                    error = actionError;
                    return false;
                }

                if (key == "down") result.Down = action;
                else if (key == "up") result.Up = action;
                else result.Repeat = action;
            }

            if (seen.Count == 0)
            {
                error = "touch requires at least one of 'down', 'up', or 'repeat'.";
                return false;
            }

            spec = result;
            return true;
        }

        public static bool TryParseAccess(object value, out AccessSpec spec, out string error)
        {
            spec = null;
            error = null;
            Dictionary<string, object> dict = TopologyToolArguments.AsDictionary(value);
            if (dict == null)
            {
                error = "access must be an object with general fields and/or 'disable' (or null to clear both).";
                return false;
            }

            var result = new AccessSpec();
            foreach (KeyValuePair<string, object> pair in dict)
            {
                string key = (pair.Key ?? string.Empty).Trim().ToLowerInvariant();
                switch (key)
                {
                    case "name":
                    case "description":
                    case "tooltip":
                    case "log_device":
                        string text = pair.Value as string;
                        if (text == null && pair.Value != null)
                        {
                            error = "access." + key + " must be a string.";
                            return false;
                        }

                        // Explicit null on an optional general field clears it to "".
                        string fieldValue = text ?? string.Empty;
                        if (key == "name") result.Name = fieldValue;
                        else if (key == "description") result.Description = fieldValue;
                        else if (key == "tooltip") result.Tooltip = fieldValue;
                        else result.LogDevice = fieldValue;
                        break;

                    case "area":
                    case "privilege":
                        string areaText;
                        if (!TryParseAreaPrivilege(pair.Value, "access." + key, out areaText, out error))
                        {
                            return false;
                        }

                        if (key == "area") result.Area = areaText;
                        else result.Privilege = areaText;
                        break;

                    case "disable":
                        if (pair.Value == null)
                        {
                            result.DisableCleared = true;
                            break;
                        }

                        AccessDisableSpec disable;
                        string disableError;
                        if (!TryParseDisable(pair.Value, out disable, out disableError))
                        {
                            error = disableError;
                            return false;
                        }

                        result.Disable = disable;
                        break;

                    default:
                        error = "access contains unknown key '" + pair.Key
                            + "'; allowed keys are: name, description, tooltip, area, privilege, log_device, disable.";
                        return false;
                }
            }

            if (!result.HasGeneralFields && !result.HasDisable)
            {
                error = "access requires at least one general field or a 'disable' block.";
                return false;
            }

            spec = result;
            return true;
        }

        // ---- normalized wire mirrors (stored in the mutation Properties bag) ----

        public static Dictionary<string, object> MovementToWire(MovementAnimationSpec spec)
        {
            var wire = new Dictionary<string, object>();
            if (spec == null) return wire;
            if (spec.Horizontal != null) wire["horizontal"] = AxisToWire(spec.Horizontal, allowCentre: false, sliderStyle: false);
            else if (spec.HorizontalCleared) wire["horizontal"] = null;
            if (spec.Vertical != null) wire["vertical"] = AxisToWire(spec.Vertical, allowCentre: false, sliderStyle: false);
            else if (spec.VerticalCleared) wire["vertical"] = null;
            return wire;
        }

        public static Dictionary<string, object> ScalingToWire(ScalingAnimationSpec spec)
        {
            var wire = new Dictionary<string, object>();
            if (spec == null) return wire;
            if (spec.Horizontal != null) wire["horizontal"] = AxisToWire(spec.Horizontal, allowCentre: true, sliderStyle: false);
            else if (spec.HorizontalCleared) wire["horizontal"] = null;
            if (spec.Vertical != null) wire["vertical"] = AxisToWire(spec.Vertical, allowCentre: true, sliderStyle: false);
            else if (spec.VerticalCleared) wire["vertical"] = null;
            return wire;
        }

        public static Dictionary<string, object> RotationToWire(TransformationAxisSpec spec)
        {
            return AxisToWire(spec, allowCentre: true, sliderStyle: false);
        }

        public static Dictionary<string, object> SliderToWire(SliderAnimationSpec spec)
        {
            var wire = new Dictionary<string, object>();
            if (spec == null) return wire;
            if (spec.Horizontal != null) wire["horizontal"] = AxisToWire(spec.Horizontal, allowCentre: false, sliderStyle: true);
            else if (spec.HorizontalCleared) wire["horizontal"] = null;
            if (spec.Vertical != null) wire["vertical"] = AxisToWire(spec.Vertical, allowCentre: false, sliderStyle: true);
            else if (spec.VerticalCleared) wire["vertical"] = null;
            if (spec.Rotational != null) wire["rotational"] = AxisToWire(spec.Rotational, allowCentre: true, sliderStyle: true);
            else if (spec.RotationalCleared) wire["rotational"] = null;
            return wire;
        }

        public static Dictionary<string, object> TouchToWire(MultiTouchSpec spec)
        {
            var wire = new Dictionary<string, object>();
            if (spec == null) return wire;
            if (spec.Down != null) wire["down"] = TouchActionToWire(spec.Down);
            else if (spec.DownCleared) wire["down"] = null;
            if (spec.Up != null) wire["up"] = TouchActionToWire(spec.Up);
            else if (spec.UpCleared) wire["up"] = null;
            if (spec.Repeat != null) wire["repeat"] = TouchActionToWire(spec.Repeat);
            else if (spec.RepeatCleared) wire["repeat"] = null;
            return wire;
        }

        public static Dictionary<string, object> AccessToWire(AccessSpec spec)
        {
            var wire = new Dictionary<string, object>();
            if (spec == null) return wire;
            if (spec.Name != null) wire["name"] = spec.Name;
            if (spec.Description != null) wire["description"] = spec.Description;
            if (spec.Tooltip != null) wire["tooltip"] = spec.Tooltip;
            if (spec.Area != null) wire["area"] = spec.Area;
            if (spec.Privilege != null) wire["privilege"] = spec.Privilege;
            if (spec.LogDevice != null) wire["log_device"] = spec.LogDevice;
            if (spec.Disable != null)
            {
                var disable = new Dictionary<string, object>();
                if (spec.Disable.Expression != null) disable["expression"] = spec.Disable.Expression;
                if (spec.Disable.InsufficientPrivilege.HasValue) disable["insufficient_privilege"] = spec.Disable.InsufficientPrivilege.Value;
                if (spec.Disable.Style != null) disable["style"] = spec.Disable.Style;
                wire["disable"] = disable;
            }
            else if (spec.DisableCleared)
            {
                wire["disable"] = null;
            }

            return wire;
        }

        // ---- internals ----

        private static Dictionary<string, object> AxisToWire(TransformationAxisSpec axis, bool allowCentre, bool sliderStyle)
        {
            var wire = new Dictionary<string, object>();
            if (axis == null) return wire;
            if (axis.Expression != null) wire["expression"] = axis.Expression;
            if (sliderStyle)
            {
                if (axis.ContinuousUpdate.HasValue) wire["continuous_update"] = axis.ContinuousUpdate.Value;
            }
            else if (axis.RangeEnabled.HasValue)
            {
                wire["range_enabled"] = axis.RangeEnabled.Value;
            }

            if (axis.RangeMin.HasValue) wire["range_min"] = axis.RangeMin.Value;
            if (axis.RangeMax.HasValue) wire["range_max"] = axis.RangeMax.Value;
            if (axis.OffsetMin.HasValue) wire["offset_min"] = axis.OffsetMin.Value;
            if (axis.OffsetMax.HasValue) wire["offset_max"] = axis.OffsetMax.Value;
            if (allowCentre)
            {
                if (axis.CustomCentre.HasValue) wire["custom_centre"] = axis.CustomCentre.Value;
                if (axis.CentreOffsetRight.HasValue) wire["centre_offset_right"] = axis.CentreOffsetRight.Value;
                if (axis.CentreOffsetDown.HasValue) wire["centre_offset_down"] = axis.CentreOffsetDown.Value;
            }

            return wire;
        }

        private static Dictionary<string, object> TouchActionToWire(TouchActionSpec action)
        {
            var wire = new Dictionary<string, object>();
            if (action == null) return wire;
            if (action.Expression != null) wire["expression"] = action.Expression;
            if (action.LogMessage != null) wire["log_message"] = action.LogMessage;
            if (action.RepeatRate.HasValue) wire["repeat_rate"] = action.RepeatRate.Value;
            return wire;
        }

        private static bool TryParseAxis(object value, string path, bool allowCentre, bool sliderStyle,
            out TransformationAxisSpec spec, out string error)
        {
            spec = null;
            error = null;
            Dictionary<string, object> dict = TopologyToolArguments.AsDictionary(value);
            if (dict == null)
            {
                error = path + " must be an object with a non-empty 'expression'.";
                return false;
            }

            var result = new TransformationAxisSpec();
            bool hasExpression = false;
            foreach (KeyValuePair<string, object> pair in dict)
            {
                string key = (pair.Key ?? string.Empty).Trim().ToLowerInvariant();
                switch (key)
                {
                    case "expression":
                        string expression = pair.Value as string;
                        if (string.IsNullOrWhiteSpace(expression))
                        {
                            error = path + ".expression must be a non-empty string.";
                            return false;
                        }

                        result.Expression = expression;
                        hasExpression = true;
                        break;

                    case "range_enabled":
                        if (sliderStyle)
                        {
                            error = path + " uses 'continuous_update' (mapped to bRangeOrUpdate), not 'range_enabled'.";
                            return false;
                        }

                        bool rangeEnabled = false;
                        if (pair.Value != null && !TryParseBool(pair.Value, out rangeEnabled))
                        {
                            error = path + ".range_enabled must be a boolean.";
                            return false;
                        }

                        if (pair.Value != null) result.RangeEnabled = rangeEnabled;
                        break;

                    case "continuous_update":
                        if (!sliderStyle)
                        {
                            error = path + " uses 'range_enabled', not 'continuous_update' (that slider flag maps to bRangeOrUpdate).";
                            return false;
                        }

                        bool continuous = false;
                        if (pair.Value != null && !TryParseBool(pair.Value, out continuous))
                        {
                            error = path + ".continuous_update must be a boolean.";
                            return false;
                        }

                        if (pair.Value != null) result.ContinuousUpdate = continuous;
                        break;

                    case "range_min":
                    case "range_max":
                        double rangeValue;
                        if (pair.Value == null) break;
                        if (!TryParseDouble(pair.Value, out rangeValue))
                        {
                            error = path + "." + key + " must be a number.";
                            return false;
                        }

                        if (key == "range_min") result.RangeMin = rangeValue;
                        else result.RangeMax = rangeValue;
                        break;

                    case "offset_min":
                    case "offset_max":
                    case "centre_offset_right":
                    case "centre_offset_down":
                        bool isCentre = key == "centre_offset_right" || key == "centre_offset_down";
                        if (isCentre && !allowCentre)
                        {
                            error = path + "." + key + " is only allowed on centre-capable axes "
                                + "(scaling, rotation, slider.rotational); movement and slider horizontal/vertical axes take no centre fields.";
                            return false;
                        }

                        if (pair.Value == null) break;
                        int intValue;
                        if (!TryParseInt16(pair.Value, path + "." + key, out intValue, out error))
                        {
                            return false;
                        }

                        if (key == "offset_min") result.OffsetMin = intValue;
                        else if (key == "offset_max") result.OffsetMax = intValue;
                        else if (key == "centre_offset_right") result.CentreOffsetRight = intValue;
                        else result.CentreOffsetDown = intValue;
                        break;

                    case "custom_centre":
                        if (!allowCentre)
                        {
                            error = path + ".custom_centre is only allowed on centre-capable axes "
                                + "(scaling, rotation, slider.rotational).";
                            return false;
                        }

                        bool customCentre = false;
                        if (pair.Value != null && !TryParseBool(pair.Value, out customCentre))
                        {
                            error = path + ".custom_centre must be a boolean.";
                            return false;
                        }

                        if (pair.Value != null) result.CustomCentre = customCentre;
                        break;

                    default:
                        error = path + " contains unknown key '" + pair.Key + "'.";
                        return false;
                }
            }

            if (!hasExpression)
            {
                error = path + ".expression is required and must be a non-empty string.";
                return false;
            }

            spec = result;
            return true;
        }

        private static bool TryParseTouchAction(object value, string path, out TouchActionSpec spec, out string error)
        {
            spec = null;
            error = null;
            Dictionary<string, object> dict = TopologyToolArguments.AsDictionary(value);
            if (dict == null)
            {
                error = path + " must be an object with a non-empty 'expression'.";
                return false;
            }

            var result = new TouchActionSpec();
            bool hasExpression = false;
            foreach (KeyValuePair<string, object> pair in dict)
            {
                string key = (pair.Key ?? string.Empty).Trim().ToLowerInvariant();
                switch (key)
                {
                    case "expression":
                        string expression = pair.Value as string;
                        if (string.IsNullOrWhiteSpace(expression))
                        {
                            error = path + ".expression must be a non-empty string.";
                            return false;
                        }

                        result.Expression = expression;
                        hasExpression = true;
                        break;

                    case "log_message":
                        if (pair.Value == null)
                        {
                            result.LogMessage = string.Empty;
                            break;
                        }

                        string log = pair.Value as string;
                        if (log == null)
                        {
                            error = path + ".log_message must be a string.";
                            return false;
                        }

                        result.LogMessage = log;
                        break;

                    case "repeat_rate":
                        if (pair.Value == null) break;
                        int rate;
                        if (!TopologyToolArguments.TryToInt(pair.Value, out rate) || rate < 1 || rate > 32000)
                        {
                            error = path + ".repeat_rate must be an integer between 1 and 32000.";
                            return false;
                        }

                        result.RepeatRate = rate;
                        break;

                    default:
                        error = path + " contains unknown key '" + pair.Key
                            + "'; allowed keys are: expression, log_message, repeat_rate.";
                        return false;
                }
            }

            if (!hasExpression)
            {
                error = path + ".expression is required and must be a non-empty string.";
                return false;
            }

            spec = result;
            return true;
        }

        private static bool TryParseDisable(object value, out AccessDisableSpec spec, out string error)
        {
            spec = null;
            error = null;
            Dictionary<string, object> dict = TopologyToolArguments.AsDictionary(value);
            if (dict == null)
            {
                error = "access.disable must be an object with a non-empty 'expression' (or null to clear the disable).";
                return false;
            }

            var result = new AccessDisableSpec();
            bool hasExpression = false;
            foreach (KeyValuePair<string, object> pair in dict)
            {
                string key = (pair.Key ?? string.Empty).Trim().ToLowerInvariant();
                switch (key)
                {
                    case "expression":
                        string expression = pair.Value as string;
                        if (string.IsNullOrWhiteSpace(expression))
                        {
                            error = "access.disable.expression must be a non-empty string.";
                            return false;
                        }

                        result.Expression = expression;
                        hasExpression = true;
                        break;

                    case "insufficient_privilege":
                        bool insufficient = false;
                        if (pair.Value != null && !TryParseBool(pair.Value, out insufficient))
                        {
                            error = "access.disable.insufficient_privilege must be a boolean.";
                            return false;
                        }

                        if (pair.Value != null) result.InsufficientPrivilege = insufficient;
                        break;

                    case "style":
                        string style = pair.Value as string;
                        int code;
                        if (style == null || !AccessDisableStyles.TryParseStyle(style, out code))
                        {
                            error = "access.disable.style '" + (pair.Value != null ? Convert.ToString(pair.Value, CultureInfo.InvariantCulture) : "(null)")
                                + "' must be one of: embossed, grayed, hidden.";
                            return false;
                        }

                        result.Style = AccessDisableStyles.StyleName(code);
                        break;

                    default:
                        error = "access.disable contains unknown key '" + pair.Key
                            + "'; allowed keys are: expression, insufficient_privilege, style.";
                        return false;
                }
            }

            if (!hasExpression)
            {
                error = "access.disable.expression is required and must be a non-empty string.";
                return false;
            }

            spec = result;
            return true;
        }

        private static bool TryParseAreaPrivilege(object value, string path, out string text, out string error)
        {
            text = null;
            error = null;
            if (value == null)
            {
                text = string.Empty;
                return true;
            }

            string stringValue = value as string;
            if (stringValue != null)
            {
                text = stringValue.Trim();
                return true;
            }

            int intValue;
            if (TopologyToolArguments.TryToInt(value, out intValue))
            {
                text = intValue.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            error = path + " must be a string or an integer.";
            return false;
        }

        private static bool TryParseInt16(object value, string path, out int result, out string error)
        {
            result = 0;
            error = null;
            if (!TopologyToolArguments.TryToInt(value, out result))
            {
                error = path + " must be an integer between " + Int16Min + " and " + Int16Max + " (Int16).";
                return false;
            }

            if (result < Int16Min || result > Int16Max)
            {
                error = path + " value " + result.ToString(CultureInfo.InvariantCulture)
                    + " is out of range; " + path + " must fit Int16 (" + Int16Min + ".." + Int16Max + ").";
                return false;
            }

            return true;
        }

        private static bool TryParseDouble(object value, out double result)
        {
            result = 0;
            if (value is double)
            {
                result = (double)value;
            }
            else if (value is float)
            {
                result = (double)(float)value;
            }
            else if (value is int)
            {
                result = (int)value;
            }
            else if (value is long)
            {
                result = (long)value;
            }
            else if (value is short)
            {
                result = (short)value;
            }
            else
            {
                string text = value as string;
                if (text == null || !double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out result))
                {
                    return false;
                }
            }

            return !double.IsNaN(result) && !double.IsInfinity(result);
        }

        private static bool TryParseBool(object value, out bool result)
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
    }
}
