using System.IO;
using System.Runtime.InteropServices;

namespace CodexPet;

public static class DesktopIntegrationChecks
{
    public static void Run(string reportFile)
    {
        var checks = new List<string>();
        void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); checks.Add(message); }
        string root = Path.Combine(Path.GetTempPath(), "Momo test with spaces", "app");
        string cli = Path.Combine(root, "resources", "codex.exe");
        string desktop = Path.Combine(root, "Codex.exe");
        string actual = DesktopIntegration.FirstExisting(DesktopIntegration.DesktopCandidatesFromCli(cli), candidate => candidate == desktop || candidate == cli)!;
        Require(actual == desktop, "Resolves the desktop launcher instead of the CLI");
        string fallback = Path.Combine(root, "ChatGPT.exe");
        Require(DesktopIntegration.FirstExisting(DesktopIntegration.DesktopCandidatesFromCli(cli), candidate => candidate == fallback) == fallback,
            "Supports the renamed ChatGPT desktop executable");
        Require(DesktopIntegration.FirstExisting(DesktopIntegration.DesktopCandidatesFromCli(cli), candidate => candidate == fallback || candidate == desktop) == fallback,
            "Prefers the registered desktop entry point over the compatibility launcher");
        string threadId = "01a236e2-3c4c-7b91-a64d-9bf85ab5aeae";
        var launch = DesktopIntegration.CreateLaunchInfo(desktop, threadId);
        Require(launch.FileName == desktop && !launch.UseShellExecute && launch.ArgumentList.SequenceEqual(new[] { "codex://threads/" + threadId }),
            "Passes the exact target chat as one argument without the broken URL registration");
        bool rejected = false;
        try { DesktopIntegration.CreateLaunchInfo(desktop, "bad-id --other-option"); } catch (ArgumentException) { rejected = true; }
        Require(rejected, "Rejects invalid chat targets");
        int attempts = 0; string clipboard = "";
        DesktopIntegration.CopyWithRetryAsync("中文草稿 🐱", text => { if (++attempts < 3) throw new ExternalException("Clipboard busy"); clipboard = text; }, () => clipboard, _ => Task.CompletedTask).GetAwaiter().GetResult();
        Require(attempts == 3 && clipboard == "中文草稿 🐱", "Retries a busy clipboard and verifies Unicode text");
        bool failed = false;
        try { DesktopIntegration.CopyWithRetryAsync("draft", _ => { }, () => "different clipboard content", _ => Task.CompletedTask, 2).GetAwaiter().GetResult(); }
        catch (InvalidOperationException) { failed = true; }
        Require(failed, "Reports failure when clipboard contents cannot be verified");
        string installed = DesktopIntegration.FindDesktopExecutable();
        Require(File.Exists(installed) && !string.Equals(Path.GetFileName(Path.GetDirectoryName(installed)), "resources", StringComparison.OrdinalIgnoreCase),
            "Discovers the installed local desktop application");
        string bundledCli = DesktopIntegration.FindBundledCliExecutable();
        Require(File.Exists(bundledCli) && Path.GetFileName(Path.GetDirectoryName(bundledCli)) == "resources",
            "Finds the matching bundled Codex CLI without requiring Explorer to inherit terminal PATH");
        DesktopIntegration.WriteReport(reportFile, new { passed = checks.Count, checks, desktopExecutable = installed, urlProtocolHasOpenCommand = DesktopIntegration.HasProtocolHandler() });
    }
}
