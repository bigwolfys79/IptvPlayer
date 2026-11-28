<div align="center">

<img src="Assets/Square150x150Logo.scale-200.png" width="128" alt="IptvPlayer" />

# IptvPlayer

**IPTV player for Windows** — live TV, catch-up, movies from your playlist and local video files.

[![Latest release](https://img.shields.io/github/v/release/bigwolfys79/IptvPlayer?style=flat-square&label=release)](https://github.com/bigwolfys79/IptvPlayer/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/bigwolfys79/IptvPlayer/total?style=flat-square&label=downloads)](https://github.com/bigwolfys79/IptvPlayer/releases)
[![License](https://img.shields.io/badge/license-Prosperity%203.0.0-blue?style=flat-square)](LICENSE)
![Platform](https://img.shields.io/badge/Windows-10%2F11%20x64-0078D4?style=flat-square)

[Download installer](https://github.com/bigwolfys79/IptvPlayer/releases/latest) · [Features](#features) · [Installation](#installation) · [License](#license)

</div>

## Features

### Supported formats

| | |
|:---|:---|
| **Playlists** | M3U, M3U8 — by URL or from a file |
| **Streams** | HLS, HTTP, UDP — whatever the provider serves |
| **Video codecs** | H.264, HEVC (H.265), AV1 and anything else FFmpeg decodes |
| **Audio codecs** | AAC, AC-3 / Dolby Digital, DTS and more |
| **Local files** | MKV, MP4, AVI, MOV, WebM, WMV, FLV and more |

### Television
- Live channels with logos, groups and scheduled playlist updates
- Hardware (GPU) and software (CPU) decoding
- Lookahead buffering for a freeze-free start, automatic failover to a spare CDN node
- Stalled-stream auto-recovery
- TV guide (EPG, XMLTV) with reminders
- Favorite channels, parental control, tray

### Catch-up
- Seek through programs when the provider includes catch-up in the playlist
- Pause with position keeping, current program progress
- Recording up to 3 programs in parallel and by schedule

### Movies from the playlist
- Movies and series from the playlist's VOD section — in a poster grid with search and filters
- Pause, seek, watch resume
- For series — season, episode and audio track selection right in the player
- Downloads in the chosen quality with resume after interruptions

### Local video
- Open a video file from disk, pause and seek

### Player
- Display modes: fit / stretch / crop, hardware upscaling (RTX VSR / Intel VSR / FSR)
- Volume boost and normalization up to 200 %
- Fullscreen, mini-player, always-on-top mode
- Stream statistics (codecs, bitrates, decoder)
- Light and dark themes, Russian and English UI

## Installation

1. Download the installer from the [Releases](https://github.com/bigwolfys79/IptvPlayer/releases/latest) section
2. Run `IptvPlayer-Setup-<version>-x64.exe`
3. Add a playlist

**Requirements:** Windows 10 / 11, x64.

Settings are stored in `%LocalAppData%\IptvPlayer`, logs in `%LocalAppData%\IptvPlayer\logs`.

## Hotkeys

| Key | Action |
|:---:|:---|
| <kbd>F1</kbd> | Help with all hotkeys |
| <kbd>Ctrl</kbd> + <kbd>J</kbd> | Stream statistics |

## Building from source

```powershell
dotnet publish IptvPlayer.csproj -c Release -p:PublishProfile=win-x64
& "$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe" installer\IptvPlayer.iss
```

Result: `installer\output\IptvPlayer-Setup-<version>-x64.exe`.

## License

The project is distributed under the **Prosperity Public License 3.0.0**: free for non-commercial and personal use, commercial use is limited to a 30-day trial period. See the [LICENSE](LICENSE) file for details.
