using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace CodexPet;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "--check-desktop-integration")
        {
            try { DesktopIntegrationChecks.Run(args[1]); }
            catch (Exception e) { DesktopIntegration.WriteReport(args[1], new { error = e.ToString() }); Environment.ExitCode = 1; }
            return;
        }
        if (args.Length >= 3 && args[0] == "--verify-open-chat")
        {
            try { string executable = DesktopIntegration.OpenChatAsync(args[1]).GetAwaiter().GetResult(); DesktopIntegration.WriteReport(args[2], new { launchRequested = true, threadId = args[1], executable }); }
            catch (Exception e) { DesktopIntegration.WriteReport(args[2], new { launchRequested = false, error = e.ToString() }); Environment.ExitCode = 1; }
            return;
        }
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/CodexPet;component/Theme.xaml", UriKind.Relative) });
        app.DispatcherUnhandledException += (_, e) => {
            try { Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "data")); File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "data", "error.log"), e.Exception + Environment.NewLine); } catch { }
            MessageBox.Show("小寵物遇到問題：\n" + e.Exception.Message, "Momo", MessageBoxButton.OK, MessageBoxImage.Information);
            e.Handled = true;
        };
        if (args.Length >= 2 && args[0] == "--check-send-flow")
        {
            try { SendFlowChecks.Run(args[1]); }
            catch (Exception e) { DesktopIntegration.WriteReport(args[1], new { error = e.ToString() }); Environment.ExitCode = 1; }
            return;
        }
        if (args.Length >= 2 && args[0] == "--check-search-flow")
        {
            try { SearchFlowChecks.Run(args[1]); }
            catch (Exception e) { DesktopIntegration.WriteReport(args[1], new { error = e.ToString() }); Environment.ExitCode = 1; }
            return;
        }
        if (args.Contains("--smoke-test"))
        {
            var controller = new PetController(true);
            controller.LoadPreview();
            int usageFileIndex = Array.IndexOf(args, "--usage-data");
            if (usageFileIndex >= 0 && usageFileIndex + 1 < args.Length)
            {
                controller.Usage = JsonSerializer.Deserialize<UsageInfo>(File.ReadAllText(args[usageFileIndex + 1]), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
                controller.Update();
            }
            controller.Panel.RenderPreview(args.Length > 1 ? args[1] : Path.Combine(AppContext.BaseDirectory, "preview.png"));
            controller.Pet.RenderPreview(args.Length > 2 ? args[2] : Path.Combine(AppContext.BaseDirectory, "pet-preview.png"));
            controller.Dispose();
            return;
        }
        using var mutex = new Mutex(true, "Local\\MomoCodexPetPrototype", out bool created);
        if (!created) { MessageBox.Show("Momo 已經在桌面上囉。請點擊小寵物開啟面板。", "Momo"); return; }
        var main = new PetController(false);
        app.Exit += (_, _) => main.Dispose();
        main.Pet.Show();
        main.Start();
        app.Run();
    }
}

public sealed class SavedState
{
    public string SelectedId { get; set; } = "";
    public Dictionary<string, string> Drafts { get; set; } = new();
    public double PetLeft { get; set; } = -1;
    public double PetTop { get; set; } = -1;
    public HashSet<string> UncertainThreads { get; set; } = new();
}
public sealed class ChatMessage
{
    public string Role { get; set; } = "";
    public string Text { get; set; } = "";
}
public sealed class ChatInfo
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Cwd { get; set; } = "";
    public string Status { get; set; } = "idle";
    public string Model { get; set; } = "";
    public string Provider { get; set; } = "";
    public List<ChatMessage> Messages { get; set; } = new();
    public string StateLabel => Status switch { "working" => "工作中", "completed" => "已完成", "failed" => "發生問題", "interrupted" => "已中斷", _ => "待機" };
}
public sealed record Notice(string ThreadId, string Title, string Text, string Key, bool Demo = false);
public sealed record PendingSend(string RequestId, string ThreadId, string Text);

public sealed class PetController : IDisposable
{
    static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };
    public readonly PetWindow Pet;
    public readonly PanelWindow Panel;
    public SavedState State = new();
    public List<ChatInfo> Chats = new();
    public readonly HashSet<string> Unread = new();
    public readonly HashSet<string> Uncertain = new();
    public readonly Dictionary<string, PendingSend> Pending = new();
    public readonly HashSet<string> Opening = new();
    public readonly List<Notice> Notices = new();
    public readonly Dictionary<string, string> ThreadFeedback = new();
    readonly Dictionary<string, string> queuedRequests = new();
    public UsageInfo Usage = new();
    public string Connection = "正在讀取本機 Codex 聊天…";
    public string? DemoState;
    public string SelectedId => State.SelectedId;
    public ChatInfo? Selected => Chats.FirstOrDefault(x => x.Id == SelectedId);
    readonly string dataDir = Path.Combine(AppContext.BaseDirectory, "data");
    readonly bool preview;
    readonly BitmapSource[] sprites = new BitmapSource[4];
    readonly DispatcherTimer saveTimer;
    Process? bridge;
    bool disposed;

    public PetController(bool preview)
    {
        this.preview = preview;
        if (!preview)
        {
            try { State = JsonSerializer.Deserialize<SavedState>(File.ReadAllText(Path.Combine(dataDir, "state.json")), JsonOptions) ?? new(); } catch { }
            Uncertain.UnionWith(State.UncertainThreads);
        }
        var image = new BitmapImage();
        image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.UriSource = new Uri(Path.Combine(AppContext.BaseDirectory, "assets", "momo-sprites.png")); image.EndInit(); image.Freeze();
        for (int i = 0; i < 4; i++)
        {
            var crop = new CroppedBitmap(image, new Int32Rect(i % 2 * (image.PixelWidth / 2), i / 2 * (image.PixelHeight / 2), image.PixelWidth / 2, image.PixelHeight / 2));
            crop.Freeze(); sprites[i] = crop;
        }
        Pet = new PetWindow(this);
        Panel = new PanelWindow(this);
        saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        saveTimer.Tick += (_, _) => { saveTimer.Stop(); Save(); };
    }
    public ImageSource Sprite(string state) => sprites[state switch { "working" => 1, "completed" => 2, "waiting" => 3, _ => 0 }];
    public string Draft(string id) => State.Drafts.GetValueOrDefault(id, "");
    public void SetDraft(string id, string text) { if (string.IsNullOrEmpty(id)) return; State.Drafts[id] = text; saveTimer.Stop(); saveTimer.Start(); }
    public void Select(string id)
    {
        State.SelectedId = id; Unread.Remove(id); Save(); Update();
    }
    public void OpenPanel(string? id = null)
    {
        if (!string.IsNullOrEmpty(id) && Chats.Any(x => x.Id == id)) Select(id);
        Panel.Show(); if (Panel.WindowState == WindowState.Minimized) Panel.WindowState = WindowState.Normal;
        Panel.Activate(); Update();
    }
    public void Start()
    {
        try
        {
            Directory.CreateDirectory(dataDir);
            var start = new ProcessStartInfo { FileName = FindNode(), WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CODEX_BIN")))
            {
                // Explorer-launched apps may not inherit the Codex desktop terminal's PATH.
                try { start.Environment["CODEX_BIN"] = DesktopIntegration.FindBundledCliExecutable(); } catch { }
            }
            start.ArgumentList.Add("--no-warnings"); start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "bridge", "bridge.mjs"));
            bridge = new Process { StartInfo = start, EnableRaisingEvents = true };
            bridge.OutputDataReceived += (_, e) => {
                if (e.Data is null) return;
                try { var row = JsonDocument.Parse(e.Data).RootElement.Clone(); Application.Current.Dispatcher.BeginInvoke(() => Handle(row)); } catch { }
            };
            bridge.ErrorDataReceived += (_, e) => { if (e.Data is not null) { try { File.AppendAllText(Path.Combine(dataDir, "bridge.log"), e.Data + Environment.NewLine); } catch { } } };
            bridge.Exited += (_, _) => Application.Current.Dispatcher.BeginInvoke(() => { if (!disposed) HandleBridgeExit(); });
            bridge.Start(); bridge.BeginOutputReadLine(); bridge.BeginErrorReadLine();
        }
        catch (Exception e) { Connection = "無法啟動連線：" + e.Message; Update(); }
    }
    static string FindNode()
    {
        if (Environment.GetEnvironmentVariable("NODE_BIN") is string configured && File.Exists(configured)) return configured;
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try { var file = Path.Combine(dir.Trim('"'), "node.exe"); if (File.Exists(file)) return file; } catch { }
        }
        foreach (string file in new[] { @"D:\Nodejs\node.exe", @"C:\Program Files\nodejs\node.exe" }) if (File.Exists(file)) return file;
        throw new FileNotFoundException("需要 Node.js 22.13 以上版本（建議 24）；可設定 NODE_BIN 指定 node.exe。");
    }
    public void Write(object row)
    {
        if (bridge is null || bridge.HasExited) throw new InvalidOperationException("聊天連接程式尚未就緒，請重新啟動小寵物。");
        bridge.StandardInput.WriteLine(JsonSerializer.Serialize(row)); bridge.StandardInput.Flush();
    }
    internal void Handle(JsonElement row)
    {
        string type = Get(row, "type");
        if (type == "snapshot")
        {
            Chats = JsonSerializer.Deserialize<List<ChatInfo>>(row.GetProperty("threads").GetRawText(), JsonOptions) ?? new();
            string warning = Get(row, "warning");
            Connection = warning.Length > 0 ? warning : $"本機 Codex · {Chats.Count} 個聊天 · 每 2.5 秒更新" + (Get(row, "mode") == "fallback" ? " · 紀錄模式" : "");
        }
        else if (type == "usage")
        {
            Usage = JsonSerializer.Deserialize<UsageInfo>(row.GetProperty("usage").GetRawText(), JsonOptions) ?? new();
        }
        else if (type == "notification")
        {
            string id = Get(row, "threadId"), state = Get(row, "status"), key = id + ":" + Get(row, "key");
            if (!Notices.Any(x => x.Key == key))
            {
                string label = state switch { "failed" => "工作發生問題", "interrupted" => "工作已中斷", _ => "Codex 完成了" };
                Notices.Insert(0, new Notice(id, Get(row, "title"), label, key));
                if (Notices.Count > 30) Notices.RemoveAt(30);
                Unread.Add(id);
            }
        }
        else if (type is "sendAccepted" or "sendFailed")
        {
            string id = Get(row, "threadId"), requestId = Get(row, "requestId");
            if (!Pending.TryGetValue(id, out var pending) || pending.RequestId != requestId) return;
            Pending.Remove(id);
            if (type == "sendAccepted")
            {
                if (Draft(id) == pending.Text) State.Drafts[id] = "";
                ThreadFeedback[id] = "已排入指定聊天的 Codex 佇列；工作中會等待目前回合完成。";
                queuedRequests[id] = requestId;
                Uncertain.Remove(id);
                LogSend(id, requestId, "queued", pending.Text.Length);
                if (!preview) _ = OpenQueuedChatAsync(id, requestId);
            }
            else
            {
                ThreadFeedback[id] = "傳送未完成：" + Get(row, "message");
                if (row.TryGetProperty("uncertain", out var uncertain) && uncertain.ValueKind == JsonValueKind.True) Uncertain.Add(id);
                LogSend(id, requestId, Uncertain.Contains(id) ? "uncertain" : "failed", pending.Text.Length);
            }
            Save();
        }
        else if (type is "attention" or "error")
        {
            string id = Get(row, "threadId");
            if (id.Length > 0) ThreadFeedback[id] = Get(row, "message");
            else Connection = Get(row, "message");
        }
        Update();
    }
    static string Get(JsonElement row, string key) => row.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    public void Send()
    {
        var chat = Selected;
        if (chat is null || Pending.ContainsKey(chat.Id) || Uncertain.Contains(chat.Id)) return;
        string text = Draft(chat.Id);
        if (string.IsNullOrWhiteSpace(text)) return;
        var request = new PendingSend(Guid.NewGuid().ToString("D"), chat.Id, text);
        Pending[chat.Id] = request;
        ThreadFeedback[chat.Id] = "正在傳送至「" + chat.Title + "」…";
        Save();
        LogSend(chat.Id, request.RequestId, "submitting", text.Length);
        try { Write(new { type = "send", requestId = request.RequestId, threadId = request.ThreadId, text = request.Text }); }
        catch (Exception e) { Pending.Remove(chat.Id); ThreadFeedback[chat.Id] = e.Message; }
        Update();
    }
    async Task OpenQueuedChatAsync(string id, string requestId)
    {
        try
        {
            await DesktopIntegration.OpenChatAsync(id);
            if (queuedRequests.GetValueOrDefault(id) == requestId)
                ThreadFeedback[id] = "已排入指定聊天，並已要求 Codex 開啟它。請稍候接收；工作中會等目前回合完成。";
        }
        catch (Exception e)
        {
            if (queuedRequests.GetValueOrDefault(id) == requestId)
                ThreadFeedback[id] = "回覆已排隊，開啟聊天未完成：" + e.Message + " 請在 Codex 開啟上方指定聊天以繼續。";
        }
        Update();
    }
    internal void HandleBridgeExit()
    {
        foreach (var pending in Pending.Values)
        {
            Uncertain.Add(pending.ThreadId);
            ThreadFeedback[pending.ThreadId] = "連線中斷，傳送結果待確認；請先到原聊天及待處理佇列檢查，草稿已保留。";
            LogSend(pending.ThreadId, pending.RequestId, "disconnected", pending.Text.Length);
        }
        Pending.Clear();
        Connection = "連接程式已結束，請重新啟動小寵物；可查看 data/bridge.log。";
        Save(); Update();
    }
    void LogSend(string id, string requestId, string status, int characters)
    {
        if (preview) return;
        try { Directory.CreateDirectory(dataDir); File.AppendAllText(Path.Combine(dataDir, "send.log"), JsonSerializer.Serialize(new { timestamp = DateTimeOffset.Now, threadId = id, requestId, status, characters }) + Environment.NewLine); } catch { }
    }
    public void RefreshUsage()
    {
        try { Write(new { type = "refreshUsage" }); Usage.Refreshing = true; }
        catch { Usage.Refreshing = false; Usage.Status = Usage.Windows.Count > 0 ? "stale" : "unavailable"; Usage.Message = "尚未連上用量服務，請重新啟動小寵物後重試。"; }
        Update();
    }
    public async Task OpenCodexAsync(bool copyDraft)
    {
        var chat = Selected; if (chat is null) return;
        // Freeze both values before waiting on clipboard access or launching another process.
        string id = chat.Id, draft = Draft(chat.Id);
        if (!Opening.Add(id)) return;
        bool copied = false;
        ThreadFeedback[id] = copyDraft ? "正在複製草稿並開啟這個聊天…" : "正在開啟這個 Codex 聊天…";
        Update();
        try
        {
            if (copyDraft) { await DesktopIntegration.CopyDraftAsync(draft); copied = true; }
            string executable = await DesktopIntegration.OpenChatAsync(id);
            ThreadFeedback[id] = copied ? "草稿已複製，已要求 Codex 開啟此聊天。請切到 Codex 按 Ctrl+V，再傳送。" : "已要求 Codex 開啟此聊天。";
            LogDesktopOpen(id, "requested", executable);
        }
        catch (Exception e)
        {
            ThreadFeedback[id] = (copied ? "草稿已複製，但無法開啟 Codex：" : "操作未完成：") + e.Message;
            LogDesktopOpen(id, "failed", e.Message);
        }
        finally { Opening.Remove(id); Update(); }
    }
    void LogDesktopOpen(string threadId, string result, string detail)
    {
        try { Directory.CreateDirectory(dataDir); File.AppendAllText(Path.Combine(dataDir, "desktop-open.log"), $"{DateTimeOffset.Now:O} {threadId} {result} {detail}{Environment.NewLine}"); } catch { }
    }
    public void Demo()
    {
        if (DemoState is not null) return;
        DemoState = "working"; Update();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => {
            timer.Stop(); DemoState = "completed";
            Notices.Insert(0, new Notice("", "示範通知", "工作完成囉，點我打開聊天面板。", Guid.NewGuid().ToString(), true)); Update();
            var reset = new DispatcherTimer { Interval = TimeSpan.FromSeconds(7) };
            reset.Tick += (_, _) => { reset.Stop(); DemoState = null; Update(); }; reset.Start();
        }; timer.Start();
    }
    public void Update() { Panel.UpdateView(); Pet.UpdateView(); }
    public void Save()
    {
        if (preview) return;
        try
        {
            Directory.CreateDirectory(dataDir);
            State.PetLeft = Pet.Left; State.PetTop = Pet.Top;
            State.UncertainThreads = Uncertain.Concat(Pending.Keys).ToHashSet();
            string target = Path.Combine(dataDir, "state.json"), temp = target + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(State, JsonOptions), new UTF8Encoding(false)); File.Move(temp, target, true);
        }
        catch { }
    }
    public void LoadPreview()
    {
        Chats = new() {
            new() { Id = "01a236e2-3c4c-7b91-a64d-9bf85ab5aeae", Title = "Codex 桌面小寵物", Cwd = @"C:\Projects\Momo", Status = "completed", Messages = new() { new() { Role = "assistant", Text = "小寵物已經準備好了。\n\n你可以拖曳 Momo 到喜歡的位置。工作完成時，我會替你帶來通知。\n\n從左側選好聊天，就能在這裡繼續回覆。" } } },
            new() { Id = "01a236e2-3da9-7051-aa39-84b418bd0187", Title = "設計我的個人網站", Cwd = @"C:\Projects\Portfolio", Status = "working" },
            new() { Id = "01a236e2-6daa-7051-aa39-84b418bd0187", Title = "整理這週的工作筆記", Status = "idle" }
        };
        State.SelectedId = Chats[0].Id; State.Drafts[SelectedId] = "謝謝 Momo，接著幫我把通知樣式調整得更可愛一點。";
        Notices.Add(new Notice(Chats[0].Id, Chats[0].Title, "Codex 完成了", "preview")); Unread.Add(SelectedId);
        Connection = "本機 Codex · 3 個聊天 · 每 2.5 秒更新"; Update();
        Usage = new UsageInfo { PlanType = "plus", PlanLabel = "ChatGPT Plus", AuthType = "chatgpt", Status = "ready", UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Message = "帳戶共用額度 · 每分鐘自動更新",
            Windows = new() {
                new() { Key = "fiveHour", Label = "五小時用量", WindowMinutes = 300, UsedPercent = 17, RemainingPercent = 83, ResetsAt = DateTimeOffset.UtcNow.AddHours(4).ToUnixTimeSeconds() },
                new() { Key = "weekly", Label = "每週用量", WindowMinutes = 10080, UsedPercent = 3, RemainingPercent = 97, ResetsAt = DateTimeOffset.UtcNow.AddDays(6).ToUnixTimeSeconds() }
            } };
        Update();
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true; saveTimer.Stop(); Save();
        try { if (bridge is { HasExited: false }) { Write(new { type = "shutdown" }); if (!bridge.WaitForExit(1200)) bridge.Kill(true); } } catch { }
        bridge?.Dispose();
    }
}

public partial class PanelWindow : Window
{
    readonly PetController controller;
    bool painting;
    bool updatingThreads;
    List<(string Id, string Title, string Status, bool Unread)> renderedThreads = new();
    string shownId = "";
    public PanelWindow(PetController controller)
    {
        this.controller = controller; InitializeComponent(); Logo.Source = controller.Sprite("idle");
        Closing += (_, e) => { e.Cancel = true; Hide(); };
        PreviewKeyDown += PanelKeyDown;
    }
    public void UpdateView()
    {
        if (!IsInitialized) return;
        painting = true;
        try
        {
            UpdateThreadList();
            NoticeList.Items.Clear();
            foreach (var notice in controller.Notices.Take(8))
            {
                var content = new StackPanel();
                content.Children.Add(new TextBlock { Text = notice.Demo ? "◇ 示範通知" : "✓ " + notice.Title, FontSize = 10, TextTrimming = TextTrimming.CharacterEllipsis });
                content.Children.Add(new TextBlock { Text = notice.Text, FontSize = 9, Foreground = Brushes.Gray, Margin = new Thickness(0, 3, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
                NoticeList.Items.Add(new ListBoxItem { Content = content, Tag = notice, Padding = new Thickness(0) });
            }
            var current = controller.Selected;
            RecipientTitle.Text = current?.Title ?? "先選擇一個 Codex 聊天"; RecipientTitle.ToolTip = current?.Title;
            RecipientId.Text = current is null ? "每則回覆都會送到此處顯示的聊天" : "ID  " + current.Id;
            RecipientId.ToolTip = current?.Id; WorkspacePath.Text = current?.Cwd ?? ""; WorkspacePath.ToolTip = current?.Cwd;
            ThreadStatus.Text = current?.StateLabel ?? "尚未選擇";
            string transcript = current is null ? "選擇左側聊天，查看 Codex 最近的訊息。" :
                current.Messages.Count == 0 ? "目前沒有可預覽的訊息，可在 Codex 開啟完整聊天。" :
                string.Join("\n\n────────────────────\n\n", current.Messages.TakeLast(4).Select(m => (m.Role == "assistant" ? "CODEX" : "你") + "\n\n" + m.Text));
            if (Transcript.Text != transcript) { Transcript.Text = transcript; Transcript.ScrollToEnd(); }
            string nextDraft = current is null ? "" : controller.Draft(current.Id);
            if (shownId != controller.SelectedId || Composer.Text != nextDraft) { Composer.Text = nextDraft; Composer.CaretIndex = Composer.Text.Length; shownId = controller.SelectedId; }
            bool opening = current is not null && controller.Opening.Contains(current.Id);
            Composer.IsEnabled = current is not null; OpenButton.IsEnabled = current is not null && !opening;
            CopyButton.IsEnabled = current is not null && !opening && !string.IsNullOrWhiteSpace(nextDraft);
            CopyButton.Content = opening ? "處理中…" : "複製並開啟";
            bool busy = current is not null && controller.Pending.ContainsKey(current.Id);
            bool uncertain = current is not null && controller.Uncertain.Contains(current.Id);
            SendButton.Content = busy ? "傳送中…" : "傳送回覆 ↗";
            SendButton.IsEnabled = current is not null && !busy && !uncertain && !string.IsNullOrWhiteSpace(nextDraft);
            Feedback.Text = current is null ? "請先選擇回覆對象。" : controller.ThreadFeedback.GetValueOrDefault(current.Id, current.Status == "working" ? "Codex 工作中，現在傳送的回覆會排隊處理。" : "新通知不會更換你選定的回覆對象。");
            Feedback.ToolTip = Feedback.Text; RetryButton.Visibility = uncertain ? Visibility.Visible : Visibility.Collapsed;
            if (uncertain) Feedback.Text = "傳送結果待確認，草稿已保留。";
            ConnectionLabel.Text = "● " + controller.Connection;
            UpdateUsageView();
        }
        finally { painting = false; }
    }
    static string SearchText(string value) => value.Normalize(NormalizationForm.FormKC).Trim();
    void UpdateThreadList()
    {
        if (!IsInitialized || updatingThreads) return;
        string query = SearchText(SearchBox.Text);
        var matches = controller.Chats.Where(chat => query.Length == 0 || SearchText(chat.Title).Contains(query, StringComparison.OrdinalIgnoreCase)
            || chat.Id.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchButton.Visibility = SearchBox.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        SearchCount.Text = query.Length == 0 ? $"{matches.Count} 個" : $"{matches.Count} 筆結果";
        SearchEmptyHint.Text = controller.Chats.Count == 0 ? "尚未載入聊天" : "沒有符合的聊天，請換個關鍵字。";
        SearchEmptyHint.Visibility = matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var next = matches.Select(chat => (chat.Id, chat.Title, chat.Status, controller.Unread.Contains(chat.Id))).ToList();
        bool searchHadFocus = SearchBox.IsKeyboardFocusWithin;
        updatingThreads = true;
        try
        {
            // Keep existing controls when only messages/usage changed. Text input
            // no longer rebuilds the composer or repeatedly recreates list items.
            if (!renderedThreads.SequenceEqual(next))
            {
                ThreadList.Items.Clear();
                foreach (var chat in matches)
                {
                    var content = new StackPanel();
                    content.Children.Add(new TextBlock { Text = (controller.Unread.Contains(chat.Id) ? "● " : "") + chat.Title, FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = chat.Title });
                    content.Children.Add(new TextBlock { Text = chat.StateLabel + "  ·  " + chat.Id[^8..], FontSize = 10, Foreground = new SolidColorBrush(Color.FromRgb(123, 143, 123)), Margin = new Thickness(0, 5, 0, 0) });
                    ThreadList.Items.Add(new ListBoxItem { Content = content, Tag = chat.Id });
                }
                renderedThreads = next;
            }
            var selected = ThreadList.Items.OfType<ListBoxItem>().FirstOrDefault(item => item.Tag is string id && id == controller.SelectedId);
            if (!ReferenceEquals(ThreadList.SelectedItem, selected)) ThreadList.SelectedItem = selected;
        }
        finally
        {
            updatingThreads = false;
            if (searchHadFocus && IsActive && !SearchBox.IsKeyboardFocusWithin) Keyboard.Focus(SearchBox);
        }
    }
    void FocusSearch(bool selectAll = false)
    {
        if (!IsActive) Activate();
        SearchBox.Focus(); Keyboard.Focus(SearchBox);
        if (selectAll) SearchBox.SelectAll();
    }
    void UpdateUsageView()
    {
        var usage = controller.Usage;
        UsagePlanTitle.Text = usage.PlanLabel;
        string updated = usage.UpdatedAt is long timestamp ? UsageTime.Format(timestamp, "MM/dd HH:mm:ss") + "（台北時間）" : "尚未取得資料";
        UsagePlanTitle.ToolTip = "登入方案：" + usage.PlanLabel + "\n更新時間：" + updated + "\n帳戶共用額度，每分鐘自動更新。";
        UsageRefreshButton.IsEnabled = !usage.Refreshing;
        UsageWindows.Children.Clear();
        foreach (var window in usage.Windows)
        {
            bool stale = usage.Status == "stale" || window.ResetsAt is long reset && reset <= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var block = new StackPanel { Margin = new Thickness(0, 8, 0, 0), Opacity = stale ? 0.6 : 1 };
            var header = new DockPanel { LastChildFill = true };
            var percentage = new TextBlock { Text = (stale ? "上次 " : "已用 ") + $"{window.UsedPercent:0.#}%", FontSize = 10, HorizontalAlignment = HorizontalAlignment.Right };
            DockPanel.SetDock(percentage, Dock.Right); header.Children.Add(percentage);
            header.Children.Add(new TextBlock { Text = window.Label, FontSize = 10, FontWeight = FontWeights.SemiBold });
            block.Children.Add(header);
            block.Children.Add(new ProgressBar { Value = window.UsedPercent, Margin = new Thickness(0, 5, 0, 4), Foreground = new SolidColorBrush(window.UsedPercent >= 95 ? Color.FromRgb(196, 116, 92) : window.UsedPercent >= 80 ? Color.FromRgb(201, 158, 83) : Color.FromRgb(118, 160, 135)) });
            string resetText = window.ResetsAt is long resetAt ? resetAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? "等待更新" : UsageTime.Format(resetAt, "MM/dd HH:mm") + " 重設" : "重設時間未提供";
            block.Children.Add(new TextBlock { Text = $"剩餘 {window.RemainingPercent:0.#}% · " + resetText, FontSize = 9, Foreground = new SolidColorBrush(Color.FromRgb(123, 137, 117)), TextTrimming = TextTrimming.CharacterEllipsis });
            block.ToolTip = window.Label + $"：已用 {window.UsedPercent:0.#}%，剩餘 {window.RemainingPercent:0.#}%\n" + (window.ResetsAt is long fullReset ? "重設：" + UsageTime.Format(fullReset, "yyyy/MM/dd HH:mm:ss") + "（台北時間）" : "重設時間未提供") + (stale ? "\n這是先前的讀取結果，正在等待服務更新。" : "");
            UsageWindows.Children.Add(block);
        }
        UsageNote.Text = usage.Refreshing ? "正在更新方案與用量…" : usage.Status == "ready" && usage.Message == "帳戶共用額度 · 每分鐘自動更新"
            ? (usage.UpdatedAt is long lastUpdated ? UsageTime.Format(lastUpdated, "HH:mm") + " 更新 · 每分鐘自動更新" : usage.Message) : usage.Message;
        UsageNote.ToolTip = usage.Message + "\n資料更新：" + updated;
    }
    void HeaderDrag(object sender, MouseButtonEventArgs e) { if (e.OriginalSource is TextBlock or Grid or StackPanel or Border) { if (e.LeftButton == MouseButtonState.Pressed) DragMove(); } }
    void SearchChanged(object sender, TextChangedEventArgs e) { if (IsInitialized) UpdateThreadList(); }
    void SearchMouseDown(object sender, MouseButtonEventArgs e) { if (!SearchBox.IsKeyboardFocusWithin) FocusSearch(); }
    void ClearSearchClick(object sender, RoutedEventArgs e) { SearchBox.Clear(); FocusSearch(); }
    void SearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { SearchBox.Clear(); e.Handled = true; }
        if (e.Key == Key.Enter) e.Handled = true;
    }
    void PanelKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { FocusSearch(true); e.Handled = true; } }
    void ThreadChanged(object sender, SelectionChangedEventArgs e) { if (!painting && !updatingThreads && ThreadList.SelectedItem is ListBoxItem item && item.Tag is string id) controller.Select(id); }
    void NoticeSelected(object sender, SelectionChangedEventArgs e) { if (!painting && NoticeList.SelectedItem is ListBoxItem item && item.Tag is Notice notice) controller.OpenPanel(notice.Demo ? null : notice.ThreadId); }
    void DraftChanged(object sender, TextChangedEventArgs e) {
        if (painting || !IsInitialized) return;
        controller.SetDraft(controller.SelectedId, Composer.Text);
        var current = controller.Selected;
        SendButton.IsEnabled = current is not null && !controller.Pending.ContainsKey(current.Id) && !controller.Uncertain.Contains(current.Id) && !string.IsNullOrWhiteSpace(Composer.Text);
        CopyButton.IsEnabled = current is not null && !controller.Opening.Contains(current.Id) && !string.IsNullOrWhiteSpace(Composer.Text);
    }
    void ComposerKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && SendButton.IsEnabled) { e.Handled = true; controller.Send(); } }
    void SendClick(object sender, RoutedEventArgs e) => controller.Send();
    void DemoClick(object sender, RoutedEventArgs e) => controller.Demo();
    void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void HideClick(object sender, RoutedEventArgs e) => Hide();
    void RefreshClick(object sender, RoutedEventArgs e) { try { controller.Write(new { type = "refresh" }); } catch { } }
    void UsageRefreshClick(object sender, RoutedEventArgs e) => controller.RefreshUsage();
    async void OpenClick(object sender, RoutedEventArgs e) => await controller.OpenCodexAsync(false);
    async void CopyOpenClick(object sender, RoutedEventArgs e) => await controller.OpenCodexAsync(true);
    void QuitClick(object sender, RoutedEventArgs e) => Application.Current.Shutdown();
    void RetryClick(object sender, RoutedEventArgs e) { controller.Uncertain.Remove(controller.SelectedId); controller.ThreadFeedback[controller.SelectedId] = "已解除重試鎖定，請確認原聊天及待處理佇列沒有重複訊息。"; controller.Save(); controller.Update(); }
    public void RenderPreview(string file) => PreviewRenderer.Save(RootSurface, 878, 704, file);
}

public partial class PetWindow : Window
{
    readonly PetController controller;
    public PetWindow(PetController controller)
    {
        this.controller = controller; InitializeComponent();
        var area = SystemParameters.WorkArea;
        Left = controller.State.PetLeft >= 0 ? Math.Clamp(controller.State.PetLeft, area.Left, Math.Max(area.Left, area.Right - Width)) : area.Right - Width - 26;
        Top = controller.State.PetTop >= 0 ? Math.Clamp(controller.State.PetTop, area.Top, Math.Max(area.Top, area.Bottom - Height)) : area.Bottom - Height - 18;
        PetImage.Source = controller.Sprite("idle");
        BobTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, -5, TimeSpan.FromSeconds(1.7)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
        var menu = new ContextMenu();
        var open = new MenuItem { Header = "開啟聊天面板" }; open.Click += (_, _) => controller.OpenPanel(); menu.Items.Add(open);
        var demo = new MenuItem { Header = "試試完成通知" }; demo.Click += (_, _) => controller.Demo(); menu.Items.Add(demo);
        menu.Items.Add(new Separator());
        var quit = new MenuItem { Header = "結束小寵物" }; quit.Click += (_, _) => Application.Current.Shutdown(); menu.Items.Add(quit);
        PetImage.ContextMenu = menu;
    }
    public void UpdateView()
    {
        int count = controller.Unread.Count;
        bool working = controller.Chats.Any(x => x.Status == "working");
        string state = controller.DemoState ?? (count > 0 ? "completed" : working ? "working" : controller.Panel.IsVisible && controller.Selected?.Status == "completed" ? "waiting" : "idle");
        PetImage.Source = controller.Sprite(state);
        Badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed; BadgeText.Text = count > 9 ? "9+" : count.ToString();
        PetLabel.Text = count > 0 ? $"● MOMO · {count} 個新通知" : working ? "● MOMO · Codex 工作中" : "● MOMO · 監看中";
        var latest = controller.DemoState is not null ? controller.Notices.FirstOrDefault(x => x.Demo) : controller.Notices.FirstOrDefault(x => !x.Demo && controller.Unread.Contains(x.ThreadId));
        if (controller.DemoState == "working") { BubbleTitle.Text = "示範 · Codex 工作中"; BubbleText.Text = "等一下，我會帶著好消息回來。"; }
        else if (latest is not null) { BubbleTitle.Text = latest.Demo ? "示範 · 工作完成了！" : latest.Text; BubbleText.Text = latest.Title + "\n點擊這則通知，選擇這個聊天。"; }
        else { BubbleTitle.Text = working ? "Codex 正在努力中" : "Momo 已就位"; BubbleText.Text = working ? "你可以先忙，完成後我會提醒你。" : "點我選擇聊天，或拖曳到喜歡的位置。"; }
    }
    void PetMouseDown(object sender, MouseButtonEventArgs e)
    {
        double left = Left, top = Top;
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
        if (Math.Abs(left - Left) + Math.Abs(top - Top) < 5) controller.OpenPanel(); else controller.Save();
    }
    void OpenClick(object sender, MouseButtonEventArgs e) => controller.OpenPanel();
    void BubbleClick(object sender, MouseButtonEventArgs e)
    {
        var latest = controller.Notices.FirstOrDefault(x => !x.Demo && controller.Unread.Contains(x.ThreadId));
        controller.OpenPanel(controller.DemoState is not null ? null : latest?.ThreadId);
    }
    public void RenderPreview(string file) { BobTransform.BeginAnimation(TranslateTransform.YProperty, null); PreviewRenderer.Save((FrameworkElement)Content, 284, 302, file); }
}

public static class PreviewRenderer
{
    public static void Save(FrameworkElement element, int width, int height, string file)
    {
        element.Measure(new Size(width, height)); element.Arrange(new Rect(0, 0, width, height)); element.UpdateLayout();
        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); target.Render(element);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(target));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        using var stream = File.Create(file); encoder.Save(stream);
    }
}
