using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;

namespace CodexPet;

public static class DesktopIntegration
{
    public static IEnumerable<string> DesktopCandidatesFromCli(string cliPath)
    {
        if (string.IsNullOrWhiteSpace(cliPath)) yield break;
        string? directory;
        try { directory = Path.GetDirectoryName(Path.GetFullPath(cliPath.Trim('"'))); }
        catch { yield break; }
        // resources/codex.exe is the CLI. Its sibling in app/ is the desktop launcher.
        if (!string.Equals(Path.GetFileName(directory), "resources", StringComparison.OrdinalIgnoreCase)) yield break;
        string? appDirectory = Path.GetDirectoryName(directory);
        if (appDirectory is null) yield break;
        // Current Windows packages register ChatGPT.exe as the desktop entry point.
        // Codex.exe remains a compatibility launcher on these installations.
        yield return Path.Combine(appDirectory, "ChatGPT.exe");
        yield return Path.Combine(appDirectory, "Codex.exe");
    }

    public static string? FirstExisting(IEnumerable<string> candidates, Func<string, bool> exists)
        => candidates.Distinct(StringComparer.OrdinalIgnoreCase).FirstOrDefault(exists);

    public static string FindDesktopExecutable()
    {
        string? configured = Environment.GetEnvironmentVariable("CODEX_DESKTOP_BIN");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (File.Exists(configured)) return Path.GetFullPath(configured);
            throw new FileNotFoundException("設定的 Codex 桌面程式不存在，請檢查 CODEX_DESKTOP_BIN。");
        }
        var candidates = new List<string>();
        if (Environment.GetEnvironmentVariable("CODEX_BIN") is string cli) candidates.AddRange(DesktopCandidatesFromCli(cli));
        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try { candidates.AddRange(DesktopCandidatesFromCli(Path.Combine(entry.Trim('"'), "codex.exe"))); } catch { }
        }
        // Prefer a running installation if PATH does not expose the bundled CLI.
        foreach (string name in new[] { "ChatGPT", "Codex" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    try
                    {
                        string? executable = process.MainModule?.FileName;
                        if (executable is null) continue;
                        string? directory = Path.GetDirectoryName(executable);
                        if (string.Equals(Path.GetFileName(directory), "resources", StringComparison.OrdinalIgnoreCase)) continue;
                        if (File.Exists(Path.Combine(directory!, "resources", "app.asar"))) candidates.Add(executable);
                    }
                    catch { }
                }
            }
        }
        foreach (string root in new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps") })
        {
            try
            {
                foreach (string package in Directory.EnumerateDirectories(root, "OpenAI.Codex_*").OrderDescending())
                {
                    candidates.Add(Path.Combine(package, "app", "ChatGPT.exe"));
                    candidates.Add(Path.Combine(package, "app", "Codex.exe"));
                }
            }
            catch { }
        }
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        candidates.Add(Path.Combine(local, "Programs", "Codex", "Codex.exe"));
        candidates.Add(Path.Combine(local, "Programs", "ChatGPT", "ChatGPT.exe"));
        return FirstExisting(candidates, File.Exists)
            ?? throw new FileNotFoundException("找不到 Codex 桌面程式。請先開啟 Codex，再重試；草稿仍然保留。");
    }

    public static ProcessStartInfo CreateLaunchInfo(string executable, string threadId)
    {
        if (!Guid.TryParseExact(threadId, "D", out _)) throw new ArgumentException("聊天識別碼無效，已停止開啟。");
        var start = new ProcessStartInfo { FileName = executable, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(executable)! };
        start.ArgumentList.Add("codex://threads/" + threadId);
        return start;
    }

    public static string FindBundledCliExecutable()
    {
        string desktop = FindDesktopExecutable();
        string cli = Path.Combine(Path.GetDirectoryName(desktop)!, "resources", "codex.exe");
        return File.Exists(cli) ? cli : throw new FileNotFoundException("這個桌面安裝目錄沒有 Codex 連線程式。");
    }

    public static async Task CopyWithRetryAsync(string text, Action<string> copy, Func<string> read, Func<int, Task> delay, int attempts = 8)
    {
        Exception? lastError = null;
        for (int i = 0; i < attempts; i++)
        {
            try
            {
                copy(text);
                if (read() == text) return;
                lastError = new InvalidOperationException("剪貼簿內容未能確認。");
            }
            catch (ExternalException e) { lastError = e; }
            if (i + 1 < attempts) await delay(100 + i * 30);
        }
        throw new InvalidOperationException("剪貼簿正被占用，草稿未能複製。請選取回覆文字後按 Ctrl+C，再按「在 Codex 開啟」。", lastError);
    }

    public static Task CopyDraftAsync(string text) => CopyWithRetryAsync(text,
        value => Clipboard.SetText(value, TextDataFormat.UnicodeText),
        () => Clipboard.GetText(TextDataFormat.UnicodeText),
        milliseconds => Task.Delay(milliseconds));

    public static async Task<string> OpenChatAsync(string threadId)
    {
        string executable = FindDesktopExecutable();
        var start = CreateLaunchInfo(executable, threadId);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Windows 未能啟動 Codex 桌面程式。");
        var exited = process.WaitForExitAsync();
        if (await Task.WhenAny(exited, Task.Delay(900)) == exited && process.ExitCode != 0)
            throw new InvalidOperationException($"Codex 啟動器回傳錯誤 {process.ExitCode}。請先開啟 Codex，再重試。");
        return executable;
    }

    public static bool HasProtocolHandler()
    {
        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey(@"codex\shell\open\command");
            return key?.GetValue(null) is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch { return false; }
    }

    public static void WriteReport(string file, object result)
    {
        string fullPath = Path.GetFullPath(file);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
    }
}
