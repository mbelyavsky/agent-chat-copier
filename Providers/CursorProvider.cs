using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ChatCopier.Models;

namespace ChatCopier.Providers;

public sealed class CursorProvider : IChatProvider
{
    private readonly string _globalDb = Path.Combine(ProviderHelpers.AppData, "Cursor", "User", "globalStorage", "state.vscdb");

    public AppSourceInfo Info { get; }

    public CursorProvider()
    {
        Info = new AppSourceInfo
        {
            Id = "cursor",
            Name = "Cursor",
            IconData = "M8,3 L16,3 L21,8 L21,16 L16,21 L8,21 L3,16 L3,8 Z",
            IsAvailable = File.Exists(_globalDb)
        };
    }

    public List<ChatSummary> ListChats(int maxCount = 80)
    {
        var result = new List<ChatSummary>();
        if (!File.Exists(_globalDb)) return result;

        try
        {
            using var conn = ProviderHelpers.OpenReadOnlySqlite(_globalDb, immutable: true);

            // Check if composerHeaders table exists (fast path on modern Cursor)
            bool hasHeadersTable = false;
            using (var chk = conn.CreateCommand())
            {
                chk.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='composerHeaders'";
                hasHeadersTable = chk.ExecuteScalar() != null;
            }

            if (hasHeadersTable)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT composerId, workspaceId, createdAt, lastUpdatedAt, value
                    FROM composerHeaders
                    WHERE isSubagent = 0
                      AND composerId != 'empty-state-draft'
                      AND checkpointAt IS NOT NULL
                      AND EXISTS (
                          SELECT 1 FROM cursorDiskKV
                          WHERE key >= ('bubbleId:' || composerId || ':')
                            AND key <  ('bubbleId:' || composerId || ';')
                          LIMIT 1
                      )
                    ORDER BY COALESCE(lastUpdatedAt, createdAt) DESC
                    LIMIT $lim";
                cmd.Parameters.AddWithValue("$lim", maxCount);

                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var cid = r.IsDBNull(0) ? "" : r.GetString(0);
                    var ws = r.IsDBNull(1) ? "" : r.GetString(1);
                    long created = r.IsDBNull(2) ? 0 : r.GetInt64(2);
                    long updated = r.IsDBNull(3) ? created : r.GetInt64(3);
                    var valJson = r.IsDBNull(4) ? "" : r.GetString(4);

                    string name = "";
                    string mode = "";
                    if (!string.IsNullOrEmpty(valJson))
                    {
                        try
                        {
                            using var d = JsonDocument.Parse(valJson);
                            name = ProviderHelpers.GetString(d.RootElement, "name");
                            mode = ProviderHelpers.GetString(d.RootElement, "unifiedMode");
                        }
                        catch { }
                    }

                    var dt = ProviderHelpers.FromUnixAuto(updated > 0 ? updated : created);
                    result.Add(new ChatSummary
                    {
                        Id = cid,
                        AppId = Info.Id,
                        Title = ProviderHelpers.CleanTitle(name, $"Cursor chat {cid[..Math.Min(6, cid.Length)]}"),
                        Workspace = ws == "empty-window" ? "" : ws[..Math.Min(8, ws.Length)],
                        Model = mode,
                        LastUpdated = dt,
                        LengthLabel = dt != default ? dt.LocalDateTime.ToString("MMM d") : "",
                        Status = ProviderHelpers.StatusFromTimestamp(dt),
                        SourcePath = _globalDb
                    });
                }
            }
        }
        catch { }

        return result;
    }

    public ChatDetail LoadChat(ChatSummary summary)
    {
        var (messages, checkpoints, subagents) = LoadComposerInternal(summary.Id, includeSubagents: true);
        summary.MessageCount = messages.Count;
        summary.LengthLabel = $"{messages.Count} msgs";
        summary.SubagentCount = subagents.Count;
        var memories = ListGlobalMemories();
        foreach (var m in memories) m.IsIncluded = false; // opt-in per chat since rules/plans are global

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
        var cursorRoot = Path.Combine(ProviderHelpers.UserHome, ".cursor");
        if (!Directory.Exists(cursorRoot)) return list;

        // Global rules (~/.cursor/rules/*.mdc and *.md)
        var rulesDir = Path.Combine(cursorRoot, "rules");
        list.AddRange(ProviderHelpers.ReadMemoryFolder(rulesDir, Info.Id, "Global", "rules", defaultIncluded: true, searchPattern: "*.mdc"));
        list.AddRange(ProviderHelpers.ReadMemoryFolder(rulesDir, Info.Id, "Global", "rules", defaultIncluded: true, searchPattern: "*.md"));

        // Global memories if present
        list.AddRange(ProviderHelpers.ReadMemoryFolder(Path.Combine(cursorRoot, "memories"), Info.Id, "Global", "memories", defaultIncluded: true));

        // Saved Cursor plans (~/.cursor/plans/*.plan.md)
        list.AddRange(ProviderHelpers.ReadMemoryFolder(Path.Combine(cursorRoot, "plans"), Info.Id, "Project", "plans", defaultIncluded: false, searchPattern: "*.md"));

        return list.OrderByDescending(m => m.LastUpdated).ToList();
    }

    public ChatDetail LoadSubagent(SubagentInfo subagent)
    {
        if (subagent.LoadedDetail != null) return subagent.LoadedDetail;
        var (messages, checkpoints, _) = LoadComposerInternal(subagent.Id, includeSubagents: false);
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
                SourcePath = _globalDb
            },
            Messages = messages,
            Checkpoints = checkpoints
        };
        subagent.LoadedDetail = detail;
        return detail;
    }

    private (List<ChatMessage> Messages, CheckpointState? Checkpoints, List<SubagentInfo> Subagents) LoadComposerInternal(string composerId, bool includeSubagents)
    {
        var messages = new List<ChatMessage>();
        CheckpointState? checkpoints = null;
        var subagents = new List<SubagentInfo>();

        if (!File.Exists(_globalDb)) return (messages, null, subagents);

        try
        {
            using var conn = ProviderHelpers.OpenReadOnlySqlite(_globalDb, immutable: true);

            var headerOrder = new Dictionary<string, int>();
            // 1. Load composerData for todos and optional bubble ordering
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT value FROM cursorDiskKV WHERE key = $k";
                cmd.Parameters.AddWithValue("$k", $"composerData:{composerId}");
                var val = cmd.ExecuteScalar() as string;
                if (!string.IsNullOrEmpty(val))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(val);
                        var root = doc.RootElement;

                        if (root.TryGetProperty("todos", out var todosEl) && todosEl.ValueKind == JsonValueKind.Array && todosEl.GetArrayLength() > 0)
                        {
                            var cp = new CheckpointState();
                            foreach (var t in todosEl.EnumerateArray())
                            {
                                var content = ProviderHelpers.GetString(t, "content");
                                var status = ProviderHelpers.GetString(t, "status");
                                if (!string.IsNullOrWhiteSpace(content))
                                    cp.Items.Add(new CheckpointItem { Title = content, Status = status });
                            }
                            if (cp.HasItems) checkpoints = cp;
                        }

                        if (root.TryGetProperty("fullConversationHeadersOnly", out var fch) && fch.ValueKind == JsonValueKind.Array)
                        {
                            int idx = 0;
                            foreach (var h in fch.EnumerateArray())
                            {
                                var bid = ProviderHelpers.GetString(h, "bubbleId");
                                if (!string.IsNullOrEmpty(bid)) headerOrder[bid] = idx++;
                            }
                        }
                    }
                    catch { }
                }
            }

            // 2. Range query all bubbles for this composer
            var rawBubbles = new List<(string Key, int Order, DateTimeOffset CreatedAt, int SubStep, int Type, string Text, string Thinking, ToolCallInfo? Tool, List<MediaItem> Media)>();
            using (var bcmd = conn.CreateCommand())
            {
                bcmd.CommandText = "SELECT key, value FROM cursorDiskKV WHERE key >= $lo AND key < $hi";
                bcmd.Parameters.AddWithValue("$lo", $"bubbleId:{composerId}:");
                bcmd.Parameters.AddWithValue("$hi", $"bubbleId:{composerId};");

                using var br = bcmd.ExecuteReader();
                while (br.Read())
                {
                    var key = br.IsDBNull(0) ? "" : br.GetString(0);
                    var val = br.IsDBNull(1) ? "" : br.GetString(1);
                    if (string.IsNullOrEmpty(val)) continue;

                    try
                    {
                        using var bdoc = JsonDocument.Parse(val);
                        var bo = bdoc.RootElement;
                        int btype = bo.TryGetProperty("type", out var tp) && tp.ValueKind == JsonValueKind.Number ? tp.GetInt32() : 2;
                        var bid = ProviderHelpers.GetString(bo, "bubbleId");
                        var createdAt = ProviderHelpers.ParseIsoOrDefault(ProviderHelpers.GetString(bo, "createdAt"));

                        // Parse /s:N substep suffix from key for stable ordering
                        int subStep = -1;
                        var sIdx = key.LastIndexOf("/s:", StringComparison.Ordinal);
                        if (sIdx >= 0 && int.TryParse(key[(sIdx + 3)..], out var parsedSub))
                            subStep = parsedSub;

                        int ord = headerOrder.TryGetValue(bid, out var ho) ? ho : int.MaxValue;

                        var text = ProviderHelpers.GetString(bo, "text").Trim();
                        string thinking = "";
                        if (bo.TryGetProperty("thinking", out var thEl))
                        {
                            if (thEl.ValueKind == JsonValueKind.String) thinking = thEl.GetString()?.Trim() ?? "";
                            else if (thEl.ValueKind == JsonValueKind.Object) thinking = ProviderHelpers.GetString(thEl, "text").Trim();
                        }

                        ToolCallInfo? tool = null;
                        if (bo.TryGetProperty("toolFormerData", out var tfEl) && tfEl.ValueKind == JsonValueKind.Object)
                        {
                            var tname = ProviderHelpers.GetString(tfEl, "name");
                            if (!string.IsNullOrEmpty(tname))
                            {
                                tfEl.TryGetProperty("params", out var pEl);
                                if (pEl.ValueKind == JsonValueKind.Undefined) tfEl.TryGetProperty("rawArgs", out pEl);
                                var res = ProviderHelpers.GetString(tfEl, "result");

                                var cp = ProviderHelpers.TryExtractCheckpointsFromTool(tname, pEl);
                                if (cp != null) checkpoints = cp;

                                tool = new ToolCallInfo
                                {
                                    Name = tname,
                                    Summary = ProviderHelpers.FormatToolSummary(tname, pEl),
                                    Arguments = pEl.ValueKind != JsonValueKind.Undefined ? ProviderHelpers.Truncate(pEl.ToString(), 1200) : "",
                                    Output = ProviderHelpers.Truncate(res, 1800)
                                };
                            }
                        }

                        var media = new List<MediaItem>();
                        if (bo.TryGetProperty("images", out var imgs) && imgs.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var im in imgs.EnumerateArray())
                            {
                                var p = ProviderHelpers.GetString(im, "path");
                                media.Add(new MediaItem { Kind = "image", Label = string.IsNullOrEmpty(p) ? "Image" : Path.GetFileName(p), Reference = p });
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(text) || !string.IsNullOrWhiteSpace(thinking) || tool != null || media.Count > 0)
                        {
                            rawBubbles.Add((key, ord, createdAt, subStep, btype, text, thinking, tool, media));
                        }
                    }
                    catch { }
                }
            }

            // Order by explicit headerOrder if present, else by createdAt then subStep
            var ordered = rawBubbles
                .OrderBy(b => b.Order)
                .ThenBy(b => b.CreatedAt == default ? DateTimeOffset.MaxValue : b.CreatedAt)
                .ThenBy(b => b.SubStep)
                .ToList();

            // Merge consecutive assistant bubbles (Cursor stores thinking, text, and each tool call as separate /s:N bubbles!)
            ChatMessage? currentAssistant = null;
            foreach (var b in ordered)
            {
                if (b.Type == 1) // User
                {
                    currentAssistant = null;
                    messages.Add(new ChatMessage
                    {
                        Role = "user",
                        Timestamp = b.CreatedAt != default ? b.CreatedAt : null,
                        Text = b.Text,
                        Media = b.Media
                    });
                }
                else // Assistant
                {
                    if (currentAssistant == null)
                    {
                        currentAssistant = new ChatMessage
                        {
                            Role = "assistant",
                            Timestamp = b.CreatedAt != default ? b.CreatedAt : null
                        };
                        messages.Add(currentAssistant);
                    }
                    if (!string.IsNullOrWhiteSpace(b.Text))
                        currentAssistant.Text = string.IsNullOrEmpty(currentAssistant.Text) ? b.Text : currentAssistant.Text + "\n\n" + b.Text;
                    if (!string.IsNullOrWhiteSpace(b.Thinking))
                        currentAssistant.Thinking = string.IsNullOrEmpty(currentAssistant.Thinking) ? b.Thinking : currentAssistant.Thinking + "\n\n" + b.Thinking;
                    if (b.Tool != null) currentAssistant.ToolCalls.Add(b.Tool);
                    if (b.Media.Count > 0) currentAssistant.Media.AddRange(b.Media);
                }
            }

            // 3. Find linked subagents from composerHeaders where isSubagent = 1
            if (includeSubagents)
            {
                try
                {
                    using var scmd = conn.CreateCommand();
                    scmd.CommandText = "SELECT composerId, subagentTypeName, lastUpdatedAt, value FROM composerHeaders WHERE isSubagent = 1 ORDER BY lastUpdatedAt DESC";
                    var candidateSubs = new List<(string Id, string Role, DateTimeOffset Mod, string Name)>();
                    using (var sr = scmd.ExecuteReader())
                    {
                        while (sr.Read())
                        {
                            var sid = sr.IsDBNull(0) ? "" : sr.GetString(0);
                            var srole = sr.IsDBNull(1) ? "subagent" : sr.GetString(1);
                            var smod = ProviderHelpers.FromUnixAuto(sr.IsDBNull(2) ? 0 : sr.GetInt64(2));
                            var sval = sr.IsDBNull(3) ? "" : sr.GetString(3);
                            string sname = "";
                            if (!string.IsNullOrEmpty(sval))
                            {
                                try { using var d = JsonDocument.Parse(sval); sname = ProviderHelpers.GetString(d.RootElement, "name"); } catch { }
                            }
                            candidateSubs.Add((sid, srole, smod, sname));
                        }
                    }

                    foreach (var sub in candidateSubs)
                    {
                        using var dcmd = conn.CreateCommand();
                        dcmd.CommandText = "SELECT value FROM cursorDiskKV WHERE key = $k";
                        dcmd.Parameters.AddWithValue("$k", $"composerData:{sub.Id}");
                        var dval = dcmd.ExecuteScalar() as string;
                        if (string.IsNullOrEmpty(dval)) continue;
                        if (!dval.Contains(composerId, StringComparison.OrdinalIgnoreCase)) continue;

                        subagents.Add(new SubagentInfo
                        {
                            Id = sub.Id,
                            AppId = Info.Id,
                            ParentId = composerId,
                            Name = ProviderHelpers.CleanTitle(sub.Name, $"Subagent {sub.Id[..Math.Min(6, sub.Id.Length)]}"),
                            Role = sub.Role,
                            LastUpdated = sub.Mod,
                            Status = ProviderHelpers.StatusFromTimestamp(sub.Mod),
                            SourcePath = _globalDb
                        });
                    }
                }
                catch { }
            }
        }
        catch { }

        ProviderHelpers.ReindexMessages(messages);
        return (messages, checkpoints, subagents);
    }
}
