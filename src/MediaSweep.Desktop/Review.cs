using System.IO;
using static MediaSweep.ReportWriter;

namespace MediaSweep.Desktop;

internal enum Category { Exact, Photos, Videos, Junk, Model, NotJunk, Processed, Errors, All, Rotation }
internal enum ReviewState { Pending, NotJunk, Processed }
internal readonly record struct FileDecision(ReviewState State, string? EditedPath = null, PhotoVersion? Replacement = null);

internal sealed record ResultRow(FileDto File, string CurrentPath, string Verdict, string Detail, bool Suggested,
    bool Selected, bool CanSelect, bool CanEdit, FileDecision Decision)
{
    public bool Selected { get; set; } = Selected;
    public bool NotJunk => Decision.State == ReviewState.NotJunk;
    public bool Processed => Decision.State == ReviewState.Processed;
    public bool CanCorrect => !Processed && (NotJunk || File.Junk >= 0.35 || File.Review?.Flagged == true);
    public bool CanProcess => Processed || (CanEdit && !NotJunk);
    public string? FlagReason => File.Review is { Flagged: true } finding ? finding.Reason : null;
    public string? EditedPath => Decision.EditedPath;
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
    public Dictionary<int, FileDecision> Decisions { get; }
    private readonly Dictionary<string, FileDto> _byPath;
    private readonly HashSet<int> _unsupportedFlags;
    private readonly HashSet<int> _staleMoves = [];
    private readonly List<FileDto> _rotations;
    private readonly Dictionary<string, string> _moved;
    private readonly Dictionary<string, string> _errors;

    public Review(ReportDto data, List<MoveBatch> moves, int[]? selection, Dictionary<int, FileDecision> decisions)
    {
        Data = data;
        Moves = moves;
        Decisions = decisions;
        _byPath = data.Files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        // Keep original findings and manual picks intact. Filter unsupported reasons once per opened scan.
        _unsupportedFlags = [];
        _rotations = [];
        foreach (var file in data.Files)
        {
            if (file.Review is not { Flagged: true } review) continue;
            if (review.Model == RotationDetector.Name || VisionFinding.HasEvidence(review.Reason, "orientation"))
                _rotations.Add(file);
            else if (!VisionFinding.HasEvidence(review.Reason))
                _unsupportedFlags.Add(file.Id);
        }
        _errors = data.Errors.ToDictionary(e => e.Path, e => e.Error, StringComparer.OrdinalIgnoreCase);
        _moved = new(StringComparer.OrdinalIgnoreCase);
        foreach (var e in moves.SelectMany(b => b.Entries).Where(e => !e.Restored))
            _moved.TryAdd(e.From, e.To);

        ProtectReplacements();
        var defaults = Groups.SelectMany(g => g.Items.Where(m => Suggested(g, m)).Select(m => m.Id));
        Selection = (selection ?? defaults).Where(id => id >= 0 && id < data.Files.Count && CanSelect(data.Files[id])).ToHashSet();
    }

    private IEnumerable<GroupDto> Groups => Data.Exact.Concat(Data.Similar).Concat(Data.Videos);

    // A Live Photo selection also moves the linked clip. Protect both paths into the move plan.
    private bool Resolved(int id) => Decisions.GetValueOrDefault(id) is { State: not ReviewState.Pending } or { Replacement: not null };

    private bool Protected(FileDto file) => _staleMoves.Contains(file.Id) || Resolved(file.Id) ||
        (file.Companion is { } path && _byPath.TryGetValue(path, out var clip) && Resolved(clip.Id));

    private void ProtectReplacements()
    {
        var replaced = Decisions.Where(pair => pair.Value.Replacement.HasValue).Select(pair => pair.Key).ToHashSet();
        if (replaced.Count == 0) return;
        _staleMoves.UnionWith(replaced);
        // An edited keeper can leave a previously redundant sibling as the last unedited copy.
        foreach (var group in Groups)
            if (group.Items.Any(item => replaced.Contains(item.Id)))
                foreach (var item in group.Items) _staleMoves.Add(item.Id);
        foreach (var file in Data.Files)
        {
            if (file.Companion is not { } path || !_byPath.TryGetValue(path, out var clip)) continue;
            if (_staleMoves.Contains(file.Id) || _staleMoves.Contains(clip.Id))
            {
                _staleMoves.Add(file.Id);
                _staleMoves.Add(clip.Id);
            }
        }
    }

    // Overlay the current file version for display and further edits. The scan snapshot stays intact.
    public FileDto CurrentFile(int id)
    {
        var file = Data.Files[id];
        return Decisions.GetValueOrDefault(id).Replacement is { } version
            ? file with { Size = version.Size, MTimeTicks = version.MTimeTicks, W = version.Width, H = version.Height,
                Review = null, Junk = 0, Reasons = [], Sharp = null }
            : file;
    }

    private bool CanSelect(FileDto file) => !Protected(file) && !_moved.ContainsKey(file.Path) && !_errors.ContainsKey(file.Path);

    public IEnumerable<FileDto> JunkFiles(int minScore) => Data.Junk.Select(id => Data.Files[id])
        .Where(f => !Resolved(f.Id) && f.Junk >= minScore / 100d);

    public IEnumerable<FileDto> ModelFlags => Data.Files.Where(f =>
        f.Review is { Flagged: true } review && review.Model != RotationDetector.Name &&
        !_unsupportedFlags.Contains(f.Id) && !Resolved(f.Id));

    public IEnumerable<FileDto> Rotations => _rotations.Where(f => !Resolved(f.Id) && !_moved.ContainsKey(f.Path));

    // History categories and All files are opt-in. Never open them as a substitute for pending work.
    public Category DefaultCategory(bool checkRotation, int minScore)
    {
        bool OpenGroup(GroupDto group) => group.Items.Any(m => m.Id != group.Keep && CanSelect(Data.Files[m.Id]));
        if (Rotations.Any()) return Category.Rotation;
        if (Data.Exact.Any(OpenGroup)) return Category.Exact;
        if (Data.Similar.Any(OpenGroup)) return Category.Photos;
        if (Data.Videos.Any(OpenGroup)) return Category.Videos;
        if (JunkFiles(minScore).Any()) return Category.Junk;
        if (ModelFlags.Any()) return Category.Model;
        if (Data.Errors.Count > 0) return Category.Errors;
        return checkRotation ? Category.Rotation : Category.Junk;
    }

    public IEnumerable<int> WithState(ReviewState state) =>
        Decisions.Where(pair => pair.Value.State == state).Select(pair => pair.Key);

    public IEnumerable<int> SelectionWithout(int id) => Selection.Where(i => i != id &&
        !string.Equals(Data.Files[i].Companion, Data.Files[id].Path, StringComparison.OrdinalIgnoreCase));

    public void SetDecision(int id, FileDecision decision)
    {
        bool replaced = decision.Replacement.HasValue && decision.Replacement != Decisions.GetValueOrDefault(id).Replacement;
        if (decision == default) Decisions.Remove(id);
        else Decisions[id] = decision;
        if (replaced) ProtectReplacements();
        if (Resolved(id)) Selection.RemoveWhere(i => Protected(Data.Files[i]));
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
            var decision = Decisions.GetValueOrDefault(f.Id);
            if (decision.Replacement.HasValue) f = CurrentFile(f.Id);
            // The editor and the detail pane both receive the projected file, never a dismissed reason.
            if (_unsupportedFlags.Contains(f.Id) || decision.State == ReviewState.NotJunk)
                f = f with { Review = null };
            var detail = new List<string>();
            if (moved) detail.Add("In quarantine · " + path);
            if (_errors.TryGetValue(f.Path, out var error)) detail.Add(error);
            if (_staleMoves.Contains(f.Id))
            {
                verdict = decision.Replacement.HasValue ? "Edited" : "Rescan";
                detail.Add(decision.Replacement.HasValue
                    ? "Saved over the original. Scan again to update matches and move suggestions."
                    : "A related photo was edited. Scan again before moving this file.");
            }
            if (decision.State != ReviewState.Pending)
            {
                var label = decision.State == ReviewState.Processed ? "Processed" : "Not junk";
                detail.Add(label + " · Excluded from pending moves.");
                verdict = label;
            }
            else
            {
                if (f.Reasons.Count > 0) detail.Add($"Junk score {f.Junk * 100:0} · {string.Join(", ", f.Reasons)}");
                if (f.Review is { Flagged: false } review) detail.Add($"{review.Model} · {review.Reason}");
                if (f.Companion is not null) detail.Add(Protected(f)
                    ? "The linked clip is excluded from moves. Undo that choice to move this pair."
                    : "Includes " + Path.GetFileName(f.Companion) + " when moved.");
            }
            return new(f, path ?? f.Path, moved ? "Quarantined" : verdict, string.Join("\n\n", detail),
                suggested, Selection.Contains(f.Id), CanSelect(f),
                f.Kind == "image" && !moved && !_errors.ContainsKey(f.Path), decision);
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
            Category.Rotation => Rotations,
            Category.NotJunk or Category.Processed => WithState(category == Category.Processed ? ReviewState.Processed : ReviewState.NotJunk)
                .Select(id => Data.Files[id]).OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase),
            Category.Errors => Data.Errors.Select(e => _byPath[e.Path]),
            _ => Data.Files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
        };
        return files.Where(Matches).Select(f => Row(f, category switch
        {
            Category.Junk => $"Score {f.Junk * 100:0}",
            Category.Model => "Model flag",
            Category.Rotation => "Needs rotation",
            Category.NotJunk => "Not junk",
            Category.Processed => "Processed",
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
