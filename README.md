# CueDeck

A show-control cue player for live events. Build a cue list, press **GO**, and CueDeck plays audio, switches OBS scenes on one or more machines, cuts an ATEM Television Studio HD puts lyrics up in SongPresentation and fires lighting playbacks on a ChamSys QuickQ, in order and on time.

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
| Ctrl+D | Duplicate the selected cue (a group with everything inside); the copy gets the next free number, e.g. 5a |
| ▶ on a row | Play that cue now without moving standby; ■ stops it |
| Ctrl+S / Ctrl+O / Ctrl+N | Save / open / new show |

The standby cue is the selected cue. Click any cue to put it on standby. Drag cues to reorder them, or drop one on the middle of a group to put it inside. A cue's notes show under its name in the list.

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
| Light | Triggers a playback on a ChamSys QuickQ console: Go, activate, release, set level, pause (OSC) or back (Ethernet Remote). |
| Lyrics | Controls SongPresentation: show a song (picked from its library) at a slide, show by collection and number, next/previous slide, next/previous setlist song, load a saved setlist, blank, unblank or clear. |

## Connections

Open the **Connections** tab, add your OBS machines and the ATEM, then **Apply and connect**. The dots in the top bar show their state (green connected, yellow connecting, red failed; hover for the error).

- **OBS**: enable *Tools → WebSocket Server Settings* in OBS 28+. Default port is 4455. Passwords are kept in `%AppData%\CueDeck\secrets.json`, never in the show file.
- **SongPresentation**: enter the operator laptop's IP or `<computer-name>.local` and port 4000. CueDeck sends the same WebSocket actions as the SongPresentation phone remote, so nothing needs to change in SongPresentation. Songs and saved setlists are read from it for the pickers.
- **QuickQ**: enter the console's IP address and pick the protocol. On the console, enable OSC (listens on UDP 8000) or Ethernet Remote Control (UDP 6553) in *Settings → Network → Protocols*. Neither protocol confirms delivery, so the status dot only shows the link is set up.
- **ATEM**: enter the switcher's IP address (shown in ATEM Setup). CueDeck talks the switcher's network protocol directly on UDP 9910; no Blackmagic software is needed. Input names are read from the switcher.

## Planning mode and moving a show

Switch the top-bar toggle to **Planning** to build an event away from the venue. Planning mode disconnects OBS, ATEM, SongPresentation and QuickQ and turns GO off, so nothing reaches real gear.

When the show is ready, use **File → Export show with music (zip)…**. It writes one `.zip` with the show and every audio file it uses. Videos that OBS plays are not in it. On the show PC, use **File → Import show from a zip…**, pick the file and a folder; CueDeck unpacks it there and opens the show. Connections keep their names and addresses, so check them in the Connections tab at the venue. OBS passwords are not in the package and MUST be entered on the show PC.

## Claude (MCP)

CueDeck runs a local MCP server at `http://127.0.0.1:3790/mcp` while it is open (the address is in the status bar). Connect Claude Code to it:

```
claude mcp add --transport http cuedeck http://127.0.0.1:3790/mcp
```

Then ask, for example: *"Build the cues for Sunday: walk-in music looping, then song 12 live in SongPresentation together with OBS scene Camera and ATEM input 2, then light playback 3."* Claude can read the show, find songs, add, change, move and delete cues, renumber, save, and fire GO or Stop all for rehearsal. GO is refused in planning mode. The server listens on this computer only.

To reach it from another computer, turn on **Claude from other computers** in the Connections tab. CueDeck then listens on all network interfaces and shows its network address in the status bar, and remembers the choice. Allow TCP port 3790 through the firewall. The server has no login: anyone on the network can edit and fire the show, so use this on trusted networks only.

## Show files

Shows save as JSON (`*.cueshow`). Media paths are stored relative to the show file, so keep the show and its media folder together and move them as one.

## Platforms

Windows is the target. On macOS the app runs for editing and rehearsal: audio goes to the default output through OpenAL, and ASIO, device choice, FLAC and M4A are unavailable.

## Status

The cue engine and file format have unit tests (`dotnet test`). The ATEM client is written against the public protocol and has not yet been tried on a real Television Studio HD; test it before a show.

## Releases and updates

- Every push to `main` is built and tested on Windows and macOS.
- To publish a version, push a tag: `git tag v1.2.0 && git push origin v1.2.0`. The flow tests, builds both programs and creates the GitHub release.
- The Mac program is signed and checked by Apple when these repository secrets are set: `MAC_CERT_P12_BASE64` (Developer ID Application certificate as `.p12`, then `base64 -i cert.p12`), `MAC_CERT_PASSWORD`, `APPLE_ID`, `APPLE_APP_SPECIFIC_PASSWORD` and `APPLE_TEAM_ID`. Without them macOS warns about it. Run the *Release* flow by hand to test signing without publishing.
- CueDeck looks for a newer release when it starts, and on **File → Check for updates…**. The popup waits while something plays, and nothing installs until you press *Update and restart*. The download is checked against GitHub's checksum. The previous program stays next to the new one as `CueDeck.old` (`CueDeck.exe.old` on Windows).
- Builds made by hand have no version and never ask.
- The programs are not signed with a paid certificate, so Windows and macOS warn the first time you open a downloaded copy.

## Project layout

- `src/CueDeck.Core`: cue model, engine, audio, OBS and ATEM clients, show files. No UI.
- `src/CueDeck.App`: Avalonia desktop app.
- `tests/CueDeck.Core.Tests`: engine timing and file round-trip tests.

### Newer options

- **Group mode.** *Play all at once* fires every cue in the group together. *Step through* makes GO enter the group: it plays the first cue, and each next GO plays the next one, then standby leaves the group.
- **ATEM AUX.** The *Set AUX* action routes a source to an AUX output (the Television Studio HD has one, AUX 1).
- **Light fades.** *Fade playback level* moves a QuickQ playback fader from its current level (or a set start level) to a target over a fade time. The console has no fade-time command, so CueDeck sends the level 30 times a second. Stop or Panic leaves the fader where it got to. Also new: *Flash on/off* (OSC) and *Jump to cue* on a playback.
- **Presets.** A preset is a set of actions that fire together, such as "standard background, clear screen". Build one on the *Presets* tab, or right-click a play-all group and choose *Save as preset*; *Replace identical groups* then swaps every group that does the same. The list holds one cue that points to the preset, so a change in the preset reaches every place that uses it. Type a name in braces in a scene, source, setlist, song number or cue number field, such as `{scene}`, and each cue asks for its own value. File paths do not take blanks.
- **Restart and jump.** The *Playing* panel has restart, 10 seconds back and forward, and a bar to click for any point. It also lists films in the scene each OBS shows now, with the same controls and pause. *Play from a point* in the inspector starts an audio cue at a typed time. Nothing after the cue fires again.
- **Playlist.** Plays every audio file in a folder, in name order or shuffled, once or in a loop, with next and previous track. The folder is read each time the cue starts. Packages carry the files.
- **Warnings.** A yellow triangle marks a cue whose audio file, music folder, OBS scene or connection is missing, and the groups around it. Point at it, or select the cue, to read why. A group names each problem once, with the cues it stops. Scenes are checked only while that OBS is connected. QuickQ never answers, so CueDeck cannot tell whether the desk is there. The check runs every two seconds.
- **To fix.** *⚠ … to fix* above the list opens every problem with the cues it stops. Click a number, or *Previous* and *Next*, to select a cue and fix it in the inspector; that also moves standby. Cues with `[MISSING]` in the name or notes are listed too. With a plan open, only its cues count.
- **What is live.** A red outline marks the item the show is in, the cue of the last GO, and everything still playing.
- **What GO will do.** Rows the next GO plays have an amber outline, and the row where standby stops after it is tagged *next*. The standby panel says the same in words, also when the group is folded.
- **Schedule.** Give an item a *Planned time* in the Inspector, `11:07` or `11:07–11:22`, or start its notes with it. The standby panel then shows how far the show is behind or ahead, and how long the current item has been on. An item counts from its first GO. Once it runs past its planned end, the delay grows live. An item without a time keeps the difference of the one before it. More than three hours away from the plan counts as a rehearsal and shows nothing.
- **Show lock.** The *Locked* switch at the top turns off editing, moving, deleting and opening other shows. GO, stop, standby and the playback controls keep working. Claude cannot change a locked show either. A restart starts unlocked.
- **Undo.** Ctrl+Z and Ctrl+Shift+Z go through the last 100 changes to cues, presets, categories and plans since the show was opened. Inside a text field they undo the typing. Connections are not covered. While something plays, undo waits until it is stopped.
- **No sleep.** While CueDeck is open and not in planning mode, the computer and the screen stay awake.
- **Plans.** A plan, such as a dress rehearsal, is another running order over the show's own cues. Paste it in the *Plans* tab, then select a line and add items of the show to it. The buttons above the list switch between the plan and the full show. The timing and the colleagues' page follow the open one. GO on a plan's line starts its clock and plays nothing. Deleting or moving a line, or an item right under it, changes only the plan. A cue added on a plan's line also goes into the show, after the cue it follows, or at the end. CueDeck always opens with the full show.
- **Autosave.** CueDeck saves every change within a few seconds once the show has a file. A new show MUST be saved once by hand. The previous version is kept every ten minutes, the last 30 per show, in `%AppData%\CueDeck\backups` (`~/Library/Application Support/CueDeck/backups` on macOS).
- **Big screen.** *Open the big screen* in the *Plans* tab opens a page for a projector: the clock, what is on now with the time left, what is next, the rest of the plan, and how far off the plan you are. When the show is behind, it also gives the expected times. It shows names and times, never notes. It switches the plan for colleagues on.
- **Plan for colleagues.** Switch it on in the *Connections* tab and send the address. The page shows what is on now, what is next and the whole plan, on any phone on the same network. It is read-only and off by default. It listens on port 3791, so Windows MAY ask to allow CueDeck through the firewall.
- **Categories and folding.** Give a cue or group a category to colour its rows; cues inside a group take the group's colour. The arrow on a group folds it. A folded group opens when standby moves into it.
- **Stop all inside a group or preset** no longer stops the cues fired together with it.
- **Older builds cannot open a show that uses presets or playlists.** Update CueDeck on every computer first.
- **Connections are kept on this computer.** A new show, or a show file without connections, gets the connections you used last. Show files still carry their own, so packages moved to the cue PC keep theirs.
