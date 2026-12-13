using System.Globalization;

namespace BazaarHub.Services;

/// <summary>Single place for category defaults and cleanup.</summary>
public static class CategoryRules
{
    public const string Default = "General";

    /// <summary>
    /// Trims, collapses inner spaces and capitalizes words that are fully lowercase,
    /// so "shoes" and "Shoes " become one category. Words with other capitals
    /// ("iPhone", "TV") are kept as typed. Returns null when blank.
    /// </summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var words = value
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(Capitalize);

        return string.Join(' ', words);
    }

    /// <summary>The normalized category, or <see cref="Default"/> when none is set.</summary>
    public static string OrDefault(string? value) => Normalize(value) ?? Default;

    /// <summary>True when the value is the default category, ignoring case.</summary>
    public static bool IsDefault(string? value) =>
        string.Equals(value, Default, StringComparison.OrdinalIgnoreCase);

    private static string Capitalize(string word) =>
        word == word.ToLowerInvariant()
            ? char.ToUpper(word[0], CultureInfo.InvariantCulture) + word[1..]
            : word;
}
