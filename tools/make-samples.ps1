<#
.SYNOPSIS
  Builds a throwaway test library for MediaSweep: real photos (Windows wallpapers) plus
  exact copies, resized/re-encoded copies, burst-like crops, and synthetic "junk" shots/videos.
  Requires ffmpeg on PATH.
#>
param(
    [Parameter(Mandatory)] [string] $Out,
    # Use generated stand-in photos even when the Windows wallpapers are available (mirrors CI on Windows Server).
    [switch] $SyntheticPhotos
)

$ErrorActionPreference = 'Stop'
if (Test-Path $Out) { throw "$Out already exists; pick an empty location." }
$dirs = 'Phone', 'Backup', 'Shared', 'Exports', 'Junk', 'Videos', 'Broken', 'Phone\LivePhotos'
foreach ($d in $dirs) { New-Item -ItemType Directory -Force (Join-Path $Out $d) | Out-Null }

function ff { & ffmpeg -v error -nostdin -y @args; if ($LASTEXITCODE) { throw "ffmpeg failed: $args" } }

# 1. Originals: real photos shipped with Windows 11.
$src = @(if (-not $SyntheticPhotos) {
    Get-ChildItem C:\Windows\Web\Screen, C:\Windows\Web\Wallpaper -Recurse -Filter *.jpg -ErrorAction SilentlyContinue |
        Where-Object Length -gt 100KB
})
foreach ($f in $src) {
    Copy-Item $f.FullName (Join-Path $Out "Phone\$($f.Directory.Name)_$($f.Name)")
}

# Windows Server (e.g. CI runners) doesn't ship those; generate detailed stand-ins instead.
if ($src.Count -lt 6) {
    Write-Host 'Windows wallpapers not found; generating synthetic stand-in photos.'
    $sources = 'testsrc2=s=3840x2160', 'mandelbrot=s=3840x2160:maxiter=256', 'smptehdbars=s=3840x2160',
        'testsrc=s=3840x2160', 'mandelbrot=s=3840x2160:maxiter=256:start_x=-0.75:start_y=0.1:start_scale=0.4',
        'rgbtestsrc=s=3840x2160', 'yuvtestsrc=s=3840x2160'
    for ($i = 0; $i -lt $sources.Count; $i++) {
        ff -f lavfi -i $sources[$i] '-frames:v' 1 '-q:v' 3 (Join-Path $Out ('Phone\Stand-in_{0:00}.jpg' -f ($i + 1)))
    }
}

$phone = Get-ChildItem (Join-Path $Out Phone) -Filter *.jpg
$photos = $phone | Select-Object -First 6

# 2. Exact copies (byte-identical).
Copy-Item $photos[0].FullName (Join-Path $Out 'Backup')
Copy-Item $photos[1].FullName (Join-Path $Out 'Backup')
Copy-Item $photos[2].FullName (Join-Path $Out "Phone\$($photos[2].BaseName) - Copy.jpg")

# 3. Resized + re-encoded copies (what messaging apps / social media produce).
ff -i $photos[0].FullName -vf 'scale=iw/3:-2' '-q:v' 8 (Join-Path $Out "Shared\$($photos[0].BaseName)_whatsapp.jpg")
ff -i $photos[3].FullName -vf 'scale=1080:-2' '-q:v' 4 (Join-Path $Out "Shared\$($photos[3].BaseName)_fb.jpg")
ff -i $photos[4].FullName (Join-Path $Out "Exports\$($photos[4].BaseName).png")

# 4. Burst-like near shots: tiny shift + exposure change of the same scene.
ff -i $photos[5].FullName -vf 'crop=iw*0.96:ih*0.96:iw*0.03:ih*0.01,eq=brightness=0.04' '-q:v' 3 (Join-Path $Out "Phone\burst_1.jpg")
ff -i $photos[5].FullName -vf 'crop=iw*0.96:ih*0.96:iw*0.01:ih*0.03' '-q:v' 3 (Join-Path $Out "Phone\burst_2.jpg")

# 5. Junk photos.
$p = $photos[3].FullName
ff -i $p -vf 'gblur=sigma=12' '-q:v' 3 (Join-Path $Out 'Junk\out_of_focus.jpg')
ff -i $p -vf 'avgblur=sizeX=40:sizeY=2' '-q:v' 3 (Join-Path $Out 'Junk\motion_blur.jpg')
# Real under/over-exposure crushes colour along with brightness, so scale chroma toward neutral too.
ff -i $p -vf 'lutyuv=y=val*0.07:u=128+(val-128)*0.15:v=128+(val-128)*0.15' '-q:v' 3 (Join-Path $Out 'Junk\nearly_black.jpg')
ff -i $p -vf 'lutyuv=y=255-(255-val)*0.1:u=128+(val-128)*0.25:v=128+(val-128)*0.25' '-q:v' 3 (Join-Path $Out 'Junk\blown_out.jpg')
# Carpet: coloured noise, softened into fibres, with a flash hot-spot.
ff -f lavfi -i 'color=c=0x7d6b58:s=2016x1512,noise=alls=70:allf=t,gblur=sigma=1.2,vignette=PI/4' '-frames:v' 1 '-q:v' 3 (Join-Path $Out 'Junk\carpet.jpg')
ff -f lavfi -i 'color=c=0x4a5a7a:s=2016x1512,noise=alls=50:allf=t,gblur=sigma=3,vignette=PI/5' '-frames:v' 1 '-q:v' 3 (Join-Path $Out 'Junk\carpet_blurry.jpg')
ff -f lavfi -i 'color=c=0xe9e6df:s=2016x1512,noise=alls=6:allf=t,vignette=PI/5' '-frames:v' 1 '-q:v' 3 (Join-Path $Out 'Junk\ceiling.jpg')
ff -f lavfi -i 'color=c=0x0a0807:s=2016x1512,noise=alls=10:allf=t' '-frames:v' 1 '-q:v' 3 (Join-Path $Out 'Junk\pocket.jpg')
ff -f lavfi -i 'color=c=0xb85a3c:s=2016x1512,noise=alls=8:allf=t,gblur=sigma=25,vignette=PI/3' '-frames:v' 1 '-q:v' 3 (Join-Path $Out 'Junk\finger_over_lens.jpg')

# 6. Videos.
$v = Join-Path $Out 'Videos'
ff -f lavfi -i 'testsrc2=s=1920x1080:r=30:d=12' -f lavfi -i 'sine=f=440:d=12' '-c:v' libx264 -pix_fmt yuv420p '-c:a' aac -shortest (Join-Path $v 'birthday.mp4')
ff -i (Join-Path $v 'birthday.mp4') -vf 'scale=854:-2' '-c:v' libx264 -crf 30 '-c:a' aac (Join-Path $Out 'Shared\birthday_small.mp4')
Copy-Item (Join-Path $v 'birthday.mp4') (Join-Path $Out 'Backup\birthday.mp4')
ff -f lavfi -i 'mandelbrot=s=1280x720:r=30' -t 8 '-c:v' libx264 -pix_fmt yuv420p (Join-Path $v 'zoom.mp4')
ff -f lavfi -i 'color=c=black:s=1280x720:r=30:d=9,noise=alls=6:allf=t' '-c:v' libx264 -pix_fmt yuv420p (Join-Path $v 'pocket_video.mp4')
ff -f lavfi -i 'color=c=0x7d6b58:s=1280x720:r=30:d=6,noise=alls=60:allf=t,gblur=sigma=1.5' '-c:v' libx264 -pix_fmt yuv420p (Join-Path $v 'floor_video.mp4')
ff -f lavfi -i 'testsrc2=s=1280x720:r=30:d=0.8' '-c:v' libx264 -pix_fmt yuv420p (Join-Path $v 'accidental_tap.mp4')

# 7. Live Photo pair (short MOV next to the still) - should NOT be flagged as an accidental clip.
Copy-Item $photos[1].FullName (Join-Path $Out 'Phone\LivePhotos\IMG_0001.jpg')
ff -loop 1 -i $photos[1].FullName -t 2.5 -vf 'scale=1280:-2,zoompan=z=1.001:d=75:s=1280x720' '-c:v' libx264 -pix_fmt yuv420p (Join-Path $Out 'Phone\LivePhotos\IMG_0001.mov')

# 8. Broken files.
$bytes = [IO.File]::ReadAllBytes($photos[2].FullName)
[IO.File]::WriteAllBytes((Join-Path $Out 'Broken\truncated.jpg'), $bytes[0..1500])
Set-Content (Join-Path $Out 'Broken\not_really.jpg') 'this is not an image'

Write-Host "Sample library written to $Out"
Get-ChildItem $Out -Recurse -File | Measure-Object | ForEach-Object { Write-Host "$($_.Count) files" }
