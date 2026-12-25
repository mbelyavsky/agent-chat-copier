using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using ChatCopier.Models;
using ChatCopier.Providers;
using ChatCopier.Services;

namespace ChatCopier;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Contains("--smoke-test"))
        {
            RunSmokeTest();
            Shutdown(0);
            return;
        }
        base.OnStartup(e);
        var main = new MainWindow();
        MainWindow = main;
        main.Show();
    }

    private static void RunSmokeTest()
    {
        var providers = new IChatProvider[]
        {
            new AntigravityProvider(),
            new ClaudeProvider(),
            new CursorProvider(),
            new CodexProvider(),
            new OpenCodeProvider(),
            new PiAgentProvider(),
            new DshProvider()
        };

        var lines = new List<string>();
        foreach (var p in providers)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var chats = p.ListChats(20);
            var globalMems = p.ListGlobalMemories();
            var listMs = sw.ElapsedMilliseconds;
            lines.Add($"[{p.Info.Name}] available={p.Info.IsAvailable} listed={chats.Count} globalMemories={globalMems.Count} ({listMs}ms)");
            if (chats.Count > 0)
            {
                // Prefer a chat with subagents if one exists in the top 10, else the latest
                var pick = chats.Take(10).FirstOrDefault(c => c.SubagentCount > 0) ?? chats[0];
                sw.Restart();
                var detail = p.LoadChat(pick);
                var loadMs = sw.ElapsedMilliseconds;
                int cpCount = detail.Checkpoints?.Items.Count ?? 0;
                lines.Add($"  Loaded '{detail.Summary.Title}' -> {detail.Messages.Count} msgs, {cpCount} checkpoints, {detail.Memories.Count} memories, {detail.Subagents.Count} subagents ({loadMs}ms)");

                var subDetails = new List<(SubagentInfo, ChatDetail)>();
                foreach (var sub in detail.Subagents.Take(2))
                {
                    var sd = p.LoadSubagent(sub);
                    subDetails.Add((sub, sd));
                    lines.Add($"    Subagent '{sub.DisplayTitle}' -> {sd.Messages.Count} msgs, {sd.Checkpoints?.Items.Count ?? 0} checkpoints");
                }

                var md = TranscriptFormatter.Format(detail, detail.Messages.TakeLast(3).ToList(), subDetails, new CopyOptions
                {
                    Verbosity = VerbosityLevel.ToolsSummarized,
                    Format = ExportFormat.Markdown,
                    IncludeCheckpoints = true,
                    SubagentLastN = 2
                });
                lines.Add($"  Sample handoff MD: {md.Length} chars");
            }
        }

        var outPath = Path.Combine(AppContext.BaseDirectory, "smoke-test-report.txt");
        File.WriteAllLines(outPath, lines);
    }
}
