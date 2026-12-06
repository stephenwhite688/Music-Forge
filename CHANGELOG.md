# MusicForge Changelog

All notable changes to MusicForge are documented here.
Format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [1.1.1] - 2026-12-03

### Changed
- SoundEngine sync: RealtimePlayer playback-rate control (pitch-preserved
  WSOLA shuttle + varispeed), output-level metering, TimeStretchNode
  streaming fix and extended range — groundwork for transport features,
  no user-facing MusicForge changes yet

## [1.1.0] - 2026-12-03

### Added
- In-process AAC/HE-AAC/AAC+ decode via FAAD2 (engine-native, no ffmpeg needed)
- ffmpeg-bundled codecs: Opus, WavPack, Musepack, TTA, APE radio/file decode
- ICY in-stream metadata: live "Station — Title" in transport bar,
  stream fields (StreamTitle/StreamUrl/extras) surfaced, station metadata
  logged to playback log
- Station logo favicons in artwork panel (radio directory lookup)
- Global UI theming: 6 presets (Dark, Light, Blue, Green, Red, High Contrast),
  per-colour pickers, font picker, density modes, theme import/export (.mf-theme.json)
- Startup splash screen
- Startup tab selection (fixed or last-used)
- UI performance modes (Low / Balanced / High) with real rendering savings
- Engine logging on/off toggle
- Options: database backup/restore, profile export
- New full-bleed application icon

### Fixed
- Internet radio decode moved fully engine-side (NLayer MP3, FAAD2 AAC,
  ffmpeg fallback) — no more Media Foundation radio path
- Station-switch dispose race and double-play on double-click
- Stale x64 solution configuration mapping for AudioForge.Core
- NU1104 restore errors from stale AudioForge.Filters project reference
- Taskbar icon rendering (old icon artwork filled ~11% of frame)

### Removed
- Internet Radio "Information" ribbon group (station properties remain
  available via right-click in the station list)

## [1.0.0] - Initial public build

### Added
- Music library: source folders/drives, recursive scan, album/track browsing
- Playlist creation and management
- Playback through the AudioForge (AudioForge) engine: WASAPI output,
  EQ, visualiser taps, CLAP plugin hosting
- Internet radio: directory search, favourites, presets
- Graphic equaliser: 31-band ISO EQ, presets, A/B, per-channel link/unlink
- Visualiser: 6 display modes, themes, overlays, plugin support
- Media tools: stream URL open (HLS/DASH), audio convert/export
  (MP3/M4A-AAC/OGG/WAV), track properties with ReplayGain + BPM
- MIDI device enumeration and test
- Network speaker discovery and grouped playback (SpeakerForge)
- Shuffle and repeat modes
- Play count / last-played tracking
- Self-contained single-file build; Inno Setup installer script
- Crash logging (UI, background, and audio-thread exceptions)
- Automatic migration of legacy AudioForge library database
