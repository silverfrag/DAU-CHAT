using System.Text;
using System.Text.Json;
using DauChat.Shared.Constants;
using DauChat.Shared.Enums;
using DauChat.Shared.Interfaces;
using DauChat.Shared.Models;
using DauChat.Shared.Networking;

namespace DauChat.Client.UI.Services;

internal sealed class DemoMessagingService : IMessagingService
{
    private static readonly JsonSerializerOptions RelayJsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly DemoDataStore _store;
    private readonly Func<UserDto?> _getCurrentUser;
    private readonly DemoNetworkService? _network;
    private readonly HashSet<string> _seenMessageIds = new();

    public DemoMessagingService(DemoDataStore store, Func<UserDto?> getCurrentUser, DemoNetworkService? network = null)
    {
        _store = store;
        _getCurrentUser = getCurrentUser;
        _network = network;

        if (_network is not null)
        {
            _network.PacketReceived += OnNetworkPacketReceived;
        }

        lock (_store.SyncRoot)
        {
            foreach (var list in _store.MessagesByConversation.Values)
            {
                foreach (var m in list) _seenMessageIds.Add(m.MessageId);
            }
        }

        _store.ExternalSyncApplied += diff =>
        {
            var currentUser = _getCurrentUser();
            if (currentUser is null) return;

            foreach (var msg in diff.NewMessages)
            {
                if (!TryMarkSeen(msg.MessageId)) continue;

                if (msg.IsRoomMessage)
                {
                    bool canSeeRoom;
                    DateTime cutoff;
                    lock (_store.SyncRoot)
                    {
                        var room = _store.Rooms.FirstOrDefault(r => r.RoomId == (msg.RoomId ?? msg.ConversationId));
                        canSeeRoom = room is not null
                            && (room.MemberIds.Contains(currentUser.UserId) || currentUser.Role == UserRole.Admin);
                        cutoff = _store.GetClearedCutoffUtc(currentUser.UserId, msg.RoomId ?? msg.ConversationId);
                    }

                    if (canSeeRoom && msg.ServerTimestampUtc > cutoff)
                    {
                        RoomMessageReceived?.Invoke(this, msg);
                    }
                }
                else
                {
                    if (msg.SenderId == currentUser.UserId || msg.ReceiverId == currentUser.UserId)
                    {
                        var partnerId = msg.SenderId == currentUser.UserId
                            ? (msg.ReceiverId ?? string.Empty)
                            : msg.SenderId;
                        var dmKey = DemoDataStore.GetDirectConversationKey(currentUser.UserId, partnerId);
                        DateTime cutoff;
                        lock (_store.SyncRoot)
                        {
                            cutoff = _store.GetClearedCutoffUtc(currentUser.UserId, dmKey);
                        }

                        if (msg.ServerTimestampUtc > cutoff)
                        {
                            DirectMessageReceived?.Invoke(this, msg);
                        }
                    }
                }
            }

            foreach (var (roomId, notice) in diff.PinnedChanges)
            {
                PinnedAnnouncementChanged?.Invoke(this, (roomId, notice));
            }
        };
    }

    public event EventHandler<MessageDto>? DirectMessageReceived;
    public event EventHandler<MessageDto>? RoomMessageReceived;
    public event EventHandler<(string RoomId, PinnedNoticeDto? PinnedNotice)>? PinnedAnnouncementChanged;

    public Task<OperationResult<ConversationSummaryDto>> OpenDirectConversationAsync(
        string currentUserId,
        string partnerId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            var partner = _store.FindAccountById(partnerId)?.User;
            if (partner is null)
            {
                return Task.FromResult(OperationResult<ConversationSummaryDto>.Fail("Không tìm thấy người dùng."));
            }

            var key = DemoDataStore.GetDirectConversationKey(currentUserId, partnerId);
            _store.MessagesByConversation.TryGetValue(key, out var list);
            var cutoff = _store.GetClearedCutoffUtc(currentUserId, key);
            var last = list?.LastOrDefault(m => m.ServerTimestampUtc > cutoff && !_store.IsMessageHiddenForUser(currentUserId, m.MessageId));

            var summary = new ConversationSummaryDto
            {
                PartnerId = partner.UserId,
                PartnerName = partner.FullName,
                PartnerAvatarPath = partner.AvatarPath,
                PartnerPresence = partner.Presence,
                LastMessagePreview = last is null
                    ? "Bắt đầu cuộc trò chuyện nội bộ"
                    : MessageQuoteCodec.FormatSidebarPreview(last.Content),
                LastMessageAtUtc = last?.ServerTimestampUtc ?? DateTime.UtcNow,
                UnreadCount = _store.UnreadByConversation.GetValueOrDefault(partnerId, 0)
            };
            return Task.FromResult(OperationResult<ConversationSummaryDto>.Ok(summary));
        }
    }

    public Task<IReadOnlyList<ConversationSummaryDto>> GetDirectConversationsAsync(
        string currentUserId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            var partners = _store.Accounts
                .Where(a => a.User.UserId != currentUserId
                         && a.User.Status == AccountStatus.Active
                         && a.User.Role != UserRole.Admin
                         && a.User.Role != UserRole.System)
                .Select(a =>
                {
                    var key = DemoDataStore.GetDirectConversationKey(currentUserId, a.User.UserId);
                    _store.MessagesByConversation.TryGetValue(key, out var msgs);
                    var cutoff = _store.GetClearedCutoffUtc(currentUserId, key);
                    var last = msgs?.LastOrDefault(m => m.ServerTimestampUtc > cutoff && !_store.IsMessageHiddenForUser(currentUserId, m.MessageId));
                    return new ConversationSummaryDto
                    {
                        PartnerId = a.User.UserId,
                        PartnerName = a.User.FullName,
                        PartnerAvatarPath = a.User.AvatarPath,
                        PartnerPresence = a.User.Presence,
                        LastMessagePreview = last is null
                            ? $"{a.User.Username} • Sẵn sàng nhắn tin"
                            : (last.Type == MessageType.FileAttachment ? $"[Tệp] {last.AttachmentFileName}" : MessageQuoteCodec.FormatSidebarPreview(last.Content)),
                        LastMessageAtUtc = last?.ServerTimestampUtc ?? a.User.LastSeenAtUtc,
                        UnreadCount = _store.UnreadByConversation.GetValueOrDefault(a.User.UserId, 0)
                    };
                })
                .OrderByDescending(c => c.LastMessageAtUtc ?? DateTime.MinValue)
                .ToList();

            return Task.FromResult<IReadOnlyList<ConversationSummaryDto>>(partners);
        }
    }

    public Task<OperationResult<MessageDto>> SendDirectMessageAsync(
        string senderId,
        string receiverId,
        string content,
        MessageType messageType = MessageType.Text,
        string? attachmentFileId = null,
        string? attachmentFileName = null,
        long? attachmentFileSize = null,
        CancellationToken cancellationToken = default)
    {
        var key = DemoDataStore.GetDirectConversationKey(senderId, receiverId);
        var msg = _store.MutateAndSave(() =>
        {
            var sender = _store.FindAccountById(senderId)?.User;
            var now = DateTime.UtcNow;
            var created = new MessageDto
            {
                MessageId = Guid.NewGuid().ToString("N"),
                ConversationId = key,
                SenderId = senderId,
                SenderName = sender?.FullName ?? senderId,
                ReceiverId = receiverId,
                Content = content,
                Type = messageType,
                IsRoomMessage = false,
                AttachmentFileId = attachmentFileId,
                AttachmentFileName = attachmentFileName,
                AttachmentFileSize = attachmentFileSize,
                SentAtClientUtc = now,
                ServerTimestampUtc = now
            };

            if (!_store.MessagesByConversation.TryGetValue(key, out var list))
            {
                list = new List<MessageDto>();
                _store.MessagesByConversation[key] = list;
            }
            list.Add(created);
            TryMarkSeen(created.MessageId);

            var payloadBytes = Math.Max(128, Encoding.UTF8.GetByteCount(content) + 160);
            _store.TotalPacketsSent++;
            _store.TotalPacketsReceived++;
            _store.TotalBytesSent += payloadBytes;
            _store.TotalBytesReceived += payloadBytes;

            return created;
        });

        DirectMessageReceived?.Invoke(this, msg);
        var net = _network ?? ClientServiceHost.Current.DemoNetwork;
        _ = net.RelayMessageOver9050Async(PacketType.DirectMessage, msg);
        return Task.FromResult(OperationResult<MessageDto>.Ok(msg));
    }

    public Task<IReadOnlyList<MessageDto>> GetDirectHistoryAsync(
        string currentUserId,
        string partnerId,
        int pageIndex = 0,
        int pageSize = ProtocolConstants.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            _store.UnreadByConversation[partnerId] = 0;
            var key = DemoDataStore.GetDirectConversationKey(currentUserId, partnerId);
            if (!_store.MessagesByConversation.TryGetValue(key, out var list))
            {
                return Task.FromResult<IReadOnlyList<MessageDto>>(Array.Empty<MessageDto>());
            }

            var cutoff = _store.GetClearedCutoffUtc(currentUserId, key);
            var filtered = list.Where(m => m.ServerTimestampUtc > cutoff && !_store.IsMessageHiddenForUser(currentUserId, m.MessageId)).ToList();
            var paged = filtered
                .Skip(Math.Max(0, filtered.Count - (pageIndex + 1) * pageSize))
                .Take(pageSize)
                .ToList();
            return Task.FromResult<IReadOnlyList<MessageDto>>(paged);
        }
    }

    public Task<OperationResult> DeleteDirectHistoryAsync(
        string currentUserId,
        string partnerId,
        CancellationToken cancellationToken = default)
    {
        var key = DemoDataStore.GetDirectConversationKey(currentUserId, partnerId);
        _store.MutateAndSave(() =>
        {
            if (!_store.ClearedBeforeUtc.TryGetValue(currentUserId, out var map))
            {
                map = new Dictionary<string, DateTime>();
                _store.ClearedBeforeUtc[currentUserId] = map;
            }
            map[key] = DateTime.UtcNow;
        });

        return Task.FromResult(OperationResult.Ok("Đã xóa file lịch sử tin nhắn trên máy trạm."));
    }

    public Task<OperationResult<IReadOnlyList<RoomDto>>> GetJoinedRoomsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            var isAdmin = _store.FindAccountById(userId)?.User.Role == UserRole.Admin;
            var rooms = _store.Rooms
                .Where(r => r.MemberIds.Contains(userId) || isAdmin)
                .OrderByDescending(r => r.LastActivityAtUtc ?? r.CreatedAtUtc)
                .ToList();
            return Task.FromResult(OperationResult<IReadOnlyList<RoomDto>>.Ok((IReadOnlyList<RoomDto>)rooms));
        }
    }

    public Task<OperationResult<(RoomDto Room, IReadOnlyList<MessageDto> RecentMessages, PinnedNoticeDto? PinnedNotice)>> EnterRoomAsync(
        string currentUserId,
        string roomId,
        int initialPageSize = ProtocolConstants.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            var room = _store.Rooms.FirstOrDefault(r => r.RoomId == roomId);
            if (room is null)
            {
                return Task.FromResult(OperationResult<(RoomDto, IReadOnlyList<MessageDto>, PinnedNoticeDto?)>.Fail("Không tìm thấy phòng."));
            }

            _store.UnreadByConversation[roomId] = 0;
            _store.MessagesByConversation.TryGetValue(roomId, out var list);
            var cutoff = _store.GetClearedCutoffUtc(currentUserId, roomId);
            IReadOnlyList<MessageDto> recent = list?
                .Where(m => m.ServerTimestampUtc > cutoff && !_store.IsMessageHiddenForUser(currentUserId, m.MessageId))
                .TakeLast(initialPageSize)
                .ToList() ?? new List<MessageDto>();
            return Task.FromResult(OperationResult<(RoomDto, IReadOnlyList<MessageDto>, PinnedNoticeDto?)>.Ok((room, recent, room.PinnedNotice)));
        }
    }

    public Task<OperationResult> LeaveRoomAsync(string currentUserId, string roomId, CancellationToken cancellationToken = default)
    {
        var ok = _store.MutateAndSave(() =>
        {
            var room = _store.Rooms.FirstOrDefault(r => r.RoomId == roomId);
            if (room is null) return false;
            room.MemberIds.Remove(currentUserId);
            var u = _store.FindAccountById(currentUserId)?.User;
            if (!_store.MessagesByConversation.TryGetValue(roomId, out var msgs))
            {
                msgs = new List<MessageDto>();
                _store.MessagesByConversation[roomId] = msgs;
            }
            msgs.Add(new MessageDto
            {
                MessageId = $"sys_{Guid.NewGuid():N}"[..12],
                ConversationId = roomId,
                RoomId = roomId,
                IsRoomMessage = true,
                SenderId = currentUserId,
                SenderName = "Hệ thống DAU Chat",
                Content = $"{u?.FullName ?? currentUserId} đã rời khỏi phòng.",
                Type = MessageType.SystemNotice,
                SentAtClientUtc = DateTime.UtcNow,
                ServerTimestampUtc = DateTime.UtcNow
            });
            return true;
        });

        return Task.FromResult(ok ? OperationResult.Ok("Đã rời khỏi phòng.") : OperationResult.Fail("Không tìm thấy phòng."));
    }

    public Task<OperationResult<MessageDto>> SendRoomMessageAsync(
        string senderId,
        string roomId,
        string content,
        MessageType messageType = MessageType.Text,
        string? attachmentFileId = null,
        string? attachmentFileName = null,
        long? attachmentFileSize = null,
        CancellationToken cancellationToken = default)
    {
        var msg = _store.MutateAndSave(() =>
        {
            var sender = _store.FindAccountById(senderId)?.User;
            var room = _store.Rooms.FirstOrDefault(r => r.RoomId == roomId);
            var now = DateTime.UtcNow;
            var created = new MessageDto
            {
                MessageId = Guid.NewGuid().ToString("N"),
                ConversationId = roomId,
                RoomId = roomId,
                SenderId = senderId,
                SenderName = sender?.FullName ?? senderId,
                Content = content,
                Type = messageType,
                IsRoomMessage = true,
                AttachmentFileId = attachmentFileId,
                AttachmentFileName = attachmentFileName,
                AttachmentFileSize = attachmentFileSize,
                SentAtClientUtc = now,
                ServerTimestampUtc = now
            };

            if (!_store.MessagesByConversation.TryGetValue(roomId, out var list))
            {
                list = new List<MessageDto>();
                _store.MessagesByConversation[roomId] = list;
            }
            list.Add(created);
            if (room is not null) room.LastActivityAtUtc = now;
            TryMarkSeen(created.MessageId);

            var recipientCount = Math.Max(1, (room?.MemberIds.Count ?? 2) - 1);
            var payloadBytes = Math.Max(128, Encoding.UTF8.GetByteCount(content) + 160);
            _store.TotalPacketsSent += recipientCount;
            _store.TotalPacketsReceived++;
            _store.TotalBytesSent += payloadBytes * recipientCount;
            _store.TotalBytesReceived += payloadBytes;

            return created;
        });

        RoomMessageReceived?.Invoke(this, msg);
        IReadOnlyList<string>? recipientIds;
        lock (_store.SyncRoot)
        {
            recipientIds = _store.Rooms.FirstOrDefault(r => r.RoomId == roomId)?.MemberIds.ToList();
        }
        var net = _network ?? ClientServiceHost.Current.DemoNetwork;
        _ = net.RelayMessageOver9050Async(PacketType.GroupMessage, msg, recipientIds);
        return Task.FromResult(OperationResult<MessageDto>.Ok(msg));
    }

    private static string Truncate(string s) => s.Length <= 45 ? s : s[..45] + "...";

    public Task<IReadOnlyList<MessageDto>> GetRoomHistoryAsync(
        string currentUserId,
        string roomId,
        int pageIndex = 0,
        int pageSize = ProtocolConstants.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.MessagesByConversation.TryGetValue(roomId, out var list))
            {
                return Task.FromResult<IReadOnlyList<MessageDto>>(Array.Empty<MessageDto>());
            }

            var cutoff = _store.GetClearedCutoffUtc(currentUserId, roomId);
            var filtered = list.Where(m => m.ServerTimestampUtc > cutoff && !_store.IsMessageHiddenForUser(currentUserId, m.MessageId)).ToList();
            var paged = filtered
                .Skip(Math.Max(0, filtered.Count - (pageIndex + 1) * pageSize))
                .Take(pageSize)
                .ToList();
            return Task.FromResult<IReadOnlyList<MessageDto>>(paged);
        }
    }

    public Task<OperationResult> DeleteRoomHistoryAsync(string currentUserId, string roomId, CancellationToken cancellationToken = default)
    {
        _store.MutateAndSave(() =>
        {
            if (!_store.ClearedBeforeUtc.TryGetValue(currentUserId, out var map))
            {
                map = new Dictionary<string, DateTime>();
                _store.ClearedBeforeUtc[currentUserId] = map;
            }
            map[roomId] = DateTime.UtcNow;
        });

        return Task.FromResult(OperationResult.Ok("Đã xóa file lịch sử .jsonl trên thiết bị."));
    }

    public Task<OperationResult<(bool PinnedNoticeCleared, bool AttachmentRemoved)>> RecallMessageAsync(
        string senderId,
        string targetRoomOrPartnerId,
        bool isRoom,
        string messageId,
        CancellationToken cancellationToken = default)
    {
        var convKey = isRoom
            ? targetRoomOrPartnerId
            : DemoDataStore.GetDirectConversationKey(senderId, targetRoomOrPartnerId);

        var outcome = _store.MutateAndSave(() =>
        {
            if (!_store.MessagesByConversation.TryGetValue(convKey, out var list))
            {
                return (Success: false, Error: "Không tìm thấy hội thoại chứa tin nhắn.", PinCleared: false, AttachmentRemoved: false);
            }

            var target = list.FirstOrDefault(m => m.MessageId == messageId);
            if (target is null)
            {
                return (Success: false, Error: "Không tìm thấy tin nhắn cần thu hồi.", PinCleared: false, AttachmentRemoved: false);
            }

            if (target.Type == MessageType.SystemNotice)
            {
                return (Success: false, Error: "Không thể thu hồi thông báo hệ thống.", PinCleared: false, AttachmentRemoved: false);
            }

            if (!string.Equals(target.SenderId, senderId, StringComparison.OrdinalIgnoreCase))
            {
                return (Success: false, Error: "Bạn chỉ có thể thu hồi tin nhắn do chính mình gửi.", PinCleared: false, AttachmentRemoved: false);
            }

            if (_store.RecalledMessageIds.Contains(target.MessageId) || MessageQuoteCodec.IsRecalledRaw(target.Content))
            {
                return (Success: false, Error: "Tin nhắn này đã được thu hồi trước đó.", PinCleared: false, AttachmentRemoved: false);
            }

            _store.RecalledMessageIds.Add(target.MessageId);
            var oldFileId = target.AttachmentFileId;

            target.Content = MessageQuoteCodec.RecalledMarker;
            target.Type = MessageType.Text;
            target.AttachmentFileId = null;
            target.AttachmentFileName = null;
            target.AttachmentFileSize = null;
            target.LocalFilePath = null;
            target.IsPinned = false;

            var attachmentRemoved = false;
            if (!string.IsNullOrEmpty(oldFileId))
            {
                attachmentRemoved = _store.LocalFiles.RemoveAll(f => f.FileId == oldFileId) > 0;
            }

            var pinCleared = false;
            if (isRoom)
            {
                var room = _store.Rooms.FirstOrDefault(r => r.RoomId == targetRoomOrPartnerId);
                if (room?.PinnedNotice?.MessageId == target.MessageId)
                {
                    room.PinnedNotice = null;
                    pinCleared = true;
                }
            }

            _store.TotalPacketsSent++;
            return (Success: true, Error: string.Empty, PinCleared: pinCleared, AttachmentRemoved: attachmentRemoved);
        });

        if (!outcome.Success)
        {
            return Task.FromResult(OperationResult<(bool PinnedNoticeCleared, bool AttachmentRemoved)>.Fail(outcome.Error));
        }

        if (outcome.PinCleared)
        {
            PinnedAnnouncementChanged?.Invoke(this, (targetRoomOrPartnerId, null));
        }

        return Task.FromResult(OperationResult<(bool PinnedNoticeCleared, bool AttachmentRemoved)>.Ok(
            (outcome.PinCleared, outcome.AttachmentRemoved),
            "Đã thu hồi tin nhắn với mọi người."));
    }

    public Task<OperationResult<PinnedNoticeDto>> PinRoomAnnouncementAsync(
        string roomId,
        string lecturerId,
        string contentOrMessageId,
        bool isMessageId = false,
        CancellationToken cancellationToken = default)
    {
        var blockedByRecall = false;
        var notice = _store.MutateAndSave(() =>
        {
            var room = _store.Rooms.FirstOrDefault(r => r.RoomId == roomId);
            if (room is null) return null;

            var lecturer = _store.FindAccountById(lecturerId)?.User;
            string content = contentOrMessageId;
            if (isMessageId && _store.MessagesByConversation.TryGetValue(roomId, out var list))
            {
                var found = list.FirstOrDefault(m => m.MessageId == contentOrMessageId);
                if (found is not null)
                {
                    if (_store.RecalledMessageIds.Contains(found.MessageId) || MessageQuoteCodec.IsRecalledRaw(found.Content))
                    {
                        blockedByRecall = true;
                        return null;
                    }

                    content = MessageQuoteCodec.ExtractPlainBody(found.Content);
                    if (found.Type == MessageType.FileAttachment && !string.IsNullOrEmpty(found.AttachmentFileName))
                    {
                        content = $"[Tài liệu] {found.AttachmentFileName}";
                    }
                    found.IsPinned = true;
                }
            }

            var n = new PinnedNoticeDto
            {
                MessageId = isMessageId ? contentOrMessageId : Guid.NewGuid().ToString("N"),
                RoomId = roomId,
                PinnedByUserId = lecturerId,
                PinnedByName = lecturer?.FullName ?? lecturerId,
                Content = content.Trim(),
                PinnedAtUtc = DateTime.UtcNow
            };
            room.PinnedNotice = n;
            return n;
        });

        if (blockedByRecall)
        {
            return Task.FromResult(OperationResult<PinnedNoticeDto>.Fail("Không thể ghim tin nhắn đã được thu hồi."));
        }

        if (notice is null)
        {
            return Task.FromResult(OperationResult<PinnedNoticeDto>.Fail("Không tìm thấy phòng."));
        }

        PinnedAnnouncementChanged?.Invoke(this, (roomId, notice));
        return Task.FromResult(OperationResult<PinnedNoticeDto>.Ok(notice, "Đã ghim thông báo lên đầu phòng."));
    }

    public Task<OperationResult> UnpinRoomAnnouncementAsync(
        string roomId,
        string lecturerId,
        string? messageId = null,
        CancellationToken cancellationToken = default)
    {
        var ok = _store.MutateAndSave(() =>
        {
            var room = _store.Rooms.FirstOrDefault(r => r.RoomId == roomId);
            if (room is null) return false;
            room.PinnedNotice = null;
            return true;
        });

        if (!ok) return Task.FromResult(OperationResult.Fail("Không tìm thấy phòng."));

        PinnedAnnouncementChanged?.Invoke(this, (roomId, null));
        return Task.FromResult(OperationResult.Ok("Đã bỏ ghim thông báo."));
    }

    public Task<bool> AppendMessageToLocalLogAsync(string currentUserId, MessageDto message, CancellationToken cancellationToken = default)
    {
        var appended = _store.MutateAndSave(() =>
        {
            if (!TryMarkSeen(message.MessageId)) return false;
            if (!_store.MessagesByConversation.TryGetValue(message.ConversationId, out var list))
            {
                list = new List<MessageDto>();
                _store.MessagesByConversation[message.ConversationId] = list;
            }
            list.Add(message);
            return true;
        });
        return Task.FromResult(appended);
    }

    private bool TryMarkSeen(string messageId)
    {
        lock (_seenMessageIds)
        {
            return _seenMessageIds.Add(messageId);
        }
    }

    public Task ProcessIncomingPacketAsync(string currentUserId, NetworkPacket packet, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    private void OnNetworkPacketReceived(object? sender, NetworkPacket packet)
    {
        if (packet.Type is not (PacketType.DirectMessage or PacketType.GroupMessage) ||
            string.IsNullOrWhiteSpace(packet.PayloadJson))
        {
            return;
        }

        var currentUser = _getCurrentUser();
        if (currentUser is null)
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(packet.PayloadJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;

            if (!doc.RootElement.TryGetProperty("message", out var msgEl) &&
                !doc.RootElement.TryGetProperty("Message", out msgEl))
            {
                return;
            }

            var msg = JsonSerializer.Deserialize<MessageDto>(msgEl.GetRawText(), RelayJsonOpts);
            if (msg is null || string.IsNullOrWhiteSpace(msg.MessageId)) return;

            bool newlyAdded;
            if (!TryMarkSeen(msg.MessageId))
            {
                return;
            }

            newlyAdded = _store.IngestRelayedMessage(msg, currentUser.UserId);
            if (!newlyAdded) return;

            if (msg.IsRoomMessage)
            {
                bool canSeeRoom;
                DateTime cutoff;
                lock (_store.SyncRoot)
                {
                    var room = _store.Rooms.FirstOrDefault(r => r.RoomId == (msg.RoomId ?? msg.ConversationId));
                    canSeeRoom = room is not null && (room.MemberIds.Contains(currentUser.UserId) || currentUser.Role == UserRole.Admin);
                    cutoff = _store.GetClearedCutoffUtc(currentUser.UserId, msg.RoomId ?? msg.ConversationId);
                }

                if (canSeeRoom && msg.ServerTimestampUtc > cutoff)
                {
                    RoomMessageReceived?.Invoke(this, msg);
                }
            }
            else if (msg.SenderId == currentUser.UserId || msg.ReceiverId == currentUser.UserId)
            {
                var partnerId = msg.SenderId == currentUser.UserId ? (msg.ReceiverId ?? string.Empty) : msg.SenderId;
                var dmKey = DemoDataStore.GetDirectConversationKey(currentUser.UserId, partnerId);
                DateTime cutoff;
                lock (_store.SyncRoot)
                {
                    cutoff = _store.GetClearedCutoffUtc(currentUser.UserId, dmKey);
                }

                if (msg.ServerTimestampUtc > cutoff)
                {
                    DirectMessageReceived?.Invoke(this, msg);
                }
            }
        }
        catch
        {
            // Bỏ qua nếu gói tin không phải envelope MessageDto
        }
    }
}
