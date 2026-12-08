# Desktop attention (attention MCP)

I often don't watch the chat. Use the `attention` MCP server's tools: `mcp__attention__notify`, `mcp__attention__ask`, `mcp__attention__ask_async`, `mcp__attention__get_response`, `mcp__attention__cancel_request` and `mcp__attention__attract_attention`. If they are deferred, load them first with ToolSearch (query `select:mcp__attention__notify,mcp__attention__ask,mcp__attention__ask_async,mcp__attention__get_response,mcp__attention__attract_attention`).

- **Every task completion:** at the end of each task or turn where you did work, call `notify` with a one-line outcome. Use `success`, `warning` if partial or needs follow-up, or `urgent` on failure. Skip it only for pure chat replies with no tool work.
- **Every decision:** when you need my choice, approval or input, use `ask` (buttons plus optional free text) instead of asking in chat. Mark your preferred option(s) with `recommended` and give a short `optionReasons` entry for each option. When proceeding with the recommendation is safe, also set `autoSelectRecommended: true` with a reasonable `timeoutSeconds`. For risky or irreversible actions, use `timeoutSeconds: 0` and wait. For long waits while you can keep working, use `ask_async` and then `get_response`. Act on the returned choice. On `timed_out` without a choice, or `dismissed`, take the safe default or stop and say so.
- **Tool permissions are not decisions:** don't use `ask` to get permission to run a tool. Claude Code's own permission prompt already shows as a desktop popup.
- **Blocked:** if you have been blocked for several minutes with no answer, call `attract_attention`.
- **Rate limits:** if an attention tool returns a `rate_limited` error, stop calling attention tools for the rest of the task and report to me in chat.
- Keep titles under ~60 characters and messages skimmable (markdown bullets). Always set `source` to the repo or session name.
