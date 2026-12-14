using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace CitechMcp.Core.Graphics
{
    /// <summary>
    /// One vertex of a multi-segment <b>Pipe</b> or <b>PolyLineV2</b>
    /// object (ticket #53, ADR-0021 §6). Coordinates are Int16 page
    /// pixels (<c>-32768..32767</c>), validated offline.
    /// </summary>
    public sealed class PidPoint
    {
        public PidPoint()
        {
        }

        public PidPoint(int x, int y)
        {
            X = x;
            Y = y;
        }

        public int X { get; set; }

        public int Y { get; set; }

        public Dictionary<string, object> ToDictionary()
        {
            return new Dictionary<string, object>
            {
                { "x", X },
                { "y", Y }
            };
        }
    }

    /// <summary>
    /// One pen of a live embedded <b>Trend Object</b> (ticket #53,
    /// ADR-0021 §6): an expression plus a TrueColor pen colour written
    /// through the 26-arg <c>PropertiesTrendPutEx</c>. <see cref="Index"/>
    /// is the zero-based COM slot (read-back); writes use list order.
    /// </summary>
    public sealed class TrendPen
    {
        public int Index { get; set; }

        /// <summary>True when <see cref="Index"/> was explicitly assigned (parsed or explicitly requested for slot placement).</summary>
        public bool HasExplicitIndex { get; set; }

        public string Expression { get; set; }

        /// <summary>TrueColor pen colour (direct RGB 0x00RRGGBB, optional flashing), or null for the default vivid colour.</summary>
        public GraphicsColorValue Color { get; set; }
    }

    /// <summary>
    /// Live <b>Trend Object</b> configuration (ticket #53, ADR-0021 §6):
    /// <c>PropertiesTrendPutEx(samples, pixelsPerSample, (expr,on,off) x 8)</c>.
    /// <see cref="Samples"/>/<see cref="PixelsPerSample"/> are nullable so
    /// <c>set_properties.trend</c> partial updates can preserve the
    /// existing values; <see cref="Pens"/> is null when omitted on a
    /// partial update (preserve) and empty when a placement carries no pens.
    /// </summary>
    public sealed class TrendProperties
    {
        public TrendProperties()
        {
            Pens = new List<TrendPen>();
        }

        /// <summary>Number of samples, 1..32767 when set (0/-1 silently remap to 2/3 in COM — ADR-0021 §6).</summary>
        public int? Samples { get; set; }

        /// <summary>Pixels per sample, 1..32 when set (0 crashes Graphics Builder with 0x800706BE — ADR-0021 §6).</summary>
        public int? PixelsPerSample { get; set; }

        public IReadOnlyList<TrendPen> Pens { get; set; }
    }

    /// <summary>
    /// Offline parsers/validators for ticket #53 shapes (ADR-0021 §6
    /// Spike-locked contracts): multi-vertex <c>points[]</c>, the
    /// <c>trend</c> block with its crash/remap guards, and the
    /// <c>import_image</c> path/extension/size guards. Invalid shapes
    /// fail with a message the mutation service wraps as
    /// <c>validation_failed</c> before any Graphics Builder call.
    /// </summary>
    public static class PidGeometryAndTrendParser
    {
        /// <summary>Maximum trend samples (ADR-0021 §6: 1..32767 stored verbatim).</summary>
        public const int MaxTrendSamples = 32767;

        /// <summary>Maximum pixels per sample accepted offline (ADR-0021 §6 via ticket #53: 1..32).</summary>
        public const int MaxPixelsPerSample = 32;

        /// <summary>Maximum trend pens (PropertiesTrendPutEx carries exactly 8 pen slots).</summary>
        public const int MaxTrendPens = 8;

        /// <summary>Maximum import_image file size in bytes (16 MB cap, ADR-0021 §6).</summary>
        public const long MaxImportImageBytes = 16L * 1024 * 1024;

        private static readonly int[] VividPenRgbs =
        {
            0x00FF0000, // red
            0x0000FF00, // green
            0x000000FF, // blue
            0x00FFFF00, // yellow
            0x00FF00FF, // magenta
            0x0000FFFF, // cyan
            0x00FF8000, // orange
            0x007F00FF  // violet
        };

        /// <summary>Default vivid TrueColor for a pen slot (cycles every 8 pens).</summary>
        public static GraphicsColorValue DefaultPenColor(int index)
        {
            int slot = ((index % VividPenRgbs.Length) + VividPenRgbs.Length) % VividPenRgbs.Length;
            int rgb = VividPenRgbs[slot];
            return GraphicsColorValue.FromRgb(rgb, rgb);
        }

        /// <summary>Default sample count for a fresh trend: the object width clamped to 1..32767 (ADR-0021 §6).</summary>
        public static int ResolveDefaultSamples(int width)
        {
            if (width < 1) return 1;
            return width > MaxTrendSamples ? MaxTrendSamples : width;
        }

        /// <summary>
        /// Box-width auto-fit for <c>place_trend</c> (ticket #65, ADR-0023;
        /// ADR-0022 Probe 3 proved <c>PropertiesTrendPutEx</c> resizes the
        /// Trend Object to <c>samples * pixels_per_sample</c> anchored at the
        /// fixed right edge). Derives the missing value(s) so the product
        /// fills <paramref name="requestedWidth"/> (or is the closest at or
        /// below it), always clamped to samples 1..32767 / pixels 1..32:
        /// neither explicit picks the largest divisor in {4, 3, 2} (else
        /// pixels=2, samples=max(1, width/2)); explicit pixels derives
        /// samples by floor division; explicit samples derives rounded
        /// pixels; both explicit are preserved (clamped).
        /// </summary>
        public static void ComputeAutoFitTrendSizing(
            int requestedWidth, int? explicitSamples, int? explicitPps,
            out int samples, out int pps)
        {
            int width = requestedWidth < 1 ? 1 : requestedWidth;

            if (explicitSamples.HasValue && explicitPps.HasValue)
            {
                samples = ClampInt(explicitSamples.Value, 1, MaxTrendSamples);
                pps = ClampInt(explicitPps.Value, 1, MaxPixelsPerSample);
                return;
            }

            if (explicitPps.HasValue)
            {
                pps = ClampInt(explicitPps.Value, 1, MaxPixelsPerSample);
                samples = ClampInt(width / pps, 1, MaxTrendSamples);
                return;
            }

            if (explicitSamples.HasValue)
            {
                samples = ClampInt(explicitSamples.Value, 1, MaxTrendSamples);
                pps = ClampInt((int)Math.Round((double)width / samples), 1, MaxPixelsPerSample);
                return;
            }

            foreach (int candidate in new[] { 4, 3, 2 })
            {
                if (width % candidate == 0)
                {
                    pps = candidate;
                    samples = ClampInt(width / candidate, 1, MaxTrendSamples);
                    return;
                }
            }

            if (width < 2)
            {
                pps = 1;
                samples = 1;
                return;
            }

            pps = 2;
            samples = ClampInt(Math.Max(1, width / 2), 1, MaxTrendSamples);
        }

        private static int ClampInt(int value, int minimum, int maximum)
        {
            if (value < minimum) return minimum;
            return value > maximum ? maximum : value;
        }

        // ------------------------------------------------------------------
        // points[]
        // ------------------------------------------------------------------

        public static bool TryParsePoints(object value, string field, int minimumCount, out List<PidPoint> points, out string error)
        {
            points = null;
            error = null;
            string prefix = "'" + field + "'";

            var typed = value as IEnumerable<PidPoint>;
            if (typed != null)
            {
                var typedList = new List<PidPoint>(typed);
                if (!ValidatePoints(typedList, minimumCount, field, out error))
                {
                    return false;
                }

                points = typedList;
                return true;
            }

            IEnumerable items = AsArray(value);
            if (items == null)
            {
                error = prefix + " must be an array of {x, y} point objects.";
                return false;
            }

            var parsed = new List<PidPoint>();
            int position = 0;
            foreach (object item in items)
            {
                IDictionary point = item as IDictionary;
                if (point == null)
                {
                    var typedPoint = item as PidPoint;
                    if (typedPoint == null)
                    {
                        error = prefix + "[" + position + "] must be an object with integer 'x' and 'y' fields.";
                        return false;
                    }

                    parsed.Add(new PidPoint(typedPoint.X, typedPoint.Y));
                    position++;
                    continue;
                }

                string unknown;
                if (RejectUnknownKeys(point, new[] { "x", "y" }, field + "[" + position + "]", out unknown))
                {
                    error = unknown;
                    return false;
                }

                object xValue;
                object yValue;
                int x;
                int y;
                if (!TryGet(point, "x", out xValue) || !FillAndDisplayAnimationParser.TryParseInt(xValue, out x))
                {
                    error = prefix + "[" + position + "].x must be an integer between -32768 and 32767 (Int16).";
                    return false;
                }

                if (!TryGet(point, "y", out yValue) || !FillAndDisplayAnimationParser.TryParseInt(yValue, out y))
                {
                    error = prefix + "[" + position + "].y must be an integer between -32768 and 32767 (Int16).";
                    return false;
                }

                if (x < short.MinValue || x > short.MaxValue)
                {
                    error = prefix + "[" + position + "].x=" + x + " is outside the Int16 range (-32768..32767).";
                    return false;
                }

                if (y < short.MinValue || y > short.MaxValue)
                {
                    error = prefix + "[" + position + "].y=" + y + " is outside the Int16 range (-32768..32767).";
                    return false;
                }

                parsed.Add(new PidPoint(x, y));
                position++;
            }

            if (!ValidatePoints(parsed, minimumCount, field, out error))
            {
                return false;
            }

            points = parsed;
            return true;
        }

        /// <summary>Count + Int16-bounds validation shared by the service parser and the bridge.</summary>
        public static bool ValidatePoints(IReadOnlyList<PidPoint> points, int minimumCount, string field, out string error)
        {
            error = null;
            if (points == null || points.Count < minimumCount)
            {
                error = "'" + field + "' requires at least " + minimumCount + " vertices; got "
                    + (points != null ? points.Count.ToString(CultureInfo.InvariantCulture) : "0") + ".";
                return false;
            }

            for (int i = 0; i < points.Count; i++)
            {
                PidPoint point = points[i];
                if (point == null)
                {
                    error = "'" + field + "[" + i + "]' must not be null.";
                    return false;
                }

                if (point.X < short.MinValue || point.X > short.MaxValue
                    || point.Y < short.MinValue || point.Y > short.MaxValue)
                {
                    error = "'" + field + "[" + i + "]' (" + point.X + ", " + point.Y
                        + ") is outside the Int16 range (-32768..32767).";
                    return false;
                }
            }

            return true;
        }

        // ------------------------------------------------------------------
        // trend block
        // ------------------------------------------------------------------

        public static bool TryParseSamples(object value, out int samples, out string error)
        {
            samples = 0;
            error = null;
            int parsed;
            if (!FillAndDisplayAnimationParser.TryParseInt(value, out parsed))
            {
                error = "'samples' must be an integer between 1 and 32767.";
                return false;
            }

            if (parsed < 1 || parsed > MaxTrendSamples)
            {
                error = "'samples'=" + parsed + " must be in range 1..32767 (between 1 and 32767; ADR-0021 §6: 0 and -1 silently "
                    + "remap to 2 and 3 inside Graphics Builder COM, so they are rejected offline and never sent).";
                return false;
            }

            samples = parsed;
            return true;
        }

        public static bool TryParsePixelsPerSample(object value, out int pixelsPerSample, out string error)
        {
            pixelsPerSample = 0;
            error = null;
            int parsed;
            if (!FillAndDisplayAnimationParser.TryParseInt(value, out parsed))
            {
                error = "'pixels_per_sample' must be an integer between 1 and 32.";
                return false;
            }

            if (parsed < 1 || parsed > MaxPixelsPerSample)
            {
                error = "'pixels_per_sample'=" + parsed + " must be between 1 and 32 (ADR-0021 §6: 0 crashes "
                    + "Graphics Builder with RPC 0x800706BE and must never be sent to COM; rejected offline).";
                return false;
            }

            pixelsPerSample = parsed;
            return true;
        }

        public static bool TryParseTrendPens(object value, string field, out List<TrendPen> pens, out string error)
        {
            pens = null;
            error = null;
            string prefix = "'" + field + "'";

            var typed = value as IEnumerable<TrendPen>;
            if (typed != null)
            {
                var typedList = new List<TrendPen>(typed);
                if (!ValidatePens(typedList, field, requireAtLeastOne: true, out error))
                {
                    return false;
                }

                pens = typedList;
                return true;
            }

            IEnumerable items = AsArray(value);
            if (items == null)
            {
                error = prefix + " must be an array of {expression, color?} pen objects (1..8 entries).";
                return false;
            }

            var parsed = new List<TrendPen>();
            int position = 0;
            foreach (object item in items)
            {
                IDictionary pen = item as IDictionary;
                if (pen == null)
                {
                    var typedPen = item as TrendPen;
                    if (typedPen == null)
                    {
                        error = prefix + "[" + position + "] must be an object with an 'expression' field.";
                        return false;
                    }

                    int typedSlot = typedPen.HasExplicitIndex || typedPen.Index != 0 ? typedPen.Index : position;
                    parsed.Add(new TrendPen
                    {
                        Index = typedSlot,
                        HasExplicitIndex = typedPen.HasExplicitIndex || typedPen.Index != 0,
                        Expression = typedPen.Expression,
                        Color = typedPen.Color ?? DefaultPenColor(typedSlot >= 0 && typedSlot < MaxTrendPens ? typedSlot : position)
                    });
                    position++;
                    continue;
                }

                string unknown;
                if (RejectUnknownKeys(pen, new[] { "expression", "color", "index" },
                    field + "[" + position + "]", out unknown))
                {
                    error = unknown;
                    return false;
                }

                object expressionValue;
                string expression = null;
                if (TryGet(pen, "expression", out expressionValue))
                {
                    expression = expressionValue as string;
                }

                if (string.IsNullOrWhiteSpace(expression))
                {
                    error = prefix + "[" + position + "].expression must be a non-empty string.";
                    return false;
                }

                int penIndex = position;
                object indexValue;
                if (TryGet(pen, "index", out indexValue) && indexValue != null)
                {
                    int suppliedIndex;
                    if (!FillAndDisplayAnimationParser.TryParseInt(indexValue, out suppliedIndex))
                    {
                        error = prefix + "[" + position + "].index must be an integer.";
                        return false;
                    }

                    penIndex = suppliedIndex;
                }

                GraphicsColorValue color = DefaultPenColor(penIndex >= 0 && penIndex < MaxTrendPens ? penIndex : position);
                object colorValue;
                if (TryGet(pen, "color", out colorValue) && colorValue != null)
                {
                    string colorError;
                    if (!GraphicsColorCodec.TryParse(colorValue, out color, out colorError))
                    {
                        error = prefix + "[" + position + "].color " + colorError;
                        return false;
                    }

                    if (color.IsPalette)
                    {
                        error = prefix + "[" + position + "].color must be a TrueColor \"#RRGGBB\" value "
                            + "(direct RGB 0x00RRGGBB with optional flashing); legacy palette integers are "
                            + "not supported for trend pens because PropertiesTrendPutEx writes direct-RGB I4 colours.";
                        return false;
                    }
                }

                parsed.Add(new TrendPen { Index = penIndex, HasExplicitIndex = true, Expression = expression, Color = color });
                position++;
            }

            if (!ValidatePens(parsed, field, requireAtLeastOne: true, out error))
            {
                return false;
            }

            pens = parsed;
            return true;
        }

        /// <summary>
        /// Parse a <c>set_properties.trend</c> block
        /// (<c>{samples?, pixels_per_sample?, pens?}</c>). Omitted fields
        /// stay null on the DTO so partial updates preserve existing values.
        /// </summary>
        public static bool TryParseTrendBlock(object value, out TrendProperties result, out string error)
        {
            result = null;
            error = null;
            if (value == null)
            {
                error = "'trend' must be an object with samples?, pixels_per_sample?, and pens; "
                    + "pass explicit null to clear the pens.";
                return false;
            }

            var typed = value as TrendProperties;
            if (typed != null)
            {
                return ValidateTrend(typed, out result, out error);
            }

            IDictionary dictionary = value as IDictionary;
            if (dictionary == null)
            {
                error = "'trend' must be an object with samples?, pixels_per_sample?, and pens.";
                return false;
            }

            string unknown;
            if (RejectUnknownKeys(dictionary, new[] { "samples", "pixels_per_sample", "pens" }, "trend", out unknown))
            {
                error = unknown;
                return false;
            }

            var dto = new TrendProperties();

            object fieldValue;
            if (TryGet(dictionary, "samples", out fieldValue) && fieldValue != null)
            {
                int samples;
                string samplesError;
                if (!TryParseSamples(fieldValue, out samples, out samplesError))
                {
                    error = "'trend' " + samplesError;
                    return false;
                }

                dto.Samples = samples;
            }

            if (TryGet(dictionary, "pixels_per_sample", out fieldValue) && fieldValue != null)
            {
                int px;
                string pxError;
                if (!TryParsePixelsPerSample(fieldValue, out px, out pxError))
                {
                    error = "'trend' " + pxError;
                    return false;
                }

                dto.PixelsPerSample = px;
            }

            if (TryGet(dictionary, "pens", out fieldValue) && fieldValue != null)
            {
                List<TrendPen> pens;
                if (!TryParseTrendPens(fieldValue, "trend.pens", out pens, out error))
                {
                    return false;
                }

                dto.Pens = pens;
            }
            else
            {
                dto.Pens = null; // omitted on a partial update: preserve existing pens
            }

            return ValidateTrend(dto, out result, out error);
        }

        /// <summary>
        /// Validate a typed trend DTO (direct bridge callers). Null
        /// samples/pixels mean "default/preserve" and are allowed here;
        /// any supplied value must satisfy the ADR-0021 §6 guards.
        /// </summary>
        public static bool ValidateTrend(TrendProperties dto, out TrendProperties result, out string error)
        {
            result = null;
            error = null;
            if (dto == null)
            {
                error = "'trend' must not be null.";
                return false;
            }

            if (dto.Samples.HasValue && (dto.Samples.Value < 1 || dto.Samples.Value > MaxTrendSamples))
            {
                string samplesError;
                TryParseSamples(dto.Samples.Value, out int ignored, out samplesError);
                error = "'trend' " + samplesError;
                return false;
            }

            if (dto.PixelsPerSample.HasValue
                && (dto.PixelsPerSample.Value < 1 || dto.PixelsPerSample.Value > MaxPixelsPerSample))
            {
                string pxError;
                TryParsePixelsPerSample(dto.PixelsPerSample.Value, out int ignored, out pxError);
                error = "'trend' " + pxError;
                return false;
            }

            if (dto.Pens != null && !ValidatePens(dto.Pens, "trend.pens", requireAtLeastOne: false, out error))
            {
                return false;
            }

            result = dto;
            return true;
        }

        private static bool ValidatePens(IReadOnlyList<TrendPen> pens, string field, bool requireAtLeastOne, out string error)
        {
            error = null;
            string prefix = "'" + field + "'";
            if (pens == null || (requireAtLeastOne && pens.Count == 0))
            {
                error = prefix + " must contain between 1 and " + MaxTrendPens + " pens (got 0).";
                return false;
            }

            if (pens.Count > MaxTrendPens)
            {
                error = prefix + " must contain at most " + MaxTrendPens + " pens; got " + pens.Count + ".";
                return false;
            }

            bool checkDuplicateIndices = false;
            for (int i = 0; i < pens.Count; i++)
            {
                TrendPen pen = pens[i];
                if (pen != null && (pen.HasExplicitIndex || pen.Index != 0))
                {
                    checkDuplicateIndices = true;
                    break;
                }
            }

            var seenIndices = checkDuplicateIndices ? new HashSet<int>() : null;
            for (int i = 0; i < pens.Count; i++)
            {
                TrendPen pen = pens[i];
                if (pen == null)
                {
                    error = prefix + "[" + i + "] must not be null.";
                    return false;
                }

                if (pen.Index < 0 || pen.Index >= MaxTrendPens)
                {
                    error = prefix + "[" + i + "].index must be between 0 and " + (MaxTrendPens - 1)
                        + "; got " + pen.Index + ".";
                    return false;
                }

                if (seenIndices != null && !seenIndices.Add(pen.Index))
                {
                    error = prefix + "[" + i + "].index (" + pen.Index + ") duplicates an earlier pen slot.";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(pen.Expression))
                {
                    error = prefix + "[" + i + "].expression must be a non-empty string.";
                    return false;
                }

                if (pen.Color != null && pen.Color.IsPalette)
                {
                    error = prefix + "[" + i + "].color must be a TrueColor \"#RRGGBB\" value "
                        + "(direct RGB 0x00RRGGBB with optional flashing); legacy palette integers are "
                        + "not supported for trend pens because PropertiesTrendPutEx writes direct-RGB I4 "
                        + "colours.";
                    return false;
                }
            }

            return true;
        }

        // ------------------------------------------------------------------
        // import_image path guards (ADR-0021 §6)
        // ------------------------------------------------------------------

        /// <summary>
        /// Offline guards for <c>import_image.file_path</c>: rooted
        /// absolute path to an existing regular file, extension
        /// allow-list (<c>.bmp/.jpg/.jpeg</c> only — <c>.png</c> raises a
        /// COM-blocking modal in Citect 2018 R2 <c>PageImport</c>), and
        /// the 16 MB size cap. Zero Builder calls on any failure.
        /// </summary>
        public static bool ValidateImportImagePath(string filePath, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(filePath))
            {
                error = "'import_image.file_path' is required and must be a rooted absolute path "
                    + "to an existing .bmp/.jpg/.jpeg image file.";
                return false;
            }

            string path = filePath.Trim();
            if (!Path.IsPathRooted(path))
            {
                error = "'import_image.file_path' '" + filePath + "' must be a rooted absolute path "
                    + "(relative paths are rejected before any Graphics Builder call).";
                return false;
            }

            string extension = (Path.GetExtension(path) ?? string.Empty).ToLowerInvariant();
            if (string.Equals(extension, ".png", StringComparison.Ordinal))
            {
                error = "'import_image.file_path' '" + filePath + "' has extension '.png', which is not supported: "
                    + "ADR-0021 §6 proved Citect 2018 R2 PageImport raises a COM-blocking modal dialog on .png "
                    + "('error reading from file') that blocks the COM call indefinitely. Convert the image "
                    + "to .bmp or .jpg first, then import again.";
                return false;
            }

            if (!string.Equals(extension, ".bmp", StringComparison.Ordinal)
                && !string.Equals(extension, ".jpg", StringComparison.Ordinal)
                && !string.Equals(extension, ".jpeg", StringComparison.Ordinal))
            {
                error = "'import_image.file_path' '" + filePath + "' has unsupported extension '" + extension
                    + "'; allowed extensions are .bmp, .jpg, .jpeg (ADR-0021 §6 Spike-verified allow-list).";
                return false;
            }

            if (Directory.Exists(path))
            {
                error = "'import_image.file_path' '" + filePath + "' points to a directory, not a regular file.";
                return false;
            }

            if (!File.Exists(path))
            {
                error = "'import_image.file_path' '" + filePath + "' does not exist (no such regular file).";
                return false;
            }

            long length;
            try
            {
                length = new FileInfo(path).Length;
            }
            catch (Exception ex)
            {
                error = "'import_image.file_path' '" + filePath + "' could not be inspected (" + ex.Message + ").";
                return false;
            }

            if (length > MaxImportImageBytes)
            {
                error = "'import_image.file_path' '" + filePath + "' is " + length
                    + " bytes, exceeding the 16 MB cap (" + MaxImportImageBytes + " bytes, ADR-0021 §6).";
                return false;
            }

            return true;
        }

        // ------------------------------------------------------------------
        // Shared helpers (mirroring the FillAndDisplay parser idiom)
        // ------------------------------------------------------------------

        private static IEnumerable AsArray(object value)
        {
            if (value == null || value is string || value is IDictionary) return null;
            return value as IEnumerable;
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
    }

    /// <summary>
    /// Inspect/mirror wire dictionaries for ticket #53 DTOs. Trend pens
    /// are emitted compactly: only pens with non-empty expressions,
    /// each as <c>{index, expression, color}</c> with the ticket #44
    /// colour wire shapes (palette int / "#RRGGBB" / flashing object).
    /// </summary>
    public static class PidGeometryAndTrendWire
    {
        public static Dictionary<string, object> PointToDictionary(PidPoint point)
        {
            return point != null ? point.ToDictionary() : null;
        }

        public static List<object> PointsToObjects(IReadOnlyList<PidPoint> points)
        {
            var result = new List<object>();
            if (points != null)
            {
                foreach (PidPoint point in points)
                {
                    if (point != null) result.Add(point.ToDictionary());
                }
            }

            return result;
        }

        public static Dictionary<string, object> TrendPenToDictionary(TrendPen pen)
        {
            if (pen == null) return null;
            var entry = new Dictionary<string, object>
            {
                { "index", pen.Index },
                { "expression", pen.Expression }
            };
            object color = FillAndDisplayAnimationWire.ColorValue(pen.Color);
            if (color != null) entry["color"] = color;
            return entry;
        }

        public static Dictionary<string, object> TrendToDictionary(TrendProperties trend)
        {
            if (trend == null) return null;
            var entry = new Dictionary<string, object>();
            if (trend.Samples.HasValue) entry["samples"] = trend.Samples.Value;
            if (trend.PixelsPerSample.HasValue) entry["pixels_per_sample"] = trend.PixelsPerSample.Value;

            var pens = new List<object>();
            if (trend.Pens != null)
            {
                foreach (TrendPen pen in trend.Pens)
                {
                    if (pen == null || string.IsNullOrEmpty(pen.Expression)) continue;
                    pens.Add(TrendPenToDictionary(pen));
                }
            }

            entry["pens"] = pens;
            return entry;
        }
    }
}
