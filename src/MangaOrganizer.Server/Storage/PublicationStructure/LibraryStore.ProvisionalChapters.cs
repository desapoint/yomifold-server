using System.Globalization;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ProvisionalChapterTarget(long Slot, string? Chapter);

internal sealed partial class LibraryStore
{
    private sealed record NumberingEdit(long Slot, long Shift, string? Label);

    // Save only breakpoints and explicit labels. Large reported totals need no rows of their own.
    private const string ProvisionalNumberingSql = """
        , numbering_edits AS MATERIALIZED (
            SELECT slot, shift, label FROM provisional_chapter_number WHERE work_key = $work AND slot <= $provisionalTotal
        ), numbering_points AS (
            SELECT * FROM numbering_edits
            UNION ALL SELECT 1, 0, NULL WHERE NOT EXISTS (SELECT 1 FROM numbering_edits WHERE slot = 1)
        ), number_spans AS MATERIALIZED (
            SELECT slot, LEAD(slot, 1, $provisionalTotal + 1) OVER (ORDER BY slot) - 1 AS last_slot, shift, label
            FROM numbering_points
        ), estimated_read AS MATERIALIZED (
            SELECT mark.slot, CASE WHEN mark.slot = span.slot AND span.label IS NOT NULL THEN span.label
                ELSE CAST(mark.slot + span.shift AS TEXT) END AS chapter
            FROM provisional_chapter_read mark JOIN number_spans span ON mark.slot BETWEEN span.slot AND span.last_slot
            WHERE mark.owner_id = $owner AND mark.work_key = $work
        )
        """;

    private const string IdentifiedProvisionalSlotsSql = """
        , identified_slots(slot) AS MATERIALIZED (
            SELECT DISTINCT CAST(chapter AS INTEGER) - span.shift FROM absolute_labels JOIN number_spans span
            WHERE chapter = CAST(CAST(chapter AS INTEGER) AS TEXT)
                AND CAST(chapter AS INTEGER) BETWEEN span.slot + (span.label IS NOT NULL) + span.shift AND span.last_slot + span.shift
            UNION SELECT edit.slot FROM numbering_edits edit JOIN absolute_labels labels ON labels.chapter = edit.label
        )
        """;

    private static int ProvisionalChapterLimit(SqliteCommand command, int reported, IReadOnlySet<string>? confirmed = null)
    {
        if (reported <= 0 || confirmed is not null &&
            (!confirmed.Contains("0") || confirmed.Contains(reported.ToString(CultureInfo.InvariantCulture)))) return reported;

        command.Parameters.AddWithValue("$reportedLimit", reported);
        var terminal = confirmed is not null ? "" : """
            AND NOT EXISTS(SELECT 1 FROM local WHERE chapter = CAST($reportedLimit AS TEXT))
            AND NOT EXISTS(SELECT 1 FROM (
            """ + VerifiedChapterLabels + ") WHERE chapter = CAST($reportedLimit AS TEXT))";
        command.CommandText = "WITH local AS (" + ScopedGroupCoverage(true) + ") " +
            "SELECT EXISTS(SELECT 1 FROM local WHERE chapter = '0') " + terminal;
        if (Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0) return reported;

        // Local file evidence establishes the zero-based range without shifting existing numbered slots.
        // Keep the last slot if the owner already edited or marked it.
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM provisional_chapter_number WHERE work_key = $work AND slot = $reportedLimit)
                OR EXISTS(SELECT 1 FROM provisional_chapter_read WHERE work_key = $work AND slot = $reportedLimit);
            """;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0 ? reported - 1 : reported;
    }

    private static SortedDictionary<long, NumberingEdit> ReadNumberingEdits(SqliteCommand command)
    {
        command.CommandText = "SELECT slot, shift, label FROM provisional_chapter_number WHERE work_key = $work ORDER BY slot;";
        using var rows = command.ExecuteReader();
        var edits = new SortedDictionary<long, NumberingEdit>();
        while (rows.Read())
        {
            var slot = rows.GetInt64(0);
            edits.Add(slot, new(slot, rows.GetInt64(1), ReadText(rows, 2)));
        }
        if (!edits.ContainsKey(1)) edits.Add(1, new(1, 0, null));
        return edits;
    }

    private static NumberingEdit EditAt(SortedDictionary<long, NumberingEdit> edits, long slot)
        => edits.Values.Last(edit => edit.Slot <= slot);

    private static string ProvisionalLabel(SortedDictionary<long, NumberingEdit> edits, long slot)
    {
        var edit = EditAt(edits, slot);
        return edit.Slot == slot && edit.Label is { } label ? label : (slot + edit.Shift).ToString(CultureInfo.InvariantCulture);
    }

    private static long? ProvisionalSlot(SortedDictionary<long, NumberingEdit> edits, long total, string chapter)
    {
        long.TryParse(chapter, NumberStyles.None, CultureInfo.InvariantCulture, out var number);
        var points = edits.Values.TakeWhile(edit => edit.Slot <= total).ToArray();
        for (var i = 0; i < points.Length; i++)
        {
            var edit = points[i];
            var end = i + 1 < points.Length ? points[i + 1].Slot - 1 : total;
            if (edit.Label == chapter) return edit.Slot;
            var slot = number - edit.Shift;
            if (number > 0 && slot >= edit.Slot + (edit.Label is null ? 0 : 1) && slot <= end)
                return slot;
        }
        return null;
    }

    private static bool ValidProvisionalNumbering(SortedDictionary<long, NumberingEdit> edits, long total)
    {
        var points = edits.Values.TakeWhile(edit => edit.Slot <= total).ToArray();
        var endNumber = 0L;
        var labels = new HashSet<string>(StringComparer.Ordinal);
        var exactNumbers = new List<long>();
        foreach (var edit in points)
        {
            if (edit.Label is null) continue;
            if (!labels.Add(edit.Label)) return false;
            if (long.TryParse(edit.Label, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                exactNumbers.Add(number);
        }
        for (var i = 0; i < points.Length; i++)
        {
            var edit = points[i];
            var start = edit.Slot + (edit.Label is null ? 0 : 1);
            var end = i + 1 < points.Length ? points[i + 1].Slot - 1 : total;
            if (start > end) continue;
            if (start + edit.Shift <= endNumber ||
                exactNumbers.Any(number => number >= start + edit.Shift && number <= end + edit.Shift))
                return false;
            endNumber = end + edit.Shift;
        }
        return true;
    }

    private static HashSet<string> ReadNumberedChapterLabels(SqliteCommand command)
    {
        command.CommandText = ChapterCatalog(true) + " SELECT DISTINCT chapter FROM labels;";
        using var rows = command.ExecuteReader();
        var confirmed = new HashSet<string>(StringComparer.Ordinal);
        while (rows.Read()) confirmed.Add(rows.GetString(0));
        return confirmed;
    }

    public string? RenameProvisionalChapter(Guid root, string series, Guid owner, ProvisionalChapterTarget target, string label, bool shiftFollowing)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if ((!GroupExists(command, published: true) && !HasStoredSeriesMetadata(command)) || GroupHasActiveDeletion(command))
            return "This series changed. Refresh and try again.";
        var reported = ReadMetadata(command)?.TotalChapters ?? 0;
        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$owner", owner);
        var confirmed = ReadNumberedChapterLabels(command);
        var total = ProvisionalChapterLimit(command, reported, confirmed);
        if (target.Slot < 1 || target.Slot > total) return "This chapter is outside the reported count.";
        var edits = ReadNumberingEdits(command);
        var previous = ProvisionalLabel(edits, target.Slot);
        if (previous != target.Chapter || confirmed.Contains(previous))
            return "This chapter changed. Refresh the list and try again.";
        if (confirmed.Contains(label)) return $"Chapter {label} already has a confirmed label.";
        if (previous == label) return null;

        var updated = new SortedDictionary<long, NumberingEdit>(edits);
        var nextSlot = target.Slot + 1;
        var originalShift = EditAt(edits, target.Slot).Shift;
        updated[target.Slot] = new(target.Slot, originalShift, label);
        if (shiftFollowing && nextSlot <= total)
        {
            var next = EditAt(edits, nextSlot);
            var delta = (long)decimal.Floor(decimal.Parse(label, CultureInfo.InvariantCulture)) + 1 - (nextSlot + next.Shift);
            if (!updated.ContainsKey(nextSlot)) updated[nextSlot] = new(nextSlot, next.Shift, null);
            foreach (var edit in updated.Values.Where(edit => edit.Slot > target.Slot).ToArray())
                updated[edit.Slot] = edit with { Shift = edit.Shift + delta };
        }

        if (!ValidProvisionalNumbering(updated, total))
            return "This numbering overlaps another chapter. Choose a free number or rename just this chapter.";
        if (confirmed.Any(chapter => ProvisionalSlot(edits, total, chapter) != ProvisionalSlot(updated, total, chapter)))
            return "That shift would move a confirmed chapter. You can still rename just this chapter.";

        command.CommandText = "DELETE FROM provisional_chapter_number WHERE work_key = $work;";
        command.ExecuteNonQuery();
        var slot = command.Parameters.Add("$slot", SqliteType.Integer);
        var shift = command.Parameters.Add("$shift", SqliteType.Integer);
        var title = command.Parameters.Add("$label", SqliteType.Text);
        command.CommandText = "INSERT INTO provisional_chapter_number(work_key, slot, shift, label) VALUES ($work, $slot, $shift, $label);";
        foreach (var edit in updated.Values)
        {
            slot.Value = edit.Slot;
            shift.Value = edit.Shift;
            title.Value = (object?)edit.Label ?? DBNull.Value;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
        return null;
    }

    public bool SaveProvisionalChapterProgress(Guid root, string series, Guid owner, IReadOnlyList<ProvisionalChapterTarget> chapters, bool completed)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if ((!GroupExists(command, published: true) && !HasStoredSeriesMetadata(command)) || GroupHasActiveDeletion(command)) return false;
        var reported = ReadMetadata(command)?.TotalChapters ?? 0;
        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$owner", owner);
        var edits = ReadNumberingEdits(command);
        var confirmed = ReadNumberedChapterLabels(command);
        var total = ProvisionalChapterLimit(command, reported, confirmed);
        if (chapters.Any(chapter => chapter.Slot < 1 || chapter.Slot > total ||
            chapter.Chapter is null || chapter.Chapter != ProvisionalLabel(edits, chapter.Slot) || confirmed.Contains(chapter.Chapter))) return false;

        var slot = command.Parameters.Add("$slot", SqliteType.Integer);
        command.CommandText = completed
            ? "INSERT OR IGNORE INTO provisional_chapter_read(owner_id, work_key, slot) VALUES ($owner, $work, $slot);"
            : "DELETE FROM provisional_chapter_read WHERE owner_id = $owner AND work_key = $work AND slot = $slot;";
        foreach (var chapter in chapters)
        {
            slot.Value = chapter.Slot;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
        return true;
    }

    private static int ReadEstimatedChapterProgress(SqliteCommand command, int total)
    {
        if (total <= 0) return 0;
        command.Parameters.AddWithValue("$provisionalTotal", total);
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM provisional_chapter_read WHERE owner_id = $owner AND work_key = $work);
            """;
        if ((long)command.ExecuteScalar()! == 0) return 0;

        command.CommandText = ChapterCatalog(true, progressOnly: true, includeManualCompletion: true) + ProvisionalNumberingSql + """
            SELECT COUNT(*) FROM estimated_read estimate
            WHERE NOT EXISTS(SELECT 1 FROM catalog exact WHERE exact.chapter = estimate.chapter
                AND exact.canonical_id IS NOT NULL AND (exact.completed OR exact.manual_completed = 0));
            """;
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
