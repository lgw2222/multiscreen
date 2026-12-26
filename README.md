# MultiScreen

Roku-style control panel for a multi-monitor PC: put YouTube TV, Prime Video, Netflix, Twitch, etc. on each screen, switch which screen has sound, save favorites, and control it all from a phone or another PC.

## How updates work
- `MultiScreen.exe` here is always the latest version.
- `version.txt` holds its version number.
- MultiScreen on the PC checks `version.txt` shortly after it opens and every 3 hours (or tray icon → **Check for updates**). When the number is higher than its own, it downloads the new exe, swaps itself and restarts. Streams keep playing.

**To release an update:** build the new exe, raise `Updater.Version` in `src/MultiScreen.cs`, put the exe here and set `version.txt` to the same number, in one commit.

## Source
`src/` has the code (C#, WinForms, .NET Framework 4.8) and `build.sh`.
