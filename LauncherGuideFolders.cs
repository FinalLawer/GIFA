using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Gifa.Core;
using Gifa.UI;

namespace Gifa;

public partial class Launcher
{
    private const string AllFolders = "*";
    private const string Unfiled = "";
    private bool updatingGuideFolders;
    private string? renamingFolderId;
    private string GuideFolderScope => GuideFolderFilter.SelectedValue as string ?? AllFolders;
    private GuideFolder? CurrentGuideFolder => GuideQueue.FindFolder(host.Settings, GuideFolderScope);

    private void ReloadGuideFolders(string selected)
    {
        GuideFolder[] destinations = [new(Unfiled, GuideQueue.UnfiledLabel), ..host.Settings.GuideFolders];
        GuideFolder[] scopes = [new(AllFolders, GuideQueue.AllFoldersLabel), ..destinations];
        updatingGuideFolders = true;
        try
        {
            GuideFolderPicker.ItemsSource = destinations;
            GuideFolderFilter.ItemsSource = scopes;
            GuideFolderFilter.SelectedValue = selected;
        }
        finally { updatingGuideFolders = false; }
        RefreshFolderActions();
    }

    private void RefreshFolderActions()
    {
        NewGuideFolder.IsEnabled = host.Settings.GuideFolders.Count < GuideQueue.MaxFolders;
        RenameGuideFolder.Visibility = DeleteGuideFolder.Visibility =
            CurrentGuideFolder is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void GuideFolderFilterChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updating || updatingGuideFolders) return;
        CloseFolderNameForm();
        RefreshFolderActions();
        RefreshQueue();
    }

    private void RefreshGuideFolder(GuideEntry guide)
    {
        var destination = guide.FolderId ?? Unfiled;
        if (Equals(GuideFolderPicker.SelectedValue, destination)) return;
        updatingGuideFolders = true;
        try { GuideFolderPicker.SelectedValue = destination; }
        finally { updatingGuideFolders = false; }
    }

    private void GuideFolderPickerChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updating || updatingGuideFolders || SelectedGuide is not { } guide ||
            GuideFolderPicker.SelectedItem is not GuideFolder choice) return;
        var destination = choice.Id == Unfiled ? null : choice.Id;
        if (!GuideQueue.MoveToFolder(host.Settings, guide.Id, destination)) return;
        host.SaveSoon();
        RefreshQueue(guide.Id);
        Status($"已移至「{choice.Name}」。");
    }

    internal void RefreshAddedGuide(GuideEntry guide)
    {
        var destination = guide.FolderId ?? Unfiled;
        if (GuideFolderScope != AllFolders && GuideFolderScope != destination)
            GuideFolderFilter.SelectedValue = destination;
        RefreshQueue(guide.Id);
    }

    private void NewGuideFolderClicked(object sender, RoutedEventArgs args) => ShowFolderNameForm(null);
    private void RenameGuideFolderClicked(object sender, RoutedEventArgs args) => ShowFolderNameForm(CurrentGuideFolder);

    private void ShowFolderNameForm(GuideFolder? folder)
    {
        renamingFolderId = folder?.Id;
        GuideFolderName.Text = folder?.Name ?? string.Empty;
        GuideFolderNameError.Visibility = Visibility.Collapsed;
        GuideFolderNameForm.Visibility = Visibility.Visible;
        GuideFolderName.Focus();
        GuideFolderName.SelectAll();
    }

    private void CloseFolderNameForm()
    {
        GuideFolderNameForm.Visibility = Visibility.Collapsed;
        renamingFolderId = null;
    }

    private void SaveGuideFolderClicked(object sender, RoutedEventArgs args) => SaveFolderName();
    private void CancelGuideFolderClicked(object sender, RoutedEventArgs args)
    {
        CloseFolderNameForm();
        GuideFolderFilter.Focus();
    }

    private void GuideFolderNameKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter) SaveFolderName();
        else if (args.Key == Key.Escape) CancelGuideFolderClicked(sender, args);
        else return;
        args.Handled = true;
    }

    private void SaveFolderName()
    {
        var selected = renamingFolderId;
        try
        {
            if (selected is null) selected = GuideQueue.CreateFolder(host.Settings, GuideFolderName.Text).Id;
            else if (!GuideQueue.RenameFolder(host.Settings, selected, GuideFolderName.Text)) return;
        }
        catch (InvalidOperationException error)
        {
            GuideFolderNameError.Text = error.Message;
            GuideFolderNameError.Visibility = Visibility.Visible;
            GuideFolderName.Focus();
            return;
        }
        ApplyFolderChanges(selected);
    }

    private void DeleteGuideFolderClicked(object sender, RoutedEventArgs args)
    {
        if (CurrentGuideFolder is not { } folder) return;
        var prompt = new DeleteVideoCategoryDialog(this, folder.Name);
        if (prompt.ShowDialog() == true && GuideQueue.RemoveFolder(host.Settings, folder.Id))
            ApplyFolderChanges(AllFolders);
    }

    private void ApplyFolderChanges(string selected)
    {
        CloseFolderNameForm();
        host.SaveSoon();
        ReloadGuideFolders(selected);
        RefreshQueue();
        (IsFirstGuide ? (Control)NewGuide : GuideFolderFilter).Focus();
    }
}
