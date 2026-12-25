# Agent Chat Copier (Agent Stream Viewer)

A lightweight, native Windows desktop app (WPF / .NET 10) for browsing your local AI coding agent chats and copying clean **handoff transcripts** when an agent hits a rate limit or runs out of tokens.

Built specifically for the multi-agent workflow: when **Claude Code**, **Cursor**, **Antigravity**, **Codex**, **opencode**, **pi agent**, or **dsh harness** hits its 5-hour or context limit mid-task, copy the latest checkpoints, clean messages, and subagent progress in one click and paste them straight into another app so the next agent can pick up right where the previous one stopped.

## Features

- **7 AI Coding Apps Out of the Box** (read-only, 100% local, zero telemetry):
  - **Antigravity** (`~/.gemini/antigravity/conversation_summaries.db` + `brain/*/transcript.jsonl`)
  - **Claude Code & Claude Desktop local sessions** (`~/.claude/projects/**/*.jsonl` + `%LOCALAPPDATA%\Claude-Data\...\claude-code-sessions`)
  - **Cursor** (`%APPDATA%\Cursor\User\globalStorage\state.vscdb` via fast read-only `composerHeaders` + bubble range queries)
  - **OpenAI Codex** (`~/.codex/state_5.sqlite`, `thread_history_1.sqlite`, and `sessions/**/*.jsonl`)
  - **opencode** (`~/.local/share/opencode/opencode.db`)
  - **pi agent** (`~/.pi/agent/sessions/**/*.jsonl`)
  - **dsh harness** (`~/.dsh/sessions/**/session.v4.jsonl.zstd` with native Zstd decompression + `session_projcache`)
- **One-Click Token-Limit Handoff**:
  - **Copy from user message → end (clean)**: Click `From last user message`, `From 2nd last user message`, `From 3rd last user message`, or any custom Nth last user message to highlight and copy every user + assistant text message from that point to the end — stripping thinking and tool-call clutter automatically.
  - **Copy last N messages**: Quick buttons for `Last 1`, `Last 2`, `Last 3`, `Last 5`, or any custom `N`.
  - **Hide tool-only turns**: Filters out empty intermediate tool-call turns so you see only the messages meant for the user.
- **Per-Chat, Per-Project & Global Memories**:
  - Automatically discovers saved memories, rules, and artifacts across apps (Claude `~/.claude/projects/*/memory/*.md` & `CLAUDE.md`, Antigravity `brain/<id>/*.md` & `knowledge/` & `GEMINI.md`, Cursor `~/.cursor/rules/*.mdc` & `plans/*.plan.md`, Codex `memories_1.sqlite` & `goals_1.sqlite` & `rules/`, opencode `instruction_entry`, pi `APPEND_SYSTEM.md`/`MEMORY.md`, dsh `MEMORY.md`/`profiles`).
  - Toggle **Include memories** to include checked memories directly in your handoff copy, copy checked memories standalone, or open **App memories** / **All memories** to browse and copy memories across all projects and apps.
- **Checkpoints / Steps Preservation**:
  - Automatically extracts active step checklists and todo plans (`update_steps`, `mcp__ccd_turn__update_plan`, `TodoWrite`, Cursor `todos`, opencode `todo`, `update_plan`) and displays them in a collapsible card above the transcript.
  - Toggle **Checkpoints / steps** to include `[x]`, `[/]`, and `[ ]` progress at the top of your copied handoff.
- **Subagent Inspection & Selective Inclusion**:
  - Automatically discovers linked subagent sessions for each chat.
  - Click **View** on any subagent to inspect its own full transcript.
  - Use checkboxes to pick which subagents to include in your final copy, and choose how many of their last messages (`1`, `3`, `5`, or `All`) to append so the next agent knows where every subagent stopped.
- **Flexible Verbosity & Export Formats**:
  - **Verbosity**: `Messages only` · `+ tool calls summarized` · `Full (args + outputs)`
  - **Formats**: `Markdown`, `Plain text`, `JSON`, `HTML`
  - **Selective Copy**: Click messages to highlight (`Shift+Click` for ranges, `Ctrl+A` for all, `Esc` to clear), or copy the whole chat / export to file.
- **Fast & Lightweight**:
  - Native WPF with virtualized scrolling (`VirtualizingStackPanel`) — handles 80 MB+ JSONL logs and multi-gigabyte Cursor SQLite databases read-only without locking running apps.

## Quick Start

### Prerequisites
- Windows 10 / 11
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (or .NET 10 Desktop Runtime for prebuilt binaries)

### Build & Run

```powershell
git clone https://github.com/mbelyavsky/agent-chat-copier.git
cd agent-chat-copier
dotnet build -c Release
.\bin\Release\net10.0-windows\ChatCopier.exe
```

Or run directly with:

```powershell
dotnet run -c Release
```

## Keyboard Shortcuts

- `F5` — Refresh chat list for the selected app
- `Click` — Toggle selection on a message
- `Shift + Click` — Select a range of messages
- `Ctrl + A` — Select all visible messages
- `Esc` — Clear message selection
- `Mouse Wheel` (over app bar) — Scroll apps horizontally

## Privacy & Safety

- Every provider opens local files and SQLite databases strictly **read-only** (`mode=ro`, `FileShare.ReadWrite`).
- Never modifies, locks, or deletes any chat history.
- Zero network calls, zero analytics, zero telemetry.

## License

[MIT](LICENSE)
