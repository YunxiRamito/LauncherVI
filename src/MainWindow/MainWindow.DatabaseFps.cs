using System.Net.Http;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace LauncherVI;

public sealed partial class MainWindow
{
    // The database rebuilds its visual tree on refresh, language changes and layout breakpoints.
    private ScoutFpsQuery? _estimateQuery;
    private ScoutFpsEstimate? _estimateResult;
    private CancellationTokenSource? _estimateRequest;
    private bool _estimateExpanded;
    private string _estimateStatus = "";

    private void RenderScoutEstimate(ScoutSnapshot data)
    {
        // Keep an explicit detail-page destination even when this snapshot has
        // only local results for it. Do not silently query a different repository.
        string[] repos = data.Repos.Where(r => r.Samples > 0 ||
            string.Equals(r.Repo, _estimateQuery?.Repo, StringComparison.OrdinalIgnoreCase))
            .Select(r => r.Repo).ToArray();
        string? Find(string? name) => repos.FirstOrDefault(r => string.Equals(r, name, StringComparison.OrdinalIgnoreCase));
        string selected = Find(_estimateQuery?.Repo) ?? Find(SelectedRepository) ?? repos.FirstOrDefault() ?? "";
        var gpuDefault = string.IsNullOrWhiteSpace(_frameSettings.GpuOverride) ? _localGpu : _frameSettings.GpuOverride.Trim();
        var query = _estimateQuery ?? new ScoutFpsQuery(selected, gpuDefault);
        if (query.Repo != selected)
        {
            ClearScoutEstimate();
            query = query with { Repo = selected };
        }
        _estimateQuery = query;

        var form = new StackPanel { Spacing = 12 };
        var output = new StackPanel { Visibility = Visibility.Collapsed };
        var status = DbText("", 13, wrap: true);
        AutomationProperties.SetAutomationId(status, "ScoutEstimateStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        Button run = null!, share = null!;

        void Edit(ScoutFpsQuery next)
        {
            if (next == query || !DatabaseBody.Children.Contains(output)) return;
            query = _estimateQuery = next;
            ClearScoutEstimate();
            ShowResult();
        }

        FrameworkElement Field(Control control, string id, string key)
        {
            control.HorizontalAlignment = HorizontalAlignment.Stretch;
            control.MinWidth = 0;
            string caption = Db(key) + (id == "Upscaler" ? "  ·  DLSS / FSR" : "");
            AutomationProperties.SetName(control, caption);
            AutomationProperties.SetAutomationId(control, "ScoutEstimate" + id);
            return new StackPanel { Spacing = 4, Children = { DbText(caption, 13), control } };
        }

        FrameworkElement Choice(string id, string key, string current, string[] values, Action<string> changed)
        {
            var combo = new LauncherComboBox
            {
                ItemsSource = values.Select(value => id == "Upscaler" && value == "off" ? Db("Native") : EstimateOption(value)).ToArray(),
                SelectedIndex = Array.IndexOf(values, current),
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedIndex >= 0) changed(values[combo.SelectedIndex]);
            };
            return Field(combo, id, key);
        }

        var repo = Choice("Repo", "Name", query.Repo, repos, value => Edit(query with { Repo = value }));
        var target = Choice("Target", "Target", query.TargetFps.ToString(), ["30", "45", "60"],
            value => Edit(query with { TargetFps = int.Parse(value) }));
        var names = ScoutFpsQuery.GpuChoices(data);
        var gpu = new AutoSuggestBox
        {
            Text = query.Gpu, PlaceholderText = Db("GpuHint"), MaxSuggestionListHeight = 220, UpdateTextOnSelect = true
        };
        gpu.GotFocus += (_, _) => { if (gpu.Text.Length == 0) gpu.ItemsSource = names; };
        gpu.TextChanged += (box, args) =>
        {
            if (args.Reason == AutoSuggestionBoxTextChangeReason.ProgrammaticChange) return;
            string text = box.Text;
            if (text.Length > 120) box.Text = text = text[..120];
            Edit(query with { Gpu = text });
            if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
            string[] parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            box.ItemsSource = names.Where(name => parts.All(part =>
                name.Contains(part, StringComparison.OrdinalIgnoreCase))).ToArray();
        };
        gpu.QuerySubmitted += (sender, args) =>
        {
            if (args.ChosenSuggestion is string name) Edit(query with { Gpu = name });
            else
            {
                Edit(query with { Gpu = sender.Text });
                _ = SubmitAsync();
            }
        };
        bool wide = DatabaseDetail.ActualWidth >= 735;
        var fields = wide ? DbGrid(1, 1.35, .52) : DbGrid(1, .48);
        DbPlace(fields, repo, 0);
        var model = Field(gpu, "Gpu", "Card");
        if (wide) DbPlace(fields, model, 1);
        DbPlace(fields, target, wide ? 2 : 1);
        form.Children.Add(DbText(Db("EstimateLead"), 13, muted: true, wrap: true));
        form.Children.Add(fields);
        if (!wide) form.Children.Add(model);

        var advanced = DbGrid(1, 1);
        advanced.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        advanced.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        DbPlace(advanced, Choice("Resolution", "Resolution", query.Resolution, ["", "1080p", "1440p", "4k", "720p"],
            value => Edit(query with { Resolution = value })), 0);
        DbPlace(advanced, Choice("Upscaler", "Upscaler", query.Upscaler,
            ["", "dlss-performance", "dlss-balanced", "dlss-quality", "off"],
            value => Edit(query with { Upscaler = value })), 1);
        DbPlace(advanced, Choice("Profile", "Profile", query.ConsoleProfile, ["", "series-x", "series-s"],
            value => Edit(query with { ConsoleProfile = value })), 0, 1);
        DbPlace(advanced, Choice("RayTracing", "RayTracing", query.RayTracing, ["", "on", "off"],
            value => Edit(query with { RayTracing = value })), 1, 1);
        var options = new Expander
        {
            Header = Db("Options"), Content = advanced, IsExpanded = _estimateExpanded,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetAutomationId(options, "ScoutEstimateOptions");
        options.Expanding += (_, _) => _estimateExpanded = true;
        options.Collapsed += (_, _) => _estimateExpanded = false;
        form.Children.Add(options);

        run = DbButton(Db("EstimateRun"), "ScoutEstimateRun", () => _ = SubmitAsync());
        share = DbButton(Db("ShareEstimate"), "ScoutEstimateShare", () => _ = ShareAsync());
        run.Template = (ControlTemplate)Root.Resources["LaunchButtonTemplate"];
        run.Background = DbBrush("AccentBrush");
        run.Foreground = DbBrush("AccentLabelBrush");
        run.BorderBrush = DbBrush("LaunchBorderBrush");
        share.Template = (ControlTemplate)Root.Resources["SolidSurfaceButtonTemplate"];
        share.Background = DbBrush("ControlRestBrush");
        share.BorderBrush = DbBrush("ControlStrokeBrush");
        run.BorderThickness = share.BorderThickness = new Thickness(1);
        run.HorizontalAlignment = share.HorizontalAlignment = HorizontalAlignment.Stretch;
        var actions = DbGrid(1, 1.2);
        actions.MaxWidth = 440;
        actions.HorizontalAlignment = HorizontalAlignment.Left;
        DbPlace(actions, run, 0);
        DbPlace(actions, share, 1);
        form.Children.Add(actions);
        form.Children.Add(status);
        DatabaseBody.Children.Add(DbCard(form));
        DatabaseBody.Children.Add(output);
        ShowResult();

        void ShowResult()
        {
            run.IsEnabled = _estimateRequest is null;
            status.Text = _estimateStatus.Length == 0 ? "" : Db(_estimateStatus);
            status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            output.Children.Clear();
            output.Visibility = _estimateResult is null ? Visibility.Collapsed : Visibility.Visible;
            if (_estimateResult is not { } result) return;
            output.Children.Add(EstimateCard(result));
            LauncherCornerStyle.Sweep(output);
        }

        bool Ready()
        {
            if (!string.IsNullOrWhiteSpace(query.Gpu) && query.Repo.Length > 0) return true;
            _estimateStatus = "EstimateMissing";
            ShowResult();
            if (query.Repo.Length > 0) gpu.Focus(FocusState.Programmatic);
            return false;
        }

        async Task SubmitAsync()
        {
            if (gpu.Text != query.Gpu) Edit(query with { Gpu = gpu.Text });
            if (_estimateRequest is not null || !Ready()) return;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _estimateRequest = request;
            _estimateResult = null;
            _estimateStatus = "EstimateBusy";
            ShowResult();
            ScoutFpsEstimate? estimate = null;
            string message;
            try
            {
                estimate = await ScoutFpsEstimate.LoadAsync(query, request.Token);
                message = estimate is null ? "EstimateEmpty" : "";
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
            catch (HttpRequestException) { message = "EstimateFailed"; }
            if (_closed || _estimateRequest != request) return;
            _estimateRequest = null;
            _estimateStatus = message;
            _estimateResult = estimate;
            if (_scoutSection != ScoutSection.Estimate || DatabaseHost.Visibility != Visibility.Visible) return;
            if (!DatabaseBody.Children.Contains(output)) { RenderDatabase(); return; }
            ShowResult();
            if (estimate is null) return;
            // The result was collapsed when the request began. Measure its new
            // height before scrolling, including any wrapped recommendation.
            DatabaseScroll.UpdateLayout();
            var top = output.TransformToVisual(DatabaseBody).TransformPoint(default).Y;
            DatabaseScroll.ChangeView(null, Math.Min(top, DatabaseScroll.ScrollableHeight), null, !ShellMotion);
            if (ShellMotion) AnimateEntrance(output, TimeSpan.Zero);
        }

        async Task ShareAsync()
        {
            if (!Ready()) return;
            string label;
            try
            {
                var package = new DataPackage();
                package.SetText(query.ShareUrl());
                Clipboard.SetContent(package);
                label = Db("Copied");
            }
            catch (Exception error) when (error is COMException or UnauthorizedAccessException or InvalidOperationException)
            {
                label = Db("CopyFailed");
            }
            share.Content = label;
            AutomationProperties.SetName(share, label);
            await Task.Delay(1800);
            if (_closed || !share.IsLoaded) return;
            share.Content = Db("ShareEstimate");
            AutomationProperties.SetName(share, Db("ShareEstimate"));
        }
    }

    private void ClearScoutEstimate()
    {
        _estimateRequest?.Cancel();
        _estimateRequest = null;
        _estimateResult = null;
        _estimateStatus = "";
    }

    private string EstimateOption(string value) => value switch
    {
        "" => Db("Auto"), "30" or "45" or "60" => value + " FPS",
        "4k" => "4K", "series-x" => "Series X", "series-s" => "Series S",
        "dlss-performance" or "fsr-performance" => Db("Performance"),
        "dlss-balanced" or "fsr-balanced" => Db("Balanced"),
        "dlss-quality" or "fsr-quality" => Db("Quality"),
        "on" => Db("On"), "off" => Db("Off"), _ => value
    };

    private Border EstimateCard(ScoutFpsEstimate result)
    {
        var content = new StackPanel { Spacing = 9 };
        string source = Db(result.Method == "normalized" ? "Normalized" : result.Blended ? "Blended" : "Direct");
        string confidence = result.Confidence switch
        {
            "high" => Db("ConfidenceHigh"), "medium" => Db("ConfidenceMedium"),
            "low" => Db("ConfidenceLow"), "model" => Db("ConfidenceModel"), _ => ""
        };
        content.Children.Add(DbText(confidence.Length > 0 ? $"{source}  ·  {confidence}" : source, 14, bold: true, wrap: true));
        var metrics = new List<(string Key, string Value)> { ("Estimated", DbValue(result.AvgFps)) };
        if (result.Low1Fps.HasValue) metrics.Add(("Low", DbValue(result.Low1Fps)));
        if (result.FpsMin is { } min && result.FpsMax is { } max)
            metrics.Add(("Typical", $"{DbValue(min)}–{DbValue(max)}"));
        if (result.Method == "normalized" && result.RefFps.HasValue) metrics.Add(("Ref", DbValue(result.RefFps)));
        var numbers = DbGrid(Enumerable.Repeat(1d, metrics.Count).ToArray());
        for (int i = 0; i < metrics.Count; i++)
        {
            var (key, value) = metrics[i];
            var number = DbText(value, ScoutCompact ? 19 : 22, bold: true);
            if (i == 0)
            {
                number.Foreground = DbBrush("GreetingAccentBrush");
                AutomationProperties.SetAutomationId(number, "ScoutEstimateResult");
                AutomationProperties.SetName(number, $"{Db(key)} {value}");
                AutomationProperties.SetLiveSetting(number, AutomationLiveSetting.Polite);
            }
            DbPlace(numbers, new StackPanel { Spacing = 2, Children = { DbText(Db(key), 12, muted: true), number } }, i);
        }
        content.Children.Add(numbers);
        string sample = $"{Db("Samples")} {DbNumber(result.Samples)}  ·  {Db("Devices")} {DbDevices(result.Machines)}";
        if (result.Basis == "custom" && result.MatchedMachines is int matched)
            sample += $"  ·  {Db("Matched")} {DbNumber(matched)}";
        content.Children.Add(DbText(sample, 13, muted: true, wrap: true));
        if (result.Recommendation is { } rec)
        {
            content.Children.Add(new Border { Height = 1, Background = DbBrush("DatabaseLineBrush") });
            if (!rec.MeetsTarget) content.Children.Add(DbText(Db("BelowTarget"), 13, wrap: true));
            content.Children.Add(DbText($"{Db("Recommended")}  ·  {DbValue(rec.AvgFps)} FPS", 15, bold: true, wrap: true));
            string up = rec.Upscaler == "off" ? Db("Native")
                : (rec.Upscaler.StartsWith("fsr-", StringComparison.Ordinal) ? "FSR " : "DLSS ") + EstimateOption(rec.Upscaler);
            content.Children.Add(DbText($"{EstimateOption(rec.Resolution)}  ·  {up}  ·  {EstimateOption(rec.ConsoleProfile)}  ·  " +
                $"{Db("RayTracing")} {EstimateOption(rec.RayTracing)}", 13, wrap: true));
        }
        else if (result.InferredVramGb is <= 6.5)
            content.Children.Add(DbText(Db("LowVram"), 13, wrap: true));
        if (result.Machines is > 0 and < 10) content.Children.Add(DbText(Db("SmallSample"), 13, wrap: true));
        content.Children.Add(DbText(Db("EstimateNote"), 12, muted: true, wrap: true));
        if (_estimateQuery is { } query) AddRecommendationActions(content, query, result);
        return DbCard(content);
    }
}
