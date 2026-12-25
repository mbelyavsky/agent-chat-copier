using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ChatCopier.Models;

namespace ChatCopier.Providers;

public sealed class PiAgentProvider : IChatProvider
{
    private readonly string _sessionsDir = Path.Combine(ProviderHelpers.UserHome, ".pi", "agent", "sessions");

    public AppSourceInfo Info { get; }

    public PiAgentProvider()
    {
        Info = new AppSourceInfo
        {
            Id = "pi",
            Name = "pi agent",
            IconData = "M21,12 A8,8 0 0,1 9.3,19.1 L4,20 L5.2,15.4 A8,8 0 1,1 21,12 Z",
            IsAvailable = Directory.Exists(_sessionsDir)
        };
    }

    public List<ChatSummary> ListChats(int maxCount = 80)
    {
        var result = new List<ChatSummary>();
        if (!Directory.Exists(_sessionsDir)) return result;

        var files = Directory.EnumerateFiles(_sessionsDir, "*.jsonl", SearchOption.AllDirectories)
            .Select(f => new FileInfo(f))
            .Where(fi => fi.Length > 20)
            .OrderByDescending(fi => fi.LastWriteTimeUtc)
            .Take(maxCount);

        foreach (var fi in files)
        {
            var (id, cwd, model, firstUser) = PeekPiHeader(fi.FullName);
            var mod = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero);
            var sizeStr = fi.Length >= 1024 * 1024 ? $"{fi.Length / (1024.0 * 1024.0):0.0} MB" : $"{Math.Max(1, fi.Length / 1024)} KB";

            result.Add(new ChatSummary
            {
                Id = string.IsNullOrEmpty(id) ? Path.GetFileNameWithoutExtension(fi.Name) : id,
                AppId = Info.Id,
                Title = ProviderHelpers.CleanTitle(firstUser, Path.GetFileNameWithoutExtension(fi.Name)),
                Workspace = string.IsNullOrEmpty(cwd) ? "" : Path.GetFileName(cwd.TrimEnd('\\', '/')),
                Model = model,
                LastUpdated = mod,
                LengthLabel = sizeStr,
                Status = ProviderHelpers.StatusFromTimestamp(mod),
                SourcePath = fi.FullName
            });
        }

        return result;
    }

    public ChatDetail LoadChat(ChatSummary summary)
    {
        var (messages, checkpoints, model) = ParsePiJsonl(summary.SourcePath);
        if (!string.IsNullOrEmpty(model)) summary.Model = model;
        summary.MessageCount = messages.Count;
        summary.LengthLabel = $"{messages.Count} msgs";

        return new ChatDetail
        {
            Summary = summary,
            Messages = messages,
            Checkpoints = checkpoints,
            Memories = ListGlobalMemories().Select(m => { m.IsIncluded = false; return m; }).ToList()
        };
    }

    public List<MemoryItem> ListGlobalMemories()
    {
        var list = new List<MemoryItem>();
        var piAgentDir = Path.Combine(ProviderHelpers.UserHome, ".pi", "agent");
        foreach (var fname in new[] { "APPEND_SYSTEM.md", "MEMORY.md", "AGENTS.md" })
        {
            var item = ProviderHelpers.ReadMarkdownMemoryFile(Path.Combine(piAgentDir, fname), Info.Id, "Global", "", defaultIncluded: true);
            if (item != null) list.Add(item);
        }
        list.AddRange(ProviderHelpers.ReadMemoryFolder(Path.Combine(piAgentDir, "memories"), Info.Id, "Global", "", defaultIncluded: true));
        return list.OrderByDescending(m => m.LastUpdated).ToList();
    }

    public ChatDetail LoadSubagent(SubagentInfo subagent) => LoadChat(new ChatSummary
    {
        Id = subagent.Id,
        AppId = Info.Id,
        Title = subagent.DisplayTitle,
        SourcePath = subagent.SourcePath
    });

    private static (string Id, string Cwd, string Model, string FirstUser) PeekPiHeader(string path)
    {
        string id = "", cwd = "", model = "", firstUser = "";
        try
        {
            using var sr = ProviderHelpers.OpenSharedRead(path);
            for (int i = 0; i < 35; i++)
            {
                var line = sr.ReadLine();
                if (line == null) break;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var r = doc.RootElement;
                    var type = ProviderHelpers.GetString(r, "type");
                    if (type == "session")
                    {
                        id = ProviderHelpers.GetString(r, "id");
                        cwd = ProviderHelpers.GetString(r, "cwd");
                    }
                    else if (type == "model_change")
                    {
                        model = ProviderHelpers.GetString(r, "modelId");
                    }
                    else if (type == "message" && string.IsNullOrEmpty(firstUser) && r.TryGetProperty("message", out var m))
                    {
                        if (ProviderHelpers.GetString(m, "role") == "user")
                        {
                            firstUser = ExtractTextBlocks(m);
                            if (!string.IsNullOrWhiteSpace(firstUser)) break;
                        }
                    }
                }
                catch { }
            }
        }
        catch { }
        return (id, cwd, model, firstUser);
    }

    private static (List<ChatMessage> Messages, CheckpointState? Checkpoints, string Model) ParsePiJsonl(string path)
    {
        var messages = new List<ChatMessage>();
        CheckpointState? checkpoints = null;
        string lastModel = "";
        var toolById = new Dictionary<string, ToolCallInfo>();

        if (!File.Exists(path)) return (messages, null, "");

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
                    var r = doc.RootElement;
                    var type = ProviderHelpers.GetString(r, "type");
                    if (type == "model_change")
                    {
                        var mid = ProviderHelpers.GetString(r, "modelId");
                        if (!string.IsNullOrEmpty(mid)) lastModel = mid;
                        continue;
                    }
                    if (type != "message" || !r.TryGetProperty("message", out var m)) continue;

                    var role = ProviderHelpers.GetString(m, "role");
                    var ts = ProviderHelpers.ParseIsoOrDefault(ProviderHelpers.GetString(r, "timestamp"));

                    if (role == "toolResult")
                    {
                        var callId = ProviderHelpers.GetString(m, "toolCallId");
                        var outTxt = ExtractTextBlocks(m);
                        if (!string.IsNullOrEmpty(callId) && toolById.TryGetValue(callId, out var tc))
                            tc.Output = ProviderHelpers.Truncate(outTxt, 1800);
                        continue;
                    }

                    if (role is not ("user" or "assistant")) continue;

                    var msg = new ChatMessage
                    {
                        Role = role,
                        Timestamp = ts != default ? ts : null
                    };

                    if (m.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                    {
                        var textSb = new StringBuilder();
                        var thinkSb = new StringBuilder();

                        foreach (var b in content.EnumerateArray())
                        {
                            var btype = ProviderHelpers.GetString(b, "type");
                            if (btype == "text")
                            {
                                var t = ProviderHelpers.GetString(b, "text");
                                if (!string.IsNullOrWhiteSpace(t))
                                {
                                    if (textSb.Length > 0) textSb.AppendLine();
                                    textSb.Append(t);
                                }
                            }
                            else if (btype == "thinking")
                            {
                                var th = ProviderHelpers.GetString(b, "thinking");
                                if (!string.IsNullOrWhiteSpace(th))
                                {
                                    if (thinkSb.Length > 0) thinkSb.AppendLine();
                                    thinkSb.Append(th);
                                }
                            }
                            else if (btype is "toolCall" or "tool_use")
                            {
                                var tid = ProviderHelpers.GetString(b, "id");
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
                                msg.ToolCalls.Add(tc);
                                if (!string.IsNullOrEmpty(tid)) toolById[tid] = tc;
                            }
                            else if (btype == "image")
                            {
                                msg.Media.Add(new MediaItem { Kind = "image", Label = "Attached image", Reference = "[inline image]" });
                            }
                        }

                        msg.Text = textSb.ToString().Trim();
                        msg.Thinking = thinkSb.ToString().Trim();
                    }
                    else if (m.TryGetProperty("content", out var strContent) && strContent.ValueKind == JsonValueKind.String)
                    {
                        msg.Text = (strContent.GetString() ?? "").Trim();
                    }

                    if (!string.IsNullOrWhiteSpace(msg.Text) || msg.ToolCalls.Count > 0 || !string.IsNullOrWhiteSpace(msg.Thinking) || msg.Media.Count > 0)
                        messages.Add(msg);
                }
            }
        }
        catch { }

        ProviderHelpers.ReindexMessages(messages);
        return (messages, checkpoints, lastModel);
    }

    private static string ExtractTextBlocks(JsonElement m)
    {
        if (!m.TryGetProperty("content", out var c)) return "";
        if (c.ValueKind == JsonValueKind.String) return c.GetString() ?? "";
        if (c.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var b in c.EnumerateArray())
            {
                if (ProviderHelpers.GetString(b, "type") == "text")
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append(ProviderHelpers.GetString(b, "text"));
                }
            }
            return sb.ToString();
        }
        return "";
    }
}
