using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using DauChat.Shared.Models;

namespace DauChat.Client.UI.Services;

/// <summary>
/// Client giao tiếp với HybridRelayHub trên DauChat.Server (cổng 9051):
/// - Kết nối TCP hai chiều bền vững cho phép nhiều laptop (kể cả cùng 1 UserId) nhận SYNC_NOTIFY tức thì.
/// - Phục vụ PEER_FILE_PULL (Tầng 1 Peer-Relay): đọc tệp cục bộ theo SHA-256 bơm Chunk 64KB khi Server gọi dây chuyền.
/// - Tải tệp thiếu theo mô hình Hybrid 2 tầng (Tầng 1 Peer-Relay -> Tầng 2 Server Hot-Cache có TTL).
/// - Đồng bộ Merge trạng thái đa thiết bị kiểu Zalo (không phụ thuộc tệp .zip thủ công).
/// </summary>
internal sealed class LanHybridClient
{
    public const int ChunkSizeBytes = 65536;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    public sealed class FrameHeader
    {
        public string Op { get; set; } = string.Empty;
        public string? ReqId { get; set; }
        public string? RelayReqId { get; set; }
        public string? UserId { get; set; }
        public string? Username { get; set; }
        public string? DeviceId { get; set; }
        public string? MachineName { get; set; }
        public string? OwnerHintUserId { get; set; }
        public string? Sha256 { get; set; }
        public string? FileName { get; set; }
        public long FileSizeBytes { get; set; }
        public int ChunkIndex { get; set; }
        public int TotalChunks { get; set; }
        public bool IsLast { get; set; }
        public bool Ok { get; set; } = true;
        public string? Error { get; set; }
        public string? Tier { get; set; }
        public string? SourceLabel { get; set; }
        public double TtlHoursLeft { get; set; }
        public int MaxLines { get; set; } = 250;
        public long SinceRevision { get; set; }
        public long Revision { get; set; }
        public bool Changed { get; set; }
        public bool Exists { get; set; }
        public string? StateJson { get; set; }
        public List<string>? AvailableSha256s { get; set; }
        public string[]? Lines { get; set; }
        public List<ServerLogEntryDto>? LogEntries { get; set; }
        public string? LogFilePath { get; set; }
        public DateTime ServerTimeUtc { get; set; }
        public HubStatsDto? Stats { get; set; }
    }

    public sealed class ServerLogEntryDto
    {
        public long Seq { get; set; }
        public DateTime TimestampUtc { get; set; }
        public string TimeText { get; set; } = string.Empty;
        public string Severity { get; set; } = "INFO";
        public string Stream { get; set; } = "SystemGc";
        public string Category { get; set; } = string.Empty;
        public string Actor { get; set; } = "SERVER";
        public string IpEndPoint { get; set; } = "local";
        public string Message { get; set; } = string.Empty;
        public string RawLine { get; set; } = string.Empty;
    }

    public sealed class HubStatsDto
    {
        public int ConnectedPeersCount { get; set; }
        public int UniqueOnlineUsersCount { get; set; }
        public int HotCacheFilesCount { get; set; }
        public long HotCacheUsedBytes { get; set; }
        public long HotCacheMaxBytes { get; set; }
        public long PerUserQuotaBytes { get; set; }
        public long MaxSingleFileBytes { get; set; }
        public long UserHotCacheUsedBytes { get; set; }
        public double HotCacheTtlHours { get; set; }
        public long SyncRevision { get; set; }
        public int SyncMessagesCount { get; set; }
        public int SyncFilesCount { get; set; }
    }

    public sealed class LanSyncStateDocument
    {
        public long Revision { get; set; } = 1;
        public DateTime MetadataUpdatedUtc { get; set; } = DateTime.MinValue;
        public List<DemoDataStore.DemoAccountRecord> Accounts { get; set; } = new();
        public List<ClassDto> Classes { get; set; } = new();
        public List<RoomDto> Rooms { get; set; } = new();
        public List<string> DeletedRoomIds { get; set; } = new();
        public List<string> DeletedClassIds { get; set; } = new();
        public Dictionary<string, List<MessageDto>> MessagesByConversation { get; set; } = new();
        public List<string> RecalledMessageIds { get; set; } = new();
        public List<FileManifestDto> LocalFiles { get; set; } = new();
        public Dictionary<string, DateTime> PrefsUpdatedByUser { get; set; } = new();
        public Dictionary<string, Dictionary<string, DateTime>> ClearedBeforeUtc { get; set; } = new();
        public Dictionary<string, List<string>> HiddenFileIdsByUser { get; set; } = new();
        public Dictionary<string, List<string>> HiddenMessageIdsByUser { get; set; } = new();
        public Dictionary<string, List<string>> MutedConversationsByUser { get; set; } = new();
        public Dictionary<string, bool> AutoCleanEnabledByUser { get; set; } = new();
        public Dictionary<string, int> AutoCleanDaysByUser { get; set; } = new();
    }

    private sealed record FrameResult(FrameHeader Header, byte[] Payload);
    private sealed record DownloadChunkSignal(bool Ok, bool IsLast, string? Tier, string? SourceLabel, double TtlHoursLeft, string? Error, byte[] Data);

    private readonly string _deviceId = $"{Environment.MachineName}_{Environment.ProcessId}_{Guid.NewGuid().ToString("N")[..6]}";
    private readonly Func<string, string?> _resolveLocalPathBySha256;
    private readonly Func<List<string>> _getAvailableSha256s;

    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<FrameResult>> _pendingRequests = new();
    private readonly ConcurrentDictionary<string, Channel<DownloadChunkSignal>> _pendingDownloads = new();

    private TcpClient? _client;
    private NetworkStream? _stream;
    private CancellationTokenSource? _loopCts;
    private string _host = "127.0.0.1";
    private int _hubPort = 9051;
    private string? _userId;
    private string? _username;

    public LanHybridClient(
        Func<string, string?> resolveLocalPathBySha256,
        Func<List<string>> getAvailableSha256s)
    {
        _resolveLocalPathBySha256 = resolveLocalPathBySha256;
        _getAvailableSha256s = getAvailableSha256s;
    }

    public bool IsConnected => _client is { Connected: true } && _stream is not null;

    public event Action<long, LanSyncStateDocument>? SyncStateNotifyReceived;

    public async Task<bool> ConnectAsync(string host, int hubPort, string? userId = null, string? username = null)
    {
        await _connectLock.WaitAsync();
        try
        {
            var hostChanged = !string.Equals(_host, host, StringComparison.OrdinalIgnoreCase) || _hubPort != hubPort;
            _host = host;
            _hubPort = hubPort;
            if (!string.IsNullOrWhiteSpace(userId)) _userId = userId;
            if (!string.IsNullOrWhiteSpace(username)) _username = username;

            if (!hostChanged && IsConnected)
            {
                await SendHelloInternalAsync();
                return true;
            }

            CloseSocketLocked();

            var tcp = new TcpClient { NoDelay = true };
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(3500));
            await tcp.ConnectAsync(host, hubPort, cts.Token);
            var stream = tcp.GetStream();

            _client = tcp;
            _stream = stream;
            _loopCts = new CancellationTokenSource();
            var ct = _loopCts.Token;
            _ = Task.Run(() => ReceiveLoopAsync(stream, ct), ct);

            await SendHelloInternalAsync();
            return true;
        }
        catch
        {
            CloseSocketLocked();
            return false;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        await _connectLock.WaitAsync();
        try
        {
            _userId = null;
            _username = null;
            CloseSocketLocked();
        }
        finally
        {
            _connectLock.Release();
        }
        await Task.CompletedTask;
    }

    public Task UpdateIdentityAndFilesAsync(string? userId, string? username)
    {
        _userId = userId;
        _username = username;
        if (!IsConnected)
        {
            return Task.CompletedTask;
        }
        return SendHelloInternalAsync();
    }

    public async Task<(bool Ok, string[] Lines, HubStatsDto? Stats)> GetConsoleLogsAsync(string host, int hubPort, int maxLines = 250)
    {
        var (ok, _, lines, stats) = await GetStructuredConsoleLogsAsync(host, hubPort, maxLines);
        return (ok, lines, stats);
    }

    public async Task<(bool Ok, List<ServerLogEntryDto> Entries, string[] Lines, HubStatsDto? Stats)> GetStructuredConsoleLogsAsync(string host, int hubPort, int maxLines = 400)
    {
        try
        {
            if (!IsConnected || !string.Equals(_host, host, StringComparison.OrdinalIgnoreCase) || _hubPort != hubPort)
            {
                await ConnectAsync(host, hubPort, _userId, _username);
            }

            var resp = await SendRequestAsync(new FrameHeader
            {
                Op = "GET_CONSOLE_LOGS",
                MaxLines = maxLines
            }, timeoutMs: 1800);

            if (resp is not null && (resp.Header.LogEntries is not null || resp.Header.Lines is not null))
            {
                return (
                    true,
                    resp.Header.LogEntries ?? new List<ServerLogEntryDto>(),
                    resp.Header.Lines ?? Array.Empty<string>(),
                    resp.Header.Stats);
            }
        }
        catch
        {
            // Bỏ qua nếu server chưa phản hồi
        }
        return (false, new List<ServerLogEntryDto>(), Array.Empty<string>(), null);
    }

    public async Task<HubStatsDto?> GetHubStatsAsync(string? userId = null)
    {
        if (!IsConnected)
        {
            await ConnectAsync(_host, _hubPort, _userId, _username);
        }
        if (!IsConnected) return null;

        var resp = await SendRequestAsync(new FrameHeader { Op = "GET_HUB_STATUS", UserId = userId ?? _userId }, timeoutMs: 1200);
        return resp?.Header.Stats;
    }

    public async Task<(bool Ok, bool Changed, long Revision, LanSyncStateDocument? State)> PullStateAsync(string userId, long sinceRevision)
    {
        if (!IsConnected)
        {
            await ConnectAsync(_host, _hubPort, userId, _username);
        }
        if (!IsConnected) return (false, false, sinceRevision, null);

        var resp = await SendRequestAsync(new FrameHeader
        {
            Op = "SYNC_PULL",
            UserId = userId,
            SinceRevision = sinceRevision
        }, timeoutMs: 3000);

        if (resp is null) return (false, false, sinceRevision, null);
        var hdr = resp.Header;
        if (!hdr.Changed || string.IsNullOrWhiteSpace(hdr.StateJson))
        {
            return (true, false, hdr.Revision, null);
        }

        var doc = JsonSerializer.Deserialize<LanSyncStateDocument>(hdr.StateJson, JsonOpts);
        return (true, doc is not null, hdr.Revision, doc);
    }

    public async Task<(bool Ok, long NewRevision)> PushStateAsync(string userId, LanSyncStateDocument doc)
    {
        if (!IsConnected)
        {
            await ConnectAsync(_host, _hubPort, userId, _username);
        }
        if (!IsConnected) return (false, 0);

        var json = JsonSerializer.Serialize(doc, JsonOpts);
        var resp = await SendRequestAsync(new FrameHeader
        {
            Op = "SYNC_PUSH",
            UserId = userId,
            DeviceId = _deviceId,
            StateJson = json
        }, timeoutMs: 4000);

        if (resp is null || !resp.Header.Ok)
        {
            return (false, resp?.Header.Revision ?? 0);
        }
        return (true, resp.Header.Revision);
    }

    public async Task<bool> UploadToHotCacheAsync(string localPath, string sha256, string fileName, string userId, CancellationToken ct = default)
    {
        if (!File.Exists(localPath) || string.IsNullOrWhiteSpace(sha256))
        {
            return false;
        }

        if (!IsConnected)
        {
            await ConnectAsync(_host, _hubPort, userId, _username);
        }
        if (!IsConnected) return false;

        try
        {
            var fileLen = new FileInfo(localPath).Length;
            var checkResp = await SendRequestAsync(new FrameHeader
            {
                Op = "CACHE_CHECK",
                Sha256 = sha256,
                FileName = fileName,
                FileSizeBytes = fileLen,
                UserId = userId
            }, timeoutMs: 2000);

            if (checkResp?.Header.Ok == false)
            {
                return false; // Vượt trần Hot-Cache mỗi tệp (ví dụ >100MB) -> chỉ phục vụ Tầng 1 Peer-Relay
            }

            if (checkResp?.Header.Exists == true)
            {
                return true; // Đã có bản đệm cùng SHA-256 trên Server, làm mới TTL xong -> 0 byte gửi lại!
            }

            int totalChunks = Math.Max(1, (int)((fileLen + ChunkSizeBytes - 1) / ChunkSizeBytes));
            var uploadReqId = Guid.NewGuid().ToString("N");
            var tcs = new TaskCompletionSource<FrameResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingRequests[uploadReqId] = tcs;

            try
            {
                await using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSizeBytes);
                var buf = new byte[ChunkSizeBytes];
                int chunkIdx = 0;

                if (fileLen == 0)
                {
                    await SendFrameRawAsync(new FrameHeader
                    {
                        Op = "CACHE_UPLOAD_CHUNK",
                        ReqId = uploadReqId,
                        Sha256 = sha256,
                        FileName = fileName,
                        UserId = userId,
                        FileSizeBytes = 0,
                        ChunkIndex = 0,
                        TotalChunks = 1,
                        IsLast = true
                    }, Array.Empty<byte>(), ct);
                }
                else
                {
                    while (!ct.IsCancellationRequested)
                    {
                        int read = await fs.ReadAsync(buf.AsMemory(0, ChunkSizeBytes), ct);
                        if (read <= 0) break;

                        bool isLast = fs.Position >= fileLen || chunkIdx == totalChunks - 1;
                        var chunkBytes = read == buf.Length ? buf.ToArray() : buf[..read];
                        await SendFrameRawAsync(new FrameHeader
                        {
                            Op = "CACHE_UPLOAD_CHUNK",
                            ReqId = uploadReqId,
                            Sha256 = sha256,
                            FileName = fileName,
                            UserId = userId,
                            FileSizeBytes = fileLen,
                            ChunkIndex = chunkIdx,
                            TotalChunks = totalChunks,
                            IsLast = isLast
                        }, chunkBytes, ct);
                        chunkIdx++;
                    }
                }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
                await using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled(timeoutCts.Token));
                var done = await tcs.Task;
                return done.Header.Ok;
            }
            finally
            {
                _pendingRequests.TryRemove(uploadReqId, out _);
            }
        }
        catch
        {
            return false;
        }
    }

    public async Task<(bool Success, string TierUsed, string SourceLabel, string Message)> DownloadFileHybridAsync(
        string sha256,
        string fileName,
        string destFilePath,
        string? ownerHintUserId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sha256))
        {
            return (false, string.Empty, string.Empty, "Tệp chưa có mã SHA-256 hợp lệ để tải qua mạng LAN.");
        }

        if (!IsConnected)
        {
            await ConnectAsync(_host, _hubPort, _userId, _username);
        }
        if (!IsConnected)
        {
            return (false, string.Empty, string.Empty, $"Chưa kết nối được tới máy chủ Hybrid Hub ({_host}:{_hubPort}).");
        }

        var reqId = Guid.NewGuid().ToString("N");
        var ch = Channel.CreateUnbounded<DownloadChunkSignal>();
        _pendingDownloads[reqId] = ch;
        var partPath = destFilePath + $".{Guid.NewGuid():N}.part";

        try
        {
            var destDir = Path.GetDirectoryName(destFilePath);
            if (!string.IsNullOrEmpty(destDir))
            {
                Directory.CreateDirectory(destDir);
            }

            await SendFrameRawAsync(new FrameHeader
            {
                Op = "FILE_GET",
                ReqId = reqId,
                Sha256 = sha256,
                FileName = fileName,
                OwnerHintUserId = ownerHintUserId
            }, Array.Empty<byte>(), ct);

            string tierUsed = string.Empty;
            string sourceLabel = string.Empty;

            await using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, ChunkSizeBytes))
            {
                while (!ct.IsCancellationRequested)
                {
                    using var chunkTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    chunkTimeout.CancelAfter(TimeSpan.FromSeconds(25));

                    var item = await ch.Reader.ReadAsync(chunkTimeout.Token);
                    if (!item.Ok)
                    {
                        return (false, string.Empty, string.Empty, item.Error ?? "Không thể tải tệp qua mạng LAN.");
                    }

                    if (!string.IsNullOrEmpty(item.Tier)) tierUsed = item.Tier;
                    if (!string.IsNullOrEmpty(item.SourceLabel)) sourceLabel = item.SourceLabel;

                    if (item.Data.Length > 0)
                    {
                        await fs.WriteAsync(item.Data, ct);
                    }

                    if (item.IsLast)
                    {
                        break;
                    }
                }
                await fs.FlushAsync(ct);
            }

            // Kiểm tra SHA-256 sau khi ghép đủ các chunk 64KB
            string computedSha;
            await using (var verifyFs = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var hash = await SHA256.HashDataAsync(verifyFs, ct);
                computedSha = Convert.ToHexStringLower(hash);
            }

            if (!string.Equals(computedSha, sha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(partPath);
                return (false, string.Empty, string.Empty, "Tệp tải về bị sai lệch mã băm SHA-256.");
            }

            File.Move(partPath, destFilePath, overwrite: true);
            _ = SendHelloInternalAsync(); // Cập nhật lại danh sách SHA-256 để máy này cũng thành nguồn Peer-Relay!

            var tierText = tierUsed == "TIER1_PEER_RELAY"
                ? $"Tầng 1 Peer-Relay ({sourceLabel})"
                : $"Tầng 2 Hot-Cache ({sourceLabel})";
            return (true, tierUsed, sourceLabel, $"Đã tải '{fileName}' qua {tierText} và xác thực SHA-256.");
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(partPath);
            return (false, string.Empty, string.Empty, "Quá thời gian tải tệp qua mạng LAN.");
        }
        catch (Exception ex)
        {
            TryDeleteFile(partPath);
            return (false, string.Empty, string.Empty, $"Lỗi tải tệp qua mạng LAN: {ex.Message}");
        }
        finally
        {
            _pendingDownloads.TryRemove(reqId, out _);
        }
    }

    private async Task SendHelloInternalAsync()
    {
        if (!IsConnected) return;
        try
        {
            await SendRequestAsync(new FrameHeader
            {
                Op = "HELLO",
                UserId = _userId,
                Username = _username,
                DeviceId = _deviceId,
                MachineName = Environment.MachineName,
                AvailableSha256s = _getAvailableSha256s()
            }, timeoutMs: 1200);
        }
        catch
        {
            // Bỏ qua lỗi cập nhật HELLO
        }
    }

    private async Task ReceiveLoopAsync(NetworkStream stream, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await ReadFrameAsync(stream, ct);
                if (frame is null)
                {
                    break;
                }

                var (header, payload) = frame.Value;
                switch (header.Op)
                {
                    case "SYNC_NOTIFY":
                        if (!string.IsNullOrWhiteSpace(header.StateJson))
                        {
                            try
                            {
                                var doc = JsonSerializer.Deserialize<LanSyncStateDocument>(header.StateJson, JsonOpts);
                                if (doc is not null)
                                {
                                    SyncStateNotifyReceived?.Invoke(header.Revision, doc);
                                }
                            }
                            catch { }
                        }
                        break;

                    case "PEER_FILE_PULL":
                        _ = Task.Run(() => ServePeerFilePullAsync(header, ct), ct);
                        break;

                    case "FILE_GET_CHUNK":
                        if (!string.IsNullOrEmpty(header.ReqId) && _pendingDownloads.TryGetValue(header.ReqId, out var chOk))
                        {
                            chOk.Writer.TryWrite(new DownloadChunkSignal(true, header.IsLast, header.Tier, header.SourceLabel, header.TtlHoursLeft, null, payload));
                        }
                        break;

                    case "FILE_GET_ERROR":
                        if (!string.IsNullOrEmpty(header.ReqId) && _pendingDownloads.TryGetValue(header.ReqId, out var chErr))
                        {
                            chErr.Writer.TryWrite(new DownloadChunkSignal(false, true, null, null, 0, header.Error, Array.Empty<byte>()));
                        }
                        break;

                    default:
                        if (!string.IsNullOrEmpty(header.ReqId) && _pendingRequests.TryRemove(header.ReqId, out var tcs))
                        {
                            tcs.TrySetResult(new FrameResult(header, payload));
                        }
                        break;
                }
            }
        }
        catch
        {
            // Đóng kết nối
        }
        finally
        {
            foreach (var k in _pendingRequests.Keys.ToList())
            {
                if (_pendingRequests.TryRemove(k, out var tcs)) tcs.TrySetCanceled();
            }
            foreach (var k in _pendingDownloads.Keys.ToList())
            {
                if (_pendingDownloads.TryRemove(k, out var ch))
                {
                    ch.Writer.TryWrite(new DownloadChunkSignal(false, true, null, null, 0, "Mất kết nối kênh Hybrid Sync với Server.", Array.Empty<byte>()));
                }
            }
        }
    }

    private async Task ServePeerFilePullAsync(FrameHeader header, CancellationToken ct)
    {
        var relayId = header.RelayReqId;
        var sha = header.Sha256;
        if (string.IsNullOrWhiteSpace(relayId) || string.IsNullOrWhiteSpace(sha))
        {
            return;
        }

        var localPath = _resolveLocalPathBySha256(sha);
        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
        {
            await SendFrameRawAsync(new FrameHeader
            {
                Op = "PEER_FILE_DATA",
                RelayReqId = relayId,
                Ok = false,
                IsLast = true,
                Error = "Không tìm thấy tệp cục bộ trên máy nguồn."
            }, Array.Empty<byte>(), ct);
            return;
        }

        try
        {
            var fileLen = new FileInfo(localPath).Length;
            int totalChunks = Math.Max(1, (int)((fileLen + ChunkSizeBytes - 1) / ChunkSizeBytes));
            await using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSizeBytes);
            var buf = new byte[ChunkSizeBytes];
            int chunkIdx = 0;

            if (fileLen == 0)
            {
                await SendFrameRawAsync(new FrameHeader
                {
                    Op = "PEER_FILE_DATA",
                    RelayReqId = relayId,
                    Ok = true,
                    ChunkIndex = 0,
                    TotalChunks = 1,
                    IsLast = true
                }, Array.Empty<byte>(), ct);
                return;
            }

            while (!ct.IsCancellationRequested)
            {
                int read = await fs.ReadAsync(buf.AsMemory(0, ChunkSizeBytes), ct);
                if (read <= 0) break;

                bool isLast = fs.Position >= fileLen || chunkIdx == totalChunks - 1;
                var chunkData = read == buf.Length ? buf.ToArray() : buf[..read];
                await SendFrameRawAsync(new FrameHeader
                {
                    Op = "PEER_FILE_DATA",
                    RelayReqId = relayId,
                    Ok = true,
                    ChunkIndex = chunkIdx,
                    TotalChunks = totalChunks,
                    IsLast = isLast
                }, chunkData, ct);
                chunkIdx++;
            }
        }
        catch (Exception ex)
        {
            try
            {
                await SendFrameRawAsync(new FrameHeader
                {
                    Op = "PEER_FILE_DATA",
                    RelayReqId = relayId,
                    Ok = false,
                    IsLast = true,
                    Error = ex.Message
                }, Array.Empty<byte>(), ct);
            }
            catch { }
        }
    }

    private async Task<FrameResult?> SendRequestAsync(FrameHeader header, int timeoutMs = 2000)
    {
        header.ReqId ??= Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<FrameResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[header.ReqId] = tcs;

        try
        {
            await SendFrameRawAsync(header, Array.Empty<byte>(), CancellationToken.None);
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
            _pendingRequests.TryRemove(header.ReqId, out _);
        }
    }

    private async Task SendFrameRawAsync(FrameHeader header, byte[] payload, CancellationToken ct)
    {
        var stream = _stream;
        if (_client is not { Connected: true } || stream is null)
        {
            throw new IOException("Hybrid client not connected.");
        }

        var hdrBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(header, JsonOpts));
        var hdrPrefix = new byte[4];
        var payPrefix = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(hdrPrefix, hdrBytes.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(payPrefix, payload.Length);

        await _sendLock.WaitAsync(ct);
        try
        {
            if (_client is not { Connected: true } || _stream is null)
            {
                throw new IOException("Hybrid client closed.");
            }
            await _stream.WriteAsync(hdrPrefix, ct);
            await _stream.WriteAsync(hdrBytes, ct);
            await _stream.WriteAsync(payPrefix, ct);
            if (payload.Length > 0)
            {
                await _stream.WriteAsync(payload, ct);
            }
            await _stream.FlushAsync(ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private void CloseSocketLocked()
    {
        try { _loopCts?.Cancel(); } catch { }
        try { _loopCts?.Dispose(); } catch { }
        _loopCts = null;
        try { _stream?.Dispose(); } catch { }
        _stream = null;
        try { _client?.Dispose(); } catch { }
        _client = null;
    }

    private static async Task<(FrameHeader Header, byte[] Payload)?> ReadFrameAsync(NetworkStream stream, CancellationToken ct)
    {
        var hdrLenBuf = await ReadExactAsync(stream, 4, ct);
        if (hdrLenBuf is null) return null;

        int hdrLen = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(hdrLenBuf);
        if (hdrLen <= 0 || hdrLen > 32 * 1024 * 1024) return null;

        var hdrBytes = await ReadExactAsync(stream, hdrLen, ct);
        if (hdrBytes is null) return null;

        var header = JsonSerializer.Deserialize<FrameHeader>(hdrBytes, JsonOpts);
        if (header is null) return null;

        var payLenBuf = await ReadExactAsync(stream, 4, ct);
        if (payLenBuf is null) return null;

        int payLen = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(payLenBuf);
        if (payLen < 0 || payLen > 16 * 1024 * 1024) return null;

        byte[] payload = Array.Empty<byte>();
        if (payLen > 0)
        {
            var readPayload = await ReadExactAsync(stream, payLen, ct);
            if (readPayload is null) return null;
            payload = readPayload;
        }

        return (header, payload);
    }

    private static async Task<byte[]?> ReadExactAsync(NetworkStream stream, int count, CancellationToken ct)
    {
        var buf = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int n = await stream.ReadAsync(buf.AsMemory(offset, count - offset), ct);
            if (n <= 0) return null;
            offset += n;
        }
        return buf;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
