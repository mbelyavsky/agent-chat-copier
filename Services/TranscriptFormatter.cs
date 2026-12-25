using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using ChatCopier.Models;

namespace ChatCopier.Services;

public static class TranscriptFormatter
{
    public static string Format(
        ChatDetail chat,
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<(SubagentInfo Info, ChatDetail Detail)> includedSubagents,
        CopyOptions options,
        IReadOnlyList<MemoryItem>? includedMemories = null)
    {
        var memories = includedMemories ?? Array.Empty<MemoryItem>();
        return options.Format switch
        {
            ExportFormat.Json => FormatJson(chat, messages, includedSubagents, memories, options),
            ExportFormat.Html => FormatHtml(chat, messages, includedSubagents, memories, options),
            ExportFormat.PlainText => FormatPlainText(chat, messages, includedSubagents, memories, options),
            _ => FormatMarkdown(chat, messages, includedSubagents, memories, options)
        };
    }

    public static string FormatMemoriesOnly(IReadOnlyList<MemoryItem> memories, ExportFormat format, string title = "Memories")
    {
        if (format == ExportFormat.Json)
        {
            return JsonSerializer.Serialize(new
            {
                title,
                memories = memories.Select(m => new
                {
                    app = m.AppId,
                    scope = m.Scope,
                    project = string.IsNullOrWhiteSpace(m.ProjectName) ? null : m.ProjectName,
                    title = m.Title,
                    description = string.IsNullOrWhiteSpace(m.Description) ? null : m.Description,
                    content = m.Content
                })
            }, new JsonSerializerOptions
            {
                WriteIndented = true,
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            });
        }

        if (format == ExportFormat.Html)
        {
            static string E(string s) => WebUtility.HtmlEncode(s ?? "");
            var hsb = new StringBuilder();
            hsb.AppendLine("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>body{font-family:Inter,Segoe UI,sans-serif;background:#0d0d0d;color:#ddd;max-width:860px;margin:24px auto;padding:0 16px;line-height:1.5}.mem{border-bottom:1px solid #242424;padding:12px 0}.meta{font-size:12px;color:#7fa8b0}</style></head><body>");
            hsb.AppendLine($"<h2>{E(title)}</h2>");
            foreach (var m in memories)
            {
                hsb.AppendLine("<div class=\"mem\">");
                hsb.AppendLine($"<h3>{E(m.Title)}</h3><div class=\"meta\">{E(m.AppId)} · {E(m.ScopeBadge)}</div>");
                if (!string.IsNullOrWhiteSpace(m.Description)) hsb.AppendLine($"<p><em>{E(m.Description)}</em></p>");
                hsb.AppendLine($"<div>{E(m.Content).Replace("\n", "<br/>")}</div></div>");
            }
            hsb.AppendLine("</body></html>");
            return hsb.ToString();
        }

        var sb = new StringBuilder();
        if (format == ExportFormat.PlainText)
        {
            sb.AppendLine(title.ToUpperInvariant());
            sb.AppendLine(new string('=', Math.Min(64, Math.Max(12, title.Length))));
            sb.AppendLine();
            foreach (var m in memories)
            {
                sb.AppendLine($"[{m.AppId} / {m.ScopeBadge}] {m.Title}");
                if (!string.IsNullOrWhiteSpace(m.Description)) sb.AppendLine($"  ({m.Description})");
                sb.AppendLine(m.Content);
                sb.AppendLine();
            }
            return sb.ToString().TrimEnd() + Environment.NewLine;
        }

        sb.AppendLine($"# {title}");
        sb.AppendLine();
        foreach (var m in memories)
        {
            sb.AppendLine($"## {m.Title}");
            sb.AppendLine($"*{m.AppId} · {m.ScopeBadge}*");
            if (!string.IsNullOrWhiteSpace(m.Description)) sb.AppendLine($"> {m.Description}");
            sb.AppendLine();
            sb.AppendLine(m.Content);
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd() + Environment.NewLine;
    }

    private static List<ChatMessage> SliceSubagentMessages(ChatDetail detail, CopyOptions options)
    {
        IEnumerable<ChatMessage> source = detail.Messages;
        if (options.HideToolOnlyTurns || options.Verbosity == VerbosityLevel.MessagesOnly)
        {
            var textOnly = detail.Messages.Where(m => m.IsUser || !string.IsNullOrWhiteSpace(m.Text)).ToList();
            if (textOnly.Count > 0) source = textOnly;
        }
        var list = source.ToList();
        if (options.SubagentLastN <= 0 || list.Count <= options.SubagentLastN)
            return list;
        return list.Skip(list.Count - options.SubagentLastN).ToList();
    }

    private static string FormatMarkdown(
        ChatDetail chat,
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<(SubagentInfo Info, ChatDetail Detail)> includedSubagents,
        IReadOnlyList<MemoryItem> memories,
        CopyOptions options)
    {
        var sb = new StringBuilder();

        if (options.IncludeHandoffHeader)
        {
            sb.AppendLine("Continue from this previous agent session. Below are the current checkpoints, memories, recent transcript, and subagent states:");
            sb.AppendLine();
        }

        sb.AppendLine($"# {chat.Summary.Title}");
        var metaParts = new List<string> { $"App: {chat.Summary.AppId}" };
        if (!string.IsNullOrWhiteSpace(chat.Summary.Workspace)) metaParts.Add($"Workspace: {chat.Summary.Workspace}");
        if (!string.IsNullOrWhiteSpace(chat.Summary.Model)) metaParts.Add($"Model: {chat.Summary.Model}");
        metaParts.Add($"Messages included: {messages.Count}/{chat.Messages.Count}");
        sb.AppendLine($"*{string.Join(" · ", metaParts)}*");
        sb.AppendLine();

        if (options.IncludeMemories && memories.Count > 0)
        {
            sb.AppendLine("## Memories");
            sb.AppendLine();
            foreach (var mem in memories)
            {
                sb.AppendLine($"### {mem.Title} *({mem.ScopeBadge})*");
                if (!string.IsNullOrWhiteSpace(mem.Description))
                    sb.AppendLine($"> {mem.Description}");
                sb.AppendLine();
                sb.AppendLine(mem.Content);
                sb.AppendLine();
            }
        }

        if (options.IncludeCheckpoints && chat.Checkpoints?.HasItems == true)
        {
            AppendCheckpointsMarkdown(sb, chat.Checkpoints, "## Checkpoints / Steps");
        }

        sb.AppendLine("## Transcript");
        sb.AppendLine();
        AppendMessagesMarkdown(sb, messages, options, headingPrefix: "###");

        if (includedSubagents.Count > 0)
        {
            sb.AppendLine("---");
            sb.AppendLine();
            sb.AppendLine("## Subagents");
            sb.AppendLine();

            foreach (var (subInfo, subDetail) in includedSubagents)
            {
                var slice = SliceSubagentMessages(subDetail, options);
                sb.AppendLine($"### Subagent: {subInfo.DisplayTitle}");
                sb.AppendLine($"*Showing last {slice.Count} of {subDetail.Messages.Count} messages*");
                sb.AppendLine();

                if (options.IncludeCheckpoints && subDetail.Checkpoints?.HasItems == true)
                {
                    AppendCheckpointsMarkdown(sb, subDetail.Checkpoints, "#### Subagent Checkpoints");
                }

                AppendMessagesMarkdown(sb, slice, options, headingPrefix: "####");
            }
        }

        return sb.ToString().TrimEnd() + Environment.NewLine;
    }

    private static void AppendCheckpointsMarkdown(StringBuilder sb, CheckpointState cp, string heading)
    {
        sb.AppendLine(heading);
        if (!string.IsNullOrWhiteSpace(cp.Intro))
        {
            sb.AppendLine();
            sb.AppendLine($"> {cp.Intro}");
        }
        sb.AppendLine();
        foreach (var item in cp.Items)
        {
            var box = item.NormalizedStatus switch
            {
                "done" => "[x]",
                "in_progress" => "[/]",
                "failed" => "[!]",
                "skipped" => "[-]",
                _ => "[ ]"
            };
            var tag = item.NormalizedStatus == "in_progress" ? " *(in progress)*" : "";
            sb.AppendLine($"- {box} {item.Title}{tag}");
        }
        sb.AppendLine();
    }

    private static void AppendMessagesMarkdown(StringBuilder sb, IReadOnlyList<ChatMessage> messages, CopyOptions options, string headingPrefix)
    {
        foreach (var m in messages)
        {
            var time = !string.IsNullOrEmpty(m.TimeLabel) ? $" ({m.TimeLabel})" : "";
            sb.AppendLine($"{headingPrefix} {m.RoleLabel}{time}");
            sb.AppendLine();

            if (options.CopyThinking && m.HasThinking)
            {
                sb.AppendLine("<details><summary>Thinking</summary>");
                sb.AppendLine();
                sb.AppendLine(m.Thinking);
                sb.AppendLine();
                sb.AppendLine("</details>");
                sb.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(m.Text))
            {
                sb.AppendLine(m.Text);
                sb.AppendLine();
            }

            if (options.IncludeMedia && m.HasMedia)
            {
                foreach (var med in m.Media)
                {
                    var label = string.IsNullOrWhiteSpace(med.Label) ? med.Kind : med.Label;
                    var refPart = !string.IsNullOrWhiteSpace(med.Reference) ? $" (`{med.Reference}`)" : "";
                    sb.AppendLine($"- [{med.Kind}: {label}]{refPart}");
                }
                sb.AppendLine();
            }

            if (options.Verbosity == VerbosityLevel.ToolsSummarized && m.HasTools)
            {
                foreach (var t in m.ToolCalls)
                    sb.AppendLine($"- `{t.Summary}`");
                sb.AppendLine();
            }
            else if (options.Verbosity == VerbosityLevel.Full && m.HasTools)
            {
                foreach (var t in m.ToolCalls)
                {
                    sb.AppendLine($"**Tool:** `{t.Summary}`");
                    if (!string.IsNullOrWhiteSpace(t.Arguments))
                    {
                        sb.AppendLine("```json");
                        sb.AppendLine(t.Arguments);
                        sb.AppendLine("```");
                    }
                    if (!string.IsNullOrWhiteSpace(t.Output))
                    {
                        sb.AppendLine("```text");
                        sb.AppendLine(t.Output);
                        sb.AppendLine("```");
                    }
                    sb.AppendLine();
                }
            }
        }
    }

    private static string FormatPlainText(
        ChatDetail chat,
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<(SubagentInfo Info, ChatDetail Detail)> includedSubagents,
        IReadOnlyList<MemoryItem> memories,
        CopyOptions options)
    {
        var sb = new StringBuilder();
        if (options.IncludeHandoffHeader)
        {
            sb.AppendLine("Continue from this previous agent session:");
            sb.AppendLine();
        }

        sb.AppendLine($"{chat.Summary.Title} ({chat.Summary.AppId})");
        sb.AppendLine(new string('=', Math.Min(64, Math.Max(12, chat.Summary.Title.Length))));
        sb.AppendLine();

        if (options.IncludeMemories && memories.Count > 0)
        {
            sb.AppendLine("MEMORIES:");
            foreach (var mem in memories)
            {
                sb.AppendLine($"- [{mem.ScopeBadge}] {mem.Title}");
                sb.AppendLine(mem.Content);
                sb.AppendLine();
            }
        }

        if (options.IncludeCheckpoints && chat.Checkpoints?.HasItems == true)
        {
            sb.AppendLine("CHECKPOINTS:");
            if (!string.IsNullOrWhiteSpace(chat.Checkpoints.Intro))
                sb.AppendLine($"  {chat.Checkpoints.Intro}");
            foreach (var item in chat.Checkpoints.Items)
                sb.AppendLine($"  {item.StatusSymbol} [{item.NormalizedStatus}] {item.Title}");
            sb.AppendLine();
        }

        AppendMessagesPlain(sb, messages, options);

        foreach (var (subInfo, subDetail) in includedSubagents)
        {
            var slice = SliceSubagentMessages(subDetail, options);
            sb.AppendLine($"--- SUBAGENT: {subInfo.DisplayTitle} (last {slice.Count}/{subDetail.Messages.Count}) ---");
            if (options.IncludeCheckpoints && subDetail.Checkpoints?.HasItems == true)
            {
                foreach (var item in subDetail.Checkpoints.Items)
                    sb.AppendLine($"  {item.StatusSymbol} [{item.NormalizedStatus}] {item.Title}");
            }
            sb.AppendLine();
            AppendMessagesPlain(sb, slice, options);
        }

        return sb.ToString().TrimEnd() + Environment.NewLine;
    }

    private static void AppendMessagesPlain(StringBuilder sb, IReadOnlyList<ChatMessage> messages, CopyOptions options)
    {
        foreach (var m in messages)
        {
            var time = !string.IsNullOrEmpty(m.TimeLabel) ? $" [{m.TimeLabel}]" : "";
            sb.AppendLine($"{m.RoleLabel.ToUpperInvariant()}{time}:");
            if (options.CopyThinking && m.HasThinking)
                sb.AppendLine($"[Thinking] {m.Thinking}");
            if (!string.IsNullOrWhiteSpace(m.Text))
                sb.AppendLine(m.Text);
            if (options.IncludeMedia && m.HasMedia)
            {
                foreach (var med in m.Media)
                    sb.AppendLine($"[Media: {med.Label}] {med.Reference}");
            }
            if (options.Verbosity == VerbosityLevel.ToolsSummarized && m.HasTools)
            {
                foreach (var t in m.ToolCalls)
                    sb.AppendLine($"  > {t.Summary}");
            }
            else if (options.Verbosity == VerbosityLevel.Full && m.HasTools)
            {
                foreach (var t in m.ToolCalls)
                {
                    sb.AppendLine($"  > {t.Summary}");
                    if (!string.IsNullOrWhiteSpace(t.Arguments)) sb.AppendLine($"    Args: {t.Arguments}");
                    if (!string.IsNullOrWhiteSpace(t.Output)) sb.AppendLine($"    Output: {t.Output}");
                }
            }
            sb.AppendLine();
        }
    }

    private static string FormatJson(
        ChatDetail chat,
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<(SubagentInfo Info, ChatDetail Detail)> includedSubagents,
        IReadOnlyList<MemoryItem> memories,
        CopyOptions options)
    {
        object ProjectMessage(ChatMessage m) => new
        {
            role = m.Role,
            timestamp = m.Timestamp?.ToString("O"),
            thinking = options.CopyThinking && m.HasThinking ? m.Thinking : null,
            text = m.Text,
            media = options.IncludeMedia && m.HasMedia ? m.Media.Select(x => new { x.Kind, x.Label, x.Reference }) : null,
            tools = options.Verbosity switch
            {
                VerbosityLevel.ToolsSummarized when m.HasTools => m.ToolCalls.Select(t => (object)new { t.Name, t.Summary }),
                VerbosityLevel.Full when m.HasTools => m.ToolCalls.Select(t => (object)new { t.Name, t.Summary, t.Arguments, t.Output }),
                _ => null
            }
        };

        var payload = new
        {
            handoffPrompt = options.IncludeHandoffHeader ? "Continue from this previous agent session." : null,
            app = chat.Summary.AppId,
            chatId = chat.Summary.Id,
            title = chat.Summary.Title,
            workspace = chat.Summary.Workspace,
            model = chat.Summary.Model,
            memories = options.IncludeMemories && memories.Count > 0
                ? memories.Select(m => new { m.Title, scope = m.Scope, project = string.IsNullOrWhiteSpace(m.ProjectName) ? null : m.ProjectName, m.Content })
                : null,
            checkpoints = options.IncludeCheckpoints && chat.Checkpoints?.HasItems == true
                ? new
                {
                    intro = chat.Checkpoints.Intro,
                    items = chat.Checkpoints.Items.Select(i => new { i.Title, status = i.NormalizedStatus })
                }
                : null,
            messages = messages.Select(ProjectMessage),
            subagents = includedSubagents.Count > 0
                ? includedSubagents.Select(s => new
                {
                    id = s.Info.Id,
                    name = s.Info.DisplayTitle,
                    checkpoints = options.IncludeCheckpoints && s.Detail.Checkpoints?.HasItems == true
                        ? s.Detail.Checkpoints.Items.Select(i => new { i.Title, status = i.NormalizedStatus })
                        : null,
                    messages = SliceSubagentMessages(s.Detail, options).Select(ProjectMessage)
                })
                : null
        };

        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });
    }

    private static string FormatHtml(
        ChatDetail chat,
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<(SubagentInfo Info, ChatDetail Detail)> includedSubagents,
        IReadOnlyList<MemoryItem> memories,
        CopyOptions options)
    {
        static string E(string s) => WebUtility.HtmlEncode(s ?? "");
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>");
        sb.AppendLine("body{font-family:Inter,Segoe UI,sans-serif;background:#0d0d0d;color:#ddd;max-width:860px;margin:24px auto;padding:0 16px;line-height:1.5}");
        sb.AppendLine(".cp{background:#141414;border:1px solid #242424;border-radius:6px;padding:12px 14px;margin:14px 0}.msg{border-bottom:1px solid #242424;padding:12px 0}.role{font-size:12px;color:#7fa8b0;font-weight:600}.user .role{color:#999}.think{background:#121212;border-left:2px solid #3a3a3a;padding:6px 10px;color:#888;font-size:12px;margin:6px 0}pre{background:#111;border:1px solid #222;padding:8px 10px;border-radius:4px;overflow:auto;font-size:12px}");
        sb.AppendLine("</style></head><body>");
        sb.AppendLine($"<h2>{E(chat.Summary.Title)}</h2>");

        if (options.IncludeMemories && memories.Count > 0)
        {
            sb.AppendLine("<div class=\"cp\"><strong>Memories</strong>");
            foreach (var mem in memories)
                sb.AppendLine($"<h4>{E(mem.Title)} <em>({E(mem.ScopeBadge)})</em></h4><div>{E(mem.Content).Replace("\n", "<br/>")}</div>");
            sb.AppendLine("</div>");
        }

        if (options.IncludeCheckpoints && chat.Checkpoints?.HasItems == true)
        {
            sb.AppendLine("<div class=\"cp\"><strong>Checkpoints</strong>");
            if (!string.IsNullOrWhiteSpace(chat.Checkpoints.Intro)) sb.AppendLine($"<p>{E(chat.Checkpoints.Intro)}</p>");
            sb.AppendLine("<ul>");
            foreach (var item in chat.Checkpoints.Items)
                sb.AppendLine($"<li>{E(item.StatusSymbol)} {E(item.Title)} <em>({E(item.NormalizedStatus)})</em></li>");
            sb.AppendLine("</ul></div>");
        }

        void RenderMsgs(IReadOnlyList<ChatMessage> list)
        {
            foreach (var m in list)
            {
                sb.AppendLine($"<div class=\"msg {(m.IsUser ? "user" : "assistant")}\">");
                sb.AppendLine($"<div class=\"role\">{E(m.RoleLabel)} {E(m.TimeLabel)}</div>");
                if (options.CopyThinking && m.HasThinking)
                    sb.AppendLine($"<div class=\"think\">{E(m.Thinking).Replace("\n", "<br/>")}</div>");
                if (!string.IsNullOrWhiteSpace(m.Text))
                    sb.AppendLine($"<div>{E(m.Text).Replace("\n", "<br/>")}</div>");
                if (options.IncludeMedia && m.HasMedia)
                    foreach (var med in m.Media)
                        sb.AppendLine($"<div><em>[{E(med.Kind)}: {E(med.Label)}]</em> {E(med.Reference)}</div>");
                if (options.Verbosity == VerbosityLevel.ToolsSummarized && m.HasTools)
                    sb.AppendLine($"<pre>{E(string.Join("\n", m.ToolCalls.Select(t => t.Summary)))}</pre>");
                else if (options.Verbosity == VerbosityLevel.Full && m.HasTools)
                    foreach (var t in m.ToolCalls)
                        sb.AppendLine($"<pre>{E(t.Summary)}\n{E(t.Arguments)}\n{E(t.Output)}</pre>");
                sb.AppendLine("</div>");
            }
        }

        RenderMsgs(messages);

        if (includedSubagents.Count > 0)
        {
            sb.AppendLine("<h3>Subagents</h3>");
            foreach (var (subInfo, subDetail) in includedSubagents)
            {
                var slice = SliceSubagentMessages(subDetail, options);
                sb.AppendLine($"<h4>{E(subInfo.DisplayTitle)} (last {slice.Count}/{subDetail.Messages.Count})</h4>");
                RenderMsgs(slice);
            }
        }

        sb.AppendLine("</body></html>");
        return sb.ToString();
    }
}
