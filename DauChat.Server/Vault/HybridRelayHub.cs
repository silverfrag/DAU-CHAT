using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using DauChat.Shared.Enums;
using DauChat.Shared.Models;

namespace DauChat.Server.Vault;

/// <summary>
/// Trung tâm đồng bộ đa thiết bị (Zalo-Style Merge) & truyền tệp Hybrid 2 tầng trên cổng 9051:
/// - Tầng 1 (Peer-Relay RAM-to-RAM): Khi máy gửi hoặc thiết bị khác của người dùng đang Online giữ tệp,
///   Server điều phối bơm luồng Chunk 64KB dây chuyền qua RAM tới thiết bị đang yêu cầu.
/// - Tầng 2 (Transient Hot-Cache CAS theo SHA-256 có TTL & Quota): Khi máy nguồn đã Offline,
///   Server cấp bản đệm tạm theo SHA-256; tự động dọn khi hết TTL hoặc vượt ngưỡng Quota LRU.
/// </summary>
public sealed class HybridRelayHub
{
    public const int ChunkSizeBytes = 65536; // 64 KB
    private static readonly TimeSpan DefaultHotCacheTtl = TimeSpan.FromDays(7); // 7 ngày (168h)
    private const long DefaultMaxSingleFileHotCacheBytes = 100L * 1024 * 1024; // 100 MB / tệp
    private const long DefaultPerUserHotCacheQuotaBytes = 300L * 1024 * 1024;  // 300 MB / tài khoản
    private const long DefaultHotCacheQuotaBytes = 2L * 1024 * 1024 * 1024;    // 2 GB toàn Server

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private sealed class FrameHeader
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
        public string Severity { get; set; } = "INFO";       // INFO | WARN | ERROR
        public string Stream { get; set; } = "SystemGc";       // SecurityAudit | RelayHybrid | HealthTelemetry | SystemGc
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

    public sealed class HotCacheMetaDto
    {
        public string Sha256 { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public long FileSizeBytes { get; set; }
        public string UploaderUserId { get; set; } = string.Empty;
        public DateTime CreatedUtc { get; set; }
        public DateTime LastAccessedUtc { get; set; }
        public DateTime ExpiresAtUtc { get; set; }
    }

    public sealed class LanSyncStateDocument
    {
        public long Revision { get; set; } = 1;
        public DateTime MetadataUpdatedUtc { get; set; } = DateTime.MinValue;
        public List<LanSyncAccountRecord> Accounts { get; set; } = new();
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

    public sealed class LanSyncAccountRecord
    {
        public UserDto User { get; set; } = new();
        public string Password { get; set; } = "123456";
        public string AvatarBgHex { get; set; } = "#E2E8F0";
        public string AvatarFgHex { get; set; } = "#334155";
        public bool MustChangePassword { get; set; }
    }

    private sealed class ConnectedPeer : IDisposable
    {
        public string PeerId { get; } = Guid.NewGuid().ToString("N");
        public TcpClient Client { get; }
        public NetworkStream Stream { get; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public string RemoteIp { get; }
        public string? UserId { get; set; }
        public string? Username { get; set; }
        public string DeviceId { get; set; } = string.Empty;
        public string MachineName { get; set; } = string.Empty;
        public object FilesLock { get; } = new();
        public HashSet<string> AvailableSha256s { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public ConnectedPeer(TcpClient client)
        {
            Client = client;
            Stream = client.GetStream();
            RemoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "Unknown";
        }

        public bool HasSha256(string sha256)
        {
            lock (FilesLock)
            {
                return AvailableSha256s.Contains(sha256);
            }
        }

        public void SetAvailableSha256s(IEnumerable<string>? hashes)
        {
            lock (FilesLock)
            {
                AvailableSha256s = hashes is null
                    ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(hashes.Where(h => !string.IsNullOrWhiteSpace(h)), StringComparer.OrdinalIgnoreCase);
            }
        }

        public void Dispose()
        {
            try { Stream.Dispose(); } catch { }
            try { Client.Dispose(); } catch { }
            try { SendLock.Dispose(); } catch { }
        }
    }

    private sealed record PeerChunkSignal(bool Ok, int ChunkIndex, int TotalChunks, bool IsLast, byte[] Data, string? Error);

    private readonly string _hotCacheRoot;
    private readonly string _syncStatePath;
    private readonly TimeSpan _hotCacheTtl;
    private readonly long _maxHotCacheQuotaBytes;
    private readonly long _maxPerUserHotCacheQuotaBytes;
    private readonly long _maxSingleFileHotCacheBytes;
    private readonly Func<int, string[]> _getConsoleLogs;
    private readonly Func<int, List<ServerLogEntryDto>>? _getStructuredLogs;
    private readonly string _consoleLogFilePath;
    private readonly Action<string, string> _writeServerLog;

    private readonly ConcurrentDictionary<string, ConnectedPeer> _peers = new();
    private readonly ConcurrentDictionary<string, Channel<PeerChunkSignal>> _pendingPeerStreams = new();
    private readonly ConcurrentDictionary<string, (FileStream Stream, string PartPath, string Sha256, string FileName, string UserId)> _uploadParts = new();

    private readonly object _syncLock = new();
    private readonly object _hotCacheLock = new();
    private LanSyncStateDocument _syncState = new();
    private bool _hasAuthoritativeState;

    public HybridRelayHub(
        Func<int, string[]> getConsoleLogs,
        string consoleLogFilePath,
        Action<string, string> writeServerLog,
        string? serverDataRoot = null,
        TimeSpan? hotCacheTtl = null,
        long maxHotCacheQuotaBytes = DefaultHotCacheQuotaBytes,
        long maxPerUserHotCacheQuotaBytes = DefaultPerUserHotCacheQuotaBytes,
        long maxSingleFileHotCacheBytes = DefaultMaxSingleFileHotCacheBytes,
        Func<int, List<ServerLogEntryDto>>? getStructuredLogs = null)
    {
        _getConsoleLogs = getConsoleLogs;
        _getStructuredLogs = getStructuredLogs;
        _consoleLogFilePath = consoleLogFilePath;
        _writeServerLog = writeServerLog;
        _hotCacheTtl = hotCacheTtl ?? DefaultHotCacheTtl;
        _maxHotCacheQuotaBytes = maxHotCacheQuotaBytes;
        _maxPerUserHotCacheQuotaBytes = maxPerUserHotCacheQuotaBytes;
        _maxSingleFileHotCacheBytes = maxSingleFileHotCacheBytes;

        var dataRoot = serverDataRoot ?? Path.Combine(AppContext.BaseDirectory, "ServerData");
        _hotCacheRoot = Path.Combine(dataRoot, "HotCache");
        var syncDir = Path.Combine(dataRoot, "LanSync");
        Directory.CreateDirectory(_hotCacheRoot);
        Directory.CreateDirectory(syncDir);
        _syncStatePath = Path.Combine(syncDir, "lan_sync_state.json");

        LoadSyncStateFromDisk();
        CleanupHotCacheLocked();
    }

    public async Task RunAsync(int port, CancellationToken ct = default)
    {
        var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        _writeServerLog(
            "HYBRID_HUB",
            $"Kênh Hybrid Sync (Multi-Device + Peer-Relay + Hot-Cache TTL {(int)_hotCacheTtl.TotalDays} ngày | {FormatBytes(_maxSingleFileHotCacheBytes)}/tệp | {FormatBytes(_maxPerUserHotCacheQuotaBytes)}/user | {FormatBytes(_maxHotCacheQuotaBytes)} Server) đang mở tại cổng {port}.");

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(5), ct);
                    lock (_hotCacheLock)
                    {
                        CleanupHotCacheLocked();
                    }
                }
                catch (OperationCanceledException) { break; }
                catch { }
            }
        }, ct);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var tcpClient = await listener.AcceptTcpClientAsync(ct);
                tcpClient.NoDelay = true;
                var peer = new ConnectedPeer(tcpClient);
                _peers[peer.PeerId] = peer;
                _ = Task.Run(() => HandlePeerLoopAsync(peer, ct), ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Dừng bình thường
        }
        finally
        {
            listener.Stop();
        }
    }

    private async Task HandlePeerLoopAsync(ConnectedPeer peer, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && peer.Client.Connected)
            {
                var frame = await ReadFrameAsync(peer.Stream, ct);
                if (frame is null)
                {
                    break;
                }

                var (header, payload) = frame.Value;
                switch (header.Op)
                {
                    case "GET_CONSOLE_LOGS":
                        await HandleGetConsoleLogsAsync(peer, header, ct);
                        break;

                    case "GET_HUB_STATUS":
                        await SendFrameAsync(peer, new FrameHeader
                        {
                            Op = "HUB_STATUS_RESP",
                            ReqId = header.ReqId,
                            Ok = true,
                            Revision = GetCurrentRevision(),
                            Stats = BuildHubStats(header.UserId ?? peer.UserId)
                        }, Array.Empty<byte>(), ct);
                        break;

                    case "HELLO":
                        await HandleHelloAsync(peer, header, ct);
                        break;

                    case "SYNC_PULL":
                        await HandleSyncPullAsync(peer, header, ct);
                        break;

                    case "SYNC_PUSH":
                        await HandleSyncPushAsync(peer, header, ct);
                        break;

                    case "CACHE_CHECK":
                        await HandleCacheCheckAsync(peer, header, ct);
                        break;

                    case "CACHE_UPLOAD_CHUNK":
                        await HandleCacheUploadChunkAsync(peer, header, payload, ct);
                        break;

                    case "FILE_GET":
                        _ = Task.Run(() => ServeFileGetHybridAsync(peer, header, ct), ct);
                        break;

                    case "PEER_FILE_DATA":
                        HandleIncomingPeerFileData(header, payload);
                        break;
                }
            }
        }
        catch
        {
            // Ngắt kết nối bình thường
        }
        finally
        {
            _peers.TryRemove(peer.PeerId, out _);
            CleanupPartialUploadsForPeer(peer.PeerId);
            if (!string.IsNullOrWhiteSpace(peer.UserId))
            {
                _writeServerLog("HUB_PEER_OFF", $"Thiết bị {peer.MachineName} ({peer.UserId}) rời kênh Hybrid Sync.");
            }
            peer.Dispose();
        }
    }

    private async Task HandleGetConsoleLogsAsync(ConnectedPeer peer, FrameHeader header, CancellationToken ct)
    {
        int maxLines = header.MaxLines > 0 ? Math.Min(header.MaxLines, 800) : 400;
        var resp = new FrameHeader
        {
            Op = "CONSOLE_LOGS_RESP",
            ReqId = header.ReqId,
            Lines = _getConsoleLogs(Math.Min(maxLines, 250)),
            LogEntries = _getStructuredLogs?.Invoke(maxLines),
            LogFilePath = _consoleLogFilePath,
            ServerTimeUtc = DateTime.UtcNow,
            Stats = BuildHubStats(header.UserId ?? peer.UserId)
        };
        await SendFrameAsync(peer, resp, Array.Empty<byte>(), ct);
    }

    private async Task HandleHelloAsync(ConnectedPeer peer, FrameHeader header, CancellationToken ct)
    {
        var previousUserId = peer.UserId;
        peer.UserId = string.IsNullOrWhiteSpace(header.UserId) ? null : header.UserId.Trim();
        peer.Username = header.Username;
        peer.DeviceId = header.DeviceId ?? peer.PeerId;
        peer.MachineName = string.IsNullOrWhiteSpace(header.MachineName) ? peer.RemoteIp : header.MachineName;
        if (header.AvailableSha256s is not null)
        {
            peer.SetAvailableSha256s(header.AvailableSha256s);
        }

        if (!string.IsNullOrWhiteSpace(peer.UserId) && !string.Equals(previousUserId, peer.UserId, StringComparison.Ordinal))
        {
            var sameUserDevices = _peers.Values.Count(p => p.UserId == peer.UserId);
            _writeServerLog(
                "HUB_PEER_ON",
                $"User={peer.UserId} | Thiết bị={peer.MachineName} ({peer.RemoteIp}) | Tổng thiết bị cùng tài khoản={sameUserDevices} | Tệp sẵn sàng Peer-Relay={peer.AvailableSha256s.Count}");
        }

        var ack = new FrameHeader
        {
            Op = "HELLO_ACK",
            ReqId = header.ReqId,
            Revision = GetCurrentRevision(),
            TtlHoursLeft = _hotCacheTtl.TotalHours
        };
        await SendFrameAsync(peer, ack, Array.Empty<byte>(), ct);
    }

    private async Task HandleSyncPullAsync(ConnectedPeer peer, FrameHeader header, CancellationToken ct)
    {
        string? stateJson = null;
        long rev;
        bool changed;

        lock (_syncLock)
        {
            rev = _syncState.Revision;
            if (!_hasAuthoritativeState || header.SinceRevision >= rev)
            {
                changed = false;
            }
            else
            {
                changed = true;
                stateJson = JsonSerializer.Serialize(_syncState, JsonOpts);
            }
        }

        if (changed && !string.IsNullOrWhiteSpace(header.UserId))
        {
            _writeServerLog("ZALO_SYNC", $"SYNC_PULL -> User={header.UserId}@{peer.MachineName} (rev={rev})");
        }

        await SendFrameAsync(peer, new FrameHeader
        {
            Op = "SYNC_STATE",
            ReqId = header.ReqId,
            Revision = rev,
            Changed = changed,
            StateJson = stateJson
        }, Array.Empty<byte>(), ct);
    }

    private async Task HandleSyncPushAsync(ConnectedPeer peer, FrameHeader header, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(header.StateJson))
        {
            await SendFrameAsync(peer, new FrameHeader
            {
                Op = "SYNC_PUSH_ACK",
                ReqId = header.ReqId,
                Ok = false,
                Revision = GetCurrentRevision()
            }, Array.Empty<byte>(), ct);
            return;
        }

        LanSyncStateDocument? incoming;
        try
        {
            incoming = JsonSerializer.Deserialize<LanSyncStateDocument>(header.StateJson, JsonOpts);
        }
        catch
        {
            incoming = null;
        }

        if (incoming is null)
        {
            await SendFrameAsync(peer, new FrameHeader
            {
                Op = "SYNC_PUSH_ACK",
                ReqId = header.ReqId,
                Ok = false,
                Revision = GetCurrentRevision()
            }, Array.Empty<byte>(), ct);
            return;
        }

        long newRevision;
        string mergedJson;
        int addedMsgs;
        int addedFiles;
        bool metaUpdated;

        lock (_syncLock)
        {
            var prevMeta = _syncState.MetadataUpdatedUtc;
            (addedMsgs, addedFiles) = MergeSyncStateLocked(incoming);
            metaUpdated = _syncState.MetadataUpdatedUtc > prevMeta;
            newRevision = _syncState.Revision;
            mergedJson = JsonSerializer.Serialize(_syncState, JsonOpts);
            SaveSyncStateToDiskLocked();
        }

        if (addedMsgs > 0 || addedFiles > 0)
        {
            _writeServerLog(
                "ZALO_SYNC",
                $"Merge từ {peer.UserId ?? "client"}@{peer.MachineName}: +{addedMsgs} tin nhắn, +{addedFiles} tệp (rev={newRevision})");
        }
        if (metaUpdated)
        {
            _writeServerLog(
                "AUDIT_METADATA_SYNC",
                $"Cập nhật Tài khoản/Lớp/Phòng từ {peer.UserId ?? "client"}@{peer.MachineName} ({incoming.Accounts.Count} users, {incoming.Classes.Count} lớp, {incoming.Rooms.Count} phòng, rev={newRevision})");
        }

        await SendFrameAsync(peer, new FrameHeader
        {
            Op = "SYNC_PUSH_ACK",
            ReqId = header.ReqId,
            Ok = true,
            Revision = newRevision
        }, Array.Empty<byte>(), ct);

        // Phát ngay trạng thái đã Merge tới tất cả thiết bị khác đang online (bao gồm các máy cùng tài khoản!)
        var notifyFrame = new FrameHeader
        {
            Op = "SYNC_NOTIFY",
            Revision = newRevision,
            StateJson = mergedJson
        };

        var otherPeers = _peers.Values.Where(p => p.PeerId != peer.PeerId && p.Client.Connected).ToList();
        foreach (var other in otherPeers)
        {
            _ = SendFrameAsync(other, notifyFrame, Array.Empty<byte>(), CancellationToken.None);
        }
    }

    private async Task HandleCacheCheckAsync(ConnectedPeer peer, FrameHeader header, CancellationToken ct)
    {
        if (header.FileSizeBytes > _maxSingleFileHotCacheBytes)
        {
            _writeServerLog(
                "HOTCACHE_SKIP",
                $"Tệp '{header.FileName}' ({FormatBytes(header.FileSizeBytes)}) vượt trần {FormatBytes(_maxSingleFileHotCacheBytes)}/tệp -> Chỉ truyền Tầng 1 Peer-Relay.");
            await SendFrameAsync(peer, new FrameHeader
            {
                Op = "CACHE_CHECK_RESP",
                ReqId = header.ReqId,
                Ok = false,
                Exists = false,
                Error = $"Tệp vượt giới hạn đệm Hot-Cache ({FormatBytes(_maxSingleFileHotCacheBytes)}/tệp) — chỉ truyền Tầng 1 Peer-Relay khi máy nguồn Online."
            }, Array.Empty<byte>(), ct);
            return;
        }

        var sha = (header.Sha256 ?? string.Empty).Trim().ToLowerInvariant();
        bool exists = false;
        double ttlHours = 0;

        if (!string.IsNullOrEmpty(sha))
        {
            lock (_hotCacheLock)
            {
                CleanupHotCacheLocked();
                var blobPath = Path.Combine(_hotCacheRoot, $"{sha}.blob");
                var metaPath = Path.Combine(_hotCacheRoot, $"{sha}.meta.json");
                if (File.Exists(blobPath) && File.Exists(metaPath))
                {
                    try
                    {
                        var meta = JsonSerializer.Deserialize<HotCacheMetaDto>(File.ReadAllText(metaPath), JsonOpts);
                        if (meta is not null && meta.ExpiresAtUtc > DateTime.UtcNow)
                        {
                            meta.LastAccessedUtc = DateTime.UtcNow;
                            meta.ExpiresAtUtc = DateTime.UtcNow + _hotCacheTtl;
                            File.WriteAllText(metaPath, JsonSerializer.Serialize(meta, JsonOpts));
                            exists = true;
                            ttlHours = (meta.ExpiresAtUtc - DateTime.UtcNow).TotalHours;
                        }
                    }
                    catch
                    {
                        exists = false;
                    }
                }
            }
        }

        await SendFrameAsync(peer, new FrameHeader
        {
            Op = "CACHE_CHECK_RESP",
            ReqId = header.ReqId,
            Ok = true,
            Exists = exists,
            TtlHoursLeft = ttlHours
        }, Array.Empty<byte>(), ct);
    }

    private async Task HandleCacheUploadChunkAsync(ConnectedPeer peer, FrameHeader header, byte[] payload, CancellationToken ct)
    {
        var sha = (header.Sha256 ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(sha))
        {
            await SendFrameAsync(peer, new FrameHeader { Op = "CACHE_UPLOAD_RESP", ReqId = header.ReqId, Ok = false, Error = "Thiếu SHA-256." }, Array.Empty<byte>(), ct);
            return;
        }

        if (header.FileSizeBytes > _maxSingleFileHotCacheBytes)
        {
            await SendFrameAsync(peer, new FrameHeader
            {
                Op = "CACHE_UPLOAD_RESP",
                ReqId = header.ReqId,
                Ok = false,
                Error = $"Tệp vượt giới hạn đệm Hot-Cache ({FormatBytes(_maxSingleFileHotCacheBytes)}/tệp)."
            }, Array.Empty<byte>(), ct);
            return;
        }

        var uploadKey = $"{peer.PeerId}::{sha}";
        try
        {
            var entry = _uploadParts.GetOrAdd(uploadKey, _ =>
            {
                var partPath = Path.Combine(_hotCacheRoot, $"{sha}.{Guid.NewGuid():N}.part");
                var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, ChunkSizeBytes);
                return (fs, partPath, sha, header.FileName ?? sha, header.UserId ?? peer.UserId ?? "unknown");
            });

            if (payload.Length > 0)
            {
                if (entry.Stream.Length + payload.Length > _maxSingleFileHotCacheBytes)
                {
                    if (_uploadParts.TryRemove(uploadKey, out var oversized))
                    {
                        try { await oversized.Stream.DisposeAsync(); } catch { }
                        TryDeleteFile(oversized.PartPath);
                    }
                    await SendFrameAsync(peer, new FrameHeader
                    {
                        Op = "CACHE_UPLOAD_RESP",
                        ReqId = header.ReqId,
                        Ok = false,
                        Error = $"Tệp vượt quá giới hạn đệm {FormatBytes(_maxSingleFileHotCacheBytes)}."
                    }, Array.Empty<byte>(), ct);
                    return;
                }
                await entry.Stream.WriteAsync(payload, ct);
            }

            if (!header.IsLast)
            {
                return;
            }

            await entry.Stream.FlushAsync(ct);
            await entry.Stream.DisposeAsync();
            _uploadParts.TryRemove(uploadKey, out _);

            string computedSha;
            await using (var verifyFs = new FileStream(entry.PartPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var hash = await SHA256.HashDataAsync(verifyFs, ct);
                computedSha = Convert.ToHexStringLower(hash);
            }

            if (!string.Equals(computedSha, sha, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(entry.PartPath);
                await SendFrameAsync(peer, new FrameHeader { Op = "CACHE_UPLOAD_RESP", ReqId = header.ReqId, Ok = false, Error = "SHA-256 không khớp sau khi nhận các chunk." }, Array.Empty<byte>(), ct);
                return;
            }

            var finalBlob = Path.Combine(_hotCacheRoot, $"{sha}.blob");
            var finalMeta = Path.Combine(_hotCacheRoot, $"{sha}.meta.json");
            long sizeBytes;

            lock (_hotCacheLock)
            {
                File.Move(entry.PartPath, finalBlob, overwrite: true);
                sizeBytes = new FileInfo(finalBlob).Length;
                var now = DateTime.UtcNow;
                var meta = new HotCacheMetaDto
                {
                    Sha256 = sha,
                    FileName = entry.FileName,
                    FileSizeBytes = sizeBytes,
                    UploaderUserId = entry.UserId,
                    CreatedUtc = now,
                    LastAccessedUtc = now,
                    ExpiresAtUtc = now + _hotCacheTtl
                };
                File.WriteAllText(finalMeta, JsonSerializer.Serialize(meta, JsonOpts));
                CleanupHotCacheLocked();
            }

            _writeServerLog(
                "HYBRID_HOTCACHE",
                $"Đệm tạm Tầng 2 (TTL={(int)_hotCacheTtl.TotalHours}h): {entry.FileName} ({FormatBytes(sizeBytes)}, SHA256={sha[..Math.Min(8, sha.Length)]}...)");

            await SendFrameAsync(peer, new FrameHeader
            {
                Op = "CACHE_UPLOAD_RESP",
                ReqId = header.ReqId,
                Ok = true,
                Sha256 = sha,
                TtlHoursLeft = _hotCacheTtl.TotalHours
            }, Array.Empty<byte>(), ct);
        }
        catch (Exception ex)
        {
            if (_uploadParts.TryRemove(uploadKey, out var failed))
            {
                try { await failed.Stream.DisposeAsync(); } catch { }
                TryDeleteFile(failed.PartPath);
            }
            await SendFrameAsync(peer, new FrameHeader { Op = "CACHE_UPLOAD_RESP", ReqId = header.ReqId, Ok = false, Error = ex.Message }, Array.Empty<byte>(), ct);
        }
    }

    private async Task ServeFileGetHybridAsync(ConnectedPeer requester, FrameHeader header, CancellationToken ct)
    {
        var sha = (header.Sha256 ?? string.Empty).Trim().ToLowerInvariant();
        var fileName = string.IsNullOrWhiteSpace(header.FileName) ? "file.bin" : header.FileName;
        if (string.IsNullOrEmpty(sha))
        {
            await SendFrameAsync(requester, new FrameHeader
            {
                Op = "FILE_GET_ERROR",
                ReqId = header.ReqId,
                Error = "Thiếu mã băm SHA-256 để định danh tệp trên mạng LAN."
            }, Array.Empty<byte>(), ct);
            return;
        }

        // === TẦNG 1: GỌI DÂY CHUYỀN TỪ MÁY NGUỒN ĐANG ONLINE (PEER-RELAY RAM-TO-RAM) ===
        var candidatePeers = _peers.Values
            .Where(p => p.PeerId != requester.PeerId && p.Client.Connected && p.HasSha256(sha))
            .OrderByDescending(p => !string.IsNullOrEmpty(requester.UserId) && p.UserId == requester.UserId) // Ưu tiên máy khác của chính mình (Zalo PC <-> Laptop)
            .ThenByDescending(p => !string.IsNullOrEmpty(header.OwnerHintUserId) && p.UserId == header.OwnerHintUserId)
            .ToList();

        foreach (var sourcePeer in candidatePeers)
        {
            if (await TryRelayFromPeerAsync(requester, sourcePeer, header.ReqId!, sha, fileName, ct))
            {
                return;
            }
        }

        // === TẦNG 2: FALLBACK SERVER HOT-CACHE (KHI CÁC MÁY NGUỒN ĐÃ OFFLINE) ===
        var blobPath = Path.Combine(_hotCacheRoot, $"{sha}.blob");
        var metaPath = Path.Combine(_hotCacheRoot, $"{sha}.meta.json");
        double ttlHoursLeft = 0;
        long totalSize = 0;

        lock (_hotCacheLock)
        {
            CleanupHotCacheLocked();
            if (!File.Exists(blobPath) || !File.Exists(metaPath))
            {
                _writeServerLog("HYBRID_MISS", $"Không tìm thấy tệp {fileName} (SHA256={sha[..Math.Min(8, sha.Length)]}) trên Peer Online lẫn Hot-Cache (đã hết hạn TTL hoặc chưa đẩy lên).");
                _ = SendFrameAsync(requester, new FrameHeader
                {
                    Op = "FILE_GET_ERROR",
                    ReqId = header.ReqId,
                    Error = "Tệp đã hết hạn trên bộ nhớ đệm Server và hiện không có thiết bị nguồn nào trực tuyến."
                }, Array.Empty<byte>(), ct);
                return;
            }

            try
            {
                var meta = JsonSerializer.Deserialize<HotCacheMetaDto>(File.ReadAllText(metaPath), JsonOpts);
                if (meta is not null)
                {
                    meta.LastAccessedUtc = DateTime.UtcNow;
                    ttlHoursLeft = Math.Max(0.1, (meta.ExpiresAtUtc - DateTime.UtcNow).TotalHours);
                    File.WriteAllText(metaPath, JsonSerializer.Serialize(meta, JsonOpts));
                }
                totalSize = new FileInfo(blobPath).Length;
            }
            catch
            {
                totalSize = new FileInfo(blobPath).Length;
            }
        }

        _writeServerLog(
            "HYBRID_T2",
            $"Hot-Cache Fallback -> {requester.UserId ?? "client"}@{requester.MachineName}: {fileName} ({FormatBytes(totalSize)}, còn TTL {ttlHoursLeft:0.0}h)");

        try
        {
            await using var fs = new FileStream(blobPath, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSizeBytes);
            var totalChunks = Math.Max(1, (int)((totalSize + ChunkSizeBytes - 1) / ChunkSizeBytes));
            var buffer = new byte[ChunkSizeBytes];
            int chunkIndex = 0;

            if (totalSize == 0)
            {
                await SendFrameAsync(requester, new FrameHeader
                {
                    Op = "FILE_GET_CHUNK",
                    ReqId = header.ReqId,
                    Sha256 = sha,
                    FileName = fileName,
                    FileSizeBytes = 0,
                    ChunkIndex = 0,
                    TotalChunks = 1,
                    IsLast = true,
                    Tier = "TIER2_HOTCACHE",
                    SourceLabel = $"Server Hot-Cache (TTL còn {ttlHoursLeft:0.0}h)",
                    TtlHoursLeft = ttlHoursLeft
                }, Array.Empty<byte>(), ct);
                return;
            }

            while (chunkIndex < totalChunks && !ct.IsCancellationRequested)
            {
                int read = await fs.ReadAsync(buffer.AsMemory(0, ChunkSizeBytes), ct);
                if (read <= 0)
                {
                    break;
                }

                var isLast = (chunkIndex == totalChunks - 1) || fs.Position >= totalSize;
                var chunkData = read == buffer.Length ? buffer.ToArray() : buffer[..read];
                await SendFrameAsync(requester, new FrameHeader
                {
                    Op = "FILE_GET_CHUNK",
                    ReqId = header.ReqId,
                    Sha256 = sha,
                    FileName = fileName,
                    FileSizeBytes = totalSize,
                    ChunkIndex = chunkIndex,
                    TotalChunks = totalChunks,
                    IsLast = isLast,
                    Tier = "TIER2_HOTCACHE",
                    SourceLabel = $"Server Hot-Cache (TTL còn {ttlHoursLeft:0.0}h)",
                    TtlHoursLeft = ttlHoursLeft
                }, chunkData, ct);
                chunkIndex++;
            }
        }
        catch (Exception ex)
        {
            await SendFrameAsync(requester, new FrameHeader
            {
                Op = "FILE_GET_ERROR",
                ReqId = header.ReqId,
                Error = $"Lỗi đọc Server Hot-Cache: {ex.Message}"
            }, Array.Empty<byte>(), ct);
        }
    }

    private async Task<bool> TryRelayFromPeerAsync(
        ConnectedPeer requester,
        ConnectedPeer sourcePeer,
        string reqId,
        string sha256,
        string fileName,
        CancellationToken ct)
    {
        var relayReqId = Guid.NewGuid().ToString("N");
        var channel = Channel.CreateUnbounded<PeerChunkSignal>();
        _pendingPeerStreams[relayReqId] = channel;

        try
        {
            await SendFrameAsync(sourcePeer, new FrameHeader
            {
                Op = "PEER_FILE_PULL",
                RelayReqId = relayReqId,
                Sha256 = sha256,
                FileName = fileName
            }, Array.Empty<byte>(), ct);

            long relayedBytes = 0;
            bool loggedStart = false;
            var sourceLabel = $"{sourcePeer.UserId ?? "peer"}@{sourcePeer.MachineName}";

            while (!ct.IsCancellationRequested)
            {
                using var chunkTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                chunkTimeoutCts.CancelAfter(TimeSpan.FromSeconds(12));

                PeerChunkSignal sig;
                try
                {
                    sig = await channel.Reader.ReadAsync(chunkTimeoutCts.Token);
                }
                catch
                {
                    return false; // Peer quá thời gian hoặc rớt mạng -> rơi sang Tier 2 Hot-Cache
                }

                if (!sig.Ok)
                {
                    return false;
                }

                if (!loggedStart)
                {
                    loggedStart = true;
                    _writeServerLog(
                        "HYBRID_T1",
                        $"Peer-Relay RAM-to-RAM: Gọi '{fileName}' từ {sourceLabel} -> {requester.UserId ?? "client"}@{requester.MachineName}");
                }

                relayedBytes += sig.Data.Length;
                await SendFrameAsync(requester, new FrameHeader
                {
                    Op = "FILE_GET_CHUNK",
                    ReqId = reqId,
                    Sha256 = sha256,
                    FileName = fileName,
                    ChunkIndex = sig.ChunkIndex,
                    TotalChunks = sig.TotalChunks,
                    IsLast = sig.IsLast,
                    Tier = "TIER1_PEER_RELAY",
                    SourceLabel = $"Peer-Relay từ {sourceLabel}"
                }, sig.Data, ct);

                if (sig.IsLast)
                {
                    _writeServerLog("HYBRID_T1", $"Hoàn tất Peer-Relay '{fileName}' ({FormatBytes(relayedBytes)}, 0 KB đọc từ ổ Server).");
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            _pendingPeerStreams.TryRemove(relayReqId, out _);
        }
    }

    private void HandleIncomingPeerFileData(FrameHeader header, byte[] payload)
    {
        if (string.IsNullOrEmpty(header.RelayReqId))
        {
            return;
        }

        if (_pendingPeerStreams.TryGetValue(header.RelayReqId, out var ch))
        {
            ch.Writer.TryWrite(new PeerChunkSignal(header.Ok, header.ChunkIndex, header.TotalChunks, header.IsLast, payload, header.Error));
        }
    }

    private (int AddedMessages, int AddedFiles) MergeSyncStateLocked(LanSyncStateDocument incoming)
    {
        int addedMsgs = 0;
        int addedFiles = 0;

        if (!_hasAuthoritativeState)
        {
            _hasAuthoritativeState = true;
            _syncState.MetadataUpdatedUtc = incoming.MetadataUpdatedUtc;
            _syncState.Accounts = incoming.Accounts ?? new();
            _syncState.Classes = incoming.Classes ?? new();
            _syncState.Rooms = incoming.Rooms ?? new();
            _syncState.DeletedRoomIds = incoming.DeletedRoomIds?.Distinct().ToList() ?? new();
            _syncState.DeletedClassIds = incoming.DeletedClassIds?.Distinct().ToList() ?? new();
        }
        else
        {
            foreach (var delR in incoming.DeletedRoomIds ?? Enumerable.Empty<string>())
            {
                if (!_syncState.DeletedRoomIds.Contains(delR))
                {
                    _syncState.DeletedRoomIds.Add(delR);
                }
            }
            foreach (var delC in incoming.DeletedClassIds ?? Enumerable.Empty<string>())
            {
                if (!_syncState.DeletedClassIds.Contains(delC))
                {
                    _syncState.DeletedClassIds.Add(delC);
                }
            }

            if (incoming.MetadataUpdatedUtc > _syncState.MetadataUpdatedUtc)
            {
                _syncState.MetadataUpdatedUtc = incoming.MetadataUpdatedUtc;
                if (incoming.Accounts.Count > 0) _syncState.Accounts = incoming.Accounts;
                if (incoming.Classes.Count > 0) _syncState.Classes = incoming.Classes;
                if (incoming.Rooms.Count > 0) _syncState.Rooms = incoming.Rooms;
            }

            _syncState.Rooms.RemoveAll(r => _syncState.DeletedRoomIds.Contains(r.RoomId));
            _syncState.Classes.RemoveAll(c => _syncState.DeletedClassIds.Contains(c.ClassId));
        }

        // 1. Hợp nhất danh sách thu hồi tin nhắn
        var recalledSet = _syncState.RecalledMessageIds.ToHashSet();
        foreach (var rid in incoming.RecalledMessageIds ?? Enumerable.Empty<string>())
        {
            if (recalledSet.Add(rid))
            {
                _syncState.RecalledMessageIds.Add(rid);
            }
        }

        // 2. Hợp nhất tin nhắn theo MessageId + sắp xếp theo thời gian Server (không bao giờ ghi đè!)
        foreach (var kvp in incoming.MessagesByConversation ?? new())
        {
            if (!_syncState.MessagesByConversation.TryGetValue(kvp.Key, out var list))
            {
                list = new List<MessageDto>();
                _syncState.MessagesByConversation[kvp.Key] = list;
            }

            var existingIds = list.Select(m => m.MessageId).ToHashSet();
            foreach (var msg in kvp.Value)
            {
                if (existingIds.Add(msg.MessageId))
                {
                    // Không mang LocalFullPath riêng tư của Windows máy khác lên Server chung
                    msg.LocalFilePath = null;
                    list.Add(msg);
                    addedMsgs++;
                }
            }

            list.Sort((a, b) => a.ServerTimestampUtc.CompareTo(b.ServerTimestampUtc));
        }

        // 3. Hợp nhất danh mục tệp theo FileId (không ghi đè, chuẩn hóa LocalFullPath rỗng ở Server)
        var existingFileIds = _syncState.LocalFiles.Select(f => f.FileId).ToHashSet();
        foreach (var f in incoming.LocalFiles ?? Enumerable.Empty<FileManifestDto>())
        {
            if (existingFileIds.Add(f.FileId))
            {
                _syncState.LocalFiles.Add(new FileManifestDto
                {
                    FileId = f.FileId,
                    FileName = f.FileName,
                    Extension = f.Extension,
                    Category = f.Category,
                    RoomOrPartnerId = f.RoomOrPartnerId,
                    IsRoom = f.IsRoom,
                    SenderId = f.SenderId,
                    SenderName = f.SenderName,
                    FileSizeBytes = f.FileSizeBytes,
                    Sha256Checksum = f.Sha256Checksum,
                    LocalRelativePath = f.LocalRelativePath,
                    LocalFullPath = string.Empty,
                    DownloadedAtUtc = f.DownloadedAtUtc,
                    LastAccessedAtUtc = f.LastAccessedAtUtc
                });
                addedFiles++;
            }
        }
        _syncState.LocalFiles = _syncState.LocalFiles
            .OrderByDescending(f => f.DownloadedAtUtc)
            .ToList();

        // 4. Hợp nhất tùy chọn riêng của từng tài khoản theo timestamp của chính tài khoản đó
        foreach (var userKvp in incoming.PrefsUpdatedByUser ?? new())
        {
            var uid = userKvp.Key;
            var incomingPrefTime = userKvp.Value;
            _syncState.PrefsUpdatedByUser.TryGetValue(uid, out var serverPrefTime);
            if (incomingPrefTime > serverPrefTime)
            {
                _syncState.PrefsUpdatedByUser[uid] = incomingPrefTime;

                if (incoming.ClearedBeforeUtc.TryGetValue(uid, out var cb))
                    _syncState.ClearedBeforeUtc[uid] = new Dictionary<string, DateTime>(cb);
                if (incoming.HiddenFileIdsByUser.TryGetValue(uid, out var hf))
                    _syncState.HiddenFileIdsByUser[uid] = hf.Distinct().ToList();
                if (incoming.HiddenMessageIdsByUser.TryGetValue(uid, out var hm))
                    _syncState.HiddenMessageIdsByUser[uid] = hm.Distinct().ToList();
                if (incoming.MutedConversationsByUser.TryGetValue(uid, out var mc))
                    _syncState.MutedConversationsByUser[uid] = mc.Distinct().ToList();
                if (incoming.AutoCleanEnabledByUser.TryGetValue(uid, out var ac))
                    _syncState.AutoCleanEnabledByUser[uid] = ac;
                if (incoming.AutoCleanDaysByUser.TryGetValue(uid, out var ad))
                    _syncState.AutoCleanDaysByUser[uid] = ad;
            }
        }

        _syncState.Revision++;
        return (addedMsgs, addedFiles);
    }

    private void CleanupHotCacheLocked()
    {
        try
        {
            if (!Directory.Exists(_hotCacheRoot))
            {
                return;
            }

            var now = DateTime.UtcNow;
            int stalePartsCount = 0;
            foreach (var partFile in Directory.GetFiles(_hotCacheRoot, "*.part"))
            {
                try
                {
                    if (new FileInfo(partFile).LastWriteTimeUtc < now.AddHours(-1))
                    {
                        TryDeleteFile(partFile);
                        stalePartsCount++;
                    }
                }
                catch { }
            }

            var metaFiles = Directory.GetFiles(_hotCacheRoot, "*.meta.json");
            var alive = new List<(string Sha, FileInfo BlobInfo, HotCacheMetaDto Meta, string MetaPath)>();
            int expiredCount = 0;

            foreach (var mp in metaFiles)
            {
                try
                {
                    var meta = JsonSerializer.Deserialize<HotCacheMetaDto>(File.ReadAllText(mp), JsonOpts);
                    var sha = Path.GetFileName(mp).Replace(".meta.json", "", StringComparison.OrdinalIgnoreCase);
                    var bp = Path.Combine(_hotCacheRoot, $"{sha}.blob");

                    if (meta is null || meta.ExpiresAtUtc <= now || !File.Exists(bp))
                    {
                        TryDeleteFile(mp);
                        TryDeleteFile(bp);
                        expiredCount++;
                        continue;
                    }

                    alive.Add((sha, new FileInfo(bp), meta, mp));
                }
                catch
                {
                    TryDeleteFile(mp);
                }
            }

            // 1. Dọn LRU theo Quota riêng từng tài khoản (tránh 1 user chiếm hết dung lượng của user khác)
            int perUserEvicted = 0;
            var toRemove = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var userGroup in alive.GroupBy(x => string.IsNullOrWhiteSpace(x.Meta.UploaderUserId) ? "unknown" : x.Meta.UploaderUserId))
            {
                long userBytes = userGroup.Sum(x => x.BlobInfo.Length);
                if (userBytes <= _maxPerUserHotCacheQuotaBytes)
                {
                    continue;
                }

                foreach (var item in userGroup.OrderBy(x => x.Meta.LastAccessedUtc))
                {
                    if (userBytes <= _maxPerUserHotCacheQuotaBytes)
                    {
                        break;
                    }
                    userBytes -= item.BlobInfo.Length;
                    TryDeleteFile(item.BlobInfo.FullName);
                    TryDeleteFile(item.MetaPath);
                    toRemove.Add(item.Sha);
                    perUserEvicted++;
                }
            }
            alive.RemoveAll(x => toRemove.Contains(x.Sha));

            // 2. Dọn LRU toàn Server nếu tổng dung lượng vượt ngưỡng Server
            long totalBytes = alive.Sum(x => x.BlobInfo.Length);
            int globalEvicted = 0;
            foreach (var item in alive.OrderBy(x => x.Meta.LastAccessedUtc))
            {
                if (totalBytes <= _maxHotCacheQuotaBytes)
                {
                    break;
                }
                totalBytes -= item.BlobInfo.Length;
                TryDeleteFile(item.BlobInfo.FullName);
                TryDeleteFile(item.MetaPath);
                globalEvicted++;
            }

            if (expiredCount > 0 || perUserEvicted > 0 || globalEvicted > 0 || stalePartsCount > 0)
            {
                _writeServerLog(
                    "HOTCACHE_GC",
                    $"Dọn Hot-Cache định kỳ: hết hạn TTL={expiredCount}, quá quota user={perUserEvicted}, quá trần Server={globalEvicted}, .part rác={stalePartsCount}");
            }
        }
        catch
        {
            // Bỏ qua lỗi dọn rác nền
        }
    }

    private HubStatsDto BuildHubStats(string? forUserId = null)
    {
        var peers = _peers.Values.Where(p => p.Client.Connected).ToList();
        int hotFiles = 0;
        long hotBytes = 0;
        long userHotBytes = 0;

        lock (_hotCacheLock)
        {
            if (Directory.Exists(_hotCacheRoot))
            {
                var blobs = Directory.GetFiles(_hotCacheRoot, "*.blob");
                hotFiles = blobs.Length;
                hotBytes = blobs.Sum(b => new FileInfo(b).Length);

                if (!string.IsNullOrWhiteSpace(forUserId))
                {
                    foreach (var mp in Directory.GetFiles(_hotCacheRoot, "*.meta.json"))
                    {
                        try
                        {
                            var meta = JsonSerializer.Deserialize<HotCacheMetaDto>(File.ReadAllText(mp), JsonOpts);
                            if (meta is not null && string.Equals(meta.UploaderUserId, forUserId, StringComparison.OrdinalIgnoreCase))
                            {
                                userHotBytes += meta.FileSizeBytes;
                            }
                        }
                        catch { }
                    }
                }
            }
        }

        long rev;
        int msgs;
        int files;
        lock (_syncLock)
        {
            rev = _syncState.Revision;
            msgs = _syncState.MessagesByConversation.Values.Sum(v => v.Count);
            files = _syncState.LocalFiles.Count;
        }

        return new HubStatsDto
        {
            ConnectedPeersCount = peers.Count,
            UniqueOnlineUsersCount = peers.Where(p => !string.IsNullOrEmpty(p.UserId)).Select(p => p.UserId).Distinct().Count(),
            HotCacheFilesCount = hotFiles,
            HotCacheUsedBytes = hotBytes,
            HotCacheMaxBytes = _maxHotCacheQuotaBytes,
            PerUserQuotaBytes = _maxPerUserHotCacheQuotaBytes,
            MaxSingleFileBytes = _maxSingleFileHotCacheBytes,
            UserHotCacheUsedBytes = userHotBytes,
            HotCacheTtlHours = _hotCacheTtl.TotalHours,
            SyncRevision = rev,
            SyncMessagesCount = msgs,
            SyncFilesCount = files
        };
    }

    private long GetCurrentRevision()
    {
        lock (_syncLock)
        {
            return _syncState.Revision;
        }
    }

    private void LoadSyncStateFromDisk()
    {
        try
        {
            if (!File.Exists(_syncStatePath))
            {
                return;
            }
            var raw = File.ReadAllText(_syncStatePath, Encoding.UTF8);
            var doc = JsonSerializer.Deserialize<LanSyncStateDocument>(raw, JsonOpts);
            if (doc is not null)
            {
                _syncState = doc;
                _hasAuthoritativeState = doc.Accounts.Count > 0 || doc.MessagesByConversation.Count > 0 || doc.LocalFiles.Count > 0;
            }
        }
        catch
        {
            _syncState = new LanSyncStateDocument();
        }
    }

    private void SaveSyncStateToDiskLocked()
    {
        try
        {
            var tmp = _syncStatePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_syncState, JsonOpts), Encoding.UTF8);
            File.Move(tmp, _syncStatePath, overwrite: true);
        }
        catch
        {
            // Bỏ qua lỗi IO tạm thời
        }
    }

    private void CleanupPartialUploadsForPeer(string peerId)
    {
        var prefix = $"{peerId}::";
        foreach (var key in _uploadParts.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
        {
            if (_uploadParts.TryRemove(key, out var item))
            {
                try { item.Stream.Dispose(); } catch { }
                TryDeleteFile(item.PartPath);
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024d:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024d):0.00} MB";
        return $"{bytes / (1024d * 1024d * 1024d):0.00} GB";
    }

    private static async Task SendFrameAsync(ConnectedPeer peer, FrameHeader header, byte[] payload, CancellationToken ct)
    {
        var headerBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(header, JsonOpts));
        var lenPrefix = new byte[4];
        var payPrefix = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(lenPrefix, headerBytes.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(payPrefix, payload.Length);

        await peer.SendLock.WaitAsync(ct);
        try
        {
            if (!peer.Client.Connected) return;
            await peer.Stream.WriteAsync(lenPrefix, ct);
            await peer.Stream.WriteAsync(headerBytes, ct);
            await peer.Stream.WriteAsync(payPrefix, ct);
            if (payload.Length > 0)
            {
                await peer.Stream.WriteAsync(payload, ct);
            }
            await peer.Stream.FlushAsync(ct);
        }
        finally
        {
            peer.SendLock.Release();
        }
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
}
