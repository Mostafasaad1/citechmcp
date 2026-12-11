using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// Argument reading and validation-error builders shared by the generic
    /// Topology tools. Every argument problem is a
    /// <c>validation_failed</c> <see cref="ToolException"/> carrying an
    /// <c>issues</c> list; field-width problems are reported separately as
    /// <c>field_overflow</c> by the Topology service.
    /// </summary>
    internal static class TopologyToolArguments
    {
        public static ToolException Validation(string message, Dictionary<string, object> details = null)
        {
            return new ToolException(ToolErrorCode.ValidationFailed, message, details);
        }

        public static Dictionary<string, object> DetailsWithIssues(params Dictionary<string, object>[] extra)
        {
            Dictionary<string, object> details = new Dictionary<string, object>();
            foreach (Dictionary<string, object> entry in extra)
            {
                if (entry == null)
                {
                    continue;
                }

                foreach (KeyValuePair<string, object> pair in entry)
                {
                    details[pair.Key] = pair.Value;
                }
            }

            return details;
        }

        public static Dictionary<string, object> Issue(string message, string field = null)
        {
            Dictionary<string, object> issue = new Dictionary<string, object>();
            if (field != null)
            {
                issue["field"] = field;
            }

            issue["message"] = message;
            return issue;
        }

        public static List<object> Issues(params Dictionary<string, object>[] issues)
        {
            List<object> list = new List<object>();
            foreach (Dictionary<string, object> issue in issues)
            {
                list.Add(issue);
            }

            return list;
        }

        public static string RequireString(IReadOnlyDictionary<string, object> arguments, string name)
        {
            object value;
            if (!arguments.TryGetValue(name, out value) || value == null)
            {
                throw Validation(
                    "Argument '" + name + "' is required.",
                    DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", Issues(Issue("Argument '" + name + "' is required.", name)) }
                    }));
            }

            string text = value as string;
            if (text == null)
            {
                throw Validation(
                    "Argument '" + name + "' must be a string.",
                    DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", Issues(Issue("Argument '" + name + "' must be a string.", name)) }
                    }));
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                throw Validation(
                    "Argument '" + name + "' must not be empty.",
                    DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", Issues(Issue("Argument '" + name + "' must not be empty.", name)) }
                    }));
            }

            return text.Trim();
        }

        public static string OptionalString(IReadOnlyDictionary<string, object> arguments, string name)
        {
            object value;
            if (!arguments.TryGetValue(name, out value) || value == null)
            {
                return null;
            }

            string text = value as string;
            if (text == null)
            {
                throw Validation(
                    "Argument '" + name + "' must be a string.",
                    DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", Issues(Issue("Argument '" + name + "' must be a string.", name)) }
                    }));
            }

            return text.Trim();
        }

        public static bool GetBool(IReadOnlyDictionary<string, object> arguments, string name, bool defaultValue)
        {
            object value;
            if (!arguments.TryGetValue(name, out value) || value == null)
            {
                return defaultValue;
            }

            if (value is bool)
            {
                return (bool)value;
            }

            string text = value as string;
            bool parsed;
            if (text != null && bool.TryParse(text, out parsed))
            {
                return parsed;
            }

            throw Validation(
                "Argument '" + name + "' must be a boolean.",
                DetailsWithIssues(new Dictionary<string, object>
                {
                    { "issues", Issues(Issue("Argument '" + name + "' must be a boolean.", name)) }
                }));
        }

        public static int GetInt(IReadOnlyDictionary<string, object> arguments, string name, int defaultValue)
        {
            object value;
            if (!arguments.TryGetValue(name, out value) || value == null)
            {
                return defaultValue;
            }

            int parsed;
            if (TryToInt(value, out parsed))
            {
                return parsed;
            }

            throw Validation(
                "Argument '" + name + "' must be an integer.",
                DetailsWithIssues(new Dictionary<string, object>
                {
                    { "issues", Issues(Issue("Argument '" + name + "' must be an integer.", name)) }
                }));
        }

        public static Dictionary<string, object> RequireDictionary(IReadOnlyDictionary<string, object> arguments, string name)
        {
            object value;
            if (!arguments.TryGetValue(name, out value) || value == null)
            {
                throw Validation(
                    "Argument '" + name + "' is required and must be an object.",
                    DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", Issues(Issue("Argument '" + name + "' is required and must be an object.", name)) }
                    }));
            }

            Dictionary<string, object> dictionary = AsDictionary(value);
            if (dictionary == null)
            {
                throw Validation(
                    "Argument '" + name + "' must be an object.",
                    DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", Issues(Issue("Argument '" + name + "' must be an object.", name)) }
                    }));
            }

            return dictionary;
        }

        public static Dictionary<string, object> OptionalDictionary(IReadOnlyDictionary<string, object> arguments, string name)
        {
            object value;
            if (!arguments.TryGetValue(name, out value) || value == null)
            {
                return null;
            }

            Dictionary<string, object> dictionary = AsDictionary(value);
            if (dictionary == null)
            {
                throw Validation(
                    "Argument '" + name + "' must be an object.",
                    DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", Issues(Issue("Argument '" + name + "' must be an object.", name)) }
                    }));
            }

            return dictionary;
        }

        public static Dictionary<string, object> AsDictionary(object value)
        {
            if (value == null)
            {
                return null;
            }

            Dictionary<string, object> typed = value as Dictionary<string, object>;
            if (typed != null)
            {
                return typed;
            }

            IReadOnlyDictionary<string, object> readOnly = value as IReadOnlyDictionary<string, object>;
            if (readOnly != null)
            {
                Dictionary<string, object> copy = new Dictionary<string, object>();
                foreach (KeyValuePair<string, object> pair in readOnly)
                {
                    copy[pair.Key] = pair.Value;
                }

                return copy;
            }

            IDictionary dictionary = value as IDictionary;
            if (dictionary != null)
            {
                Dictionary<string, object> copy = new Dictionary<string, object>();
                foreach (DictionaryEntry entry in dictionary)
                {
                    if (entry.Key != null)
                    {
                        copy[Convert.ToString(entry.Key, CultureInfo.InvariantCulture)] = entry.Value;
                    }
                }

                return copy;
            }

            return null;
        }

        public static bool TryToInt(object value, out int result)
        {
            result = 0;
            if (value is int)
            {
                result = (int)value;
                return true;
            }

            if (value is long)
            {
                long l = (long)value;
                if (l >= int.MinValue && l <= int.MaxValue)
                {
                    result = (int)l;
                    return true;
                }

                return false;
            }

            if (value is double)
            {
                double d = (double)value;
                if (!double.IsNaN(d) && !double.IsInfinity(d) && d == Math.Truncate(d) && d >= int.MinValue && d <= int.MaxValue)
                {
                    result = (int)d;
                    return true;
                }

                return false;
            }

            if (value is float)
            {
                float f = (float)value;
                if (!float.IsNaN(f) && !float.IsInfinity(f) && f == Math.Truncate(f))
                {
                    result = (int)f;
                    return true;
                }

                return false;
            }

            string text = value as string;
            return text != null && int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
        }

        /// <summary>Stringifies a caller/decoded value for comparison and key matching.</summary>
        public static string Stringify(object value)
        {
            if (value == null)
            {
                return string.Empty;
            }

            if (value is bool)
            {
                return (bool)value ? "TRUE" : "FALSE";
            }

            if (value is DateTime)
            {
                return ((DateTime)value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }

            IFormattable formattable = value as IFormattable;
            if (formattable != null)
            {
                return formattable.ToString(null, CultureInfo.InvariantCulture);
            }

            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }
    }
}
