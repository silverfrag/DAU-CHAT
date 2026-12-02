using System.Text;
using System.Text.Json;
using DauChat.Core.AuthAndRooms;
using DauChat.Core.Networking;
using DauChat.Server.Metadata;
using DauChat.Server.Vault;
using DauChat.Shared.Constants;
using DauChat.Shared.Enums;
using DauChat.Shared.Interfaces;
using DauChat.Shared.Networking;

Console.OutputEncoding = Encoding.UTF8;
Console.InputEncoding = Encoding.UTF8;

var logDirectory = Path.Combine(AppContext.BaseDirectory, "Data", "Logs");
Directory.CreateDirectory(logDirectory);
var logDate = DateTime.Now.ToString("yyyy-MM-dd");
var logFilePath = Path.Combine(logDirectory, $"server-{logDate}.log");
var auditLogFilePath = Path.Combine(logDirectory, $"security-audit-{logDate}.log");
var errorLogFilePath = Path.Combine(logDirectory, $"server-errors-{logDate}.log");

var logLock = new object();
var consoleLogBuffer = new Queue<string>(320);
const int maxConsoleBufferLines = 300;
const int maxPerStreamEntries = 250;
long structuredLogSeq = 0;

var streamBuffers = new Dictionary<string, Queue<HybridRelayHub.ServerLogEntryDto>>(StringComparer.OrdinalIgnoreCase)
{
    ["SecurityAudit"] = new Queue<HybridRelayHub.ServerLogEntryDto>(maxPerStreamEntries + 8),
    ["RelayHybrid"] = new Queue<HybridRelayHub.ServerLogEntryDto>(maxPerStreamEntries + 8),
    ["HealthTelemetry"] = new Queue<HybridRelayHub.ServerLogEntryDto>(maxPerStreamEntries + 8),
    ["SystemGc"] = new Queue<HybridRelayHub.ServerLogEntryDto>(maxPerStreamEntries + 8)
};

StreamWriter OpenDailyWriter(string path) => new(
    new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
{
    AutoFlush = true
};

using var logWriter = OpenDailyWriter(logFilePath);
using var auditLogWriter = OpenDailyWriter(auditLogFilePath);
using var errorLogWriter = OpenDailyWriter(errorLogFilePath);

static string ExtractFieldValue(string message, params string[] prefixes)
{
    foreach (var prefix in prefixes)
    {
        var idx = message.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            continue;
        }

        var start = idx + prefix.Length;
        var end = message.Length;
        var sepPipe = message.IndexOf('|', start);
        var sepSpace = message.IndexOf(' ', start);
        var sepParen = message.IndexOf(" (", start, StringComparison.Ordinal);

        if (sepPipe >= 0) end = Math.Min(end, sepPipe);
        if (sepSpace >= 0) end = Math.Min(end, sepSpace);
        if (sepParen >= 0) end = Math.Min(end, sepParen);

        var val = message[start..end].Trim().TrimEnd(',', ';');
        if (!string.IsNullOrWhiteSpace(val))
        {
            return val;
        }
    }

    return string.Empty;
}

static (string Stream, string Severity, string Actor, string IpEndPoint) ClassifyLog(string category, string message)
{
    var cat = string.IsNullOrWhiteSpace(category) ? "SYSTEM" : category.Trim();
    var upperCat = cat.ToUpperInvariant();

    var actor = ExtractFieldValue(message, "Actor=", "User=", "Sender=", "Username=", "Chủ=", "Người tải=");
    if (string.IsNullOrWhiteSpace(actor))
    {
        actor = "SERVER";
    }

    var ip = ExtractFieldValue(message, "IP=");
    if (string.IsNullOrWhiteSpace(ip))
    {
        ip = "local";
    }

    string severity;
    if (upperCat.Contains("ERR", StringComparison.Ordinal) ||
        upperCat.Contains("FAIL", StringComparison.Ordinal) ||
        upperCat.Contains("EXCEPTION", StringComparison.Ordinal) ||
        upperCat is "PKT:ERRORRESPONSE" or "PKT:FILETRANSFERERROR" ||
        message.Contains("Exception", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("Không thể mở cổng", StringComparison.OrdinalIgnoreCase))
    {
        severity = "ERROR";
    }
    else if (upperCat is "SQLITE_DENIED" or "HOTCACHE_SKIP" or "HYBRID_MISS" or "TIMEOUT" or "PKT:FORCEDISCONNECTNOTICE" ||
             upperCat.Contains("WARN", StringComparison.Ordinal) ||
             upperCat.Contains("DENIED", StringComparison.Ordinal) ||
             upperCat.Contains("LOCK", StringComparison.Ordinal) ||
             message.Contains("REJECTED", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("hết hạn", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("vượt ngưỡng", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("bị khóa", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("từ chối", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("chưa khởi động", StringComparison.OrdinalIgnoreCase))
    {
        severity = "WARN";
    }
    else
    {
        severity = "INFO";
    }

    string stream;
    if (upperCat is "INIT" or "SOCKET" or "READY" or "HYBRID_HUB" or "HYBRID_HUB_ERR" or "HOTCACHE_GC" or "HOTCACHE_CLEANUP" or "QUEUE_CLEANUP" or "SHUTDOWN" or "CONFIG" ||
        upperCat.StartsWith("PKT:SERVER", StringComparison.Ordinal))
    {
        stream = "SystemGc";
    }
    else if (upperCat.StartsWith("SQLITE_", StringComparison.Ordinal) ||
             upperCat is "AUDIT_METADATA_SYNC" or "LOGIN" or "LOGOUT" ||
             upperCat.StartsWith("AUTH", StringComparison.Ordinal) ||
             upperCat.StartsWith("RBAC", StringComparison.Ordinal) ||
             upperCat.StartsWith("SECURITY", StringComparison.Ordinal) ||
             upperCat.Contains("KICK", StringComparison.Ordinal) ||
             upperCat.Contains("LOCK", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:LOGIN", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:LOGOUT", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:CHANGEPASSWORD", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:GETPROFILE", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:UPDATEPROFILE", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:GETUSERS", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:CREATEUSER", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:UPDATEUSER", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:ASSIGNROLE", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:RESETPASSWORD", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:CREATEROOM", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:UPDATEROOM", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:DELETEROOM", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:ADDROOM", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:REMOVEROOM", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:LEAVEROOM", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:GETCLASSES", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:CREATECLASS", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:UPDATECLASS", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:DELETECLASS", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:ADDCLASS", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:REMOVECLASS", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:LINKCLASSROOM", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:JOINBYCLASSCODE", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:REGENERATECLASSCODE", StringComparison.Ordinal) ||
             upperCat == "PKT:FORCEDISCONNECTNOTICE")
    {
        stream = "SecurityAudit";
    }
    else if (upperCat.StartsWith("HYBRID_T", StringComparison.Ordinal) ||
             upperCat is "HYBRID_HOTCACHE" or "HYBRID_MISS" or "HOTCACHE_SKIP" or "ZALO_SYNC" or "FILE_SEND" or "PENDING_RELAY" or "DIRECT_RELAY" or "GROUP_RELAY" ||
             upperCat.StartsWith("PKT:DIRECTMESSAGE", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:GROUPMESSAGE", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:PINANNOUNCEMENT", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:UNPINANNOUNCEMENT", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:FILETRANSFER", StringComparison.Ordinal) ||
             upperCat.StartsWith("PKT:SYNC", StringComparison.Ordinal) ||
             upperCat is "PKT:PACKETACK" or "PKT:PENDINGRELAYFLUSH")
    {
        stream = "RelayHybrid";
    }
    else if (upperCat is "SERVER_STATS" or "PRESENCE" or "HUB_PEER_ON" or "HUB_PEER_OFF" or "CONNECT" or "DISCONNECT" or "TIMEOUT" or "HEARTBEAT" ||
             upperCat.Contains("HEARTBEAT", StringComparison.Ordinal) ||
             upperCat.Contains("PRESENCE", StringComparison.Ordinal) ||
             upperCat.Contains("CONNECT", StringComparison.Ordinal) ||
             upperCat.Contains("DISCONNECT", StringComparison.Ordinal))
    {
        stream = "HealthTelemetry";
    }
    else
    {
        stream = "SystemGc";
    }

    return (stream, severity, actor, ip);
}

int lastCmdOnlineCount = -1;

void WriteServerLog(string category, string message)
{
    var nowLocal = DateTime.Now;
    var nowUtc = DateTime.UtcNow;
    var timeText = nowLocal.ToString("HH:mm:ss.fff");
    var (stream, severity, actor, ip) = ClassifyLog(category, message);
    var line = $"[{timeText}] [{severity,-5}] [{stream,-15}] [{category,-18}] {message}";

    lock (logLock)
    {
        structuredLogSeq++;
        var entry = new HybridRelayHub.ServerLogEntryDto
        {
            Seq = structuredLogSeq,
            TimestampUtc = nowUtc,
            TimeText = timeText,
            Severity = severity,
            Stream = stream,
            Category = category,
            Actor = actor,
            IpEndPoint = ip,
            Message = message,
            RawLine = line
        };

        var streamQueue = streamBuffers[stream];
        streamQueue.Enqueue(entry);
        while (streamQueue.Count > maxPerStreamEntries)
        {
            streamQueue.Dequeue();
        }

        // Tránh tràn log CMD & file tổng bởi Heartbeat / STATS lặp vô ích
        var isHeartbeat = category.Equals("Heartbeat", StringComparison.OrdinalIgnoreCase) ||
                          category.Equals("PKT:Heartbeat", StringComparison.OrdinalIgnoreCase);
        var isStats = category.Equals("SERVER_STATS", StringComparison.OrdinalIgnoreCase);

        bool writeToConsole = severity != "INFO" || (!isHeartbeat && !isStats);
        if (isStats)
        {
            var onlineStr = ExtractFieldValue(message, "Online=");
            if (int.TryParse(onlineStr, out var currentOnline) && currentOnline != lastCmdOnlineCount)
            {
                lastCmdOnlineCount = currentOnline;
                writeToConsole = true;
            }
        }

        if (writeToConsole)
        {
            Console.WriteLine(line);
        }

        if (!isHeartbeat && !isStats)
        {
            logWriter.WriteLine(line);
        }
        else if (isStats && writeToConsole)
        {
            logWriter.WriteLine(line);
        }

        if (stream == "SecurityAudit")
        {
            auditLogWriter.WriteLine(line);
        }

        if (severity is "WARN" or "ERROR")
        {
            errorLogWriter.WriteLine(line);
        }

        consoleLogBuffer.Enqueue(line);
        while (consoleLogBuffer.Count > maxConsoleBufferLines)
        {
            consoleLogBuffer.Dequeue();
        }
    }
}

string[] GetConsoleLogSnapshot(int maxLines)
{
    lock (logLock)
    {
        var all = consoleLogBuffer.ToArray();
        if (all.Length <= maxLines)
        {
            return all;
        }
        return all[^maxLines..];
    }
}

List<HybridRelayHub.ServerLogEntryDto> GetStructuredLogsSnapshot(int maxEntries)
{
    var limit = Math.Clamp(maxEntries <= 0 ? 400 : maxEntries, 20, 800);
    lock (logLock)
    {
        var merged = streamBuffers.Values
            .SelectMany(q => q)
            .OrderBy(e => e.Seq)
            .ToList();

        if (merged.Count <= limit)
        {
            return merged;
        }

        return merged[^limit..];
    }
}

static string DescribePacket(NetworkPacket pkt)
{
    if (pkt.Type == PacketType.Heartbeat)
    {
        return $"Sender={pkt.SenderId} | Keep-alive Heartbeat";
    }

    var target = string.IsNullOrWhiteSpace(pkt.TargetId) ? "SERVER" : pkt.TargetId;
    var detail = string.Empty;
    if (!string.IsNullOrWhiteSpace(pkt.PayloadJson))
    {
        try
        {
            using var doc = JsonDocument.Parse(pkt.PayloadJson);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("action", out var act) && root.TryGetProperty("detail", out var det))
                {
                    var detText = det.GetString() ?? string.Empty;
                    if (detText.Contains("password", StringComparison.OrdinalIgnoreCase))
                    {
                        detText = "[ĐÃ ẨN BẢO MẬT]";
                    }
                    detail = $" | {act.GetString()}: {detText}";
                }
                else if ((root.TryGetProperty("message", out var nestedMsg) || root.TryGetProperty("Message", out nestedMsg)) && nestedMsg.ValueKind == JsonValueKind.Object)
                {
                    if ((nestedMsg.TryGetProperty("AttachmentFileName", out var afn) || nestedMsg.TryGetProperty("attachmentFileName", out afn)) && !string.IsNullOrWhiteSpace(afn.GetString()))
                    {
                        detail = $" | Tệp đính kèm=\"{afn.GetString()}\"";
                    }
                    else if (nestedMsg.TryGetProperty("Content", out var ncnt) || nestedMsg.TryGetProperty("content", out ncnt))
                    {
                        var ntext = ncnt.GetString() ?? string.Empty;
                        detail = $" | Nội dung=[ĐÃ ẨN BẢO MẬT, {ntext.Length} ký tự]";
                    }
                }
                else if (root.TryGetProperty("Content", out var cnt))
                {
                    var text = cnt.GetString() ?? string.Empty;
                    // Bảo mật nội dung tin nhắn riêng tư trên log Server (chỉ ghi độ dài)
                    detail = $" | Nội dung=[ĐÃ ẨN BẢO MẬT, {text.Length} ký tự]";
                }
                else if (root.TryGetProperty("FileName", out var fn))
                {
                    detail = $" | Tệp=\"{fn.GetString()}\"";
                }
                else if (root.TryGetProperty("Username", out var usr))
                {
                    detail = $" | Username={usr.GetString()}";
                }
                else if (root.TryGetProperty("RoomName", out var rm))
                {
                    detail = $" | Phòng=\"{rm.GetString()}\"";
                }
            }
        }
        catch
        {
            // Bỏ qua nếu PayloadJson không phải JSON object
        }
    }
    return $"Sender={pkt.SenderId} -> Target={target}{detail}";
}

static List<(string Adapter, string Ip)> GetRealLanIpv4Addresses()
{
    var results = new List<(int Priority, string Adapter, string Ip)>();
    try
    {
        foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up ||
                ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
            {
                continue;
            }

            var name = ni.Name ?? string.Empty;
            var desc = ni.Description ?? string.Empty;
            if (name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("WSL", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Loopback", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("VMware", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int prio = ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211 ? 0 : 1;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                    !System.Net.IPAddress.IsLoopback(ua.Address))
                {
                    var ipStr = ua.Address.ToString();
                    if (!ipStr.StartsWith("169.254.", StringComparison.Ordinal))
                    {
                        results.Add((prio, name, ipStr));
                    }
                }
            }
        }
    }
    catch { }
    return results.OrderBy(x => x.Priority).Select(x => (x.Adapter, x.Ip)).ToList();
}

var lanIps = GetRealLanIpv4Addresses();
var listenHost = System.Net.IPAddress.Any.ToString(); // 0.0.0.0 - Lắng nghe mọi card mạng LAN & localhost

Console.WriteLine("============================================================");
Console.WriteLine("  DAU CHAT SERVER - ĐH KIẾN TRÚC ĐÀ NẴNG (TEAM 5)");
Console.WriteLine("============================================================");
Console.WriteLine($"Lắng nghe TCP : {listenHost}:{ProtocolConstants.DefaultServerPort} & {ProtocolConstants.DefaultServerPort + 1} (LAN + Localhost)");
if (lanIps.Count > 0)
{
    Console.WriteLine($"IPv4 LAN thật : {string.Join(" | ", lanIps.Select(x => $"{x.Ip} ({x.Adapter})"))}");
}
Console.WriteLine($"Chunk size    : {ProtocolConstants.DefaultFileChunkSizeBytes / 1024} KB");
Console.WriteLine($"Tệp nhật ký   : {logFilePath}");
Console.WriteLine();

var databasePath = Path.Combine(AppContext.BaseDirectory, "Data", "dauchat-metadata.db");
using var metadataStore = new MetadataStore(databasePath);
metadataStore.SeedAdmin("admin", "Admin@123", "Quản trị viên nghiệp vụ (Admin)", "admin@dau.edu.vn", (int)UserRole.Admin);
metadataStore.SeedAdmin("sysadmin", "123456", "Quản trị Server (SysAdmin)", "sysadmin@dau.edu.vn", (int)UserRole.System);

var networkService = new NetworkService();
var metadataHandler = new MetadataRequestHandler(
    databasePath,
    (cat, actor, msg) => WriteServerLog(cat, $"Actor={actor} | {msg}"));
networkService.PacketReceived += metadataHandler.HandlePacket;

var vaultHandler = new ServerVaultHandler();
networkService.PacketReceived += vaultHandler.HandlePacket;

// Đăng ký luồng ghi log liên tục (Console + File + 4 phân luồng Structured Stream) cho mọi thao tác Client
networkService.ConnectionLogAdded += (_, log) =>
{
    var userPart = string.IsNullOrWhiteSpace(log.UserId) ? string.Empty : $"User={log.UserId} | ";
    WriteServerLog(log.EventType, $"IP={log.IpEndPoint} | {userPart}{log.Description}");
};

networkService.PacketReceived += (_, pkt) =>
{
    if (pkt.Type == PacketType.ServerStatsRequest)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var stats = await networkService.GetServerStatsAsync();
                var resp = NetworkPacket.Create(PacketType.ServerStatsResponse, "SERVER", stats, pkt.SenderId, pkt.PacketId);
                await networkService.SendToUserAsync(pkt.SenderId, resp);
            }
            catch { }
        });
        return;
    }

    if (pkt.Type == PacketType.ConnectedClientsRequest)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var clients = await networkService.GetConnectedClientsAsync();
                var resp = NetworkPacket.Create(PacketType.ConnectedClientsResponse, "SERVER", clients, pkt.SenderId, pkt.PacketId);
                await networkService.SendToUserAsync(pkt.SenderId, resp);
            }
            catch { }
        });
        return;
    }

    if (pkt.Type == PacketType.ConnectionLogsRequest)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var logs = await networkService.GetConnectionLogsAsync(50);
                var resp = NetworkPacket.Create(PacketType.ConnectionLogsResponse, "SERVER", logs, pkt.SenderId, pkt.PacketId);
                await networkService.SendToUserAsync(pkt.SenderId, resp);
            }
            catch { }
        });
        return;
    }

    WriteServerLog($"PKT:{pkt.Type}", DescribePacket(pkt));

    // Chuyển tiếp (Relay) tin nhắn 1-1 / Phòng chat trực tiếp qua TCP cổng 9050 (RAM-to-RAM hoặc PendingQueue nếu Offline)
    if (pkt.Type is PacketType.DirectMessage or PacketType.GroupMessage or PacketType.PinAnnouncementBroadcast
        && !string.IsNullOrWhiteSpace(pkt.PayloadJson))
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var doc = JsonDocument.Parse(pkt.PayloadJson);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return;
                if (!root.TryGetProperty("message", out JsonElement _) && !root.TryGetProperty("Message", out JsonElement _)) return;

                var targets = new HashSet<string>(StringComparer.Ordinal);
                if (pkt.Type == PacketType.DirectMessage)
                {
                    if (!string.IsNullOrWhiteSpace(pkt.TargetId) && pkt.TargetId != "SERVER")
                    {
                        targets.Add(pkt.TargetId);
                    }
                    if (!string.IsNullOrWhiteSpace(pkt.SenderId) && pkt.SenderId != "SERVER")
                    {
                        targets.Add(pkt.SenderId);
                    }
                }
                else if (root.TryGetProperty("recipientIds", out var rArr) || root.TryGetProperty("RecipientIds", out rArr))
                {
                    if (rArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in rArr.EnumerateArray())
                        {
                            var rid = el.GetString();
                            if (!string.IsNullOrWhiteSpace(rid) && rid != "SERVER")
                            {
                                targets.Add(rid);
                            }
                        }
                    }
                }

                if (targets.Count > 0)
                {
                    var forwardPkt = new NetworkPacket
                    {
                        Type = pkt.Type,
                        SenderId = pkt.SenderId,
                        TargetId = pkt.TargetId,
                        CorrelationId = pkt.CorrelationId,
                        TimestampUtc = DateTime.UtcNow,
                        TtlSeconds = pkt.TtlSeconds,
                        RequiresAck = false,
                        PayloadJson = pkt.PayloadJson
                    };
                    await networkService.BroadcastToUsersAsync(targets, forwardPkt);
                    WriteServerLog(
                        pkt.Type == PacketType.DirectMessage ? "DIRECT_RELAY" : "GROUP_RELAY",
                        $"Sender={pkt.SenderId} -> Targets={targets.Count} ({pkt.Type})");
                }
            }
            catch
            {
                // Bỏ qua lỗi phân tích payload relay
            }
        });
    }
};

// Kênh Hybrid Sync 2 tầng (Zalo-Style Merge + Peer-Relay + Hot-Cache + SysAdmin Log Center) trên cổng 9051
var hybridHubPort = ProtocolConstants.DefaultServerPort + 1;
var hybridHub = new HybridRelayHub(
    GetConsoleLogSnapshot,
    logFilePath,
    WriteServerLog,
    getStructuredLogs: GetStructuredLogsSnapshot);
_ = Task.Run(async () =>
{
    try
    {
        await hybridHub.RunAsync(hybridHubPort);
    }
    catch (Exception ex)
    {
        WriteServerLog("HYBRID_HUB_ERR", $"Không thể mở cổng Hybrid Hub {hybridHubPort}: {ex.Message}");
    }
});

networkService.UserPresenceChanged += (_, p) =>
{
    WriteServerLog("PRESENCE", $"User={p.UserId} -> {p.Status}");
};

long lastLoggedSent = -1;
long lastLoggedRecv = -1;
int lastLoggedOnline = -1;
int statsTick = 0;
networkService.ServerStatsUpdated += (_, stats) =>
{
    statsTick++;
    bool changed = stats.OnlineClientsCount != lastLoggedOnline
        || stats.TotalPacketsSent != lastLoggedSent
        || stats.TotalPacketsReceived != lastLoggedRecv;

    if (changed || statsTick % 6 == 0)
    {
        lastLoggedOnline = stats.OnlineClientsCount;
        lastLoggedSent = stats.TotalPacketsSent;
        lastLoggedRecv = stats.TotalPacketsReceived;
        WriteServerLog(
            "SERVER_STATS",
            $"Online={stats.OnlineClientsCount} | Pending={stats.PendingQueueCount} | Sent={stats.TotalPacketsSent} | Recv={stats.TotalPacketsReceived} | BytesRecv={stats.TotalBytesReceived}");
    }
};

IAuthRoomService authRoomService = new AuthRoomService(networkService);

WriteServerLog("INIT", $"Metadata SQLite sẵn sàng (admin/Admin@123 & sysadmin/123456). Logs: {logFilePath} | {auditLogFilePath} | {errorLogFilePath}");
try
{
    var serverResult = await networkService.StartServerAsync(listenHost, ProtocolConstants.DefaultServerPort);
    WriteServerLog("SOCKET", serverResult.Success
        ? $"Socket Server đang lắng nghe tại {listenHost}:{ProtocolConstants.DefaultServerPort} (LAN + Localhost)."
        : $"Socket Server chưa khởi động: {serverResult.Message}");
}
catch (NotImplementedException)
{
    WriteServerLog("SOCKET", "Socket Server chưa chạy: cần tích hợp NetworkService hoàn chỉnh từ TV2.");
}

WriteServerLog("READY", "TV3 Metadata + TV5 Vault Handler đã đăng ký. Đang chờ kết nối từ Client... (Ctrl+C để dừng)");
await Task.Delay(Timeout.Infinite);
