using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial record YomiCatalogFilters(SeriesFilters Series, string[] Categories, string[] Groups, string[] Artists,
    int? MinPages, int? MaxPages, long? AddedAfter, long? AddedBefore, bool Favorites, string? Sort)
{
    internal static YomiCatalogFilters? Parse(IQueryCollection query, string? search)
    {
        static string[] Terms(string input) => input.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        string[] Read(string key) => Terms(query[key].ToString());

        var keywords = Read("tags").Concat(Read("parodies").Select(term => Prefixed(term, "Parody")))
            .Concat(Read("characters").Select(term => Prefixed(term, "Character"))).ToArray();
        if (keywords.Any(term => term.Length < 2 && term.StartsWith('-'))) return null;
        var series = SeriesFilters.FromInput(search, false, keywords.Where(term => !term.StartsWith('-')),
            keywords.Where(term => term.StartsWith('-')).Select(term => term[1..].Trim()));
        var categories = Read("categories");
        var groups = Read("groups");
        var artists = Read("artists");
        var sort = query["sort"].ToString();
        var favorites = query["favorites"].ToString();
        if (series is null || !Valid(categories) || !Valid(groups) || !Valid(artists)
            || sort is not ("" or "title" or "title-desc" or "added" or "oldest-added" or "files")
            || favorites is not ("" or "true" or "false")
            || !Range(query["pages"].ToString(), age: false, out var minPages, out var maxPages)
            || !Range(query["added"].ToString(), age: true, out var ageMin, out var ageMax))
            return null;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return new(series, categories, groups, artists, (int?)minPages, (int?)maxPages,
            ageMax is { } maximum ? now - maximum : null, ageMin is { } minimum ? now - minimum : null,
            favorites == "true", sort.Length == 0 ? null : sort);
    }

    public bool NeedsDate => AddedAfter.HasValue || AddedBefore.HasValue;

    private static string Prefixed(string term, string label)
    {
        var excluded = term.StartsWith('-');
        var value = (excluded ? term[1..] : term).Trim();
        return value.Length == 0 ? "-" : (excluded ? "-" : "") + label + ": " + value;
    }

    private static bool Valid(string[] terms) => terms.Length <= 20 &&
        terms.All(term => term.Length <= 100 && term.TrimStart('-').Trim().Length > 0);

    private static bool Range(string input, bool age, out long? min, out long? max)
    {
        min = max = null;
        if (string.IsNullOrWhiteSpace(input)) return true;
        var match = Comparison().Match(input.Trim().ToLowerInvariant());
        if (!match.Success || !long.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            || number > 100_000 || (match.Groups[3].Length > 0) != age)
            return false;
        var unit = match.Groups[3].Value switch { "h" => 3600L, "d" => 86400L, "w" => 604800L, "m" => 2592000L, "y" => 31536000L, _ => 1L };
        var value = number * unit;
        switch (match.Groups[1].Value)
        {
            case ">": min = value + 1; break;
            case ">=": min = value; break;
            case "<": max = value - 1; break;
            case "<=": max = value; break;
            default: min = value; max = age ? value + unit - 1 : value; break;
        }
        return true;
    }

    [GeneratedRegex(@"^(<=|>=|<|>|=)?\s*([0-9]+)\s*([hdwmy]?)$", RegexOptions.CultureInvariant)]
    private static partial Regex Comparison();
}

internal sealed partial class LibraryStore
{
    private static string BindYomiCatalogFilters(SqliteCommand command, YomiCatalogFilters? filters)
    {
        if (filters is null) return "";
        const string members = """
            member.root_id = candidate.root_id AND member.library_key = candidate.series_key
            """;
        string FileSource(string joins) => " FROM published_members member JOIN library_file f ON f.root_id = member.root_id"
            + " AND f.series_key = member.series_key " + joins + " WHERE " + members + LibraryVisibility;
        string Match(string key, string[] terms, string values)
        {
            if (terms.Length == 0) return "";
            command.Parameters.AddWithValue(key, JsonSerializer.Serialize(terms.Select(term => new
            {
                Exclude = term.StartsWith('-'), Name = (term.StartsWith('-') ? term[1..] : term).Trim(),
            })));
            return " " + $$"""
                AND NOT EXISTS (SELECT 1 FROM json_each({{key}}) term
                    WHERE EXISTS (SELECT 1 FROM ({{values}}) labels WHERE tag_equals(labels.name, term.value ->> '$.Name'))
                        = (term.value ->> '$.Exclude'))
                """;
        }

        var sql = Match("$readerCategories", filters.Categories, """
            SELECT kind AS name FROM published_members member WHERE
            """ + " " + members + " UNION ALL SELECT m.provider_details ->> '$.Format' FROM published_members member"
            + " JOIN series_metadata m ON m.id = member.work_key WHERE " + members
            + " UNION ALL SELECT genre.value FROM published_members member"
            + " JOIN series_metadata m ON m.id = member.work_key, json_each(m.provider_details, '$.Genres') genre WHERE " + members);
        if (filters.Artists.Length > 0)
        {
            command.Connection!.CreateFunction<string?, bool>("reader_is_artist",
                role => SeriesStaff.Group(role).HasFlag(StaffGroup.Artist), isDeterministic: true);
            sql += Match("$readerArtists", filters.Artists, """
                SELECT credit.value ->> '$.Name' AS name FROM published_members member
                JOIN series_metadata m ON m.id = member.work_key,
                    json_each(COALESCE(m.staff_credits, m.provider_details -> '$.Credits')) credit
                WHERE reader_is_artist(credit.value ->> '$.Role') AND
                """ + " " + members + " UNION ALL SELECT m.manual_artist FROM published_members member"
                + " JOIN series_metadata m ON m.id = member.work_key WHERE " + members);
        }
        sql += Match("$readerGroups", filters.Groups, "SELECT tag.group_name AS name" +
            FileSource("JOIN release_tag tag ON tag.content_id = f.content_id"));

        if (filters.MinPages.HasValue || filters.MaxPages.HasValue)
        {
            var count = "(SELECT SUM(pages) FROM (SELECT DISTINCT content.id, content.archive_page_count AS pages"
                + FileSource("JOIN library_content content ON content.id = f.content_id") + "))";
            if (filters.MinPages is { } min) { command.Parameters.AddWithValue("$readerMinPages", min); sql += " AND " + count + " >= $readerMinPages"; }
            if (filters.MaxPages is { } max) { command.Parameters.AddWithValue("$readerMaxPages", max); sql += " AND " + count + " <= $readerMaxPages"; }
        }
        if (filters.AddedAfter is { } after)
        {
            command.Parameters.AddWithValue("$readerAddedAfter", after);
            sql += " AND unixepoch(candidate.addition_date) >= $readerAddedAfter";
        }
        if (filters.AddedBefore is { } before)
        {
            command.Parameters.AddWithValue("$readerAddedBefore", before);
            sql += " AND unixepoch(candidate.addition_date) <= $readerAddedBefore";
        }
        if (filters.Favorites)
            sql += " AND EXISTS (SELECT 1 FROM published_members member JOIN series_collection_item item"
                + " ON item.root_id = member.root_id AND item.series_key = member.series_key"
                + " JOIN series_collection collection ON collection.id = item.collection_id"
                + " WHERE collection.filters IS NULL AND tag_equals(collection.name, 'Favorites') AND " + members + ")";
        return sql;
    }
}
