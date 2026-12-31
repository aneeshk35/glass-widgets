# Privacy

Glass Widgets runs on your Mac. It has no servers, no accounts of its own, no analytics, no
crash reporting and no tracking. Nothing you do in it is sent to us, because there is no "us" to
send it to.

This page explains what the app reads, what it keeps, what leaves your Mac, and how to remove
everything.

The Windows app has its own page: [PRIVACY-WINDOWS.md](PRIVACY-WINDOWS.md).

## What it reads on your Mac

Each of these only runs while a widget that needs it is showing.

### AI apps and browser tabs (Accessibility)

If you allow Accessibility access, the AI activity and AI limits widgets look at the Claude,
ChatGPT, Gemini and Grok desktop apps, and at those services' tabs in Safari, Chrome, Comet and
other browsers. They check two things:

- whether a **Stop** button is showing, which means a reply is being written
- whether a **usage-limit notice** is showing, and when it says the limit resets

Button labels are checked and then dropped. Lists (such as the sidebar of past conversations and
the messages) are skipped, and in the desktop apps a Stop button only counts when it sits next to
the message box. To find limit notices, the app reads only the parts of the window where notices
appear (alerts, sheets, status messages, the area by the message box, but not the text you're
typing there), never the conversation. The only text it keeps is a reset time from a notice that
looks like one, such as "4:00 PM" or "in 2 hours", at most 40 characters long. All of this happens
in memory and nothing is saved.

Chrome and other Chromium browsers only show their page contents to accessibility tools when asked.
If a browser window shows no page at all and a window's title names Claude, ChatGPT, Gemini or Grok
(the title is checked and dropped), the app switches on the same setting VoiceOver uses. It switches
it off again when no AI page has shown in that browser for two minutes, when the widgets are hidden
or covered, and when the app quits. It remembers which browsers it switched it on in (their process
IDs, in its preferences), so if the app crashes or is force quit, it switches the setting off in
those browsers the next time it starts.

You can turn Accessibility off at any time in System Settings › Privacy & Security ›
Accessibility. The widgets then show less.

### Claude Code and Codex session logs

Claude Code and Codex write logs of each session in your home folder (`~/.claude/projects` and
`~/.codex/sessions`). The app reads the end of recently changed logs to see whether a session is
working, waiting or idle, and whether it hit a usage limit. It only looks at entry types, stop
reasons, tool names, timestamps and Codex's own rate-limit numbers. It never keeps message text,
and the only thing it shows about a session is its project folder's name.

It also looks at running Claude Code, Codex and Gemini command-line processes (which program it
is, its process ID, CPU use, start time, working folder, the session ID and `--fork-session` from
its arguments, and the `CLAUDE_CONFIG_DIR` and `CODEX_HOME` settings from its environment, to find
its logs) to match each one to its log. No other argument or environment variable is read: they
can hold prompts and passwords. To tell a tool that's running from one waiting for your permission,
it checks when the session's newest child process (the command a tool runs) started. That's
information Activity Monitor can show too.

The agent widgets (Session Finder, Quick Launch, Live Diff Meter and others) read a little more from
the same logs, only while one of them is on: the title of a chat, its folder, its model and its token counts. Agent Janitor and
Process Killer look at running programs the way Activity Monitor does. Nothing from the logs is sent
anywhere.

### Calendar, reminders and location

Next Meeting, Schoolwork, Reminders and Weather each ask for their own permission, and only when you
click a button. Calendar is only read. Reminders are read, ticked off and added when you do it.
Weather works without location if you type a city.

### Clipboard, screenshots, microphone and camera

- **Clipboard History** watches nothing until you press Start. Items that apps such as password
  managers mark as private are skipped. Copies stay in memory and are gone when you quit, unless you
  turn on "Remember after quitting", which saves text, links and file names (not pictures) in a file
  only your account can read. That file isn't encrypted.
- **Screenshot Tray** looks in your screenshots folder only after you press Start.
- **On Air** asks macOS whether the microphone or camera is in use, and by which app. It never
  listens or records.
- **Color Picker** uses the macOS eyedropper and gets only the color you click.

### Your projects and tools

Worktree Board, Unpushed Work, Localhost Board, Container Deck, Cloud Context and Disk Space Rescue
read git state, open ports, containers, the *names* of your active cloud accounts
(some of those files also hold keys, which are never kept or shown) and folder sizes. Projects in Desktop, Documents or Downloads are left out until you choose to include
them, because macOS asks first. Commands and buttons you set up in My Command and Action Buttons run
as you, exactly as you typed them.

### System sensors

Fan speed, temperatures, CPU, GPU, memory, network speed and battery levels come from macOS
itself. Bluetooth battery levels come from System Information. These numbers are shown and
not saved.

### Music and Spotify

The Now playing widget asks Music and Spotify what's playing, through AppleScript. macOS asks you
once per app before this works.

### Terminal commands

If you add the terminal hook to `~/.zshrc`, your shell tells the app when a command starts and
ends, with the first 100 characters of the command and the shell's process ID, so long commands
can show in the Tasks widget. This goes only to the app on this Mac and is kept in memory only.
Commands you type with a leading space (the usual way to keep one out of your history, often
because it holds a password) are never reported. The command text is passed to `curl` privately,
so other people logged in to this Mac can't see it in their process list. The hook only sends
anything while your copy of the app is running: it checks the app's process ID first, so a file
left behind by a crash never sends your commands to whatever listens on that port later.

### Browser extension

The optional browser extension does the same Stop button and limit-notice check inside the
Claude, ChatGPT, Gemini and Grok websites, and reports download names and progress for the Tasks
widget. It only ever talks to the app on this Mac (`127.0.0.1`). Chat text never leaves the page:
the limit check skips the message box and the messages, and only a reset time that looks like one
is sent. Download names come from the file name, never a link's query (which can hold its
credentials).

## Using your browser's sign-ins

The AI limits widget can show your real usage, such as "42% of your 5-hour limit", for Claude,
ChatGPT (Codex), Grok and Grok Bot. Click **Sign in** next to a service on the Accounts page (or on the
widget). The site opens in your own browser (Chrome, Comet, Brave, Arc or Edge), and if you're
signed in there, your usage shows up a few seconds later. You never sign in again.

- The first time, **macOS asks** whether Glass Widgets may use "Chrome Safe Storage" (or your
  browser's equivalent). That's the key Chromium browsers use to lock their cookies on a Mac. If
  you choose Deny, nothing is read. Choose Always Allow so macOS doesn't ask on every launch.
- On newer versions of macOS, your Mac also keeps other apps out of your browser's folder until you
  turn Glass Widgets on in **System Settings → Privacy & Security → Full Disk Access**. The
  Accounts page tells you when this is needed and opens that page for you. Glass Widgets still
  only opens the browser's cookie file, and only reads the sites named here.
- Be aware that this key technically unlocks **all** of that browser's cookies. Glass Widgets only
  ever unlocks the cookies for **claude.ai, chatgpt.com, grok.com and cursor.com** (Grok Bot's usage is
  kept on your Cursor account) and, if you connect a school, **your school's Home Access Center
  site** and **your Google sign-in**, for Google Classroom: it copies the browser's
  cookie file to a private temporary folder, reads just those sites' rows, and deletes the copy
  straight away. For claude.ai and cursor.com only the session cookie is sent. A service you've switched off
  on the Accounts page isn't read at all.
- Those cookies are only sent to the site they belong to (redirects to any other site are refused).
  For the AI services they're only used to ask for the usage numbers that site's own settings page
  shows. For ChatGPT, the session's access token is used for that one request and then dropped.
- For AI limits this happens about every 5 minutes, only while it's turned on and showing, and once
  when you open the Accounts page. For your school, see Schoolwork below.
- The key, the cookies, the tokens and the replies stay in memory. They're never saved or sent
  anywhere else. A small check log (`limits-check.log` in the app's folder) records each step's
  outcome, such as HTTP status codes and cookie *names*, so a check that fails can be explained.
  It never contains cookie values, tokens, account ids or what the sites replied.
- **Turn off** on the Accounts page forgets AI limits' copy of the key and every number read with it.
  Schoolwork keeps its own copy, in memory, until you click **Disconnect** under your school. To stop macOS
  allowing it, open Keychain Access, find "Chrome Safe Storage", and remove Glass Widgets under
  Access Control, and turn Glass Widgets off in Full Disk Access.

## Signing in inside the app (earlier versions)

Earlier versions of Glass Widgets could sign in to a service inside the app, in a separate,
private cookie store for each service. That's gone: **Sign in** now always opens your own browser.
If you signed in that way before, it keeps working until you click **Sign out** on the Accounts
page, which deletes that store.

## Schoolwork

Nothing is read until you connect your school on the Accounts page.

- While you set it up, the app reads the profile names and account addresses in each supported browser
  you have, and looks in each profile's cookie file for the *names* of sites that look like Home Access
  Center and for classroom.google.com. It unlocks no cookies for this. It's how it can suggest the
  right profile and address.
- For Home Access it unlocks only the cookies of the address you chose and sends them only to
  that site, over https, to read your Classwork page: classes, assignments and grades. The first time,
  it also opens the Registration page to read the student's name; nothing else on that page is kept.
- This happens about every 10 minutes while Schoolwork is on, even when it's covered, and usually
  keeps that Home Access session from running out.
- For Google Classroom it unlocks your Google sign-in cookies in that browser profile and
  Classroom's own, and sends them only to `classroom.google.com`, over https. **A Google sign-in opens
  more than Classroom**, so the app uses it for three things only: opening Classroom's home page to see
  which account is signed in, asking which classes it's in, and asking which work is due, missing or done.
  If the profile has several Google accounts, it opens that page for each of them (up to 8) to find the
  school's: the first time, after the app restarts, and at each check while the school account is signed
  out, can't be found or has no classes. It keeps their addresses so you can pick another.
- Those requests go to the private service Classroom's own site uses, because Google has no official one
  for students. This happens about every 10 minutes while your widgets are visible. While they're covered, it
  happens about once an hour if Home Access is connected too, and not at all otherwise.
- If you choose class calendars instead, your Google sign-in isn't used. Due dates come from Calendar on
  this Mac, if you allow it.
- Nothing at school is ever changed, and nothing is turned in: the app has no request that could.
- **Disconnect** deletes the saved assignments, grades and check log.

## Approval Inbox

Approval Inbox can answer Claude Code's permission questions if you add its hook, which you do with a
click in its options. That adds one entry to `~/.claude/settings.json`, after saving a dated copy
beside it, and the same button takes it out again. The request (the tool, its input and the folder)
goes only to the app on this Mac, with its secret key, and is kept in memory until it's answered. If
nobody answers or the app is off, Claude Code asks as usual.

## Keys you paste

Some widgets need a key from a service. You add it on the Accounts page. It's kept in your Mac's login
keychain, sent only to the service it belongs to, and never written to a log. **Remove** deletes it.
PRs That Need You, CI Radar and Next Ticket use the GitHub command-line tool's own sign-in instead;
Glass Widgets never sees that token.

## What each new widget contacts

Only while that widget is on, and none of it goes to us.

| Widget | Contacts | What is sent |
| --- | --- | --- |
| PRs That Need You, CI Radar, Next Ticket, Worktree Board, Unpushed Work | GitHub, through your own `gh` | Searches for your PRs, issues and builds; the repository's name. Merging or rerunning only after you confirm |
| Next Ticket | api.linear.app, if you added a key | Your key and one request for your open issues |
| Deploy Board | api.vercel.com | Your key |
| Error Pulse | sentry.io, or the server you typed | Your token and organization name |
| Provider Bills, Credits Left | openrouter.ai, api.anthropic.com, api.openai.com, management-api.x.ai, api.runpod.io, huggingface.co | The key for that service only, and this month's dates |
| Production LLM Pulse | Your Langfuse server | Your keys and a request for the last hour's totals |
| Model Board, Token Counter | openrouter.ai | A request for the public model list. The text you count stays on your Mac |
| AI Status Board | status.claude.com, status.openai.com, status.cursor.com, status.x.ai, githubstatus.com | Nothing about you |
| Schoolwork | Your school's Home Access Center address | That site's own sign-in cookies, to read your classes, assignments, grades and name |
| Schoolwork, if you chose to read Classroom | classroom.google.com | Your Google sign-in cookies, to read your classes and which work is due, missing or done |
| AI Spend Today | models.dev, at most once a day | A request for the public price list |
| Weather | open-meteo.com | The city you search for, and your location rounded to about 1 km |
| Connection Check | 1.1.1.1 and captive.apple.com every 20 seconds while visible; Apple's speed test only when you start it | Nothing about you |
| Remote Box | Only the servers you pick, over SSH with your own keys | One fixed read-only command |
| Container Deck | Your own Docker, which may be on another computer if you set it up that way | Requests to list, start, stop or restart containers |
| Local Models | Ollama and LM Studio on this Mac | The model's name when you unload it |
| MCP Health, Quick Launch Agent, Prompt Queue | Nothing directly. They run Claude Code or Codex, which contact their own services | The prompt you typed |

As with any website, a service you contact can see your internet address.

## Glass Link (your other computers)

The Clipboard bridge, Drop shelf and Other computer widgets connect your own Macs and PCs.

- Devices talk **directly** over your local network. Nothing goes through a server, ours or
  anyone else's.
- Every connection is **encrypted** end to end (a fresh key exchange each time, then AES-256-GCM),
  and only devices you confirmed with a matching 6-digit code can connect.
- While it's on, the app announces itself on your local network every few seconds with this
  computer's name, so your other devices can find it. Anyone on the same network can see that
  name, as with AirDrop or printer sharing.
- Clipboard items that password managers mark as passwords are never sent.
- What it shares: things you choose to send (clipboard, files), and this computer's CPU, memory,
  battery and fan status, only with paired devices.

## The local connection

The terminal hook and browser extension report to the app over a small web server that only
listens on `127.0.0.1`, so other computers can't reach it. It picks the first free port from
47811 and a few after it, so two people logged in to the same Mac can both use the app.

- Each time the app starts, it makes a new random key and saves it, with the port and the app's
  process ID, in `api.json` in its folder, readable only by you. The terminal hook sends that key,
  and only terminal commands that carry it are accepted.
- The browser extension can't read files, so it sends a special header instead. Websites can't
  send that header to your Mac, and requests from web pages are refused. With the header alone,
  only AI tab status and downloads can be reported, and the app keeps at most 50 tasks.

**One honest limit:** if two people are logged in to the same Mac at once, the browser extension
can't tell whose copy of the app it found. It could report one person's AI tab status and
download names to the other person's app. The terminal hook isn't affected: it only sends while
your own copy of the app is running (it checks the process ID in `api.json`, which only you can
read), and while it runs, that copy holds the port. If that matters to you, don't use the browser
extension on a shared Mac. Accessibility reading doesn't need the extension at all.

## What's saved, and where

| What | Where |
| --- | --- |
| Settings, widget layout, sign-in status and plan names, browsers it switched accessibility on in | `~/Library/Preferences/app.glasswidgets.mac.plist` |
| Notes, Glass Link identity key, paired devices, `api.json`, copies of the terminal hook and browser extension | `~/Library/Application Support/GlassWidgets/` |
| Keys you pasted on the Accounts page | Your login keychain, as "Glass Widgets: …" |
| Prompts you queued or saved, timers, buttons, and the last numbers some widgets showed | `~/Library/Preferences/app.glasswidgets.mac.plist` |
| Clipboard history, only if you turn on "Remember after quitting" | `~/Library/Application Support/GlassWidgets/clipboard-history.json` |
| Public model prices, and Remote Box's short-lived SSH connection files | `~/Library/Application Support/GlassWidgets/` |
| Schoolwork's assignments, grades, the student's name, a fingerprint of the student number, the addresses of the Google accounts found in the school profile, and a check log of status codes and counts (never names, grades or cookies) | `school-cache.json` and `school-check.log` in `~/Library/Application Support/GlassWidgets/`, readable only by you |
| Your school connection: the browser and profile name, the Home Access address, a fingerprint of the school Google account's address, and fingerprints of classes you turned off (**Disconnect** deletes these) | `~/Library/Preferences/app.glasswidgets.mac.plist` |
| Finished agent work you haven't looked at (project folder and time, no messages) | `~/Library/Preferences/app.glasswidgets.mac.plist` |
| Daily AI spend totals and the price list | `~/Library/Application Support/GlassWidgets/` |
| Cookies for AI services you signed in to | `~/Library/WebKit/app.glasswidgets.mac/` |
| Web caches from sign-in pages | `~/Library/Caches/app.glasswidgets.mac/` |
| Files your other computers sent you | `~/Downloads/Glass Widgets/` |

Nothing else is written to disk.

## How to delete everything

1. In the app, remove any keys on the Accounts page, turn off **Use Chrome**, sign out of each AI service you signed in to inside the
   app (this deletes its cookies), then quit the app.
2. Delete the app.
3. Delete these folders and files:

   ```bash
   rm -rf ~/Library/Application\ Support/GlassWidgets
   rm -rf ~/Library/WebKit/app.glasswidgets.mac ~/Library/Caches/app.glasswidgets.mac
   rm -rf ~/Library/HTTPStorages/app.glasswidgets.mac
   defaults delete app.glasswidgets.mac
   ```

4. If you want, delete `~/Downloads/Glass Widgets` (these are your files, so check first).
5. Remove the `glass-tasks.zsh` line from `~/.zshrc` (once the folder above is gone it does nothing,
   but it's tidier), and remove the browser extension.
6. Remove Glass Widgets from System Settings › Privacy & Security › Accessibility and Automation.
   Or run `tccutil reset All app.glasswidgets.mac`.
7. On your other computers, remove this Mac from Devices.

## Questions

If something here doesn't match what the app does, please report it so it can be fixed.
