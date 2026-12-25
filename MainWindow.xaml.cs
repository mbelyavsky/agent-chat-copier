using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using ChatCopier.Models;
using ChatCopier.Providers;
using ChatCopier.Services;
using ChatCopier.ViewModels;
using Microsoft.Win32;

namespace ChatCopier;

public sealed class PositiveIntToBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is int i && i > 0;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public partial class MainWindow : Window
{
    private readonly List<IChatProvider> _providers;
    private readonly Dictionary<string, ToggleButton> _appButtons = new();
    private readonly Dictionary<string, List<ChatSummary>> _chatCache = new();
    private readonly ObservableCollection<MessageDisplayItem> _displayMessages = new();
    private readonly DispatcherTimer _toastTimer;

    private IChatProvider? _activeProvider;
    private ChatDetail? _mainChatDetail;
    private ChatDetail? _viewedDetail; // either _mainChatDetail or an inspected subagent
    private List<MemoryItem> _browserMemories = new();
    private string _browserMemoriesTitle = "Memories";
    private int _lastClickedMessageIndex = -1;
    private int _subagentLastN = 3;
    private bool _isInitialized;

    public MainWindow()
    {
        Resources["PositiveIntToBool"] = new PositiveIntToBoolConverter();
        InitializeComponent();

        _providers = new List<IChatProvider>
        {
            new AntigravityProvider(),
            new ClaudeProvider(),
            new CursorProvider(),
            new CodexProvider(),
            new OpenCodeProvider(),
            new PiAgentProvider(),
            new DshProvider()
        };

        MessagesListBox.ItemsSource = _displayMessages;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.4) };
        _toastTimer.Tick += (_, _) =>
        {
            ToastBorder.Visibility = Visibility.Collapsed;
            _toastTimer.Stop();
        };

        PreviewKeyDown += MainWindow_PreviewKeyDown;
        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        BuildAppButtons();
        _isInitialized = true;

        var firstAvailable = _providers.FirstOrDefault(p => p.Info.IsAvailable) ?? _providers[0];
        await SelectProviderAsync(firstAvailable);
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5)
        {
            RefreshBtn_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.A && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control
                 && !SearchBox.IsFocused && !CustomLastBox.IsFocused && !CustomUserTurnsBox.IsFocused)
        {
            foreach (var item in _displayMessages) item.IsSelected = true;
            UpdateSelectionUI();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _displayMessages.Any(m => m.IsSelected))
        {
            foreach (var item in _displayMessages) item.IsSelected = false;
            UpdateSelectionUI();
            e.Handled = true;
        }
    }

    private void BuildAppButtons()
    {
        AppButtonsPanel.Children.Clear();
        _appButtons.Clear();

        foreach (var provider in _providers)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (!string.IsNullOrEmpty(provider.Info.IconData))
            {
                var path = new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse(provider.Info.IconData),
                    StrokeThickness = 1.7,
                    Width = 12,
                    Height = 12,
                    Stretch = Stretch.Uniform,
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                path.SetBinding(Shape.StrokeProperty, new Binding("Foreground") { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(ToggleButton), 1) });
                sp.Children.Add(path);
            }
            sp.Children.Add(new TextBlock { Text = provider.Info.Name, VerticalAlignment = VerticalAlignment.Center });

            var btn = new ToggleButton
            {
                Style = (Style)FindResource("AppPillBtnStyle"),
                Content = sp,
                Tag = provider,
                Opacity = provider.Info.IsAvailable ? 1.0 : 0.45
            };
            btn.Click += async (_, _) => await SelectProviderAsync(provider);
            _appButtons[provider.Info.Id] = btn;
            AppButtonsPanel.Children.Add(btn);
        }
    }

    private async Task SelectProviderAsync(IChatProvider provider, bool forceRefresh = false)
    {
        _activeProvider = provider;
        foreach (var kv in _appButtons)
            kv.Value.IsChecked = kv.Key == provider.Info.Id;

        TitleStatusText.Text = $"Loading {provider.Info.Name}…";

        List<ChatSummary> chats;
        if (!forceRefresh && _chatCache.TryGetValue(provider.Info.Id, out var cached))
        {
            chats = cached;
        }
        else
        {
            chats = await Task.Run(() => provider.ListChats(100));
            _chatCache[provider.Info.Id] = chats;
        }

        ApplyChatFilter(chats);
        TitleStatusText.Text = $"{provider.Info.Name} · {chats.Count} chats";
        MemoriesBrowserPanel.Visibility = Visibility.Collapsed;

        // Update quick memory count button in background
        _ = UpdateAppMemoryCountAsync(provider);

        if (ChatListBox.Items.Count > 0)
        {
            ChatListBox.SelectedIndex = 0;
        }
        else
        {
            ClearLoadedChat($"No local chats found for {provider.Info.Name}.");
        }
    }

    private async Task UpdateAppMemoryCountAsync(IChatProvider provider)
    {
        var mems = await Task.Run(() => provider.ListGlobalMemories());
        if (_activeProvider == provider)
            AppMemoriesBtn.Content = mems.Count > 0 ? $"App memories ({mems.Count})" : "App memories";
    }

    private void ApplyChatFilter(List<ChatSummary>? source = null)
    {
        if (_activeProvider == null) return;
        source ??= _chatCache.GetValueOrDefault(_activeProvider.Info.Id) ?? new List<ChatSummary>();
        var q = SearchBox.Text.Trim();
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(q) ? Visibility.Visible : Visibility.Collapsed;

        var filtered = string.IsNullOrEmpty(q)
            ? source
            : source.Where(c =>
                c.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Workspace.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        ChatListBox.ItemsSource = filtered;
        ChatCountText.Text = filtered.Count.ToString();
    }

    private async void ChatListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ChatListBox.SelectedItem is not ChatSummary summary || _activeProvider == null)
            return;

        var provider = _activeProvider;
        ActiveChatTitleText.Text = summary.Title;
        ActiveChatMetaText.Text = "Loading…";
        EmptyStateText.Text = "Loading chat…";
        EmptyStateText.Visibility = Visibility.Visible;
        _displayMessages.Clear();

        var detail = await Task.Run(() =>
        {
            var d = provider.LoadChat(summary);
            if (d.Messages.Count > 250)
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            return d;
        });

        // Guard against user clicking another chat while loading
        if (ChatListBox.SelectedItem != summary) return;

        _mainChatDetail = detail;
        MemoriesBrowserPanel.Visibility = Visibility.Collapsed;
        DisplayChatDetail(detail, isSubagentView: false);
        PopulateMemoriesPanel(detail);
        PopulateSubagentsPanel(detail);
    }

    private void DisplayChatDetail(ChatDetail detail, bool isSubagentView)
    {
        _viewedDetail = detail;
        _lastClickedMessageIndex = -1;

        BackToMainBtn.Visibility = isSubagentView ? Visibility.Visible : Visibility.Collapsed;
        ActiveChatTitleText.Text = detail.Summary.Title;

        var metaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(detail.Summary.Model)) metaParts.Add(detail.Summary.Model);
        metaParts.Add($"{detail.Messages.Count} msgs");
        if (!isSubagentView && detail.Subagents.Count > 0)
            metaParts.Add($"{detail.Subagents.Count} subagent{(detail.Subagents.Count == 1 ? "" : "s")}");
        ActiveChatMetaText.Text = string.Join(" · ", metaParts);

        // Checkpoints card
        if (detail.Checkpoints?.HasItems == true)
        {
            CheckpointsCard.Visibility = Visibility.Visible;
            int done = detail.Checkpoints.Items.Count(i => i.NormalizedStatus == "done");
            CheckpointsSummaryText.Text = $"{done}/{detail.Checkpoints.Items.Count} done";
            if (!string.IsNullOrWhiteSpace(detail.Checkpoints.Intro))
            {
                CheckpointsIntroText.Text = detail.Checkpoints.Intro;
                CheckpointsIntroText.Visibility = Visibility.Visible;
            }
            else
            {
                CheckpointsIntroText.Visibility = Visibility.Collapsed;
            }
            CheckpointsItemsControl.ItemsSource = detail.Checkpoints.Items;
        }
        else
        {
            CheckpointsCard.Visibility = Visibility.Collapsed;
            CheckpointsItemsControl.ItemsSource = null;
        }

        RebuildDisplayMessages(scrollToEnd: true);
    }

    private void RebuildDisplayMessages(bool scrollToEnd)
    {
        if (_viewedDetail == null) return;
        var opts = GetCurrentCopyOptions();
        bool isSubagentView = _viewedDetail != _mainChatDetail;

        IEnumerable<ChatMessage> source = _viewedDetail.Messages;
        if (opts.HideToolOnlyTurns)
        {
            source = source.Where(m => m.IsUser || !string.IsNullOrWhiteSpace(m.Text) || (opts.IncludeMedia && m.HasMedia));
        }

        _displayMessages.Clear();
        foreach (var msg in source)
        {
            var item = new MessageDisplayItem(msg);
            item.ApplyDisplayOptions(opts);
            _displayMessages.Add(item);
        }

        var metaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(_viewedDetail.Summary.Model)) metaParts.Add(_viewedDetail.Summary.Model);
        if (opts.HideToolOnlyTurns && _displayMessages.Count != _viewedDetail.Messages.Count)
            metaParts.Add($"{_displayMessages.Count} msgs ({_viewedDetail.Messages.Count} total)");
        else
            metaParts.Add($"{_viewedDetail.Messages.Count} msgs");
        if (!isSubagentView && _viewedDetail.Subagents.Count > 0)
            metaParts.Add($"{_viewedDetail.Subagents.Count} subagent{(_viewedDetail.Subagents.Count == 1 ? "" : "s")}");
        ActiveChatMetaText.Text = string.Join(" · ", metaParts);

        EmptyStateText.Visibility = _displayMessages.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_displayMessages.Count == 0)
            EmptyStateText.Text = _viewedDetail.Messages.Count > 0
                ? "All turns in this chat are tool-only. Turn off 'Hide tool-only turns' to view them."
                : "No messages in this chat.";

        UpdateSelectionUI();

        if (scrollToEnd && _displayMessages.Count > 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_displayMessages.Count > 0)
                    MessagesListBox.ScrollIntoView(_displayMessages[^1]);
            });
        }
    }

    private void PopulateMemoriesPanel(ChatDetail mainDetail)
    {
        if (mainDetail.Memories.Count > 0)
        {
            MemoriesSection.Visibility = Visibility.Visible;
            MemoriesHeaderText.Text = $"Memories ({mainDetail.Memories.Count})";
            ChatMemoriesListControl.ItemsSource = mainDetail.Memories;
        }
        else
        {
            MemoriesSection.Visibility = Visibility.Collapsed;
            ChatMemoriesListControl.ItemsSource = null;
        }
    }

    private void PopulateSubagentsPanel(ChatDetail mainDetail)
    {
        if (mainDetail.Subagents.Count > 0)
        {
            SubagentsSection.Visibility = Visibility.Visible;
            SubagentsHeaderText.Text = $"Subagents ({mainDetail.Subagents.Count})";
            SubagentsListControl.ItemsSource = mainDetail.Subagents;
        }
        else
        {
            SubagentsSection.Visibility = Visibility.Collapsed;
            SubagentsListControl.ItemsSource = null;
        }
    }

    private void ClearLoadedChat(string message)
    {
        _mainChatDetail = null;
        _viewedDetail = null;
        _displayMessages.Clear();
        ActiveChatTitleText.Text = "No chat selected";
        ActiveChatMetaText.Text = "";
        CheckpointsCard.Visibility = Visibility.Collapsed;
        MemoriesSection.Visibility = Visibility.Collapsed;
        SubagentsSection.Visibility = Visibility.Collapsed;
        BackToMainBtn.Visibility = Visibility.Collapsed;
        EmptyStateText.Text = message;
        EmptyStateText.Visibility = Visibility.Visible;
        UpdateSelectionUI();
    }

    private CopyOptions GetCurrentCopyOptions()
    {
        var verb = VerbMessagesRadio.IsChecked == true
            ? VerbosityLevel.MessagesOnly
            : (VerbFullRadio.IsChecked == true ? VerbosityLevel.Full : VerbosityLevel.ToolsSummarized);

        var fmt = FmtPlainRadio.IsChecked == true ? ExportFormat.PlainText
            : FmtJsonRadio.IsChecked == true ? ExportFormat.Json
            : FmtHtmlRadio.IsChecked == true ? ExportFormat.Html
            : ExportFormat.Markdown;

        return new CopyOptions
        {
            Verbosity = verb,
            Format = fmt,
            HideToolOnlyTurns = OptHideToolOnly.IsChecked == true,
            IncludeCheckpoints = OptCheckpoints.IsChecked == true,
            IncludeMemories = OptMemories.IsChecked == true,
            IncludeMedia = OptMedia.IsChecked == true,
            CopyThinking = OptThinking.IsChecked == true,
            IncludeHandoffHeader = OptHandoffHeader.IsChecked == true,
            SubagentLastN = _subagentLastN
        };
    }

    private void HideToolOnlyChanged(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        RebuildDisplayMessages(scrollToEnd: false);
        KeepSelectionInView();
    }

    private void OptionChanged(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        var opts = GetCurrentCopyOptions();
        foreach (var item in _displayMessages)
            item.ApplyDisplayOptions(opts);
        UpdateSelectionUI();
        KeepSelectionInView();
    }

    private void KeepSelectionInView()
    {
        var anchor = _displayMessages.FirstOrDefault(m => m.IsSelected);
        if (anchor != null)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_displayMessages.Contains(anchor))
                    MessagesListBox.ScrollIntoView(anchor);
            });
        }
    }

    private void SubN_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && int.TryParse(rb.Tag?.ToString(), out var n))
            _subagentLastN = n;
    }

    private void MessageItem_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (OptSelectMode.IsChecked != true) return;
        if (sender is not FrameworkElement fe || fe.DataContext is not MessageDisplayItem clicked) return;

        int idx = _displayMessages.IndexOf(clicked);
        if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift && _lastClickedMessageIndex >= 0 && idx >= 0)
        {
            int from = Math.Min(_lastClickedMessageIndex, idx);
            int to = Math.Max(_lastClickedMessageIndex, idx);
            bool targetState = !clicked.IsSelected;
            for (int i = from; i <= to; i++)
                _displayMessages[i].IsSelected = targetState;
        }
        else
        {
            clicked.IsSelected = !clicked.IsSelected;
        }

        _lastClickedMessageIndex = idx;
        UpdateSelectionUI();
    }

    private void UpdateSelectionUI()
    {
        int selCount = _displayMessages.Count(m => m.IsSelected);
        if (selCount > 0)
        {
            SelectionPillBorder.Background = (Brush)FindResource("SelectedBgBrush");
            SelectionPillBorder.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#34414F"));
            SelectionPillText.Foreground = (Brush)FindResource("Ink1Brush");
            SelectionPillText.Text = $"{selCount} selected";
            ClearSelBtn.Visibility = Visibility.Visible;
            CopyPrimaryLabel.Text = $"Copy selected ({selCount})";
        }
        else
        {
            SelectionPillBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#141414"));
            SelectionPillBorder.BorderBrush = (Brush)FindResource("BorderRuleBrush");
            SelectionPillText.Foreground = (Brush)FindResource("Ink3Brush");
            SelectionPillText.Text = "Click messages to select";
            ClearSelBtn.Visibility = Visibility.Collapsed;
            CopyPrimaryLabel.Text = "Copy chat";
        }
    }

    private async Task<List<(SubagentInfo Info, ChatDetail Detail)>> LoadIncludedSubagentsAsync()
    {
        var result = new List<(SubagentInfo, ChatDetail)>();
        if (_activeProvider == null || _mainChatDetail == null || _viewedDetail != _mainChatDetail)
            return result;

        var checkedSubs = _mainChatDetail.Subagents.Where(s => s.IsIncluded).ToList();
        if (checkedSubs.Count == 0) return result;

        var provider = _activeProvider;
        return await Task.Run(() =>
        {
            var list = new List<(SubagentInfo, ChatDetail)>();
            foreach (var sub in checkedSubs)
            {
                var detail = provider.LoadSubagent(sub);
                if (detail.Messages.Count > 0)
                    list.Add((sub, detail));
            }
            return list;
        });
    }

    private async Task CopyMessagesAsync(IReadOnlyList<ChatMessage> slice, string labelPrefix)
    {
        if (_viewedDetail == null)
        {
            ShowToast("Select a chat first.");
            return;
        }

        var opts = GetCurrentCopyOptions();
        var subs = await LoadIncludedSubagentsAsync();
        var mems = GetIncludedChatMemories(opts);
        var output = TranscriptFormatter.Format(_viewedDetail, slice, subs, opts, mems);

        try
        {
            Clipboard.SetText(output);
            var extras = new List<string>();
            if (mems.Count > 0) extras.Add($"{mems.Count} mem");
            if (subs.Count > 0) extras.Add($"{subs.Count} sub");
            var extraNote = extras.Count > 0 ? $" + {string.Join(", ", extras)}" : "";
            var approxTokens = Math.Max(1, output.Length / 4);
            ShowToast($"{labelPrefix} ({slice.Count} msg{(slice.Count == 1 ? "" : "s")}{extraNote} · ~{approxTokens:N0} tok)");
        }
        catch (Exception ex)
        {
            ShowToast($"Clipboard error: {ex.Message}");
        }
    }

    private List<MemoryItem> GetIncludedChatMemories(CopyOptions opts)
    {
        if (!opts.IncludeMemories || _mainChatDetail == null || _viewedDetail != _mainChatDetail)
            return new List<MemoryItem>();
        return _mainChatDetail.Memories.Where(m => m.IsIncluded).ToList();
    }

    private async void QuickCopyLast_Click(object sender, RoutedEventArgs e)
    {
        if (_viewedDetail == null || sender is not Button btn || !int.TryParse(btn.Tag?.ToString(), out var n))
            return;
        var slice = _displayMessages.TakeLast(n).Select(m => m.Source).ToList();
        await CopyMessagesAsync(slice, $"Copied last {slice.Count}");
    }

    private async void CopyCustomLast_Click(object sender, RoutedEventArgs e)
    {
        if (_viewedDetail == null) return;
        if (!int.TryParse(CustomLastBox.Text.Trim(), out var n) || n <= 0)
        {
            ShowToast("Enter a positive number.");
            return;
        }
        var slice = _displayMessages.TakeLast(n).Select(m => m.Source).ToList();
        await CopyMessagesAsync(slice, $"Copied last {slice.Count}");
    }

    private async void CopyFromLastUser_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out var n))
            await SelectAndCopyFromLastUserTurnsAsync(n);
    }

    private async void CopyFromCustomUser_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(CustomUserTurnsBox.Text.Trim(), out var n) || n <= 0)
        {
            ShowToast("Enter a positive number of user turns.");
            return;
        }
        await SelectAndCopyFromLastUserTurnsAsync(n);
    }

    private async Task SelectAndCopyFromLastUserTurnsAsync(int userTurnCount)
    {
        if (_viewedDetail == null)
        {
            ShowToast("Select a chat first.");
            return;
        }

        // Clean user-facing mode: hide tool-only turns, messages only, no thinking
        _isInitialized = false;
        OptHideToolOnly.IsChecked = true;
        VerbMessagesRadio.IsChecked = true;
        OptThinking.IsChecked = false;
        _isInitialized = true;

        RebuildDisplayMessages(scrollToEnd: false);

        if (_displayMessages.Count == 0)
        {
            ShowToast("No text messages found in this chat.");
            return;
        }

        // Find the Nth-from-last user message in the visible list
        int startIndex = 0;
        int userHits = 0;
        for (int i = _displayMessages.Count - 1; i >= 0; i--)
        {
            if (_displayMessages[i].IsUser)
            {
                userHits++;
                startIndex = i;
                if (userHits >= userTurnCount) break;
            }
        }

        // Highlight all messages from that user turn to the end
        for (int i = 0; i < _displayMessages.Count; i++)
            _displayMessages[i].IsSelected = i >= startIndex;

        UpdateSelectionUI();
        MessagesListBox.ScrollIntoView(_displayMessages[startIndex]);

        var slice = _displayMessages.Skip(startIndex).Select(m => m.Source).ToList();
        var label = userHits > 0
            ? $"Copied from last {userHits} user msg{(userHits == 1 ? "" : "s")}"
            : "Copied clean messages";
        await CopyMessagesAsync(slice, label);
    }

    private async void CopyPrimaryBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_viewedDetail == null) return;
        var selected = _displayMessages.Where(m => m.IsSelected).Select(m => m.Source).ToList();
        if (selected.Count > 0)
            await CopyMessagesAsync(selected, "Copied selected");
        else
            await CopyMessagesAsync(_displayMessages.Select(m => m.Source).ToList(), "Copied chat");
    }

    private async void CopyWholeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_viewedDetail == null) return;
        var list = _displayMessages.Select(m => m.Source).ToList();
        await CopyMessagesAsync(list, "Copied whole chat");
    }

    private async void ExportBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_viewedDetail == null) return;
        var opts = GetCurrentCopyOptions();
        var selected = _displayMessages.Where(m => m.IsSelected).Select(m => m.Source).ToList();
        var slice = selected.Count > 0 ? selected : _displayMessages.Select(m => m.Source).ToList();
        var subs = await LoadIncludedSubagentsAsync();
        var mems = GetIncludedChatMemories(opts);
        var output = TranscriptFormatter.Format(_viewedDetail, slice, subs, opts, mems);

        var (ext, filter) = opts.Format switch
        {
            ExportFormat.PlainText => ("txt", "Text files (*.txt)|*.txt"),
            ExportFormat.Json => ("json", "JSON files (*.json)|*.json"),
            ExportFormat.Html => ("html", "HTML files (*.html)|*.html"),
            _ => ("md", "Markdown files (*.md)|*.md")
        };

        var safeName = string.Concat(_viewedDetail.Summary.Title.Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? '-' : c)).Trim();
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "chat-transcript";

        var dlg = new SaveFileDialog
        {
            FileName = $"{safeName}.{ext}",
            Filter = $"{filter}|All files (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
        {
            await File.WriteAllTextAsync(dlg.FileName, output);
            ShowToast($"Exported {System.IO.Path.GetFileName(dlg.FileName)}");
        }
    }

    private async void InspectSubagent_Click(object sender, RoutedEventArgs e)
    {
        if (_activeProvider == null || sender is not Button btn || btn.Tag is not SubagentInfo sub) return;
        var provider = _activeProvider;
        ActiveChatMetaText.Text = "Loading subagent…";
        var detail = await Task.Run(() => provider.LoadSubagent(sub));
        DisplayChatDetail(detail, isSubagentView: true);
    }

    private void BackToMainBtn_Click(object sender, RoutedEventArgs e)
    {
        MemoriesBrowserPanel.Visibility = Visibility.Collapsed;
        if (_mainChatDetail != null)
            DisplayChatDetail(_mainChatDetail, isSubagentView: false);
    }

    private async void AppMemoriesBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_activeProvider == null) return;
        var provider = _activeProvider;
        var mems = await Task.Run(() => provider.ListGlobalMemories());
        ShowMemoriesBrowser(mems, $"{provider.Info.Name} Memories");
    }

    private async void AllMemoriesBtn_Click(object sender, RoutedEventArgs e)
    {
        var all = await Task.Run(() => _providers.SelectMany(p => p.ListGlobalMemories()).OrderByDescending(m => m.LastUpdated).ToList());
        ShowMemoriesBrowser(all, "All Apps Memories");
    }

    private void InspectMemory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not MemoryItem mem) return;
        ShowMemoriesBrowser(new List<MemoryItem> { mem }, $"Memory: {mem.Title}");
    }

    private void ShowMemoriesBrowser(List<MemoryItem> memories, string title)
    {
        _browserMemories = memories;
        _browserMemoriesTitle = title;
        MemoriesBrowserListBox.ItemsSource = _browserMemories;
        MemoriesBrowserPanel.Visibility = Visibility.Visible;
        CheckpointsCard.Visibility = Visibility.Collapsed;
        BackToMainBtn.Visibility = _mainChatDetail != null ? Visibility.Visible : Visibility.Collapsed;
        ActiveChatTitleText.Text = title;
        ActiveChatMetaText.Text = $"{memories.Count} item{(memories.Count == 1 ? "" : "s")}";
        EmptyStateText.Visibility = memories.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (memories.Count == 0) EmptyStateText.Text = $"No local memories found for {title}.";
        UpdateBrowserMemoriesSummary();
    }

    private void UpdateBrowserMemoriesSummary()
    {
        int sel = _browserMemories.Count(m => m.IsIncluded);
        MemoriesBrowserSummaryText.Text = $"{sel} of {_browserMemories.Count} selected";
    }

    private void BrowserMemoryItem_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && FindAncestor<CheckBox>(dep) != null)
        {
            UpdateBrowserMemoriesSummary();
            return;
        }
        if (sender is FrameworkElement fe && fe.DataContext is MemoryItem mem)
        {
            mem.IsIncluded = !mem.IsIncluded;
            UpdateBrowserMemoriesSummary();
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current != null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private void BrowserMemoriesAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var m in _browserMemories) m.IsIncluded = true;
        UpdateBrowserMemoriesSummary();
    }

    private void BrowserMemoriesNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var m in _browserMemories) m.IsIncluded = false;
        UpdateBrowserMemoriesSummary();
    }

    private void CopyBrowserMemories_Click(object sender, RoutedEventArgs e)
    {
        var selected = _browserMemories.Where(m => m.IsIncluded).ToList();
        if (selected.Count == 0) selected = _browserMemories;
        if (selected.Count == 0) { ShowToast("No memories to copy."); return; }

        var opts = GetCurrentCopyOptions();
        var text = TranscriptFormatter.FormatMemoriesOnly(selected, opts.Format, _browserMemoriesTitle);
        Clipboard.SetText(text);
        ShowToast($"Copied {selected.Count} memor{(selected.Count == 1 ? "y" : "ies")} (~{Math.Max(1, text.Length / 4):N0} tok)");
    }

    private void ChatMemoriesSelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (_mainChatDetail == null) return;
        foreach (var m in _mainChatDetail.Memories) m.IsIncluded = true;
    }

    private void ChatMemoriesSelectNone_Click(object sender, RoutedEventArgs e)
    {
        if (_mainChatDetail == null) return;
        foreach (var m in _mainChatDetail.Memories) m.IsIncluded = false;
    }

    private void CopyChatMemoriesOnly_Click(object sender, RoutedEventArgs e)
    {
        if (_mainChatDetail == null) return;
        var selected = _mainChatDetail.Memories.Where(m => m.IsIncluded).ToList();
        if (selected.Count == 0) { ShowToast("Check at least one memory first."); return; }

        var opts = GetCurrentCopyOptions();
        var text = TranscriptFormatter.FormatMemoriesOnly(selected, opts.Format, $"{_mainChatDetail.Summary.Title} — Memories");
        Clipboard.SetText(text);
        ShowToast($"Copied {selected.Count} memor{(selected.Count == 1 ? "y" : "ies")} (~{Math.Max(1, text.Length / 4):N0} tok)");
    }

    private void SubagentsSelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (_mainChatDetail == null) return;
        foreach (var s in _mainChatDetail.Subagents) s.IsIncluded = true;
    }

    private void SubagentsSelectNone_Click(object sender, RoutedEventArgs e)
    {
        if (_mainChatDetail == null) return;
        foreach (var s in _mainChatDetail.Subagents) s.IsIncluded = false;
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _displayMessages) item.IsSelected = false;
        UpdateSelectionUI();
    }

    private void ToggleCheckpointsBtn_Click(object sender, RoutedEventArgs e)
    {
        bool visible = CheckpointsBodyPanel.Visibility == Visibility.Visible;
        CheckpointsBodyPanel.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        ToggleCheckpointsBtn.Content = visible ? "Show" : "Hide";
    }

    private void ScrollToBottomBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_displayMessages.Count > 0)
            MessagesListBox.ScrollIntoView(_displayMessages[^1]);
    }

    private void ScrollAppsLeft_Click(object sender, RoutedEventArgs e)
        => AppScrollViewer.ScrollToHorizontalOffset(Math.Max(0, AppScrollViewer.HorizontalOffset - 120));

    private void ScrollAppsRight_Click(object sender, RoutedEventArgs e)
        => AppScrollViewer.ScrollToHorizontalOffset(AppScrollViewer.HorizontalOffset + 120);

    private void AppScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        AppScrollViewer.ScrollToHorizontalOffset(AppScrollViewer.HorizontalOffset - e.Delta * 0.5);
        e.Handled = true;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyChatFilter();

    private async void RefreshBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_activeProvider != null)
        {
            _chatCache.Remove(_activeProvider.Info.Id);
            await SelectProviderAsync(_activeProvider, forceRefresh: true);
            ShowToast($"Refreshed {_activeProvider.Info.Name}");
        }
    }

    private void ShowToast(string message)
    {
        ToastText.Text = message;
        ToastBorder.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void MinBtn_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaxBtn_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();
}
