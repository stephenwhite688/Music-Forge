# MusicForge

WinForms music player + internet radio app. Repo: `stephenwhite688/Music-Forge`.

## SoundEngine rule (important)

`src\Sound Engine\` is a **vendored copy** of the canonical engine — do NOT
edit it directly. All engine changes are made in the canonical repo first:

    H:\AudioForge.SDK\AudioForge SoundEngine   (repo: stephenwhite688/AudioForge-SoundEngine)

Then propagate:

- **MusicForge** (this repo): run `tools\Sync-SoundEngine.ps1`, commit, push.
  `-Verify` reports drift without copying.
- **ClarityForge**: `H:\ClarityForge\src\AudioForge.SoundEngine` is a git
  submodule of the same repo — `git fetch && git checkout <sha>` there, then
  commit the gitlink in the ClarityForge repo.

The vendored copy must stay byte-identical to canonical except for
`VENDORED-COPY.md`.

## Build / verify

- `dotnet build AudioForge.sln`
- Playback log: `%TEMP%\musicforge-playback.log` (look for `codec=...`)
- Radio decode path: `PlaybackService` → `RadioStream` → engine codecs
  (NLayer MP3, FAAD2 AAC/HE-AAC, ffmpeg fallback for Ogg/other).
- Native deps copied to output via csproj: `libfaad-2.dll`, `libFLAC.dll`,
  `ffmpeg\ffmpeg.exe` (publish only — see `installer\MusicForge.iss`).

## Gotchas

- Git push needs the gh credential helper workaround if `credential.helper`
  isn't configured: `git -c credential.helper= -c 'credential.helper=!gh auth git-credential' push origin main`
- Inno Setup (ISCC) required for installer builds; not on every machine.
