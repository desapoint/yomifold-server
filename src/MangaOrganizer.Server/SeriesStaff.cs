using System.Text.RegularExpressions;

namespace MangaOrganizer.Server;

internal sealed record SeriesStaffCredit(string Name, string? Role, MetadataFieldOrigin Origin);
internal sealed record StaffCreditChange(string Name, string? Role);

[Flags]
internal enum StaffGroup
{
    Author = 1,
    Artist = 2,
    Other = 4,
    All = Author | Artist | Other,
}

internal static class SeriesStaff
{
    public static readonly IReadOnlyDictionary<string, StaffGroup> Fields = new Dictionary<string, StaffGroup>
    {
        ["author"] = StaffGroup.Author,
        ["artist"] = StaffGroup.Artist,
        ["credits"] = StaffGroup.Other,
    };

    private static readonly MetadataFieldOrigin Manual = new("manual");
    private static readonly MetadataFieldOrigin LegacyOrigin = new("legacy");

    public static string? Names(SeriesStaffCredit[] staff, StaffGroup group)
    {
        var names = staff.Where(credit => Group(credit.Role).HasFlag(group))
            .Select(credit => credit.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return names.Length == 0 ? null : string.Join(", ", names);
    }

    public static StaffGroup Group(string? role)
    {
        if (role is null) return StaffGroup.Other;
        StaffGroup group = 0;
        if (HasRole(role, @"story|writer|author|original (?:story|creator)")) group |= StaffGroup.Author;
        if (HasRole(role, @"art|artist|illustration|illustrator")) group |= StaffGroup.Artist;
        return group == 0 ? StaffGroup.Other : group;
    }

    private static bool HasRole(string role, string alternatives) =>
        Regex.IsMatch(role, $@"(?:^|&|/|\+|\band\b)\s*(?:{alternatives})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static SeriesStaffCredit[] Legacy(SeriesMetadata metadata)
    {
        var origins = metadata.FieldOrigins;
        var available = StaffGroup.All;
        if (metadata.ManualAuthor is not null) available &= ~StaffGroup.Author;
        if (metadata.ManualArtist is not null) available &= ~StaffGroup.Artist;
        var staff = new List<SeriesStaffCredit>();
        foreach (var credit in metadata.ProviderDetails?.Credits ?? [])
        {
            var groups = Group(credit.Role) & available;
            var matches = Fields.Where(field => (groups & field.Value) != 0)
                .GroupBy(field => origins?.GetValueOrDefault(field.Key) ?? LegacyOrigin);
            foreach (var match in matches)
                staff.AddRange(Select([new(credit.Name, credit.Role, match.Key)], match.Aggregate((StaffGroup)0, (result, field) => result | field.Value)));
        }
        if (!string.IsNullOrWhiteSpace(metadata.ManualAuthor)) staff.Add(new(metadata.ManualAuthor, "Story", Manual));
        if (!string.IsNullOrWhiteSpace(metadata.ManualArtist)) staff.Add(new(metadata.ManualArtist, "Art", Manual));
        return staff.Distinct().ToArray();
    }

    public static IEnumerable<SeriesStaffCredit> Select(IEnumerable<SeriesStaffCredit> staff, StaffGroup groups)
    {
        foreach (var credit in staff)
        {
            var group = Group(credit.Role);
            var selected = group & groups;
            if (selected == 0) continue;
            yield return selected == group ? credit : credit with { Role = selected == StaffGroup.Author ? "Story" : "Art" };
        }
    }

    public static SeriesMetadata PrepareWrite(SeriesMetadata? existing, SeriesMetadata metadata)
    {
        if (metadata.StaffEdits is { } edits)
        {
            var original = existing?.Staff ?? [];
            return metadata with
            {
                SavedStaff = edits.Select(edit =>
                    original.FirstOrDefault(credit => Same(edit, credit)) ?? new(edit.Name, edit.Role, Manual)
                ).ToArray(),
                ManualAuthor = null,
                ManualArtist = null,
            };
        }
        if (metadata.SavedStaff is not null || existing is null) return metadata;
        var saved = existing.Staff.AsEnumerable();
        var replaced = (metadata.ManualAuthor != existing.ManualAuthor ? StaffGroup.Author : 0) |
            (metadata.ManualArtist != existing.ManualArtist ? StaffGroup.Artist : 0);
        if (replaced != 0) saved = Select(saved, StaffGroup.All & ~replaced).Concat(Select(Legacy(metadata), replaced));
        return metadata with { SavedStaff = saved.ToArray() };
    }

    private static bool Same(StaffCreditChange edit, SeriesStaffCredit credit) =>
        string.Equals(edit.Name, credit.Name, StringComparison.Ordinal) && string.Equals(edit.Role, credit.Role, StringComparison.Ordinal);
}
