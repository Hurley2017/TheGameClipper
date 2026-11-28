# TheGameClipper

A native Windows WPF desktop application for batch-importing large sets of game recordings, automatically extracting highlight clips using fast local audio/motion/silence/Whisper heuristics plus user-guided input, and exporting with **NVIDIA NVENC** hardware acceleration (with automatic Intel QSV / AMD AMF / CPU fallback).

## Key Features

- **Native Windows Desktop App (Zero NuGet Dependencies)**: Built on .NET 10 WPF (`TheGameClipper.App`) + `TheGameClipper.Core` using only the .NET Base Class Library and FFmpeg/FFprobe.
- **Batch Video Import**: Drag-and-drop large folders or multiple game recordings (`.mp4`, `.mkv`, `.mov`, `.avi`, `.webm`, `.ts`, `.m4v`, `.flv`, `.wmv`).
- **Fast Local-Only Content Analysis**:
  - **Audio Volume & Reaction Bursts**: FFmpeg `astats` per-0.5s RMS/peak/crest analysis with adaptive median/MAD Z-scoring to detect screams, team hype, and sustained laughter clusters.
  - **Silence & Dead-Air Trimming**: FFmpeg `silencedetect` removes lobby/AFK dead air from clip edges.
  - **Visual Scene & Action Bursts**: Downscaled 4 fps grayscale `tblend=all_mode=difference` + `signalstats` detects rapid combat motion, flashes, and scene cuts.
  - **Speech Keywords via Local Whisper (Optional)**: Integrates standalone `whisper.cpp` (`whisper-cli.exe`) with one-click setup in the app to match spoken gaming callouts (`"clip that"`, `"clutch"`, `"headshot"`, etc.).
- **User-Guided Clipping**:
  - Natural-language prompt box parsed locally (`UserIntentParser`) into keywords, focus weights, target lengths, and clip limits.
  - Content presets, custom keyword tags, manual time ranges (`01:15-01:35 Boss Fight`), interactive signal heatmap timeline, built-in preview player, and `-1s` / `+1s` boundary trim buttons.
- **NVIDIA NVENC Hardware Acceleration**:
  - Supports `h264_nvenc`, `hevc_nvenc`, and `av1_nvenc` (`-preset p1..p7`, `-tune hq`, `-rc vbr -cq`, `-spatial-aq 1 -temporal-aq 1`, optional `-hwaccel cuda` decode).
  - Performs a real 1-frame GPU probe on startup so NVENC availability is verified accurately, with automatic fallback to Intel QSV, AMD AMF, or CPU `libx264` when no NVIDIA GPU is present.
  - Supports Original aspect ratio, Vertical 9:16 (Blurred BG / Center Crop) for Shorts/Reels/TikTok, Lossless Stream Copy, and optional Highlight Reel compilation.

## Requirements

- Windows 10 / 11 (x64) with .NET 10 Desktop Runtime
- `ffmpeg.exe` & `ffprobe.exe` on `PATH` (or installed via `winget install Gyan.FFmpeg`)
- Optional: NVIDIA GPU + up-to-date NVIDIA driver for NVENC encoding
- Optional: `whisper-cli.exe` + GGML model (one-click **Setup Whisper** button inside the app)

## Build & Test

```powershell
dotnet build TheGameClipper.sln -c Release
dotnet run --project tests/TheGameClipper.Tests/TheGameClipper.Tests.csproj -c Release
dotnet run --project src/TheGameClipper.App/TheGameClipper.App.csproj -c Release
```
