---
name: attention
description: Use the Attention MCP desktop channel to reach the user, who often isn't watching the chat. Use it at the end of every task that involved tool work (notify with the outcome), whenever you need the user's decision, approval or input (ask), when blocked waiting for the user (attract_attention), and when an attention tool returns rate_limited.
---

# Desktop attention (Attention MCP)

The user often doesn't watch the chat. Use the `attention` MCP server's tools to reach them on the desktop.
Tool names depend on the client: `notify` is `attention-notify` in GitHub Copilot and `mcp__attention__notify` in Claude Code. If the tools are deferred or lazy-loaded, search for them first.

- **Every task completion:** at the end of each task or turn where you did work, call `notify` with a one-line outcome. Use level `success`, `warning` if the work is partial or needs follow-up, or `urgent` on failure. Skip it only for pure chat replies with no tool work.
- **Every decision:** when you need the user's choice, approval or input, use `ask` (buttons plus optional free text) instead of asking in chat.
  - Mark your preferred option(s) with `recommended`, and give a short `optionReasons` entry for each option.
  - When proceeding with the recommendation is safe, also set `autoSelectRecommended: true` with a reasonable `timeoutSeconds`.
  - For risky or irreversible actions, set `timeoutSeconds: 0` and wait.
  - For long waits while you can keep working, use `ask_async`, then `get_response`. Use `cancel_request` if the decision is no longer needed.
  - Act on the returned choice. On `timed_out` without a choice, or `dismissed`, take the safe default, or stop and say so.
- **Tool permissions aren't decisions:** don't use `ask` to get permission for a tool call; the client's own permission prompt handles that (in Claude Code it also appears as a desktop popup).
- **Blocked:** if you have been blocked for several minutes with no answer, call `attract_attention`. Use it sparingly.
- **Rate limits:** if an attention tool returns a `rate_limited` error, stop calling attention tools for the rest of the task and report to the user in chat.
- **Style:** keep titles under ~60 characters and messages skimmable. Light markdown works: `**bold**`, `*italic*`, `` `code` ``, `- bullets`, `# headings` and links. Always set `source` to the repo or session name.
