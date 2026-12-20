using System.ComponentModel;
using AiProviderRouter.Core.Metrics;
using AiProviderRouter.Core.Models;
using AiProviderRouter.Core.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace AiProviderRouter.App.ViewModels;

public sealed class RequestRowViewModel : INotifyPropertyChanged
{
    private readonly DateTimeOffset? _startedUtc;
    private string _latencyText = string.Empty;

    public RequestRowViewModel(RequestRecord record, ElementTheme theme)
    {
        Record = record;
        var local = record.TimestampUtc.ToLocalTime();
        TimeText = local.ToString("HH:mm:ss");
        FullTimeText = local.ToString("yyyy-MM-dd HH:mm:ss");
        ProviderText = string.IsNullOrEmpty(record.ProviderName) ? "—" : record.ProviderName;
        ModelText = string.IsNullOrEmpty(record.Model) ? "—" : record.Model;
        EndpointText = FormatEndpoint(record.Method, record.Path);
        _latencyText = FormatHelper.Latency(record.DurationMs);
        TokensText = record.TotalTokens > 0 ? FormatHelper.Compact(record.TotalTokens) : "—";
        TokensFullText = record.TotalTokens > 0
            ? $"{FormatHelper.Number(record.PromptTokens)} prompt + {FormatHelper.Number(record.CompletionTokens)} completion" +
              (record.CachedTokens > 0 ? $" · {FormatHelper.Number(record.CachedTokens)} cached" : string.Empty)
            : "No usage reported";
        SessionShort = FormatHelper.ShortSession(record.SessionId);
        SessionFull = string.IsNullOrEmpty(record.SessionId) ? "No session header" : record.SessionId;

        StatusText = record.Outcome == RequestOutcome.Canceled ? "CANCELED" : record.StatusCode.ToString();
        StatusToolTip = FormatHelper.OutcomeLabel(record);
        if (record.Outcome == RequestOutcome.Success)
        {
            StatusForeground = ThemeHelper.GetBrush(theme, "SuccessBrush");
            StatusBackground = ThemeHelper.GetBrush(theme, "SuccessSoftBrush");
        }
        else if (record.Outcome == RequestOutcome.Canceled)
        {
            StatusForeground = ThemeHelper.GetBrush(theme, "SecondaryTextBrush");
            StatusBackground = ThemeHelper.GetBrush(theme, "NeutralSoftBrush");
        }
        else
        {
            StatusForeground = ThemeHelper.GetBrush(theme, "DangerBrush");
            StatusBackground = ThemeHelper.GetBrush(theme, "DangerSoftBrush");
        }

        ApplySessionBadge(record.SessionSource, record.SessionInjected, theme);
    }

    public RequestRowViewModel(InFlightRequest request, ElementTheme theme)
    {
        InFlight = request;
        _startedUtc = request.StartedUtc;
        var local = request.StartedUtc.ToLocalTime();
        TimeText = local.ToString("HH:mm:ss");
        FullTimeText = $"Started {local:yyyy-MM-dd HH:mm:ss}";
        ProviderText = string.IsNullOrEmpty(request.ProviderName) ? "—" : request.ProviderName;
        ModelText = string.IsNullOrEmpty(request.Model) ? "—" : request.Model;
        EndpointText = FormatEndpoint(request.Method, request.Path);
        TokensText = "—";
        TokensFullText = request.ResponseBytes > 0
            ? $"In flight · {FormatHelper.Bytes(request.ResponseBytes)} received so far"
            : "In flight · waiting for response";
        SessionShort = FormatHelper.ShortSession(request.SessionId);
        SessionFull = string.IsNullOrEmpty(request.SessionId) ? "Session not determined yet" : request.SessionId;

        StatusText = "IN FLIGHT";
        StatusToolTip = FormatHelper.InFlightPhaseLabel(request.Phase);
        StatusForeground = ThemeHelper.GetBrush(theme, "AccentBrush");
        StatusBackground = ThemeHelper.GetBrush(theme, "AccentSoftBrush");
        ApplySessionBadge(request.SessionSource, request.SessionInjected, theme);
        UpdateElapsed();
    }

    public RequestRecord? Record { get; }
    public InFlightRequest? InFlight { get; }
    public bool IsInFlight => InFlight is not null;
    public string RequestId => InFlight?.Id ?? Record?.Id ?? string.Empty;
    public string TimeText { get; }
    public string FullTimeText { get; }
    public string ProviderText { get; }
    public string ModelText { get; }
    public string EndpointText { get; }
    public string LatencyText
    {
        get => _latencyText;
        private set
        {
            if (string.Equals(_latencyText, value, StringComparison.Ordinal))
            {
                return;
            }

            _latencyText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LatencyText)));
        }
    }

    public string TokensText { get; }
    public string TokensFullText { get; }
    public string SessionShort { get; }
    public string SessionFull { get; }
    public string StatusText { get; }
    public string StatusToolTip { get; }
    public Brush StatusForeground { get; }
    public Brush StatusBackground { get; }
    public string SessionBadgeText { get; private set; } = string.Empty;
    public Brush SessionBadgeForeground { get; private set; } = ThemeHelper.GetBrush("SecondaryTextBrush");
    public Brush SessionBadgeBackground { get; private set; } = ThemeHelper.GetBrush("NeutralSoftBrush");

    public event PropertyChangedEventHandler? PropertyChanged;

    public void UpdateElapsed(DateTimeOffset? now = null)
    {
        if (_startedUtc is null)
        {
            return;
        }

        var elapsedMs = Math.Max(0.1, ((now ?? DateTimeOffset.UtcNow) - _startedUtc.Value).TotalMilliseconds);
        LatencyText = FormatHelper.Latency(elapsedMs);
    }

    private void ApplySessionBadge(SessionSource source, bool injected, ElementTheme theme)
    {
        if (source == SessionSource.Preserved)
        {
            SessionBadgeText = "Client";
            SessionBadgeForeground = ThemeHelper.GetBrush(theme, "SuccessBrush");
            SessionBadgeBackground = ThemeHelper.GetBrush(theme, "SuccessSoftBrush");
        }
        else if (injected)
        {
            SessionBadgeText = "Injected";
            SessionBadgeForeground = ThemeHelper.GetBrush(theme, "AccentBrush");
            SessionBadgeBackground = ThemeHelper.GetBrush(theme, "AccentSoftBrush");
        }
        else
        {
            SessionBadgeText = "None";
            SessionBadgeForeground = ThemeHelper.GetBrush(theme, "SecondaryTextBrush");
            SessionBadgeBackground = ThemeHelper.GetBrush(theme, "NeutralSoftBrush");
        }
    }

    private static string FormatEndpoint(string method, string path) =>
        method == "POST" ? (string.IsNullOrEmpty(path) ? "—" : path) : $"{method} {path}";
}

public sealed class ModelRowViewModel
{
    public ModelRowViewModel(ModelStatView stat, long maxRequests, int rank, ElementTheme theme)
    {
        RankText = rank.ToString("00");
        Model = stat.Model;
        CallsText = $"{FormatHelper.Number(stat.Requests)} {(stat.Requests == 1 ? "call" : "calls")}";
        LatencyText = FormatHelper.Latency(stat.AverageLatencyMs);
        TokensText = stat.TotalTokens > 0 ? $"{FormatHelper.Compact(stat.TotalTokens)} tok" : "—";
        SharePercent = maxRequests > 0 ? Math.Clamp(stat.Requests * 100.0 / maxRequests, 0, 100) : 0;
        BarBrush = ThemeHelper.GetBrush(theme, "AccentBrush");
        ErrorBrush = ThemeHelper.GetBrush(theme, "DangerBrush");
        HasErrors = stat.Errors > 0;
    }

    public string RankText { get; }
    public string Model { get; }
    public string CallsText { get; }
    public string LatencyText { get; }
    public string TokensText { get; }
    public double SharePercent { get; }
    public Brush BarBrush { get; }
    public Brush ErrorBrush { get; }
    public bool HasErrors { get; }
}

public sealed record ChartBar(DateTimeOffset StartLocal, int Requests, int Errors);

public sealed class PluginLogRowViewModel
{
    public PluginLogRowViewModel(PluginLogEntry entry, ElementTheme theme)
    {
        TimeText = entry.TimestampUtc.ToLocalTime().ToString("HH:mm:ss.fff");
        PluginText = string.IsNullOrEmpty(entry.PluginVersion)
            ? (string.IsNullOrEmpty(entry.PluginId) ? "router" : entry.PluginId)
            : $"{entry.PluginId} {entry.PluginVersion}";
        PluginTooltip = PluginText;
        Message = entry.Message;
        LevelText = entry.Level.ToUpperInvariant();

        var meta = new List<string>();
        if (!string.IsNullOrEmpty(entry.Hook)) meta.Add(entry.Hook);
        if (!string.IsNullOrEmpty(entry.RequestId)) meta.Add("req " + entry.RequestId);
        MetaText = meta.Count == 0 ? "—" : string.Join(" · ", meta);

        switch (entry.Level)
        {
            case "error":
                LevelForeground = ThemeHelper.GetBrush(theme, "DangerBrush");
                LevelBackground = ThemeHelper.GetBrush(theme, "DangerSoftBrush");
                break;
            case "warn":
                LevelForeground = ThemeHelper.GetBrush(theme, "WarningBrush");
                LevelBackground = ThemeHelper.GetBrush(theme, "WarningSoftBrush");
                break;
            case "debug":
                LevelForeground = ThemeHelper.GetBrush(theme, "SecondaryTextBrush");
                LevelBackground = ThemeHelper.GetBrush(theme, "NeutralSoftBrush");
                break;
            default:
                LevelForeground = ThemeHelper.GetBrush(theme, "AccentBrush");
                LevelBackground = ThemeHelper.GetBrush(theme, "AccentSoftBrush");
                break;
        }
    }

    public string TimeText { get; }
    public string PluginText { get; }
    public string PluginTooltip { get; }
    public string LevelText { get; }
    public Brush LevelForeground { get; }
    public Brush LevelBackground { get; }
    public string Message { get; }
    public string MetaText { get; }
}
