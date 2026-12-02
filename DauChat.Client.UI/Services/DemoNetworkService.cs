using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using DauChat.Shared.Enums;
using DauChat.Shared.Interfaces;
using DauChat.Shared.Models;
using DauChat.Shared.Networking;

namespace DauChat.Client.UI.Services;

internal sealed class DemoNetworkService : INetworkService
{
    private readonly DemoDataStore _store;
    private readonly SemaphoreSlim _liveLock = new(1, 1);
    private readonly SemaphoreSlim _syncPushLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<NetworkPacket>> _pendingLiveResponses = new();
    private TcpClient? _liveTcpClient;
    private NetworkStream? _liveStream;
    private CancellationTokenSource? _liveHeartbeatCts;
    private string _liveSessionKey = $"UI_{Environment.ProcessId}";
    private int _pushQueued;

    public LanHybridClient HybridClient { get; }

    public DemoNetworkService(DemoDataStore store)
    {
        _store = store;
        HybridClient = new LanHybridClient(
            _store.ResolveLocalPathBySha256,
            _store.GetAvailableLocalSha256s);

        HybridClient.SyncStateNotifyReceived += (rev, doc) =>
        {
            _store.MergeFromRemoteLanState(rev, doc, CurrentUserId);
        };

        _store.LocalMutated += () =>
        {
            if (IsConnected && HybridClient.IsConnected)
            {
                _ = QueueAutoPushAsync();
            }
        };

        _store.ExternalSyncApplied += diff =>
        {
            foreach (var log in diff.NewLogs)
            {
                ConnectionLogAdded?.Invoke(this, log);
            }
        };
    }

    public bool IsConnected => _store.IsConnected;
    public bool IsServerRunning => _store.IsServerRunning;
    public string? CurrentUserId { get; private set; }

    public event EventHandler<NetworkPacket>? PacketReceived;
    public event EventHandler<bool>? ConnectionStateChanged;
    public event EventHandler<(string UserId, PresenceStatus Status)>? UserPresenceChanged;
    public event EventHandler<ConnectionLogDto>? ConnectionLogAdded;
    public event EventHandler<ServerStatsDto>? ServerStatsUpdated;

    public void SetCurrentUser(string? userId)
    {
        CurrentUserId = userId;
        var username = !string.IsNullOrWhiteSpace(userId)
            ? _store.FindAccountById(userId)?.User.Username
            : null;
        _ = HybridClient.UpdateIdentityAndFilesAsync(userId, username);
    }

    public async Task<OperationResult> ConnectAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535)
        {
            return OperationResult.Fail("Địa chỉ IP hoặc cổng TCP Server không hợp lệ.", "INVALID_ENDPOINT");
        }

        var trimmedHost = host.Trim();
        _store.CheckDiskUpdates();
        if (!_store.IsServerRunning && (trimmedHost == "127.0.0.1" || trimmedHost.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
        {
            return OperationResult.Fail(
                $"Không thể kết nối tới TCP Server tại {trimmedHost}:{port}. Dịch vụ máy chủ hiện đang tắt.",
                "SERVER_UNREACHABLE");
        }

        var hubConnected = await HybridClient.ConnectAsync(trimmedHost, port + 1, CurrentUserId, null);
        if (!hubConnected && trimmedHost != "127.0.0.1" && !trimmedHost.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return OperationResult.Fail(
                $"Không kết nối được tới máy chủ DAU Chat tại {trimmedHost}:{port}. Kiểm tra lại địa chỉ IPv4 và mở Firewall cổng {port}/{port + 1}.",
                "SERVER_UNREACHABLE");
        }

        lock (_store.SyncRoot)
        {
            _store.ConnectedHost = trimmedHost;
            _store.ConnectedPort = port;
            _store.IsConnected = true;
        }

        ConnectionStateChanged?.Invoke(this, true);
        _ = EnsureLiveTcpConnectedAsync(trimmedHost, port);

        if (hubConnected)
        {
            // Kéo & Merge danh sách tài khoản, phòng, lớp và lịch sử trước khi đăng nhập kiểm tra mật khẩu
            await PullAndMergeFromLanAsync(CurrentUserId, forceFullPull: true);
        }

        StartAutoReconnectLoop(trimmedHost, port);
        return OperationResult.Ok($"Đã nối kênh TCP {trimmedHost}:{port}");
    }

    private CancellationTokenSource? _reconnectCts;

    private void StartAutoReconnectLoop(string host, int port)
    {
        try { _reconnectCts?.Cancel(); } catch { }
        try { _reconnectCts?.Dispose(); } catch { }
        var cts = new CancellationTokenSource();
        _reconnectCts = cts;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested && IsConnected)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(4), ct);
                    if (!IsConnected || ct.IsCancellationRequested) break;

                    if (!HybridClient.IsConnected)
                    {
                        var username = !string.IsNullOrWhiteSpace(CurrentUserId)
                            ? _store.FindAccountById(CurrentUserId)?.User.Username
                            : null;
                        if (await HybridClient.ConnectAsync(host, port + 1, CurrentUserId, username))
                        {
                            await PullAndMergeFromLanAsync(CurrentUserId);
                        }
                    }

                    if (_liveTcpClient is not { Connected: true })
                    {
                        await EnsureLiveTcpConnectedAsync(host, port);
                    }
                }
                catch (OperationCanceledException) { break; }
                catch { }
            }
        }, ct);
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        var userId = CurrentUserId;
        try { _reconnectCts?.Cancel(); } catch { }
        lock (_store.SyncRoot)
        {
            _store.IsConnected = false;
            CurrentUserId = null;
        }

        _ = CloseLiveTcpAsync(userId);
        _ = HybridClient.DisconnectAsync();
        ConnectionStateChanged?.Invoke(this, false);
        return Task.CompletedTask;
    }

    public async Task<(bool Ok, int AddedMessages, int AddedFiles)> PullAndMergeFromLanAsync(string? userId = null, bool forceFullPull = false)
    {
        if (!HybridClient.IsConnected)
        {
            string host;
            int port;
            lock (_store.SyncRoot)
            {
                host = _store.ConnectedHost;
                port = _store.ConnectedPort;
            }
            var username = !string.IsNullOrWhiteSpace(userId) ? _store.FindAccountById(userId)?.User.Username : null;
            if (!await HybridClient.ConnectAsync(host, port + 1, userId, username))
            {
                return (false, 0, 0);
            }
        }

        var sinceRev = forceFullPull ? 0 : _store.RemoteSyncRevision;
        var (ok, changed, rev, doc) = await HybridClient.PullStateAsync(userId ?? CurrentUserId ?? "anonymous", sinceRev);
        if (!ok) return (false, 0, 0);

        if (changed && doc is not null)
        {
            var (addedMsgs, addedFiles) = _store.MergeFromRemoteLanState(rev, doc, userId ?? CurrentUserId);
            return (true, addedMsgs, addedFiles);
        }

        lock (_store.SyncRoot)
        {
            if (rev > _store.RemoteSyncRevision) _store.RemoteSyncRevision = rev;
        }
        return (true, 0, 0);
    }

    public async Task<bool> PushLocalStateToLanAsync(string? userId = null)
    {
        if (!HybridClient.IsConnected)
        {
            string host;
            int port;
            lock (_store.SyncRoot)
            {
                host = _store.ConnectedHost;
                port = _store.ConnectedPort;
            }
            var username = !string.IsNullOrWhiteSpace(userId) ? _store.FindAccountById(userId)?.User.Username : null;
            if (!await HybridClient.ConnectAsync(host, port + 1, userId, username))
            {
                return false;
            }
        }

        await _syncPushLock.WaitAsync();
        try
        {
            var uid = userId ?? CurrentUserId ?? "anonymous";
            var doc = _store.BuildLanSyncDocument();
            var (ok, newRev) = await HybridClient.PushStateAsync(uid, doc);
            if (ok && newRev > 0)
            {
                lock (_store.SyncRoot)
                {
                    _store.RemoteSyncRevision = Math.Max(_store.RemoteSyncRevision, newRev);
                }
            }
            return ok;
        }
        finally
        {
            _syncPushLock.Release();
        }
    }

    private async Task QueueAutoPushAsync()
    {
        if (Interlocked.Exchange(ref _pushQueued, 1) == 1)
        {
            return;
        }

        try
        {
            await Task.Delay(80);
            Interlocked.Exchange(ref _pushQueued, 0);
            await PushLocalStateToLanAsync(CurrentUserId);
        }
        catch
        {
            Interlocked.Exchange(ref _pushQueued, 0);
        }
    }

    public Task<OperationResult> SendPacketAsync(NetworkPacket packet, CancellationToken cancellationToken = default)
    {
        _store.MutateAndSave(() =>
        {
            _store.TotalPacketsSent++;
            _store.TotalBytesSent += 512;
        });
        PacketReceived?.Invoke(this, packet);
        return Task.FromResult(OperationResult.Ok());
    }

    public Task<NetworkPacket?> SendAndWaitAsync(NetworkPacket request, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        => Task.FromResult<NetworkPacket?>(null);

    public Task SendHeartbeatAsync(string userId, CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            var conn = _store.ConnectedClients.FirstOrDefault(c => c.UserId == userId);
            if (conn is not null)
            {
                conn.LastHeartbeatUtc = DateTime.UtcNow;
            }
        }
        return Task.CompletedTask;
    }

    public Task SendAckAsync(string userId, string acknowledgedPacketId, CancellationToken cancellationToken = default)
    {
        _store.MutateAndSave(() =>
        {
            if (_store.PendingQueueCount > 0) _store.PendingQueueCount--;
        });
        return Task.CompletedTask;
    }

    public async Task<OperationResult> StartServerAsync(string listenIp, int port, CancellationToken cancellationToken = default)
    {
        if (port is < 1 or > 65535)
        {
            return OperationResult.Fail("Cổng TCP Server phải nằm trong khoảng 1 – 65535.");
        }

        await Task.Delay(120, cancellationToken);
        var (log, stats) = _store.MutateAndSave(() =>
        {
            _store.IsServerRunning = true;
            _store.ServerListenIp = string.IsNullOrWhiteSpace(listenIp) ? "0.0.0.0" : listenIp.Trim();
            _store.ServerListenPort = port;
            _store.ServerStartedAtUtc = DateTime.UtcNow;
            var newLog = new ConnectionLogDto
            {
                TimestampUtc = DateTime.UtcNow,
                EventType = "SERVER_START",
                IpEndPoint = $"{_store.ServerListenIp}:{_store.ServerListenPort}",
                Description = $"Admin khởi động TCP Socket Listener tại {_store.ServerListenIp}:{_store.ServerListenPort}."
            };
            _store.ConnectionLogs.Insert(0, newLog);
            return (newLog, BuildStatsSnapshot());
        });

        ConnectionLogAdded?.Invoke(this, log);
        ServerStatsUpdated?.Invoke(this, stats);
        return OperationResult.Ok("Đã khởi động Socket Server");
    }

    public async Task<OperationResult> StopServerAsync(CancellationToken cancellationToken = default)
    {
        await Task.Delay(100, cancellationToken);
        var (log, stats) = _store.MutateAndSave(() =>
        {
            _store.IsServerRunning = false;
            var newLog = new ConnectionLogDto
            {
                TimestampUtc = DateTime.UtcNow,
                EventType = "SERVER_STOP",
                IpEndPoint = $"{_store.ServerListenIp}:{_store.ServerListenPort}",
                Description = "Admin đã tạm dừng dịch vụ Socket Server."
            };
            _store.ConnectionLogs.Insert(0, newLog);
            return (newLog, BuildStatsSnapshot());
        });

        ConnectionLogAdded?.Invoke(this, log);
        ServerStatsUpdated?.Invoke(this, stats);
        return OperationResult.Ok("Đã dừng Socket Server");
    }

    public Task<ServerStatsDto> GetServerStatsAsync(CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            return Task.FromResult(BuildStatsSnapshot());
        }
    }

    public Task<IReadOnlyList<ClientConnectionDto>> GetConnectedClientsAsync(CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            return Task.FromResult<IReadOnlyList<ClientConnectionDto>>(_store.ConnectedClients.ToList());
        }
    }

    public Task<IReadOnlyList<ConnectionLogDto>> GetConnectionLogsAsync(int maxEntries = 100, CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            return Task.FromResult<IReadOnlyList<ConnectionLogDto>>(_store.ConnectionLogs.Take(maxEntries).ToList());
        }
    }

    public Task<OperationResult> SendToUserAsync(string targetUserId, NetworkPacket packet, CancellationToken cancellationToken = default)
        => Task.FromResult(OperationResult.Ok());

    public Task<OperationResult> BroadcastToUsersAsync(IEnumerable<string> targetUserIds, NetworkPacket packet, CancellationToken cancellationToken = default)
        => Task.FromResult(OperationResult.Ok());

    public Task<OperationResult> KickUserAsync(string userId, string reason, CancellationToken cancellationToken = default)
    {
        var log = _store.MutateAndSave(() =>
        {
            var removed = _store.ConnectedClients.RemoveAll(c => c.UserId == userId);
            var acc = _store.FindAccountById(userId);
            if (acc is not null)
            {
                acc.User.Presence = PresenceStatus.Offline;
            }
            var finalReason = string.IsNullOrWhiteSpace(reason) ? "Quản trị viên ngắt phiên kết nối" : reason.Trim();
            _store.KickReasonsByUserId[userId] = finalReason;

            var newLog = new ConnectionLogDto
            {
                TimestampUtc = DateTime.UtcNow,
                EventType = "FORCE_DISCONNECT",
                UserId = userId,
                IpEndPoint = "ServerAdmin",
                Description = removed > 0
                    ? $"Ngắt phiên kết nối của {userId}. Lý do: {finalReason}"
                    : $"Đã ghi nhận lệnh ngắt phiên cho {userId}."
            };
            _store.ConnectionLogs.Insert(0, newLog);
            return newLog;
        });

        UserPresenceChanged?.Invoke(this, (userId, PresenceStatus.Offline));
        ConnectionLogAdded?.Invoke(this, log);
        return Task.FromResult(OperationResult.Ok("Đã ngắt kết nối client"));
    }

    public Task<int> CleanupExpiredPendingPacketsAsync(CancellationToken cancellationToken = default)
    {
        var cleared = _store.MutateAndSave(() =>
        {
            var count = _store.PendingQueueCount;
            _store.PendingQueueCount = 0;
            _store.ConnectionLogs.Insert(0, new ConnectionLogDto
            {
                TimestampUtc = DateTime.UtcNow,
                EventType = "QUEUE_CLEANUP",
                IpEndPoint = $"{_store.ServerListenIp}:{_store.ServerListenPort}",
                Description = $"Đã dọn {count} gói tin quá hạn TTL trong PendingQueue."
            });
            return count;
        });
        return Task.FromResult(cleared);
    }

    public void EmitPresence(string userId, PresenceStatus status)
    {
        UserPresenceChanged?.Invoke(this, (userId, status));
        EmitUiActivity("PRESENCE", $"Trạng thái -> {status}", targetId: userId, senderOverride: userId);
    }

    public void EmitConnectionLog(ConnectionLogDto log)
    {
        ConnectionLogAdded?.Invoke(this, log);
        EmitUiActivity(log.EventType, log.Description, senderOverride: log.UserId);
    }

    public void EmitUiActivity(string action, string detail, string? targetId = null, PacketType type = PacketType.PresenceBroadcast, string? senderOverride = null)
    {
        var sender = !string.IsNullOrWhiteSpace(senderOverride)
            ? senderOverride
            : (!string.IsNullOrWhiteSpace(CurrentUserId) ? CurrentUserId : $"UI_{Environment.ProcessId}");
        var payloadJson = JsonSerializer.Serialize(new { action, detail });
        var packet = new NetworkPacket
        {
            Type = type,
            SenderId = sender,
            TargetId = targetId,
            PayloadJson = payloadJson,
            RequiresAck = false
        };
        _ = SendLivePacketAsync(packet);
    }

    private async Task EnsureLiveTcpConnectedAsync(string host, int port)
    {
        await _liveLock.WaitAsync();
        try
        {
            if (_liveTcpClient is { Connected: true } && _liveStream is not null)
            {
                return;
            }

            CleanupLiveSocketLocked();

            var client = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(2000));
            await client.ConnectAsync(host, port, cts.Token);
            var stream = client.GetStream();

            _liveTcpClient = client;
            _liveStream = stream;
            _liveSessionKey = CurrentUserId ?? $"UI_{Environment.ProcessId}";

            var connectPacket = NetworkPacket.Create(
                PacketType.Connect,
                _liveSessionKey,
                new { action = "CONNECT", detail = $"Client UI ({Environment.ProcessId}) kết nối tới {host}:{port}" });
            await connectPacket.WriteFramedAsync(stream);

            _liveHeartbeatCts = new CancellationTokenSource();
            var hbToken = _liveHeartbeatCts.Token;
            _ = Task.Run(() => LiveReceiveLoopAsync(stream, hbToken), hbToken);
            _ = Task.Run(() => LiveHeartbeatLoopAsync(hbToken), hbToken);
        }
        catch
        {
            // Bỏ qua nếu Server TCP không chạy ở chế độ UI độc lập
            CleanupLiveSocketLocked();
        }
        finally
        {
            _liveLock.Release();
        }
    }

    public async Task<(bool IsLiveTcp, string SourceLabel, IReadOnlyList<LanHybridClient.ServerLogEntryDto> Entries, LanHybridClient.HubStatsDto? Stats)> GetStructuredServerLogsAsync(int maxEntries = 400)
    {
        string host;
        int port;
        lock (_store.SyncRoot)
        {
            host = _store.ConnectedHost;
            port = _store.ConnectedPort;
        }

        var adminLogPort = port + 1;
        var (ok, entries, lines, stats) = await HybridClient.GetStructuredConsoleLogsAsync(host, adminLogPort, maxEntries);
        if (ok)
        {
            var peerNote = stats is not null ? $" • {stats.ConnectedPeersCount} thiết bị • Hot-Cache {stats.HotCacheFilesCount} tệp" : string.Empty;
            if (entries.Count == 0 && lines.Length > 0)
            {
                entries = lines.Select((line, idx) => ParseFallbackLogLine(line, idx + 1)).ToList();
            }
            return (true, $"LIVE TCP • {host}:{adminLogPort}{peerNote}", entries, stats);
        }

        var localLogPath = FindLocalServerLogFile();
        if (localLogPath is not null)
        {
            try
            {
                using var fs = new FileStream(localLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                var all = new List<string>();
                while (await sr.ReadLineAsync() is { } line)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        all.Add(line);
                    }
                }
                var tail = all.Count <= maxEntries ? all : all.Skip(all.Count - maxEntries).ToList();
                var parsed = tail.Select((l, i) => ParseFallbackLogLine(l, i + 1)).ToList();
                return (false, $"LOCAL FILE • {Path.GetFileName(localLogPath)}", parsed, null);
            }
            catch
            {
                // Bỏ qua lỗi đọc tệp
            }
        }

        var nowText = DateTime.Now.ToString("HH:mm:ss.fff");
        return (false, $"OFFLINE • {host}:{port}", new List<LanHybridClient.ServerLogEntryDto>
        {
            new()
            {
                Seq = 1,
                TimestampUtc = DateTime.UtcNow,
                TimeText = nowText,
                Severity = "WARN",
                Stream = "SystemGc",
                Category = "OFFLINE",
                Actor = "SERVER",
                IpEndPoint = $"{host}:{port}",
                Message = $"Chưa kết nối được tới DauChat.Server tại {host}:{port} / {adminLogPort}.",
                RawLine = $"[{nowText}] [WARN ] [SystemGc       ] [OFFLINE           ] Chưa kết nối được tới DauChat.Server tại {host}:{port}."
            },
            new()
            {
                Seq = 2,
                TimestampUtc = DateTime.UtcNow,
                TimeText = nowText,
                Severity = "INFO",
                Stream = "SystemGc",
                Category = "HINT",
                Actor = "SYSADMIN",
                IpEndPoint = "local",
                Message = "Hãy chạy DauChat.Server.exe hoặc kiểm tra đúng IPv4 LAN Server để xem nhật ký 4 phân luồng trực tiếp.",
                RawLine = $"[{nowText}] [INFO ] [SystemGc       ] [HINT              ] Hãy chạy DauChat.Server.exe hoặc kiểm tra đúng IPv4 LAN Server."
            }
        }, null);
    }

    private static LanHybridClient.ServerLogEntryDto ParseFallbackLogLine(string line, long seq)
    {
        // Định dạng mới: [HH:mm:ss.fff] [SEVERITY] [STREAM] [CATEGORY] message
        // Định dạng cũ: [HH:mm:ss.fff] [CATEGORY] message
        var parts = new List<string>(4);
        int cursor = 0;
        for (int i = 0; i < 4 && cursor < line.Length; i++)
        {
            while (cursor < line.Length && line[cursor] == ' ') cursor++;
            if (cursor >= line.Length || line[cursor] != '[') break;
            var closeIdx = line.IndexOf(']', cursor + 1);
            if (closeIdx < 0) break;
            parts.Add(line[(cursor + 1)..closeIdx].Trim());
            cursor = closeIdx + 1;
        }

        var message = cursor < line.Length ? line[cursor..].Trim() : line;
        if (parts.Count >= 4)
        {
            return new LanHybridClient.ServerLogEntryDto
            {
                Seq = seq,
                TimestampUtc = DateTime.UtcNow,
                TimeText = parts[0],
                Severity = parts[1],
                Stream = parts[2],
                Category = parts[3],
                Actor = "SERVER",
                IpEndPoint = "local",
                Message = message,
                RawLine = line
            };
        }

        var timeText = parts.Count >= 1 ? parts[0] : DateTime.Now.ToString("HH:mm:ss.fff");
        var cat = parts.Count >= 2 ? parts[1] : "SYSTEM";
        var upperCat = cat.ToUpperInvariant();
        var stream = upperCat.StartsWith("SQLITE_", StringComparison.Ordinal) || upperCat.StartsWith("AUDIT", StringComparison.Ordinal) || upperCat.StartsWith("PKT:LOGIN", StringComparison.Ordinal)
            ? "SecurityAudit"
            : upperCat.StartsWith("HYBRID_T", StringComparison.Ordinal) || upperCat is "HYBRID_HOTCACHE" or "HYBRID_MISS" or "ZALO_SYNC" or "FILE_SEND"
                ? "RelayHybrid"
                : upperCat is "SERVER_STATS" or "PRESENCE" or "HUB_PEER_ON" or "HUB_PEER_OFF" or "CONNECT" or "DISCONNECT" or "HEARTBEAT"
                    ? "HealthTelemetry"
                    : "SystemGc";
        var severity = upperCat.Contains("ERR", StringComparison.Ordinal) ? "ERROR"
            : upperCat.Contains("WARN", StringComparison.Ordinal) || upperCat is "SQLITE_DENIED" or "HYBRID_MISS" or "HOTCACHE_SKIP" ? "WARN"
            : "INFO";

        return new LanHybridClient.ServerLogEntryDto
        {
            Seq = seq,
            TimestampUtc = DateTime.UtcNow,
            TimeText = timeText,
            Severity = severity,
            Stream = stream,
            Category = cat,
            Actor = "SERVER",
            IpEndPoint = "local",
            Message = message,
            RawLine = line
        };
    }

    public async Task<(bool IsLiveTcp, string SourceLabel, IReadOnlyList<string> Lines)> GetServerConsoleLogsAsync(int maxLines = 250)
    {
        string host;
        int port;
        lock (_store.SyncRoot)
        {
            host = _store.ConnectedHost;
            port = _store.ConnectedPort;
        }

        var adminLogPort = port + 1;
        var (ok, lines, stats) = await HybridClient.GetConsoleLogsAsync(host, adminLogPort, maxLines);
        if (ok)
        {
            var peerNote = stats is not null ? $" • {stats.ConnectedPeersCount} thiết bị • Hot-Cache {stats.HotCacheFilesCount} tệp" : string.Empty;
            return (true, $"LIVE CMD • {host}:{adminLogPort}{peerNote}", lines);
        }

        var localLogPath = FindLocalServerLogFile();
        if (localLogPath is not null)
        {
            try
            {
                using var fs = new FileStream(localLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                var all = new List<string>();
                while (await sr.ReadLineAsync() is { } line)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        all.Add(line);
                    }
                }
                var tail = all.Count <= maxLines ? all : all.Skip(all.Count - maxLines).ToList();
                return (false, $"LOCAL FILE • {Path.GetFileName(localLogPath)}", tail);
            }
            catch
            {
                // Bỏ qua lỗi đọc tệp
            }
        }

        return (false, $"OFFLINE • {host}:{port}", new[]
        {
            $"[{DateTime.Now:HH:mm:ss.fff}] [OFFLINE       ] Chưa kết nối được tới DauChat.Server tại {host}:{port}.",
            $"[{DateTime.Now:HH:mm:ss.fff}] [HINT          ] Hãy chạy DauChat.Server.exe để xem log CMD trực tiếp tại đây."
        });
    }

    private static string? FindLocalServerLogFile()
    {
        var todayName = $"server-{DateTime.Now:yyyy-MM-dd}.log";
        var dir = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
        {
            var direct = Path.Combine(dir, "Data", "Logs", todayName);
            if (File.Exists(direct))
            {
                return direct;
            }

            var sibling = Path.Combine(dir, "DauChat.Server", "bin", "Debug", "net10.0", "Data", "Logs", todayName);
            if (File.Exists(sibling))
            {
                return sibling;
            }

            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
    }

    private async Task<NetworkPacket?> SendLiveRequestAsync(PacketType type, object? payload = null, int timeoutMs = 1500)
    {
        string host;
        int port;
        lock (_store.SyncRoot)
        {
            host = _store.ConnectedHost;
            port = _store.ConnectedPort;
        }

        if (_liveTcpClient is not { Connected: true } || _liveStream is null)
        {
            await EnsureLiveTcpConnectedAsync(host, port);
        }

        var req = NetworkPacket.Create(type, _liveSessionKey, payload, targetId: "SERVER");
        var tcs = new TaskCompletionSource<NetworkPacket>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingLiveResponses[req.PacketId] = tcs;

        try
        {
            await _liveLock.WaitAsync();
            try
            {
                if (_liveTcpClient is not { Connected: true } || _liveStream is null)
                {
                    return null;
                }
                await req.WriteFramedAsync(_liveStream);
            }
            finally
            {
                _liveLock.Release();
            }

            using var cts = new CancellationTokenSource(timeoutMs);
            await using var reg = cts.Token.Register(() => tcs.TrySetCanceled(cts.Token));
            return await tcs.Task;
        }
        catch
        {
            return null;
        }
        finally
        {
            _pendingLiveResponses.TryRemove(req.PacketId, out _);
        }
    }

    private async Task LiveReceiveLoopAsync(NetworkStream stream, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var pkt = await NetworkPacket.ReadFramedAsync(stream, ct);
                if (pkt is null)
                {
                    break;
                }

                if (!string.IsNullOrEmpty(pkt.CorrelationId) &&
                    _pendingLiveResponses.TryRemove(pkt.CorrelationId, out var tcs))
                {
                    tcs.TrySetResult(pkt);
                }
            }
        }
        catch
        {
            // Socket đóng hoặc hủy token
        }
        finally
        {
            foreach (var key in _pendingLiveResponses.Keys)
            {
                if (_pendingLiveResponses.TryRemove(key, out var pending))
                {
                    pending.TrySetCanceled();
                }
            }
        }
    }

    private async Task LiveHeartbeatLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
                var sender = CurrentUserId ?? $"UI_{Environment.ProcessId}";
                var hb = NetworkPacket.Create(PacketType.Heartbeat, sender, "PING");
                await SendLivePacketAsync(hb);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                break;
            }
        }
    }

    private async Task SendLivePacketAsync(NetworkPacket packet)
    {
        string host;
        int port;
        lock (_store.SyncRoot)
        {
            host = _store.ConnectedHost;
            port = _store.ConnectedPort;
        }

        if (_liveTcpClient is not { Connected: true } || _liveStream is null)
        {
            await EnsureLiveTcpConnectedAsync(host, port);
        }

        await _liveLock.WaitAsync();
        try
        {
            if (_liveTcpClient is { Connected: true } && _liveStream is not null)
            {
                await packet.WriteFramedAsync(_liveStream);
            }
        }
        catch
        {
            CleanupLiveSocketLocked();
        }
        finally
        {
            _liveLock.Release();
        }
    }

    private async Task CloseLiveTcpAsync(string? userId)
    {
        await _liveLock.WaitAsync();
        try
        {
            if (_liveTcpClient is { Connected: true } && _liveStream is not null)
            {
                try
                {
                    var disc = NetworkPacket.Create(
                        PacketType.Disconnect,
                        userId ?? $"UI_{Environment.ProcessId}",
                        new { action = "DISCONNECT", detail = "Client UI ngắt kết nối." });
                    await disc.WriteFramedAsync(_liveStream);
                }
                catch { }
            }
            CleanupLiveSocketLocked();
        }
        finally
        {
            _liveLock.Release();
        }
    }

    private void CleanupLiveSocketLocked()
    {
        try { _liveHeartbeatCts?.Cancel(); } catch { }
        try { _liveHeartbeatCts?.Dispose(); } catch { }
        _liveHeartbeatCts = null;
        try { _liveStream?.Dispose(); } catch { }
        _liveStream = null;
        try { _liveTcpClient?.Dispose(); } catch { }
        _liveTcpClient = null;
    }

    private ServerStatsDto BuildStatsSnapshot() => new()
    {
        IsRunning = _store.IsServerRunning,
        ListenIpAddress = _store.ServerListenIp,
        Port = _store.ServerListenPort,
        StartedAtUtc = _store.ServerStartedAtUtc,
        OnlineClientsCount = _store.ConnectedClients.Count,
        PendingQueueCount = _store.PendingQueueCount,
        TotalPacketsSent = _store.TotalPacketsSent,
        TotalPacketsReceived = _store.TotalPacketsReceived,
        TotalBytesSent = _store.TotalBytesSent,
        TotalBytesReceived = _store.TotalBytesReceived,
        ConnectedClients = _store.ConnectedClients.ToList(),
        RecentLogs = _store.ConnectionLogs.Take(30).ToList()
    };
}
