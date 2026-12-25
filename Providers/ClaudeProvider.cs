using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ChatCopier.Models;

namespace ChatCopier.Providers;

/// <summary>
/// Reads both Claude Code CLI (~/.claude/projects) and Claude Desktop local sessions
/// (%LOCALAPPDATA%\Claude-Data\...\claude-code-sessions\**\local_*.json), plus subagents.
/// </summary>
public sealed class ClaudeProvider : IChatProvider
{
    private readonly string _projectsDir = Path.Combine(ProviderHelpers.UserHome, ".claude", "projects");
    private readonly string _desktopDataDir = Path.Combine(ProviderHelpers.LocalAppData, "Claude-Data");

    public AppSourceInfo Info { get; }

    public ClaudeProvider()
    {
        Info = new AppSourceInfo
        {
            Id = "claude",
            Name = "Claude",
            IconData = "M12,3 L12,21 M3,12 L21,12 M5.6,5.6 L18.4,18.4 M18.4,5.6 L5.6,18.4",
            IsAvailable = Directory.Exists(_projectsDir) || Directory.Exists(_desktopDataDir)
        };
    }

    private sealed class DesktopSessionMeta
    {
        public string Title { get; init; } = "";
        public string Cwd { get; init; } = "";
        public string Model { get; init; } = "";
        public DateTimeOffset LastActivity { get; init; }
    }

    private Dictionary<string, DesktopSessionMeta> LoadDesktopSessionMetadata()
    {
        var map = new Dictionary<string, DesktopSessionMeta>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(_desktopDataDir)) return map;

        try
        {
            foreach (var file in Directory.EnumerateFiles(_desktopDataDir, "local_*.json", SearchOption.AllDirectories))
            {
                try
                {
                    using var sr = ProviderHelpers.OpenSharedRead(file);
                    using var doc = JsonDocument.Parse(sr.ReadToEnd());
                    var r = doc.RootElement;
                    var cliId = ProviderHelpers.GetString(r, "cliSessionId");
                    if (string.IsNullOrEmpty(cliId)) continue;
                    var title = ProviderHelpers.GetString(r, "title");
                    var cwd = ProviderHelpers.GetString(r, "cwd");
                    var model = ProviderHelpers.GetString(r, "model");
                    DateTimeOffset ts = default;
                    if (r.TryGetProperty("lastActivityAt", out var la) && la.ValueKind == JsonValueKind.Number && la.TryGetInt64(out var ms))
                        ts = ProviderHelpers.FromUnixAuto(ms);
                    map[cliId] = new DesktopSessionMeta { Title = title, Cwd = cwd, Model = model, LastActivity = ts };
                }
                catch { }
            }
        }
        catch { }

        return map;
    }

    public List<ChatSummary> ListChats(int maxCount = 80)
    {
        var result = new List<ChatSummary>();
        if (!Directory.Exists(_projectsDir)) return result;

        var desktopMeta = LoadDesktopSessionMetadata();

        var candidates = new List<(string FilePath, string SessionId, string ProjectDir, DateTimeOffset Mod, long Size)>();
        try
        {
            foreach (var projDir in Directory.EnumerateDirectories(_projectsDir))
            {
                foreach (var file in Directory.EnumerateFiles(projDir, "*.jsonl", SearchOption.TopDirectoryOnly))
                {
                    var fi = new FileInfo(file);
                    if (fi.Length < 10) continue;
                    var sid = Path.GetFileNameWithoutExtension(file);
                    if (sid.StartsWith("agent-", StringComparison.OrdinalIgnoreCase)) continue;
                    candidates.Add((file, sid, projDir, new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero), fi.Length));
                }
            }
        }
        catch { }

        foreach (var item in candidates.OrderByDescending(c => c.Mod).Take(maxCount))
        {
            desktopMeta.TryGetValue(item.SessionId, out var dmeta);
            var (quickTitle, quickModel) = PeekSessionHeader(item.FilePath);

            var title = !string.IsNullOrWhiteSpace(dmeta?.Title)
                ? ProviderHelpers.CleanTitle(dmeta.Title)
                : ProviderHelpers.CleanTitle(quickTitle, item.SessionId[..Math.Min(8, item.SessionId.Length)]);

            var subDir = Path.Combine(item.ProjectDir, item.SessionId, "subagents");
            int subCount = 0;
            if (Directory.Exists(subDir))
            {
                try { subCount = Directory.EnumerateFiles(subDir, "*.jsonl").Count(); } catch { }
            }

            var ws = !string.IsNullOrWhiteSpace(dmeta?.Cwd)
                ? Path.GetFileName(dmeta.Cwd.TrimEnd('\\', '/'))
                : Path.GetFileName(item.ProjectDir);

            var sizeMb = item.Size >= 1024 * 1024
                ? $"{item.Size / (1024.0 * 1024.0):0.0} MB"
                : $"{Math.Max(1, item.Size / 1024)} KB";

            result.Add(new ChatSummary
            {
                Id = item.SessionId,
                AppId = Info.Id,
                Title = title,
                Workspace = ws,
                Model = !string.IsNullOrWhiteSpace(dmeta?.Model) ? dmeta.Model : quickModel,
                LastUpdated = dmeta?.LastActivity > item.Mod ? dmeta.LastActivity : item.Mod,
                LengthLabel = sizeMb,
                Status = ProviderHelpers.StatusFromTimestamp(item.Mod),
                SourcePath = item.FilePath,
                SubagentCount = subCount
            });
        }

        return result;
    }

    public ChatDetail LoadChat(ChatSummary summary)
    {
        var (messages, checkpoints, model, customTitle) = ParseClaudeJsonl(summary.SourcePath);
        if (!string.IsNullOrEmpty(model)) summary.Model = model;
        if (!string.IsNullOrWhiteSpace(customTitle) && (summary.Title.Length <= 10 || summary.Title == "Untitled chat"))
            summary.Title = ProviderHelpers.CleanTitle(customTitle);
        summary.MessageCount = messages.Count;
        summary.LengthLabel = $"{messages.Count} msgs";

        var subagents = DiscoverSubagents(summary);
        summary.SubagentCount = subagents.Count;
        var memories = DiscoverChatMemories(summary);

        return new ChatDetail
        {
            Summary = summary,
            Messages = messages,
            Checkpoints = checkpoints,
            Subagents = subagents,
            Memories = memories
        };
    }

    public List<MemoryItem> ListGlobalMemories()
    {
        var list = new List<MemoryItem>();
        var claudeRoot = Path.Combine(ProviderHelpers.UserHome, ".claude");

        var globalMd = ProviderHelpers.ReadMarkdownMemoryFile(Path.Combine(claudeRoot, "CLAUDE.md"), Info.Id, "Global", "", defaultIncluded: true);
        if (globalMd != null) list.Add(globalMd);

        list.AddRange(ProviderHelpers.ReadMemoryFolder(Path.Combine(claudeRoot, "memory"), Info.Id, "Global", "", defaultIncluded: true));

        if (Directory.Exists(_projectsDir))
        {
            try
            {
                foreach (var projDir in Directory.EnumerateDirectories(_projectsDir))
                {
                    var memDir = Path.Combine(projDir, "memory");
                    if (!Directory.Exists(memDir)) continue;
                    var rawProj = Path.GetFileName(projDir);
                    var niceProj = FormatClaudeProjectName(rawProj);
                    var scope = rawProj.EndsWith($"-{Environment.UserName}", StringComparison.OrdinalIgnoreCase) ? "Global" : "Project";
                    list.AddRange(ProviderHelpers.ReadMemoryFolder(memDir, Info.Id, scope, niceProj, defaultIncluded: true));
                }
            }
            catch { }
        }

        return list.OrderByDescending(m => m.LastUpdated).ToList();
    }

    private List<MemoryItem> DiscoverChatMemories(ChatSummary summary)
    {
        var list = new List<MemoryItem>();
        var projDir = Path.GetDirectoryName(summary.SourcePath);
        if (string.IsNullOrEmpty(projDir)) return list;

        // 1. Per-session memories if present
        var sessMemDir = Path.Combine(projDir, summary.Id, "session-memory");
        list.AddRange(ProviderHelpers.ReadMemoryFolder(sessMemDir, Info.Id, "Chat", summary.Workspace, defaultIncluded: true));

        // 2. Per-project memories (~/.claude/projects/<project>/memory/*.md)
        var projMemDir = Path.Combine(projDir, "memory");
        list.AddRange(ProviderHelpers.ReadMemoryFolder(projMemDir, Info.Id, "Project", summary.Workspace, defaultIncluded: true));

        // 3. Global ~/.claude/CLAUDE.md (unchecked by default so per-chat copies stay concise unless opted in)
        var globalMd = ProviderHelpers.ReadMarkdownMemoryFile(Path.Combine(ProviderHelpers.UserHome, ".claude", "CLAUDE.md"), Info.Id, "Global", "", defaultIncluded: false);
        if (globalMd != null) list.Add(globalMd);

        return list;
    }

    private static string FormatClaudeProjectName(string encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded)) return "";
        var parts = encoded.Split('-', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? parts[^1] : encoded;
    }

    public ChatDetail LoadSubagent(SubagentInfo subagent)
    {
        if (subagent.LoadedDetail != null) return subagent.LoadedDetail;
        var (messages, checkpoints, model, _) = ParseClaudeJsonl(subagent.SourcePath);
        subagent.MessageCount = messages.Count;
        subagent.LengthLabel = $"{messages.Count} msgs";
        var detail = new ChatDetail
        {
            Summary = new ChatSummary
            {
                Id = subagent.Id,
                AppId = Info.Id,
                Title = subagent.DisplayTitle,
                Model = model,
                LastUpdated = subagent.LastUpdated,
                MessageCount = messages.Count,
                ParentChatId = subagent.ParentId,
                SourcePath = subagent.SourcePath
            },
            Messages = messages,
            Checkpoints = checkpoints
        };
        subagent.LoadedDetail = detail;
        return detail;
    }

    private List<SubagentInfo> DiscoverSubagents(ChatSummary parent)
    {
        var list = new List<SubagentInfo>();
        var projDir = Path.GetDirectoryName(parent.SourcePath);
        if (string.IsNullOrEmpty(projDir)) return list;

        var subDir = Path.Combine(projDir, parent.Id, "subagents");
        if (!Directory.Exists(subDir)) return list;

        foreach (var file in Directory.EnumerateFiles(subDir, "*.jsonl")
            .OrderByDescending(f => File.GetLastWriteTimeUtc(f)))
        {
            var fi = new FileInfo(file);
            var id = Path.GetFileNameWithoutExtension(file);
            var (peekTitle, _) = PeekSessionHeader(file);
            var mod = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero);
            list.Add(new SubagentInfo
            {
                Id = id,
                AppId = Info.Id,
                ParentId = parent.Id,
                Name = ProviderHelpers.CleanTitle(peekTitle, id),
                Role = "subagent",
                LastUpdated = mod,
                LengthLabel = fi.Length >= 1024 * 1024 ? $"{fi.Length / (1024.0 * 1024.0):0.0} MB" : $"{Math.Max(1, fi.Length / 1024)} KB",
                SourcePath = file,
                Status = ProviderHelpers.StatusFromTimestamp(mod)
            });
        }
        return list;
    }

    private static (string Title, string Model) PeekSessionHeader(string path)
    {
        string title = "";
        string model = "";
        try
        {
            using var sr = ProviderHelpers.OpenSharedRead(path);
            for (int i = 0; i < 80; i++)
            {
                var line = sr.ReadLine();
                if (line == null) break;
                if (!line.Contains("\"type\":\"user\"") && !line.Contains("\"type\": \"user\"")
                    && !line.Contains("\"custom-title\"") && !line.Contains("\"assistant\""))
                    continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var r = doc.RootElement;
                    var t = ProviderHelpers.GetString(r, "type");
                    if (t == "custom-title")
                    {
                        var ct = ProviderHelpers.GetString(r, "customTitle");
                        if (!string.IsNullOrWhiteSpace(ct)) title = ct;
                    }
                    else if (t == "user" && string.IsNullOrEmpty(title))
                    {
                        var txt = ExtractClaudeUserText(r);
                        if (!string.IsNullOrWhiteSpace(txt)) title = txt;
                    }
                    else if (t == "assistant" && string.IsNullOrEmpty(model))
                    {
                        if (r.TryGetProperty("message", out var m))
                            model = ProviderHelpers.GetString(m, "model");
                    }
                    if (!string.IsNullOrEmpty(title) && !string.IsNullOrEmpty(model)) break;
                }
                catch { }
            }
        }
        catch { }
        return (title, model);
    }

    private static (List<ChatMessage> Messages, CheckpointState? Checkpoints, string Model, string CustomTitle) ParseClaudeJsonl(string path)
    {
        var messages = new List<ChatMessage>();
        CheckpointState? latestCheckpoints = null;
        string lastModel = "";
        string customTitle = "";
        var toolById = new Dictionary<string, ToolCallInfo>();
        // Claude writes multiple streaming chunks with the same message.id; deduplicate/merge by msgId
        var assistantByMsgId = new Dictionary<string, ChatMessage>();

        if (!File.Exists(path)) return (messages, null, "", "");

        try
        {
            using var sr = ProviderHelpers.OpenSharedRead(path);
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                if (line.Length < 10) continue;
                // Fast pre-filter before JSON parsing so 81 MB files parse in <0.5s!
                bool interesting =
                    line.Contains("\"type\":\"user\"") || line.Contains("\"type\": \"user\"") ||
                    line.Contains("\"type\":\"assistant\"") || line.Contains("\"type\": \"assistant\"") ||
                    line.Contains("\"custom-title\"");
                if (!interesting) continue;

                JsonDocument doc;
                try { doc = JsonDocument.Parse(line); } catch { continue; }
                using (doc)
                {
                    var root = doc.RootElement;
                    var type = ProviderHelpers.GetString(root, "type");
                    if (type == "custom-title")
                    {
                        var ct = ProviderHelpers.GetString(root, "customTitle");
                        if (!string.IsNullOrWhiteSpace(ct)) customTitle = ct;
                        continue;
                    }

                    var ts = ProviderHelpers.ParseIsoOrDefault(ProviderHelpers.GetString(root, "timestamp"));

                    if (type == "user")
                    {
                        if (!root.TryGetProperty("message", out var msgEl)) continue;
                        var textSb = new StringBuilder();
                        var media = new List<MediaItem>();
                        bool hasToolResultOnly = false;

                        if (msgEl.TryGetProperty("content", out var contentEl))
                        {
                            if (contentEl.ValueKind == JsonValueKind.String)
                            {
                                textSb.Append(contentEl.GetString());
                            }
                            else if (contentEl.ValueKind == JsonValueKind.Array)
                            {
                                bool anyNonTool = false;
                                foreach (var block in contentEl.EnumerateArray())
                                {
                                    var btype = ProviderHelpers.GetString(block, "type");
                                    if (btype == "text")
                                    {
                                        var txt = ProviderHelpers.GetString(block, "text");
                                        if (!string.IsNullOrWhiteSpace(txt))
                                        {
                                            anyNonTool = true;
                                            if (textSb.Length > 0) textSb.AppendLine();
                                            textSb.Append(txt);
                                        }
                                    }
                                    else if (btype == "image")
                                    {
                                        anyNonTool = true;
                                        media.Add(new MediaItem { Kind = "image", Label = "Attached image", Reference = "[inline image]" });
                                    }
                                    else if (btype == "tool_result")
                                    {
                                        var tid = ProviderHelpers.GetString(block, "tool_use_id");
                                        var outTxt = ExtractToolResultContent(block);
                                        if (!string.IsNullOrEmpty(tid) && toolById.TryGetValue(tid, out var tc))
                                        {
                                            tc.Output = ProviderHelpers.Truncate(outTxt, 2000);
                                        }
                                    }
                                }
                                hasToolResultOnly = !anyNonTool;
                            }
                        }

                        var cleanText = textSb.ToString().Trim();
                        if (!hasToolResultOnly && (!string.IsNullOrWhiteSpace(cleanText) || media.Count > 0))
                        {
                            messages.Add(new ChatMessage
                            {
                                Role = "user",
                                Timestamp = ts != default ? ts : null,
                                Text = cleanText,
                                Media = media
                            });
                        }
                    }
                    else if (type == "assistant")
                    {
                        if (!root.TryGetProperty("message", out var msgEl)) continue;
                        var m = ProviderHelpers.GetString(msgEl, "model");
                        if (!string.IsNullOrEmpty(m) && !m.StartsWith("<")) lastModel = m;

                        var msgId = ProviderHelpers.GetString(msgEl, "id");
                        ChatMessage target;
                        bool isNew = false;
                        if (!string.IsNullOrEmpty(msgId) && assistantByMsgId.TryGetValue(msgId, out var existing))
                        {
                            target = existing;
                        }
                        else
                        {
                            target = new ChatMessage
                            {
                                Role = "assistant",
                                Timestamp = ts != default ? ts : null
                            };
                            if (!string.IsNullOrEmpty(msgId))
                                assistantByMsgId[msgId] = target;
                            isNew = true;
                        }

                        if (msgEl.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var block in contentEl.EnumerateArray())
                            {
                                var btype = ProviderHelpers.GetString(block, "type");
                                if (btype == "text")
                                {
                                    var txt = ProviderHelpers.GetString(block, "text").Trim();
                                    if (!string.IsNullOrEmpty(txt) && !target.Text.Contains(txt))
                                    {
                                        target.Text = string.IsNullOrEmpty(target.Text) ? txt : target.Text + "\n\n" + txt;
                                    }
                                }
                                else if (btype == "thinking")
                                {
                                    var th = ProviderHelpers.GetString(block, "thinking").Trim();
                                    if (!string.IsNullOrEmpty(th) && !target.Thinking.Contains(th))
                                    {
                                        target.Thinking = string.IsNullOrEmpty(target.Thinking) ? th : target.Thinking + "\n\n" + th;
                                    }
                                }
                                else if (btype == "tool_use")
                                {
                                    var tid = ProviderHelpers.GetString(block, "id");
                                    var tname = ProviderHelpers.GetString(block, "name");
                                    block.TryGetProperty("input", out var inp);

                                    var cp = ProviderHelpers.TryExtractCheckpointsFromTool(tname, inp);
                                    if (cp != null) latestCheckpoints = cp;

                                    if (string.IsNullOrEmpty(tid) || !toolById.ContainsKey(tid))
                                    {
                                        var tc = new ToolCallInfo
                                        {
                                            Name = tname,
                                            Summary = ProviderHelpers.FormatToolSummary(tname, inp),
                                            Arguments = inp.ValueKind != JsonValueKind.Undefined ? ProviderHelpers.Truncate(inp.ToString(), 1200) : ""
                                        };
                                        target.ToolCalls.Add(tc);
                                        if (!string.IsNullOrEmpty(tid)) toolById[tid] = tc;
                                    }
                                }
                            }
                        }

                        if (isNew && (!string.IsNullOrWhiteSpace(target.Text) || target.ToolCalls.Count > 0 || !string.IsNullOrWhiteSpace(target.Thinking)))
                        {
                            messages.Add(target);
                        }
                    }
                }
            }
        }
        catch { }

        ProviderHelpers.ReindexMessages(messages);
        return (messages, latestCheckpoints, lastModel, customTitle);
    }

    private static string ExtractClaudeUserText(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var msg)) return "";
        if (!msg.TryGetProperty("content", out var content)) return "";
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? "";
        if (content.ValueKind == JsonValueKind.Array)
        {
            foreach (var b in content.EnumerateArray())
            {
                if (ProviderHelpers.GetString(b, "type") == "text")
                {
                    var t = ProviderHelpers.GetString(b, "text");
                    if (!string.IsNullOrWhiteSpace(t)) return t;
                }
            }
        }
        return "";
    }

    private static string ExtractToolResultContent(JsonElement block)
    {
        if (!block.TryGetProperty("content", out var c)) return "";
        if (c.ValueKind == JsonValueKind.String) return c.GetString() ?? "";
        if (c.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var item in c.EnumerateArray())
            {
                if (ProviderHelpers.GetString(item, "type") == "text")
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append(ProviderHelpers.GetString(item, "text"));
                }
            }
            return sb.ToString();
        }
        return c.ToString();
    }
}
