using System.Globalization;
using System.Text;
using AiProviderRouter.App.Services;
using AiProviderRouter.App.ViewModels;
using AiProviderRouter.Core.Models;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace AiProviderRouter.App.Views;

public sealed partial class ActivityPage : Page
{
    private DispatcherQueueTimer? _timer;
    private long _lastVersion = -1;
    private bool _loaded;
    private List<RequestRecord> _allRecords = new();
    private List<RequestRecord> _filteredRecords = new();
    private List<InFlightRequest> _inFlightRecords = new();
    private List<RequestRowViewModel> _liveRows = new();

    public ActivityPage()
    {
        InitializeComponent();
        OutcomeFilter.SelectedIndex = 0;
        SearchBox.TextChanged += SearchBox_TextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += (_, _) => Refresh(force: true);
    }

    private static AppServices Services => App.Current.Services;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(600);
        _timer.Tick += (_, _) => Refresh(force: false);
        _timer.Start();
        Refresh(force: true);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        _timer?.Stop();
        _timer = null;
    }

    private void Refresh(bool force)
    {
        if (!_loaded)
        {
            return;
        }

        var snapshot = Services.Metrics.GetSnapshot();
        if (!force && snapshot.Version == _lastVersion)
        {
            if (_liveRows.Count > 0)
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var row in _liveRows)
                {
                    row.UpdateElapsed(now);
                }
            }

            return;
        }

        _lastVersion = snapshot.Version;
        _allRecords = snapshot.Recent.ToList();
        _inFlightRecords = snapshot.InFlightRequests.ToList();
        ApplyFilter();
    }

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (_loaded)
        {
            ApplyFilter();
        }
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_loaded && args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            ApplyFilter();
        }
    }

    private void ApplyFilter()
    {
        if (!_loaded)
        {
            return;
        }

        var query = (SearchBox.Text ?? string.Empty).Trim();
        var outcome = (OutcomeFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";

        IEnumerable<RequestRecord> records = _allRecords;
        records = outcome switch
        {
            "success" => records.Where(r => r.Outcome == RequestOutcome.Success),
            "errors" => records.Where(r => r.IsFailure),
            "canceled" => records.Where(r => r.IsCanceled),
            _ => records,
        };

        if (query.Length > 0)
        {
            records = records.Where(r => MatchesQuery(r, query));
        }

        _filteredRecords = records.ToList();

        var showInFlight = ShowInFlightCheck.IsChecked == true;
        var includeInFlight = showInFlight && outcome == "all";
        var liveRows = new List<RequestRowViewModel>();
        if (includeInFlight)
        {
            IEnumerable<InFlightRequest> live = _inFlightRecords;
            if (query.Length > 0)
            {
                live = live.Where(r => MatchesQuery(r, query));
            }

            liveRows = live.Select(r => new RequestRowViewModel(r, ActualTheme)).ToList();
        }

        _liveRows = liveRows;
        var rows = new List<RequestRowViewModel>(liveRows.Count + _filteredRecords.Count);
        rows.AddRange(liveRows);
        rows.AddRange(_filteredRecords.Select(r => new RequestRowViewModel(r, ActualTheme)));

        ShowInFlightCheck.Content = _inFlightRecords.Count > 0
            ? $"Show in-flight ({_inFlightRecords.Count})"
            : "Show in-flight";

        ActivityList.ItemsSource = rows;
        ActivityList.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (rows.Count == 0)
        {
            if (_allRecords.Count == 0 && _inFlightRecords.Count == 0)
            {
                EmptyText.Text = "No requests yet. Activity appears here as soon as a client calls the local endpoint.";
            }
            else if (_allRecords.Count == 0 && !showInFlight)
            {
                EmptyText.Text = _inFlightRecords.Count == 1
                    ? "1 request is in flight. Turn on Show in-flight to see it live."
                    : $"{_inFlightRecords.Count} requests are in flight. Turn on Show in-flight to see them live.";
            }
            else
            {
                EmptyText.Text = "No requests match the current filters.";
            }
        }

        var recordedText = _allRecords.Count == 0
            ? (_inFlightRecords.Count > 0 ? "No completed requests yet" : "No requests yet")
            : _filteredRecords.Count == _allRecords.Count
                ? $"{_allRecords.Count} recorded"
                : $"Showing {_filteredRecords.Count} of {_allRecords.Count}";

        if (liveRows.Count > 0)
        {
            CountText.Text = _allRecords.Count == 0
                ? $"{liveRows.Count} in flight"
                : $"{liveRows.Count} in flight · {recordedText}";
        }
        else
        {
            CountText.Text = recordedText;
        }

        ExportButton.IsEnabled = _filteredRecords.Count > 0;
        ClearButton.IsEnabled = _allRecords.Count > 0;
    }

    private static bool MatchesQuery(RequestRecord r, string query) =>
        r.Model.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        r.SessionId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        r.ProviderName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        r.ProviderId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        r.Path.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        r.UpstreamUrl.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        r.Method.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        r.StatusCode.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.Ordinal) ||
        r.Error.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static bool MatchesQuery(InFlightRequest r, string query) =>
        r.Model.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        r.SessionId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        r.ProviderName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        r.ProviderId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        r.Path.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        r.UpstreamUrl.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        r.Method.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        r.StatusCode.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.Ordinal) ||
        FormatHelper.InFlightPhaseLabel(r.Phase).Contains(query, StringComparison.OrdinalIgnoreCase);

    private async void ActivityList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not RequestRowViewModel row)
        {
            return;
        }

        if (row.IsInFlight)
        {
            await ShowInFlightDetailsAsync(row.RequestId);
            return;
        }

        if (row.Record is { } record)
        {
            await ShowDetailsAsync(record);
        }
    }

    private async Task ShowInFlightDetailsAsync(string requestId)
    {
        var snapshot = Services.Metrics.GetSnapshot();
        var request = snapshot.InFlightRequests.FirstOrDefault(r => r.Id == requestId);
        if (request is not null)
        {
            await ShowInFlightDetailsAsync(request);
            return;
        }

        var completed = snapshot.Recent.FirstOrDefault(r => r.Id == requestId);
        if (completed is not null)
        {
            await ShowDetailsAsync(completed);
        }
    }

    private async Task ShowInFlightDetailsAsync(InFlightRequest request)
    {
        var panel = new StackPanel { Width = 520 };
        var startedLocal = request.StartedUtc.ToLocalTime();
        var elapsedMs = Math.Max(0.1, (DateTimeOffset.UtcNow - request.StartedUtc).TotalMilliseconds);
        AddDetail(panel, "Started", startedLocal.ToString("yyyy-MM-dd HH:mm:ss.fff"));
        AddDetail(panel, "Elapsed", FormatHelper.Latency(elapsedMs));
        AddDetail(panel, "Phase", FormatHelper.InFlightPhaseLabel(request.Phase), valueBrushKey: "AccentBrush");
        AddDetail(panel, "Request", $"{request.Method} {request.Path}");
        AddDetail(panel, "Upstream URL", request.UpstreamUrl, monospace: true);
        AddDetail(panel, "Provider", $"{request.ProviderName} ({request.ProviderId})");
        AddDetail(panel, "Model", string.IsNullOrEmpty(request.Model) ? "—" : request.Model, monospace: true);

        var status = request.StatusCode > 0
            ? $"In flight · upstream HTTP {request.StatusCode}"
            : "In flight";
        AddDetail(panel, "Status", status, valueBrushKey: "AccentBrush");

        var response = request.Streamed ? "Streaming SSE" : "Buffered";
        if (request.FirstTokenMs is { } firstToken)
        {
            response += $" · first token {FormatHelper.Latency(firstToken)}";
        }

        AddDetail(panel, "Response", response);
        AddDetail(
            panel,
            "Session",
            string.IsNullOrEmpty(request.SessionId)
                ? "Not determined yet"
                : $"{request.SessionId}\n{FormatHelper.SessionSourceLabel(request.SessionSource)}",
            monospace: false);
        AddDetail(
            panel,
            "Plugins",
            request.PluginNames.Count == 0
                ? "No plugins ran for this request"
                : string.Join(", ", request.PluginNames),
            monospace: false);
        AddDetail(
            panel,
            "Payload",
            $"Request {FormatHelper.Bytes(request.RequestBytes)} · Response {FormatHelper.Bytes(request.ResponseBytes)} so far · body {(request.BodyModified ? "modified" : "unchanged")}");
        AddDetail(panel, "Client User-Agent", string.IsNullOrEmpty(request.ClientUserAgent) ? "—" : request.ClientUserAgent, monospace: true);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "In-flight request",
            Content = new ScrollViewer
            {
                Content = panel,
                MaxHeight = 560,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            },
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
        };
        await dialog.ShowAsync();
    }

    private async Task ShowDetailsAsync(RequestRecord record)
    {
        var panel = new StackPanel { Width = 520 };
        AddDetail(panel, "Completed", record.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff"));
        AddDetail(panel, "Request", $"{record.Method} {record.Path}");
        AddDetail(panel, "Upstream URL", record.UpstreamUrl, monospace: true);
        AddDetail(panel, "Provider", $"{record.ProviderName} ({record.ProviderId})");
        AddDetail(panel, "Model", string.IsNullOrEmpty(record.Model) ? "—" : record.Model, monospace: true);
        AddDetail(
            panel,
            "Result",
            $"{record.StatusCode} · {FormatHelper.OutcomeLabel(record)}",
            valueBrushKey: record.Outcome == RequestOutcome.Success ? "SuccessBrush" : record.IsCanceled ? "SecondaryTextBrush" : "DangerBrush");

        var latency = FormatHelper.Latency(record.DurationMs);
        if (record.FirstTokenMs is { } firstToken)
        {
            latency += $" · first token {FormatHelper.Latency(firstToken)}";
        }

        latency += record.Streamed ? " · streamed SSE" : " · buffered";
        AddDetail(panel, "Latency", latency);

        var tokens = $"{FormatHelper.Number(record.PromptTokens)} prompt + {FormatHelper.Number(record.CompletionTokens)} completion = {FormatHelper.Number(record.TotalTokens)} total";
        if (record.CachedTokens > 0)
        {
            tokens += $" · {FormatHelper.Number(record.CachedTokens)} cached";
        }

        AddDetail(panel, "Tokens", tokens);
        AddDetail(
            panel,
            "Session",
            string.IsNullOrEmpty(record.SessionId)
                ? "No session header (exempt endpoint or injection disabled)"
                : $"{record.SessionId}\n{FormatHelper.SessionSourceLabel(record.SessionSource)}",
            monospace: false);
        AddDetail(
            panel,
            "Plugins",
            record.PluginInvocations.Count == 0 && record.PluginNames.Count == 0
                ? "No plugins ran for this request"
                : BuildPluginSummary(record),
            monospace: false);
        AddDetail(
            panel,
            "Payload",
            $"Request {FormatHelper.Bytes(record.RequestBytes)} · Response {FormatHelper.Bytes(record.ResponseBytes)} · body {(record.BodyModified ? "modified" : "unchanged")}");
        AddDetail(panel, "Client User-Agent", string.IsNullOrEmpty(record.ClientUserAgent) ? "—" : record.ClientUserAgent, monospace: true);
        if (!string.IsNullOrEmpty(record.Error))
        {
            AddDetail(panel, "Error", record.Error, valueBrushKey: record.IsFailure ? "DangerBrush" : "SecondaryTextBrush");
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Request details",
            Content = new ScrollViewer
            {
                Content = panel,
                MaxHeight = 560,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            },
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
        };
        await dialog.ShowAsync();
    }

    private static string BuildPluginSummary(RequestRecord record)
    {
        if (record.PluginInvocations.Count == 0)
        {
            return string.Join(", ", record.PluginNames);
        }

        var lines = new List<string>();
        foreach (var invocation in record.PluginInvocations)
        {
            var line = $"{invocation.DisplayName} · {invocation.Hook} ×{invocation.Count} · {FormatHelper.Latency(invocation.DurationMs)}";
            if (invocation.Modified)
            {
                line += " · modified";
            }

            if (!string.IsNullOrEmpty(invocation.Error))
            {
                line += "\n  " + invocation.Error;
            }

            lines.Add(line);
        }

        return string.Join("\n", lines);
    }

    private static void AddDetail(StackPanel panel, string label, string value, bool monospace = false, string? valueBrushKey = null)
    {
        var row = new Grid
        {
            ColumnSpacing = 14,
            Padding = new Thickness(0, 8, 0, 8),
            BorderBrush = ThemeHelper.GetBrush("DividerBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(138) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var labelBlock = new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = ThemeHelper.GetBrush("SecondaryTextBrush"),
        };
        var valueBlock = new TextBlock
        {
            Text = value,
            FontSize = 12.5,
            Foreground = ThemeHelper.GetBrush(valueBrushKey ?? "PrimaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };
        if (monospace)
        {
            valueBlock.FontFamily = new FontFamily("Consolas");
            valueBlock.FontSize = 12;
        }

        Grid.SetColumn(labelBlock, 0);
        Grid.SetColumn(valueBlock, 1);
        row.Children.Add(labelBlock);
        row.Children.Add(valueBlock);
        panel.Children.Add(row);
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_filteredRecords.Count == 0)
        {
            return;
        }

        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"aiproviderrouter-activity-{DateTime.Now:yyyyMMdd-HHmmss}",
            };
            picker.FileTypeChoices.Add("CSV file", new List<string> { ".csv" });
            var mainWindow = App.Current.MainWindow;
            if (mainWindow is null)
            {
                return;
            }

            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(mainWindow));
            var file = await picker.PickSaveFileAsync();
            if (file is null)
            {
                return;
            }

            var csv = BuildCsv(_filteredRecords);
            await FileIO.WriteTextAsync(file, csv);
            App.Current.MainWindow?.ShowToast($"Exported {_filteredRecords.Count} requests");
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Export failed", ex.Message);
        }
    }

    private static string BuildCsv(IEnumerable<RequestRecord> records)
    {
        var builder = new StringBuilder();
        builder.AppendLine("timestampUtc,method,path,upstreamUrl,providerId,providerName,model,statusCode,outcome,durationMs,firstTokenMs,streamed,promptTokens,completionTokens,totalTokens,cachedTokens,sessionId,sessionSource,sessionInjected,bodyModified,requestBytes,responseBytes,clientUserAgent,plugins,error");
        foreach (var record in records)
        {
            var plugins = string.Join("; ", record.PluginInvocations.Select(p => $"{p.PluginId}@{p.PluginVersion} [{p.Hook} x{p.Count}, {p.DurationMs.ToString("0.###", CultureInfo.InvariantCulture)}ms{(p.Modified ? ", modified" : string.Empty)}]").DefaultIfEmpty(string.Join("; ", record.PluginNames)));
            var fields = new[]
            {
                record.TimestampUtc.ToString("O", CultureInfo.InvariantCulture),
                record.Method,
                record.Path,
                record.UpstreamUrl,
                record.ProviderId,
                record.ProviderName,
                record.Model,
                record.StatusCode.ToString(CultureInfo.InvariantCulture),
                record.Outcome.ToString(),
                record.DurationMs.ToString("0.###", CultureInfo.InvariantCulture),
                record.FirstTokenMs?.ToString("0.###", CultureInfo.InvariantCulture) ?? string.Empty,
                record.Streamed ? "true" : "false",
                record.PromptTokens.ToString(CultureInfo.InvariantCulture),
                record.CompletionTokens.ToString(CultureInfo.InvariantCulture),
                record.TotalTokens.ToString(CultureInfo.InvariantCulture),
                record.CachedTokens.ToString(CultureInfo.InvariantCulture),
                record.SessionId,
                record.SessionSource.ToString(),
                record.SessionInjected ? "true" : "false",
                record.BodyModified ? "true" : "false",
                record.RequestBytes.ToString(CultureInfo.InvariantCulture),
                record.ResponseBytes.ToString(CultureInfo.InvariantCulture),
                record.ClientUserAgent,
                plugins,
                record.Error,
            };
            builder.AppendLine(string.Join(",", fields.Select(EscapeCsv)));
        }

        return builder.ToString();
    }

    private static string EscapeCsv(string? value)
    {
        value ??= string.Empty;
        if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0)
        {
            return value;
        }

        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Clear metrics and activity?",
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = "This resets all counters, per-model statistics and the request log stored on this machine. Settings and providers are kept.",
            },
            PrimaryButtonText = "Clear",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            await Services.Metrics.ClearAsync();
            _lastVersion = -1;
            Refresh(force: true);
            App.Current.MainWindow?.ShowToast("Metrics and activity cleared");
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Could not clear metrics", ex.Message);
        }
    }

    private async Task ShowErrorAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "OK",
            DefaultButton = ContentDialogButton.Close,
        };
        await dialog.ShowAsync();
    }
}
