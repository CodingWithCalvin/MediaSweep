# MediaSweep

**🧹 Find duplicate and junk photos/videos, review them in your browser, then quarantine what you don't want. Nothing is ever deleted.**

[![License](https://img.shields.io/badge/License-MIT-yellow?style=for-the-badge)](LICENSE) [![Build](https://img.shields.io/github/actions/workflow/status/CodingWithCalvin/MediaSweep/build.yml?branch=main&style=for-the-badge&label=Build)](https://github.com/CodingWithCalvin/MediaSweep/actions/workflows/build.yml)

---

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

## 🛠️ Installation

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

## 🚀 Usage

1. **Scan** one or more folders. This only reads; it writes a report folder.

   ```powershell
   mediasweep scan "D:\Photos" "$env:USERPROFILE\Pictures" --out "D:\mediasweep-report" --open
   ```

2. **Review** `report.html`. Tabs: *Exact duplicates*, *Similar photos*, *Similar videos*, *Likely junk*, *Unreadable*.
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

- 🤖 Junk detection is heuristic, not AI. It reliably catches black, blank, blurry and uniform-texture shots. A *sharp, well-lit* accidental photo of something with real structure (half a couch, a random toy) looks like a normal photo to it. That's what the review step is for.
- 🎨 Intentionally soft images (heavy bokeh art shots, fog, abstract wallpapers) can score as "slightly out of focus".
- ✂️ Crops and rotations aren't matched as similar (the aspect ratio must match).
- ⏱️ First scan speed is roughly 10 photos/second on a 12-core machine with 4K JPEGs (HEIC and RAW are slower); videos take a few seconds each. Re-scans are near-instant.

## 🤝 Contributing

Contributions are welcome! Commits and PR titles follow [Conventional Commits](https://www.conventionalcommits.org/) (`feat(scan): ...`, `fix(report): ...`); CI lints PR titles.

### Development Setup

1. 📥 Clone the repository and install the .NET 10 SDK and ffmpeg (`winget install Gyan.FFmpeg`)
2. 🔨 Build:

   ```powershell
   dotnet build CodingWithCalvin.MediaSweep.slnx -c Release
   ```

3. 🧪 Run the end-to-end smoke test (generates a sample library, scans it, checks every planted duplicate and junk shot, and round-trips quarantine/undo):

   ```powershell
   ./eng/smoke-test.ps1
   ```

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
