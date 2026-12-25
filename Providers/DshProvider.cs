using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ChatCopier.Models;
using ZstdSharp;

namespace ChatCopier.Providers;

public sealed class DshProvider : IChatProvider
{
    private readonly string _dshDir = Path.Combine(ProviderHelpers.UserHome, ".dsh");
    private readonly string _sessionsDir;
    private readonly string _projCacheDir;

    public AppSourceInfo Info { get; }

    public DshProvider()
    {
        _sessionsDir = Path.Combine(_dshDir, "sessions");
        _projCacheDir = Path.Combine(_dshDir, "storages", "session_projcache", "sessions");
        Info = new AppSourceInfo
        {
            Id = "dsh",
            Name = "dsh harness",
            IconData = "M12,4 A8,8 0 1,1 11.99,4 Z M9,14 Q12,16.5 15,13",
            IsAvailable = Directory.Exists(_sessionsDir)
        };
    }

    private sealed class SessionHeaderMeta
    {
        public string Id { get; init; } = "";
        public string ParentSession { get; init; } = "";
        public string Cwd { get; init; } = "";
        public string Title { get; set; } = "";
        public string FilePath { get; init; } = "";
        public DateTimeOffset LastUpdated { get; init; }
        public long FileSize { get; init; }
    }

    public List<ChatSummary> ListChats(int maxCount = 80)
    {
        var result = new List<ChatSummary>();
        if (!Directory.Exists(_sessionsDir)) return result;

        var titleCache = LoadProjCacheTitles();
        var all = ScanAllSessions(titleCache);

        var childCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in all)
        {
            if (!string.IsNullOrEmpty(s.ParentSession))
                childCounts[s.ParentSession] = childCounts.GetValueOrDefault(s.ParentSession) + 1;
        }

        foreach (var s in all.Where(x => string.IsNullOrEmpty(x.ParentSession))
                             .OrderByDescending(x => x.LastUpdated)
                             .Take(maxCount))
        {
            var sizeStr = s.FileSize >= 1024 * 1024 ? $"{s.FileSize / (1024.0 * 1024.0):0.0} MB" : $"{Math.Max(1, s.FileSize / 1024)} KB";
            result.Add(new ChatSummary
            {
                Id = s.Id,
                AppId = Info.Id,
                Title = ProviderHelpers.CleanTitle(s.Title, s.Id),
                Workspace = string.IsNullOrEmpty(s.Cwd) ? "" : Path.GetFileName(s.Cwd.TrimEnd('\\', '/')),
                LastUpdated = s.LastUpdated,
                LengthLabel = sizeStr,
                Status = ProviderHelpers.StatusFromTimestamp(s.LastUpdated),
                SourcePath = s.FilePath,
                SubagentCount = childCounts.GetValueOrDefault(s.Id)
            });
        }

        return result;
    }

    public ChatDetail LoadChat(ChatSummary summary)
    {
        var (messages, checkpoints, model, titleFromLog) = ParseZstdSession(summary.SourcePath);
        if (!string.IsNullOrEmpty(model)) summary.Model = model;
        if (!string.IsNullOrWhiteSpace(titleFromLog) && summary.Title == summary.Id)
            summary.Title = ProviderHelpers.CleanTitle(titleFromLog);
        summary.MessageCount = messages.Count;
        summary.LengthLabel = $"{messages.Count} msgs";

        var titleCache = LoadProjCacheTitles();
        var all = ScanAllSessions(titleCache);
        var subagents = all
            .Where(x => string.Equals(x.ParentSession, summary.Id, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.LastUpdated)
            .Select(x => new SubagentInfo
            {
                Id = x.Id,
                AppId = Info.Id,
                ParentId = summary.Id,
                Name = ProviderHelpers.CleanTitle(x.Title, x.Id),
                Role = "subagent",
                LastUpdated = x.LastUpdated,
                LengthLabel = $"{Math.Max(1, x.FileSize / 1024)} KB",
                Status = ProviderHelpers.StatusFromTimestamp(x.LastUpdated),
                SourcePath = x.FilePath
            })
            .ToList();

        summary.SubagentCount = subagents.Count;

        return new ChatDetail
        {
            Summary = summary,
            Messages = messages,
            Checkpoints = checkpoints,
            Subagents = subagents,
            Memories = ListGlobalMemories().Select(m => { m.IsIncluded = false; return m; }).ToList()
        };
    }

    public List<MemoryItem> ListGlobalMemories()
    {
        var list = new List<MemoryItem>();
        foreach (var fname in new[] { "MEMORY.md", "AGENTS.md" })
        {
            var item = ProviderHelpers.ReadMarkdownMemoryFile(Path.Combine(_dshDir, fname), Info.Id, "Global", "", defaultIncluded: true);
            if (item != null) list.Add(item);
        }
        list.AddRange(ProviderHelpers.ReadMemoryFolder(Path.Combine(_dshDir, "memories"), Info.Id, "Global", "", defaultIncluded: true));
        list.AddRange(ProviderHelpers.ReadMemoryFolder(Path.Combine(_dshDir, "profiles"), Info.Id, "Global", "profiles", defaultIncluded: true));
        return list.OrderByDescending(m => m.LastUpdated).ToList();
    }

    public ChatDetail LoadSubagent(SubagentInfo subagent)
    {
        if (subagent.LoadedDetail != null) return subagent.LoadedDetail;
        var (messages, checkpoints, model, title) = ParseZstdSession(subagent.SourcePath);
        if (!string.IsNullOrWhiteSpace(title) && subagent.Name == subagent.Id)
            subagent.Name = ProviderHelpers.CleanTitle(title);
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

    private Dictionary<string, (string Title, string Cwd)> LoadProjCacheTitles()
    {
        var map = new Dictionary<string, (string Title, string Cwd)>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(_projCacheDir)) return map;

        try
        {
            foreach (var f in Directory.EnumerateFiles(_projCacheDir, "*.json"))
            {
                try
                {
                    var id = Path.GetFileNameWithoutExtension(f);
                    using var sr = ProviderHelpers.OpenSharedRead(f);
                    using var doc = JsonDocument.Parse(sr.ReadToEnd());
                    var root = doc.RootElement;
                    string title = "", cwd = "";
                    if (root.TryGetProperty("record", out var rec))
                    {
                        if (rec.TryGetProperty("identity", out var ident))
                            cwd = ProviderHelpers.GetString(ident, "cwd");
                        if (rec.TryGetProperty("rows", out var rows) && rows.TryGetProperty("title", out var tEl))
                            title = ProviderHelpers.GetString(tEl, "val");
                    }
                    map[id] = (title, cwd);
                }
                catch { }
            }
        }
        catch { }

        return map;
    }

    private List<SessionHeaderMeta> ScanAllSessions(Dictionary<string, (string Title, string Cwd)> titleCache)
    {
        var list = new List<SessionHeaderMeta>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(_sessionsDir, "session.*.jsonl.zstd", SearchOption.AllDirectories))
            {
                var fi = new FileInfo(file);
                var folderId = Path.GetFileName(Path.GetDirectoryName(file) ?? "");
                string id = folderId, parent = "", cwd = "";

                // Read only the first line from zstd stream (very fast!)
                try
                {
                    using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var zs = new DecompressionStream(fs);
                    using var sr = new StreamReader(zs, Encoding.UTF8);
                    var firstLine = sr.ReadLine();
                    if (!string.IsNullOrWhiteSpace(firstLine))
                    {
                        using var doc = JsonDocument.Parse(firstLine);
                        var r = doc.RootElement;
                        var parsedId = ProviderHelpers.GetString(r, "id");
                        if (!string.IsNullOrEmpty(parsedId)) id = parsedId;
                        parent = ProviderHelpers.GetString(r, "parentSession");
                        cwd = ProviderHelpers.GetString(r, "cwd");
                    }
                }
                catch { }

                string title = "";
                if (titleCache.TryGetValue(id, out var cached))
                {
                    title = cached.Title;
                    if (string.IsNullOrEmpty(cwd)) cwd = cached.Cwd;
                }

                list.Add(new SessionHeaderMeta
                {
                    Id = id,
                    ParentSession = parent,
                    Cwd = cwd,
                    Title = title,
                    FilePath = file,
                    LastUpdated = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero),
                    FileSize = fi.Length
                });
            }
        }
        catch { }
        return list;
    }

    private static (List<ChatMessage> Messages, CheckpointState? Checkpoints, string Model, string Title) ParseZstdSession(string filePath)
    {
        var messages = new List<ChatMessage>();
        CheckpointState? checkpoints = null;
        string lastModel = "";
        string lastTitle = "";
        var toolById = new Dictionary<string, ToolCallInfo>();

        if (!File.Exists(filePath)) return (messages, null, "", "");

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zs = new DecompressionStream(fs);
            using var sr = new StreamReader(zs, Encoding.UTF8);

            ChatMessage? currentAssistant = null;
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonDocument doc;
                try { doc = JsonDocument.Parse(line); } catch { continue; }
                using (doc)
                {
                    var root = doc.RootElement;
                    var type = ProviderHelpers.GetString(root, "type");
                    long timeMs = root.TryGetProperty("time", out var tEl) && tEl.ValueKind == JsonValueKind.Number && tEl.TryGetInt64(out var tv) ? tv : 0;
                    var ts = ProviderHelpers.FromUnixAuto(timeMs);

                    if (!root.TryGetProperty("data", out var data)) continue;

                    if (type == "session/title")
                    {
                        var t = ProviderHelpers.GetString(data, "title");
                        if (!string.IsNullOrWhiteSpace(t)) lastTitle = t;
                    }
                    else if (type == "request/context")
                    {
                        var m = ProviderHelpers.GetString(data, "model");
                        if (!string.IsNullOrEmpty(m)) lastModel = m;
                    }
                    else if (type == "user/message")
                    {
                        currentAssistant = null;
                        var (text, media) = ExtractDshContent(data);
                        if (!string.IsNullOrWhiteSpace(text) || media.Count > 0)
                        {
                            messages.Add(new ChatMessage
                            {
                                Role = "user",
                                Timestamp = ts != default ? ts : null,
                                Text = text,
                                Media = media
                            });
                        }
                    }
                    else if (type == "assistant/message" && data.TryGetProperty("message", out var msgEl))
                    {
                        var textSb = new StringBuilder();
                        var thinkSb = new StringBuilder();
                        var tools = new List<ToolCallInfo>();

                        if (msgEl.TryGetProperty("content", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var b in arr.EnumerateArray())
                            {
                                var bt = ProviderHelpers.GetString(b, "type");
                                if (bt == "text")
                                {
                                    var t = ProviderHelpers.GetString(b, "text");
                                    if (!string.IsNullOrWhiteSpace(t))
                                    {
                                        if (textSb.Length > 0) textSb.AppendLine();
                                        textSb.Append(t);
                                    }
                                }
                                else if (bt is "reasoning" or "thinking")
                                {
                                    var th = ProviderHelpers.GetString(b, "text");
                                    if (string.IsNullOrEmpty(th)) th = ProviderHelpers.GetString(b, "thinking");
                                    if (!string.IsNullOrWhiteSpace(th))
                                    {
                                        if (thinkSb.Length > 0) thinkSb.AppendLine();
                                        thinkSb.Append(th);
                                    }
                                }
                                else if (bt is "tool-call" or "tool_call")
                                {
                                    var cid = ProviderHelpers.GetString(b, "id");
                                    var name = ProviderHelpers.GetString(b, "name");
                                    if (!b.TryGetProperty("arguments", out var argsEl))
                                        b.TryGetProperty("input", out argsEl);
                                    var cp = ProviderHelpers.TryExtractCheckpointsFromTool(name, argsEl);
                                    if (cp != null) checkpoints = cp;

                                    var tc = new ToolCallInfo
                                    {
                                        Name = name,
                                        Summary = ProviderHelpers.FormatToolSummary(name, argsEl),
                                        Arguments = argsEl.ValueKind != JsonValueKind.Undefined ? ProviderHelpers.Truncate(argsEl.ToString(), 1200) : ""
                                    };
                                    tools.Add(tc);
                                    if (!string.IsNullOrEmpty(cid)) toolById[cid] = tc;
                                }
                            }
                        }

                        var text = textSb.ToString().Trim();
                        var think = thinkSb.ToString().Trim();
                        if (!string.IsNullOrWhiteSpace(text) || !string.IsNullOrWhiteSpace(think) || tools.Count > 0)
                        {
                            if (currentAssistant == null || (!string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(currentAssistant.Text)))
                            {
                                currentAssistant = new ChatMessage
                                {
                                    Role = "assistant",
                                    Timestamp = ts != default ? ts : null,
                                    Text = text,
                                    Thinking = think
                                };
                                currentAssistant.ToolCalls.AddRange(tools);
                                messages.Add(currentAssistant);
                            }
                            else
                            {
                                if (!string.IsNullOrWhiteSpace(text))
                                    currentAssistant.Text = string.IsNullOrEmpty(currentAssistant.Text) ? text : currentAssistant.Text + "\n\n" + text;
                                if (!string.IsNullOrWhiteSpace(think))
                                    currentAssistant.Thinking = string.IsNullOrEmpty(currentAssistant.Thinking) ? think : currentAssistant.Thinking + "\n\n" + think;
                                currentAssistant.ToolCalls.AddRange(tools);
                            }
                        }
                    }
                    else if (type == "tool/call")
                    {
                        var cid = ProviderHelpers.GetString(data, "callId");
                        var name = ProviderHelpers.GetString(data, "name");
                        data.TryGetProperty("arguments", out var argsEl);
                        var cp = ProviderHelpers.TryExtractCheckpointsFromTool(name, argsEl);
                        if (cp != null) checkpoints = cp;

                        if (!string.IsNullOrEmpty(cid) && toolById.TryGetValue(cid, out var existing))
                        {
                            if (string.IsNullOrEmpty(existing.Arguments) && argsEl.ValueKind != JsonValueKind.Undefined)
                            {
                                existing.Summary = ProviderHelpers.FormatToolSummary(name, argsEl);
                                existing.Arguments = ProviderHelpers.Truncate(argsEl.ToString(), 1200);
                            }
                        }
                        else if (currentAssistant != null)
                        {
                            var tc = new ToolCallInfo
                            {
                                Name = name,
                                Summary = ProviderHelpers.FormatToolSummary(name, argsEl),
                                Arguments = argsEl.ValueKind != JsonValueKind.Undefined ? ProviderHelpers.Truncate(argsEl.ToString(), 1200) : ""
                            };
                            currentAssistant.ToolCalls.Add(tc);
                            if (!string.IsNullOrEmpty(cid)) toolById[cid] = tc;
                        }
                    }
                    else if (type == "tool/result" && data.TryGetProperty("message", out var trMsg))
                    {
                        var cid = ProviderHelpers.GetString(trMsg, "toolCallId");
                        var (outTxt, _) = ExtractDshContent(trMsg);
                        if (!string.IsNullOrEmpty(cid) && toolById.TryGetValue(cid, out var tc))
                            tc.Output = ProviderHelpers.Truncate(outTxt, 1800);
                    }
                }
            }
        }
        catch { }

        ProviderHelpers.ReindexMessages(messages);
        return (messages, checkpoints, lastModel, lastTitle);
    }

    private static (string Text, List<MediaItem> Media) ExtractDshContent(JsonElement container)
    {
        var sb = new StringBuilder();
        var media = new List<MediaItem>();
        if (!container.TryGetProperty("content", out var content)) return ("", media);
        if (content.ValueKind == JsonValueKind.String) return (content.GetString() ?? "", media);
        if (content.ValueKind == JsonValueKind.Array)
        {
            foreach (var b in content.EnumerateArray())
            {
                var bt = ProviderHelpers.GetString(b, "type");
                if (bt == "text")
                {
                    var t = ProviderHelpers.GetString(b, "text");
                    if (!string.IsNullOrWhiteSpace(t))
                    {
                        if (sb.Length > 0) sb.AppendLine();
                        sb.Append(t);
                    }
                }
                else if (bt.Contains("image", StringComparison.OrdinalIgnoreCase) || bt == "file")
                {
                    media.Add(new MediaItem { Kind = "image", Label = ProviderHelpers.GetString(b, "name") is { Length: > 0 } n ? n : "Media attachment", Reference = ProviderHelpers.GetString(b, "path") });
                }
            }
        }
        return (sb.ToString().Trim(), media);
    }
}
