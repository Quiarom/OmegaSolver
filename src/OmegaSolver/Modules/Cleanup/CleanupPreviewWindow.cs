using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using OmegaSolver.Core;
using OmegaSolver.Modules.Toolbox;

namespace OmegaSolver.Modules.Cleanup;

internal sealed class CleanupPreviewWindow : Window
{
    private readonly Func<CancellationToken, Task<CleanupPlan>> _analyze;
    private readonly Func<CleanupPlan, Task<OneClickCleanupResult>> _apply;
    private readonly TabControl _tabs = new();
    private readonly DataGrid _candidates = CreateGrid("CleanupPreview_SizeColumn");
    private readonly DataGrid _exclusions = CreateGrid("CleanupPreview_ReasonColumn", wrapDetails: true);
    private readonly TabItem _omissions = new();
    private readonly TabItem _described = new() { Header = Loc.Get("CleanupPreview_Described") };
    private readonly TextBlock _status = Line("CleanupPreview_Initial");
    private readonly Button _analyzeButton = Action("CleanupPreview_Analyze");
    private readonly Button _applyButton = Action("CleanupPreview_Apply");
    private readonly Button _closeButton = Action("Toolbar_Close");
    private CancellationTokenSource? _cancellation;
    private CleanupPlan? _plan;
    private bool _applying;

    internal CleanupPreviewWindow(Window owner, Func<CancellationToken, Task<CleanupPlan>> analyze,
        Func<CleanupPlan, Task<OneClickCleanupResult>>? apply = null)
    {
        Owner = owner;
        _analyze = analyze;
        _apply = apply ?? CleanupOps.ApplyOneClickPreviewAsync;
        Title = Loc.Get("CleanupPreview_Title");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 865;
        Height = 570;
        MinWidth = 575;
        MinHeight = 410;
        ShowInTaskbar = false;

        var layout = new DockPanel { Margin = new Thickness(18) };
        var heading = new StackPanel();
        heading.Children.Add(new TextBlock { Text = Title, FontSize = 23, FontWeight = FontWeights.SemiBold });
        heading.Children.Add(Line("CleanupPreview_Scope"));
        heading.Children.Add(Line("CleanupPreview_Irreversible"));
        DockPanel.SetDock(heading, Dock.Top);
        layout.Children.Add(heading);

        var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(_analyzeButton);
        buttons.Children.Add(_applyButton);
        buttons.Children.Add(_closeButton);
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        footer.Children.Add(_status);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);

        _omissions.Header = Loc.Get("CleanupPreview_Excluded");
        _omissions.Content = _exclusions;
        _tabs.Margin = new Thickness(0, 12, 0, 0);
        _tabs.Items.Add(new TabItem { Header = Loc.Get("CleanupPreview_Candidates"), Content = _candidates });
        _tabs.Items.Add(_omissions);
        _tabs.Items.Add(_described);
        ShowDescribedSteps([]);
        layout.Children.Add(_tabs);
        Content = layout;

        _applyButton.IsEnabled = false;
        _analyzeButton.Click += async (_, _) => await AnalyzeAsync();
        _applyButton.Click += async (_, _) => await ApplyAsync();
        _closeButton.Click += (_, _) =>
        {
            if (_cancellation is not null) _cancellation.Cancel();
            else Close();
        };
        Closing += (_, e) =>
        {
            if (_applying) e.Cancel = true;
            _cancellation?.Cancel();
        };
    }

    private async Task AnalyzeAsync()
    {
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        _plan = null;
        Ready(false);
        ShowDescribedSteps([]);
        _closeButton.Content = Loc.Get("Opt_Cancel");
        _status.Text = Loc.Get("CleanupPreview_Analyzing");
        try
        {
            _plan = await _analyze(cancellation.Token);
            _candidates.ItemsSource = Rows(_plan.Files.Select(file => new Row(
                Path.GetDirectoryName(file.Path)!, Path.GetFileName(file.Path), Humanize.Bytes(file.Identity.Length))));
            DisplayOmissions(_plan.Exclusions);
            _tabs.SelectedIndex = _plan.Files.Count == 0 && _plan.Exclusions.Count > 0 ? 1 : 0;
            int files = _plan.Files.Count;
            int exclusions = _plan.Exclusions.Count;
            _status.Text = Loc.Get("CleanupPreview_Summary",
                Loc.Get(files == 1 ? "CleanupPreview_OneCandidate" : "CleanupPreview_CandidateCount", files),
                Humanize.Bytes(_plan.Files.Sum(x => x.Identity.Length)),
                Loc.Get(exclusions == 1 ? "CleanupPreview_OneExclusion" : "CleanupPreview_ExclusionCount", exclusions));
        }
        catch (OperationCanceledException) { _status.Text = Loc.Get("CleanupPreview_Cancelled"); }
        catch (Exception ex) { _status.Text = Loc.Get("CleanupPreview_Error", ex.Message); }
        finally
        {
            _cancellation = null;
            _closeButton.Content = Loc.Get("Toolbar_Close");
            Ready(true);
        }
    }

    private async Task ApplyAsync()
    {
        if (_plan is not { } plan) return;
        try
        {
            if (!Confirm.HeavyAction(Loc.Get("Confirm_FullClean_Title"), Loc.Get("Confirm_FullClean_Message"), this))
                return;

            _plan = null;
            _applying = true;
            Ready(false);
            _closeButton.IsEnabled = false;
            _status.Text = Loc.Get("CleanupPreview_Applying");
            DateTime started = DateTime.Now;
            var (result, failedSteps, report, timedOut) = await _apply(plan);
            DisplayOmissions(result.Skipped);
            ShowDescribedSteps(failedSteps);
            _tabs.SelectedItem = failedSteps.Count > 0 ? _described : _omissions;
            _status.Text = Loc.Get("CleanupPreview_Result", result.Deleted, result.Skipped.Count);
            if (timedOut) _status.Text = $"{Loc.Get("CleanupPreview_ApplyTimedOut")} {_status.Text}";
            CleanupOps.WriteReport(report);
            CleanupReportWindow.Show(this, report, Loc.Get("Task_FullClean_Title"), started, DateTime.Now - started);
            _ = DiagnosticsService.RunAsync(false);
        }
        catch (Exception ex) { _status.Text = Loc.Get("CleanupPreview_Error", ex.Message); }
        finally
        {
            _applying = false;
            _closeButton.IsEnabled = true;
            Ready(true);
        }
    }

    private void Ready(bool enabled)
    {
        _analyzeButton.IsEnabled = enabled;
        _applyButton.IsEnabled = enabled && _plan is not null;
        if (!enabled)
        {
            _candidates.ItemsSource = null;
            _exclusions.ItemsSource = null;
        }
    }

    private void ShowDescribedSteps(IReadOnlyList<string> failedSteps)
    {
        var content = new StackPanel { Margin = new Thickness(10) };
        content.Children.Add(Line("CleanupPreview_StepEstimate"));
        foreach (string key in new[] { "Services", "Prefetch", "Dns", "Bin" })
            content.Children.Add(Line("CleanupPreview_Step" + key));

        if (failedSteps.Count > 0)
        {
            var heading = Line("CleanupPreview_StepFailed");
            heading.FontWeight = FontWeights.SemiBold;
            content.Children.Add(heading);
            foreach (string step in failedSteps)
                content.Children.Add(Line(step));
        }
        _described.Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private void DisplayOmissions(IReadOnlyList<CleanupExclusion> exclusions)
    {
        _omissions.Header = $"{Loc.Get("CleanupPreview_Excluded")} ({exclusions.Count:N0})";
        _exclusions.ItemsSource = Rows(exclusions.Select(item => new Row(
            Path.GetDirectoryName(item.Path) ?? item.Path, Path.GetFileName(item.Path), Loc.Get(item.Reason))));
    }

    private static ListCollectionView Rows(IEnumerable<Row> rows)
    {
        var view = new ListCollectionView(rows.OrderBy(row => row.Folder, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase).ToList());
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(Row.Folder)));
        return view;
    }

    private static DataGrid CreateGrid(string details, bool wrapDetails = false)
    {
        var grid = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, CanUserDeleteRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column, EnableRowVirtualization = true
        };
        VirtualizingPanel.SetIsVirtualizingWhenGrouping(grid, true);
        var groupHeader = new FrameworkElementFactory(typeof(TextBlock));
        groupHeader.SetBinding(TextBlock.TextProperty, new Binding(nameof(CollectionViewGroup.Name)));
        groupHeader.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        groupHeader.SetValue(TextBlock.MarginProperty, new Thickness(5));
        grid.GroupStyle.Add(new GroupStyle { HeaderTemplate = new DataTemplate { VisualTree = groupHeader } });
        var name = new DataGridTextColumn { Header = Loc.Get("CleanupPreview_PathColumn"), Binding = new Binding(nameof(Row.Name)) };
        var detail = new DataGridTextColumn { Header = Loc.Get(details), Binding = new Binding(nameof(Row.Detail)) };
        if (wrapDetails)
        {
            var wrap = new Style(typeof(TextBlock), DataGridTextColumn.DefaultElementStyle);
            wrap.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
            name.ElementStyle = wrap;
            detail.ElementStyle = wrap;
            grid.CanUserResizeColumns = false;
            grid.SizeChanged += (_, e) =>
            {
                double width = Math.Max(0, e.NewSize.Width - grid.BorderThickness.Left -
                    grid.BorderThickness.Right - SystemParameters.VerticalScrollBarWidth);
                name.Width = new DataGridLength(width * 0.45);
                detail.Width = new DataGridLength(width * 0.55);
            };
        }
        else
        {
            name.Width = new DataGridLength(3, DataGridLengthUnitType.Star);
            detail.Width = new DataGridLength(2, DataGridLengthUnitType.Star);
        }
        grid.Columns.Add(name);
        grid.Columns.Add(detail);
        return grid;
    }

    private static TextBlock Line(string key) => new()
    {
        Text = Loc.Get(key), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 8, 0)
    };

    private static Button Action(string key) => new()
    {
        Content = Loc.Get(key), Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(6, 0, 0, 0)
    };

    private sealed record Row(string Folder, string Name, string Detail);
}
