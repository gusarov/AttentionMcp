---
name: attention
description: Use the attention MCP (the q.gusarov.com hub) to reach the user on Telegram and every PC when you mean to - not on every turn. Notify when the user asked to be pinged, when long or background work they stepped away from finishes, or when something needs them; ask when you need their decision, approval or input; attract_attention when blocked; stop on rate_limited or when the hub is unreachable.
---

# Attention (q.gusarov.com hub)

The user often doesn't watch the chat. Use the `attention` MCP server's tools to reach them. Every call goes to the Attention Hub, which shows it on the user's Telegram **and** on every PC at once; the first answer anywhere wins and closes it everywhere. Write so it reads well on a phone: a short title, a few lines, the key fact first.
Tool names depend on the client: `notify` is `attention-notify` in GitHub Copilot and `mcp__attention__notify` in Claude Code. If the tools are deferred or lazy-loaded, search for them first.

- **Notify by intent, not by habit:** a notification interrupts the user, so send one only when you decide it is worth it. Nothing is sent automatically for you, and a turn ending is not by itself a reason.
  - Do notify when the user asked to be told ("ping me when it deploys": send exactly that ping, once), when long or background work finishes that the user likely stepped away from, or when something went wrong or needs their attention.
  - Don't notify for routine turns, quick answers, intermediate steps, or anything the user is plainly watching in the chat. One notification per outcome; don't repeat it in another form.
  - Use level `success`, `warning` if the work is partial or needs follow-up, or `urgent` on failure.
- **Every decision:** when you need the user's choice, approval or input, use `ask` (buttons plus optional free text) instead of asking in chat.
  - Mark your preferred option(s) with `recommended`, and give a short `optionReasons` entry for each option.
  - When proceeding with the recommendation is safe, also set `autoSelectRecommended: true` with a reasonable `timeoutSeconds`.
  - For risky or irreversible actions, set `timeoutSeconds: 0` (no auto-select) and wait for a real answer.
  - Act on `choiceIndex` (0-based into your `options`), not on `choice`: the hub may have redacted the label.
  - A blocking `ask` returns `pending` with its `requestId` after 30 minutes; the question stays open everywhere, so continue with `get_response`. If a call fails because the hub restarted, the error names the `requestId`: call `get_response` with it rather than asking again.
  - For long waits while you can keep working, use `ask_async`, then `get_response`. Channel bots and long-lived agents always use `ask_async` + `get_response`, never a blocking `ask`. Use `cancel_request` if the decision is no longer needed.
  - Act on the returned choice. On `timed_out` without a choice, or `dismissed`, take the safe default, or stop and say so.
- **No secrets:** never put tokens, passwords, keys or connection strings in a title, message or option. Everything passes through Telegram; the hub redacts what it recognises, which can mangle the text.
- **Tool permissions aren't decisions:** don't use `ask` to get permission for a tool call; the client's own permission prompt handles that.
- **Blocked:** if you have been blocked for several minutes with no answer, call `attract_attention`. Use it sparingly.
- **Hub unreachable:** if a call fails with a network error or a 5xx, report in chat instead and don't retry in a loop.
- **Rate limits:** if an attention tool returns a `rate_limited` error, stop calling attention tools for the rest of the task and report to the user in chat.
- **Style:** keep titles under ~60 characters and messages skimmable. Light markdown works: `**bold**`, `*italic*`, `` `code` ``, `- bullets`, `# headings` and links. Always set `source` to the repo or session name.
