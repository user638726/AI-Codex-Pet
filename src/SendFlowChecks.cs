using System.Text.Json;
using System.Windows.Controls;

namespace CodexPet;

public static class SendFlowChecks
{
    public static void Run(string reportFile)
    {
        using var controller = new PetController(true);
        controller.LoadPreview();
        var checks = new List<string>();
        void Require(bool condition, string label) { if (!condition) throw new InvalidOperationException(label); checks.Add(label); }
        void Feed(object packet) => controller.Handle(JsonSerializer.SerializeToElement(packet));
        string first = controller.Chats[0].Id, second = controller.Chats[1].Id;
        controller.Chats[0].Status = "working";
        controller.State.Drafts[first] = "送到第一個聊天"; controller.Update();
        Require(((Button)controller.Panel.FindName("SendButton")).IsEnabled, "An active chat with a draft has an enabled Send button");
        controller.Pending[first] = new PendingSend("request-1", first, "送到第一個聊天");
        controller.State.Drafts[second] = "第二個聊天的獨立草稿"; controller.Select(second);
        Feed(new { type = "sendAccepted", threadId = first, requestId = "request-1", delivery = "queued", queuedSubmissionId = "queue-1" });
        Require(controller.Draft(first) == "", "A confirmed queue receipt clears only the submitted draft");
        Require(controller.Draft(second) == "第二個聊天的獨立草稿", "A later selection keeps its independent draft");
        Require(controller.SelectedId == second, "Queue acceptance does not silently switch the selected recipient");
        Require(controller.ThreadFeedback[first].Contains("佇列"), "A queue receipt is described as queued rather than already running");
        controller.Pending[first] = new PendingSend("request-2", first, "原本的文字");
        controller.State.Drafts[first] = "傳送後繼續修改的草稿";
        Feed(new { type = "sendAccepted", threadId = first, requestId = "request-2", delivery = "queued", queuedSubmissionId = "queue-2" });
        Require(controller.Draft(first) == "傳送後繼續修改的草稿", "An acceptance cannot erase text edited after Send was pressed");
        controller.Pending[first] = new PendingSend("request-3", first, controller.Draft(first));
        Feed(new { type = "sendFailed", threadId = first, requestId = "request-3", message = "Queue unavailable", uncertain = false });
        Require(controller.Draft(first) == "傳送後繼續修改的草稿" && controller.ThreadFeedback[first].Contains("Queue unavailable"), "A rejected send retains the draft and exposes the error");
        controller.Pending[first] = new PendingSend("request-4", first, controller.Draft(first));
        controller.HandleBridgeExit(); controller.Select(first);
        Require(controller.Pending.Count == 0 && controller.Uncertain.Contains(first), "A connection loss ends the sending spinner and marks the result uncertain");
        Require(!((Button)controller.Panel.FindName("SendButton")).IsEnabled && controller.Draft(first) == "傳送後繼續修改的草稿", "An uncertain send preserves text and prevents an immediate duplicate");
        DesktopIntegration.WriteReport(reportFile, new { passed = checks.Count, checks });
    }
}
