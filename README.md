# Islet

A small island at the top of your screen for Windows 10 and 11. At rest it shows the time and what's playing. Point at it and it opens into music controls, clipboard history, reminders, a volume mixer and more.

![The island at rest](docs/resting.png)

![Home](docs/home.png)

## What it does

- **Music:** song, cover, seek bar and controls for any player Windows knows about, with bars that follow the actual sound.
- **Clipboard:** history of text, pictures and files, with pinning. Entries that password managers mark as private are skipped.
- **Shelf:** drop files to keep them handy, or share them with a phone by QR code.
- **Reminders:** typed in plain words, such as "call mom in 20m" or "standup at 9:30 weekdays", plus a focus timer.
- **Controls:** master volume, a slider per app, brightness for every monitor, microphone mute, PC stats and a frame counter.
- **Widgets:** clock, world clock, weather, to-do, photos and Bluetooth batteries, which can also be pinned to the desktop.
- **More tabs:** apps, notifications, coding agent status, stream tools (Twitch chat, OBS recording timer) and a web drawer. Hide the ones you don't need.
- **OLED care:** moves to any monitor, shifts a little every minute, and can hide until you reach for it.

![Controls](docs/controls.png)

![Widgets](docs/widgets.png)

![Reminders](docs/reminders.png)

## Shortcuts

| Keys | Action |
|---|---|
| Ctrl+Alt+N | Open or close the island |
| Ctrl+Alt+M | Mute or unmute the microphone |

## Build it

You need Windows and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
.\publish\Islet.exe
```

The result is one file. To run it on another PC, install the .NET 10 Desktop Runtime and ASP.NET Core Runtime there. The Web tab also needs the WebView2 runtime, which Windows 11 includes.

## Test it

```powershell
$env:ISLET_DATA = "$env:TEMP\islet-test-data"
.\publish\Islet.exe --test "$env:TEMP\islet-test"
```

This writes `result.txt` and a picture of every screen to that folder. `ISLET_DATA` keeps the test away from your own settings. The test also nudges each monitor's brightness and one app's volume, then puts them back. Some checks need speakers, a graphics card and an internet connection.

## Privacy

There is no account and no tracking. Settings, reminders and pinned clips are kept in `.islet` in your user folder. These go online only when you use them:

- **Lyrics:** sends the song and artist name to lrclib.net. Off by default.
- **Weather:** sends the city you pick to open-meteo.com.
- **Twitch chat, YouTube Live and web pages:** connect to those sites.

Sharing with a phone runs over your own network without encryption, behind a random link, and stops after 15 idle minutes. The music bars measure your speaker output and never record it.

## Known limits

- No processor temperature, since that needs a driver.
- The Glass theme is see-through but doesn't blur.
- Brightness needs a monitor that accepts DDC/CI commands.
- English only.

## License

[MIT](LICENSE)
