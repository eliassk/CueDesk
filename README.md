# CueDeck

A show-control cue player for live events. Build a cue list, press **GO**, and CueDeck plays audio, switches OBS scenes on one or more machines, cuts an ATEM Television Studio HD and puts lyrics up in SongPresentation, in order and on time.

![CueDeck](docs/screenshot.png)

Built with C# / .NET 8, Avalonia and FluentAvalonia (Windows 11 look), NAudio for audio.

## Run it

You need the .NET 8 SDK or newer.

```
dotnet run --project src/CueDeck.App
```

Or open `CueDeck.sln` in Rider and run **CueDeck.App**.

To try it right away: **File → Create sample show…**, pick an empty folder, then press **Space** to step through the cues. The sample generates its own tones, so it needs no media files.

Publish a single exe for the show PC:

```
dotnet publish src/CueDeck.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```

## Operating

| Key | Action |
|---|---|
| Space | GO: fire the standby cue (yellow bar) and move standby past its chain |
| Esc | Stop all, at once |
| Panic button | Fade everything out over the show's panic time, then stop |
| ↑ / ↓ | Move standby |
| Delete | Delete the selected cue |
| Ctrl+S / Ctrl+O / Ctrl+N | Save / open / new show |

The standby cue is the selected cue. Click any cue to put it on standby.

## Cues

Every cue has a **pre-wait** (delay before its action), and a **Then** mode:

- **Do not continue**: stop here and wait for the next GO.
- **Auto-continue**: fire the next cue *post-wait* seconds after this cue's action starts. Both run together.
- **Auto-follow**: fire the next cue when this cue's action has finished.

| Type | What it does |
|---|---|
| Audio | Plays WAV, MP3 or AIFF (FLAC and M4A on Windows). Volume, fade in/out, loop, start/end trim, and output device (WASAPI or ASIO). |
| Fade | Fades a target cue (or every audio cue in a target group) to a level, and optionally stops it at the end. |
| Stop | Stops a target cue with an optional fade. With no target it stops everything. |
| Wait | Waits. Useful in auto-follow chains. |
| Group | Fires all its cues together. Select a group and add cues to put them inside. |
| Memo | Does nothing; a note in the list. |
| OBS | Sets the program or preview scene, runs the studio-mode transition, shows/hides a source, mutes or sets an input's volume, or starts/stops streaming or recording, on a named OBS connection. |
| ATEM | Cuts an input to program, sets preview, or runs Cut or Auto on an ATEM switcher. |
| Lyrics | Controls SongPresentation: show a song (picked from its library) at a slide, show by collection and number, next/previous slide, next/previous setlist song, load a saved setlist, blank, unblank or clear. |

## Connections

Open the **Connections** tab, add your OBS machines and the ATEM, then **Apply and connect**. The dots in the top bar show their state (green connected, yellow connecting, red failed; hover for the error).

- **OBS**: enable *Tools → WebSocket Server Settings* in OBS 28+. Default port is 4455. Passwords are kept in `%AppData%\CueDeck\secrets.json`, never in the show file.
- **SongPresentation**: enter the operator laptop's IP or `<computer-name>.local` and port 4000. CueDeck sends the same WebSocket actions as the SongPresentation phone remote, so nothing needs to change in SongPresentation. Songs and saved setlists are read from it for the pickers.
- **ATEM**: enter the switcher's IP address (shown in ATEM Setup). CueDeck talks the switcher's network protocol directly on UDP 9910; no Blackmagic software is needed. Input names are read from the switcher.

## Show files

Shows save as JSON (`*.cueshow`). Media paths are stored relative to the show file, so keep the show and its media folder together and move them as one.

## Platforms

Windows is the target. On macOS the app runs for editing and rehearsal: audio goes to the default output through OpenAL, and ASIO, device choice, FLAC and M4A are unavailable.

## Status

The cue engine and file format have unit tests (`dotnet test`). The ATEM client is written against the public protocol and has not yet been tried on a real Television Studio HD; test it before a show.

## Project layout

- `src/CueDeck.Core`: cue model, engine, audio, OBS and ATEM clients, show files. No UI.
- `src/CueDeck.App`: Avalonia desktop app.
- `tests/CueDeck.Core.Tests`: engine timing and file round-trip tests.
