#requires -Version 7
<#
.SYNOPSIS
  End-to-end check: builds a sample library, scans it, verifies the important detections,
  and round-trips quarantine/undo. Requires a prior `dotnet build -c <Configuration>` and ffmpeg on PATH.
#>
param(
    [string] $Configuration = 'Release',
    # Force generated stand-in photos (what CI uses when the runner has no Windows 11 wallpapers).
    [switch] $SyntheticPhotos
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'src/MediaSweep/MediaSweep.csproj'
$work = Join-Path ([IO.Path]::GetTempPath()) ('mediasweep-smoke-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$lib = Join-Path $work 'library'
$out = Join-Path $work 'report'
$failures = [Collections.Generic.List[string]]::new()

function Invoke-MediaSweep {
    & dotnet run --project $project -c $Configuration --no-build -- @args
    if ($LASTEXITCODE -ne 0) { throw "mediasweep $($args[0]) exited with $LASTEXITCODE" }
}

function Assert-That([bool] $ok, [string] $what) {
    if ($ok) { Write-Host "  ok    $what" } else { Write-Host "  FAIL  $what" -ForegroundColor Red; $failures.Add($what) }
}

try {
    & (Join-Path $root 'tools/make-samples.ps1') -Out $lib -SyntheticPhotos:$SyntheticPhotos
    $specialPhoto = Join-Path $lib 'Backup\Photo 100% #1 %41.jpg'
    Copy-Item -LiteralPath (Join-Path $lib 'Phone\LivePhotos\IMG_0001.jpg') -Destination $specialPhoto
    Invoke-MediaSweep scan $lib --out $out
    Write-Host ''
    Write-Host 'Checks:'

    Assert-That (Test-Path (Join-Path $out 'report.html')) 'report.html written'
    Assert-That (-not (Test-Path -LiteralPath (Join-Path $out 'thumbs'))) 'no thumbnail directory created'

    $rows = @{}
    Import-Csv (Join-Path $out 'analysis.csv') | ForEach-Object { $rows[($_.path -replace '^.*?\\library\\', '')] = $_ }
    function Get-Junk([string] $name) { if ($rows.ContainsKey($name)) { [double]$rows[$name].junk_score } else { -1 } }

    $junk = 'Junk\nearly_black.jpg', 'Junk\pocket.jpg', 'Junk\blown_out.jpg', 'Junk\out_of_focus.jpg', 'Junk\motion_blur.jpg',
        'Junk\carpet.jpg', 'Junk\carpet_blurry.jpg', 'Junk\ceiling.jpg', 'Junk\finger_over_lens.jpg', 'Broken\truncated.jpg',
        'Videos\pocket_video.mp4', 'Videos\floor_video.mp4', 'Videos\accidental_tap.mp4'
    foreach ($name in $junk) {
        Assert-That ((Get-Junk $name) -ge 0.5) "$name flagged as junk (score $(Get-Junk $name))"
    }

    $live = Get-Junk 'Phone\LivePhotos\IMG_0001.mov'
    Assert-That ($live -ge 0 -and $live -lt 0.5) "Live Photo clip not flagged (score $live)"
    Assert-That ($rows['Broken\truncated.jpg'].damaged -eq 'yes') 'truncated JPEG reported as damaged'
    Assert-That ([bool]$rows['Broken\not_really.jpg'].error) 'non-image reported as unreadable'

    $html = Get-Content (Join-Path $out 'report.html') -Raw
    $data = [regex]::Match($html, '<script id="data" type="application/json">(.*?)</script>', 'Singleline').Groups[1].Value | ConvertFrom-Json
    $photo = $data.files | Where-Object path -eq $specialPhoto
    Assert-That ($photo.url -like 'file:*/Photo%20100%25%20%231%20%2541.jpg') 'photo URL escapes spaces, percent and hash'
    Assert-That ($data.files.path -contains (Join-Path $lib 'Videos\pocket_video.mp4')) 'video included in report'
    Assert-That ($html -notmatch 'data:image/') 'no embedded image data'
    $invalid = @($data.files | Where-Object {
        $uri = [uri]::new($_.url)
        !$uri.IsFile -or $uri.LocalPath -cne $_.path -or
        $_.PSObject.Properties.Name -contains 'thumb' -or $_.PSObject.Properties.Name -contains 'preview'
    })
    Assert-That ($invalid.Count -eq 0) "each review item references only its original file ($($invalid.Count) invalid)"

    Assert-That ($data.exact.Count -ge 4) "exact duplicate sets found ($($data.exact.Count))"
    Assert-That ($data.videos.Count -ge 1) "re-encoded video matched as similar ($($data.videos.Count))"
    $resaved = @($data.similar | ForEach-Object { $_.items } | Where-Object { $data.files[$_.id].name -like '*_whatsapp.jpg' })
    Assert-That ($resaved.Count -eq 1) 'WhatsApp-style re-save matched to its original'

    # Quarantine and undo must round-trip byte-for-byte.
    $targets = @((Join-Path $lib 'Junk\pocket.jpg'), (Join-Path $lib 'Videos\pocket_video.mp4'))
    $hashes = $targets | ForEach-Object { (Get-FileHash $_).Hash }
    $selection = Join-Path $work 'selection.txt'
    $quarantine = Join-Path $work 'quarantine'
    Set-Content $selection $targets
    Invoke-MediaSweep quarantine $selection --to $quarantine
    Assert-That (-not ($targets | Where-Object { Test-Path $_ })) 'quarantine moved the selected files'
    $manifest = (Get-ChildItem $quarantine -Filter 'manifest-*.json' | Select-Object -First 1).FullName
    Invoke-MediaSweep undo $manifest
    $restored = $targets | ForEach-Object { if (Test-Path $_) { (Get-FileHash $_).Hash } }
    Assert-That (($restored -join ',') -eq ($hashes -join ',')) 'undo restored the files unchanged'
}
finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}

if ($failures.Count -gt 0) { throw "$($failures.Count) smoke check(s) failed." }
Write-Host 'Smoke test passed.' -ForegroundColor Green
