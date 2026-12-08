using System.Net;
using System.Text.RegularExpressions;

namespace MangaOrganizer.Server;

internal static partial class MetadataDescriptions
{
    internal static string? ToPlainText(string? value)
    {
        if (value is null) return null;
        var text = WebUtility.HtmlDecode(value);
        text = DescriptionBreaks().Replace(text, "\n");
        return DescriptionFormatting().Replace(text, "").Trim();
    }

    [GeneratedRegex(@"<br\s*/?>|</(?:p|li|div)\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DescriptionBreaks();

    [GeneratedRegex(@"</?(?:p|i|b|em|strong|u|s|del|sup|sub|ol|ul|li|div|blockquote|a)\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DescriptionFormatting();
}
