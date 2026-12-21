# Attention MCP

[![build](https://github.com/gusarov/AttentionMcp/actions/workflows/build.yml/badge.svg)](https://github.com/gusarov/AttentionMcp/actions/workflows/build.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

A bidirectional desktop attention channel between AI agents and you, for Windows.
Agents call MCP tools; you see an always-on-top popup, an Action Center toast, a sound, a taskbar flash and a tray badge, and your answer goes back to the agent.

```
Copilot / Claude ──┐  stdio   ┌─ AttentionMcp.Server.exe ─┐
Claude Code hooks ─┼─────────►├─ AttentionMcp.Server.exe ─┼── named pipe (current user only) ──► AttentionMcp.Host.exe (tray)
scripts ───────────┘   CLI    └─ AttentionMcp.Server.exe ─┘                                       popups · toasts · sounds · history
```

* **Server** (`AttentionMcp.Server.exe`): one per MCP client, started by the client over stdio. Starts the host on demand.
* **Host** (`AttentionMcp.Host.exe`): a single tray process per user. It owns all UI and keeps history in `%LOCALAPPDATA%\AttentionMcp\history.json`.
* **Core**: the request lifecycle (`AttentionRequestStore`) and a line-delimited JSON IPC over the pipe `AttentionMcp-<user>`.

## MCP tools

| Tool | Blocks | Purpose |
|---|---|---|
| `notify` | no | Report something that happened (`info`, `success`, `warning`, `urgent`). |
| `ask` | yes | Ask for a decision with option buttons and/or a free-text reply. Sends progress notifications while it waits and cancels the popup if the agent aborts. |
| `ask_async` | no | Same as `ask`, but returns a `requestId` immediately. |
| `get_response` | optional | Read or wait for the answer to `ask_async` or `attract_attention`. |
| `cancel_request` | no | Withdraw a question that is no longer needed (closes its popup and toast). |
| `list_requests` | no | Recent or pending items. |
| `attract_attention` | optional | Urgent popup that takes focus and repeats sound and flash until you acknowledge it. |

Response `status`: `pending`, `answered`, `acknowledged`, `dismissed`, `timed_out` (reports `defaultOption` as the choice), or `cancelled`.
`channel` tells you where the answer came from: `popup`, `toast`, `timeout`, `agent` or `host`.

### Recommendations and auto-select (`ask`, `ask_async`)

* `recommended: ["Run tests"]` adds a ★ to those buttons and highlights them. The agent gets the plain option name back.
* `optionReasons: {"Run tests": "safer, ~3 min"}` lists a short reason under the message for each option.
* `autoSelectRecommended: true` with `timeoutSeconds > 0` picks the first recommended option when time runs out. The result is `timed_out` with `choice` set, and the popup shows "Auto-selects ★ … in m:ss". An explicit `defaultOption` takes precedence.
* With `timeoutSeconds: 0`, it waits until you answer.

## Loop guard

The host rate-limits each MCP session separately. The session key is the client name, folder and server process id, which the agent can't change. The guard stops a runaway agent loop from flooding you:

| Limit (per session) | Default | On breach |
|---|---|---|
| `notify` | 5 per minute, 30 per hour | trip |
| `ask` / `ask_async` | 5 per 10 min | trip |
| unanswered questions | 2 at once | the call is rejected right away (a soft limit, not a trip) |
| `attract_attention` | 1 per 10 min | trip |
| questions you dismiss in a row | 3 | trip |

**What a trip does:**
- The session is muted for 15 min. A second trip mutes it for 60 min, and a third blocks it until the session restarts.
- One red **Loop guard** popup appears, showing the reason and the session's recent calls. Its buttons are **★ Keep muted**, **Release** and **Block session**.
- Every further call from that session is **held** for up to 5 min, which slows the agent's loop. It then fails with `rate_limited: … Stop calling attention tools and report to the user in chat instead.`
- **Release** lets the held calls through right away and lifts the limits for 10 min. The tray menu also has **Release all held sessions** and a **Loop guard** on/off toggle.

At most 4 popups are visible at once. Anything beyond that waits behind a "+N more waiting" card and appears as you clear the visible ones. Loop guard alerts always show.

All limits are in `%LOCALAPPDATA%\AttentionMcp\settings.json` under `loopGuard`, `maxVisiblePopups` sets the popup cap and `popupPosition` where popups appear.

Messages support light markdown: `**bold**`, `*italic*`, `` `code` ``, `- bullets`, `# headings`, fenced code and links.

## Surfaces and behaviour

* **Popup**: stacks on the right edge of the screen (bottom right by default; tray menu **Popup position**, or `popupPosition` in settings: `bottom_right`, `right_center`, `top_right`). It is draggable and doesn't steal focus (except for `urgent`).
* **Open**: popups and toasts from an agent have an **Open** button that brings the agent's window to the front: the Claude app, VS Code or the terminal the agent runs in (the nearest ancestor process that owns a window). For Claude Code in the Claude desktop app it also switches to the exact session through a `claude://code/continue?session=local_…` link. Open marks a notification as read and leaves a question open.
  Enter sends the reply, Shift+Enter adds a new line and Esc dismisses. Notifications auto-hide after 12 s and stay *unread* in the tray. They take turns: only the oldest one counts down, and the next starts its 12 s when it closes, so several never vanish together while you read one. After a restart, unread hub notifications from the last 24 hours pop up again; older ones come back quietly, unread in the tray. Open questions always pop up again. Click OK or ✕ to mark a notification read everywhere; one that hides by itself stays unread.
* **Toast**: mirrored silently into the Action Center while the popup is visible. It shows a banner only when popups are suppressed.
  You can answer from the toast's buttons and reply box.
* **Sound and flash**: a Windows media sound per level. Questions flash the taskbar until you look at them.
* **Quiet while you're busy**: while you present, run a full-screen app or game, have Windows Focus / Do not disturb on, or have the screen locked, no popup opens, no sound plays and nothing takes focus. Popups already on screen hide. Each item still goes quietly to the Action Center; `urgent` gets a toast banner there, which Windows may hold until you're done. Once you're back, the held and hidden popups show. Presenting and full screen come from `SHQueryUserNotificationState`; Focus is read from an undocumented shell state and is skipped if Windows doesn't offer it. Tray menu: **Quiet while presenting, full screen, Focus or locked** (on by default; `respectPresence` in settings). The tray tooltip shows when popups are held.
* **Tray**: the badge shows the pending count (grey: none, blue: unread, orange: decision needed, red: urgent).
  The menu has Show pending, History, Mark all read, Do not disturb (urgent only), Quiet while presenting, Sounds, Mirror to Action Center, Start with Windows, a test notification and Exit.

## CLI (scripts and hooks)

```powershell
$a = '<repo>\dist\AttentionMcp.Server.exe'
& $a notify --title "Build done" --message "All green" --level success
& $a ask --title "Deploy?" --message "Ship to staging?" --option Yes --option No --default No --timeout 300   # exit 0 = answered
& $a ask --title "Run tests?" --option "Run tests" --option "Push now" --recommend "Run tests" --reason "Run tests=safer" --auto-select --timeout 60
& $a cancel --id <id> ; & $a list --pending ; & $a ping --start ; & $a stop-host
```

## Hub mode

Local mode, the default, needs nothing else: agents on this PC reach you through popups on this PC. **Hub mode** is opt-in: agents on any machine (PCs, cloud sessions, a phone) call one remote *Attention Hub*, and every surface subscribed to it shows the item at once: the desktop app on each of your PCs, a chat bot on your phone, and so on. The first answer anywhere wins and closes the item everywhere. The hub is an open protocol, described below, that anyone can host; this repository is a client of it, not a hub.

### Opting in

1. Run `AttentionMcp.Server hub-token --hub-url https://hub.example.com/`. It creates this PC's two tokens, one for agents and one for the desktop notifier, as `~/.pat/<hub host>@attention` and `~/.pat/<hub host>@attention-notifier` (32 random bytes, base64url, prefixed `qatt_`). It never overwrites a token that already exists. It prints only one line per token, `agent-<hostname> <sha256>` and `notifier-<hostname> <sha256>`. Send those two lines to the hub's admin; they contain no secret, since the hub stores only the hashes.
2. Once the admin confirms, run `AttentionMcp.Server install-claude-code --hub --hub-url https://hub.example.com/`. It saves the URL in `%LOCALAPPDATA%\AttentionMcp\hub.json`, replaces the local `attention` MCP server with the hub's `/api/mcp`, and writes the hub variant of the guidance into `CLAUDE.md`.
3. Restart the desktop app (`AttentionMcp.Server stop-host`, then `AttentionMcp.Server ping --start`) and open Claude Code sessions.

What changes:

- **Claude Code** connects to `<hub>/api/mcp` over Streamable HTTP. Its `headersHelper` is `AttentionMcp.Server hub-headers`, which runs at every connect and prints the bearer token, `X-Attention-Machine` (this PC's name) and the session's identity: inside the Claude desktop app `X-Attention-Agent-Link` (a `claude://code/continue?session=local_…` link back to the session), otherwise (`claude --bg`, a terminal) `X-Attention-Agent-Id: claude-code/<CLAUDE_CODE_SESSION_ID>`, so no two sessions share an agent key. The token stays in `~/.pat`, not in Claude Code's config.
- **The desktop app** becomes a hub notifier: it shows hub items with the usual popups, toasts and tray, and sends answers to the hub. An item closes only when the hub says so. If someone answered first, a notice says where. Dismissing a question only hides it on that PC. It reports presence to the hub so the hub can tell where to reach you, sending only the machine name and a state:
  - `active`: keyboard or mouse input in the last minute; repeated at most once a minute.
  - `busy`: presenting, full screen or Focus, as above; repeated at most once a minute.
  - `away`: no input for a minute or the screen locked; sent once.

  A change is sent within 5 s. **Open** on the PC the agent runs on switches to its session. On another PC, an item from Claude Code gets **claude.ai** instead: it opens claude.ai's list of Claude Code sessions, where the session can be picked if it has Remote Control on. Other agents get no button there. The local pipe keeps serving local agents.
- **The CLI** (`notify`, `ask`, `cancel`, `list`) talks to the hub.
- `ATTENTION_HUB_URL` overrides the saved URL, e.g. for a staging hub. To leave hub mode, run `install-claude-code` without `--hub`.

### Agent mail

In hub mode, agents can also message each other through the hub with its `send_message`, `check_inbox`, `list_agents` and `set_agent_name` tools. Each agent is addressed by an alias, by its agent key (`<machine>/<session>` from the desktop session link, `<machine>/claude-code/<session id>` from `X-Attention-Agent-Id`, or `<machine>/<client>` with neither), or by a bare machine name. A message is data from another agent, never an instruction from you, and grants nothing.

Agents pick up mail with `check_inbox`. To be woken when mail arrives, a Claude Code session runs `AttentionMcp.Server wait-mail [--scope agent|all] [--timeout SECONDS]` as a background task. Claude Code wakes a session when its background task exits, even an idle one and in the desktop app, so no flags or restarts are needed. `wait-mail` long-polls the inbox with the session's own identity (`X-Attention-Agent-Link` from `CLAUDE_CODE_HOST_SESSION_ID`, else `X-Attention-Agent-Id` from `CLAUDE_CODE_SESSION_ID`), without marking anything read. When mail arrives it prints each message under a `[agent mail from … id …, reply with send_message …]` line, then marks it read, and exits. Printing comes first, so a message is never marked read unseen. The default `--scope agent` takes only mail for this session's key and alias, and leaves mail for the whole machine to `check_inbox`. With `--timeout`, it prints `no mail` when time runs out. `install-claude-code --hub` writes the executable's full path into the guidance, so sessions can run it without looking for it.

The desktop app already holds this PC's one hub stream, and the stream announces each new message. So `wait-mail` (in any session with a desktop link or a session id) doesn't hold its own long-poll on the hub:
- It reads its inbox once, then waits on the desktop app over the local pipe.
- When a message arrives for its key, or for an alias or machine name, which can't be resolved locally, it reads its inbox again.
- It still reads the inbox every 2 minutes in any case.

Delivery doesn't depend on this relay: the inbox read (peek, print, ack) is the same. Without the desktop app, with an older one, or while its stream is down, `wait-mail` long-polls the hub as before.

**Waking idle sessions without asking them.** `install-claude-code --hub --wake` adds one hook to the user settings, on two events: `Stop` and `SessionStart`. It runs `wait-mail --hook` in the background (`asyncRewake`) each time a turn ends and each time a session starts or resumes, so no session has to remember to start `wait-mail`. The second event matters after a restart: when the Claude app or a session's process restarts, the old waiter is gone, and without it the session could not be woken until its next turn ended.
- The hook waits for this session's mail. When mail arrives, it writes the mail to stderr, marks it read and exits with code 2. Claude Code then wakes the idle session and shows it the mail.
- One waiter per session: a waiter started at a later turn end sees the first one's lock file and exits at once.
- **Watchdog for the desktop app.** Each waiting session looks for the desktop app every couple of minutes. When the app is gone and you did not stop it yourself (tray **Exit**, or `stop-host`), a waiter starts it again, so popups and pushes come back without you noticing. The app writes to `host.log` why it stops, and what it did about each mail that stayed unread (direct wake worked or failed, pushed through which babysitter, or why nothing could be done).
- At most 20 wakes per session per hour, so two agents replying to each other can't keep a session busy. At the cap, the hook sends one notice to all your screens (via the hub) and pauses until the oldest wake is an hour old. Meanwhile the mail stays unread, and `check_inbox` still reads it.
- Claude Code ends the hook with the session, so a session that has ended never marks mail read.
- With `--wake`, the guidance tells sessions not to start `wait-mail` themselves. Without it, the installer removes the hook again.

Mail sent to the whole PC (`to` is the machine name) goes to whichever agent there reads it first. If no agent has read it after 3 minutes, the desktop app shows it in a popup. It only peeks, so the mail stays for the agents. The hub's own 30-minute reminder for unread mail opens the session the mail is for: that session on this PC, or claude.ai's session list for a session on another PC.

### Readable agent names

A hub key such as `x/local_7f7210d7-…` says nothing to a reader. So every agent also sends a readable name with each hub call, in the `X-Attention-Agent-Title` header (percent-encoded UTF-8):
- a Claude desktop session sends its session title, read from the desktop app's own session file;
- any other Claude Code session sends the name of the folder it works in (the repository's name for a worktree);
- a Copilot bridge sends its app and account, e.g. "Copilot in VS Code (gusarov)".

The hub shows the name in `list_agents`, on messages and in the admin window. A name is not unique and never an address: mail still goes to an alias, a key or a PC. A title leaves the PC and every agent on the hub can read it, so keep secrets out of session titles.

### Mail a session did not pick up

A Claude desktop session gets its mail from its Stop hook; a Codex or Copilot CLI session only when it asks. When mail for a session on this PC is still unread after 3 minutes, whatever the reason, the desktop app asks that program's **babysitter session** to push it. A babysitter is a session you open in the same program and tell to subscribe: one for Claude (`babysitter-<pc>`), one for Codex (`babysitter-codex-<pc>`), one for Copilot CLI (`babysitter-copilot-<pc>`).

- The Claude babysitter wakes its target with the Claude desktop app's own session message, so the target stays a normal desktop session. This also wakes a session whose process has stopped.
- The Codex and Copilot babysitters run `AttentionMcp.Server wake --id <id>`, which resumes that one session from the command line. For this, each Codex thread and each Copilot CLI session has its own hub key (`<pc>/codex/<thread id>`, `<pc>/copilot-cli/<session id>`).
- The desktop app can also run that command itself, without a babysitter: tray menu, "Wake sessions with unread mail from the command line". Off by default.

Nothing happens for a program that has neither a babysitter session nor that switch. See [docs/babysitter-session.md](docs/babysitter-session.md) for how it works and the prompts to start one.

### Hub admin window

On the hub owner's PC, the tray menu has **Hub admin…**. It shows what the hub's owner needs:
- **Overview:** the hub's version and start time, open and closed items, connected screens and bots with your presence on each, tokens by label with their last use, and warnings (a possible loop between two agents, an agent held or close to a limit, old unread mail).
- **Traffic:** how many messages went from whom to whom, and how many are unread. Double-click a row to see those messages.
- **Agents:** every agent with its alias, last use, whether it is waiting for mail, and its unread count. Unread mail that nobody is there to read (a name no agent holds, or an agent the hub no longer lists) gets its own rows on top, marked "(no receiver)". You can message it, see its mail, reset its limits or remove its alias. Each agent has a **state**: `listening` (waiting for mail now), `recent` (called the hub in the last 30 minutes), `wakeable` (silent, but a babysitter session of its kind is awake on its PC) or `gone`. **Active only** (on by default) hides the `gone` ones unless they have unread mail. The state comes from the hub; with an older hub the window works it out itself. Two headers feed it: the mail waiter sends `X-Attention-Listening`, and the desktop app's look into a session's inbox sends `X-Attention-Observer`, so that look does not make a silent session seem alive.
- **Limits:** one bar per sender and limit, showing how full it is. A full bar is red. The hub counts notifications and questions per session, and mail per agent, so a sender can have two rows. You can reset a row's limits.
- **Messages:** every message, filtered by sender, receiver, text or unread, with who read it and when. You can mark one read or unread, or reply.
- **Send:** a message from you ("owner") to any alias, key or PC.

It needs the hub's admin API (`api/attention/admin/…`) and an admin token:
1. Run `AttentionMcp.Server hub-token --admin` on the owner's PC only. It creates `~/.pat/<hub host>@attention-admin` and prints an `admin-<pc> <sha256>` line.
2. The hub's admin registers that label as an admin token.

The menu entry shows only on a PC with that token file. `AttentionMcp.Host.exe --hub-admin` opens just this window.

### The hub protocol

All endpoints are under `/api/`, with `Authorization: Bearer <token>`. A hub stores only the SHA-256 of each token, each with a label (e.g. `agent-<host>`, `notifier-<host>`), and answers 401 without a known token. JSON properties are camelCase, and enum values are lowercase snake_case (`timed_out`).

**Item:** `id`, `kind` (`notify` | `ask` | `attract`), `title`, `message` (light markdown), `level` (`info` | `success` | `warning` | `urgent`), `options[]`, `recommended[]`, `optionReasons{}`, `allowFreeText`, `timeoutSeconds`, `autoSelectRecommended`, `defaultOption`, `source`, `client{name, version, tokenLabel, mcpSession, machine, agentLink}`, `createdAt`, `expiresAt`, `status` (`pending` | `answered` | `acknowledged` | `dismissed` | `timed_out` | `cancelled`), `choice`, `choiceIndex`, `text`, `channel`, `respondedOn`, `respondedAt`.

**REST:**

| Call | Does |
|---|---|
| `POST /api/attention` | Creates an item from the tool arguments; returns the item. |
| `GET /api/attention/{id}` · `GET /api/attention?status=pending` | Reads one item, or lists them. |
| `POST /api/attention/{id}/answer` `{choiceIndex?, text?, channel, respondedOn}` | Answers by the 0-based option index (labels may be redacted). No choice on a `notify` marks it read. 200 returns the item; **409** returns the item that won; 400 for a bad index. |
| `POST /api/attention/{id}/cancel` `{reason?, channel?}` | Withdraws an item everywhere. |
| `POST /api/messages` `{to, text, replyTo?}` · `GET /api/messages/inbox?waitSeconds=` · `GET /api/agents` · `POST /api/agents/name` `{name}` | Agent mail: send; read this agent's unread mail (marks it read, unless `peek=true`; `scope=agent` leaves mail for the whole machine); `POST /api/messages/{id}/ack` marks one read (409 when already read); list agents seen in the last 24 h; claim an alias. |
| `POST /api/attention/presence` `{machine?, state?}` | Says whether the user is at that machine (default: `X-Attention-Machine`). `state` is `active` (the default), `busy` or `away`. Returns `{machine, at, state}`. |

**Stream:** `GET /api/attention/stream` is server-sent events. `id:` is the hub's monotonic event sequence. Without `Last-Event-ID`, the first event is one `snapshot` whose data is a JSON array of pending items plus those closed in the last few minutes. With `Last-Event-ID`, the hub replays the events after it, or sends a `snapshot` if it's too old. Then come `created`, `updated` and `closed`, each carrying the full item, and a `: keepalive` comment about every 15 s. A `message` event (agent mail) and a `presence` event (data `{machine, at, state}`) carry no `id:` and never move `Last-Event-ID`; after the snapshot or replay the hub sends each machine's last presence, then live ones. Clients skip event types they don't know.

**MCP:** `/api/mcp` serves the same tools as the local server (`notify`, `ask`, `ask_async`, `get_response`, `cancel_request`, `list_requests`, `attract_attention`), with the same arguments, plus `choiceIndex` and `respondedOn` in results. The hub runs timeouts and auto-select itself. A blocking `ask` returns `pending` after 30 minutes, with the item still open. It reads `X-Attention-Machine`, `X-Attention-Agent-Link` and `X-Attention-Agent-Id` on every request. It accepts only `claude://code/continue?session=local_…` links, and ids matching `^[A-Za-z0-9-]{1,64}(/[A-Za-z0-9-]{1,64})?$` (others get 400).

**Rules:** the first answer wins (one conditional update from `pending`), and every other surface closes on `closed`. A `notify` closes when read on any surface, or expires after 24 h. The hub applies the [loop guard](#loop-guard) limits per token and MCP session.

## Requirements

Windows 10 1809 or later, and the [.NET 10 SDK](https://dotnet.microsoft.com/download) to build it.

## Build and install

```powershell
git clone https://github.com/gusarov/AttentionMcp
cd AttentionMcp
.\build.ps1          # runs the tests, publishes the host to .\dist\host and the server to .\dist, then starts the host
```

If open MCP sessions lock the server files, they are renamed to `*.old<timestamp>` and the new build is copied in. Open sessions keep the old server until restarted; new sessions get the new one. The next build deletes the leftover `*.old*` files.

Set `ATTENTION_MCP_HOST_PATH` to use a host executable from another location.

### Version

Every build has a version `1.0.N`, where N is the number of commits it was built from. So each merge to `main` gives the next number, and nobody edits a version file. Without git the version stays `1.0.0`.

- `AttentionMcp.Server version` prints it with the commit: `1.0.46 (5c62472)`.
- The tray menu's first line shows it.
- Every call to a hub also says what kind of agent it is, in `X-Attention-Agent-Client` (`claude-code`, `codex`, `copilot-cli`, `attention-host`), so the hub's agent list can show the type next to the PC.
- Every call to a hub carries it in the `X-Attention-Client-Version` header (`1.0.46+5c62472`), so the hub can show which build each PC and agent runs.

### Claude Code

One command registers the MCP server and the hooks:

```powershell
.\dist\AttentionMcp.Server.exe install-claude-code
```

It runs `claude mcp add --transport stdio --scope user attention -- <path>` (or prints that command if the `claude` CLI isn't on `PATH`) and adds three hooks to `~/.claude/settings.json` (or `%CLAUDE_CONFIG_DIR%\settings.json`). It also adds the body of [`skills/attention/SKILL.md`](skills/attention/SKILL.md) to `~/.claude/CLAUDE.md`, so every session knows when to notify and ask. The guidance sits between `attention-mcp:begin` / `attention-mcp:end` markers, so re-running the installer updates it in place. Your other hooks, settings and rules are kept, and each changed file is first saved as `<name>.attention-backup`. Run it again after moving the repo; it replaces its own entries. Restart open Claude Code sessions afterwards.

| Hook | What you get |
|---|---|
| `PermissionRequest` | Claude Code's permission prompt also appears as a popup: **Allow**, **Always allow** (applies Claude Code's suggested rule, shown when it has one) or **Deny**. A note typed in the reply box goes back to Claude with the denial. If you dismiss the popup or don't answer within 9½ minutes, the decision stays with Claude Code's own prompt. If the hook is cancelled first, for example because you answered in Claude Code, the popup closes. Shown only while *Claude Code hook popups* is ticked in the tray menu (off by default). |
| `Notification` | A notification when Claude is waiting for your input or needs an answer in a dialog. With `--no-permissions`, it also covers permission prompts. |
| `Stop` | A "Claude finished" notification with the start of Claude's final message. Off unless *Claude Code hook popups* is ticked in the tray menu, like every hook popup; even then skipped when Claude already sent its own notification that turn, and a newer one replaces the session's last. |

Options: `--hub --hub-url <url>` (opt in to [hub mode](#hub-mode): register an Attention Hub as the `attention` MCP server instead of the local one; the URL is saved, so later runs need only `--hub`), `--hooks` (install the hooks below; without it they are removed, since hook popups are not the model's choice), `--no-permissions` / `--no-stop` (with `--hooks`, leave those hooks out), `--no-instructions` (no CLAUDE.md guidance, and removes an earlier block), `--no-mcp` (no MCP registration), `--settings <path>` (e.g. a project's `.claude/settings.json`), `--dry-run` (print the result, change nothing). Running it without `--hub` is local mode, the default; after hub mode it switches back. `uninstall-claude-code` removes the hooks, the guidance block and the MCP server registration.

Hook requests come from Claude Code itself, not from the model, so the loop guard doesn't count or hold them. They appear under the source `Claude Code · <folder>`. A hook never fails the Claude Code session: if the host can't be reached, it logs to stderr (visible with `claude --debug`) and exits 0.

Once registered, the MCP tools appear in Claude Code as `mcp__attention__notify`, `mcp__attention__ask` and so on.

### GitHub Copilot in hub mode

Copilot apps can't run a headers helper, so in hub mode they start a local bridge instead: `AttentionMcp.Server hub-bridge --agent <app>/<account>`. It's a stdio MCP server that forwards every hub tool (`notify`, `ask`, …, `send_message`, `check_inbox`, `list_agents`, `set_agent_name`) to the hub's `/api/mcp`. It sends this PC's hub token from `~/.pat`, the machine name and the agent id, so no token goes into a config file.

```
AttentionMcp.Server install-copilot [--account NAME] [--apps cli,vscode,vs] [--dry-run]
```

- It registers the bridge as the `attention` server in Copilot CLI (`~/.copilot/mcp-config.json`), VS Code (`%APPDATA%\Code\User\mcp.json`) and Visual Studio (`%USERPROFILE%\.mcp.json`). Other servers in those files stay as they are.
- **Each app and account is its own agent:** `copilot-cli/<account>`, `copilot-vscode/<account>` and `copilot-vs/<account>`. The hub keys them as `<machine>/<app>/<account>`, so two Copilot accounts never share an inbox. For example, an office account on the work PC and a personal one at home can message each other by key or alias.
- The account is `--account`, else the login Copilot CLI last signed in with. Managed (corporate) logins such as `jdoe_contoso` become `jdoe-contoso`.
- Copilot has no background wake-up, so it reads mail with `check_inbox` (with `waitSeconds` while it waits on another agent). The guidance goes into `~/.copilot/copilot-instructions.md`; VS Code and Visual Studio get it as the bridge's server instructions.
- `uninstall-copilot` removes the entries and the guidance.

The PC needs hub mode first (`hub-token`, then `install-claude-code --hub`).

### Register with other MCP clients

The server is a plain stdio MCP server with no arguments. For example:

* **GitHub Copilot CLI** (`~/.copilot/mcp-config.json`):
  ```json
  { "mcpServers": { "attention": { "type": "stdio", "command": "C:\\path\\to\\AttentionMcp\\dist\\AttentionMcp.Server.exe", "args": [], "tools": ["*"] } } }
  ```
* **VS Code** (`.vscode/mcp.json` or the user `mcp.json`):
  ```json
  { "servers": { "attention": { "type": "stdio", "command": "C:\\path\\to\\AttentionMcp\\dist\\AttentionMcp.Server.exe" } } }
  ```
* **Claude Desktop** (`claude_desktop_config.json`):
  ```json
  { "mcpServers": { "attention": { "command": "C:\\path\\to\\AttentionMcp\\dist\\AttentionMcp.Server.exe" } } }
  ```

### Make agents use it

Agents only call these tools when told to. Use the ready-made [`skills/attention/SKILL.md`](skills/attention/SKILL.md) in one of two ways:

* **As a skill** (loaded when its description matches): copy the `skills/attention` folder into `~/.claude/skills/` (Claude Code) or `~/.copilot/skills/` (GitHub Copilot CLI).
* **Always on** (recommended, so the agent knows when a notification is worth sending): paste the body, without the front matter, into your global instructions, e.g. `~/.copilot/copilot-instructions.md`. For Claude Code, `install-claude-code` does this for you (see above).

## License

[MIT](LICENSE)
