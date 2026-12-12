using System.Globalization;

namespace BazaarHub.Services;

/// <summary>Single place for category defaults and cleanup.</summary>
public static class CategoryRules
{
    public const string Default = "General";

    /// <summary>
    /// Trims, collapses inner spaces and title-cases, so "shoes", "Shoes " and
    /// "SHOES" become one category. Returns null when blank.
    /// </summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var words = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return CultureInfo.InvariantCulture.TextInfo
            .ToTitleCase(string.Join(' ', words).ToLowerInvariant());
    }

    /// <summary>The normalized category, or <see cref="Default"/> when none is set.</summary>
    public static string OrDefault(string? value) => Normalize(value) ?? Default;
}
