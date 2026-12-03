# MusicForge — Product Specification v1

Snapshot of the product **as it exists today** (post-v1.0.0 release,
December 2026). This document records current capability, not aspiration.
Feature-level detail lives in the per-feature spec docx files in this folder.

## 1. Vision

A music player for people who actually listen — built for audiophiles and
world-music explorers. A real audio engine (AudioForge SoundEngine), not a
skin over the Windows media library.

## 2. Platform

- Windows x64, WinForms, .NET 10, self-contained single-file installer
  (~98 MB incl. ffmpeg for extended codecs)
- SQLite library (Microsoft.Data.Sqlite): library, playlists, radio stations,
  themes, settings
- TagLibSharp metadata, NAudio/WASAPI output
- AudioForge SoundEngine — vendored copy of canonical
  `stephenwhite688/AudioForge-SoundEngine` (sync via `tools\Sync-SoundEngine.ps1`)

## 3. Feature inventory (shipped)

### Media playback & library
- Local file playback: WAV, FLAC, MP3, OGG (Vorbis/Opus), AAC/HE-AAC,
  AAC+/ADTS, WavPack, Musepack, TTA, APE, WMA, ALAC, M4A, HLS
- Decode backends: engine-native (NLayer MP3, PureFlac, NVorbis, FAAD2 AAC),
  ffmpeg subprocess for extended codecs, Media Foundation last resort
- Persistent library: folder/drive sources, recursive scan, album/track
  browser, artwork, playlists with preserved order, smart search, track
  properties
- Gapless/streaming decode path via `AudioStream.CreateStreaming`

### Internet radio
- Thousands of stations via radio-browser directory
- Engine-native stream decode (same codec path as files)
- ICY in-stream metadata: live `Station — Title` in transport bar,
  StreamTitle/StreamUrl/extra fields surfaced, `STATION META` playback log
- Station logo favicons in artwork panel where directory provides them
- Graceful dead-stream handling ("station not available" notice)

### Sound shaping
- 31-band graphic EQ — ISO 1/3-octave, ±15 dB, adjustable Q,
  minimum + linear-phase modes, per-channel unlink, factory + user presets,
  import/export, offline EQ render to bake curve into file
- ReplayGain, stereo mixer, audio conversion/export, tag editing
- Plugin hosting: CLAP native + managed .NET plugins in playback chain

### Visualisation
- Real-time spectrum, waveform, spectrogram, meters
- Themes per visualiser, plugin-based visualisers, mini visualiser

### Output
- WASAPI output, follows Windows default-device changes
- Stream to AirPlay, Chromecast, Sonos, DLNA network speakers (LAN discovery,
  synced with local output)

### UI
- Ribbon interface, fully themeable (colours, fonts, density, tooltips,
  JSON import/export, persisted)
- MIDI device test, library backup/compact tools

## 4. AudioForge SoundEngine (vendored)

- Analysis: BS.1770 loudness, true peak, hum detection, noise floor,
  spectrum, BPM, pitch, ReplayGain, codec trust/provenance
- DSP: biquads, FFT/STFT (+inverse), dynamics, convolution, resampling,
  EQ nodes, time-stretch (WSOLA)
- Codecs: decode WAV/FLAC/MP3/OGG/AAC/WMA/ALAC + extended via ffmpeg;
  WAV write 8–32-bit with TPDF dither
- Streaming: `IcyStream`/`IcyMetadataStream` (ICY metadata parsing),
  `RadioStream`, `FfmpegStream`, HLS
- Visualization taps, PluginHost (CLAP), .NET plugin model

## 5. Known limitations / not in v1

- ICY metadata is best-effort: stations without `icy-metaint` show nothing;
  ffmpeg-backend streams (Ogg) don't surface in-band titles
- `StreamArtwork` field exists but stations send it empty — no per-song art
- No DSD decode; no FLAC encode; Media Foundation is OS-dependent fallback
- Single-user desktop app — no account, sync, or telemetry by design

## 6. Versioning

- App version: `1.1.0` (installer `AppVersion`)
- GitHub release: `v1.1.0` — engine-native radio decode (NLayer/FAAD2/ffmpeg),
  ICY stream metadata, station logos; `v1.0.0` was the initial public build
- Engine revision: canonical `fc65491` (vendored byte-identical)

## 7. Related specs

- `Specs/` — per-feature docx specs (media, radio, EQ, visualiser, mixer,
  networked speakers, database, options)
- `Specs/NEXT PROJECTS SPECS/` — ClarityForge v1/v2, MixForge v1
