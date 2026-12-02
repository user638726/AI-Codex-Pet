using System.Windows;
using System.Windows.Controls;

namespace CodexPet;

public static class SearchFlowChecks
{
    public static void Run(string reportFile)
    {
        using var controller = new PetController(true);
        controller.LoadPreview();
        var checks = new List<string>();
        var search = (TextBox)controller.Panel.FindName("SearchBox");
        var list = (ListBox)controller.Panel.FindName("ThreadList");
        var hint = (TextBlock)controller.Panel.FindName("SearchEmptyHint");
        string recipient = controller.SelectedId, draft = controller.Draft(recipient);
        void Require(bool value, string label) { if (!value) throw new InvalidOperationException(label); checks.Add(label); }
        Require(search.Focusable && search.IsTabStop && !search.IsReadOnly && search.Style is null,
            "Search uses a focusable, editable native text box");
        search.Text = "網站";
        Require(list.Items.Count == 1 && ((ListBoxItem)list.Items[0]).Tag as string == controller.Chats[1].Id,
            "Chinese search filters immediately to the matching chat");
        search.Text = "cOdEx";
        Require(list.Items.Count == 1, "English searches ignore letter case");
        search.Text = "ＣＯＤＥＸ";
        Require(list.Items.Count == 1, "Full-width characters match their normalized titles");
        search.Text = "5ab5aeae";
        Require(list.Items.Count == 1, "A partial chat ID can be searched");
        var sameCard = list.Items[0]; controller.Update();
        Require(ReferenceEquals(sameCard, list.Items[0]) && search.Text == "5ab5aeae",
            "Periodic refresh preserves query text and existing list controls");
        search.Text = "no-match-found";
        Require(list.Items.Count == 0 && hint.Visibility == Visibility.Visible, "No matches shows an explicit empty state");
        Require(controller.SelectedId == recipient && controller.Draft(recipient) == draft,
            "Filtering does not change the recipient or overwrite its draft");
        search.Text = "網站";
        controller.Chats.Add(new ChatInfo { Id = "01a236e2-1234-7051-aa39-84b418bd0187", Title = "第二個網站" }); controller.Update();
        Require(list.Items.Count == 2 && search.Text == "網站", "New chat snapshots retain and reapply the current query");
        search.Clear();
        Require(list.Items.Count == 4 && hint.Visibility == Visibility.Collapsed,
            "Clearing search restores the complete loaded list");
        Require(((Button)controller.Panel.FindName("ClearSearchButton")).Visibility == Visibility.Collapsed,
            "The clear button hides when the search field is empty");
        DesktopIntegration.WriteReport(reportFile, new { passed = checks.Count, checks });
    }
}
