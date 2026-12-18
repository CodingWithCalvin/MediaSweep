using System.CommandLine;
using MediaSweep;

// ---- scan -------------------------------------------------------------------------------------
var foldersArg = new Argument<string[]>("folders")
{
    Description = "One or more folders to scan (recursively).",
    Arity = ArgumentArity.OneOrMore,
};
var outOpt = new Option<string>("--out", "-o")
{
    Description = "Where to write report.html, analysis.csv and the analysis cache. Previews use the original files.",
    DefaultValueFactory = _ => "mediasweep-report",
};
var cacheOpt = new Option<string?>("--cache")
{
    Description = "Analysis cache file (default: <out>/cache.json). Re-runs only analyse new or changed files.",
};
var similarityOpt = new Option<int>("--similarity", "-s")
{
    Description = "How different two photos/videos may be and still count as 'similar' (perceptual-hash bits, 0-20). Lower = stricter.",
    DefaultValueFactory = _ => 10,
};
var junkOpt = new Option<int>("--junk-threshold", "-j")
{
    Description = "Junk score (0-100) at which a file counts as likely junk. The report lets you adjust this live.",
    DefaultValueFactory = _ => 50,
};
var threadsOpt = new Option<int>("--threads", "-t")
{
    Description = "Parallel workers. Lower this for spinning disks or network shares.",
    DefaultValueFactory = _ => Math.Max(2, Environment.ProcessorCount),
};
var noVideosOpt = new Option<bool>("--no-videos") { Description = "Skip videos entirely." };
var cloudOpt = new Option<bool>("--include-cloud-only")
{
    Description = "Include OneDrive/Dropbox files that are online-only. WARNING: this downloads every one of them.",
};
var excludeOpt = new Option<string[]>("--exclude", "-x")
{
    Description = "Skip paths containing this text (or under this absolute folder). Repeatable.",
    AllowMultipleArgumentsPerToken = true,
};
var ffmpegOpt = new Option<string?>("--ffmpeg") { Description = "Path to ffmpeg.exe if it isn't on PATH." };
var openOpt = new Option<bool>("--open") { Description = "Open the report in your browser when done." };

var scan = new Command("scan", "Analyse folders and write an HTML report of duplicates and likely junk. Never changes your files.")
{
    foldersArg, outOpt, cacheOpt, similarityOpt, junkOpt, threadsOpt, noVideosOpt, cloudOpt, excludeOpt, ffmpegOpt, openOpt,
};
scan.SetAction(async (pr, ct) =>
{
    var outDir = pr.GetValue(outOpt)!;
    var options = new ScanOptions(
        Roots: pr.GetValue(foldersArg)!,
        OutDir: outDir,
        CachePath: pr.GetValue(cacheOpt) ?? Path.Combine(outDir, "cache.json"),
        Similarity: Math.Clamp(pr.GetValue(similarityOpt), 0, 24),
        JunkThreshold: Math.Clamp(pr.GetValue(junkOpt), 0, 100),
        Threads: Math.Max(1, pr.GetValue(threadsOpt)),
        IncludeVideos: !pr.GetValue(noVideosOpt),
        IncludeCloudOnly: pr.GetValue(cloudOpt),
        Excludes: pr.GetValue(excludeOpt) ?? [],
        FfmpegPath: pr.GetValue(ffmpegOpt),
        OpenReport: pr.GetValue(openOpt));
    return await ScanCommand.RunAsync(options, ct);
});

// ---- quarantine ---------------------------------------------------------------------------------
var selectionArg = new Argument<string>("selection") { Description = "Text file of paths (one per line), as exported from the report." };
var toOpt = new Option<string>("--to") { Description = "Quarantine folder. Original folder structure is recreated inside it.", Required = true };
var dryRunOpt = new Option<bool>("--dry-run") { Description = "Show what would happen without moving anything." };
var quarantine = new Command("quarantine", "Move the selected files into a quarantine folder (reversible with 'undo').")
{
    selectionArg, toOpt, dryRunOpt,
};
quarantine.SetAction(pr => Quarantine.Run(pr.GetValue(selectionArg)!, pr.GetValue(toOpt)!, pr.GetValue(dryRunOpt)));

// ---- undo ---------------------------------------------------------------------------------------
var manifestArg = new Argument<string>("manifest") { Description = "The manifest-*.json written by 'quarantine'." };
var undoDryRunOpt = new Option<bool>("--dry-run") { Description = "Show what would happen without moving anything." };
var undo = new Command("undo", "Move quarantined files back to where they came from.") { manifestArg, undoDryRunOpt };
undo.SetAction(pr => Quarantine.Undo(pr.GetValue(manifestArg)!, pr.GetValue(undoDryRunOpt)));

var root = new RootCommand("MediaSweep: find duplicate and junk photos/videos, review them in a report, then quarantine what you don't want.")
{
    scan, quarantine, undo,
};

return await root.Parse(args).InvokeAsync();
