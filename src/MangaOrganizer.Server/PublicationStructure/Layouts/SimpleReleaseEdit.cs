namespace MangaOrganizer.Server;

internal sealed record SimpleReleaseEdit(ReleaseLayout Layout, string File, string Content, string Manifest, int Index,
    string Action, string? Volume = null, string? Label = null, int? Last = null);

internal sealed class SimpleChapterNumberConflict(string label)
    : InvalidOperationException($"Chapter {label} already exists in this volume.");

internal sealed class SimpleReleaseEditing(ReleaseLayout layout, IReadOnlyDictionary<string, MappingEdition> editions)
{
    private readonly List<ReleaseLayoutItem> items = [.. OrderedItems(layout)];
    private Dictionary<string, int>? positions;

    private int Position(string id)
    {
        positions ??= items.Select((item, index) => (item.Id, index)).ToDictionary(pair => pair.Id, pair => pair.index, StringComparer.Ordinal);
        return positions.GetValueOrDefault(id, -1);
    }

    internal ReleaseLayout Apply(SimpleReleaseEdit change, ReaderBook book, IReadOnlyDictionary<int, string> roles)
    {
        var reference = new PhysicalReleasePage(change.Content, change.Manifest, change.Index);
        if (change.Action == "attach")
        {
            if (items.Any(item => item.Page?.ContentId == change.Content)) throw new InvalidOperationException("This file already has pages in the layout.");
            var parent = Volume(change.Volume);
            items.AddRange(Enumerable.Range(0, book.Pages.Count).Select(index => new ReleaseLayoutItem(Id(), parent, "page", null, null,
                reference with { Index = index }, Role: roles.GetValueOrDefault(index))));
            return Result();
        }

        var pages = items.Where(item => item.Page is not null).ToArray();
        var at = Array.FindIndex(pages, item => item.Page == reference);
        if (at < 0) throw new InvalidOperationException("Add this file to the selected release or place its pages in Advanced first.");
        var source = pages[at];
        var current = Chapter(source);
        if (change.Action is "hide" or "show" or "extras" or "restore-folder")
        {
            var last = change.Last ?? change.Index;
            foreach (var page in pages.Where(page => page.Page is { } physical && physical.ContentId == change.Content &&
                physical.Manifest == change.Manifest && physical.Index >= change.Index && physical.Index <= last))
                Replace(page, page with { Extra = change.Action is "hide" or "extras" });
            return Result();
        }
        if (change.Action == "start")
        {
            if (current is not null && FirstPage(current) == source) throw new InvalidOperationException("A chapter already starts here.");
            var parent = current is not null ? current.ParentId : source.ParentId ?? Volume(change.Volume);
            if (current is not null && FirstPage(current)?.Page?.ContentId != change.Content && change.Volume is not null)
                parent = Volume(change.Volume);
            var label = BookNumbers.ChapterLabel(change.Label!);
            if (items.Any(item => item.Kind == "chapter" && item.ParentId == parent && SameNumber(item.Label, label)))
                throw new SimpleChapterNumberConflict(label);

            var (end, open) = Boundary(pages, at, current, change.Last);
            var node = new ReleaseLayoutItem(Id(), parent, "chapter", label, null,
                Open: open, FixedEnd: change.Last is not null && !open);
            items.Insert(Position(source.Id), node);
            positions = null;
            Move(pages.AsSpan(at, end - at), node.Id);
            if (current is { Open: true }) Replace(current, current with { Open = false });
            ClosePreviousOpen(pages, at, current);
            return Result();
        }

        if (current is null || FirstPage(current) != source) throw new InvalidOperationException("Select the start of a chapter.");
        if (change.Action == "remove")
        {
            var previous = PreviousChapter(pages, at, current);
            var chapterPages = pages.Where(page => page.ParentId == current.Id).ToArray();
            var canContinue = previous is { FixedEnd: false } && Compatible(pages, Math.Max(0, at - 1), at) &&
                chapterPages.All(page => SameEdition(pages[at - 1], page));
            Move(chapterPages, canContinue ? previous!.Id : current.ParentId);
            items.RemoveAt(Position(current.Id));
            positions = null;
            return Result();
        }

        var explicitLast = change.Action == "end" ? change.Last : null;
        var (lastIndex, remainsOpen) = Boundary(pages, at, current, explicitLast, reevaluate: true);
        var desired = pages.AsSpan(at, lastIndex - at);
        var retained = desired.ToArray().Select(page => page.Id).ToHashSet(StringComparer.Ordinal);
        Move(pages.Where(page => page.ParentId == current.Id && !retained.Contains(page.Id)).ToArray(), current.ParentId);
        Move(desired, current.Id);
        Replace(current, current with { Open = remainsOpen, FixedEnd = explicitLast is not null && !remainsOpen });
        return Result();
    }

    private (int End, bool Open) Boundary(ReleaseLayoutItem[] pages, int start, ReleaseLayoutItem? current, int? last, bool reevaluate = false)
    {
        var end = start + 1;
        for (; end < pages.Length; end++)
        {
            var next = pages[end];
            if (last is { } limit && (next.Page!.ContentId != pages[start].Page!.ContentId || next.Page.Index > limit)) break;
            if (!Compatible(pages, end - 1, end) || Chapter(next) is { } chapter && chapter.Id != current?.Id) break;
            if (!reevaluate && current is { Open: false } && next.ParentId != current.Id && last is null) break;
        }
        var reachedExplicit = last is { } requested && pages[end - 1].Page!.Index == requested;
        if (last is not null && !reachedExplicit)
            throw new InvalidOperationException("The ending crosses a chapter boundary or includes pages outside this layout.");
        var closed = reachedExplicit || end < pages.Length && Compatible(pages, end - 1, end) &&
            Chapter(pages[end]) is { } nextChapter && nextChapter.Id != current?.Id ||
            !reevaluate && current is { Open: false };
        return closed ? (end, false) : (start + 1, true);
    }

    private void ClosePreviousOpen(ReleaseLayoutItem[] pages, int at, ReleaseLayoutItem? current)
    {
        var previous = PreviousChapter(pages, at, current);
        if (previous is not { Open: true }) return;
        var begin = Array.FindIndex(pages, page => page.ParentId == previous.Id);
        if (begin < 0 || Enumerable.Range(begin + 1, at - begin - 1).Any(index =>
            !Compatible(pages, index - 1, index) || Chapter(pages[index]) is { } chapter && chapter.Id != previous.Id) ||
            !Compatible(pages, at - 1, at)) return;
        Move(pages.AsSpan(begin, at - begin), previous.Id);
        Replace(previous, previous with { Open = false });
    }

    private ReleaseLayoutItem? PreviousChapter(ReleaseLayoutItem[] pages, int at, ReleaseLayoutItem? current)
    {
        for (var index = at - 1; index >= 0 && Compatible(pages, index, index + 1); index--)
            if (Chapter(pages[index]) is { } found && found.Id != current?.Id) return found;
        return null;
    }

    private bool Compatible(ReleaseLayoutItem[] pages, int first, int next)
    {
        var left = pages[first];
        var right = pages[next];
        return left.Page!.ContentId == right.Page!.ContentId
            ? left.Page.Manifest == right.Page.Manifest && left.Page.Index + 1 == right.Page.Index
            : SameEdition(left, right);
    }

    private bool SameEdition(ReleaseLayoutItem left, ReleaseLayoutItem right) => left.Page!.ContentId == right.Page!.ContentId ||
        editions.TryGetValue(left.Page.ContentId, out var edition) && editions.TryGetValue(right.Page.ContentId, out var other) && edition.Matches(other);

    private ReleaseLayoutItem? Chapter(ReleaseLayoutItem page) =>
        page.ParentId is { } parent && Position(parent) is var index && index >= 0 && items[index].Kind == "chapter" ? items[index] : null;
    private ReleaseLayoutItem? FirstPage(ReleaseLayoutItem chapter) => items.FirstOrDefault(item => item.ParentId == chapter.Id && item.Page is not null);

    private string? Volume(string? label)
    {
        if (label is null) return null;
        var volume = items.FirstOrDefault(item => item.Kind == "volume" && SameNumber(item.Label, label));
        if (volume is not null) return volume.Id;
        var id = Id();
        items.Add(new(id, null, "volume", BookNumbers.Canonical(label), null));
        positions = null;
        return id;
    }

    private void Move(ReadOnlySpan<ReleaseLayoutItem> pages, string? parent)
    {
        foreach (var page in pages)
            if (page.ParentId != parent) Replace(page, page with { ParentId = parent });
    }

    private void Replace(ReleaseLayoutItem previous, ReleaseLayoutItem next)
    {
        var index = Position(previous.Id);
        if (index >= 0) items[index] = next;
    }

    private ReleaseLayout Result()
    {
        var byId = items.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var correspondence = layout.Correspondence?.Where(portion => byId.ContainsKey(portion.Node) && portion.Occurrences.All(id =>
            byId.TryGetValue(id, out var page) && page.ParentId == portion.Node && !page.Extra)).ToArray();
        return layout with { Items = [.. items], Correspondence = correspondence };
    }

    internal static IEnumerable<ReleaseLayoutItem> OrderedItems(ReleaseLayout layout)
    {
        var children = layout.Items.ToLookup(item => item.ParentId, StringComparer.Ordinal);
        return Walk(null);

        IEnumerable<ReleaseLayoutItem> Walk(string? parent)
        {
            foreach (var item in children[parent])
            {
                yield return item;
                if (item.Kind != "page") foreach (var child in Walk(item.Id)) yield return child;
            }
        }
    }

    private static bool SameNumber(string? left, string right) => left is not null && BookNumbers.IsNumber(left) &&
        BookNumbers.Canonical(left) == BookNumbers.Canonical(right);
    private static string Id() => Guid.NewGuid().ToString("N");
}
