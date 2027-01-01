# Privacy on Windows

Glass Widgets runs on your PC. It has no servers, no accounts of its own, no analytics, no crash
reporting and no tracking. Nothing you do in it is sent to us, because there is no "us" to send it to.

The Mac version is described in [PRIVACY.md](PRIVACY.md). This page is about the Windows app. A widget
only reads or contacts something while it's turned on, and most pause while your windows cover them.

## Signing in (AI limits and Schoolwork)

Chrome and Edge lock their sign-ins so that no other app can use them. Glass Widgets doesn't try to get
around that. When you click **Sign in** on the Accounts page, it opens the site in a window of its own,
made with Microsoft's WebView2 (the engine behind Edge).

- You type your password into the site itself. Glass Widgets doesn't read what you type.
- Each AI service has its own cookies, kept apart from the others and from your browser, in
  `%LOCALAPPDATA%\GlassWidgets\WebView2`. WebView2 encrypts them for your Windows account.
- AI limits asks each site for the numbers its own usage page shows, from a hidden page on that site.
  The cookies never leave the web engine, and nothing is sent anywhere else.
- **Sign out** deletes that service's cookies.
- If a site shows a check for robots, the app stops and says so. It never tries to get past one.

### Schoolwork

- Home Access Center's cookies are only sent to the address you typed, over https. The app reads your
  classes, assignments, grades and the student's name.
- Google's sign-in cookies are only sent to `classroom.google.com`. **A Google sign-in opens more than
  Classroom**, so the app uses it for three things only: seeing which account is signed in, asking which
  classes it's in, and asking which work is due, missing or done. Google has no official way to do this
  for students, so these requests go to the private service Classroom's own site uses.
- Nothing at school is ever changed, and nothing is turned in: the app has no request that could.
- Assignments and grades are saved encrypted for your Windows account. **Disconnect** deletes them and
  signs you out of both sites in the app's window.

## Claude Code and Codex

The agent widgets read the session logs these tools keep in `%USERPROFILE%\.claude` and
`%USERPROFILE%\.codex`: whether a session is working, its project, title, plan, tokens and cost. To match
sessions to running programs, the app looks at the command line and folder of Claude Code and Codex
processes. Chat text isn't saved or sent anywhere. Session Finder and Prompt Shelf show titles and prompts
from your own files.

**Approval Inbox** only works if you add its hook, with a click in its options. That adds one entry to
`%USERPROFILE%\.claude\settings.json`, after saving a dated copy beside it, and the same button takes it
out. If you don't answer, or the app is off, Claude Code asks as usual.

## Clipboard, notes and what you type

- **Clipboard History** reads nothing until you press Start. It skips what password managers mark as
  private. Text is only saved after quitting if you turn that on, and then it's encrypted. Pictures are
  never saved.
- **Quick Capture** keeps your notes in `notes.json` in the app's folder, as plain text.
- **Next Meeting** keeps your calendar's private address encrypted, and only sends it to that calendar's
  server. It never shows the whole address again.
- Commands you type into My Command, Action Buttons, Focus Session or On Air run in PowerShell with your
  own rights.

## BlockDeck

The BlockDeck widget reads `%LOCALAPPDATA%\BlockDeck\status.json` and the small pictures of your looks, and runs
BlockDeck on this PC when you press a button. It contacts nothing. **Get BlockDeck** opens GitHub in your browser.

## Keys you paste

Keys on the Accounts page are encrypted for your Windows account (DPAPI), kept in
`%LOCALAPPDATA%\GlassWidgets\keys`, and each is only sent to its own service. **Remove** deletes it.

## What each widget contacts

| Widget | Contacts | What is sent |
| --- | --- | --- |
| AI limits, once you sign in | claude.ai, chatgpt.com, grok.com, cursor.com | That site's own sign-in |
| Schoolwork, once you sign in | Your school's Home Access Center, classroom.google.com | That site's own sign-in |
| PRs That Need You, CI Radar, Next Ticket, Worktree Board, Unpushed Work | GitHub, through your own `gh` and `git` | Searches for your PRs, issues and builds |
| Next Ticket, Deploy Board, Error Pulse, Production LLM Pulse | Linear, Vercel, Sentry, Langfuse, if you added a key | Your key and one kind of request |
| Provider Bills, Credits Left | The AI providers you added a key for | The key for that service only |
| AI Status Board | The status pages of Claude, OpenAI, Cursor, xAI and GitHub | Nothing about you |
| Model Board, Token Counter, AI Spend Today | openrouter.ai, models.dev | A request for public price lists. The text you count stays on your PC |
| Weather | open-meteo.com | The city you search for, and its position |
| Next Meeting | The server of the calendar address you pasted | That address |
| Connection Check | 1.1.1.1 and Microsoft's connection test page; Cloudflare's speed test only when you start it | Nothing about you |
| Remote Box | Only the servers you pick, over SSH with your own keys | One fixed read-only command |
| Container Deck, Local Models | Docker, Ollama and LM Studio on this PC | Requests to list, start and stop |
| Clipboard bridge, Drop shelf, Other computer | Your own paired computers, directly and encrypted. See [PRIVACY.md](PRIVACY.md) | What you send |

As with any website, a service you contact can see your internet address.

## What's saved, and how to delete everything

Everything is in `%LOCALAPPDATA%\GlassWidgets` (**General → Open data folder**): settings and layout, notes,
encrypted keys, sign-ins, saved clipboard text if you turned that on, schoolwork, price lists, daily
AI spend totals, your Glass Link identity, and `error.log`, which holds technical errors only. Received
files go to `Downloads\Glass Widgets`.

To remove everything: turn off **Start with Windows**, take the hook out in Approval Inbox's options if you
added it, quit the app, then delete that folder and the program.
