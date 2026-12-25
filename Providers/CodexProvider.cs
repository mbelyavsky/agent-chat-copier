using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ChatCopier.Models;

namespace ChatCopier.Providers;

public sealed class CodexProvider : IChatProvider
{
    private readonly string _codexDir = Path.Combine(ProviderHelpers.UserHome, ".codex");
    private readonly string _stateDb;
    private readonly string _historyDb;
    private readonly string _sessionsDir;

    public AppSourceInfo Info { get; }

    public CodexProvider()
    {
        _stateDb = Path.Combine(_codexDir, "state_5.sqlite");
        _historyDb = Path.Combine(_codexDir, "thread_history_1.sqlite");
        _sessionsDir = Path.Combine(_codexDir, "sessions");
        Info = new AppSourceInfo
        {
            Id = "codex",
            Name = "Codex",
            IconData = "M4,7 L15,7 M8,12 L20,12 M5,17 L16,17",
            IsAvailable = File.Exists(_stateDb) || Directory.Exists(_sessionsDir)
        };
    }

    public List<ChatSummary> ListChats(int maxCount = 80)
    {
        var result = new List<ChatSummary>();
        var seen = new HashSet<string>();

        if (File.Exists(_stateDb))
        {
            try
            {
                using var conn = ProviderHelpers.OpenReadOnlySqliteSafe(_stateDb);
                var childToParent = new Dictionary<string, string>();
                var childCount = new Dictionary<string, int>();
                try
                {
                    using var ecmd = conn.CreateCommand();
                    ecmd.CommandText = "SELECT parent_thread_id, child_thread_id FROM thread_spawn_edges";
                    using var er = ecmd.ExecuteReader();
                    while (er.Read())
                    {
                        var p = er.IsDBNull(0) ? "" : er.GetString(0);
                        var c = er.IsDBNull(1) ? "" : er.GetString(1);
                        if (!string.IsNullOrEmpty(p) && !string.IsNullOrEmpty(c))
                        {
                            childToParent[c] = p;
                            childCount[p] = childCount.GetValueOrDefault(p) + 1;
                        }
                    }
                }
                catch { }

                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT id, title, first_user_message, cwd, model, updated_at, rollout_path, attached_thread_parent_id
                    FROM threads
                    ORDER BY COALESCE(updated_at_ms, updated_at * 1000) DESC
                    LIMIT $lim";
                cmd.Parameters.AddWithValue("$lim", maxCount + 40);

                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var id = r.IsDBNull(0) ? "" : r.GetString(0);
                    var attachedParent = r.IsDBNull(7) ? "" : r.GetString(7);
                    if (childToParent.ContainsKey(id) || !string.IsNullOrEmpty(attachedParent))
                        continue; // subagent thread

                    var title = r.IsDBNull(1) ? "" : r.GetString(1);
                    var firstMsg = r.IsDBNull(2) ? "" : r.GetString(2);
                    var cwd = r.IsDBNull(3) ? "" : r.GetString(3).Replace(@"\\?\", "");
                    var model = r.IsDBNull(4) ? "" : r.GetString(4);
                    var updated = ProviderHelpers.FromUnixAuto(r.IsDBNull(5) ? 0 : r.GetInt64(5));
                    var rollout = r.IsDBNull(6) ? "" : r.GetString(6);

                    seen.Add(id);
                    result.Add(new ChatSummary
                    {
                        Id = id,
                        AppId = Info.Id,
                        Title = ProviderHelpers.CleanTitle(!string.IsNullOrWhiteSpace(title) ? title : firstMsg, id[..Math.Min(8, id.Length)]),
                        Workspace = string.IsNullOrEmpty(cwd) ? "" : Path.GetFileName(cwd.TrimEnd('\\', '/')),
                        Model = model,
                        LastUpdated = updated,
                        LengthLabel = updated != default ? updated.LocalDateTime.ToString("MMM d") : "",
                        Status = ProviderHelpers.StatusFromTimestamp(updated),
                        SourcePath = rollout,
                        SubagentCount = childCount.GetValueOrDefault(id)
                    });

                    if (result.Count >= maxCount) break;
                }
            }
            catch { }
        }

        // Also pick up any rollout jsonl files not already in state_5.sqlite
        if (Directory.Exists(_sessionsDir) && result.Count < maxCount)
        {
            foreach (var file in Directory.EnumerateFiles(_sessionsDir, "*.jsonl", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (seen.Any(id => name.Contains(id, StringComparison.OrdinalIgnoreCase))) continue;
                var fi = new FileInfo(file);
                var mod = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero);
                result.Add(new ChatSummary
                {
                    Id = name,
                    AppId = Info.Id,
                    Title = ProviderHelpers.CleanTitle(name),
                    LastUpdated = mod,
                    LengthLabel = $"{Math.Max(1, fi.Length / 1024)} KB",
                    Status = ProviderHelpers.StatusFromTimestamp(mod),
                    SourcePath = file
                });
                if (result.Count >= maxCount) break;
            }
        }

        return result;
    }

    public ChatDetail LoadChat(ChatSummary summary)
    {
        var (messages, checkpoints, spawnedSubIds) = LoadThreadMessages(summary.Id, summary.SourcePath);
        summary.MessageCount = messages.Count;
        summary.LengthLabel = $"{messages.Count} msgs";

        var subagents = DiscoverSubagents(summary.Id, spawnedSubIds);
        summary.SubagentCount = subagents.Count;
        var memories = DiscoverChatMemories(summary.Id);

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
        LoadCodexSqliteMemories(null, list, defaultIncluded: true);

        var agentsMd = ProviderHelpers.ReadMarkdownMemoryFile(Path.Combine(_codexDir, "AGENTS.md"), Info.Id, "Global", "", defaultIncluded: true);
        if (agentsMd != null) list.Add(agentsMd);

        list.AddRange(ProviderHelpers.ReadMemoryFolder(Path.Combine(_codexDir, "memories"), Info.Id, "Global", "", defaultIncluded: true));
        list.AddRange(ProviderHelpers.ReadMemoryFolder(Path.Combine(_codexDir, "rules"), Info.Id, "Global", "rules", defaultIncluded: true, searchPattern: "*.rules"));

        return list.OrderByDescending(m => m.LastUpdated).ToList();
    }

    private List<MemoryItem> DiscoverChatMemories(string threadId)
    {
        var list = new List<MemoryItem>();
        LoadCodexSqliteMemories(threadId, list, defaultIncluded: true);

        var goalsDb = Path.Combine(_codexDir, "goals_1.sqlite");
        if (File.Exists(goalsDb))
        {
            try
            {
                using var conn = ProviderHelpers.OpenReadOnlySqliteSafe(goalsDb);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT goal_id, objective, status, updated_at_ms FROM thread_goals WHERE thread_id = $tid";
                cmd.Parameters.AddWithValue("$tid", threadId);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var gid = r.IsDBNull(0) ? "" : r.GetString(0);
                    var obj = r.IsDBNull(1) ? "" : r.GetString(1);
                    var st = r.IsDBNull(2) ? "" : r.GetString(2);
                    var upd = ProviderHelpers.FromUnixAuto(r.IsDBNull(3) ? 0 : r.GetInt64(3));
                    if (!string.IsNullOrWhiteSpace(obj))
                    {
                        list.Add(new MemoryItem
                        {
                            Id = $"codex:goal:{gid}",
                            AppId = Info.Id,
                            Title = $"Goal ({st})",
                            Scope = "Chat",
                            Content = obj,
                            LastUpdated = upd,
                            IsIncluded = true
                        });
                    }
                }
            }
            catch { }
        }

        return list;
    }

    private void LoadCodexSqliteMemories(string? threadId, List<MemoryItem> target, bool defaultIncluded)
    {
        var memDb = Path.Combine(_codexDir, "memories_1.sqlite");
        if (!File.Exists(memDb)) return;
        try
        {
            using var conn = ProviderHelpers.OpenReadOnlySqliteSafe(memDb);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = string.IsNullOrEmpty(threadId)
                ? "SELECT thread_id, rollout_slug, raw_memory, rollout_summary, generated_at FROM stage1_outputs ORDER BY generated_at DESC LIMIT 60"
                : "SELECT thread_id, rollout_slug, raw_memory, rollout_summary, generated_at FROM stage1_outputs WHERE thread_id = $tid ORDER BY generated_at DESC";
            if (!string.IsNullOrEmpty(threadId))
                cmd.Parameters.AddWithValue("$tid", threadId);

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var tid = r.IsDBNull(0) ? "" : r.GetString(0);
                var slug = r.IsDBNull(1) ? "" : r.GetString(1);
                var raw = r.IsDBNull(2) ? "" : r.GetString(2);
                var sum = r.IsDBNull(3) ? "" : r.GetString(3);
                var gen = ProviderHelpers.FromUnixAuto(r.IsDBNull(4) ? 0 : r.GetInt64(4));
                var body = !string.IsNullOrWhiteSpace(raw) ? raw : sum;
                if (string.IsNullOrWhiteSpace(body)) continue;

                target.Add(new MemoryItem
                {
                    Id = $"codex:mem:{tid}:{slug}",
                    AppId = Info.Id,
                    Title = ProviderHelpers.CleanTitle(!string.IsNullOrWhiteSpace(slug) ? slug : body, $"Codex memory {tid[..Math.Min(6, tid.Length)]}"),
                    Scope = string.IsNullOrEmpty(threadId) ? "Global" : "Chat",
                    Content = body,
                    LastUpdated = gen,
                    IsIncluded = defaultIncluded
                });
            }
        }
        catch { }
    }

    public ChatDetail LoadSubagent(SubagentInfo subagent)
    {
        if (subagent.LoadedDetail != null) return subagent.LoadedDetail;
        var (messages, checkpoints, _) = LoadThreadMessages(subagent.Id, subagent.SourcePath);
        subagent.MessageCount = messages.Count;
        subagent.LengthLabel = $"{messages.Count} msgs";
        var detail = new ChatDetail
        {
            Summary = new ChatSummary
            {
                Id = subagent.Id,
                AppId = Info.Id,
                Title = subagent.DisplayTitle,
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

    private List<SubagentInfo> DiscoverSubagents(string parentId, HashSet<string> spawnedSubIds)
    {
        var list = new List<SubagentInfo>();
        if (!File.Exists(_stateDb)) return list;

        try
        {
            using var conn = ProviderHelpers.OpenReadOnlySqliteSafe(_stateDb);
            var ids = new HashSet<string>(spawnedSubIds);

            using (var ecmd = conn.CreateCommand())
            {
                ecmd.CommandText = "SELECT child_thread_id FROM thread_spawn_edges WHERE parent_thread_id = $pid";
                ecmd.Parameters.AddWithValue("$pid", parentId);
                using var r = ecmd.ExecuteReader();
                while (r.Read())
                {
                    if (!r.IsDBNull(0)) ids.Add(r.GetString(0));
                }
            }

            foreach (var cid in ids)
            {
                using var tcmd = conn.CreateCommand();
                tcmd.CommandText = "SELECT title, first_user_message, agent_nickname, agent_role, updated_at, rollout_path FROM threads WHERE id = $id";
                tcmd.Parameters.AddWithValue("$id", cid);
                using var tr = tcmd.ExecuteReader();
                if (tr.Read())
                {
                    var title = tr.IsDBNull(0) ? "" : tr.GetString(0);
                    var firstMsg = tr.IsDBNull(1) ? "" : tr.GetString(1);
                    var nick = tr.IsDBNull(2) ? "" : tr.GetString(2);
                    var role = tr.IsDBNull(3) ? "" : tr.GetString(3);
                    var upd = ProviderHelpers.FromUnixAuto(tr.IsDBNull(4) ? 0 : tr.GetInt64(4));
                    var rp = tr.IsDBNull(5) ? "" : tr.GetString(5);

                    list.Add(new SubagentInfo
                    {
                        Id = cid,
                        AppId = Info.Id,
                        ParentId = parentId,
                        Name = ProviderHelpers.CleanTitle(!string.IsNullOrWhiteSpace(title) ? title : (!string.IsNullOrWhiteSpace(nick) ? nick : firstMsg), cid[..Math.Min(8, cid.Length)]),
                        Role = !string.IsNullOrWhiteSpace(role) ? role : "subagent",
                        LastUpdated = upd,
                        SourcePath = rp,
                        Status = ProviderHelpers.StatusFromTimestamp(upd)
                    });
                }
            }
        }
        catch { }

        return list;
    }

    private (List<ChatMessage> Messages, CheckpointState? Checkpoints, HashSet<string> SubIds) LoadThreadMessages(string threadId, string rolloutPath)
    {
        var messages = new List<ChatMessage>();
        CheckpointState? checkpoints = null;
        var subIds = new HashSet<string>();

        if (File.Exists(_historyDb))
        {
            try
            {
                using var conn = ProviderHelpers.OpenReadOnlySqliteSafe(_historyDb);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT item_type, item_json, created_at_ms
                    FROM thread_items
                    WHERE thread_id = $tid
                    ORDER BY rollout_ordinal ASC";
                cmd.Parameters.AddWithValue("$tid", threadId);

                ChatMessage? currentAssistant = null;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var itype = r.IsDBNull(0) ? "" : r.GetString(0);
                    var ijson = r.IsDBNull(1) ? "" : r.GetString(1);
                    var ts = ProviderHelpers.FromUnixAuto(r.IsDBNull(2) ? 0 : r.GetInt64(2));
                    if (string.IsNullOrEmpty(ijson)) continue;

                    try
                    {
                        using var doc = JsonDocument.Parse(ijson);
                        var root = doc.RootElement;

                        if (itype == "userMessage")
                        {
                            currentAssistant = null;
                            var sb = new StringBuilder();
                            var media = new List<MediaItem>();
                            if (root.TryGetProperty("content", out var arr) && arr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var c in arr.EnumerateArray())
                                {
                                    var ct = ProviderHelpers.GetString(c, "type");
                                    if (ct is "text" or "input_text")
                                    {
                                        if (sb.Length > 0) sb.AppendLine();
                                        sb.Append(ProviderHelpers.GetString(c, "text"));
                                    }
                                    else if (ct.Contains("image", StringComparison.OrdinalIgnoreCase))
                                    {
                                        media.Add(new MediaItem { Kind = "image", Label = "Image", Reference = ProviderHelpers.GetString(c, "path") });
                                    }
                                }
                            }
                            messages.Add(new ChatMessage
                            {
                                Role = "user",
                                Timestamp = ts != default ? ts : null,
                                Text = sb.ToString().Trim(),
                                Media = media
                            });
                        }
                        else
                        {
                            if (currentAssistant == null)
                            {
                                currentAssistant = new ChatMessage { Role = "assistant", Timestamp = ts != default ? ts : null };
                                messages.Add(currentAssistant);
                            }

                            if (itype == "agentMessage")
                            {
                                var txt = ProviderHelpers.GetString(root, "text").Trim();
                                if (!string.IsNullOrEmpty(txt))
                                    currentAssistant.Text = string.IsNullOrEmpty(currentAssistant.Text) ? txt : currentAssistant.Text + "\n\n" + txt;
                            }
                            else if (itype == "reasoning")
                            {
                                var sb = new StringBuilder();
                                foreach (var k in new[] { "summary", "content" })
                                {
                                    if (root.TryGetProperty(k, out var arr) && arr.ValueKind == JsonValueKind.Array)
                                    {
                                        foreach (var el in arr.EnumerateArray())
                                        {
                                            var t = el.ValueKind == JsonValueKind.String ? el.GetString() : ProviderHelpers.GetString(el, "text");
                                            if (!string.IsNullOrWhiteSpace(t)) sb.AppendLine(t);
                                        }
                                    }
                                }
                                var th = sb.ToString().Trim();
                                if (!string.IsNullOrEmpty(th))
                                    currentAssistant.Thinking = string.IsNullOrEmpty(currentAssistant.Thinking) ? th : currentAssistant.Thinking + "\n\n" + th;
                            }
                            else if (itype == "commandExecution")
                            {
                                var command = ProviderHelpers.GetString(root, "command");
                                var output = ProviderHelpers.GetString(root, "aggregatedOutput");
                                if (string.IsNullOrEmpty(output)) output = ProviderHelpers.GetString(root, "output");
                                currentAssistant.ToolCalls.Add(new ToolCallInfo
                                {
                                    Name = "shell",
                                    Summary = $"shell: {ProviderHelpers.OneLine(command, 95)}",
                                    Arguments = ProviderHelpers.Truncate(command, 800),
                                    Output = ProviderHelpers.Truncate(output, 1600)
                                });
                            }
                            else if (itype == "fileChange")
                            {
                                if (root.TryGetProperty("changes", out var chs) && chs.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var ch in chs.EnumerateArray())
                                    {
                                        var fp = ProviderHelpers.GetString(ch, "path");
                                        var diff = ProviderHelpers.GetString(ch, "diff");
                                        currentAssistant.ToolCalls.Add(new ToolCallInfo
                                        {
                                            Name = "file_change",
                                            FilePath = fp,
                                            Summary = $"edit: {Path.GetFileName(fp)}",
                                            Output = ProviderHelpers.Truncate(diff, 1600)
                                        });
                                    }
                                }
                            }
                            else if (itype == "mcpToolCall")
                            {
                                var toolName = $"{ProviderHelpers.GetString(root, "server")}.{ProviderHelpers.GetString(root, "tool")}".Trim('.');
                                root.TryGetProperty("arguments", out var argsEl);
                                var cp = ProviderHelpers.TryExtractCheckpointsFromTool(toolName, argsEl);
                                if (cp != null) checkpoints = cp;
                                currentAssistant.ToolCalls.Add(new ToolCallInfo
                                {
                                    Name = toolName,
                                    Summary = ProviderHelpers.FormatToolSummary(toolName, argsEl),
                                    Arguments = argsEl.ValueKind != JsonValueKind.Undefined ? ProviderHelpers.Truncate(argsEl.ToString(), 1000) : "",
                                    Output = ProviderHelpers.Truncate(ProviderHelpers.GetString(root, "result"), 1500)
                                });
                            }
                            else if (itype == "subAgentActivity")
                            {
                                var subTid = ProviderHelpers.GetString(root, "agentThreadId");
                                if (!string.IsNullOrEmpty(subTid)) subIds.Add(subTid);
                                var ap = ProviderHelpers.GetString(root, "agentPath");
                                currentAssistant.ToolCalls.Add(new ToolCallInfo
                                {
                                    Name = "subagent",
                                    Summary = $"subagent ({ProviderHelpers.GetString(root, "kind")}): {ap}"
                                });
                            }
                            else if (itype == "webSearch")
                            {
                                var q = ProviderHelpers.GetString(root, "query");
                                currentAssistant.ToolCalls.Add(new ToolCallInfo
                                {
                                    Name = "web_search",
                                    Summary = $"web_search: {ProviderHelpers.OneLine(q, 90)}"
                                });
                            }
                            else if (itype is "imageView" or "imageGeneration")
                            {
                                var p = ProviderHelpers.GetString(root, "path");
                                currentAssistant.Media.Add(new MediaItem { Kind = "image", Label = string.IsNullOrEmpty(p) ? itype : Path.GetFileName(p), Reference = p });
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        // Fallback to rollout JSONL if SQLite had no rows
        if (messages.Count == 0 && !string.IsNullOrEmpty(rolloutPath) && File.Exists(rolloutPath))
        {
            ParseRolloutJsonl(rolloutPath, messages, ref checkpoints);
        }

        // Remove empty trailing/placeholder assistant messages
        messages.RemoveAll(m => string.IsNullOrWhiteSpace(m.Text) && m.ToolCalls.Count == 0 && string.IsNullOrWhiteSpace(m.Thinking) && m.Media.Count == 0);
        ProviderHelpers.ReindexMessages(messages);
        return (messages, checkpoints, subIds);
    }

    private static void ParseRolloutJsonl(string path, List<ChatMessage> messages, ref CheckpointState? checkpoints)
    {
        try
        {
            using var sr = ProviderHelpers.OpenSharedRead(path);
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                if (!line.Contains("response_item")) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var r = doc.RootElement;
                    if (ProviderHelpers.GetString(r, "type") != "response_item") continue;
                    if (!r.TryGetProperty("payload", out var payload)) continue;
                    var ptype = ProviderHelpers.GetString(payload, "type");
                    var ts = ProviderHelpers.ParseIsoOrDefault(ProviderHelpers.GetString(r, "timestamp"));

                    if (ptype == "message")
                    {
                        var role = ProviderHelpers.GetString(payload, "role");
                        if (role is not ("user" or "assistant")) continue;
                        var sb = new StringBuilder();
                        if (payload.TryGetProperty("content", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var b in arr.EnumerateArray())
                            {
                                var t = ProviderHelpers.GetString(b, "text");
                                if (!string.IsNullOrWhiteSpace(t))
                                {
                                    if (sb.Length > 0) sb.AppendLine();
                                    sb.Append(t);
                                }
                            }
                        }
                        if (sb.Length > 0)
                            messages.Add(new ChatMessage { Role = role, Timestamp = ts != default ? ts : null, Text = sb.ToString().Trim() });
                    }
                    else if (ptype == "function_call")
                    {
                        var name = ProviderHelpers.GetString(payload, "name");
                        payload.TryGetProperty("arguments", out var argsEl);
                        var cp = ProviderHelpers.TryExtractCheckpointsFromTool(name, argsEl);
                        if (cp != null) checkpoints = cp;
                    }
                }
                catch { }
            }
        }
        catch { }
    }
}
