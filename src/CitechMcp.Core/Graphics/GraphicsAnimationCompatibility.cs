using System;
using System.Collections.Generic;
using CitechMcp.Core.Tools;

namespace CitechMcp.Core.Graphics
{
    /// <summary>
    /// Spike-locked object-type/animation compatibility (ticket #44,
    /// ADR-0020 Phase-0 Addendum §4). Centralizes the exact
    /// <c>AttributeClass()</c> strings observed live —
    /// <c>Set</c>, <c>Symbol</c>, <c>SquareV3</c>, <c>CircleV2</c>,
    /// <c>Line</c>, <c>Pipe</c>, <c>Text</c>, <c>Button</c>,
    /// <c>Genie</c> — plus the friendly aliases used by fakes/tests
    /// (<c>Rectangle</c>/<c>Square</c> → SquareV3, <c>Ellipse</c>/
    /// <c>Circle</c> → CircleV2, <c>Number</c> → Text (DrawNumber's
    /// class is also "Text"), <c>SymbolSet</c>/<c>symbol_set</c> → Set).
    ///
    /// Enforced restrictions (COM-verified): <c>symbol_set</c> only on
    /// <c>Set</c>; <c>display_states</c> only on <c>Text</c>.
    /// Product-semantics restriction (ticket #44): <c>fill_level</c> is
    /// rejected on Text/Button/Line and allowed on the fillable shapes
    /// (SquareV3/CircleV2/Pipe/Symbol/Set) and the unverified Genie.
    /// Every other animation category is allowed on all probed classes;
    /// the Genie row is spike-UNVERIFIED, so no Genie-specific rejection
    /// beyond the two locked restrictions is ever asserted. Unknown
    /// (unprobed) classes are not rejected beyond the named classes.
    /// </summary>
    public static class GraphicsAnimationCompatibility
    {
        public const string ClassSet = "Set";
        public const string ClassSymbol = "Symbol";
        public const string ClassSquareV3 = "SquareV3";
        public const string ClassCircleV2 = "CircleV2";
        public const string ClassLine = "Line";
        public const string ClassPipe = "Pipe";
        public const string ClassText = "Text";
        public const string ClassButton = "Button";
        public const string ClassGenie = "Genie";
        /// <summary>Exact <c>AttributeClass()</c> for polygon/polyline objects (ticket #53, ADR-0021 §6).</summary>
        public const string ClassPolyLineV2 = "PolyLineV2";
        /// <summary>Exact <c>AttributeClass()</c> for live embedded Trend Objects (ticket #53, ADR-0021 §6).</summary>
        public const string ClassTrend = "Trend";
        /// <summary>Exact <c>AttributeClass()</c> for imported images (ticket #53, ADR-0021 §6).</summary>
        public const string ClassBitmap = "Bitmap";
        /// <summary>Exact <c>AttributeClass()</c> for grouped objects (ADR-0021 §7).</summary>
        public const string ClassGroup = "Group";

        /// <summary>
        /// The <c>trend</c> property block (ticket #53). Not one of the
        /// ten V3.1 animation categories: it is gated strictly to
        /// <c>Trend</c>-class objects through <see cref="ValidateCore"/>.
        /// </summary>
        public const string CategoryTrend = "trend";

        public const string CategorySymbolSet = "symbol_set";
        public const string CategoryFillColorAnimation = "fill_color_animation";
        public const string CategoryFillLevel = "fill_level";
        public const string CategoryDisplayStates = "display_states";
        public const string CategoryMovement = "movement";
        public const string CategoryScaling = "scaling";
        public const string CategoryRotation = "rotation";
        public const string CategorySlider = "slider";
        public const string CategoryTouch = "touch";
        public const string CategoryAccess = "access";

        private static readonly string[] Categories =
        {
            CategorySymbolSet,
            CategoryFillColorAnimation,
            CategoryFillLevel,
            CategoryDisplayStates,
            CategoryMovement,
            CategoryScaling,
            CategoryRotation,
            CategorySlider,
            CategoryTouch,
            CategoryAccess
        };

        /// <summary>The ten V3.1 animation categories in spec order.</summary>
        public static IReadOnlyList<string> AnimationCategories
        {
            get { return Categories; }
        }

        /// <summary>
        /// Normalize a reported/friendly class string to the exact
        /// <c>AttributeClass()</c> name. Unknown values pass through
        /// trimmed (unprobed classes stay permissive — see class remarks).
        /// </summary>
        public static string NormalizeClass(string objectClass)
        {
            if (string.IsNullOrWhiteSpace(objectClass))
            {
                return null;
            }

            string trimmed = objectClass.Trim();
            switch (trimmed.ToLowerInvariant().Replace("-", "_"))
            {
                case "set":
                case "symbolset":
                case "symbol_set":
                    return ClassSet;
                case "symbol":
                    return ClassSymbol;
                case "squarev3":
                case "rectangle":
                case "square":
                    return ClassSquareV3;
                case "circlev2":
                case "ellipse":
                case "circle":
                    return ClassCircleV2;
                case "line":
                    return ClassLine;
                case "pipe":
                    return ClassPipe;
                case "text":
                case "number":
                case "drawnumber":
                case "draw_number":
                    return ClassText;
                case "button":
                    return ClassButton;
                case "genie":
                    return ClassGenie;
                case "polylinev2":
                case "polygon":
                case "polyline":
                    return ClassPolyLineV2;
                case "trend":
                    return ClassTrend;
                case "bitmap":
                    return ClassBitmap;
                case "group":
                    return ClassGroup;
                default:
                    return trimmed;
            }
        }

        /// <summary>Normalize an animation category wire name (aliases tolerated).</summary>
        public static string NormalizeCategory(string category)
        {
            if (string.IsNullOrWhiteSpace(category))
            {
                return null;
            }

            string normalized = category.Trim().ToLowerInvariant().Replace("-", "_");
            switch (normalized)
            {
                case "symbolset":
                    return CategorySymbolSet;
                case "fillcolour_animation":
                    return CategoryFillColorAnimation;
                case "display_value_states":
                case "displayvalue_states":
                    return CategoryDisplayStates;
                default:
                    return normalized;
            }
        }

        /// <summary>True when the (normalized) name is one of the ten animation categories.</summary>
        public static bool IsAnimationCategory(string category)
        {
            string normalized = NormalizeCategory(category);
            if (normalized == null) return false;
            foreach (string known in Categories)
            {
                if (string.Equals(known, normalized, StringComparison.Ordinal)) return true;
            }

            return false;
        }

        /// <summary>Compatibility verdict for one object class + animation category.</summary>
        public static bool IsCompatible(string objectClass, string category)
        {
            return ValidateCore(null, objectClass, category) == null;
        }

        /// <summary>
        /// Validation message naming the object's AN, class, and the
        /// disallowed animation category, or null when compatible.
        /// </summary>
        public static string Validate(int animationNumber, string objectClass, string category)
        {
            return ValidateCore(animationNumber, objectClass, category);
        }

        /// <summary>True when the class is exactly the live <c>Trend</c> object class (ticket #53).</summary>
        public static bool IsTrendClass(string objectClass)
        {
            return string.Equals(NormalizeClass(objectClass), ClassTrend, StringComparison.Ordinal);
        }

        private static string ValidateCore(int? animationNumber, string objectClass, string category)
        {
            string normalizedCategory = NormalizeCategory(category);
            if (normalizedCategory == null)
            {
                return null;
            }

            string normalizedClass = NormalizeClass(objectClass);
            string suppliedClass = string.IsNullOrWhiteSpace(objectClass) ? "(unknown)" : objectClass.Trim();
            string anText = animationNumber.HasValue
                ? "AN " + animationNumber.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + " "
                : string.Empty;

            // Ticket #53 (ADR-0021 §6): the trend block is not an
            // animation category, but it is gated strictly to
            // Trend-class objects exactly like symbol_set/display_states.
            if (string.Equals(normalizedCategory, CategoryTrend, StringComparison.Ordinal)
                && !string.Equals(normalizedClass, ClassTrend, StringComparison.Ordinal))
            {
                return "Object " + anText + "(class '" + suppliedClass + "') does not accept property '"
                    + CategoryTrend + "': trend applies only to Trend objects "
                    + "(AttributeClass 'Trend' from DrawTrend, ADR-0021 §6).";
            }

            if (!IsAnimationCategory(normalizedCategory))
            {
                return null;
            }

            if (string.Equals(normalizedCategory, CategorySymbolSet, StringComparison.Ordinal)
                && !string.Equals(normalizedClass, ClassSet, StringComparison.Ordinal))
            {
                return "Object " + anText + "(class '" + suppliedClass + "') does not accept animation '"
                    + CategorySymbolSet + "': symbol_set applies only to Set objects "
                    + "(AttributeClass 'Set' from DrawSymbolSet, ADR-0020 §4).";
            }

            if (string.Equals(normalizedCategory, CategoryDisplayStates, StringComparison.Ordinal)
                && !string.Equals(normalizedClass, ClassText, StringComparison.Ordinal))
            {
                return "Object " + anText + "(class '" + suppliedClass + "') does not accept animation '"
                    + CategoryDisplayStates + "': display_states applies only to Text-class objects "
                    + "(DrawText/DrawNumber, ADR-0020 §4).";
            }

            if (string.Equals(normalizedCategory, CategoryFillLevel, StringComparison.Ordinal)
                && (string.Equals(normalizedClass, ClassText, StringComparison.Ordinal)
                    || string.Equals(normalizedClass, ClassButton, StringComparison.Ordinal)
                    || string.Equals(normalizedClass, ClassLine, StringComparison.Ordinal)))
            {
                return "Object " + anText + "(class '" + suppliedClass + "') does not accept animation '"
                    + CategoryFillLevel + "': fill_level is rejected on Text/Button/Line objects and is "
                    + "allowed on fillable shapes (SquareV3/CircleV2/Pipe/PolyLineV2/Symbol/Set) and Genie (tickets #44/#53).";
            }

            return null;
        }

        /// <summary>Fail-fast guard for #45–#47: incompatible pairs fail validation_failed.</summary>
        public static void ThrowIfIncompatible(int animationNumber, string objectClass, string category)
        {
            string message = Validate(animationNumber, objectClass, category);
            if (message == null)
            {
                return;
            }

            var details = new Dictionary<string, object>
            {
                { "an", animationNumber },
                { "animation_number", animationNumber },
                { "object_class", string.IsNullOrWhiteSpace(objectClass) ? null : objectClass.Trim() },
                { "normalized_class", NormalizeClass(objectClass) },
                { "animation", NormalizeCategory(category) },
                { "category", NormalizeCategory(category) },
                { "reason", "incompatible_object_animation" }
            };
            throw new ToolException(ToolErrorCode.ValidationFailed, message, details);
        }
    }
}
