# Attention MCP

A bidirectional desktop attention channel between AI agents and you.
Agents call MCP tools; you see an always-on-top popup, an Action Center toast, a sound, a taskbar flash and a tray badge, and your answer goes back to the agent.

```
Copilot session A ─┐  stdio   ┌─ AttentionMcp.Server.exe ─┐
Copilot session B ─┼─────────►├─ AttentionMcp.Server.exe ─┼── named pipe (current user only) ──► AttentionMcp.Host.exe (tray)
scripts / hooks ───┘   CLI    └─ AttentionMcp.Server.exe ─┘                                       popups · toasts · sounds · history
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

All limits are in `%LOCALAPPDATA%\AttentionMcp\settings.json` under `loopGuard`, and `maxVisiblePopups` sets the popup cap.

Messages support light markdown: `**bold**`, `*italic*`, `` `code` ``, `- bullets`, `# headings`, fenced code and links.

## Surfaces and behaviour

* **Popup**: stacks in the bottom-right corner, is draggable and doesn't steal focus (except for `urgent`).
  Enter sends the reply, Shift+Enter adds a new line and Esc dismisses. Notifications auto-hide after 12 s and stay *unread* in the tray.
* **Toast**: mirrored silently into the Action Center while the popup is visible. It shows a banner only when popups are suppressed.
  You can answer from the toast's buttons and reply box.
* **Sound and flash**: a Windows media sound per level. Questions flash the taskbar until you look at them.
* **Tray**: the badge shows the pending count (grey: none, blue: unread, orange: decision needed, red: urgent).
  The menu has Show pending, History, Mark all read, Do not disturb (urgent only), Sounds, Mirror to Action Center, Start with Windows, a test notification and Exit.

## CLI (scripts and hooks)

```powershell
$a = 'C:\Dev\_tools\AttentionMcp\dist\AttentionMcp.Server.exe'
& $a notify --title "Build done" --message "All green" --level success
& $a ask --title "Deploy?" --message "Ship to test2?" --option Yes --option No --default No --timeout 300   # exit 0 = answered
& $a ask --title "Run tests?" --option "Run tests" --option "Push now" --recommend "Run tests" --reason "Run tests=safer" --auto-select --timeout 60
& $a cancel --id <id> ; & $a list --pending ; & $a ping --start ; & $a stop-host
```

## Build and install

```powershell
.\build.ps1          # tests, publishes the host to .\dist\host and the server to .\dist, then restarts the host
```

If open MCP sessions lock the server files, they are renamed to `*.old<timestamp>` and the new build is copied in. Open sessions keep the old server until restarted; new sessions get the new one. The next build deletes the leftover `*.old*` files.

Registered in `~/.copilot/mcp-config.json` as `attention` (command `dist\AttentionMcp.Server.exe`).
Set `ATTENTION_MCP_HOST_PATH` to use a host executable from another location.
