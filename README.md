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
  Enter sends the reply, Shift+Enter adds a new line and Esc dismisses. Notifications auto-hide after 12 s and stay *unread* in the tray.
* **Toast**: mirrored silently into the Action Center while the popup is visible. It shows a banner only when popups are suppressed.
  You can answer from the toast's buttons and reply box.
* **Sound and flash**: a Windows media sound per level. Questions flash the taskbar until you look at them.
* **Tray**: the badge shows the pending count (grey: none, blue: unread, orange: decision needed, red: urgent).
  The menu has Show pending, History, Mark all read, Do not disturb (urgent only), Sounds, Mirror to Action Center, Start with Windows, a test notification and Exit.

## CLI (scripts and hooks)

```powershell
$a = '<repo>\dist\AttentionMcp.Server.exe'
& $a notify --title "Build done" --message "All green" --level success
& $a ask --title "Deploy?" --message "Ship to staging?" --option Yes --option No --default No --timeout 300   # exit 0 = answered
& $a ask --title "Run tests?" --option "Run tests" --option "Push now" --recommend "Run tests" --reason "Run tests=safer" --auto-select --timeout 60
& $a cancel --id <id> ; & $a list --pending ; & $a ping --start ; & $a stop-host
```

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

Options: `--hub` (register the remote Attention Hub, `https://q.gusarov.com/api/mcp` or `--hub-url`, as the `attention` MCP server instead of the local one; Claude Code gets its headers from `AttentionMcp.Server hub-headers`, which reads the token from `~/.pat/q.gusarov.com@attention` and adds this PC's name and, in the Claude desktop app, a link back to the session), `--hooks` (install the hooks below; without it they are removed, since hook popups are not the model's choice), `--no-permissions` / `--no-stop` (with `--hooks`, leave those hooks out), `--no-instructions` (no CLAUDE.md guidance, and removes an earlier block), `--no-mcp` (no MCP registration), `--settings <path>` (e.g. a project's `.claude/settings.json`), `--dry-run` (print the result, change nothing). `uninstall-claude-code` removes the hooks, the guidance block and the MCP server registration.

With the notifier token in `~/.pat/q.gusarov.com@attention-notifier`, the desktop app mirrors the hub (questions from every PC and Telegram; answers go back to the hub). With the agent token in `~/.pat/q.gusarov.com@attention`, the `notify` / `ask` / `cancel` / `list` commands talk to the hub (`ATTENTION_HUB_URL` overrides its address).

Hook requests come from Claude Code itself, not from the model, so the loop guard doesn't count or hold them. They appear under the source `Claude Code · <folder>`. A hook never fails the Claude Code session: if the host can't be reached, it logs to stderr (visible with `claude --debug`) and exits 0.

Once registered, the MCP tools appear in Claude Code as `mcp__attention__notify`, `mcp__attention__ask` and so on.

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
