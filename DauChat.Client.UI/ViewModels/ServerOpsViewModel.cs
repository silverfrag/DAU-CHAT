using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using DauChat.Client.UI.Infrastructure;
using DauChat.Client.UI.Models;
using DauChat.Client.UI.Services;
using DauChat.Shared.Models;

namespace DauChat.Client.UI.ViewModels;

/// <summary>
/// ViewModel cho phân hệ Vận hành Hạ tầng & Giám sát Log Server (dành riêng cho SysAdmin - UserRole.System).
/// Tách biệt hoàn toàn khỏi Admin Nghiệp vụ (tài khoản/lớp/phòng).
/// </summary>
public sealed class ServerOpsViewModel : ObservableObject
{
    private readonly Action<string> _notify;
    private readonly DispatcherTimer _logTimer;
    private readonly List<ServerLogItemModel> _allEntries = new();

    private ServerOpsSubTab _activeTab = ServerOpsSubTab.LogCenter;
    private LogStreamFilter _selectedStream = LogStreamFilter.All;
    private LogSeverityFilter _selectedSeverity = LogSeverityFilter.All;
    private bool _isSplitMode;
    private bool _autoRefreshLog = true;
    private bool _isServerRunning = true;
    private bool _isServerConfigDirty;
    private string _serverListenIp = "127.0.0.1";
    private int _serverListenPort = 9050;
    private string _serverListenPortText = "9050";
    private int _pendingQueueCount;
    private int _onlineClientsCount;
    private string _packetsTodayText = "0.0K";
    private string _totalBytesText = "0 B";
    private string _bytesBreakdownText = "↑ 0 B  •  ↓ 0 B";
    private string _serverUptimeText = "00d 00h";
    private string _hotCacheSummaryText = "Chưa có dữ liệu";
    private string _hotCachePolicyText = "TTL: 7 ngày (168h) • Giới hạn: 100 MB/tệp • 300 MB/user • 2 GB toàn Server";
    private string _serverLogSourceBadge = "Đang kết nối...";
    private bool _isServerLogLive;
    private string _logSearchQuery = string.Empty;
    private long _clearedUpToSeq;
    private string _lastRenderedSignature = string.Empty;

    private int _totalLogCount;
    private int _securityCount;
    private int _relayCount;
    private int _healthCount;
    private int _systemCount;
    private int _warnCount;
    private int _errorCount;

    public ServerOpsViewModel(Action<string> notify)
    {
        _notify = notify;

        SwitchTabCommand = new RelayCommand(param =>
        {
            if (param is string key && Enum.TryParse<ServerOpsSubTab>(key, out var tab))
            {
                ActiveTab = tab;
            }
        });

        SelectStreamCommand = new RelayCommand(param =>
        {
            if (param is string key && Enum.TryParse<LogStreamFilter>(key, out var stream))
            {
                SelectedStream = stream;
                IsSplitMode = false;
            }
        });

        SelectSeverityCommand = new RelayCommand(param =>
        {
            if (param is string key && Enum.TryParse<LogSeverityFilter>(key, out var sev))
            {
                SelectedSeverity = sev;
            }
        });

        SetTableModeCommand = new RelayCommand(() => IsSplitMode = false);
        SetSplitModeCommand = new RelayCommand(() => IsSplitMode = true);
        ExpandStreamCommand = new RelayCommand(param =>
        {
            if (param is string key && Enum.TryParse<LogStreamFilter>(key, out var stream))
            {
                SelectedStream = stream;
                IsSplitMode = false;
            }
        });

        TogglePauseLogCommand = new RelayCommand(() =>
        {
            AutoRefreshLog = !AutoRefreshLog;
            _notify(AutoRefreshLog
                ? "Đã tiếp tục tự động cập nhật nhật ký Server (mỗi 2 giây)."
                : "Đã tạm dừng auto-scroll nhật ký Server để kiểm tra chi tiết.");
        });

        ClearLogViewCommand = new RelayCommand(() =>
        {
            _clearedUpToSeq = _allEntries.Count > 0 ? _allEntries[^1].Seq : _clearedUpToSeq;
            _lastRenderedSignature = string.Empty;
            ApplyLogFilters(forceRebuild: true);
            _notify("Đã làm sạch khung hiển thị nhật ký trên giao diện (tệp log gốc trên Server vẫn được giữ nguyên).");
        });

        CopyFilteredLogsCommand = new RelayCommand(() =>
        {
            IEnumerable<ServerLogItemModel> source = IsSplitMode
                ? _allEntries.Where(MatchesSeverityAndSearch)
                : FilteredLogs;

            var text = string.Join(Environment.NewLine, source.Select(x => x.RawLine));
            if (string.IsNullOrWhiteSpace(text))
            {
                _notify("Không có dòng nhật ký nào đang hiển thị để sao chép.");
                return;
            }

            Clipboard.SetText(text);
            _notify($"Đã sao chép {source.Count()} dòng nhật ký chuẩn vào Clipboard.");
        });

        CopySingleEntryCommand = new RelayCommand(param =>
        {
            if (param is ServerLogItemModel item && !string.IsNullOrWhiteSpace(item.RawLine))
            {
                Clipboard.SetText(item.RawLine);
                _notify($"Đã sao chép sự kiện [{item.Category}] lúc {item.TimeText}.");
            }
        });

        RefreshAllCommand = new AsyncRelayCommand(RefreshAsync);
        RefreshLogsCommand = new AsyncRelayCommand(RefreshServerLogsAsync);
        ToggleServerCommand = new AsyncRelayCommand(ToggleServerAsync);
        ApplyServerConfigCommand = new AsyncRelayCommand(ApplyServerConfigAsync);
        CleanupPendingQueueCommand = new AsyncRelayCommand(CleanupPendingQueueAsync);
        KickClientCommand = new AsyncRelayCommand(KickClientAsync);

        _logTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _logTimer.Tick += async (_, _) =>
        {
            if (AutoRefreshLog)
            {
                await RefreshServerLogsAsync();
            }
        };

        ClientServiceHost.Current.Network.ConnectionLogAdded += (_, _) =>
        {
            Application.Current?.Dispatcher.InvokeAsync(() => _ = RefreshTelemetryAsync());
        };
    }

    public ObservableCollection<ServerLogItemModel> FilteredLogs { get; } = new();
    public ObservableCollection<ServerLogItemModel> SecurityLogs { get; } = new();
    public ObservableCollection<ServerLogItemModel> RelayLogs { get; } = new();
    public ObservableCollection<ServerLogItemModel> HealthLogs { get; } = new();
    public ObservableCollection<ServerLogItemModel> SystemLogs { get; } = new();

    public ObservableCollection<ClientConnectionDto> ConnectedClients { get; } = new();
    public ObservableCollection<ConnectionLogDto> ConnectionLogs { get; } = new();

    public ICommand SwitchTabCommand { get; }
    public ICommand SelectStreamCommand { get; }
    public ICommand SelectSeverityCommand { get; }
    public ICommand SetTableModeCommand { get; }
    public ICommand SetSplitModeCommand { get; }
    public ICommand ExpandStreamCommand { get; }
    public ICommand TogglePauseLogCommand { get; }
    public ICommand ClearLogViewCommand { get; }
    public ICommand CopyFilteredLogsCommand { get; }
    public ICommand CopySingleEntryCommand { get; }
    public ICommand RefreshAllCommand { get; }
    public ICommand RefreshLogsCommand { get; }
    public ICommand ToggleServerCommand { get; }
    public ICommand ApplyServerConfigCommand { get; }
    public ICommand CleanupPendingQueueCommand { get; }
    public ICommand KickClientCommand { get; }

    public ServerOpsSubTab ActiveTab
    {
        get => _activeTab;
        set
        {
            if (SetProperty(ref _activeTab, value))
            {
                UpdateTimerState();
                if (value == ServerOpsSubTab.LogCenter)
                {
                    _ = RefreshServerLogsAsync();
                }
                else
                {
                    _ = RefreshTelemetryAsync();
                }
            }
        }
    }

    public LogStreamFilter SelectedStream
    {
        get => _selectedStream;
        set
        {
            if (SetProperty(ref _selectedStream, value))
            {
                ApplyLogFilters(forceRebuild: true);
            }
        }
    }

    public LogSeverityFilter SelectedSeverity
    {
        get => _selectedSeverity;
        set
        {
            if (SetProperty(ref _selectedSeverity, value))
            {
                ApplyLogFilters(forceRebuild: true);
            }
        }
    }

    public bool IsSplitMode
    {
        get => _isSplitMode;
        set
        {
            if (SetProperty(ref _isSplitMode, value))
            {
                OnPropertyChanged(nameof(IsTableMode));
            }
        }
    }

    public bool IsTableMode => !IsSplitMode;

    public bool AutoRefreshLog
    {
        get => _autoRefreshLog;
        set
        {
            if (SetProperty(ref _autoRefreshLog, value))
            {
                OnPropertyChanged(nameof(AutoRefreshButtonLabel));
                UpdateTimerState();
                if (value)
                {
                    _ = RefreshServerLogsAsync();
                }
            }
        }
    }

    public string AutoRefreshButtonLabel => AutoRefreshLog ? "Live (2s) • Tạm dừng" : "Đã tạm dừng • Tiếp tục";

    public string LogSearchQuery
    {
        get => _logSearchQuery;
        set
        {
            if (SetProperty(ref _logSearchQuery, value))
            {
                ApplyLogFilters(forceRebuild: true);
            }
        }
    }

    public string ServerLogSourceBadge
    {
        get => _serverLogSourceBadge;
        private set => SetProperty(ref _serverLogSourceBadge, value);
    }

    public bool IsServerLogLive
    {
        get => _isServerLogLive;
        private set => SetProperty(ref _isServerLogLive, value);
    }

    public bool IsServerRunning
    {
        get => _isServerRunning;
        private set
        {
            if (SetProperty(ref _isServerRunning, value))
            {
                OnPropertyChanged(nameof(ServerStatusSummary));
            }
        }
    }

    public string ServerStatusSummary => IsServerRunning ? "ĐANG HOẠT ĐỘNG" : "ĐÃ TẠM DỪNG";

    public string ServerListenIp
    {
        get => _serverListenIp;
        set
        {
            if (SetProperty(ref _serverListenIp, value))
            {
                _isServerConfigDirty = true;
            }
        }
    }

    public int LiveListenPort
    {
        get => _serverListenPort;
        private set => SetProperty(ref _serverListenPort, value);
    }

    public string ServerListenPortText
    {
        get => _serverListenPortText;
        set
        {
            if (SetProperty(ref _serverListenPortText, value))
            {
                _isServerConfigDirty = true;
            }
        }
    }

    public string EndpointCaption => $"{ServerListenIp}:{LiveListenPort} (+ Hybrid :{LiveListenPort + 1})";

    public int PendingQueueCount
    {
        get => _pendingQueueCount;
        private set => SetProperty(ref _pendingQueueCount, value);
    }

    public int OnlineClientsCount
    {
        get => _onlineClientsCount;
        private set => SetProperty(ref _onlineClientsCount, value);
    }

    public string PacketsTodayText
    {
        get => _packetsTodayText;
        private set => SetProperty(ref _packetsTodayText, value);
    }

    public string TotalBytesText
    {
        get => _totalBytesText;
        private set => SetProperty(ref _totalBytesText, value);
    }

    public string BytesBreakdownText
    {
        get => _bytesBreakdownText;
        private set => SetProperty(ref _bytesBreakdownText, value);
    }

    public string ServerUptimeText
    {
        get => _serverUptimeText;
        private set => SetProperty(ref _serverUptimeText, value);
    }

    public string HotCacheSummaryText
    {
        get => _hotCacheSummaryText;
        private set => SetProperty(ref _hotCacheSummaryText, value);
    }

    public string HotCachePolicyText
    {
        get => _hotCachePolicyText;
        private set => SetProperty(ref _hotCachePolicyText, value);
    }

    public int TotalLogCount
    {
        get => _totalLogCount;
        private set => SetProperty(ref _totalLogCount, value);
    }

    public int SecurityCount
    {
        get => _securityCount;
        private set => SetProperty(ref _securityCount, value);
    }

    public int RelayCount
    {
        get => _relayCount;
        private set => SetProperty(ref _relayCount, value);
    }

    public int HealthCount
    {
        get => _healthCount;
        private set => SetProperty(ref _healthCount, value);
    }

    public int SystemCount
    {
        get => _systemCount;
        private set => SetProperty(ref _systemCount, value);
    }

    public int WarnCount
    {
        get => _warnCount;
        private set
        {
            if (SetProperty(ref _warnCount, value))
            {
                OnPropertyChanged(nameof(WarnErrorSummary));
                OnPropertyChanged(nameof(WarnAndErrorCount));
            }
        }
    }

    public int ErrorCount
    {
        get => _errorCount;
        private set
        {
            if (SetProperty(ref _errorCount, value))
            {
                OnPropertyChanged(nameof(WarnErrorSummary));
                OnPropertyChanged(nameof(WarnAndErrorCount));
            }
        }
    }

    public int WarnAndErrorCount => WarnCount + ErrorCount;
    public string WarnErrorSummary => $"{WarnCount} WARN • {ErrorCount} ERROR";

    public void SetPollingActive(bool active)
    {
        if (active && AutoRefreshLog)
        {
            if (!_logTimer.IsEnabled)
            {
                _logTimer.Start();
            }
        }
        else if (!active && _logTimer.IsEnabled)
        {
            _logTimer.Stop();
        }
    }

    private void UpdateTimerState()
    {
        if (AutoRefreshLog)
        {
            if (!_logTimer.IsEnabled)
            {
                _logTimer.Start();
            }
        }
        else if (_logTimer.IsEnabled)
        {
            _logTimer.Stop();
        }
    }

    public async Task RefreshAsync()
    {
        await RefreshTelemetryAsync();
        await RefreshServerLogsAsync();
    }

    private async Task RefreshTelemetryAsync()
    {
        var net = ClientServiceHost.Current.Network;
        var stats = await net.GetServerStatsAsync();

        IsServerRunning = stats.IsRunning;
        LiveListenPort = stats.Port;
        if (!_isServerConfigDirty)
        {
            _serverListenIp = stats.ListenIpAddress;
            _serverListenPort = stats.Port;
            _serverListenPortText = stats.Port.ToString();
            OnPropertyChanged(nameof(ServerListenIp));
            OnPropertyChanged(nameof(ServerListenPortText));
        }
        OnPropertyChanged(nameof(EndpointCaption));

        PendingQueueCount = stats.PendingQueueCount;
        OnlineClientsCount = stats.OnlineClientsCount;
        PacketsTodayText = $"{(stats.TotalPacketsSent + stats.TotalPacketsReceived) / 1000d:0.0}K";
        TotalBytesText = DemoFileStorageService.FormatBytes(stats.TotalBytesSent + stats.TotalBytesReceived);
        BytesBreakdownText = $"↑ {DemoFileStorageService.FormatBytes(stats.TotalBytesSent)}  •  ↓ {DemoFileStorageService.FormatBytes(stats.TotalBytesReceived)}";
        ServerUptimeText = stats.IsRunning && stats.Uptime.TotalMinutes >= 1
            ? $"{(int)stats.Uptime.TotalDays:00}d {stats.Uptime.Hours:00}h"
            : "00d 00h";

        ConnectedClients.Clear();
        foreach (var c in await net.GetConnectedClientsAsync())
        {
            ConnectedClients.Add(c);
        }

        ConnectionLogs.Clear();
        foreach (var l in await net.GetConnectionLogsAsync(50))
        {
            ConnectionLogs.Add(l);
        }
    }

    private async Task RefreshServerLogsAsync()
    {
        var (isLive, badge, entries, hubStats) = await ClientServiceHost.Current.DemoNetwork.GetStructuredServerLogsAsync(450);
        IsServerLogLive = isLive;
        ServerLogSourceBadge = badge;

        if (hubStats is not null)
        {
            var usedText = DemoFileStorageService.FormatBytes(hubStats.HotCacheUsedBytes);
            var maxText = DemoFileStorageService.FormatBytes(hubStats.HotCacheMaxBytes);
            HotCacheSummaryText = $"{hubStats.HotCacheFilesCount} tệp ({usedText} / {maxText}) • {hubStats.ConnectedPeersCount} thiết bị Hub";
            var ttlDays = Math.Round(hubStats.HotCacheTtlHours / 24.0, 1);
            HotCachePolicyText = $"TTL: {ttlDays:0.#} ngày ({hubStats.HotCacheTtlHours:0}h) • Tệp tối đa: {DemoFileStorageService.FormatBytes(hubStats.MaxSingleFileBytes)} • Quota/user: {DemoFileStorageService.FormatBytes(hubStats.PerUserQuotaBytes)} • SyncRev #{hubStats.SyncRevision}";
        }
        else if (!isLive)
        {
            HotCacheSummaryText = "Hub 9051 ngoại tuyến";
        }

        _allEntries.Clear();
        foreach (var e in entries)
        {
            _allEntries.Add(new ServerLogItemModel
            {
                Seq = e.Seq,
                TimeText = e.TimeText,
                Severity = e.Severity,
                Stream = e.Stream,
                Category = e.Category,
                Actor = e.Actor,
                IpEndPoint = e.IpEndPoint,
                Message = e.Message,
                RawLine = e.RawLine
            });
        }

        ApplyLogFilters(forceRebuild: false);
    }

    private bool MatchesSeverityAndSearch(ServerLogItemModel item)
    {
        if (item.Seq <= _clearedUpToSeq)
        {
            return false;
        }

        var sevOk = SelectedSeverity switch
        {
            LogSeverityFilter.ErrorOnly => item.Severity == "ERROR",
            LogSeverityFilter.WarnAndError => item.Severity is "WARN" or "ERROR",
            _ => true
        };
        if (!sevOk)
        {
            return false;
        }

        var q = LogSearchQuery.Trim();
        if (string.IsNullOrEmpty(q))
        {
            return true;
        }

        return item.Category.Contains(q, StringComparison.OrdinalIgnoreCase)
               || item.Actor.Contains(q, StringComparison.OrdinalIgnoreCase)
               || item.IpEndPoint.Contains(q, StringComparison.OrdinalIgnoreCase)
               || item.Message.Contains(q, StringComparison.OrdinalIgnoreCase)
               || item.StreamDisplay.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyLogFilters(bool forceRebuild)
    {
        var active = _allEntries.Where(x => x.Seq > _clearedUpToSeq).ToList();
        var latestSeq = active.Count > 0 ? active[^1].Seq : 0;
        var sig = $"{latestSeq}|{active.Count}|{(int)SelectedStream}|{(int)SelectedSeverity}|{LogSearchQuery.Trim()}|{_clearedUpToSeq}";
        if (!forceRebuild && sig == _lastRenderedSignature)
        {
            return;
        }
        _lastRenderedSignature = sig;

        TotalLogCount = active.Count;
        SecurityCount = active.Count(x => x.Stream == "SecurityAudit");
        RelayCount = active.Count(x => x.Stream == "RelayHybrid");
        HealthCount = active.Count(x => x.Stream == "HealthTelemetry");
        SystemCount = active.Count(x => x.Stream == "SystemGc");
        WarnCount = active.Count(x => x.Severity == "WARN");
        ErrorCount = active.Count(x => x.Severity == "ERROR");

        // Đảo thứ tự mới nhất lên đầu bảng để SysAdmin thấy ngay sự kiện vừa xảy ra
        var matchedAll = active.Where(MatchesSeverityAndSearch).Reverse().ToList();

        FilteredLogs.Clear();
        foreach (var item in matchedAll)
        {
            var streamMatch = SelectedStream switch
            {
                LogStreamFilter.SecurityAudit => item.Stream == "SecurityAudit",
                LogStreamFilter.RelayHybrid => item.Stream == "RelayHybrid",
                LogStreamFilter.HealthTelemetry => item.Stream == "HealthTelemetry",
                LogStreamFilter.SystemGc => item.Stream == "SystemGc",
                _ => true
            };
            if (streamMatch)
            {
                FilteredLogs.Add(item);
            }
        }

        SecurityLogs.Clear();
        RelayLogs.Clear();
        HealthLogs.Clear();
        SystemLogs.Clear();

        foreach (var item in matchedAll)
        {
            switch (item.Stream)
            {
                case "SecurityAudit":
                    if (SecurityLogs.Count < 80) SecurityLogs.Add(item);
                    break;
                case "RelayHybrid":
                    if (RelayLogs.Count < 80) RelayLogs.Add(item);
                    break;
                case "HealthTelemetry":
                    if (HealthLogs.Count < 80) HealthLogs.Add(item);
                    break;
                default:
                    if (SystemLogs.Count < 80) SystemLogs.Add(item);
                    break;
            }
        }
    }

    private async Task ToggleServerAsync()
    {
        var net = ClientServiceHost.Current.Network;
        if (IsServerRunning)
        {
            var res = await net.StopServerAsync();
            _notify(res.Message);
        }
        else
        {
            if (!TryParseServerEndpoint(out var ip, out var port)) return;
            var res = await net.StartServerAsync(ip, port);
            if (res.Success) _isServerConfigDirty = false;
            _notify(res.Message);
        }
        await RefreshTelemetryAsync();
    }

    private async Task ApplyServerConfigAsync()
    {
        if (!TryParseServerEndpoint(out var ip, out var port)) return;
        var net = ClientServiceHost.Current.Network;
        if (IsServerRunning)
        {
            await net.StopServerAsync();
        }
        var res = await net.StartServerAsync(ip, port);
        if (res.Success)
        {
            _isServerConfigDirty = false;
            _notify($"Đã áp dụng cấu hình Socket Server tại {ip}:{port}.");
        }
        else
        {
            _notify(res.Message);
        }
        await RefreshTelemetryAsync();
    }

    private bool TryParseServerEndpoint(out string ip, out int port)
    {
        ip = string.IsNullOrWhiteSpace(ServerListenIp) ? "127.0.0.1" : ServerListenIp.Trim();
        if (!int.TryParse(ServerListenPortText.Trim(), out port) || port is < 1 or > 65535)
        {
            _notify("Cổng TCP Server phải nằm trong khoảng 1 – 65535.");
            return false;
        }
        return true;
    }

    private async Task CleanupPendingQueueAsync()
    {
        var count = await ClientServiceHost.Current.Network.CleanupExpiredPendingPacketsAsync();
        _notify($"Đã dọn {count} gói tin chờ quá hạn trong PendingQueue.");
        await RefreshTelemetryAsync();
    }

    private async Task KickClientAsync(object? param)
    {
        if (param is not ClientConnectionDto client) return;
        var res = await ClientServiceHost.Current.Network.KickUserAsync(client.UserId, "SysAdmin ngắt phiên kết nối từ bảng điều khiển Server");
        _notify(res.Message);
        await RefreshTelemetryAsync();
    }
}
