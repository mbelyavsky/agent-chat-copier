using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using ChatCopier.Models;

namespace ChatCopier.Providers;

public interface IChatProvider
{
    AppSourceInfo Info { get; }
    List<ChatSummary> ListChats(int maxCount = 80);
    ChatDetail LoadChat(ChatSummary summary);
    ChatDetail LoadSubagent(SubagentInfo subagent);
}

internal static class ProviderHelpers
{
    public static string UserHome => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static string AppData => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    public static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static SqliteConnection OpenReadOnlySqlite(string dbPath, bool immutable = false)
    {
        // Use URI connection string so SQLite never creates/locks WAL/SHM on live databases
        var normalized = dbPath.Replace('\\', '/');
        if (!normalized.StartsWith('/'))
            normalized = "/" + normalized;
        var uri = immutable
            ? $"file:{Uri.EscapeDataString(normalized).Replace("%2F", "/").Replace("%3A", ":")}?mode=ro&immutable=1"
            : $"file:{Uri.EscapeDataString(normalized).Replace("%2F", "/").Replace("%3A", ":")}?mode=ro";

        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = uri,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        var conn = new SqliteConnection(cs);
        conn.Open();
        return conn;
    }

    public static SqliteConnection OpenReadOnlySqliteSafe(string dbPath)
    {
        try
        {
            var conn = OpenReadOnlySqlite(dbPath, immutable: false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA busy_timeout = 1500;";
            cmd.ExecuteNonQuery();
            return conn;
        }
        catch
        {
            return OpenReadOnlySqlite(dbPath, immutable: true);
        }
    }

    public static string CleanTitle(string? raw, string fallback = "Untitled chat")
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var s = StripKnownTags(raw).Trim();
        s = Regex.Replace(s, @"\s+", " ");
        if (string.IsNullOrWhiteSpace(s)) return fallback;
        return s.Length > 72 ? s[..69] + "…" : s;
    }

    public static string StripKnownTags(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        // Strip Antigravity <USER_REQUEST> wrappers if present
        var m = Regex.Match(text, @"<USER_REQUEST>\s*(.*?)\s*</USER_REQUEST>", RegexOptions.Singleline);
        if (m.Success) return m.Groups[1].Value.Trim();
        return text.Trim();
    }

    public static string Truncate(string? s, int maxLen)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s.Length <= maxLen) return s;
        return s[..maxLen] + $"… ({s.Length - maxLen:N0} more chars)";
    }

    public static string OneLine(string? s, int maxLen = 110)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var clean = Regex.Replace(s.Trim(), @"\s+", " ");
        return clean.Length <= maxLen ? clean : clean[..(maxLen - 1)] + "…";
    }

    public static string StatusFromTimestamp(DateTimeOffset dt)
    {
        if (dt == default) return "none";
        var age = DateTimeOffset.Now - dt;
        if (age.TotalMinutes < 30) return "live";
        if (age.TotalHours < 24) return "idle";
        return "none";
    }

    public static DateTimeOffset FromUnixAuto(long val)
    {
        if (val <= 0) return default;
        try
        {
            if (val > 100_000_000_000_000L) // nanoseconds
                return DateTimeOffset.FromUnixTimeMilliseconds(val / 1_000_000L);
            if (val > 10_000_000_000L) // milliseconds
                return DateTimeOffset.FromUnixTimeMilliseconds(val);
            return DateTimeOffset.FromUnixTimeSeconds(val);
        }
        catch
        {
            return default;
        }
    }

    public static DateTimeOffset ParseIsoOrDefault(string? s, DateTimeOffset fallback = default)
    {
        if (string.IsNullOrWhiteSpace(s)) return fallback;
        return DateTimeOffset.TryParse(s, out var dt) ? dt : fallback;
    }

    public static string GetString(JsonElement el, string prop)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v))
        {
            return v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : v.ToString();
        }
        return "";
    }

    public static string FormatToolSummary(string toolName, JsonElement args)
    {
        if (args.ValueKind == JsonValueKind.String)
        {
            var raw = args.GetString() ?? "";
            if (raw.StartsWith("{"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    return FormatToolSummary(toolName, doc.RootElement);
                }
                catch { }
            }
            return $"{toolName}: {OneLine(raw, 90)}";
        }
        if (args.ValueKind != JsonValueKind.Object)
            return toolName;

        foreach (var key in new[] { "command", "CommandLine", "cmd", "file_path", "Path", "path", "target_file", "pattern", "query", "url", "description", "Description", "title", "focus" })
        {
            if (args.TryGetProperty(key, out var val))
            {
                var sv = val.ValueKind == JsonValueKind.String ? (val.GetString() ?? "") : val.ToString();
                sv = sv.Trim('"');
                if (!string.IsNullOrWhiteSpace(sv))
                    return $"{toolName}: {OneLine(sv, 96)}";
            }
        }
        return toolName;
    }

    public static CheckpointState? TryExtractCheckpointsFromTool(string toolName, JsonElement input)
    {
        var lower = toolName.ToLowerInvariant();
        if (lower is "update_steps" or "todowrite" or "todo_write" or "update_plan"
            || lower.EndsWith("update_plan") || lower.EndsWith("todowrite") || lower.EndsWith("update_steps"))
        {
            if (input.ValueKind == JsonValueKind.String)
            {
                try
                {
                    using var d = JsonDocument.Parse(input.GetString() ?? "{}");
                    return TryExtractCheckpointsFromTool(toolName, d.RootElement);
                }
                catch { return null; }
            }
            if (input.ValueKind != JsonValueKind.Object) return null;

            var state = new CheckpointState
            {
                Intro = GetString(input, "intro")
            };
            if (string.IsNullOrEmpty(state.Intro))
                state.Intro = GetString(input, "explanation");

            foreach (var arrKey in new[] { "steps", "items", "todos", "plan" })
            {
                if (!input.TryGetProperty(arrKey, out var arr)) continue;
                if (arr.ValueKind == JsonValueKind.String)
                {
                    try
                    {
                        using var d2 = JsonDocument.Parse(arr.GetString() ?? "[]");
                        ExtractCheckpointArray(d2.RootElement, state.Items);
                    }
                    catch { }
                }
                else
                {
                    ExtractCheckpointArray(arr, state.Items);
                }
                if (state.Items.Count > 0) return state;
            }
        }
        return null;
    }

    private static void ExtractCheckpointArray(JsonElement arr, List<CheckpointItem> target)
    {
        if (arr.ValueKind != JsonValueKind.Array) return;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var title = GetString(item, "title");
            if (string.IsNullOrWhiteSpace(title)) title = GetString(item, "content");
            if (string.IsNullOrWhiteSpace(title)) title = GetString(item, "step");
            if (string.IsNullOrWhiteSpace(title)) title = GetString(item, "description");
            var status = GetString(item, "status");
            if (string.IsNullOrWhiteSpace(status)) status = "pending";
            if (!string.IsNullOrWhiteSpace(title))
                target.Add(new CheckpointItem { Title = title, Status = status });
        }
    }

    public static StreamReader OpenSharedRead(string filePath)
    {
        var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(fs);
    }

    public static void ReindexMessages(List<ChatMessage> messages)
    {
        for (int i = 0; i < messages.Count; i++)
            messages[i].Index = i + 1;
    }
}
