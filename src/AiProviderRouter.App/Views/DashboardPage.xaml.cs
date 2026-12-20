using AiProviderRouter.App.Services;
using AiProviderRouter.App.ViewModels;
using AiProviderRouter.Core.Metrics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AiProviderRouter.App.Views;

public sealed partial class DashboardPage : Page
{
    private DispatcherQueueTimer? _timer;
    private long _lastVersion = -1;
    private bool _togglingRouter;
    private string _toggleBusyText = string.Empty;

    public DashboardPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += (_, _) => Refresh(force: true);
    }

    private static AppServices Services => App.Current.Services;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(500);
        _timer.Tick += (_, _) => Refresh(force: false);
        _timer.Start();
        Refresh(force: true);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _timer?.Stop();
        _timer = null;
    }

    private void Refresh(bool force)
    {
        UpdateRouterState();
        var snapshot = Services.Metrics.GetSnapshot();
        if (!force && snapshot.Version == _lastVersion)
        {
            return;
        }

        _lastVersion = snapshot.Version;
        Render(snapshot);
    }

    private void UpdateRouterState()
    {
        var status = Services.Router.Status;
        var settings = Services.Settings.Current;
        var port = status.IsRunning ? status.Port : settings.Port;
        DashboardStatusEndpoint.Text = $"http://127.0.0.1:{port}/v1";
        DashboardStatusDot.Background = ThemeHelper.GetBrush(status.IsRunning ? "SuccessBrush" : status.Error is null ? "TertiaryTextBrush" : "WarningBrush");

        if (status.IsRunning)
        {
            DashboardStatusText.Text = "Router running";
            StatusInfoBar.IsOpen = false;
        }
        else
        {
            DashboardStatusText.Text = status.Error is null ? "Router stopped" : "Router needs attention";
            StatusInfoBar.IsOpen = true;
            StatusInfoBar.Title = status.Error is null ? "Router is stopped" : "Router could not start";
            StatusInfoBar.Message = status.Error ?? $"Start the router above to accept requests on 127.0.0.1:{port}/v1.";
        }

        var buttonText = _togglingRouter
            ? _toggleBusyText
            : status.IsRunning ? "Stop router" : "Start router";
        HeaderToggleRouterButton.Content = buttonText;
        HeaderToggleRouterButton.IsEnabled = !_togglingRouter;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(HeaderToggleRouterButton, buttonText);
    }

    private void Render(MetricsSnapshot snapshot)
    {
        RequestsValue.Text = FormatHelper.Number(snapshot.TotalRequests);
        if (snapshot.TotalRequests == 0 && snapshot.InFlight == 0)
        {
            RequestsSub.Text = "No traffic yet";
        }
        else if (snapshot.TotalRequests == 0)
        {
            RequestsSub.Text = $"{snapshot.InFlight} in flight";
        }
        else
        {
            var parts = new List<string> { $"{snapshot.SuccessRate * 100:0.#}% success" };
            if (snapshot.Failed > 0) parts.Add($"{snapshot.Failed} failed");
            if (snapshot.Canceled > 0) parts.Add($"{snapshot.Canceled} canceled");
            if (snapshot.InFlight > 0) parts.Add($"{snapshot.InFlight} in flight");
            RequestsSub.Text = string.Join(" · ", parts);
        }

        LatencyValue.Text = snapshot.TotalRequests > 0 ? FormatHelper.Latency(snapshot.AverageLatencyMs) : "—";
        LatencySub.Text = snapshot.TotalRequests > 0
            ? $"First token: {FormatHelper.Latency(snapshot.AverageFirstTokenMs)}"
            : "Waiting for the first call";

        TokensValue.Text = snapshot.TotalTokens > 0 ? FormatHelper.Compact(snapshot.TotalTokens) : "0";
        if (snapshot.TotalTokens > 0)
        {
            var tokenText = $"{FormatHelper.Compact(snapshot.PromptTokens)} prompt · {FormatHelper.Compact(snapshot.CompletionTokens)} completion";
            if (snapshot.CachedTokens > 0)
            {
                tokenText += $" · {FormatHelper.Compact(snapshot.CachedTokens)} cached";
            }

            TokensSub.Text = tokenText;
        }
        else
        {
            TokensSub.Text = snapshot.TotalRequests > 0 ? "No usage reported yet" : "Prompt + completion tokens";
        }

        SessionsValue.Text = FormatHelper.Number(snapshot.DistinctSessions);
        var injected = snapshot.SessionHeadersInjected;
        var preserved = snapshot.SessionHeadersPreserved;
        SessionsSub.Text = injected + preserved > 0
            ? $"{FormatHelper.Compact(injected)} injected · {FormatHelper.Compact(preserved)} preserved"
            : "No session headers yet";

        var theme = ActualTheme;
        var bars = snapshot.Buckets
            .Select(b => new ChartBar(b.Start.ToLocalTime(), b.Requests, b.Errors))
            .ToList();
        TrafficChart.SetData(bars);
        var windowRequests = snapshot.Buckets.Sum(b => b.Requests);
        ChartSubtitle.Text = $"Last 30 minutes · {windowRequests} {(windowRequests == 1 ? "request" : "requests")}";

        if (snapshot.Models.Count == 0)
        {
            TopModelsList.ItemsSource = null;
            TopModelsList.Visibility = Visibility.Collapsed;
            NoModelsText.Visibility = Visibility.Visible;
        }
        else
        {
            var maxRequests = snapshot.Models.Max(m => m.Requests);
            TopModelsList.ItemsSource = snapshot.Models
                .Select((m, i) => new ModelRowViewModel(m, maxRequests, i + 1, theme))
                .ToList();
            TopModelsList.Visibility = Visibility.Visible;
            NoModelsText.Visibility = Visibility.Collapsed;
        }

        if (snapshot.Recent.Count == 0)
        {
            RecentRequestsList.ItemsSource = null;
            RecentRequestsList.Visibility = Visibility.Collapsed;
            NoRequestsText.Visibility = Visibility.Visible;
        }
        else
        {
            RecentRequestsList.ItemsSource = snapshot.Recent
                .Take(8)
                .Select(r => new RequestRowViewModel(r, theme))
                .ToList();
            RecentRequestsList.Visibility = Visibility.Visible;
            NoRequestsText.Visibility = Visibility.Collapsed;
        }
    }

    private void CopyEndpoint_Click(object sender, RoutedEventArgs e)
    {
        var url = Services.CurrentEndpointUrl;
        if (ClipboardHelper.TrySetText(url))
        {
            App.Current.MainWindow?.ShowToast("Local endpoint copied to clipboard");
        }
        else
        {
            App.Current.MainWindow?.ShowToast("Could not copy to clipboard");
        }
    }

    private void ViewAll_Click(object sender, RoutedEventArgs e)
    {
        App.Current.MainWindow?.NavigateTo("activity");
    }

    private async void ToggleRouter_Click(object sender, RoutedEventArgs e)
    {
        if (_togglingRouter)
        {
            return;
        }

        _togglingRouter = true;
        try
        {
            if (Services.Router.IsRunning)
            {
                _toggleBusyText = "Stopping…";
                UpdateRouterState();
                await Services.Router.StopAsync();
            }
            else
            {
                _toggleBusyText = "Starting…";
                UpdateRouterState();
                var started = await Services.Router.StartAsync();
                if (!started)
                {
                    await ShowErrorAsync("Router could not start", Services.Router.Status.Error ?? "The local endpoint could not be started.");
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Toggling the router failed.", ex);
            await ShowErrorAsync("Router error", ex.Message);
        }
        finally
        {
            _togglingRouter = false;
            _toggleBusyText = string.Empty;
            Refresh(force: true);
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
