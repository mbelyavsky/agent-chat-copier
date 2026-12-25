using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace ChatCopier.Models;

public enum VerbosityLevel
{
    MessagesOnly,
    ToolsSummarized,
    Full
}

public enum ExportFormat
{
    Markdown,
    PlainText,
    Json,
    Html
}

public sealed class AppSourceInfo
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string IconData { get; init; } = "";
    public bool IsAvailable { get; set; }
    public int ChatCount { get; set; }
}

public sealed class ChatSummary
{
    public string Id { get; init; } = "";
    public string AppId { get; init; } = "";
    public string Title { get; set; } = "Untitled chat";
    public string Workspace { get; set; } = "";
    public string Model { get; set; } = "";
    public DateTimeOffset LastUpdated { get; set; }
    public int MessageCount { get; set; }
    public string LengthLabel { get; set; } = "";
    public string Status { get; set; } = "none"; // live | idle | none
    public string SourcePath { get; set; } = "";
    public int SubagentCount { get; set; }
    public string? ParentChatId { get; set; }
    public bool IsSubagent => !string.IsNullOrEmpty(ParentChatId);
    public string TimeAgoLabel => FormatRelativeTime(LastUpdated);

    public string DisplayLength =>
        !string.IsNullOrEmpty(LengthLabel)
            ? LengthLabel
            : (MessageCount > 0 ? $"{MessageCount} msgs" : "");

    public string SubagentBadge => SubagentCount > 0 ? $"{SubagentCount} sub" : "";

    private static string FormatRelativeTime(DateTimeOffset dt)
    {
        if (dt == default) return "";
        var diff = DateTimeOffset.Now - dt;
        if (diff.TotalMinutes < 2) return "just now";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}m ago";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours}h ago";
        if (diff.TotalDays < 7) return $"{(int)diff.TotalDays}d ago";
        return dt.LocalDateTime.ToString("MMM d");
    }
}

public sealed class CheckpointItem
{
    public string Title { get; init; } = "";
    public string Status { get; init; } = "pending"; // done | in_progress | pending | skipped | failed

    public string StatusSymbol => Status switch
    {
        "done" or "completed" => "✓",
        "in_progress" or "in-progress" => "◐",
        "failed" => "✕",
        "skipped" => "−",
        _ => "○"
    };

    public string NormalizedStatus => Status switch
    {
        "completed" or "done" => "done",
        "in_progress" or "in-progress" or "running" => "in_progress",
        "failed" or "error" => "failed",
        "skipped" or "cancelled" => "skipped",
        _ => "pending"
    };
}

public sealed class CheckpointState
{
    public string Intro { get; set; } = "";
    public List<CheckpointItem> Items { get; set; } = new();
    public bool HasItems => Items.Count > 0;
}

public sealed class ToolCallInfo
{
    public string Name { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string Output { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string DiffAdd { get; set; } = "";
    public string DiffDel { get; set; } = "";
}

public sealed class MediaItem
{
    public string Kind { get; set; } = "image"; // image | file
    public string Label { get; set; } = "";
    public string Reference { get; set; } = "";
}

public sealed class ChatMessage : INotifyPropertyChanged
{
    private bool _isSelected;

    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public int Index { get; set; }
    public string Role { get; set; } = "assistant"; // user | assistant | system
    public DateTimeOffset? Timestamp { get; set; }
    public string Text { get; set; } = "";
    public string Thinking { get; set; } = "";
    public List<ToolCallInfo> ToolCalls { get; set; } = new();
    public List<MediaItem> Media { get; set; } = new();

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                OnPropertyChanged();
            }
        }
    }

    public bool IsUser => string.Equals(Role, "user", StringComparison.OrdinalIgnoreCase);
    public string RoleLabel => IsUser ? "User" : (string.Equals(Role, "system", StringComparison.OrdinalIgnoreCase) ? "System" : "Assistant");
    public string TimeLabel => Timestamp.HasValue ? Timestamp.Value.LocalDateTime.ToString("HH:mm") : "";
    public bool HasThinking => !string.IsNullOrWhiteSpace(Thinking);
    public bool HasTools => ToolCalls.Count > 0;
    public bool HasMedia => Media.Count > 0;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class SubagentInfo : INotifyPropertyChanged
{
    private bool _isIncluded = true;

    public string Id { get; init; } = "";
    public string AppId { get; init; } = "";
    public string ParentId { get; init; } = "";
    public string Name { get; set; } = "Subagent";
    public string Role { get; set; } = "";
    public int MessageCount { get; set; }
    public string LengthLabel { get; set; } = "";
    public DateTimeOffset LastUpdated { get; set; }
    public string SourcePath { get; set; } = "";
    public string Status { get; set; } = "none";

    // Lazy-loaded when inspected or copied
    public ChatDetail? LoadedDetail { get; set; }

    public bool IsIncluded
    {
        get => _isIncluded;
        set
        {
            if (_isIncluded != value)
            {
                _isIncluded = value;
                OnPropertyChanged();
            }
        }
    }

    public string DisplayTitle =>
        !string.IsNullOrWhiteSpace(Role) && !Name.Contains(Role, StringComparison.OrdinalIgnoreCase)
            ? $"{Name} ({Role})"
            : Name;

    public string DisplayCount =>
        !string.IsNullOrEmpty(LengthLabel)
            ? LengthLabel
            : (MessageCount > 0 ? $"{MessageCount} msgs" : "");

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class MemoryItem : INotifyPropertyChanged
{
    private bool _isIncluded = true;

    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string AppId { get; init; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Scope { get; set; } = "Project"; // Chat | Project | Global
    public string ProjectName { get; set; } = "";
    public string Content { get; set; } = "";
    public string FilePath { get; set; } = "";
    public DateTimeOffset LastUpdated { get; set; }

    public bool IsIncluded
    {
        get => _isIncluded;
        set
        {
            if (_isIncluded != value)
            {
                _isIncluded = value;
                OnPropertyChanged();
            }
        }
    }

    public string ScopeBadge => string.IsNullOrWhiteSpace(ProjectName) || Scope == "Chat"
        ? Scope
        : $"{Scope} · {ProjectName}";

    public string SizeLabel => Content.Length >= 1000
        ? $"{Content.Length / 1000.0:0.0}k chars"
        : $"{Content.Length} chars";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class ChatDetail
{
    public ChatSummary Summary { get; init; } = new();
    public List<ChatMessage> Messages { get; init; } = new();
    public CheckpointState? Checkpoints { get; set; }
    public List<SubagentInfo> Subagents { get; init; } = new();
    public List<MemoryItem> Memories { get; init; } = new();
}

public sealed class CopyOptions
{
    public VerbosityLevel Verbosity { get; set; } = VerbosityLevel.ToolsSummarized;
    public ExportFormat Format { get; set; } = ExportFormat.Markdown;
    public bool HideToolOnlyTurns { get; set; } = true;
    public bool IncludeCheckpoints { get; set; } = true;
    public bool IncludeMemories { get; set; } = true;
    public bool IncludeMedia { get; set; } = true;
    public bool CopyThinking { get; set; } = false;
    public bool IncludeHandoffHeader { get; set; } = true;
    public int SubagentLastN { get; set; } = 3; // 0 = all
}
