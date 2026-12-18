using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;

namespace CitechMcp.Core.Graphics
{
    /// <summary>
    /// One dynamic fill-colour state (ticket #46, ADR-0020 §1/§3).
    /// <see cref="Limit"/>/<see cref="Operator"/> are spike-locked to
    /// threshold mode; the operator codes are 0=&lt;, 1=&gt;, 2=&lt;=, 3=&gt;=.
    /// </summary>
    public sealed class FillColorAnimationState
    {
        private string _operator;
        private int _operatorCode;

        public FillColorAnimationState()
        {
            _operator = null;
            _operatorCode = 0;
        }

        /// <summary>Zero-based state index (bounds are mode-dependent).</summary>
        public int Index { get; set; }

        /// <summary>State colour (legacy palette or TrueColor/flashing).</summary>
        public GraphicsColorValue Color { get; set; }

        /// <summary>Threshold limit (threshold mode only; default 0).</summary>
        public int Limit { get; set; }

        /// <summary>
        /// Threshold operator string ("&lt;", "&gt;", "&lt;=", "&gt;="), or null when
        /// not supplied. Setting it syncs <see cref="OperatorCode"/>.
        /// </summary>
        public string Operator
        {
            get { return _operator; }
            set
            {
                _operator = value == null ? null : value.Trim();
                int code;
                if (_operator != null && FillAndDisplayAnimationParser.TryOperatorToCode(_operator, out code))
                {
                    _operatorCode = code;
                }
            }
        }

        /// <summary>Operator code 0..3; setting it syncs <see cref="Operator"/>.</summary>
        public int OperatorCode
        {
            get { return _operatorCode; }
            set
            {
                _operatorCode = value;
                _operator = FillAndDisplayAnimationParser.OperatorCodeToString(value);
            }
        }
    }

    /// <summary>
    /// Dynamic fill colour animation binding (ticket #46):
    /// <c>PropertiesFillColourPut</c> mode/expressions/range plus one
    /// <c>PropertiesFillColourColourPut(Ex)</c> per state.
    /// </summary>
    public sealed class FillColorAnimationProperties
    {
        private string _mode;
        private int _modeCode;

        public FillColorAnimationProperties()
        {
            Expressions = new List<string>();
            States = new List<FillColorAnimationState>();
        }

        /// <summary>Mode wire name: on_off|multistate|array|threshold|gradient.</summary>
        public string Mode
        {
            get { return _mode; }
            set
            {
                _mode = value == null ? null : value.Trim().ToLowerInvariant().Replace("-", "_");
                int code;
                if (_mode != null && FillAndDisplayAnimationParser.TryFillColorModeToCode(_mode, out code))
                {
                    _modeCode = code;
                }
            }
        }

        /// <summary>Locked <c>nType</c> code 0..4 (see ADR-0020 §1).</summary>
        public int ModeCode
        {
            get { return _modeCode; }
            set
            {
                _modeCode = value;
                _mode = FillAndDisplayAnimationParser.FillColorCodeToMode(value);
            }
        }

        /// <summary>Alias for <see cref="ModeCode"/> (COM <c>nType</c> naming).</summary>
        public int TypeCode
        {
            get { return ModeCode; }
            set { ModeCode = value; }
        }

        /// <summary>Expression(s) in declared order (A..E); entries may be empty only past the used prefix.</summary>
        public IReadOnlyList<string> Expressions { get; set; }

        public bool RangeEnabled { get; set; }

        public double RangeMin { get; set; }

        public double RangeMax { get; set; }

        public IReadOnlyList<FillColorAnimationState> States { get; set; }
    }

    /// <summary>
    /// Proportional fill-level / bar-graph binding (ticket #46):
    /// <c>PropertiesFillLevelPut(Ex)</c>. Direction codes are locked
    /// 0=up, 1=down, 2=left, 3=right (ADR-0020 §1) and are validated
    /// offline because COM stores any integer verbatim.
    /// </summary>
    public sealed class FillLevelProperties
    {
        private string _direction;
        private int _directionCode;

        public FillLevelProperties()
        {
            _direction = "up";
            _directionCode = 0;
        }

        public string Expression { get; set; }

        public bool RangeEnabled { get; set; }

        public double RangeMin { get; set; }

        public double RangeMax { get; set; }

        public int OffsetMin { get; set; }

        public int OffsetMax { get; set; }

        /// <summary>Direction wire name: up|down|left|right.</summary>
        public string Direction
        {
            get { return _direction; }
            set
            {
                _direction = value == null ? null : value.Trim().ToLowerInvariant();
                int code;
                if (_direction != null && FillAndDisplayAnimationParser.TryFillLevelDirectionToCode(_direction, out code))
                {
                    _directionCode = code;
                }
            }
        }

        /// <summary>Locked <c>nFillDirection</c> code 0..3.</summary>
        public int DirectionCode
        {
            get { return _directionCode; }
            set
            {
                _directionCode = value;
                _direction = FillAndDisplayAnimationParser.FillLevelCodeToDirection(value);
            }
        }

        /// <summary>Background colour, or null when omitted/unassigned.</summary>
        public GraphicsColorValue BackgroundColor { get; set; }
    }

    /// <summary>One display-state text slot (ticket #46).</summary>
    public sealed class DisplayStateEntry
    {
        /// <summary>Zero-based state index (on_off 0..1, multistate 0..31).</summary>
        public int Index { get; set; }

        /// <summary>Slot text.</summary>
        public string Text { get; set; }
    }

    /// <summary>
    /// Multi-state display text binding (ticket #46):
    /// <c>PropertiesDisplayValuePut</c> (type 0/1) plus
    /// <c>PropertiesDisplayValueTextPut</c> per state. Text-class only.
    /// </summary>
    public sealed class DisplayStatesProperties
    {
        private string _mode;
        private int _modeCode;

        public DisplayStatesProperties()
        {
            Expressions = new List<string>();
            States = new List<DisplayStateEntry>();
        }

        /// <summary>Mode wire name: on_off|multistate.</summary>
        public string Mode
        {
            get { return _mode; }
            set
            {
                _mode = value == null ? null : value.Trim().ToLowerInvariant().Replace("-", "_");
                int code;
                if (_mode != null && FillAndDisplayAnimationParser.TryDisplayStatesModeToCode(_mode, out code))
                {
                    _modeCode = code;
                }
            }
        }

        /// <summary>Locked <c>nType</c> code: 0=on_off, 1=multistate.</summary>
        public int ModeCode
        {
            get { return _modeCode; }
            set
            {
                _modeCode = value;
                _mode = FillAndDisplayAnimationParser.DisplayStatesCodeToMode(value);
            }
        }

        /// <summary>Alias for <see cref="ModeCode"/>.</summary>
        public int TypeCode
        {
            get { return ModeCode; }
            set { ModeCode = value; }
        }

        public IReadOnlyList<string> Expressions { get; set; }

        public IReadOnlyList<DisplayStateEntry> States { get; set; }
    }

    /// <summary>
    /// Offline parsers/validators for the ticket #46 animation blocks.
    /// Every enum code and index bound is the Spike-locked table from
    /// ADR-0020 Addendum §1/§3; invalid shapes fail with a message the
    /// mutation service wraps as <c>validation_failed</c> before any
    /// Graphics Builder call. Colour values are parsed through
    /// ticket #44's <see cref="GraphicsColorCodec"/>.
    /// </summary>
    public static class FillAndDisplayAnimationParser
    {
        // Locked mode tables (ADR-0020 §1).
        public static bool TryFillColorModeToCode(string mode, out int code)
        {
            code = -1;
            if (mode == null) return false;
            switch (mode.Trim().ToLowerInvariant().Replace("-", "_"))
            {
                case "on_off": code = 0; return true;
                case "multistate": code = 1; return true;
                case "array": code = 2; return true;
                case "threshold": code = 3; return true;
                case "gradient": code = 4; return true;
                default: return false;
            }
        }

        public static string FillColorCodeToMode(int code)
        {
            switch (code)
            {
                case 0: return "on_off";
                case 1: return "multistate";
                case 2: return "array";
                case 3: return "threshold";
                case 4: return "gradient";
                default: return null;
            }
        }

        /// <summary>Maximum valid state index for a fill-colour mode (-1 when unknown).</summary>
        public static int FillColorMaxIndex(string mode)
        {
            int code;
            return TryFillColorModeToCode(mode, out code) ? FillColorMaxIndex(code) : -1;
        }

        public static int FillColorMaxIndex(int code)
        {
            switch (code)
            {
                case 0: return 1;
                case 1: return 31;
                case 2: return 255;
                case 3: return 64;
                case 4: return 1;
                default: return -1;
            }
        }

        // Locked threshold operators (ADR-0020 §1): 0=<, 1=>, 2=<=, 3=>=.
        public static bool TryOperatorToCode(string operatorText, out int code)
        {
            code = -1;
            if (operatorText == null) return false;
            switch (operatorText.Trim())
            {
                case "<": code = 0; return true;
                case ">": code = 1; return true;
                case "<=": code = 2; return true;
                case ">=": code = 3; return true;
                default: return false;
            }
        }

        public static string OperatorCodeToString(int code)
        {
            switch (code)
            {
                case 0: return "<";
                case 1: return ">";
                case 2: return "<=";
                case 3: return ">=";
                default: return null;
            }
        }

        // Locked fill directions (ADR-0020 §1): 0=up, 1=down, 2=left, 3=right.
        public static bool TryFillLevelDirectionToCode(string direction, out int code)
        {
            code = -1;
            if (direction == null) return false;
            switch (direction.Trim().ToLowerInvariant())
            {
                case "up": code = 0; return true;
                case "down": code = 1; return true;
                case "left": code = 2; return true;
                case "right": code = 3; return true;
                default: return false;
            }
        }

        public static string FillLevelCodeToDirection(int code)
        {
            switch (code)
            {
                case 0: return "up";
                case 1: return "down";
                case 2: return "left";
                case 3: return "right";
                default: return null;
            }
        }

        public static bool TryDisplayStatesModeToCode(string mode, out int code)
        {
            code = -1;
            if (mode == null) return false;
            switch (mode.Trim().ToLowerInvariant().Replace("-", "_"))
            {
                case "on_off": code = 0; return true;
                case "multistate": code = 1; return true;
                default: return false;
            }
        }

        public static string DisplayStatesCodeToMode(int code)
        {
            switch (code)
            {
                case 0: return "on_off";
                case 1: return "multistate";
                default: return null;
            }
        }

        public static int DisplayStatesMaxIndex(string mode)
        {
            int code;
            if (!TryDisplayStatesModeToCode(mode, out code)) return -1;
            return code == 0 ? 1 : 31;
        }

        // ------------------------------------------------------------------
        // fill_color_animation
        // ------------------------------------------------------------------

        public static bool TryParseFillColorAnimation(object value, out FillColorAnimationProperties result, out string error)
        {
            result = null;
            error = null;
            if (value == null)
            {
                error = "'fill_color_animation' must be an object; pass explicit null to clear the animation.";
                return false;
            }

            FillColorAnimationProperties typed = value as FillColorAnimationProperties;
            if (typed != null)
            {
                return ValidateFillColorAnimation(typed, out result, out error);
            }

            IDictionary dictionary = value as IDictionary;
            if (dictionary == null)
            {
                error = "'fill_color_animation' must be an object with mode, expressions, and states.";
                return false;
            }

            string unknown;
            if (RejectUnknownKeys(dictionary, new[] { "mode", "expressions", "range_enabled", "range_min", "range_max", "states" }, "fill_color_animation", out unknown))
            {
                error = unknown;
                return false;
            }

            object modeValue;
            string mode = null;
            if (!TryGet(dictionary, "mode", out modeValue) || modeValue == null)
            {
                error = "'fill_color_animation.mode' is required and must be one of: on_off, multistate, array, threshold, gradient.";
                return false;
            }

            mode = modeValue as string;
            if (mode == null || string.IsNullOrWhiteSpace(mode))
            {
                error = "'fill_color_animation.mode' must be one of: on_off, multistate, array, threshold, gradient.";
                return false;
            }

            int modeCode;
            if (!TryFillColorModeToCode(mode, out modeCode))
            {
                error = "'fill_color_animation.mode' '" + mode + "' is not supported; must be one of: on_off, multistate, array, threshold, gradient.";
                return false;
            }

            object expressionsValue;
            List<string> expressions;
            if (!TryGet(dictionary, "expressions", out expressionsValue) || expressionsValue == null
                || !TryParseExpressions(expressionsValue, "fill_color_animation.expressions", out expressions, out error))
            {
                if (error == null) error = "'fill_color_animation.expressions' is required and must be a non-empty array of expression strings.";
                return false;
            }

            bool rangeEnabled = false;
            double rangeMin = 0.0;
            double rangeMax = 0.0;
            object fieldValue;
            if (TryGet(dictionary, "range_enabled", out fieldValue))
            {
                if (!TryParseBool(fieldValue, out rangeEnabled))
                {
                    error = "'fill_color_animation.range_enabled' must be a boolean.";
                    return false;
                }
            }

            if (TryGet(dictionary, "range_min", out fieldValue) && !TryParseDouble(fieldValue, out rangeMin))
            {
                error = "'fill_color_animation.range_min' must be a number.";
                return false;
            }

            if (TryGet(dictionary, "range_max", out fieldValue) && !TryParseDouble(fieldValue, out rangeMax))
            {
                error = "'fill_color_animation.range_max' must be a number.";
                return false;
            }

            object statesValue;
            if (!TryGet(dictionary, "states", out statesValue) || statesValue == null)
            {
                error = "'fill_color_animation.states' is required and must be a non-empty array of {index, color} states.";
                return false;
            }

            List<FillColorAnimationState> states;
            if (!TryParseFillColorStates(statesValue, modeCode, out states, out error))
            {
                return false;
            }

            var dto = new FillColorAnimationProperties
            {
                Mode = mode,
                Expressions = expressions,
                RangeEnabled = rangeEnabled,
                RangeMin = rangeMin,
                RangeMax = rangeMax,
                States = states
            };
            return ValidateFillColorAnimation(dto, out result, out error);
        }

        private static bool TryParseFillColorStates(object value, int modeCode, out List<FillColorAnimationState> states, out string error)
        {
            states = null;
            error = null;
            IEnumerable items = AsArray(value);
            if (items == null)
            {
                error = "'fill_color_animation.states' must be an array of {index, color} objects.";
                return false;
            }

            var parsed = new List<FillColorAnimationState>();
            int position = 0;
            foreach (object item in items)
            {
                IDictionary state = item as IDictionary;
                if (state == null)
                {
                    error = "'fill_color_animation.states[" + position + "]' must be an object with index and color.";
                    return false;
                }

                string unknown;
                if (RejectUnknownKeys(state, new[] { "index", "color", "limit", "operator" },
                    "fill_color_animation.states[" + position + "]", out unknown))
                {
                    error = unknown;
                    return false;
                }

                object indexValue;
                int index;
                if (!TryGet(state, "index", out indexValue) || !TryParseInt(indexValue, out index))
                {
                    error = "'fill_color_animation.states[" + position + "].index' must be an integer.";
                    return false;
                }

                object colorValue;
                if (!TryGet(state, "color", out colorValue))
                {
                    error = "'fill_color_animation.states[" + position + "].color' is required.";
                    return false;
                }

                GraphicsColorValue color;
                string colorError;
                if (!GraphicsColorCodec.TryParse(colorValue, out color, out colorError))
                {
                    error = "'fill_color_animation.states[" + position + "].color' " + colorError;
                    return false;
                }

                int limit = 0;
                object limitValue;
                if (TryGet(state, "limit", out limitValue))
                {
                    if (!TryParseInt(limitValue, out limit))
                    {
                        error = "'fill_color_animation.states[" + position + "].limit' must be an integer.";
                        return false;
                    }
                }

                string operatorText = null;
                object operatorValue;
                bool hasOperator = TryGet(state, "operator", out operatorValue);
                if (hasOperator)
                {
                    operatorText = operatorValue as string;
                    if (operatorText == null || string.IsNullOrWhiteSpace(operatorText))
                    {
                        error = "'fill_color_animation.states[" + position + "].operator' must be one of: <, >, <=, >=.";
                        return false;
                    }

                    int opCode;
                    if (!TryOperatorToCode(operatorText, out opCode))
                    {
                        error = "'fill_color_animation.states[" + position + "].operator' '" + operatorText
                            + "' is not supported; must be one of: <, >, <=, >=.";
                        return false;
                    }

                    if (modeCode != 3)
                    {
                        error = "'fill_color_animation.states[" + position + "].operator' is only valid in threshold mode.";
                        return false;
                    }
                }

                var stateDto = new FillColorAnimationState
                {
                    Index = index,
                    Color = color,
                    Limit = limit
                };
                if (hasOperator)
                {
                    stateDto.Operator = operatorText;
                }

                parsed.Add(stateDto);
                position++;
            }

            states = parsed;
            return true;
        }

        public static bool ValidateFillColorAnimation(FillColorAnimationProperties dto, out FillColorAnimationProperties result, out string error)
        {
            result = null;
            error = null;
            if (dto == null)
            {
                error = "'fill_color_animation' must not be null.";
                return false;
            }

            int modeCode;
            string modeName;
            if (!string.IsNullOrEmpty(dto.Mode))
            {
                modeName = dto.Mode;
                if (!TryFillColorModeToCode(modeName, out modeCode))
                {
                    error = "'fill_color_animation.mode' '" + dto.Mode + "' is not supported; must be one of: on_off, multistate, array, threshold, gradient.";
                    return false;
                }
            }
            else
            {
                modeCode = dto.ModeCode;
                modeName = FillColorCodeToMode(modeCode);
                if (modeName == null)
                {
                    error = "'fill_color_animation.mode' must be one of: on_off, multistate, array, threshold, gradient.";
                    return false;
                }
            }

            if (dto.Expressions == null || dto.Expressions.Count == 0)
            {
                error = "'fill_color_animation.expressions' must be a non-empty array of expression strings.";
                return false;
            }

            if (modeCode == 1)
            {
                if (dto.Expressions.Count > 5)
                {
                    error = "'fill_color_animation.expressions' in multistate mode accepts at most 5 expressions.";
                    return false;
                }
            }
            else if (dto.Expressions.Count != 1)
            {
                error = "'fill_color_animation.expressions' in mode '" + modeName + "' requires exactly 1 expression.";
                return false;
            }

            foreach (string expression in dto.Expressions)
            {
                if (string.IsNullOrWhiteSpace(expression))
                {
                    error = "'fill_color_animation.expressions' must not contain empty expressions.";
                    return false;
                }
            }

            if (double.IsNaN(dto.RangeMin) || double.IsInfinity(dto.RangeMin)
                || double.IsNaN(dto.RangeMax) || double.IsInfinity(dto.RangeMax))
            {
                error = "'fill_color_animation.range_min'/'range_max' must be finite numbers.";
                return false;
            }

            if (dto.States == null || dto.States.Count == 0)
            {
                error = "'fill_color_animation.states' must contain at least one state.";
                return false;
            }

            int maxIndex = FillColorMaxIndex(modeCode);
            var seen = new HashSet<int>();
            foreach (FillColorAnimationState state in dto.States)
            {
                if (state == null)
                {
                    error = "'fill_color_animation.states' must not contain null states.";
                    return false;
                }

                if (state.Index < 0 || state.Index > maxIndex)
                {
                    error = "'fill_color_animation.states' index " + state.Index + " is out of range for mode '"
                        + modeName + "' (allowed 0.." + maxIndex + ").";
                    return false;
                }

                if (!seen.Add(state.Index))
                {
                    error = "'fill_color_animation.states' contains index " + state.Index + " more than once.";
                    return false;
                }

                if (state.Color == null)
                {
                    error = "'fill_color_animation.states[" + state.Index + "].color' is required.";
                    return false;
                }

                if (state.Limit < short.MinValue || state.Limit > short.MaxValue)
                {
                    error = "'fill_color_animation.states[" + state.Index + "].limit' must be within the I2 range (-32768..32767).";
                    return false;
                }

                if (!string.IsNullOrEmpty(state.Operator))
                {
                    int opCode;
                    if (!TryOperatorToCode(state.Operator, out opCode))
                    {
                        error = "'fill_color_animation.states[" + state.Index + "].operator' '" + state.Operator
                            + "' is not supported; must be one of: <, >, <=, >=.";
                        return false;
                    }

                    if (modeCode != 3)
                    {
                        error = "'fill_color_animation.states[" + state.Index + "].operator' is only valid in threshold mode.";
                        return false;
                    }
                }
                else if (state.OperatorCode < 0 || state.OperatorCode > 3)
                {
                    error = "'fill_color_animation.states[" + state.Index + "].operator' code is out of range (0..3).";
                    return false;
                }
            }

            result = dto;
            return true;
        }

        // ------------------------------------------------------------------
        // fill_level
        // ------------------------------------------------------------------

        public static bool TryParseFillLevel(object value, out FillLevelProperties result, out string error)
        {
            result = null;
            error = null;
            if (value == null)
            {
                error = "'fill_level' must be an object; pass explicit null to clear the animation.";
                return false;
            }

            FillLevelProperties typed = value as FillLevelProperties;
            if (typed != null)
            {
                return ValidateFillLevel(typed, out result, out error);
            }

            IDictionary dictionary = value as IDictionary;
            if (dictionary == null)
            {
                error = "'fill_level' must be an object with an expression.";
                return false;
            }

            string unknown;
            if (RejectUnknownKeys(dictionary, new[]
                {
                    "expression", "range_enabled", "range_min", "range_max",
                    "offset_min", "offset_max", "direction", "background_color"
                }, "fill_level", out unknown))
            {
                error = unknown;
                return false;
            }

            object expressionValue;
            string expression = null;
            if (TryGet(dictionary, "expression", out expressionValue))
            {
                expression = expressionValue as string;
            }

            if (string.IsNullOrWhiteSpace(expression))
            {
                error = "'fill_level.expression' must be a non-empty expression string.";
                return false;
            }

            bool rangeEnabled = false;
            bool rangeEnabledExplicit = false;
            double rangeMin = 0.0;
            double rangeMax = 0.0;
            bool rangeBoundsProvided = false;
            object fieldValue;
            if (TryGet(dictionary, "range_enabled", out fieldValue))
            {
                if (!TryParseBool(fieldValue, out rangeEnabled))
                {
                    error = "'fill_level.range_enabled' must be a boolean.";
                    return false;
                }

                rangeEnabledExplicit = true;
            }

            if (TryGet(dictionary, "range_min", out fieldValue))
            {
                if (!TryParseDouble(fieldValue, out rangeMin))
                {
                    error = "'fill_level.range_min' must be a number.";
                    return false;
                }

                rangeBoundsProvided = true;
            }

            if (TryGet(dictionary, "range_max", out fieldValue))
            {
                if (!TryParseDouble(fieldValue, out rangeMax))
                {
                    error = "'fill_level.range_max' must be a number.";
                    return false;
                }

                rangeBoundsProvided = true;
            }

            if (!rangeEnabledExplicit && rangeBoundsProvided)
            {
                rangeEnabled = true;
            }

            // Citect Fill Level maps the expression value across [offset_min% .. offset_max%]
            // of the shape's fill span; default to 0..100% (matching Citect's dialog default)
            // so omitting offset_max never silently collapses the bar to 0..0% (always empty).
            int offsetMin = 0;
            int offsetMax = 100;
            if (TryGet(dictionary, "offset_min", out fieldValue) && !TryParseInt(fieldValue, out offsetMin))
            {
                error = "'fill_level.offset_min' must be an integer.";
                return false;
            }

            if (TryGet(dictionary, "offset_max", out fieldValue) && !TryParseInt(fieldValue, out offsetMax))
            {
                error = "'fill_level.offset_max' must be an integer.";
                return false;
            }

            string direction = "up";
            if (TryGet(dictionary, "direction", out fieldValue))
            {
                direction = fieldValue as string;
                int code;
                if (direction == null || !TryFillLevelDirectionToCode(direction, out code))
                {
                    error = "'fill_level.direction' must be one of: up, down, left, right.";
                    return false;
                }
            }

            GraphicsColorValue background = null;
            if (TryGet(dictionary, "background_color", out fieldValue))
            {
                string colorError;
                if (!GraphicsColorCodec.TryParse(fieldValue, out background, out colorError))
                {
                    error = "'fill_level.background_color' " + colorError;
                    return false;
                }
            }

            var dto = new FillLevelProperties
            {
                Expression = expression,
                RangeEnabled = rangeEnabled,
                RangeMin = rangeMin,
                RangeMax = rangeMax,
                OffsetMin = offsetMin,
                OffsetMax = offsetMax,
                Direction = direction,
                BackgroundColor = background
            };
            return ValidateFillLevel(dto, out result, out error);
        }

        public static bool ValidateFillLevel(FillLevelProperties dto, out FillLevelProperties result, out string error)
        {
            result = null;
            error = null;
            if (dto == null)
            {
                error = "'fill_level' must not be null.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(dto.Expression))
            {
                error = "'fill_level.expression' must be a non-empty expression string.";
                return false;
            }

            if (!string.IsNullOrEmpty(dto.Direction))
            {
                int code;
                if (!TryFillLevelDirectionToCode(dto.Direction, out code))
                {
                    error = "'fill_level.direction' must be one of: up, down, left, right.";
                    return false;
                }
            }
            else if (dto.DirectionCode < 0 || dto.DirectionCode > 3)
            {
                error = "'fill_level.direction' code is out of range (0..3).";
                return false;
            }

            if (dto.OffsetMin < short.MinValue || dto.OffsetMin > short.MaxValue
                || dto.OffsetMax < short.MinValue || dto.OffsetMax > short.MaxValue)
            {
                error = "'fill_level.offset_min'/'offset_max' must be within the I2 range (-32768..32767).";
                return false;
            }

            if (double.IsNaN(dto.RangeMin) || double.IsInfinity(dto.RangeMin)
                || double.IsNaN(dto.RangeMax) || double.IsInfinity(dto.RangeMax))
            {
                error = "'fill_level.range_min'/'range_max' must be finite numbers.";
                return false;
            }

            result = dto;
            return true;
        }

        // ------------------------------------------------------------------
        // display_states
        // ------------------------------------------------------------------

        public static bool TryParseDisplayStates(object value, out DisplayStatesProperties result, out string error)
        {
            result = null;
            error = null;
            if (value == null)
            {
                error = "'display_states' must be an object; pass explicit null to clear the animation.";
                return false;
            }

            DisplayStatesProperties typed = value as DisplayStatesProperties;
            if (typed != null)
            {
                return ValidateDisplayStates(typed, out result, out error);
            }

            IDictionary dictionary = value as IDictionary;
            if (dictionary == null)
            {
                error = "'display_states' must be an object with mode, expressions, and states.";
                return false;
            }

            string unknown;
            if (RejectUnknownKeys(dictionary, new[] { "mode", "expressions", "states" }, "display_states", out unknown))
            {
                error = unknown;
                return false;
            }

            object modeValue;
            string mode = null;
            if (TryGet(dictionary, "mode", out modeValue))
            {
                mode = modeValue as string;
            }

            int modeCode;
            if (string.IsNullOrWhiteSpace(mode) || !TryDisplayStatesModeToCode(mode, out modeCode))
            {
                error = "'display_states.mode' must be one of: on_off, multistate.";
                return false;
            }

            object expressionsValue;
            List<string> expressions;
            if (!TryGet(dictionary, "expressions", out expressionsValue) || expressionsValue == null
                || !TryParseExpressions(expressionsValue, "display_states.expressions", out expressions, out error))
            {
                if (error == null) error = "'display_states.expressions' is required and must be a non-empty array of expression strings.";
                return false;
            }

            object statesValue;
            if (!TryGet(dictionary, "states", out statesValue) || statesValue == null)
            {
                error = "'display_states.states' is required and must be a non-empty array of {index, text} objects.";
                return false;
            }

            IEnumerable items = AsArray(statesValue);
            if (items == null)
            {
                error = "'display_states.states' must be an array of {index, text} objects.";
                return false;
            }

            var states = new List<DisplayStateEntry>();
            int position = 0;
            foreach (object item in items)
            {
                IDictionary state = item as IDictionary;
                if (state == null)
                {
                    error = "'display_states.states[" + position + "]' must be an object with index and text.";
                    return false;
                }

                string stateUnknown;
                if (RejectUnknownKeys(state, new[] { "index", "text" },
                    "display_states.states[" + position + "]", out stateUnknown))
                {
                    error = stateUnknown;
                    return false;
                }

                object indexValue;
                int index;
                if (!TryGet(state, "index", out indexValue) || !TryParseInt(indexValue, out index))
                {
                    error = "'display_states.states[" + position + "].index' must be an integer.";
                    return false;
                }

                object textValue;
                string text = null;
                if (TryGet(state, "text", out textValue))
                {
                    text = textValue as string;
                }

                if (text == null)
                {
                    error = "'display_states.states[" + position + "].text' must be a string.";
                    return false;
                }

                states.Add(new DisplayStateEntry { Index = index, Text = text });
                position++;
            }

            var dto = new DisplayStatesProperties
            {
                Mode = mode,
                Expressions = expressions,
                States = states
            };
            return ValidateDisplayStates(dto, out result, out error);
        }

        public static bool ValidateDisplayStates(DisplayStatesProperties dto, out DisplayStatesProperties result, out string error)
        {
            result = null;
            error = null;
            if (dto == null)
            {
                error = "'display_states' must not be null.";
                return false;
            }

            int modeCode;
            string modeName;
            if (!string.IsNullOrEmpty(dto.Mode))
            {
                modeName = dto.Mode;
                if (!TryDisplayStatesModeToCode(modeName, out modeCode))
                {
                    error = "'display_states.mode' must be one of: on_off, multistate.";
                    return false;
                }
            }
            else
            {
                modeCode = dto.ModeCode;
                modeName = DisplayStatesCodeToMode(modeCode);
                if (modeName == null)
                {
                    error = "'display_states.mode' must be one of: on_off, multistate.";
                    return false;
                }
            }

            if (dto.Expressions == null || dto.Expressions.Count == 0)
            {
                error = "'display_states.expressions' must be a non-empty array of expression strings.";
                return false;
            }

            if (modeCode == 0 && dto.Expressions.Count != 1)
            {
                error = "'display_states.expressions' in on_off mode requires exactly 1 expression.";
                return false;
            }

            if (modeCode == 1 && dto.Expressions.Count > 5)
            {
                error = "'display_states.expressions' in multistate mode accepts at most 5 expressions.";
                return false;
            }

            foreach (string expression in dto.Expressions)
            {
                if (string.IsNullOrWhiteSpace(expression))
                {
                    error = "'display_states.expressions' must not contain empty expressions.";
                    return false;
                }
            }

            if (dto.States == null || dto.States.Count == 0)
            {
                error = "'display_states.states' must contain at least one state.";
                return false;
            }

            int maxIndex = modeCode == 0 ? 1 : 31;
            var seen = new HashSet<int>();
            foreach (DisplayStateEntry state in dto.States)
            {
                if (state == null)
                {
                    error = "'display_states.states' must not contain null states.";
                    return false;
                }

                if (state.Index < 0 || state.Index > maxIndex)
                {
                    error = "'display_states.states' index " + state.Index + " is out of range for mode '"
                        + modeName + "' (allowed 0.." + maxIndex + ").";
                    return false;
                }

                if (!seen.Add(state.Index))
                {
                    error = "'display_states.states' contains index " + state.Index + " more than once.";
                    return false;
                }

                if (state.Text == null)
                {
                    error = "'display_states.states[" + state.Index + "].text' must be a string.";
                    return false;
                }
            }

            result = dto;
            return true;
        }

        // ------------------------------------------------------------------
        // Shared wire helpers
        // ------------------------------------------------------------------

        /// <summary>Pad an expression list to the five COM slots (A..E, empty past the used prefix).</summary>
        public static string[] PadExpressions(IReadOnlyList<string> expressions)
        {
            var padded = new string[5] { string.Empty, string.Empty, string.Empty, string.Empty, string.Empty };
            if (expressions != null)
            {
                for (int i = 0; i < expressions.Count && i < 5; i++)
                {
                    padded[i] = expressions[i] ?? string.Empty;
                }
            }

            return padded;
        }

        /// <summary>Trim trailing empty/null expressions from a COM read-back, keeping interior entries.</summary>
        public static List<string> TrimTrailingEmptyExpressions(IEnumerable<string> values)
        {
            var list = new List<string>();
            if (values != null)
            {
                foreach (string value in values)
                {
                    list.Add(value ?? string.Empty);
                }
            }

            while (list.Count > 0 && string.IsNullOrEmpty(list[list.Count - 1]))
            {
                list.RemoveAt(list.Count - 1);
            }

            return list;
        }

        private static IEnumerable AsArray(object value)
        {
            if (value == null || value is string || value is IDictionary) return null;
            return value as IEnumerable;
        }

        private static bool TryParseExpressions(object value, string field, out List<string> expressions, out string error)
        {
            expressions = null;
            error = null;
            IEnumerable items = AsArray(value);
            if (items == null)
            {
                error = "'" + field + "' must be an array of expression strings.";
                return false;
            }

            var list = new List<string>();
            foreach (object item in items)
            {
                string text = item as string;
                if (text == null || string.IsNullOrWhiteSpace(text))
                {
                    error = "'" + field + "' must not contain empty expressions.";
                    return false;
                }

                list.Add(text);
            }

            if (list.Count == 0)
            {
                error = "'" + field + "' must be a non-empty array of expression strings.";
                return false;
            }

            expressions = list;
            return true;
        }

        private static bool TryGet(IDictionary dictionary, string key, out object value)
        {
            value = null;
            if (dictionary == null) return false;
            foreach (DictionaryEntry entry in dictionary)
            {
                string entryKey = Convert.ToString(entry.Key, CultureInfo.InvariantCulture);
                if (entryKey != null && string.Equals(entryKey.Trim(), key, StringComparison.OrdinalIgnoreCase))
                {
                    value = entry.Value;
                    return true;
                }
            }

            return false;
        }

        private static bool RejectUnknownKeys(IDictionary dictionary, string[] allowedKeys, string field, out string error)
        {
            error = null;
            var allowed = new HashSet<string>(allowedKeys, StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry entry in dictionary)
            {
                string key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture);
                string trimmed = (key ?? string.Empty).Trim();
                if (!allowed.Contains(trimmed))
                {
                    error = "'" + field + "' contains unknown property '" + key
                        + "'; allowed properties are: " + string.Join(", ", allowedKeys) + ".";
                    return true;
                }
            }

            return false;
        }

        public static bool TryParseBool(object value, out bool result)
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

        public static bool TryParseDouble(object value, out double result)
        {
            result = 0.0;
            if (value == null) return false;
            if (value is double)
            {
                result = (double)value;
            }
            else if (value is float)
            {
                result = (float)value;
            }
            else if (value is int) { result = (int)value; }
            else if (value is long) { result = (long)value; }
            else if (value is short) { result = (short)value; }
            else if (value is decimal) { result = (double)(decimal)value; }
            else if (value is string)
            {
                if (!double.TryParse(((string)value).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out result))
                {
                    return false;
                }
            }
            else
            {
                return false;
            }

            return !double.IsNaN(result) && !double.IsInfinity(result);
        }

        public static bool TryParseInt(object value, out int result)
        {
            result = 0;
            if (value == null) return false;
            if (value is int) { result = (int)value; return true; }
            if (value is short) { result = (short)value; return true; }
            if (value is byte) { result = (byte)value; return true; }
            if (value is long)
            {
                long l = (long)value;
                if (l < int.MinValue || l > int.MaxValue) return false;
                result = (int)l;
                return true;
            }

            if (value is double)
            {
                double d = (double)value;
                if (double.IsNaN(d) || double.IsInfinity(d) || d != Math.Truncate(d)
                    || d < int.MinValue || d > int.MaxValue) return false;
                result = (int)d;
                return true;
            }

            if (value is float)
            {
                float f = (float)value;
                if (float.IsNaN(f) || float.IsInfinity(f) || f != Math.Truncate(f)) return false;
                result = (int)f;
                return true;
            }

            if (value is decimal)
            {
                decimal m = (decimal)value;
                if (m != decimal.Truncate(m) || m < int.MinValue || m > int.MaxValue) return false;
                result = (int)m;
                return true;
            }

            if (value is uint)
            {
                uint u = (uint)value;
                if (u > int.MaxValue) return false;
                result = (int)u;
                return true;
            }

            string text = value as string;
            if (text != null)
            {
                return int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
            }

            return false;
        }
    }

    /// <summary>
    /// Inspect wire dictionaries for the ticket #46 DTOs (used by
    /// <c>GraphicsLibraryService</c> so un-animated objects stay compact:
    /// callers only invoke these when the DTO is present). Colour values
    /// use the ticket #44 wire shapes (palette int, "#RRGGBB", or a
    /// flashing {color, flash_color} object) for round-trip symmetry.
    /// </summary>
    public static class FillAndDisplayAnimationWire
    {
        public static object ColorValue(GraphicsColorValue color)
        {
            if (color == null) return null;
            if (color.IsPalette) return color.PaletteIndex.Value;
            if (!color.IsFlashing) return color.Hex;
            return new Dictionary<string, object>
            {
                { "color", color.Hex },
                { "flash_color", color.FlashHex }
            };
        }

        public static Dictionary<string, object> FillColorAnimationToDictionary(FillColorAnimationProperties dto)
        {
            if (dto == null) return null;
            string mode = !string.IsNullOrEmpty(dto.Mode)
                ? dto.Mode
                : FillAndDisplayAnimationParser.FillColorCodeToMode(dto.ModeCode);
            var entry = new Dictionary<string, object>
            {
                { "mode", mode },
                { "expressions", ExpressionObjects(dto.Expressions) },
                { "range_enabled", dto.RangeEnabled },
                { "range_min", dto.RangeMin },
                { "range_max", dto.RangeMax }
            };

            var states = new List<object>();
            if (dto.States != null)
            {
                foreach (FillColorAnimationState state in dto.States)
                {
                    if (state == null) continue;
                    var stateEntry = new Dictionary<string, object>
                    {
                        { "index", state.Index },
                        { "color", ColorValue(state.Color) }
                    };
                    if (string.Equals(mode, "threshold", StringComparison.Ordinal))
                    {
                        stateEntry["limit"] = state.Limit;
                        string operatorText = !string.IsNullOrEmpty(state.Operator)
                            ? state.Operator
                            : FillAndDisplayAnimationParser.OperatorCodeToString(state.OperatorCode);
                        if (operatorText != null) stateEntry["operator"] = operatorText;
                    }

                    states.Add(stateEntry);
                }
            }

            entry["states"] = states;
            return entry;
        }

        public static Dictionary<string, object> FillLevelToDictionary(FillLevelProperties dto)
        {
            if (dto == null) return null;
            string direction = !string.IsNullOrEmpty(dto.Direction)
                ? dto.Direction
                : FillAndDisplayAnimationParser.FillLevelCodeToDirection(dto.DirectionCode);
            var entry = new Dictionary<string, object>
            {
                { "expression", dto.Expression },
                { "range_enabled", dto.RangeEnabled },
                { "range_min", dto.RangeMin },
                { "range_max", dto.RangeMax },
                { "offset_min", dto.OffsetMin },
                { "offset_max", dto.OffsetMax },
                { "direction_code", dto.DirectionCode }
            };
            if (direction != null) entry["direction"] = direction;
            if (dto.BackgroundColor != null) entry["background_color"] = ColorValue(dto.BackgroundColor);
            return entry;
        }

        public static Dictionary<string, object> DisplayStatesToDictionary(DisplayStatesProperties dto)
        {
            if (dto == null) return null;
            string mode = !string.IsNullOrEmpty(dto.Mode)
                ? dto.Mode
                : FillAndDisplayAnimationParser.DisplayStatesCodeToMode(dto.ModeCode);
            var entry = new Dictionary<string, object>
            {
                { "mode", mode },
                { "expressions", ExpressionObjects(dto.Expressions) }
            };

            var states = new List<object>();
            if (dto.States != null)
            {
                foreach (DisplayStateEntry state in dto.States)
                {
                    if (state == null) continue;
                    states.Add(new Dictionary<string, object>
                    {
                        { "index", state.Index },
                        { "text", state.Text }
                    });
                }
            }

            entry["states"] = states;
            return entry;
        }

        private static List<object> ExpressionObjects(IReadOnlyList<string> expressions)
        {
            var list = new List<object>();
            if (expressions != null)
            {
                foreach (string expression in expressions)
                {
                    list.Add(expression);
                }
            }

            return list;
        }
    }
}
