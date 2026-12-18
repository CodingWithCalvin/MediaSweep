using System.IO;
using static MediaSweep.ReportWriter;

namespace MediaSweep.Desktop;

internal enum Category { Exact, Photos, Videos, Junk, Model, NotJunk, Errors, All }

internal sealed record ResultRow(FileDto File, string CurrentPath, string Verdict, string Detail, bool Suggested,
    bool Selected, bool CanSelect, bool NotJunk)
{
    public bool Selected { get; set; } = Selected;
    public bool CanCorrect => NotJunk || File.Junk >= 0.35 || File.Review?.Flagged == true;
    public string Info => string.Join("  ·  ", new[]
    {
        File.W > 0 ? $"{File.W} × {File.H}" : null,
        ScanCommand.FormatBytes(File.Size),
        File.Kind == "video" ? $"{File.Dur:0.#} s" : null,
        File.Live ? "Live Photo" : null
    }.Where(t => t is not null));
}

internal sealed class Review
{
    public ReportDto Data { get; }
    public List<MoveBatch> Moves { get; }
    public HashSet<int> Selection { get; }
    public HashSet<int> NotJunk { get; }
    private readonly Dictionary<string, FileDto> _byPath;
    private readonly Dictionary<string, string> _moved;
    private readonly Dictionary<string, string> _errors;

    public Review(ReportDto data, List<MoveBatch> moves, int[]? selection, HashSet<int> notJunk)
    {
        Data = data;
        Moves = moves;
        NotJunk = notJunk;
        _byPath = data.Files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        _errors = data.Errors.ToDictionary(e => e.Path, e => e.Error, StringComparer.OrdinalIgnoreCase);
        _moved = new(StringComparer.OrdinalIgnoreCase);
        foreach (var e in moves.SelectMany(b => b.Entries).Where(e => !e.Restored))
            _moved.TryAdd(e.From, e.To);

        var defaults = Groups.SelectMany(g => g.Items.Where(m => Suggested(g, m)).Select(m => m.Id));
        Selection = (selection ?? defaults).Where(id => id >= 0 && id < data.Files.Count && CanSelect(data.Files[id])).ToHashSet();
    }

    private IEnumerable<GroupDto> Groups => Data.Exact.Concat(Data.Similar).Concat(Data.Videos);

    // A Live Photo selection also moves the linked clip. Protect both paths into the move plan.
    private bool Protected(FileDto file) => NotJunk.Contains(file.Id) ||
        (file.Companion is { } path && _byPath.TryGetValue(path, out var clip) && NotJunk.Contains(clip.Id));

    private bool CanSelect(FileDto file) => !Protected(file) && !_moved.ContainsKey(file.Path) && !_errors.ContainsKey(file.Path);

    public IEnumerable<FileDto> JunkFiles(int minScore) => Data.Junk.Select(id => Data.Files[id])
        .Where(f => !NotJunk.Contains(f.Id) && f.Junk >= minScore / 100d);

    public IEnumerable<FileDto> ModelFlags => Data.Files.Where(f => f.Review?.Flagged == true && !NotJunk.Contains(f.Id));

    public IEnumerable<int> SelectionWithout(int id) => Selection.Where(i => i != id &&
        !string.Equals(Data.Files[i].Companion, Data.Files[id].Path, StringComparison.OrdinalIgnoreCase));

    public void SetNotJunk(int id, bool notJunk)
    {
        if (notJunk)
        {
            NotJunk.Add(id);
            Selection.RemoveWhere(i => Protected(Data.Files[i]));
        }
        else NotJunk.Remove(id);
    }

    private bool Suggested(GroupDto group, MemberDto member) =>
        !Protected(Data.Files[member.Id]) && member.Id != group.Keep && (member.Dist is null ||
            member.Dist <= Data.Settings.NearIdentical && (member.Color ?? 0) <= Data.Settings.NearIdenticalColor);

    public List<ResultRow> Rows(Category category, string search, int minScore)
    {
        bool Matches(FileDto f) => f.Path.Contains(search, StringComparison.OrdinalIgnoreCase);

        ResultRow Row(FileDto f, string verdict, bool suggested = false)
        {
            var moved = _moved.TryGetValue(f.Path, out var path);
            var notJunk = NotJunk.Contains(f.Id);
            var detail = new List<string>();
            if (moved) detail.Add("In quarantine · " + path);
            if (_errors.TryGetValue(f.Path, out var error)) detail.Add(error);
            if (notJunk)
            {
                detail.Add("Marked as not junk. Undo this choice to allow moves.");
                if (category == Category.All) verdict = "Not junk";
            }
            else
            {
                if (f.Reasons.Count > 0) detail.Add($"Junk score {f.Junk * 100:0} · {string.Join(", ", f.Reasons)}");
                if (f.Review is { } review) detail.Add($"{review.Model} · {review.Reason}");
                if (f.Companion is not null) detail.Add(Protected(f)
                    ? "The linked clip is marked as not junk. Undo that choice to move this pair."
                    : "Includes " + Path.GetFileName(f.Companion) + " when moved.");
            }
            return new(f, path ?? f.Path, moved ? "Quarantined" : verdict, string.Join("\n\n", detail),
                suggested, Selection.Contains(f.Id), CanSelect(f), notJunk);
        }

        List<GroupDto>? groups = category switch
        {
            Category.Exact => Data.Exact, Category.Photos => Data.Similar, Category.Videos => Data.Videos, _ => null
        };
        if (groups is not null)
        {
            // A search hit keeps its siblings visible so the recommended copy stays in context.
            var rows = new List<ResultRow>();
            for (var i = 0; i < groups.Count; i++)
            {
                var group = groups[i];
                if (!group.Items.Any(m => Matches(Data.Files[m.Id]))) continue;
                foreach (var m in group.Items)
                {
                    var verdict = m.Id == group.Keep ? "Keep" : m.Dist is null ? "Copy" :
                        Suggested(group, m) ? "Near copy" : "Similar";
                    rows.Add(Row(Data.Files[m.Id], $"#{i + 1}  ·  {verdict}", Suggested(group, m)));
                }
            }
            return rows;
        }

        IEnumerable<FileDto> files = category switch
        {
            Category.Junk => JunkFiles(minScore),
            Category.Model => ModelFlags,
            Category.NotJunk => NotJunk.Select(id => Data.Files[id]).OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase),
            Category.Errors => Data.Errors.Select(e => _byPath[e.Path]),
            _ => Data.Files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
        };
        return files.Where(Matches).Select(f => Row(f, category switch
        {
            Category.Junk => $"Score {f.Junk * 100:0}",
            Category.Model => "Model flag",
            Category.NotJunk => "Not junk",
            Category.Errors => "Unreadable",
            _ => _errors.ContainsKey(f.Path) ? "Unreadable" : f.Kind == "video" ? "Video" : "Photo"
        })).ToList();
    }

    public List<MoveFile> SelectedFiles()
    {
        var ids = new HashSet<int>(Selection);
        foreach (int id in Selection)
        {
            if (Data.Files[id].Companion is { } path && _byPath.TryGetValue(path, out var clip) && !_moved.ContainsKey(path))
                ids.Add(clip.Id);
        }
        return ids.Order().Select(id => Data.Files[id])
            .Select(f => new MoveFile(f.Path, f.Size, f.MTimeTicks!.Value)).ToList();
    }

    public int EntireSets(List<MoveFile> files)
    {
        var paths = files.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Groups.Count(g => g.Items.Any(m => paths.Contains(Data.Files[m.Id].Path)) &&
            g.Items.All(m => paths.Contains(Data.Files[m.Id].Path) || _moved.ContainsKey(Data.Files[m.Id].Path)));
    }
}
