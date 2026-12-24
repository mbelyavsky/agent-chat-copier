using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using ChatCopier.Models;

namespace ChatCopier.ViewModels;

/// <summary>
/// Lightweight UI projection of a ChatMessage that keeps WPF virtualization fast
/// and updates cleanly when verbosity / thinking / media toggles change.
/// </summary>
public sealed class MessageDisplayItem : INotifyPropertyChanged
{
    public ChatMessage Source { get; }

    private Visibility _thinkingVisibility = Visibility.Collapsed;
    private Visibility _toolsVisibility = Visibility.Collapsed;
    private Visibility _mediaVisibility = Visibility.Collapsed;
    private string _toolsPreview = "";

    public MessageDisplayItem(ChatMessage source)
    {
        Source = source;
        Source.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ChatMessage.IsSelected))
                OnPropertyChanged(nameof(IsSelected));
        };
    }

    public string Id => Source.Id;
    public int Index => Source.Index;
    public string RoleLabel => Source.RoleLabel;
    public bool IsUser => Source.IsUser;
    public string TimeLabel => Source.TimeLabel;

    public string DisplayText
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Source.Text))
            {
                if (Source.HasTools) return $"[{Source.ToolCalls.Count} tool call{(Source.ToolCalls.Count == 1 ? "" : "s")}]";
                if (Source.HasMedia) return $"[{Source.Media.Count} media attachment{(Source.Media.Count == 1 ? "" : "s")}]";
                return "(thinking only)";
            }
            // Keep UI super light if a single message has 50KB pasted log; copying still copies full Source.Text!
            return Source.Text.Length > 3500
                ? Source.Text[..3500] + $"\n… ({Source.Text.Length - 3500:N0} more chars — full text copied)"
                : Source.Text;
        }
    }

    public string ThinkingPreview =>
        Source.Thinking.Length > 700
            ? "Thinking: " + Source.Thinking[..700] + "…"
            : "Thinking: " + Source.Thinking;

    public string MediaPreview => string.Join(" · ", Source.Media.Select(m => $"[{m.Kind}: {m.Label}]"));

    public bool IsSelected
    {
        get => Source.IsSelected;
        set
        {
            if (Source.IsSelected != value)
            {
                Source.IsSelected = value;
                OnPropertyChanged();
            }
        }
    }

    public Visibility ThinkingVisibility
    {
        get => _thinkingVisibility;
        private set { if (_thinkingVisibility != value) { _thinkingVisibility = value; OnPropertyChanged(); } }
    }

    public Visibility ToolsVisibility
    {
        get => _toolsVisibility;
        private set { if (_toolsVisibility != value) { _toolsVisibility = value; OnPropertyChanged(); } }
    }

    public Visibility MediaVisibility
    {
        get => _mediaVisibility;
        private set { if (_mediaVisibility != value) { _mediaVisibility = value; OnPropertyChanged(); } }
    }

    public string ToolsPreview
    {
        get => _toolsPreview;
        private set { if (_toolsPreview != value) { _toolsPreview = value; OnPropertyChanged(); } }
    }

    public void ApplyDisplayOptions(CopyOptions options)
    {
        ThinkingVisibility = options.CopyThinking && Source.HasThinking ? Visibility.Visible : Visibility.Collapsed;
        MediaVisibility = options.IncludeMedia && Source.HasMedia ? Visibility.Visible : Visibility.Collapsed;

        if (options.Verbosity == VerbosityLevel.MessagesOnly || !Source.HasTools)
        {
            ToolsVisibility = Visibility.Collapsed;
            ToolsPreview = "";
        }
        else if (options.Verbosity == VerbosityLevel.ToolsSummarized)
        {
            ToolsVisibility = Visibility.Visible;
            var lines = Source.ToolCalls.Take(10).Select(t => "• " + t.Summary).ToList();
            if (Source.ToolCalls.Count > 10)
                lines.Add($"… +{Source.ToolCalls.Count - 10} more tool calls");
            ToolsPreview = string.Join("\n", lines);
        }
        else // Full
        {
            ToolsVisibility = Visibility.Visible;
            var blocks = Source.ToolCalls.Take(8).Select(t =>
            {
                var s = "▸ " + t.Summary;
                if (!string.IsNullOrWhiteSpace(t.Arguments))
                    s += "\n  args: " + (t.Arguments.Length > 260 ? t.Arguments[..260] + "…" : t.Arguments);
                if (!string.IsNullOrWhiteSpace(t.Output))
                    s += "\n  out:  " + (t.Output.Length > 320 ? t.Output[..320] + "…" : t.Output);
                return s;
            }).ToList();
            if (Source.ToolCalls.Count > 8)
                blocks.Add($"… +{Source.ToolCalls.Count - 8} more tool calls (all included on copy)");
            ToolsPreview = string.Join("\n\n", blocks);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
