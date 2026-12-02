using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using DauChat.Client.UI.Infrastructure;
using DauChat.Client.UI.Models;
using DauChat.Client.UI.Services;
using DauChat.Shared.Enums;
using DauChat.Shared.Models;

namespace DauChat.Client.UI.ViewModels;

/// <summary>
/// ViewModel cho phân hệ Admin Nghiệp vụ (Quản lý Tài khoản/RBAC, Lớp học phần, Phòng chat).
/// Các tính năng vận hành TCP Server và nhật ký đã được tách sang ServerOpsViewModel (SysAdmin).
/// </summary>
public sealed class AdminCenterViewModel : ObservableObject
{
    private readonly Action<string> _notify;
    private readonly Action _onOpenCreateAccount;
    private readonly Action _onOpenBatchCreateAccounts;
    private readonly Action<AccountItemModel> _onOpenEditAccount;
    private readonly Action<AccountItemModel> _onOpenLockAccount;
    private readonly Action _onOpenCreateClass;
    private readonly Action<ClassItemModel> _onOpenEditClass;
    private readonly Action<string, string> _onOpenManageClassMembers;
    private readonly Action _onOpenCreateRoom;
    private readonly Action<RoomDto> _onOpenEditRoom;
    private readonly Action<string, string> _onOpenManageRoomMembers;
    private readonly Func<string, Task> _onOpenRoomInChatAsync;

    private AdminSubTab _activeTab = AdminSubTab.OverviewAndUsers;
    private string _accountSearchQuery = string.Empty;
    private AccountFilterOption _selectedAccountFilter = AccountFilterOption.All;
    private string _classSearchQuery = string.Empty;
    private string _roomSearchQuery = string.Empty;

    private int _totalUsersCount;
    private int _totalClassesCount;
    private int _totalRoomsCount;
    private int _lockedUsersCount;
    private int _studentsCount;
    private int _lecturersCount;
    private int _adminsCount;

    private List<AccountItemModel> _allUsers = new();
    private List<ClassItemModel> _allClasses = new();
    private List<RoomItemModel> _allRooms = new();

    public AdminCenterViewModel(
        Action<string> notify,
        Action onOpenCreateAccount,
        Action onOpenBatchCreateAccounts,
        Action<AccountItemModel> onOpenEditAccount,
        Action<AccountItemModel> onOpenLockAccount,
        Action onOpenCreateClass,
        Action<ClassItemModel> onOpenEditClass,
        Action<string, string> onOpenManageClassMembers,
        Action onOpenCreateRoom,
        Action<RoomDto> onOpenEditRoom,
        Action<string, string> onOpenManageRoomMembers,
        Func<string, Task> onOpenRoomInChatAsync)
    {
        _notify = notify;
        _onOpenCreateAccount = onOpenCreateAccount;
        _onOpenBatchCreateAccounts = onOpenBatchCreateAccounts;
        _onOpenEditAccount = onOpenEditAccount;
        _onOpenLockAccount = onOpenLockAccount;
        _onOpenCreateClass = onOpenCreateClass;
        _onOpenEditClass = onOpenEditClass;
        _onOpenManageClassMembers = onOpenManageClassMembers;
        _onOpenCreateRoom = onOpenCreateRoom;
        _onOpenEditRoom = onOpenEditRoom;
        _onOpenManageRoomMembers = onOpenManageRoomMembers;
        _onOpenRoomInChatAsync = onOpenRoomInChatAsync;

        SwitchTabCommand = new RelayCommand(param =>
        {
            if (param is string tabStr && Enum.TryParse<AdminSubTab>(tabStr, out var tab))
            {
                ActiveTab = tab;
            }
        });

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);

        // Tab 1: Users & RBAC
        OpenCreateAccountCommand = new RelayCommand(() => _onOpenCreateAccount());
        OpenBatchCreateAccountsCommand = new RelayCommand(() => _onOpenBatchCreateAccounts());
        SelectAccountFilterCommand = new RelayCommand(param =>
        {
            if (param is string fStr && Enum.TryParse<AccountFilterOption>(fStr, out var opt))
            {
                SelectedAccountFilter = opt;
            }
        });
        OpenEditAccountCommand = new RelayCommand(param =>
        {
            if (param is AccountItemModel account) _onOpenEditAccount(account);
        });
        ToggleLockAccountCommand = new AsyncRelayCommand(ToggleLockAccountAsync);
        ResetPasswordCommand = new AsyncRelayCommand(ResetPasswordAsync);
        CycleRoleCommand = new AsyncRelayCommand(CycleRoleAsync);

        // Tab 2: Classes
        OpenCreateClassCommand = new RelayCommand(() => _onOpenCreateClass());
        OpenEditClassCommand = new RelayCommand(param =>
        {
            if (param is ClassItemModel cls) _onOpenEditClass(cls);
        });
        OpenManageClassMembersCommand = new RelayCommand(param =>
        {
            if (param is ClassItemModel cls)
            {
                _onOpenManageClassMembers(cls.ClassId, $"{cls.ClassCode} — {cls.ClassName}");
            }
        });
        LinkClassRoomCommand = new AsyncRelayCommand(LinkClassRoomAsync);
        DeleteClassCommand = new AsyncRelayCommand(DeleteClassAsync);

        // Tab 3: Rooms
        OpenCreateRoomCommand = new RelayCommand(() => _onOpenCreateRoom());
        OpenEditRoomCommand = new RelayCommand(param =>
        {
            if (param is RoomItemModel room) _onOpenEditRoom(room.RawRoom);
        });
        OpenManageRoomMembersCommand = new RelayCommand(param =>
        {
            if (param is RoomItemModel room)
            {
                _onOpenManageRoomMembers(room.RoomId, room.RoomName);
            }
        });
        OpenRoomInChatCommand = new AsyncRelayCommand(async param =>
        {
            if (param is RoomItemModel room)
            {
                await _onOpenRoomInChatAsync(room.RoomId);
            }
        });
        DeleteRoomCommand = new AsyncRelayCommand(DeleteRoomAsync);
    }

    public ObservableCollection<AccountItemModel> FilteredUsers { get; } = new();
    public ObservableCollection<ClassItemModel> FilteredClasses { get; } = new();
    public ObservableCollection<RoomItemModel> FilteredRooms { get; } = new();

    public ICommand SwitchTabCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand OpenCreateAccountCommand { get; }
    public ICommand OpenBatchCreateAccountsCommand { get; }
    public ICommand SelectAccountFilterCommand { get; }
    public ICommand OpenEditAccountCommand { get; }
    public ICommand ToggleLockAccountCommand { get; }
    public ICommand ResetPasswordCommand { get; }
    public ICommand CycleRoleCommand { get; }

    public ICommand OpenCreateClassCommand { get; }
    public ICommand OpenEditClassCommand { get; }
    public ICommand OpenManageClassMembersCommand { get; }
    public ICommand LinkClassRoomCommand { get; }
    public ICommand DeleteClassCommand { get; }

    public ICommand OpenCreateRoomCommand { get; }
    public ICommand OpenEditRoomCommand { get; }
    public ICommand OpenManageRoomMembersCommand { get; }
    public ICommand OpenRoomInChatCommand { get; }
    public ICommand DeleteRoomCommand { get; }

    public AdminSubTab ActiveTab
    {
        get => _activeTab;
        set => SetProperty(ref _activeTab, value);
    }

    public string AccountSearchQuery
    {
        get => _accountSearchQuery;
        set
        {
            if (SetProperty(ref _accountSearchQuery, value))
            {
                ApplyUserFilter();
            }
        }
    }

    public AccountFilterOption SelectedAccountFilter
    {
        get => _selectedAccountFilter;
        set
        {
            if (SetProperty(ref _selectedAccountFilter, value))
            {
                ApplyUserFilter();
            }
        }
    }

    public string FilteredUsersSummary => $"{FilteredUsers.Count}/{TotalUsersCount} tài khoản";

    public string ClassSearchQuery
    {
        get => _classSearchQuery;
        set
        {
            if (SetProperty(ref _classSearchQuery, value))
            {
                ApplyClassFilter();
            }
        }
    }

    public string RoomSearchQuery
    {
        get => _roomSearchQuery;
        set
        {
            if (SetProperty(ref _roomSearchQuery, value))
            {
                ApplyRoomFilter();
            }
        }
    }

    public int TotalUsersCount { get => _totalUsersCount; set => SetProperty(ref _totalUsersCount, value); }

    public int TotalClassesCount
    {
        get => _totalClassesCount;
        set
        {
            if (SetProperty(ref _totalClassesCount, value))
            {
                OnPropertyChanged(nameof(ClassesAndRoomsSummary));
            }
        }
    }

    public int TotalRoomsCount
    {
        get => _totalRoomsCount;
        set
        {
            if (SetProperty(ref _totalRoomsCount, value))
            {
                OnPropertyChanged(nameof(ClassesAndRoomsSummary));
            }
        }
    }

    public int LockedUsersCount
    {
        get => _lockedUsersCount;
        set => SetProperty(ref _lockedUsersCount, value);
    }

    public int StudentsCount { get => _studentsCount; set => SetProperty(ref _studentsCount, value); }
    public int LecturersCount { get => _lecturersCount; set => SetProperty(ref _lecturersCount, value); }
    public int AdminsCount { get => _adminsCount; set => SetProperty(ref _adminsCount, value); }

    public string ClassesAndRoomsSummary => $"{TotalRoomsCount} phòng chat đang hoạt động";

    public async Task RefreshAsync()
    {
        var host = ClientServiceHost.Current;
        var currentUser = host.AuthRoom.CurrentUser;

        var usersRes = await host.AuthRoom.GetAllUsersAsync();
        var userMap = new Dictionary<string, UserDto>();
        if (usersRes.Success && usersRes.Data is not null)
        {
            userMap = usersRes.Data.ToDictionary(u => u.UserId, u => u);
            _allUsers = usersRes.Data.Select(u =>
            {
                var (bg, fg) = host.DemoStore.GetAvatarTone(u.UserId);
                return new AccountItemModel
                {
                    RawUser = u,
                    Initials = DemoDataStore.GetInitials(u.FullName),
                    AvatarBgHex = bg,
                    AvatarFgHex = fg,
                    CanToggleLock = u.UserId != currentUser?.UserId && u.Role != UserRole.System
                };
            }).ToList();
            TotalUsersCount = _allUsers.Count;
            LockedUsersCount = _allUsers.Count(u => u.IsLocked);
            StudentsCount = _allUsers.Count(u => u.Role == UserRole.SinhVien);
            LecturersCount = _allUsers.Count(u => u.Role == UserRole.GiangVien);
            AdminsCount = _allUsers.Count(u => u.Role is UserRole.Admin or UserRole.System);
            ApplyUserFilter();
        }

        var classesRes = await host.AuthRoom.GetClassesAsync();
        if (classesRes.Success && classesRes.Data is not null)
        {
            _allClasses = classesRes.Data.Select(c => new ClassItemModel { RawClass = c }).ToList();
            TotalClassesCount = _allClasses.Count;
            ApplyClassFilter();
        }

        if (currentUser is not null)
        {
            var roomsRes = await host.Messaging.GetJoinedRoomsAsync(currentUser.UserId);
            if (roomsRes.Success && roomsRes.Data is not null)
            {
                _allRooms = roomsRes.Data.Select(r => new RoomItemModel
                {
                    RawRoom = r,
                    OwnerName = userMap.TryGetValue(r.OwnerId, out var owner) ? owner.FullName : r.OwnerId
                }).ToList();
                TotalRoomsCount = _allRooms.Count;
                ApplyRoomFilter();
            }
        }
    }

    private void ApplyUserFilter()
    {
        FilteredUsers.Clear();
        var q = AccountSearchQuery.Trim();
        foreach (var u in _allUsers)
        {
            var matchesFilter = SelectedAccountFilter switch
            {
                AccountFilterOption.Students => u.Role == UserRole.SinhVien,
                AccountFilterOption.Lecturers => u.Role == UserRole.GiangVien,
                AccountFilterOption.Admins => u.Role is UserRole.Admin or UserRole.System,
                AccountFilterOption.Locked => u.IsLocked,
                _ => true
            };
            if (!matchesFilter)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(q)
                && !u.Username.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !u.FullName.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !u.Email.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            FilteredUsers.Add(u);
        }

        OnPropertyChanged(nameof(FilteredUsersSummary));
    }

    private void ApplyClassFilter()
    {
        FilteredClasses.Clear();
        var q = ClassSearchQuery.Trim();
        foreach (var c in _allClasses)
        {
            if (!string.IsNullOrEmpty(q)
                && !c.ClassCode.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !c.ClassName.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !c.Department.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !c.LecturerName.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !c.JoinCode.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            FilteredClasses.Add(c);
        }
    }

    private void ApplyRoomFilter()
    {
        FilteredRooms.Clear();
        var q = RoomSearchQuery.Trim();
        foreach (var r in _allRooms)
        {
            if (!string.IsNullOrEmpty(q)
                && !r.RoomName.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !r.OwnerName.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !r.JoinCode.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !r.RoomTypeLabel.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            FilteredRooms.Add(r);
        }
    }

    private async Task ToggleLockAccountAsync(object? param)
    {
        if (param is not AccountItemModel account) return;
        if (account.UserId == ClientServiceHost.Current.AuthRoom.CurrentUser?.UserId)
        {
            _notify("Không thể tự khóa tài khoản Quản trị đang đăng nhập.");
            return;
        }
        if (account.IsSysAdmin)
        {
            _notify("Không thể khóa tài khoản SysAdmin (Vận hành Server).");
            return;
        }

        if (account.IsLocked)
        {
            var res = await ClientServiceHost.Current.AuthRoom.UnlockUserAsync(account.UserId);
            _notify(res.Message);
            await RefreshAsync();
        }
        else
        {
            _onOpenLockAccount(account);
        }
    }

    private async Task ResetPasswordAsync(object? param)
    {
        if (param is not AccountItemModel account) return;
        var res = await ClientServiceHost.Current.AuthRoom.ResetPasswordAsync(account.UserId);
        _notify(res.Message);
    }

    private async Task CycleRoleAsync(object? param)
    {
        if (param is not AccountItemModel account) return;
        if (account.UserId == ClientServiceHost.Current.AuthRoom.CurrentUser?.UserId)
        {
            _notify("Không thể thay đổi vai trò của chính tài khoản Quản trị đang đăng nhập.");
            return;
        }
        if (account.IsSysAdmin)
        {
            _notify("Vai trò SysAdmin được bảo vệ ở tầng hạ tầng Server, không thể đổi tại Admin Nghiệp vụ.");
            return;
        }

        var nextRole = account.Role switch
        {
            UserRole.SinhVien => UserRole.GiangVien,
            UserRole.GiangVien => UserRole.Admin,
            _ => UserRole.SinhVien
        };

        var res = await ClientServiceHost.Current.AuthRoom.AssignRoleAsync(account.UserId, nextRole);
        _notify($"{res.Message} ({account.Username} → {nextRole})");
        await RefreshAsync();
    }

    private async Task LinkClassRoomAsync(object? param)
    {
        if (param is not ClassItemModel cls) return;
        var res = await ClientServiceHost.Current.AuthRoom.CreateOrLinkClassRoomAsync(cls.ClassId, cls.ClassName);
        _notify(res.Message);
        await RefreshAsync();
    }

    private async Task DeleteClassAsync(object? param)
    {
        if (param is not ClassItemModel cls) return;
        var confirm = MessageBox.Show(
            $"Xóa lớp '{cls.ClassCode} - {cls.ClassName}' khỏi hệ thống?",
            "Xóa lớp học",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var res = await ClientServiceHost.Current.AuthRoom.DeleteClassAsync(cls.ClassId);
        _notify(res.Message);
        await RefreshAsync();
    }

    private async Task DeleteRoomAsync(object? param)
    {
        if (param is not RoomItemModel room) return;
        var confirm = MessageBox.Show(
            $"Giải tán và xóa vĩnh viễn phòng chat '{room.RoomName}'?",
            "Xóa phòng chat",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var res = await ClientServiceHost.Current.AuthRoom.DeleteRoomAsync(room.RoomId);
        _notify(res.Message);
        await RefreshAsync();
    }
}
