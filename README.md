# Glass Widgets

Desktop widgets in dark glass that fades into your wallpaper, centred on AI agents, code and everyday things people check. 63 on macOS (native Swift) and 62 on Windows (C# and WPF), each with a small app window for choosing widgets and an icon in the menu bar or tray for quick changes.

This page describes the Mac app first. **[Windows is further down](#windows)**, with what's different there.

## Widgets

The first 12:

| Widget | What it shows | Where the data comes from |
| --- | --- | --- |
| AI activity | How many prompts are running in Claude, ChatGPT, Gemini, Grok and Grok Bot, in their desktop apps, browser tabs and command-line tools | Accessibility (AI apps and browser tabs) + Claude Code/Codex session logs, browser extension optional |
| Tasks | Terminal commands over 3s, browser downloads, Claude Code sessions (working, needs you, idle) | zsh hook, browser extension, Claude Code session logs |
| Fan | Spinning fan at a speed proportional to the real RPM | SMC (no admin rights needed). Shows "Fanless" on Macs without one |
| Vitals | CPU, GPU, memory, CPU temperature | Mach host stats, IOAccelerator, SMC |
| Network | Live download/upload speed with a sparkline | Interface byte counters |
| Batteries | Mac battery plus connected AirPods, keyboards, mice | IOPowerSources, System Information (refreshed every minute) |
| Now playing | Artwork, progress, play/pause/skip | Music and Spotify via AppleScript (macOS asks once per app) |
| Quick capture | Type a thought, press return; click a note to copy it | Saved in `~/Library/Application Support/GlassWidgets/notes.json` |
| AI limits | How much of each service's usage limit is used, and when it resets | Your browser's existing sign-ins (Claude, ChatGPT/Codex, Grok, and Grok Bot through cursor.com) or an in-app sign-in, Codex logs, and on-screen limit notices. Gemini has no usage meter |
| Clipboard bridge | "Send clipboard" pushes what you copied to your other computer. What it sends you appears as a note with a Copy button | Glass Link |
| Drop shelf | Drop files or folders to send them. Received files land in `Downloads/Glass Widgets` | Glass Link |
| Other computer | The paired computer's CPU, memory, battery and fan | Glass Link |

And 51 more:

**AI agents**

| Widget | What it shows | Needs |
| --- | --- | --- |
| Approval Inbox | Agents waiting on you, with allow and deny | Claude Code, a one-time hook you add |
| Done, Needs Review | Finished agent work you haven't looked at yet | Nothing |
| Agent Progress | What step each agent is on | Nothing |
| Context Gauge | How full each session's context is | Nothing |
| Cache Countdown | Time left before a session's prompt cache goes cold | Nothing |
| Runaway Alarm | Agents that look stuck or are burning tokens | Nothing |
| Quick Launch Agent | Start an agent in a recent project | Claude Code |
| Prompt Queue | Prompts lined up to run one after another | Claude Code |
| Prompt Shelf | Your saved prompts and slash commands | Nothing |
| Session Finder | Recent agent chats, ready to resume | Nothing |
| Agent Keep-Awake | Keeps your Mac awake while agents work | Nothing |
| MCP Health | Which agent tools are connected or failing | Claude Code |
| Agent Janitor | Leftover processes from closed agent sessions | Nothing |
| Live Diff Meter | Lines agents have added and removed | Nothing |

**Models and money**

| Widget | What it shows | Needs |
| --- | --- | --- |
| AI Spend Today | What today's agent work would cost at API prices | Nothing |
| AI Status Board | Whether Claude, OpenAI, Cursor, Grok or GitHub is down | Nothing |
| Provider Bills | What your API keys have cost this month | a provider key (OpenRouter, xAI, OpenAI, Anthropic…) |
| Credits Left | Prepaid balance at each AI provider | a provider key (OpenRouter, xAI, OpenAI, Anthropic…) |
| Model Board | New AI models, prices and shutdowns | Nothing |
| Token Counter | Tokens and price for any text or file | Nothing |
| Local Models | Which local models are in memory | Ollama or LM Studio |
| Production LLM Pulse | Your live AI app's last hour | Langfuse key |

**Code and shipping**

| Widget | What it shows | Needs |
| --- | --- | --- |
| PRs That Need You | Reviews, failed checks and PRs ready to merge | GitHub CLI (`gh`) |
| CI Radar | Builds running on your branches | GitHub CLI (`gh`) |
| Next Ticket | Your assigned issues, most important first | GitHub CLI (`gh`) |
| Deploy Board | Latest deploy of each project | Vercel key |
| Error Pulse | New and rising errors in your live app | Sentry key |
| Localhost Board | Dev servers running on this Mac | Nothing |
| Worktree Board | Every git worktree and which are safe to delete | Folder access, if macOS asks |
| Unpushed Work | Projects with work you haven't pushed | Folder access, if macOS asks |
| Container Deck | Docker containers and their health | Docker |
| My Command | The output of any command you choose | Nothing |
| Cloud Context | Which cloud accounts are active | Nothing |
| Remote Box | GPU, memory and disk on your servers | Nothing |

**School**

| Widget | What it shows | Needs |
| --- | --- | --- |
| Schoolwork | What's due, what's missing and your grades, from Home Access Center and Google Classroom | your school connected |

**This Mac**

| Widget | What it shows | Needs |
| --- | --- | --- |
| Process Killer | What's eating your CPU and memory | Nothing |
| Audio Switcher | Switch speaker and mic in one click | Nothing |
| On Air | A clear light when your mic or camera is live | Nothing |
| Connection Check | Whether your internet is really OK | Nothing |
| Disk Space Rescue | Free space, and big folders you can rebuild | Nothing |

**Everyday**

| Widget | What it shows | Needs |
| --- | --- | --- |
| Action Buttons | Your own buttons for Shortcuts, scripts and links | Nothing |
| Next Meeting | A countdown to your next call, with one-click join | Calendar access |
| Reminders | Today's reminders, ready to tick off | Reminders access |
| Focus Session | A timer ring for one task | Nothing |
| Multi Timer | Several named countdowns at once | Nothing |
| Team Time Zones | Your teammates' local time | Nothing |
| Clock and Calendar | The time and a small month view | Nothing |
| Screenshot Tray | Recent screenshots, ready to drag | Folder access, if macOS asks |
| Clipboard History | Recent copies, with a pinned row | Nothing |
| Color Picker | Pick any color on screen and copy it | Nothing |
| Weather | Now, and when the rain starts | location, or type a city |

Each data source only starts when a widget that needs it is shown, and slows down or stops while the widget is covered.

Anything that deletes, stops, merges or quits asks for a second click first, and checks again right before it acts.

### Schoolwork

Accounts page → **School**: pick the browser profile your school account is in and your Home Access Center address. It uses the sign-ins already in that browser, and the widget says so with a **Sign in** button when Home Access or Classroom has signed you out.

- **Home Access Center:** due and missing work, and class averages, for the marking period the site shows.
- **Google Classroom:** what's due and what's missing in every class, like Classroom's own To-do page. Finished work also clears its open copy from Home Access.
  - Google has no official way to do this for students, so this uses the private service the Classroom site itself uses. It can stop working whenever Google changes the site; the widget then says so instead of showing nothing due.
  - That service can also turn work in. The app can only send two requests to it, "which classes" and "which work", and both only read (`ClassroomCall` in `GoogleClassroom.swift`).
  - Chrome has to be opened now and then. Google's sign-in goes stale about two hours after the browser last renewed it.
  - If your school blocks this, choose **Only use class calendars** instead: due dates only, from Calendar on your Mac (add the school Google account in System Settings → Internet Accounts).
  - What's known about the service comes from [GoogleClassroomAPI](https://github.com/Felix3322/GoogleClassroomAPI) (MIT) and others who took the site apart.
- It hasn't been tested with a real school account yet.

## Detailed or simple

Every widget has two looks. **Detailed** shows everything. **Simple** is one square with one number, ring or shape and a few words. Click a simple widget to peek at the detailed one. Choose for all of them on the Appearance page, from the menu bar, or per widget with a right-click. Each look remembers its own layout.

## Clean Up

**Clean Up** drops every widget into an even grid, like Finder's Clean Up. Use the menu bar, the Widgets page or a right-click on any widget. By default each widget goes to the nearest free spot; **Arrange** can instead center them all or line them up on the left or right. **Undo** puts them back. **Snap to grid** keeps them lined up whenever you drag one.

## Build and run

Needs macOS 14+ and Xcode Command Line Tools (`xcode-select --install`). Full Xcode isn't required.

```bash
./scripts/build-app.sh --run
```

This builds `build/Glass Widgets.app` (universal: Apple Silicon and Intel) and launches it. The first launch opens the app window with a short welcome: pick widgets, allow Accessibility, sign in. A new install starts with only Fan (on Macs that have one), System vitals, Network and Quick capture, which need no permission and no network, so nothing asks for access or announces the Mac on the network until you turn on a widget that needs it. Copies that ran an earlier version keep the widgets they had.

Build options: `--native` builds for this Mac only (faster), `--install` copies the app to `~/Applications`, removes the copy in `build/` so there's only one, and opens it (with `GLASS_QUIET=1`, in the background with no window). Set `GLASS_SIGN_IDENTITY` to sign with a real certificate; otherwise the script uses a certificate called "Glass Widgets Local Signing" if this Mac has one, which keeps permissions across rebuilds, and signs ad-hoc if not, which makes macOS forget them each time.

### The app window

Open it from the menu bar icon (**Open Glass Widgets…**, ⌘,), or open the app again from Finder or Spotlight (the way back in if you hide the menu bar icon). Pages:

- **Widgets:** previews of every widget over your wallpaper, with search, filters and what each one needs. Turn them on and off here, and open a widget's options.
- **Accounts:** **Use Chrome** (or Comet, Brave, Arc, Edge) lets AI limits read real usage with the Claude, ChatGPT, Grok and Cursor (for Grok Bot) sign-ins already in your browser. macOS asks once to allow "Chrome Safe Storage". Safari and Firefox users can sign in inside the app instead.
- **Permissions:** Accessibility, Music/Spotify automation, Calendar, Reminders, location, local network, plus the optional browser extension and terminal tracking.
- **Devices:** pair your other Mac or PC (Glass Link).
- **Appearance:** the **Detailed** or **Simple** look, lettering, Clean Up and Snap to grid, **Feathered glass** (fades into the wallpaper) or **Liquid Glass** (Apple's material, macOS 26+), how dark the glass is, lock positions, reset layout.
- **General:** open at login, keep in Dock, show in menu bar.

The menu bar menu keeps quick toggles for widgets, glass and layout. Drag any widget to move it. It snaps to the same grid Clean Up uses, unless you turn off **Snap to grid**. Right-click a widget to remove it. Positions are saved only when you move a widget (or reset the layout). If a widget was saved on a display that isn't connected, it's placed on one that is for now and goes back when that display is.

Debug helpers:

```bash
.build/debug/GlassWidgets --probe              # raw fan, network and AI-process readings
.build/debug/GlassWidgets --ai-probe           # one Accessibility scan and session-log read: counts, roles, flags only
.build/debug/GlassWidgets --selftest           # every widget group's checks, on made-up data (debug builds only)
.build/debug/GlassWidgets --grid-selftest      # Clean Up on thousands of layouts (debug builds only)
.build/debug/GlassWidgets --limits-selftest    # usage parsers against sample responses (debug builds only)
GLASS_PROFILE=sheet .build/debug/GlassWidgets --widget-sheet out/ [kinds]   # both looks of each widget as PNGs, sample data
"build/Glass Widgets.app/Contents/MacOS/GlassWidgets" --preview out.png       # render widgets over the wallpaper
GLASS_PROFILE=preview .build/debug/GlassWidgets --window-preview out/          # render every app-window page to PNGs
```

A bare build never opens windows by itself: without the app bundle it exits unless one of these flags is used or `GLASS_ALLOW_UI=1` is set.

`GLASS_PROFILE=preview` keeps the preview's settings and ports separate from your real copy; `GLASS_PREVIEW_SAMPLES=1` adds made-up usage numbers (in memory only) to check the account layout. Release binaries are in `.build/<arch>-apple-macosx/release`; the universal one is `build/GlassWidgets-universal`.

## How AI activity works

With Accessibility allowed, the app looks at the Claude, ChatGPT, Gemini and Grok desktop apps, and at claude.ai, chatgpt.com, gemini.google.com and grok.com in Safari, Chrome, Comet and other browsers. A visible Stop button means a reply is being written (in the desktop apps, one next to the message box; lists such as the sidebar are never read). It never reads or saves your chats. Claude Code and Codex sessions are read from their own logs, which say exactly whether a session is working, waiting for you, or idle. Claude Code writes nothing while it asks for permission to run a tool, so a tool call that has gone quiet without starting a command of its own shows as "needs you". Scans run every 2 seconds on a background queue and stop completely while the widgets are hidden.

See [docs/PRIVACY.md](docs/PRIVACY.md) for exactly what's read, what's kept and how to remove everything.

## Browser extension (optional: downloads, Chrome tabs)

Permissions page → **Browser extension**, or load `extension/` as an unpacked extension in Chrome, Arc, Edge or Brave. The app keeps a copy in `~/Library/Application Support/GlassWidgets/extension` (refreshed on every launch), and **Show extension…** reveals that copy, so the extension keeps working when the app moves or updates.

The extension reports browser downloads to Tasks, and Chrome AI tabs as a backup to Accessibility. Chat text never leaves the page. It only talks to the app's local API.

## Terminal tracking

Permissions page → **Terminal tracking** copies a line for your `~/.zshrc` that sources the hook's copy in `~/Library/Application Support/GlassWidgets/shell` if it's there, so moving or deleting the app never breaks a new terminal. The hook does nothing while the app isn't running (it checks the app's process ID in `api.json`), and commands typed with a leading space are never reported.

## Cross-device (Glass Link)

Macs and Windows PCs running Glass Widgets find each other on the local network and talk directly. Nothing goes through a server. Full spec: [docs/PROTOCOL.md](docs/PROTOCOL.md).

- **Pairing:** app window → **Devices** → **Pair**. Both screens show the same 6-digit code. Confirm on both. A request from another computer opens the Devices page without taking focus from the app you're in, and its **Pair** button isn't bound to Return and only works after a second, so a stray keystroke can't accept it.
- **Encryption:** every connection uses a fresh P-256 key exchange plus each device's identity key, then AES-256-GCM. A device that wasn't confirmed during pairing can't connect. Pairing commits to its hello before seeing the other side's, so a man in the middle can't search for matching codes.
- **Limits on strangers:** connections that haven't authenticated get 15 seconds, 16 KiB frames, and at most 16 at a time. Pairing expires after 2 minutes, and repeated pairing requests from one address are held off for up to 10 minutes.
- **Tested:** Mac ↔ Mac and Mac ↔ C# (the Windows protocol library, run on this Mac) both pass pairing, clips, status, files with checksum checks, and reconnects. The two haven't been linked on real hardware yet, a Mac and an actual PC on one network.
- **Passwords:** clipboard items that password managers mark as concealed are never sent.
- **Discovery:** a UDP broadcast every 5 seconds on port 47813. If your network blocks that, use **Connect by address**.
- **Ports:** TCP 47812 for the link, UDP 47813 for discovery. On Windows, allow Glass Widgets on private networks when the firewall asks.

### Testing two devices on one Mac

Debug builds accept a few environment variables that let two separate copies of the app run on one Mac:

```bash
swift build
GLASS_ALLOW_UI=1 GLASS_PROFILE=a GLASS_HEADLESS=1 GLASS_LINK_PORT=47832 GLASS_API_PORT=47831 GLASS_TEST_AUTOPAIR=1 .build/debug/GlassWidgets &
GLASS_ALLOW_UI=1 GLASS_PROFILE=b GLASS_HEADLESS=1 GLASS_LINK_PORT=47842 GLASS_API_PORT=47841 GLASS_TEST_AUTOPAIR=1 \
  GLASS_TEST_PAIR_WITH=127.0.0.1:47832 GLASS_TEST_SEND_CLIP="hello" GLASS_TEST_SEND_FILE=/path/to/file .build/debug/GlassWidgets
```

Each profile has its own identity, paired devices and settings (`~/Library/Application Support/GlassWidgets-<profile>`). The `GLASS_TEST_*` hooks are compiled out of release builds.

## Windows

`windows/` is the Windows version: C#, .NET 10 and WPF, for Windows 10 (2004) and later. It has the same widgets, both looks, Clean Up, Snap to grid, the app window, and Glass Link to your Mac.

**Get it:** open the latest run under **Actions → Windows** on GitHub and download `GlassWidgets-windows-x64`, or build it on a PC (or a Mac) with the .NET 10 SDK:

```bash
dotnet publish windows/GlassWidgets.Windows -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

It isn't signed, so SmartScreen warns the first time: **More info → Run anyway**.

What's different from the Mac:

- **Not there:** Fan (Windows has no way to read it without a driver) and Reminders.
- **Only there:** BlockDeck, which shows the wallpaper that's on in [BlockDeck](https://github.com/aneeshk35/block-deck), a separate app for Windows 10 and 11, with buttons for the next one, rain, and hiding every window. How it works, and how to use BlockDeck from your own scripts: [docs/blockdeck.md](docs/blockdeck.md).
- **AI limits and Schoolwork ask you to sign in once**, in a sign-in window of the app. On Windows, Chrome and Edge lock their sign-ins to themselves, and the app doesn't try to get around that. The window keeps its own cookies, apart from your browser's, and **Sign out** deletes them.
- **AI activity counts Claude Code and Codex only**, from their logs. It doesn't look at browser tabs or desktop apps.
- **Tasks** shows Claude Code and Codex sessions and browser downloads, not terminal commands.
- **Next Meeting** reads your calendar's private address (Google Calendar: Settings → your calendar → *Secret address in iCal format*). It's stored encrypted and only sent to that calendar's server.
- **Weather** goes by the city you choose.
- The glass fades out but doesn't blur what's behind it.

What it reads, keeps and contacts is in [docs/PRIVACY-WINDOWS.md](docs/PRIVACY-WINDOWS.md).

| Project | What it is |
| --- | --- |
| `GlassWidgets.Windows` | The app: windows, views and everything that talks to Windows |
| `GlassWidgets.Core` | What doesn't need Windows: parsers, rules, the grid. Tested on any system |
| `GlassWidgets.Tests` | Runs the Core checks: `dotnet run --project windows/GlassWidgets.Tests` |
| `GlassLink.Core` | The Glass Link protocol: identity, encryption, pairing, discovery, transfers |
| `GlassLink.TestClient` | Runs the C# protocol code against the Mac app |

Every push is built and checked on a real Windows machine by GitHub (`.github/workflows/windows.yml`). It runs the self-tests, draws every widget and page as pictures on made-up data, and runs the app with every widget on. The same can be done by hand: `GlassWidgets.exe --selftest`, `--widget-sheet out [kinds]`, `--window-preview out` and `--smoke out`.

## Local API

The app listens on `127.0.0.1` only, on the first free port of 47811, 47814–47818 (so two users logged in at once each get one). Once it's listening it writes `{"port", "pid", "token"}` to `api.json` in its support folder (readable only by you, deleted on quit, and removed at the next launch if the app didn't quit cleanly). The app treats SIGTERM like a normal quit, so `kill` and the build script's restart clean up too. Every request needs either `x-glass-token: <token>` or `x-glass-widgets: 1`, and requests from web pages (any `Origin` that isn't a browser extension) are refused, so a web page can't send it fake data. Terminal commands (`source: shell`) need the token; the header alone can only report AI tabs and downloads. At most 50 tasks are kept, and none while the Tasks widget is off. The server runs only while AI activity, AI limits or Tasks is on the desktop (or the app window is open); it stops and removes `api.json` when the window closes and none of them is on, so the terminal hook goes quiet.

| Method | Path | Body |
| --- | --- | --- |
| GET | `/v1/ping` | |
| POST | `/v1/ai/tab` | `{tabId, site: claude\|chatgpt\|gemini\|grok, generating, limited, resetText?}` |
| POST | `/v1/ai/tab-closed` | `{tabId}` |
| POST | `/v1/tasks` | `{id, state: start\|progress\|end, title?, source: shell\|download, progress?, code?, pid?}` (`pid`: the shell, so a closed terminal's command is dropped) |

## Layout

```
Sources/CSystem/        C: SMC reader, network counters, AI process scan, discovery beacon, debug capture
Sources/GlassWidgets/
  App/                  the app window: widget gallery, accounts, permissions, appearance, general, welcome
  Features/             the 51 newer widgets, one folder per group, each with a self-test
  Core/                 widget registry, grid, simple look, glass windows, feathered mask, settings, layout, theme, permissions
  Services/             data sources (one per kind of data) and the local server
  Link/                 Glass Link: identity, encryption, connections, pairing UI
  Widgets/              SwiftUI views
extension/              Chrome MV3 extension
shell/                  zsh hook
windows/                the Windows app and the C# protocol library
docs/                   protocol spec, privacy, preview image
scripts/build-app.sh    builds and signs the universal .app
scripts/make-icon.swift draws Resources/AppIcon.icns
```

## Not built yet

- **Weather for a paid release:** it uses Open-Meteo, whose free service is for non-commercial use only. Selling the app or showing ads needs one of their plans.
- **Windows:** it has only run on GitHub's Windows machine so far, with made-up data. Sign-ins, Bluetooth batteries, audio devices, media keys and several monitors still need a try on a real PC.
- **Public release:** Developer ID signing and notarization (then the Mac private key moves to the Keychain), Sparkle auto-updates, and a signed Windows installer.
- **Shared Macs:** Glass Link's TCP 47812 and UDP 47813 are fixed, so two users logged in at once clash. The browser extension can reach the other user's local API (see PRIVACY.md); Chrome native messaging would fix that.
