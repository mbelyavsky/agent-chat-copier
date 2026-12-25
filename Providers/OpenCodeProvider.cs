using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ChatCopier.Models;

namespace ChatCopier.Providers;

public sealed class OpenCodeProvider : IChatProvider
{
    private readonly string _dbPath = Path.Combine(ProviderHelpers.UserHome, ".local", "share", "opencode", "opencode.db");

    public AppSourceInfo Info { get; }

    public OpenCodeProvider()
    {
        Info = new AppSourceInfo
        {
            Id = "opencode",
            Name = "opencode",
            IconData = "M12,5 A7,7 0 1,1 11.99,5 Z",
            IsAvailable = File.Exists(_dbPath)
        };
    }

    public List<ChatSummary> ListChats(int maxCount = 80)
    {
        var result = new List<ChatSummary>();
        if (!File.Exists(_dbPath)) return result;

        try
        {
            using var conn = ProviderHelpers.OpenReadOnlySqliteSafe(_dbPath);

            var msgCounts = new Dictionary<string, int>();
            using (var mc = conn.CreateCommand())
            {
                mc.CommandText = "SELECT session_id, COUNT(*) FROM message GROUP BY session_id";
                using var r = mc.ExecuteReader();
                while (r.Read())
                {
                    if (!r.IsDBNull(0)) msgCounts[r.GetString(0)] = r.GetInt32(1);
                }
            }

            var subCounts = new Dictionary<string, int>();
            using (var sc = conn.CreateCommand())
            {
                sc.CommandText = "SELECT parent_id, COUNT(*) FROM session WHERE parent_id IS NOT NULL AND parent_id != '' GROUP BY parent_id";
                using var r = sc.ExecuteReader();
                while (r.Read())
                {
                    if (!r.IsDBNull(0)) subCounts[r.GetString(0)] = r.GetInt32(1);
                }
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT id, title, directory, model, time_updated, time_created
                FROM session
                WHERE parent_id IS NULL OR parent_id = ''
                ORDER BY COALESCE(time_updated, time_created) DESC
                LIMIT $lim";
            cmd.Parameters.AddWithValue("$lim", maxCount);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.IsDBNull(0) ? "" : reader.GetString(0);
                var title = reader.IsDBNull(1) ? "" : reader.GetString(1);
                var dir = reader.IsDBNull(2) ? "" : reader.GetString(2);
                var model = reader.IsDBNull(3) ? "" : reader.GetString(3);
                long upd = reader.IsDBNull(4) ? (reader.IsDBNull(5) ? 0 : reader.GetInt64(5)) : reader.GetInt64(4);
                var dt = ProviderHelpers.FromUnixAuto(upd);
                int count = msgCounts.GetValueOrDefault(id);

                result.Add(new ChatSummary
                {
                    Id = id,
                    AppId = Info.Id,
                    Title = ProviderHelpers.CleanTitle(title, id),
                    Workspace = string.IsNullOrEmpty(dir) ? "" : Path.GetFileName(dir.TrimEnd('/', '\\')),
                    Model = model,
                    LastUpdated = dt,
                    MessageCount = count,
                    LengthLabel = $"{count} msgs",
                    Status = ProviderHelpers.StatusFromTimestamp(dt),
                    SourcePath = _dbPath,
                    SubagentCount = subCounts.GetValueOrDefault(id)
                });
            }
        }
        catch { }

        return result;
    }

    public ChatDetail LoadChat(ChatSummary summary)
    {
        var (messages, checkpoints, subagents) = LoadSession(summary.Id, includeSubagents: true);
        summary.MessageCount = messages.Count;
        summary.LengthLabel = $"{messages.Count} msgs";
        summary.SubagentCount = subagents.Count;
        var memories = LoadInstructionMemories(summary.Id);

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
        var list = LoadInstructionMemories(null);
        var cfgDir = Path.Combine(ProviderHelpers.UserHome, ".config", "opencode");
        list.AddRange(ProviderHelpers.ReadMemoryFolder(cfgDir, Info.Id, "Global", "", defaultIncluded: true));
        list.AddRange(ProviderHelpers.ReadMemoryFolder(Path.Combine(cfgDir, "memories"), Info.Id, "Global", "", defaultIncluded: true));
        return list.OrderByDescending(m => m.LastUpdated).ToList();
    }

    private List<MemoryItem> LoadInstructionMemories(string? sessionId)
    {
        var list = new List<MemoryItem>();
        if (!File.Exists(_dbPath)) return list;
        try
        {
            using var conn = ProviderHelpers.OpenReadOnlySqliteSafe(_dbPath);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = string.IsNullOrEmpty(sessionId)
                ? "SELECT session_id, key, value, time_updated FROM instruction_entry WHERE removed = 0 ORDER BY time_updated DESC LIMIT 60"
                : "SELECT session_id, key, value, time_updated FROM instruction_entry WHERE session_id = $sid AND removed = 0 ORDER BY time_updated DESC";
            if (!string.IsNullOrEmpty(sessionId))
                cmd.Parameters.AddWithValue("$sid", sessionId);

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var sid = r.IsDBNull(0) ? "" : r.GetString(0);
                var key = r.IsDBNull(1) ? "" : r.GetString(1);
                var val = r.IsDBNull(2) ? "" : r.GetString(2);
                var upd = ProviderHelpers.FromUnixAuto(r.IsDBNull(3) ? 0 : r.GetInt64(3));
                if (string.IsNullOrWhiteSpace(val)) continue;
                list.Add(new MemoryItem
                {
                    Id = $"opencode:instr:{sid}:{key}",
                    AppId = Info.Id,
                    Title = ProviderHelpers.CleanTitle(key, "Instruction"),
                    Scope = string.IsNullOrEmpty(sessionId) ? "Global" : "Chat",
                    Content = val,
                    LastUpdated = upd,
                    IsIncluded = true
                });
            }
        }
        catch { }
        return list;
    }

    public ChatDetail LoadSubagent(SubagentInfo subagent)
    {
        if (subagent.LoadedDetail != null) return subagent.LoadedDetail;
        var (messages, checkpoints, _) = LoadSession(subagent.Id, includeSubagents: false);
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
                SourcePath = _dbPath
            },
            Messages = messages,
            Checkpoints = checkpoints
        };
        subagent.LoadedDetail = detail;
        return detail;
    }

    private (List<ChatMessage> Messages, CheckpointState? Checkpoints, List<SubagentInfo> Subagents) LoadSession(string sessionId, bool includeSubagents)
    {
        var messages = new List<ChatMessage>();
        CheckpointState? checkpoints = null;
        var subagents = new List<SubagentInfo>();

        if (!File.Exists(_dbPath)) return (messages, null, subagents);

        try
        {
            using var conn = ProviderHelpers.OpenReadOnlySqliteSafe(_dbPath);

            // 1. Load todos table
            try
            {
                using var tcmd = conn.CreateCommand();
                tcmd.CommandText = "SELECT content, status FROM todo WHERE session_id = $sid ORDER BY position ASC";
                tcmd.Parameters.AddWithValue("$sid", sessionId);
                var cp = new CheckpointState();
                using var tr = tcmd.ExecuteReader();
                while (tr.Read())
                {
                    var content = tr.IsDBNull(0) ? "" : tr.GetString(0);
                    var status = tr.IsDBNull(1) ? "pending" : tr.GetString(1);
                    if (!string.IsNullOrWhiteSpace(content))
                        cp.Items.Add(new CheckpointItem { Title = content, Status = status });
                }
                if (cp.HasItems) checkpoints = cp;
            }
            catch { }

            // 2. Load messages
            var msgMap = new Dictionary<string, ChatMessage>();
            using (var mcmd = conn.CreateCommand())
            {
                mcmd.CommandText = "SELECT id, time_created, data FROM message WHERE session_id = $sid ORDER BY time_created ASC, id ASC";
                mcmd.Parameters.AddWithValue("$sid", sessionId);
                using var mr = mcmd.ExecuteReader();
                while (mr.Read())
                {
                    var mid = mr.IsDBNull(0) ? "" : mr.GetString(0);
                    var ts = ProviderHelpers.FromUnixAuto(mr.IsDBNull(1) ? 0 : mr.GetInt64(1));
                    var data = mr.IsDBNull(2) ? "" : mr.GetString(2);
                    string role = "assistant";
                    if (!string.IsNullOrEmpty(data))
                    {
                        try
                        {
                            using var d = JsonDocument.Parse(data);
                            var r = ProviderHelpers.GetString(d.RootElement, "role");
                            if (!string.IsNullOrEmpty(r)) role = r;
                        }
                        catch { }
                    }

                    var msg = new ChatMessage
                    {
                        Id = mid,
                        Role = role,
                        Timestamp = ts != default ? ts : null
                    };
                    msgMap[mid] = msg;
                    messages.Add(msg);
                }
            }

            // 3. Load parts
            using (var pcmd = conn.CreateCommand())
            {
                pcmd.CommandText = "SELECT message_id, data FROM part WHERE session_id = $sid ORDER BY time_created ASC, id ASC";
                pcmd.Parameters.AddWithValue("$sid", sessionId);
                using var pr = pcmd.ExecuteReader();
                while (pr.Read())
                {
                    var mid = pr.IsDBNull(0) ? "" : pr.GetString(0);
                    var pdata = pr.IsDBNull(1) ? "" : pr.GetString(1);
                    if (!msgMap.TryGetValue(mid, out var msg) || string.IsNullOrEmpty(pdata)) continue;

                    try
                    {
                        using var doc = JsonDocument.Parse(pdata);
                        var root = doc.RootElement;
                        var ptype = ProviderHelpers.GetString(root, "type");

                        if (ptype == "text")
                        {
                            var txt = ProviderHelpers.GetString(root, "text").Trim();
                            if (!string.IsNullOrEmpty(txt))
                                msg.Text = string.IsNullOrEmpty(msg.Text) ? txt : msg.Text + "\n\n" + txt;
                        }
                        else if (ptype == "reasoning")
                        {
                            var th = ProviderHelpers.GetString(root, "text").Trim();
                            if (!string.IsNullOrEmpty(th))
                                msg.Thinking = string.IsNullOrEmpty(msg.Thinking) ? th : msg.Thinking + "\n\n" + th;
                        }
                        else if (ptype == "tool")
                        {
                            var tname = ProviderHelpers.GetString(root, "tool");
                            JsonElement inputEl = default;
                            string output = "";
                            if (root.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.Object)
                            {
                                st.TryGetProperty("input", out inputEl);
                                output = ProviderHelpers.GetString(st, "output");
                                if (string.IsNullOrEmpty(output)) output = ProviderHelpers.GetString(st, "error");
                            }
                            var cp = ProviderHelpers.TryExtractCheckpointsFromTool(tname, inputEl);
                            if (cp != null) checkpoints = cp;

                            msg.ToolCalls.Add(new ToolCallInfo
                            {
                                Name = tname,
                                Summary = ProviderHelpers.FormatToolSummary(tname, inputEl),
                                Arguments = inputEl.ValueKind != JsonValueKind.Undefined ? ProviderHelpers.Truncate(inputEl.ToString(), 1200) : "",
                                Output = ProviderHelpers.Truncate(output, 1800)
                            });
                        }
                        else if (ptype is "file" or "image")
                        {
                            var fn = ProviderHelpers.GetString(root, "filename");
                            var url = ProviderHelpers.GetString(root, "url");
                            msg.Media.Add(new MediaItem { Kind = ptype, Label = string.IsNullOrEmpty(fn) ? ptype : fn, Reference = url });
                        }
                    }
                    catch { }
                }
            }

            messages.RemoveAll(m => string.IsNullOrWhiteSpace(m.Text) && m.ToolCalls.Count == 0 && string.IsNullOrWhiteSpace(m.Thinking) && m.Media.Count == 0);

            // 4. Child subagent sessions
            if (includeSubagents)
            {
                using var scmd = conn.CreateCommand();
                scmd.CommandText = @"
                    SELECT s.id, s.title, s.agent, s.time_updated, (SELECT COUNT(*) FROM message m WHERE m.session_id = s.id)
                    FROM session s
                    WHERE s.parent_id = $pid
                    ORDER BY s.time_updated DESC";
                scmd.Parameters.AddWithValue("$pid", sessionId);
                using var sr = scmd.ExecuteReader();
                while (sr.Read())
                {
                    var sid = sr.IsDBNull(0) ? "" : sr.GetString(0);
                    var stitle = sr.IsDBNull(1) ? "" : sr.GetString(1);
                    var sagent = sr.IsDBNull(2) ? "subagent" : sr.GetString(2);
                    var supd = ProviderHelpers.FromUnixAuto(sr.IsDBNull(3) ? 0 : sr.GetInt64(3));
                    var cnt = sr.IsDBNull(4) ? 0 : sr.GetInt32(4);

                    subagents.Add(new SubagentInfo
                    {
                        Id = sid,
                        AppId = Info.Id,
                        ParentId = sessionId,
                        Name = ProviderHelpers.CleanTitle(stitle, sid),
                        Role = sagent,
                        MessageCount = cnt,
                        LengthLabel = $"{cnt} msgs",
                        LastUpdated = supd,
                        Status = ProviderHelpers.StatusFromTimestamp(supd),
                        SourcePath = _dbPath
                    });
                }
            }
        }
        catch { }

        ProviderHelpers.ReindexMessages(messages);
        return (messages, checkpoints, subagents);
    }
}
