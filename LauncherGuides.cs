using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Gifa.Core;
using Gifa.UI;

namespace Gifa;

public partial class Launcher
{
    private sealed class GuideRow(GuideEntry entry) : INotifyPropertyChanged
    {
        public GuideEntry Entry { get; } = entry;
        public GuideStatus Status { get; } = entry.Status;
        public string Group => Status switch { GuideStatus.InProgress => "进行中", GuideStatus.Completed => "已看完", _ => "待观看" };
        public string Title => string.IsNullOrWhiteSpace(Entry.Title) ? Entry.Id : Entry.Title;
        public string Part => PartLabel(Entry);
        public string Progress => Status == GuideStatus.Queued ? "—" : $"{Entry.ProgressPercent}%";
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Update()
        {
            PropertyChanged?.Invoke(this, new(nameof(Title)));
            PropertyChanged?.Invoke(this, new(nameof(Part)));
            PropertyChanged?.Invoke(this, new(nameof(Progress)));
        }
    }

    private readonly ObservableCollection<GuideRow> guideRows = [];
    private GuideStatus? guideFilter;
    private bool rebuildingGuides, changingParts, adding;
    private bool? stackedGuides;
    private string? detailId, coverAddress;
    private int detailPart;
    private CancellationTokenSource? coverRequest;
    private GuideEntry? SelectedGuide => (GuideList.SelectedItem as GuideRow)?.Entry;
    internal string? SelectionId => SelectedGuide?.Id;
    private bool IsAddingGuide => GuideScrim?.Visibility == Visibility.Visible;
    private bool IsFirstGuide => FirstGuide.Content == GuideDialog;

    private void SetupGuideList()
    {
        var view = CollectionViewSource.GetDefaultView(guideRows);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(GuideRow.Group)));
        GuideList.ItemsSource = view;
        ReloadGuideFolders(AllFolders);
    }

    internal void RefreshQueue(string? select = null)
    {
        if (GuideList is null || SearchGuide is null || rebuildingGuides) return;
        var previousId = select ?? SelectionId ?? host.Settings.LastVideoId;
        var visible = GuideQueue.Search(host.Settings, SearchGuide.Text, guideFilter);
        var folder = GuideFolderScope;
        if (folder != AllFolders) visible = visible.Where(entry => (entry.FolderId ?? Unfiled) == folder).ToArray();
        var layoutChanged = visible.Count != guideRows.Count || visible.Where((entry, index) =>
            guideRows[index].Entry != entry || guideRows[index].Status != entry.Status).Any();
        var restoreFocus = GuideList.IsKeyboardFocusWithin;
        rebuildingGuides = true;
        try
        {
            // A filtered or searched queue is not a new library. Keep the legacy resume shortcut available.
            SetFirstGuide(host.Settings.Guides.Count == 0 && host.Settings.GuideFolders.Count == 0 &&
                BiliAddress.NormalizeId(host.Settings.LastVideoId) is null);
            if (layoutChanged)
            {
                guideRows.Clear();
                foreach (var guide in visible) guideRows.Add(new(guide));
            }
            else foreach (var row in guideRows) row.Update();
            GuideList.SelectedItem = guideRows.FirstOrDefault(row => row.Entry.Id == previousId) ?? guideRows.FirstOrDefault();
            if (layoutChanged && restoreFocus)
            {
                if (GuideList.SelectedItem is GuideRow row)
                    Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                    {
                        if (!IsLoaded || GuideList.SelectedItem != row) return;
                        GuideList.ScrollIntoView(row);
                        if (GuideList.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem container) container.Focus();
                    }));
                else if (IsFirstGuide) NewGuide.Focus();
                else AddGuideButton.Focus();
            }
        }
        finally { rebuildingGuides = false; }
        EmptyQueueTitle.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyQueueTitle.Text = !string.IsNullOrWhiteSpace(SearchGuide.Text) ? "没有找到匹配的视频。"
            : folder == Unfiled ? "没有未归类的视频。"
            : folder != AllFolders ? "这个分类中没有符合筛选条件的视频。"
            : host.Settings.Guides.Count == 0 ? "队列为空。添加 B 站视频开始观看。" : "这个分组还没有视频。";
        ResumeLast.Visibility = BiliAddress.NormalizeId(host.Settings.LastVideoId) is { } last && GuideQueue.Find(host.Settings, last) is null
            ? Visibility.Visible : Visibility.Collapsed;
        RefreshSelectedDetail();
    }

    internal void RefreshSelection()
    {
        if (guideRows.Any(row => row.Status != row.Entry.Status)) { RefreshQueue(); return; }
        foreach (var row in guideRows) row.Update();
        RefreshSelectedDetail();
    }

    private void RefreshSelectedDetail()
    {
        if (Parts is null || rebuildingGuides) return;
        var guide = SelectedGuide;
        EmptyDetails.Visibility = guide is null ? Visibility.Visible : Visibility.Collapsed;
        PopulatedDetails.Visibility = guide is null ? Visibility.Collapsed : Visibility.Visible;
        if (guide is null)
        {
            detailId = null;
            Parts.ItemsSource = null;
            LoadCover(null);
            return;
        }
        var selection = detailId == guide.Id && detailPart == guide.Part ? (Parts.SelectedItem as PartChoice)?.Number : guide.Part;
        detailId = guide.Id;
        detailPart = guide.Part;
        RefreshGuideFolder(guide);
        GuideTitle.Text = string.IsNullOrWhiteSpace(guide.Title) ? guide.Id : guide.Title;
        GuideDetail.Text = string.IsNullOrWhiteSpace(guide.Owner) ? guide.Id : $"{guide.Owner} · {guide.Id}";
        GuideProgress.Value = guide.ProgressPercent;
        GuideProgressText.Text = guide.Completed ? "已看完" : guide.Duration > 0
            ? $"{Format(guide.Position)} / {Format(guide.Duration)}" : guide.UpdatedAt != default ? "未记录" : "待观看";
        PartValue.Text = PartLabel(guide);
        WatchedAt.Text = FormatWatched(guide.UpdatedAt);
        CompleteActionText.Text = guide.Completed ? "取消完成" : "标记看完";
        AutomationProperties.SetName(CompleteGuide, CompleteActionText.Text);
        changingParts = true;
        try
        {
            var choices = host.PartChoices(guide);
            if (Parts.ItemsSource is not PartChoice[] previous || !previous.SequenceEqual(choices)) Parts.ItemsSource = choices;
            Parts.SelectedItem = choices.FirstOrDefault(item => item.Number == selection) ?? choices.FirstOrDefault();
            Parts.Visibility = choices.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { changingParts = false; }
        RefreshPartLabel(guide);
        LoadCover(guide.Cover);
    }

    private void RefreshPartLabel(GuideEntry guide)
    {
        var choice = Parts.SelectedItem as PartChoice;
        var differentPart = choice is not null && choice.Number != guide.Part;
        var label = choice?.Label;
        var separator = label?.IndexOf(" · ", StringComparison.Ordinal) ?? -1;
        PartTitle.Text = separator >= 0 ? label![(separator + 3)..] : !differentPart && !string.IsNullOrWhiteSpace(guide.PartTitle) ? guide.PartTitle : "—";
        PlayActionText.Text = differentPart ? $"播放 P{choice!.Number}" : guide.Completed ? "重新播放" : guide.UpdatedAt != default ? "继续观看" : "播放视频";
        AutomationProperties.SetName(PlayCurrent, PlayActionText.Text);
    }

    private static string PartLabel(GuideEntry entry) => entry.PageCount > 0 ? $"P{entry.Part} / {entry.PageCount}" : $"P{entry.Part}";
    private static string Format(double seconds)
    {
        var time = (int)Math.Floor(Math.Clamp(seconds, 0, 604800));
        return time >= 3600 ? $"{time / 3600}:{time / 60 % 60:00}:{time % 60:00}" : $"{time / 60}:{time % 60:00}";
    }
    private static string FormatWatched(DateTimeOffset time)
    {
        if (time == default) return "—";
        var local = time.LocalDateTime;
        var today = DateTime.Today;
        if (local.Date == today) return $"今天 {local:HH:mm}";
        if (local.Date == today.AddDays(-1)) return $"昨天 {local:HH:mm}";
        return local.Year == today.Year ? $"{local:M月d日 HH:mm}" : $"{local:yyyy年M月d日 HH:mm}";
    }

    private async void LoadCover(string? cover)
    {
        var address = BiliAddress.CoverUrl(cover);
        if (address == coverAddress) return;
        coverAddress = address;
        CancelCover();
        GuideCover.Source = null;
        if (address.Length == 0) return;
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        coverRequest = request;
        try
        {
            var image = await GuideCovers.ReadAsync(address, request.Token);
            if (ReferenceEquals(coverRequest, request) && !request.IsCancellationRequested && !closing) GuideCover.Source = image;
        }
        catch (Exception error) when (error is OperationCanceledException or System.Net.Http.HttpRequestException or System.IO.IOException or NotSupportedException or FormatException or ArgumentException or System.Runtime.InteropServices.COMException) { }
        finally { if (ReferenceEquals(coverRequest, request)) coverRequest = null; }
    }

    private void CancelCover()
    {
        coverRequest?.Cancel();
        coverRequest = null;
    }

    private void GuidePageResized(object sender, SizeChangedEventArgs args)
    {
        if (GuideLayout is null || args.NewSize.Width <= 1) return;
        var width = args.NewSize.Width;
        var stack = width <= 698;
        if (stackedGuides != stack)
        {
            stackedGuides = stack;
            GuidePage.VerticalScrollBarVisibility = stack ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            PopulatedDetails.VerticalScrollBarVisibility = stack ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            Grid.SetColumn(DetailPane, stack ? 0 : 1);
            Grid.SetRow(DetailPane, stack ? 1 : 0);
            QueueLayoutRow.Height = stack ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
            QueueListRegion.MinHeight = stack ? 110 : 0;
            DetailPane.BorderThickness = stack ? new Thickness(0, 1, 0, 0) : new Thickness(1, 0, 0, 0);
        }
        QueueListRegion.MaxHeight = stack ? Math.Clamp(args.NewSize.Height * .4, 140, 300) : double.PositiveInfinity;
        var detailWidth = stack ? 0 : Math.Clamp(width * .28, 248, 306);
        DetailColumn.Width = new GridLength(detailWidth);
        SearchField.Width = Math.Clamp(width - detailWidth - 330, 103, 192);
    }

    private void GuideSelected(object sender, SelectionChangedEventArgs args) { if (!rebuildingGuides) RefreshSelectedDetail(); }
    private void PartSelected(object sender, SelectionChangedEventArgs args) { if (!changingParts && SelectedGuide is { } entry) RefreshPartLabel(entry); }
    private void SearchChanged(object sender, TextChangedEventArgs args) { if (!updating) RefreshQueue(); }
    private void FilterChanged(object sender, RoutedEventArgs args)
    {
        if (sender is not RadioButton { Tag: string kind }) return;
        guideFilter = kind switch { "progress" => GuideStatus.InProgress, "queued" => GuideStatus.Queued, "completed" => GuideStatus.Completed, _ => null };
        if (!updating) RefreshQueue();
    }

    private void SetFirstGuide(bool first)
    {
        if (first == IsFirstGuide) return;
        // Reuse the add dialog without a scrim or a focus trap on first launch.
        if (first)
        {
            SearchGuide.Clear();
            AllFilter.IsChecked = true;
            NewGuide.Clear();
            SetGuideError(null);
            GuideScrim.Children.Remove(GuideDialog);
            FirstGuide.Content = GuideDialog;
        }
        else
        {
            FirstGuide.Content = null;
            GuideScrim.Children.Add(GuideDialog);
        }
        GuideLayout.Visibility = CancelGuideButton.Visibility = first ? Visibility.Collapsed : Visibility.Visible;
        GuideDialog.SetResourceReference(Border.BackgroundProperty, first ? "BackgroundBrush" : "DialogBrush");
        GuideDialog.BorderThickness = new Thickness(first ? 0 : 1);
        GuideDialog.Width = first ? 482 : 450;
        KeyboardNavigation.SetTabNavigation(GuideDialog, first ? KeyboardNavigationMode.Continue : KeyboardNavigationMode.Cycle);
        AddHeading.Text = first ? "添加第一个视频" : "添加视频";
        AddHeading.FontSize = first ? 20 : 16;
    }

    private void AddClicked(object sender, RoutedEventArgs args)
    {
        EndRecording();
        SetGuideError(null);
        NewGuide.Clear();
        GuideScrim.Visibility = Visibility.Visible;
        ToastBox.Visibility = Visibility.Collapsed;
        Shell.IsHitTestVisible = false;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => { if (IsAddingGuide) NewGuide.Focus(); }));
    }

    private void CloseAdd()
    {
        if (!IsAddingGuide || adding) return;
        GuideScrim.Visibility = Visibility.Collapsed;
        Shell.IsHitTestVisible = true;
        if (GuideList.SelectedItem is GuideRow row) GuideList.ScrollIntoView(row);
        AddGuideButton.Focus();
    }

    private void SetGuideError(string? message)
    {
        GuideError.Text = message ?? string.Empty;
        GuideError.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        if (message is null) NewGuide.ClearValue(Control.BorderBrushProperty);
        else NewGuide.SetResourceReference(Control.BorderBrushProperty, "DangerBrush");
    }

    private async Task AddAsync(bool play)
    {
        var first = IsFirstGuide;
        if (adding || (!first && !IsAddingGuide)) return;
        if (string.IsNullOrWhiteSpace(NewGuide.Text)) { SetGuideError("请输入 B 站链接或 BV 号。"); NewGuide.Focus(); return; }
        SetGuideError(null);
        adding = true;
        CancelGuideButton.IsEnabled = SubmitGuideButton.IsEnabled = AddPlayButton.IsEnabled = false;
        NewGuide.IsReadOnly = true;
        var added = false;
        try
        {
            added = await host.AddAsync(NewGuide.Text, play, CurrentGuideFolder?.Id);
            if (!added) SetGuideError(host.StatusText);
        }
        catch (Exception error)
        {
            // Playback can fail after the guide has already been saved and the form has disappeared.
            if (first && !IsFirstGuide) Status(error.Message);
            else SetGuideError(error.Message);
        }
        finally
        {
            adding = false;
            CancelGuideButton.IsEnabled = SubmitGuideButton.IsEnabled = AddPlayButton.IsEnabled = true;
            NewGuide.IsReadOnly = false;
        }
        if (added)
        {
            if (first) GuideList.Focus(); else CloseAdd();
            if (!play) Status(host.StatusText);
        }
        else NewGuide.Focus();
    }

    private void CancelAddClicked(object sender, RoutedEventArgs args) => CloseAdd();
    private async void SubmitAddClicked(object sender, RoutedEventArgs args) => await AddAsync(false);
    private async void AddPlayClicked(object sender, RoutedEventArgs args) => await AddAsync(true);
    private async void GuideInputKey(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter) { args.Handled = true; await AddAsync(false); }
    }
    private async void GuideListKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter) { args.Handled = true; await PlaySelectedGuideAsync(); }
    }
    private async void GuideDoubleClicked(object sender, MouseButtonEventArgs args)
    {
        if (args.ChangedButton == MouseButton.Left && args.OriginalSource is DependencyObject origin &&
            ItemsControl.ContainerFromElement(GuideList, origin) is ListBoxItem) await PlaySelectedGuideAsync();
    }
    private async void PlayCurrentClicked(object sender, RoutedEventArgs args) => await PlaySelectedGuideAsync();
    private async Task PlaySelectedGuideAsync()
    {
        if (SelectedGuide is not { } guide) return;
        var part = (Parts.SelectedItem as PartChoice)?.Number ?? guide.Part;
        await host.TryAsync(() => host.PlayAsync(new BiliVideo(guide.Id, part)));
    }
    private async void ResumeLastClicked(object sender, RoutedEventArgs args)
    {
        if (BiliAddress.NormalizeId(host.Settings.LastVideoId) is { } id)
            await host.TryAsync(() => host.PlayAsync(new BiliVideo(id, Math.Max(1, host.Settings.LastPart))));
    }
    private void CompleteClicked(object sender, RoutedEventArgs args)
    {
        if (SelectedGuide is not { } guide) return;
        GuideQueue.SetCompleted(host.Settings, guide.Id, !guide.Completed);
        host.SaveSoon();
        RefreshQueue(guide.Id);
        Status(guide.Completed ? "已标记看完。" : "已取消完成。");
    }
    private void RemoveClicked(object sender, RoutedEventArgs args)
    {
        if (SelectedGuide is not { } guide) return;
        GuideQueue.Remove(host.Settings, guide.Id);
        host.SaveSoon();
        RefreshQueue();
        Status("已从视频队列移除。");
    }
}
