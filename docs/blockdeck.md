# The BlockDeck widget

[BlockDeck](https://github.com/aneeshk35/block-deck) is a separate app for Windows 10 and 11: wallpapers that
move, rain on glass, and one button that hides every window. The **BlockDeck** widget in Glass Widgets
for Windows shows the look that's on and lets you change it from the desktop. Anyone who has both apps
can use it, with nothing to set up.

- **Previous**, **Next** and **Shuffle** put on another look. They skip BlockDeck's still pictures and "My old setup". Pictures you add yourself take part.
- **Rain** turns the rain on the glass on or off for the look that's on.
- **Hide all** hides every window. Press it again to bring them back.
- The list button at the top, or **BlockDeck options…** in the right-click menu, shows every look with
  its picture. Click one to put it on. **Open BlockDeck** is there too.

## Get it

1. Turn on **BlockDeck** on the Widgets page of Glass Widgets, under Everyday.
2. Without BlockDeck on the PC, the widget has a **Get BlockDeck** button. It opens the
   [download page](https://github.com/aneeshk35/block-deck/releases/latest) in your browser; the widget
   never downloads or installs anything itself.
3. Start BlockDeck once. The widget finds it by itself within half a minute.

## Build on it

The widget has no special access. It reads one file and runs one program, and your own script, Stream
Deck button or widget can do the same.

### status.json

BlockDeck writes `%LOCALAPPDATA%\BlockDeck\status.json` when it starts and after every change of look,
rain or the list of looks. It's UTF-8 without a byte order mark, and is swapped in whole.

```json
{
  "api": 1,
  "version": "1.0.0",
  "exe": "C:\\Apps\\BlockDeck\\BlockDeck.exe",
  "current": "blackhole",
  "rain": true,
  "looks": [
    {
      "id": "blackhole", "name": "Event Horizon", "category": "Sci-fi",
      "still": false, "moving": true, "rain": true, "canRain": true,
      "thumb": "C:\\Apps\\BlockDeck\\themes\\blackhole\\thumb.jpg"
    }
  ]
}
```

| Field | Meaning |
| --- | --- |
| `api` | 1. It only goes up when something changes that would break readers |
| `version` | BlockDeck's own version |
| `exe` | The program to run for commands |
| `current` | The `id` of the look that's on, or `""` |
| `rain` | Whether it rains on the look that's on |
| `looks` | Every look. `still` ones are plain pictures that Next, Previous and Random skip. `moving` ones are living scenes or videos. Rain can't be put on when `canRain` is false. `thumb` is a small picture, and may be missing |

Skip fields you don't know. Treat a missing or unreadable file, or an `exe` that isn't there, as "not
installed". If you start what `exe` says, check first that it's a full path on this PC to a file called
`BlockDeck.exe`.

### Commands

Run `BlockDeck.exe` with one of these. It ends when it's done.

| Command | What it does |
| --- | --- |
| `--status` | Prints the same JSON, and writes status.json again |
| `--apply <id>` | Puts on a look |
| `--next`, `--prev` | The look after or before this one |
| `--random` | Another look, never a `still` one or "My old setup" |
| `--rain on`, `--rain off`, `--rain toggle` | Rain on the look that's on |
| `--toggle` | Hides every window, or brings them back |
| `--hide`, `--show` | Only the one or the other |
| `--open` | Opens the BlockDeck window |

| Exit code | Meaning |
| --- | --- |
| 0 | Done |
| 1 | It didn't work |
| 2 | It doesn't know that command or look |
| 3 | Some windows couldn't be hidden |

### From PowerShell

```powershell
$deck = Get-Content "$env:LOCALAPPDATA\BlockDeck\status.json" -Raw -Encoding UTF8 | ConvertFrom-Json
$deck.looks | Format-Table id, name, category

# A random look from one category, and rain on it
$look = $deck.looks | Where-Object category -eq 'Sci-fi' | Get-Random
$run = Start-Process $deck.exe -ArgumentList '--apply', "`"$($look.id)`"" -Wait -PassThru
if ($run.ExitCode -eq 0) { Start-Process $deck.exe -ArgumentList '--rain', 'on' -Wait }
```

`-Wait` matters: BlockDeck is a windowed program, so PowerShell would otherwise go on before it's done.

## In the code

- `windows/GlassWidgets.Core/Features/BlockDeck`: reading status.json, running commands, and their checks.
  `dotnet run --project windows/GlassWidgets.Tests -- BlockDeck` runs them.
- `windows/GlassWidgets.Windows/Features/BlockDeck`: the widget and its options.
  `GlassWidgets.exe --selftest BlockDeckView` lays it out in every state and size. Set
  `GLASSWIDGETS_PICTURES` to a folder to get the drawings.
