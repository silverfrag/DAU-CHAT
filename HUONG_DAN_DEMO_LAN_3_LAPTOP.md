# HƯỚNG DẪN DEMO HỆ THỐNG DAU CHAT TRÊN 3–4 LAPTOP (MẠNG LAN)

**Đề tài:** Xây dựng phần mềm trò chuyện và truyền tệp nội bộ bảo mật cho trường học theo kiến trúc Socket Client–Server (Hybrid 2 tầng & Local-First kiểu Zalo)  
**Đơn vị:** Nhóm 5 • Trường Đại học Kiến trúc Đà Nẵng (DAU)  
**Nền tảng:** C# (.NET 10.0 LTS), WPF, Raw TCP Socket (`9050` & `9051`), SQLite Metadata

---

## 1. MÔ HÌNH MẠNG LAN AN TOÀN KHI DEMO / BẢO VỆ

> [!WARNING]
> **TRÁNH BẪY CÁCH LY THIẾT BỊ ("AP / Client Isolation"):**  
> Không sử dụng Wi-Fi công cộng của trường/quán cafe — và lưu ý một số **iPhone Personal Hotspot** mặc định bật cách ly giữa các máy kết nối (`172.20.10.x`). Trước khi demo, hãy thử gõ `ping <IP_Laptop1>` trên Laptop 2; nếu không ping được dù đã mở Firewall, hãy chuyển sang phương án ổn định nhất bên dưới!

### Cách kết nối ổn định 100% (Ưu tiên theo thứ tự):
1. **Cách tốt nhất — Bật "Mobile Hotspot" ngay trên Laptop 1 (Windows):** Settings → Network & internet → Mobile hotspot → Bật lên, rồi cho Laptop 2, 3, 4 bắt Wi-Fi của Laptop 1 (Laptop 1 đóng vai Router LAN luôn, IP mặc định thường là `192.168.137.1`, không bao giờ bị AP Isolation).
2. **Hoặc dùng Hotspot Android / 1 cục Router Wi-Fi mini** để cấp chung dải `192.168.x.x` cho cả 3–4 laptop.

---

## 2. DANH SÁCH TÀI KHOẢN DEMO & PHÂN VAI 4 VAI TRÒ (TÁCH RIÊNG SYSADMIN & ADMIN)

Toàn bộ tài khoản khởi tạo mặc định đều dùng mật khẩu: **`123456`** (riêng SQLite Server cũng khởi tạo song song `admin` / `Admin@123` và `sysadmin` / `123456`):

| Thiết bị | Vai trò RBAC | Tài khoản / Mật khẩu | Vai trò trong kịch bản Demo |
| :--- | :--- | :--- | :--- |
| **Laptop 1** *(Máy chủ)* | **SERVER + SYSADMIN + ADMIN** | Chạy `DauChat.Server.exe`<br>**SysAdmin:** `sysadmin` / `123456`<br>**Admin Nghiệp vụ:** `admin` / `123456` | • **`sysadmin`** (`UserRole.System`): Chỉ thấy mục **Server** ở thanh trái — điều khiển TCP `9050`/`9051` và giám sát **Trung tâm Log 4 phân luồng** (`Security & SQL`, `Relay & Hybrid`, `Health & Heartbeat`, `System & GC`) với 2 chế độ **Bảng có cấu trúc** & **Chia 4 khung Live Tail (2×2)**.<br>• **`admin`** (`UserRole.Admin`): Chuyên trách quản lý **Tài khoản, Lớp học, Phòng chat** — hoàn toàn sạch sẽ, tách khỏi thông số kỹ thuật Server. |
| **Laptop 2** | **GIẢNG VIÊN** | `gv_demo01` / `123456`<br>*(ThS. Nguyễn Văn Minh)* | Ghim thông báo lớp `23CT1`, nhắn tin phòng & 1-1, kéo thả gửi tài liệu / bản vẽ CAD cho lớp. Làm nguồn phát **Tầng 1 (Peer-Relay)** khi còn Online. |
| **Laptop 3** | **SINH VIÊN 1 (Thiết bị A)** | `2351220198` / `123456`<br>*(Bùi Trần Nhật Hưng)* | Thành viên lớp `23CT1` (`room_ltm`). Nhận tin nhắn real-time, bấm **Mở file** để chứng minh tải qua **Tầng 1 Peer-Relay**, nhắn phản hồi. |
| **Laptop 4** *(hoặc tái sử dụng Lap 3)* | **SINH VIÊN 2 → ĐA THIẾT BỊ** | Ban đầu: `2351220205` / `123456` *(Lê Thị Thu Hà, chưa gán lớp)*<br>Sau đó: đăng nhập `2351220198` | Ban đầu nhập mã tham gia lớp **`23CT1-LTM5`** để gia nhập lớp `23CT1`. Sau đó đăng nhập cùng tài khoản **`2351220198`** để demo **Zalo-Style Đa thiết bị (Auto-Merge & Tầng 2 Hot-Cache)**. |

*(Nếu dùng `Run_DAU_Chat_Demo.bat` chọn mục **2**, máy 1 có thể bật ngay **Server + 4 cửa sổ đại diện 4 vai trò** `sysadmin`, `admin`, `gv_demo01`, `2351220198` để trình bày phân quyền RBAC trực diện.)*

---

## 3. THIẾT LẬP MẠNG & TƯỜNG LỬA TRƯỚC KHI CHẠY (BẮT BUỘC)

### Bước 1: Chuẩn bị trên Laptop 1 (Máy chạy Server)
1. **Lấy địa chỉ IPv4 LAN của Laptop 1:**
   - Nhấn `Win + R` → gõ `cmd` → nhập `ipconfig`.
   - Xem mục `Wireless LAN adapter Wi-Fi`, ghi lại dòng **IPv4 Address** (ví dụ: `192.168.43.105`).
2. **Mở tường lửa Windows cho 2 cổng TCP `9050` và `9051`:**
   - **Cổng `9050`**: Socket TCP chính (`NetworkService` — truyền gói chat, đăng nhập, heartbeat, telemetry log).
   - **Cổng `9051`**: Kênh **Hybrid Sync Hub** (đồng bộ đa thiết bị Merge, Peer-Relay Chunk 64KB, Hot-Cache TTL 24h & stream CMD Server Log cho Admin UI).
   - Nhấp đúp file **`Mo_Firewall_9050_9051.bat`** trong `publish\DAU-Chat-Server-win-x64\` (chọn *Yes* khi hiện UAC), **HOẶC** mở PowerShell bằng quyền **Administrator** và chạy:
     ```powershell
     New-NetFirewallRule -DisplayName "DAU Chat Server (9050-9051)" -Direction Inbound -LocalPort 9050,9051 -Protocol TCP -Action Allow
     ```
3. **Khởi chạy `DauChat.Server.exe`:**
   - Chạy bản đóng gói độc lập: `publish\DAU-Chat-Server-win-x64\DauChat.Server.exe` (không cần cài .NET 10) **hoặc** chạy `Run_DAU_Chat_Demo.bat` nếu clone repo.
   - Trên màn hình console UTF-8 sẽ hiện ngay dòng **`IPv4 LAN thật : 192.168.x.x (Wi-Fi)`** cùng các trạng thái:
     - `[INIT]` Metadata SQLite sẵn sàng (`admin/Admin@123` & `sysadmin/123456`).
     - `[HYBRID_HUB]` Kênh Hybrid Sync (`9051` — TTL 7 ngày, 100 MB/tệp, 300 MB/user, 2 GB Server).
     - `[SOCKET]` Socket Server đang lắng nghe tại `0.0.0.0:9050` (LAN + Localhost).
     - `[READY]` TV3 Metadata + TV5 Vault Handler đã đăng ký.
   - Nhật ký chuẩn hóa được tách riêng 3 tệp theo ngày trong `Data\Logs\` ngay cạnh `DauChat.Server.exe`:
     - `server-YYYY-MM-DD.log` *(luồng vận hành chính, đã lược bỏ spam Heartbeat/Stats lặp)*
     - `security-audit-YYYY-MM-DD.log` *(luồng kiểm toán Auth, RBAC, CRUD & truy vấn SQLite)*
     - `server-errors-YYYY-MM-DD.log` *(riêng các cảnh báo `WARN` & lỗi `ERROR`)*
   - *(Lưu ý: Không cần chỉnh sửa IP/Cổng trong tab Điều khiển Server của SysAdmin — Server `0.0.0.0:9050` & `9051` đã tự mở cho toàn mạng LAN.)*

---

### Bước 2: Gửi & Chạy trên các Laptop Client (Laptop 2, 3, 4)
1. **Cách 1 (Khuyên dùng — Gửi file `.exe` Release độc lập, KHÔNG cần cài .NET 10 hay Git):**
   - Gửi file **`DAU-Chat-Client-v1.0-win-x64.zip`** (hoặc gửi trực tiếp **`DauChat.Client.UI.exe`** trong `publish\DAU-Chat-Client-win-x64\`) cho các thành viên qua **Zalo (dạng File gốc) / Google Drive / USB**.
   - Trên máy thành viên: giải nén (nếu dùng `.zip`) vào một thư mục riêng (ví dụ `D:\DAUChat\`) và nhấp đúp **`DauChat.Client.UI.exe`**.
   - *(Lưu ý: Lần đầu mở file `.exe` chưa ký số, nếu Windows hiện khung xanh **Windows protected your PC**, bấm **More info** → **Run anyway**; nếu Windows Firewall hỏi quyền mạng, tích cả **Private & Public** → **Allow access**.)*
2. **Cách 2 (Dành cho thành viên đã clone Git & cài .NET 10 SDK):**
   - Chạy `git pull origin main` rồi mở **`Run_DAU_Chat_Demo.bat`** (hoặc `dotnet run --project DauChat.Client.UI`).
3. **Trỏ kết nối về Máy chủ LAN (Laptop 1) và Đăng nhập:**
   - Tại màn hình Đăng nhập của các Laptop Client (2, 3, 4), nhấn nút **`[ Máy chủ TCP ]`**.
   - Nhập **Địa chỉ IP Máy chủ:** IPv4 LAN của Laptop 1 (chính là IPv4 vừa hiện trên cửa sổ `DauChat.Server.exe`, ví dụ `192.168.43.105`). *(Còn trên chính Laptop 1, có thể giữ `127.0.0.1` hoặc nhập IPv4 đó đều kết nối được.)*
   - Nhập **Cổng TCP:** **`9050`** *(ứng dụng tự động nối đồng thời cổng Hybrid Hub `9051`)*.
   - Nhập tài khoản / mật khẩu tương ứng ở Bảng Mục 2 và nhấn **Đăng nhập vào DAU Chat**.

---

## 4. KỊCH BẢN DEMO HOÀN CHỈNH TRƯỚC HỘI ĐỒNG (4–6 PHÚT)

### Màn 1: Phân tách 4 vai trò (SysAdmin / Business Admin / Giảng viên / Sinh viên) & Giám sát Log 4 phân luồng (1.5 phút)
- **Hành động:**
  1. Trên Laptop 1, chạy `DauChat.Server.exe`, mở 2 phiên Client:
     - Phiên **SysAdmin** (`sysadmin` / `123456`): mở thẳng vào màn hình **Server → Nhật ký Server (4 luồng)** *(không lẫn danh bạ chat, không lẫn quản lý lớp học)*.
     - Phiên **Admin Nghiệp vụ** (`admin` / `123456`): chỉ hiện **Quản trị** (Tài khoản/Lớp/Phòng) & **Phòng chat**.
  2. Lần lượt đăng nhập `gv_demo01` trên Laptop 2 và `2351220198` trên Laptop 3.
  3. Trên cửa sổ `sysadmin`, thử chuyển đổi qua lại giữa 2 chế độ **`Bảng có cấu trúc`** (lọc theo 4 phân luồng `Bảo mật & SQL`, `Relay & Tệp Hybrid`, `Sức khỏe & Heartbeat`, `Hệ thống & GC` + mức độ `INFO/WARN/ERROR`) và **`Chia 4 khung (Live Tail 2×2)`**.
  4. *(Tùy chọn)* Trên phiên `admin`, tạo thử 1 tài khoản mới hoặc khóa/mở khóa tài khoản — ngay lập tức `sysadmin` thấy bản ghi `AUDIT_METADATA_SYNC` / `SQLITE_*` xuất hiện trong luồng **Bảo mật & SQL** mà vẫn **ẩn nội dung tin nhắn riêng tư** của sinh viên/giảng viên.
- **Điểm nhấn thuyết minh:**
  - Tách biệt nhiệm vụ (Separation of Duties) chuẩn doanh nghiệp giữa **Business Admin** (`admin`) và **Infrastructure SysAdmin** (`sysadmin`), giải quyết triệt để vấn đề Heartbeat lặp gây rối CMD và bảo mật quyền riêng tư tin nhắn.

---

### Màn 2: Chat thời gian thực, Ghim thông báo & Gia nhập lớp bằng mã (1.5 phút)
- **Hành động:**
  1. Trên **Laptop 4** (tài khoản `2351220205` — chưa có trong lớp `23CT1`), bấm **`Tham gia bằng mã`** và nhập mã lớp **`23CT1-LTM5`**.
  2. Trên **Laptop 2** (`gv_demo01`), vào phòng **`Lập trình mạng • 23CT1`**, gõ thông báo *"Lịch nộp đồ án Lập trình mạng: thứ 6 tuần này tại phòng A101"* → **Gửi** → bấm **Ghim thông báo**.
  3. Chat 1-1 giữa `gv_demo01` (Laptop 2) và `2351220198` (Laptop 3), thử **Thu hồi tin nhắn**.
- **Quan sát:**
  - Thông báo ghim, tin nhắn mới và trạng thái thu hồi đồng bộ tức thì (`SYNC_NOTIFY`) sang tất cả laptop trong phòng.

---

### Màn 3: Truyền tệp theo kiến trúc **Hybrid 2 tầng (Peer-Relay Tầng 1 → Hot-Cache Tầng 2)** (2 phút)

Đây là phần giải quyết triệt để bài toán *Local-First nhưng vẫn mở được file trên nhiều thiết bị mà Server không lưu trữ vĩnh viễn*:

1. **Pha A — Tầng 1 Peer-Relay (RAM-to-RAM khi máy nguồn còn Online):**
   - **Hành động:** Trên **Laptop 2** (`gv_demo01`), kéo thả hoặc chọn gửi 1 tệp PDF / ảnh / bản vẽ (ví dụ `DeTai_DAUChat.pdf`) vào phòng `23CT1`. Sau đó trên **Laptop 3** (`2351220198`), bấm **Mở file** (hoặc **Lưu về máy**).
   - **Quan sát:**
     - Laptop 3 tự động kéo tệp theo từng **Chunk 64KB** kiểm tra khớp **SHA-256** và mở ngay trên máy.
     - Trên Console Server / Admin **`Console Server (Live CMD)`** xuất hiện dòng:
       `[HYBRID_T1] Peer-Relay RAM-to-RAM: Gọi 'DeTai_DAUChat.pdf' từ u_gv_demo01@LAPTOP-... -> u_sv_230001@... (0 KB đọc từ ổ Server)`
     - Lúc này **Server đóng vai trò điều phối dây chuyền** giữa máy đang giữ file và máy cần mở.

2. **Pha B — Đóng toàn bộ máy nguồn & Kiểm chứng Tầng 2 Hot-Cache (TTL 7 ngày):**
   - **Hành động:** Tắt hẳn ứng dụng Client trên **Laptop 2** (`gv_demo01`) và **Laptop 3** (`2351220198`) *(hoặc bấm **Đăng xuất** trên Laptop 3)*. Đảm bảo cả 2 máy từng giữ tệp đều đã **Offline**.
   - Tiếp theo, trên **Laptop 4** (hoặc mở lại app trên Laptop 3/một máy sạch chưa từng có tệp trong `LocalData`), đăng nhập tài khoản **`2351220198`**.
   - Vào lại phòng `23CT1` và bấm **Mở file** `DeTai_DAUChat.pdf`.
   - **Quan sát:**
     - Tệp vẫn tải về thành công, không bị lỗi "mất đường dẫn local" hay "file hết hạn"!
     - Trên Console Server hiện rõ:
       `[HYBRID_T2] Hot-Cache Fallback -> u_sv_230001@...: DeTai_DAUChat.pdf (còn TTL 168.0h)`
   - **Điểm nhấn thuyết minh (Kiểm soát Quota thông minh):**
     - Server lưu bản đệm tạm theo **mã băm SHA-256 (CAS)** trong `ServerData/HotCache/` (chống trùng lặp), kèm cơ chế giới hạn tài nguyên chống quá tải: **TTL 7 ngày (168 giờ)**, tối đa **100 MB/tệp** trên Hot-Cache *(tệp lớn hơn vẫn truyền Tầng 1 Peer-Relay)*, trần **300 MB/tài khoản** (user nào vượt tự dọn file cũ nhất của chính user đó) và trần toàn Server **2 GB LRU** (quét dọn định kỳ mỗi 5 phút).

---

### Màn 4: Đồng bộ Đa thiết bị kiểu Zalo — Hợp nhất (Merge) & Dọn Local Cache (1.5 phút)
- **Hành động:**
  1. Để **2 laptop (Laptop 3 & Laptop 4) đăng nhập CÙNG 1 tài khoản `2351220198` cùng một lúc** (giống Zalo PC + Điện thoại).
  2. Trên Laptop 3 nhắn một tin mới trong phòng `23CT1` hoặc nhắn 1-1 cho giảng viên; đồng thời trên Laptop 4 nhắn một tin khác.
  3. Mở mục **Lưu trữ & Đồng bộ** trên Laptop 3 → quan sát thẻ **Đồng bộ Đa thiết bị LAN (Hybrid 2 tầng)** và thẻ **Bộ nhớ đệm Tệp cục bộ (Local Cache)**:
     - Bấm **`Xóa bộ nhớ đệm tệp trên máy này`** → dung lượng tệp tải về trong `LocalData` được giải phóng ngay, nhưng lịch sử tin nhắn vẫn còn nguyên; quay lại phòng chat bấm **Mở file** → máy lại tự động kéo lại tệp qua Tầng 1 (nếu Laptop 4 đang mở và giữ tệp) hoặc Tầng 2 Hot-Cache!
- **Quan sát:**
  - Khi đăng nhập trên thiết bị mới, hệ thống **tự động Pull & Merge** theo `MessageId` / `FileId` (không hiện bảng ép ghi đè, không cần xuất/nhập file `.ZIP` thủ công).
  - Tin nhắn từ cả Laptop 3 và Laptop 4 đều hiển thị đồng nhất theo thời gian thực trên cả hai máy mà không làm mất dữ liệu của nhau.

---

## 5. XỬ LÝ SỰ CỐ NHANH KHI DEMO (TROUBLESHOOTING)

| Lỗi thường gặp | Nguyên nhân | Cách xử lý nhanh |
| :--- | :--- | :--- |
| **"Không kết nối được tới máy chủ DAU Chat tại IP:9050"** | Sai IPv4 của Laptop 1, khác mạng Wi-Fi, hoặc Firewall chặn cổng `9050`/`9051`. | Chạy `ipconfig` trên Laptop 1 kiểm tra lại IPv4; chạy lệnh PowerShell quyền Admin:<br>`New-NetFirewallRule -DisplayName "DAU Chat Server (9050-9051)" -Direction Inbound -LocalPort 9050,9051 -Protocol TCP -Action Allow` |
| **SysAdmin UI báo `OFFLINE` ở màn hình Nhật ký Server** | Cổng `9051` trên Laptop 1 đang bị Firewall chặn hoặc `DauChat.Server.exe` chưa chạy. | Đảm bảo mở cả 2 cổng `9050,9051` TCP trên Firewall Laptop 1 và kiểm tra dòng `[HYBRID_HUB] ... cổng 9051` trên console Server. |
| **Chat / Tệp không thấy qua máy khác dù Server đang bật** | Máy Client vẫn đang kết nối vào `127.0.0.1` thay vì IP LAN của Laptop 1. | Ở màn hình Đăng nhập Client, bấm **`Máy chủ TCP`** và nhập đúng IPv4 của Laptop 1 (không để `127.0.0.1` trên Laptop 2/3/4). |
| **Báo lỗi *"Tệp đã hết hạn trên bộ nhớ đệm Server..."*** | Cả máy gửi/máy từng tải đều đang Offline **VÀ** tệp chưa kịp đệm xong vào `HotCache` (hoặc đã quá TTL/bị dọn). | Kiểm tra Laptop 2 đã mở lại chưa (nếu mở lại sẽ tự phục hồi qua Tầng 1 Peer-Relay), hoặc vào **Lưu trữ & Đồng bộ** trên máy đang giữ tệp bấm **`Đẩy Hot-Cache`**. |
| **Khởi động Server báo lỗi cổng `9050`/`9051` đang được sử dụng** | Phiên `DauChat.Server.exe` cũ vẫn còn chạy ngầm. | Mở Task Manager đóng `DauChat.Server.exe` cũ (hoặc chạy `taskkill /IM DauChat.Server.exe /F`) rồi mở lại. |

---
*DAU Chat • Đồ án Lập trình mạng C# .NET 10 • Khoa CNTT Trường Đại học Kiến trúc Đà Nẵng*
