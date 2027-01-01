using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private MultiplayerServer[]? _mpRowSource;
    private string? _mpActiveKey;

    private void MpRefresh_Click(object sender, RoutedEventArgs e) =>
        MultiplayerActionAsync("refresh", _multiplayer.RefreshAsync);

    private void MpClear_Click(object sender, RoutedEventArgs e)
    {
        MpSearch.Text = "";
        MpSearch.Focus(FocusState.Programmatic);
    }

    private void MpSearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (!MpVisible || _mpView != MultiplayerView.Explore || MpRows is null) return;
        FilterMultiplayerRows();
        MpRowsScroll.ChangeView(null, 0, null, true);
    }

    private void RefreshMultiplayerRows(bool locked)
    {
        var list = _multiplayer.Loading ? Array.Empty<MultiplayerServer>() : _multiplayer.Snapshot.Servers;
        if (_mpRowSource != list)
        {
            MpRows.Children.Clear();
            if (_mpPreviewServer is { } preview)
            {
                if (MultiplayerMedia.RebindPreview(preview, list) is { } current) _mpPreviewServer = current;
                else ClearMultiplayerPreview();
            }
            for (int i = 0; i < list.Length; ++i) MpRows.Children.Add(MakeMultiplayerRow(list[i], i));
            _mpRowSource = list;
        }
        foreach (Grid row in MpRows.Children)
        {
            var server = (MultiplayerServer)row.Tag;
            ((Button)row.Children[0]).IsEnabled = !locked;
            ((Button)row.Children[3]).IsEnabled = !locked;
            DescribeMultiplayerRow(row, server);
        }
        FilterMultiplayerRows();
    }

    private void DescribeMultiplayerRow(Grid row, MultiplayerServer server)
    {
        var name = (Button)row.Children[0];
        bool selected = server == _mpPreviewServer;
        bool preview = !_highContrast && !selected && name.Tag is true;
        var action = MpText(preview ? "preview" : "details");
        var status = ((TextBlock)row.Children[2]).Text;
        var repos = ((TextBlock)row.Children[1]).Text;
        string label = server.Name + " · " + action + " · " + status + " · " + repos;
        if (AutomationProperties.GetName(name) != label) DescribeMp(name, label);
        AutomationProperties.SetItemStatus(name, selected || server.Key == _mpActiveKey ? MpText("selected") : "");
    }

    private void FilterMultiplayerRows()
    {
        string query = MpSearch.Text.Trim();
        int count = 0;
        foreach (Grid row in MpRows.Children)
        {
            var server = (MultiplayerServer)row.Tag;
            bool match = query.Length == 0 || server.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                server.Listing is { } listing && (listing.Repos.Any(s => s.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                MpLocal(listing.Summary).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                MpText(listing.Access).Contains(query, StringComparison.OrdinalIgnoreCase));
            row.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
            if (match) count++;
        }
        if (_mpPreviewServer is { } selected && !MpRows.Children.OfType<Grid>().Any(r =>
            r.Visibility == Visibility.Visible && (MultiplayerServer)r.Tag == selected)) ClearMultiplayerPreview();
        MpEmpty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        MpClear.Visibility = query.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
        MpEmptyText.Text = MpText(_multiplayer.Loading ? "loading" : query.Length != 0 ? "searchEmpty" :
            _multiplayer.Unavailable ? "unavailable" : "empty");
    }

    private Grid MakeMultiplayerRow(MultiplayerServer server, int index)
    {
        var listing = server.Listing;
        var style = (Style)MultiplayerPane.Resources["MpCommand"];
        bool details = listing is { Joinable: false } or { Supported: false };
        string status = listing is null ? MpText("community") : MultiplayerPopulation(listing);
        string repos = listing is null ? "FasterMP" :
            MultiplayerListing.SafeText(string.Join(" / ", listing.Repos.Select(RepositoryColors.Label)));
        string action = MpText(details ? "inspect" : "more");
        var row = new Grid
        {
            Tag = server, ColumnSpacing = 8, Padding = new Thickness(5, 0, 6, 0),
            BorderBrush = new SolidColorBrush(Color.FromArgb(52, 209, 203, 225)), BorderThickness = new Thickness(0, 0, 0, 1)
        };
        foreach (double factor in new[] { 1.5, 1.1, 1.35, 1 })
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(factor, GridUnitType.Star) });
        var label = new TextBlock { Text = server.Name, TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var name = new Button { Style = style, Content = label, Padding = new Thickness(0), Tag = listing?.Media.Available == true,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        var repo = new TextBlock { Text = repos, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center };
        var population = new TextBlock { Text = status, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center };
        var choose = new Button { Style = style, Content = action + "  ›", Padding = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Right,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 218, 156)) };
        AutomationProperties.SetAutomationId(name, "MultiplayerDetails" + index);
        AutomationProperties.SetAutomationId(choose, "MultiplayerServer" + index);
        DescribeMp(choose, action + " · " + server.Name);
        ToolTipService.SetToolTip(repo, repos);
        ToolTipService.SetToolTip(population, status);
        name.Click += (_, _) =>
        {
            if (!_highContrast && name.Tag is true && server != _mpPreviewServer)
                PreviewServer(server);
            else
            {
                if (server != _mpPreviewServer) ClearMultiplayerPreview();
                ShowMultiplayerDetails(server);
            }
        };
        row.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        row.Tapped += (_, e) =>
        {
            if (!name.IsEnabled || e.OriginalSource is not DependencyObject node) return;
            while (node != row)
            {
                if (node is Button || VisualTreeHelper.GetParent(node) is not { } parent) return;
                node = parent;
            }
            PreviewServer(server);
        };
        choose.Click += (_, _) =>
        {
            if (_mpView != MultiplayerView.Explore || !_multiplayer.Contains(server)) return;
            if (!details && server.IsOfficial) { OpenMultiplayerView(MultiplayerView.Official); return; }
            PreviewServer(server);
            if (details) { ShowMultiplayerDetails(server); return; }
            MultiplayerActionAsync("select", async token =>
            {
                if (await _multiplayer.SelectAsync(server, token)) await JoinSelectedMultiplayerAsync(token);
            });
        };
        foreach (var cell in new FrameworkElement[] { name, repo, population, choose })
        {
            Grid.SetColumn(cell, row.Children.Count);
            row.Children.Add(cell);
        }
        SizeMultiplayerRow(row);
        return row;
    }

    private void MpRowsScroll_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.NewSize.Height == args.PreviousSize.Height) return;
        foreach (Grid item in MpRows.Children) SizeMultiplayerRow(item);
    }

    private void SizeMultiplayerRow(Grid row)
    {
        row.ColumnDefinitions[1].Width = MpHeadings.ColumnDefinitions[1].Width;
        row.ColumnDefinitions[3].Width = MpHeadings.ColumnDefinitions[3].Width;
        row.Children[1].Visibility = MpRepoHeading.Visibility;
        double font = MpAddress.FontSize;
        // Fit whole rows at rest without shrinking the text or the hit area.
        double available = MpRowsScroll.ActualHeight;
        double preferred = Math.Clamp(font * 3.25, 37, 76);
        double scale = MpRowsScroll.XamlRoot?.RasterizationScale ?? 1;
        double minimum = Math.Ceiling(Math.Max(34, font * 2.6) * scale);
        double count = Math.Min(Math.Round(available / preferred), Math.Floor(available * scale / minimum));
        double height = Math.Floor(available * scale / Math.Max(1, count)) / scale;
        row.Height = count < 1 ? preferred : Math.Min(height, preferred * 1.2);
        ((TextBlock)((Button)row.Children[0]).Content).FontSize = font * 1.04;
        ((TextBlock)row.Children[1]).FontSize = font;
        ((TextBlock)row.Children[2]).FontSize = font;
        ((Button)row.Children[3]).FontSize = font;
    }

    private void MpAddress_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Enter || !MpConnect.IsEnabled || args.KeyStatus.WasKeyDown) return;
        args.Handled = true;
        ConnectMultiplayerAddress();
    }

    private void MpAddress_Changed(TextBox sender, TextBoxTextChangingEventArgs e)
    {
        if (MpProblem is not null) MpProblem.Visibility = Visibility.Collapsed;
    }

    private void MpConnect_Click(object sender, RoutedEventArgs args) => ConnectMultiplayerAddress();

    private void SetMultiplayerProblem(string key)
    {
        MpProblem.Text = MpText(key);
        MpProblem.Visibility = Visibility.Visible;
        MpAddress.Focus(FocusState.Programmatic);
    }

    private void ConnectMultiplayerAddress()
    {
        if (_mpView != MultiplayerView.Explore || !MpConnect.IsEnabled) return;
        string endpoint = MpAddress.Text.Trim();
        if (!MultiplayerServer.IsValidAddress(endpoint)) { SetMultiplayerProblem("badAddress"); return; }
        MultiplayerActionAsync("add", token => AddMultiplayerServerAsync(endpoint, token));
    }
}
