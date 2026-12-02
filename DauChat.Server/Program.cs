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
var logFilePath = Path.Combine(logDirectory, $"server-{DateTime.Now:yyyy-MM-dd}.log");
var logLock = new object();
var consoleLogBuffer = new Queue<string>(320);
const int maxConsoleBufferLines = 300;
using var logWriter = new StreamWriter(
    new FileStream(logFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
{
    AutoFlush = true
};

void WriteServerLog(string category, string message)
{
    var line = $"[{DateTime.Now:HH:mm:ss.fff}] [{category,-14}] {message}";
    lock (logLock)
    {
        Console.WriteLine(line);
        logWriter.WriteLine(line);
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

static string DescribePacket(NetworkPacket pkt)
{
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
                    detail = $" | {act.GetString()}: {det.GetString()}";
                }
                else if (root.TryGetProperty("Content", out var cnt))
                {
                    var text = cnt.GetString() ?? string.Empty;
                    if (text.Length > 60) text = text[..60] + "...";
                    detail = $" | Nội dung=\"{text}\"";
                }
                else if (root.TryGetProperty("Username", out var usr))
                {
                    detail = $" | Username={usr.GetString()}";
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
metadataStore.SeedAdmin("admin", "Admin@123", "System Administrator", "admin@dau.edu.vn");

var networkService = new NetworkService();
var metadataHandler = new MetadataRequestHandler(databasePath);
networkService.PacketReceived += metadataHandler.HandlePacket;

var vaultHandler = new ServerVaultHandler();
networkService.PacketReceived += vaultHandler.HandlePacket;

// Đăng ký luồng ghi log liên tục (Console + File) cho mọi thao tác Client
networkService.ConnectionLogAdded += (_, log) =>
{
    var userPart = string.IsNullOrWhiteSpace(log.UserId) ? string.Empty : $"User={log.UserId} | ";
    WriteServerLog(log.EventType, $"IP={log.IpEndPoint} | {userPart}{log.Description}");
};

networkService.PacketReceived += (_, pkt) =>
{
    if (pkt.Type is PacketType.ConnectionLogsRequest or PacketType.ServerStatsRequest or PacketType.ConnectedClientsRequest)
    {
        return;
    }
    WriteServerLog($"PKT:{pkt.Type}", DescribePacket(pkt));
};

// Kênh Hybrid Sync 2 tầng (Zalo-Style Merge + Peer-Relay + Hot-Cache + Admin CMD Log) trên cổng 9051
var hybridHubPort = ProtocolConstants.DefaultServerPort + 1;
var hybridHub = new HybridRelayHub(GetConsoleLogSnapshot, logFilePath, WriteServerLog);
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

    if (changed || statsTick % 3 == 0)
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

WriteServerLog("INIT", "Metadata SQLite đã sẵn sàng (admin / Admin@123).");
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
