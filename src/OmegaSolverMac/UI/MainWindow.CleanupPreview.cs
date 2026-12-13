using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using OmegaSolver.Core;
using OmegaSolver.Services;

namespace OmegaSolver.UI;

public partial class MainWindow
{
    private bool _cleanupPending;

    private async Task RunCardAsync(ActionCard card, Button button)
    {
        bool all = card.TitleKey == "Act_AllInOne";
        bool caches = all || card.TitleKey == "Act_Caches";
        bool logs = all || card.TitleKey == "Act_Logs";
        bool trash = all || card.TitleKey == "Act_Trash";
        if (!caches && !logs && !trash)
        {
            await RunWithOverlay(card, button);
            return;
        }

        if (_cleanupPending) return;
        _cleanupPending = true;
        button.IsEnabled = false;
        SetStatus(MacLoc.L("Cleanup_Scanning"));
        try
        {
            var plan = await MacCleanup.PreviewAsync(caches, logs, trash);
            if (await ShowCleanupPreviewAsync(MacLoc.L(card.TitleKey), plan.Items, all, trash))
            {
                await RunWithOverlay(card, button, all
                    ? (p, ct) => AllInOneAsync(plan, p, ct)
                    : (p, ct) => MacCleanup.ApplyAsync(plan, p, ct));
            }
            else
                SetStatus(MacLoc.L("Cleanup_Cancelled"));
        }
        catch (Exception ex)
        {
            SetStatus("✖ " + MacLoc.L("Cleanup_PreviewFailed"));
            OmegaLog.Write($"[MacCleanup] Preview: {ex.GetType().Name} (0x{ex.HResult:X8})");
        }
        finally
        {
            button.IsEnabled = true;
            _cleanupPending = false;
        }
    }

    private Task<bool> ShowCleanupPreviewAsync(string action, IReadOnlyList<CleanupPreviewItem> items, bool all, bool trash)
    {
        var body = new StackPanel { Spacing = 10 };
        var local = items.Where(item => !item.RequiresElevation).ToList();
        body.Children.Add(Text(MacLoc.L("Cleanup_Local"), heading: true));
        body.Children.Add(Text(string.Format(MacLoc.L("Cleanup_Candidates"),
            local.Sum(item => (long)item.Files), SvcUtil.Bytes(local.Sum(item => item.Bytes)),
            local.Sum(item => (long)item.Directories))));
        foreach (var item in local)
        {
            body.Children.Add(Row(item.Label, item.Path, string.Format(MacLoc.L("Cleanup_Candidates"),
                item.Files, SvcUtil.Bytes(item.Bytes), item.Directories) +
                (item.Excluded == 0 && item.Errors == 0 ? "" : "\n" +
                    string.Format(MacLoc.L("Cleanup_Exceptions"), item.Excluded, item.Errors))));
        }

        if (items.Any(item => item.RequiresElevation) || all)
        {
            body.Children.Add(Text(MacLoc.L("Cleanup_Unestimated"), heading: true));
            foreach (var item in items.Where(item => item.RequiresElevation))
                body.Children.Add(Row(item.Label, item.Path, MacLoc.L("Cleanup_Elevated")));
            if (all) body.Children.Add(Text(MacLoc.L("Cleanup_OtherSteps")));
        }

        body.Children.Add(Text(MacLoc.L("Cleanup_Excluded")));
        if (trash) body.Children.Add(Text(MacLoc.L("Cleanup_TrashScope")));
        var dialog = new Window
        {
            Title = MacLoc.L("Cleanup_Preview"),
            Width = 640,
            Height = 530,
            MinWidth = 440,
            MinHeight = 380,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Res("ThemeWindowBackground")
        };
        var cancel = new Button { Content = MacLoc.L("Cleanup_Cancel"), IsCancel = true };
        cancel.Click += (_, _) => dialog.Close(false);
        var apply = new Button
        {
            Name = "ApplyCleanup", Content = MacLoc.L("Cleanup_Apply"),
            Background = Res("ThemeCleanBackground"), Foreground = Res("ThemeMainText")
        };
        apply.Click += (_, _) => dialog.Close(true);
        var footer = new StackPanel { Spacing = 10 };
        footer.Children.Add(Text(MacLoc.L("Cleanup_Warning")));
        footer.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8,
            Children = { cancel, apply }
        });
        var layout = new DockPanel { Margin = new Thickness(22) };
        var title = new StackPanel
        {
            Spacing = 6, Margin = new Thickness(0, 0, 0, 16),
            Children = { Text(action, heading: true, size: 23), Text(MacLoc.L("Cleanup_Intro")) }
        };
        footer.Margin = new Thickness(0, 16, 0, 0);
        DockPanel.SetDock(title, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(title);
        layout.Children.Add(footer);
        layout.Children.Add(new ScrollViewer { Content = body, Padding = new Thickness(0, 0, 8, 0) });
        dialog.Content = layout;
        return dialog.ShowDialog<bool>(this);

        Border Row(string label, string path, string description) => new()
        {
            Padding = new Thickness(12), CornerRadius = new CornerRadius(8),
            Background = Res("ThemeCardBackground"), BorderBrush = Res("ThemeBorder"), BorderThickness = new Thickness(1),
            Child = new StackPanel { Spacing = 3, Children = { Text(label, heading: true), Text(path), Text(description) } }
        };

        TextBlock Text(string text, bool heading = false, int size = 13) => new()
        {
            Text = text, TextWrapping = TextWrapping.Wrap, FontSize = size,
            Foreground = Res(heading ? "ThemeMainText" : "ThemeSecondaryText"),
            FontWeight = heading ? FontWeight.SemiBold : FontWeight.Normal
        };
    }
}
