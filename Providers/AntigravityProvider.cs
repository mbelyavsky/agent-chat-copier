using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ChatCopier.Models;

namespace ChatCopier.Providers;

public sealed class AntigravityProvider : IChatProvider
{
    private readonly string _root = Path.Combine(ProviderHelpers.UserHome, ".gemini", "antigravity");
    private readonly string _brainDir;
    private readonly string _summaryDb;

    public AppSourceInfo Info { get; }

    public AntigravityProvider()
    {
        _brainDir = Path.Combine(_root, "brain");
        _summaryDb = Path.Combine(_root, "conversation_summaries.db");
        Info = new AppSourceInfo
        {
            Id = "antigravity",
            Name = "Antigravity",
            IconData = "M12,3 L14.4,9.6 L21,12 L14.4,14.4 L12,21 L9.6,14.4 L3,12 L9.6,9.6 Z",
            IsAvailable = Directory.Exists(_brainDir) || File.Exists(_summaryDb)
        };
    }

    public List<ChatSummary> ListChats(int maxCount = 80)
    {
        var allRows = new Dictionary<string, (string Title, string Preview, int Steps, DateTimeOffset Mod, string Workspace, string ParentId, string AgentName)>();

        if (File.Exists(_summaryDb))
        {
            try
            {
                using var conn = ProviderHelpers.OpenReadOnlySqliteSafe(_summaryDb);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT conversation_id, title, preview, step_count, last_modified_time, workspace_uris, parent_conversation_id, agent_name
                    FROM conversation_summaries
                    ORDER BY last_modified_time DESC";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var cid = r.IsDBNull(0) ? "" : r.GetString(0);
                    if (string.IsNullOrEmpty(cid)) continue;
                    var title = r.IsDBNull(1) ? "" : r.GetString(1);
                    var preview = r.IsDBNull(2) ? "" : r.GetString(2);
                    var steps = r.IsDBNull(3) ? 0 : r.GetInt32(3);
                    var modStr = r.IsDBNull(4) ? "" : r.GetString(4);
                    var ws = r.IsDBNull(5) ? "" : r.GetString(5);
                    var parentId = r.IsDBNull(6) ? "" : r.GetString(6);
                    var agentName = r.IsDBNull(7) ? "" : r.GetString(7);
                    allRows[cid] = (title, preview, steps, ProviderHelpers.ParseIsoOrDefault(modStr), ws, parentId, agentName);
                }
            }
            catch { }
        }

        // Count children per parent
        var childCounts = new Dictionary<string, int>();
        foreach (var kv in allRows)
        {
            if (!string.IsNullOrEmpty(kv.Value.ParentId))
            {
                childCounts[kv.Value.ParentId] = childCounts.GetValueOrDefault(kv.Value.ParentId) + 1;
            }
        }

        var result = new List<ChatSummary>();
        var seen = new HashSet<string>();

        if (Directory.Exists(_brainDir))
        {
            var dirs = Directory.EnumerateDirectories(_brainDir)
                .Select(d => new { Dir = d, Id = Path.GetFileName(d), Transcript = Path.Combine(d, ".system_generated", "logs", "transcript.jsonl") })
                .Where(x => File.Exists(x.Transcript))
                .Select(x =>
                {
                    var hasMeta = allRows.TryGetValue(x.Id, out var meta);
                    var mtime = hasMeta && meta.Mod != default
                        ? meta.Mod
                        : new DateTimeOffset(File.GetLastWriteTimeUtc(x.Transcript), TimeSpan.Zero);
                    return new { x.Id, x.Transcript, HasMeta = hasMeta, Meta = meta, Mod = mtime };
                })
                .OrderByDescending(x => x.Mod);

            foreach (var item in dirs)
            {
                if (item.HasMeta && !string.IsNullOrEmpty(item.Meta.ParentId))
                    continue; // subagent — shown under parent

                seen.Add(item.Id);
                string title = item.HasMeta
                    ? ProviderHelpers.CleanTitle(!string.IsNullOrWhiteSpace(item.Meta.Title) ? item.Meta.Title : item.Meta.Preview, item.Id[..Math.Min(8, item.Id.Length)])
                    : ExtractQuickTitle(item.Transcript, item.Id);

                int steps = item.HasMeta ? item.Meta.Steps : 0;
                result.Add(new ChatSummary
                {
                    Id = item.Id,
                    AppId = Info.Id,
                    Title = title,
                    Workspace = item.HasMeta ? CleanWorkspaceUri(item.Meta.Workspace) : "",
                    LastUpdated = item.Mod,
                    MessageCount = steps,
                    LengthLabel = steps > 0 ? $"{steps} steps" : $"{new FileInfo(item.Transcript).Length / 1024} KB",
                    Status = ProviderHelpers.StatusFromTimestamp(item.Mod),
                    SourcePath = item.Transcript,
                    SubagentCount = childCounts.GetValueOrDefault(item.Id)
                });

                if (result.Count >= maxCount) break;
            }
        }

        return result;
    }

    public ChatDetail LoadChat(ChatSummary summary)
    {
        var (messages, checkpoints, model, referencedSubagentIds) = ParseTranscript(summary.SourcePath);
        if (!string.IsNullOrEmpty(model)) summary.Model = model;
        summary.MessageCount = messages.Count;
        summary.LengthLabel = $"{messages.Count} msgs";

        var subagents = DiscoverSubagents(summary.Id, referencedSubagentIds);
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

        var geminiMd = ProviderHelpers.ReadMarkdownMemoryFile(Path.Combine(ProviderHelpers.UserHome, ".gemini", "GEMINI.md"), Info.Id, "Global", "", defaultIncluded: true);
        if (geminiMd != null) list.Add(geminiMd);

        list.AddRange(ProviderHelpers.ReadMemoryFolder(Path.Combine(_root, "memories"), Info.Id, "Global", "", defaultIncluded: true));

        // Knowledge items (~/.gemini/antigravity/knowledge/<ki>/artifacts/*.md)
        var knowledgeDir = Path.Combine(_root, "knowledge");
        if (Directory.Exists(knowledgeDir))
        {
            try
            {
                foreach (var kiDir in Directory.EnumerateDirectories(knowledgeDir))
                {
                    var kiName = Path.GetFileName(kiDir);
                    var metaPath = Path.Combine(kiDir, "metadata.json");
                    if (File.Exists(metaPath))
                    {
                        try
                        {
                            using var sr = ProviderHelpers.OpenSharedRead(metaPath);
                            using var doc = JsonDocument.Parse(sr.ReadToEnd());
                            var t = ProviderHelpers.GetString(doc.RootElement, "title");
                            if (!string.IsNullOrWhiteSpace(t)) kiName = t;
                        }
                        catch { }
                    }
                    var artDir = Path.Combine(kiDir, "artifacts");
                    if (Directory.Exists(artDir))
                        list.AddRange(ProviderHelpers.ReadMemoryFolder(artDir, Info.Id, "Global", kiName, defaultIncluded: true));
                }
            }
            catch { }
        }

        // Recent brain artifacts across chats (top 20)
        if (Directory.Exists(_brainDir))
        {
            try
            {
                var mdFiles = Directory.EnumerateDirectories(_brainDir)
                    .SelectMany(d => Directory.EnumerateFiles(d, "*.md", SearchOption.TopDirectoryOnly))
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .Take(20);
                foreach (var f in mdFiles)
                {
                    var cid = Path.GetFileName(Path.GetDirectoryName(f) ?? "");
                    var item = ProviderHelpers.ReadMarkdownMemoryFile(f, Info.Id, "Chat", cid[..Math.Min(8, cid.Length)], defaultIncluded: false);
                    if (item != null) list.Add(item);
                }
            }
            catch { }
        }

        return list.OrderByDescending(m => m.LastUpdated).ToList();
    }

    private List<MemoryItem> DiscoverChatMemories(ChatSummary summary)
    {
        var list = new List<MemoryItem>();
        var chatDir = Path.Combine(_brainDir, summary.Id);
        list.AddRange(ProviderHelpers.ReadMemoryFolder(chatDir, Info.Id, "Chat", summary.Workspace, defaultIncluded: true));

        var geminiMd = ProviderHelpers.ReadMarkdownMemoryFile(Path.Combine(ProviderHelpers.UserHome, ".gemini", "GEMINI.md"), Info.Id, "Global", "", defaultIncluded: false);
        if (geminiMd != null) list.Add(geminiMd);

        return list;
    }

    public ChatDetail LoadSubagent(SubagentInfo subagent)
    {
        if (subagent.LoadedDetail != null) return subagent.LoadedDetail;
        var (messages, checkpoints, model, _) = ParseTranscript(subagent.SourcePath);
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

    private List<SubagentInfo> DiscoverSubagents(string parentId, HashSet<string> referencedIds)
    {
        var list = new List<SubagentInfo>();
        var foundIds = new HashSet<string>();

        if (File.Exists(_summaryDb))
        {
            try
            {
                using var conn = ProviderHelpers.OpenReadOnlySqliteSafe(_summaryDb);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT conversation_id, title, preview, step_count, last_modified_time, agent_name
                    FROM conversation_summaries
                    WHERE parent_conversation_id = $pid
                    ORDER BY last_modified_time DESC";
                cmd.Parameters.AddWithValue("$pid", parentId);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var cid = r.IsDBNull(0) ? "" : r.GetString(0);
                    var transcript = Path.Combine(_brainDir, cid, ".system_generated", "logs", "transcript.jsonl");
                    if (!File.Exists(transcript)) continue;
                    foundIds.Add(cid);
                    var title = r.IsDBNull(1) ? "" : r.GetString(1);
                    var preview = r.IsDBNull(2) ? "" : r.GetString(2);
                    var steps = r.IsDBNull(3) ? 0 : r.GetInt32(3);
                    var mod = ProviderHelpers.ParseIsoOrDefault(r.IsDBNull(4) ? "" : r.GetString(4));
                    var agentName = r.IsDBNull(5) ? "" : r.GetString(5);
                    list.Add(new SubagentInfo
                    {
                        Id = cid,
                        AppId = Info.Id,
                        ParentId = parentId,
                        Name = ProviderHelpers.CleanTitle(!string.IsNullOrWhiteSpace(title) ? title : preview, cid[..Math.Min(8, cid.Length)]),
                        Role = agentName,
                        MessageCount = steps,
                        LengthLabel = steps > 0 ? $"{steps} steps" : "",
                        LastUpdated = mod,
                        SourcePath = transcript,
                        Status = ProviderHelpers.StatusFromTimestamp(mod)
                    });
                }
            }
            catch { }
        }

        // Also check any conversationIds mentioned by invoke_subagent / workflow logs
        foreach (var cid in referencedIds)
        {
            if (cid == parentId || foundIds.Contains(cid)) continue;
            var transcript = Path.Combine(_brainDir, cid, ".system_generated", "logs", "transcript.jsonl");
            if (!File.Exists(transcript)) continue;
            var mod = new DateTimeOffset(File.GetLastWriteTimeUtc(transcript), TimeSpan.Zero);
            list.Add(new SubagentInfo
            {
                Id = cid,
                AppId = Info.Id,
                ParentId = parentId,
                Name = ExtractQuickTitle(transcript, cid),
                Role = "subagent",
                LastUpdated = mod,
                SourcePath = transcript,
                Status = ProviderHelpers.StatusFromTimestamp(mod)
            });
        }

        return list;
    }

    private static (List<ChatMessage> Messages, CheckpointState? Checkpoints, string Model, HashSet<string> SubagentIds) ParseTranscript(string path)
    {
        var messages = new List<ChatMessage>();
        CheckpointState? latestCheckpoints = null;
        string lastModel = "";
        var subagentIds = new HashSet<string>();

        if (!File.Exists(path)) return (messages, null, "", subagentIds);

        var guidRx = new Regex(@"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", RegexOptions.IgnoreCase);
        ChatMessage? currentAssistant = null;

        try
        {
            using var sr = ProviderHelpers.OpenSharedRead(path);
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
                    var ts = ProviderHelpers.ParseIsoOrDefault(ProviderHelpers.GetString(root, "created_at"));

                    if (type == "USER_INPUT")
                    {
                        currentAssistant = null;
                        var content = ProviderHelpers.StripKnownTags(ProviderHelpers.GetString(root, "content"));
                        var msg = new ChatMessage
                        {
                            Role = "user",
                            Timestamp = ts != default ? ts : null,
                            Text = content
                        };
                        if (root.TryGetProperty("media", out var mediaEl) && mediaEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var m in mediaEl.EnumerateArray())
                            {
                                var p = ProviderHelpers.GetString(m, "uri");
                                if (string.IsNullOrEmpty(p)) p = ProviderHelpers.GetString(m, "path");
                                if (string.IsNullOrEmpty(p)) p = m.ToString();
                                msg.Media.Add(new MediaItem
                                {
                                    Kind = "image",
                                    Label = Path.GetFileName(p),
                                    Reference = p
                                });
                            }
                        }
                        if (!string.IsNullOrWhiteSpace(msg.Text) || msg.Media.Count > 0)
                            messages.Add(msg);
                    }
                    else if (type == "PLANNER_RESPONSE")
                    {
                        var model = ProviderHelpers.GetString(root, "model");
                        if (!string.IsNullOrEmpty(model)) lastModel = model;

                        var text = ProviderHelpers.GetString(root, "response");
                        if (string.IsNullOrEmpty(text)) text = ProviderHelpers.GetString(root, "content");
                        var thinking = ProviderHelpers.GetString(root, "thinking");

                        var tools = new List<ToolCallInfo>();
                        if (root.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var tc in tcs.EnumerateArray())
                            {
                                var name = ProviderHelpers.GetString(tc, "name");
                                tc.TryGetProperty("args", out var argsEl);

                                var cp = ProviderHelpers.TryExtractCheckpointsFromTool(name, argsEl);
                                if (cp != null) latestCheckpoints = cp;

                                tools.Add(new ToolCallInfo
                                {
                                    Name = name,
                                    Summary = ProviderHelpers.FormatToolSummary(name, argsEl),
                                    Arguments = argsEl.ValueKind != JsonValueKind.Undefined ? ProviderHelpers.Truncate(argsEl.ToString(), 1200) : ""
                                });
                            }
                        }

                        // Group consecutive tool-only planner steps into the active assistant turn,
                        // start a new assistant message when there is user-facing text or none active
                        if (currentAssistant == null || (!string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(currentAssistant.Text)))
                        {
                            currentAssistant = new ChatMessage
                            {
                                Role = "assistant",
                                Timestamp = ts != default ? ts : null,
                                Text = text.Trim(),
                                Thinking = thinking.Trim()
                            };
                            currentAssistant.ToolCalls.AddRange(tools);
                            if (!string.IsNullOrWhiteSpace(currentAssistant.Text) || currentAssistant.ToolCalls.Count > 0 || !string.IsNullOrWhiteSpace(currentAssistant.Thinking))
                                messages.Add(currentAssistant);
                        }
                        else
                        {
                            if (!string.IsNullOrWhiteSpace(text))
                                currentAssistant.Text = string.IsNullOrWhiteSpace(currentAssistant.Text)
                                    ? text.Trim()
                                    : currentAssistant.Text + "\n\n" + text.Trim();
                            if (!string.IsNullOrWhiteSpace(thinking))
                                currentAssistant.Thinking = string.IsNullOrWhiteSpace(currentAssistant.Thinking)
                                    ? thinking.Trim()
                                    : currentAssistant.Thinking + "\n\n" + thinking.Trim();
                            currentAssistant.ToolCalls.AddRange(tools);
                            if (ts != default) currentAssistant.Timestamp = ts;
                        }
                    }
                    else if (type == "GENERIC")
                    {
                        var content = ProviderHelpers.GetString(root, "content");
                        if (!string.IsNullOrEmpty(content))
                        {
                            if (content.Contains("conversationId", StringComparison.OrdinalIgnoreCase) || content.Contains("subagent", StringComparison.OrdinalIgnoreCase))
                            {
                                foreach (Match m in guidRx.Matches(content))
                                    subagentIds.Add(m.Value);
                            }

                            if (currentAssistant != null && currentAssistant.ToolCalls.Count > 0)
                            {
                                var target = currentAssistant.ToolCalls.LastOrDefault(t => string.IsNullOrEmpty(t.Output))
                                    ?? currentAssistant.ToolCalls[^1];
                                target.Output = ProviderHelpers.Truncate(content.Trim(), 2000);
                            }
                        }
                    }
                }
            }
        }
        catch { }

        ProviderHelpers.ReindexMessages(messages);
        return (messages, latestCheckpoints, lastModel, subagentIds);
    }

    private static string ExtractQuickTitle(string transcriptPath, string fallbackId)
    {
        try
        {
            using var sr = ProviderHelpers.OpenSharedRead(transcriptPath);
            for (int i = 0; i < 15; i++)
            {
                var line = sr.ReadLine();
                if (line == null) break;
                if (!line.Contains("USER_INPUT")) continue;
                using var doc = JsonDocument.Parse(line);
                if (ProviderHelpers.GetString(doc.RootElement, "type") == "USER_INPUT")
                {
                    return ProviderHelpers.CleanTitle(ProviderHelpers.GetString(doc.RootElement, "content"), fallbackId[..Math.Min(8, fallbackId.Length)]);
                }
            }
        }
        catch { }
        return fallbackId[..Math.Min(8, fallbackId.Length)];
    }

    private static string CleanWorkspaceUri(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        try
        {
            using var d = JsonDocument.Parse(raw);
            if (d.RootElement.ValueKind == JsonValueKind.Array && d.RootElement.GetArrayLength() > 0)
            {
                var u = d.RootElement[0].GetString() ?? "";
                u = Uri.UnescapeDataString(u).Replace("file:///", "");
                return Path.GetFileName(u.TrimEnd('/', '\\'));
            }
        }
        catch { }
        return "";
    }
}
