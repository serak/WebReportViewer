using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;

namespace WebReportViewer.Worker
{
    internal enum ValueKind
    {
        String,
        Number,
        Currency,
        Boolean,
        Date,
        DateTime,
        Time,
    }

    internal sealed class ParameterFormatException : Exception
    {
        public ParameterFormatException(string message) : base(message)
        {
        }
    }

    /// <summary>Converts between JSON values and the CLR values the Crystal engine expects.</summary>
    internal static class ParameterConverter
    {
        private static readonly DateTime TimeBase = new DateTime(1899, 12, 30);

        public static string TypeName(ValueKind kind)
        {
            switch (kind)
            {
                case ValueKind.Number: return "number";
                case ValueKind.Currency: return "currency";
                case ValueKind.Boolean: return "boolean";
                case ValueKind.Date: return "date";
                case ValueKind.DateTime: return "datetime";
                case ValueKind.Time: return "time";
                default: return "string";
            }
        }

        public static object ToEngineValue(object json, ValueKind kind, string parameterName)
        {
            if (json == null)
            {
                return null;
            }

            try
            {
                switch (kind)
                {
                    case ValueKind.Number:
                        return Convert.ToDouble(json, CultureInfo.InvariantCulture);
                    case ValueKind.Currency:
                        return Convert.ToDecimal(json, CultureInfo.InvariantCulture);
                    case ValueKind.Boolean:
                        return ToBoolean(json);
                    case ValueKind.Date:
                        return ToDateTime(json).Date;
                    case ValueKind.DateTime:
                        return ToDateTime(json);
                    case ValueKind.Time:
                        return ToTime(json);
                    default:
                        return Convert.ToString(json, CultureInfo.InvariantCulture);
                }
            }
            catch (Exception ex) when (ex is FormatException || ex is InvalidCastException || ex is OverflowException)
            {
                throw new ParameterFormatException(
                    "Parameter '" + parameterName + "' expects a " + TypeName(kind) + " value, but got '" +
                    Convert.ToString(json, CultureInfo.InvariantCulture) + "'.");
            }
        }

        public static object ToJsonValue(object value, ValueKind kind)
        {
            if (value == null || value is DBNull)
            {
                return null;
            }

            if (value is DateTime)
            {
                var dt = (DateTime)value;
                switch (kind)
                {
                    case ValueKind.Date: return dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    case ValueKind.Time: return dt.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                    default: return dt.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
                }
            }

            if (value is string || value is bool || value is int || value is long || value is double || value is decimal)
            {
                return value;
            }

            if (value is IConvertible)
            {
                switch (kind)
                {
                    case ValueKind.Number:
                    case ValueKind.Currency:
                        return Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                    case ValueKind.Boolean:
                        return Convert.ToBoolean(value, CultureInfo.InvariantCulture);
                }
            }

            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        /// <summary>A JSON array means "several values"; anything else is a single value.</summary>
        public static IList<object> AsList(object json)
        {
            var result = new List<object>();
            if (json is IEnumerable && !(json is string) && !(json is IDictionary<string, object>))
            {
                foreach (object item in (IEnumerable)json)
                {
                    result.Add(item);
                }
            }
            else
            {
                result.Add(json);
            }

            return result;
        }

        /// <summary>Returns true when the JSON value is a { from, to } range object.</summary>
        public static bool TryGetRange(object json, out object from, out object to, out bool includeFrom, out bool includeTo)
        {
            from = to = null;
            includeFrom = includeTo = true;
            var map = json as IDictionary<string, object>;
            if (map == null)
            {
                return false;
            }

            foreach (KeyValuePair<string, object> pair in map)
            {
                switch (pair.Key.ToLowerInvariant())
                {
                    case "from": from = pair.Value; break;
                    case "to": to = pair.Value; break;
                    case "includefrom": includeFrom = pair.Value == null || ToBoolean(pair.Value); break;
                    case "includeto": includeTo = pair.Value == null || ToBoolean(pair.Value); break;
                }
            }

            return true;
        }

        private static bool ToBoolean(object json)
        {
            var text = json as string;
            if (text != null)
            {
                switch (text.Trim().ToLowerInvariant())
                {
                    case "true": case "1": case "yes": case "on": return true;
                    case "false": case "0": case "no": case "off": return false;
                    default: throw new FormatException();
                }
            }

            return Convert.ToBoolean(json, CultureInfo.InvariantCulture);
        }

        private static DateTime ToDateTime(object json)
        {
            if (json is DateTime)
            {
                return (DateTime)json;
            }

            var text = json as string;
            if (text == null)
            {
                throw new FormatException();
            }

            // Values are wall-clock times: "2024-01-31" or "2024-01-31T10:30:00". Any offset is ignored
            // rather than converted, because Crystal date parameters carry no time zone.
            DateTimeOffset parsed = DateTimeOffset.Parse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal);
            return DateTime.SpecifyKind(parsed.DateTime, DateTimeKind.Unspecified);
        }

        private static DateTime ToTime(object json)
        {
            var text = json as string;
            if (text == null)
            {
                throw new FormatException();
            }

            text = text.Trim();
            TimeSpan time;
            if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out time) && time >= TimeSpan.Zero && time < TimeSpan.FromDays(1))
            {
                return TimeBase.Add(time);
            }

            return TimeBase.Add(ToDateTime(text).TimeOfDay);
        }
    }
}
