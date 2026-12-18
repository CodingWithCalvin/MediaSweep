# MediaSweep

**Find duplicate and accidental photos and videos, review them in a Windows desktop app, then move your picks to a reversible quarantine.**

[![License](https://img.shields.io/badge/License-MIT-yellow?style=for-the-badge)](LICENSE) [![Build](https://img.shields.io/github/actions/workflow/status/CodingWithCalvin/MediaSweep/build.yml?branch=main&style=for-the-badge&label=Build)](https://github.com/CodingWithCalvin/MediaSweep/actions/workflows/build.yml)

---

## Windows desktop app

Extract the **MediaSweep-Windows-x64** artifact from a Windows build and open **MediaSweep.Desktop.exe**. Keep the other files in the extracted folder. The build includes the .NET runtime. For video previews and visual matching, install ffmpeg and ffprobe on `PATH` before opening the app. Without them, videos still get exact duplicate checks.

To run from this checkout on Windows with the .NET 10 SDK, use `dotnet run --project src/MediaSweep.Desktop -c Release`. The first desktop build fetches the pinned [TinyLens orientation model](https://huggingface.co/tinylens/image-orientation-small) (22 MB) and checks its SHA-256 hash. Later builds reuse the copy in `artifacts/models`. Keep the published `Models` folder with the app.

1. Choose **New scan** and browse to one or more folders. **Scan name** defaults to the first folder’s name. Edit it if you like, then select **Start scan**. Subfolders and the built-in rotation check are on by default. Cloud-only files and optional AI review are off by default.
2. Follow **Progress** or cancel the scan. **Scan history** keeps each run, including its settings and activity. **Scan again** copies the name, folders, and checkboxes into a new scan. Change the options, including AI review, before starting. New runs use the current settings and reuse analysis for unchanged files.
3. **Results** opens on **Files with issues**. Each file appears once, with its duplicate or similarity matches, junk score, AI flag, rotation suggestion or read error. Matching sets include the suggested keeper for comparison. Search by filename or folder, adjust the minimum junk score, or choose **All files** to browse the entire scan.
4. In **Move preview**, check the full list, including linked Live Photo clips. Choose a dedicated new, empty, or existing MediaSweep quarantine folder. Confirm **Move to quarantine** to move files. The app checks sizes and modification times, skips changed or missing files, and shows individual failures. It does not overwrite occupied paths.
5. To restore files, reopen that scan, go to **Move preview**, choose the move by date and select **Undo move**. If the original location is occupied, the file stays in quarantine. Resolve the conflict and retry. Each move also writes a CLI-compatible manifest.
6. Choose **Complete & archive** to hide a finished scan from history while keeping its reports, selections and undo options. Earlier completed scans are archived too. Turn on **Show archived** in the sidebar to see archived scans at the top of the list, newest first. Select a scan and choose **Reopen scan** to return it to active history.
7. To permanently remove an active or archived scan, select it and choose **Delete scan…**. Confirming removes its history, reports, selections and in-app undo options. Original, edited and quarantined files stay in place, along with quarantine manifests and shared **Not junk** and **Processed** decisions. Archive the scan if you want to keep **Undo move** available.

### Review and edit photos

Select a thumbnail to enlarge it. Use **Previous** and **Next** or the arrow keys to compare files. Press **Esc** to return to the gallery. **Open file** opens the original or plays a video. Thumbnails and sampled video frames load on demand.

Green stars mark suggested keepers. Red borders show files selected for quarantine. Extra exact copies and near-identical re-saves start checked. AI flags and junk scores alone never select a file. In the duplicate and similarity tabs, **Keep ★ only** selects the other available files in that set for quarantine. **Keep all** clears the set’s picks. Picks are saved across categories and restarts.

Open a photo in **Results → AI flags** to read **Why flagged**. Dogs, other pets and people can be the subject even when they fill the frame or hide the background. An obstruction flag needs evidence of something covering the camera, such as a finger over the lens. MediaSweep filters out captions and copied instructions when displaying saved findings and preparing new reports.

**Check photo rotation** works offline without Ollama or llama.cpp. It uses the displayed photo after applying orientation metadata. The built-in model checks the original preview and a proposed 90° or 180° correction. Both checks must score at least 65% in favor of the turn and the corrected upright view respectively. This can miss ambiguous photos. Suggestions appear in **Files with issues** and **Needs rotation**. Open a thumbnail and select **Rotate photo…** to turn the photo and save it. To rotate a photo manually, choose **All files**, open it and select **Edit photo**.

For scans made before the built-in checker, choose **Scan again** and leave **Check photo rotation** checked. You can turn off **AI review** for a faster scan. The two checks have separate caches. A rotation suggestion takes priority, so the optional model skips that photo.

Choose **Edit photo** to rotate in 90° steps, drag a crop, or adjust brightness, contrast and saturation. Drag inside the crop frame to move it. Switch between **Original** and **Edited** to compare, or use **Reset all** to start over.

**Save over original…** keeps the filename, folder and format. Make an edit, leave the original format selected, and confirm the replacement. MediaSweep checks the finished image and confirms the source still matches the scan before replacing it. There is no backup or undo. The editor re-encodes the full-resolution result at 8 bits per channel. It attempts to preserve capture information, but quality and metadata can change. Scan again to update duplicate groups and move suggestions affected by the edit.

**Save a copy…** creates a separate file without the original metadata. It defaults to the original format when available. Use this option to convert formats or edit a readable photo without a matching encoder, such as a RAW file. The editor supports JPEG, PNG, WebP, TIFF, BMP, single-frame GIF and AVIF. Animated and multi-page files cannot be edited. JPEG places transparent areas on white.

**Mark original as processed** is checked by default. When you replace a photo, the decision follows the updated file across scans. You can also choose **Mark processed** without editing. Choose **Processed** to find it again, **Open edit** for a separately saved copy, or **Reopen photo** to return it to review. Reopening does not undo an edit. Saved copies are independent files and may appear in later scans of their folder.

**Review from the gallery.** Use **Not junk** on a thumbnail to dismiss a junk, rotation or AI finding, or **Mark processed** to finish reviewing a photo. Both actions are also available in the enlarged preview. To reverse a decision, choose **Not junk → Undo not junk** or **Processed → Reopen photo** on the corresponding thumbnail.

The app remembers decisions across scans for the same path, size and modification time. New scans skip both model checks for files marked **Not junk** or **Processed**. These files are protected from pending moves. They remain accessible through their history filters, **All files** and related duplicate groups. Undo restores findings available in that scan. Scan again to run checks skipped during the dismissal.

**Open report** opens the HTML snapshot with decisions applied at scan time. Later decisions affect the desktop view and future scans. **Report folder** also contains `analysis.csv` with raw measurements. Desktop previews follow moves recorded in the same scan. Standalone HTML uses original paths and has its own selection.

### Local storage

The Windows app stores settings, scan history, file analysis, AI findings, review decisions, edited copy paths, selections, and move and undo history in `%LOCALAPPDATA%\MediaSweep\mediasweep.db`. SQLite runs inside the app. You can see the database location in **Settings**.

On first launch, MediaSweep imports the previous JSON files into SQLite. It leaves those files in place for recovery. Later launches use the database. The first launch may take longer for large libraries.

HTML and CSV reports remain in the `runs` folder. Quarantine manifests stay alongside the moved files for CLI use. Photos, videos, and model downloads stay on disk, and thumbnails stay in memory. Close the app before backing up the MediaSweep folder. Keep it private because it contains paths and review notes.

### Optional local photo review

In **Settings → Local models**, choose an engine and save its settings. The setup and Windows controls follow Mutt Stack’s Scout. MediaSweep uses the selected vision model to check for covered lenses, pocket shots and accidental framing. The built-in rotation checker needs no setup.

- **Managed llama.cpp** — Choose **llama.cpp** and **Let MediaSweep launch llama-server**. Choose a model storage folder. To prepare the bundled profile, enable model and runtime downloads and experimental models, then click **Download / verify profile and runtime**. This downloads a pinned [SmolVLM 500M model and vision projector](https://huggingface.co/ggml-org/SmolVLM-500M-Instruct-GGUF/tree/72e986006ef53e37cdd3f6d4241c90b0f01df376) (546 MB) and [llama.cpp b11908](https://github.com/ggml-org/llama.cpp/releases/tag/b11908). MediaSweep verifies sizes and SHA-256 hashes. Downloads at scan time require separate opt-in. The managed server starts for review and stops afterward.
- **Custom GGUF files** — Select a vision model and its matching `mmproj` file. Prepare the runtime with the runtime-only button. Compatibility depends on the pair. Zero GPU layers selects CPU. Positive values use Vulkan and require a compatible driver. Generation threads, prompt threads, context size, and request timeout are configurable.
- **Existing llama.cpp** — Select **Use a running server on this PC** and its loopback port. Use a trusted local, vision-enabled llama-server with its matching projector.
- **Ollama** — Install [Ollama for Windows](https://ollama.com/download/windows), choose **Start or check Ollama**, then select an installed vision model. **Download Gemma 3 4B** optionally prepares [Gemma 3 4B](https://ollama.com/library/gemma3:4b) through Ollama. The app checks for local vision capability on port 11434.

Enable **AI review for this scan** only when you want it. The app sends reduced JPEGs with metadata stripped to the selected local server. It has no cloud fallback. **Skip AI review** keeps completed checks and finishes the normal report. A model failure also leaves the standard results available. Model suggestions are experimental. Check **AI flags** and the explanation for each photo before deciding.

If llama.cpp reports a length limit, MediaSweep retries that photo once with more room for the answer. If a reply is still incomplete, MediaSweep leaves that photo unreviewed and continues with the next one. **Progress** lists the first five skipped photos and their reasons. Three consecutive request timeouts stop AI review. Choose **Scan again** with AI review enabled to retry missing checks. Managed models reuse successful checks for unchanged previews. An existing llama.cpp server can change models, so its answers are reused only within a single scan.

## ✨ Features

- 🔁 **Exact duplicates**: byte-identical files anywhere in the tree (size → head/tail hash → SHA-256, so big videos are only fully read when needed)
- 🖼️ **Similar photos**: resized/re-saved copies (WhatsApp, Facebook, exports), edits, and burst shots, via a 64-bit DCT perceptual hash plus a colour check
- 🎞️ **Similar videos**: re-encoded or downscaled copies, matched on 6 sampled frames plus duration
- 🗑️ **Likely junk**, each with plain-English reasons:
  - ⚫ black / white / blank frames, very dark or overexposed shots
  - 🌫️ out of focus (fine-vs-coarse edge energy) and motion blur (directional detail)
  - 🧶 featureless surfaces: carpet, floor, wall, ceiling, finger over the lens (same texture everywhere, no scene layout)
  - 📸 "much blurrier than a similar shot" (the bad take of a burst)
  - 🎥 pocket videos, featureless videos, accidental sub-2-second taps
  - 💔 damaged/truncated files that only partly decode
- ⭐ **Suggests the copy to keep**: highest resolution, then sharpest, then EXIF-bearing original, and avoids names like `- Copy` / `(1)`
- 📱 **Understands iPhone Live Photos**: the ~3s `.MOV` next to a `.HEIC`/`.JPG` isn't flagged as an accidental clip, and is quarantined together with its photo
- ☁️ **OneDrive/Dropbox safe**: online-only files are skipped by default, so a scan doesn't trigger a 200 GB download
- ⚡ **Incremental**: results are cached by path + size + modified time, so a re-scan only analyses new or changed files
- 🧾 **Formats**: JPEG, PNG, HEIC/HEIF, AVIF, WebP, GIF, BMP, TIFF, camera RAW (DNG, CR2/CR3, NEF, ARW, ORF, RW2, RAF…) via ImageMagick; MP4, MOV, MKV, AVI, WMV, 3GP, MTS… via ffmpeg

## 🛠️ Optional command-line installation

Requirements:

- 📦 .NET 10 SDK
- 🎬 ffmpeg on `PATH` for video analysis (optional; without it videos only get exact-duplicate checks): `winget install Gyan.FFmpeg`

Install as a global `dotnet` tool from a clone of this repository (or from the `MediaSweep-nupkg` artifact of any CI run):

```powershell
dotnet pack src/MediaSweep -c Release -o nupkg
```

```powershell
dotnet tool install -g CodingWithCalvin.MediaSweep --add-source ./nupkg
```

Or run it without installing:

```powershell
dotnet run --project src/MediaSweep -c Release -- scan "D:\Photos"
```

## 🚀 Command-line usage

1. **Scan** one or more folders. This only reads; it writes a report folder.

   ```powershell
   mediasweep scan "D:\Photos" "$env:USERPROFILE\Pictures" --out "D:\mediasweep-report" --open
   ```

2. **Review** `report.html` in a local browser with access to the scanned folders. Tabs: *Exact duplicates*, *Similar photos*, *Similar videos*, *Likely junk*, *Unreadable*.
   - The grid and enlarged view load photos and videos directly from their original paths. MediaSweep writes no thumbnails or embedded media. The report folder contains `report.html`, `analysis.csv` and, by default, `cache.json`.
   - Keep the originals accessible, including any network drives. A hosted or sandboxed viewer can block local files. For formats your browser cannot display, use the original path shown in the report.
   - ✅ Extra exact copies and near-identical re-saves are pre-selected; burst shots, edits and junk are left for you to pick.
   - 🔍 Click a thumbnail to see it large (or play the video).
   - 🎚️ On *Likely junk*, drag the minimum score to widen or narrow the list, then *Select all shown*.
   - ⚠️ A set shows a warning if you've selected every copy of it.
   - 💾 Your picks are remembered if you close and reopen the report.

3. **Export selection…** saves `mediasweep-selection.txt` to Downloads and shows the command for the next step.

4. **Quarantine** the selected files. They are moved (not deleted) into a folder that mirrors their original paths:

   ```powershell
   mediasweep quarantine "$env:USERPROFILE\Downloads\mediasweep-selection.txt" --to "D:\MediaSweep-Quarantine" --dry-run
   ```

   ```powershell
   mediasweep quarantine "$env:USERPROFILE\Downloads\mediasweep-selection.txt" --to "D:\MediaSweep-Quarantine"
   ```

5. **Changed your mind?** Every quarantine run writes a manifest:

   ```powershell
   mediasweep undo "D:\MediaSweep-Quarantine\manifest-20261209-132541.json"
   ```

   When you're satisfied, delete the quarantine folder yourself (or keep it as a backup).

🎉 Re-run step 1 any time; only new files are analysed. Report and quarantine folders are automatically excluded from scans.

## 🔍 How it decides

Every photo (and 6 frames of every video) is decoded at ~640px and measured:

| Signal | What it catches |
|---|---|
| 📊 Luminance percentiles | black, white, blank, very dark, washed-out frames |
| 🔬 Laplacian energy of the 2nd-sharpest tile (6×6 grid) | "nothing in focus anywhere", while a sharp face with a blurry background still passes |
| 🌫️ Edge energy at full vs half resolution | out-of-focus shots, independent of contrast or how busy the scene is |
| ↔️ Weakest vs strongest directional detail | motion blur (detail smeared out in one direction) |
| 🧶 Tile-to-tile texture and colour variation | carpet, floors, walls, ceilings, fingers: the same texture everywhere |
| 🧬 Perceptual hash + 4×4 colour grid | duplicates that aren't byte-identical; colour tells re-saves (pre-selected) from edits (not) |

Signals combine as independent probabilities into a 0–100 junk score.

## 🎛️ Tuning

- 🎚️ `--similarity 10`: hash bits two photos may differ by and still be "similar". Use 6 for only very close bursts, 14 for looser matches.
- 🗑️ `--junk-threshold 50`: where "likely junk" starts in the summary (the report slider covers 35–100).
- 🧵 `--threads N`: lower it for spinning disks or a NAS.
- 🚫 `--exclude "Screenshots" --exclude "D:\Photos\Scans"`: skip by substring or absolute folder.
- 📈 `analysis.csv` in the report folder has every raw measurement per file, handy for seeing why something was or wasn't flagged. Thresholds live in `src/MediaSweep/JunkScorer.cs`.

## ⚠️ Limitations

- 🤖 The standard junk score uses image measurements. A sharp accidental photo can score like a normal photo. Optional desktop AI checks provide a separate opinion and can make mistakes.
- 🎨 Intentionally soft images (heavy bokeh art shots, fog, abstract wallpapers) can score as "slightly out of focus".
- ✂️ Crops and rotations aren't matched as similar (the aspect ratio must match).
- ⏱️ First scan speed is roughly 10 photos/second on a 12-core machine with 4K JPEGs (HEIC and RAW are slower); videos take a few seconds each. Re-scans are near-instant.

## 🤝 Contributing

Contributions are welcome! Commits and PR titles follow [Conventional Commits](https://www.conventionalcommits.org/) (`feat(scan): ...`, `fix(report): ...`); CI lints PR titles.

### Development Setup

1. 📥 Clone the repository on Windows and install the .NET 10 SDK and ffmpeg (`winget install Gyan.FFmpeg`). The CLI project can still be built separately.
2. 🔨 Build:

   ```powershell
   dotnet build CodingWithCalvin.MediaSweep.slnx -c Release
   ```

3. 🧪 Run the end-to-end smoke test (generates a sample library, scans it, checks every planted duplicate and junk shot, and round-trips quarantine/undo):

   ```powershell
   ./eng/smoke-test.ps1
   dotnet run --project tests/MediaSweep.Desktop.Tests -c Release --no-build
   ```

   Desktop tests use temporary libraries and simulated model responses. Add `-- --screenshots artifacts/ui-check` on an interactive Windows desktop to exercise the WPF workflow. Use `-- --live-model artifacts/model-test` for a live CPU check with a generated image. That option downloads and verifies the pinned model and runtime if missing.

4. 🖼️ To eyeball the report, generate the sample library yourself and scan it. `tools/make-samples.ps1` uses the Windows 11 wallpapers as "real" photos (or generated stand-ins with `-SyntheticPhotos`) and plants exact copies, WhatsApp-style re-saves, bursts, blurred/motion-blurred/dark/blown-out shots, carpet/ceiling/finger shots, pocket/floor/accidental videos, a Live Photo pair and broken files:

   ```powershell
   ./tools/make-samples.ps1 -Out "$env:TEMP\mediasweep-samples"
   ```

   ```powershell
   dotnet run --project src/MediaSweep -c Release -- scan "$env:TEMP\mediasweep-samples" --out "$env:TEMP\mediasweep-samples-report" --open
   ```

## 📄 License

This project is licensed under the **MIT License**. See the [LICENSE](LICENSE) file for details.

---

## 👥 Contributors

<!-- readme: contributors -start -->
[![CalvinAllen](https://avatars.githubusercontent.com/u/41448698?v=4&s=64)](https://github.com/CalvinAllen) 
<!-- readme: contributors -end -->

---

Made with ❤️ by [Coding With Calvin](https://github.com/CodingWithCalvin)
