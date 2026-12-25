# LanGroupCall — Thiết kế (Phase 1)

Ứng dụng desktop gọi thoại nhóm trong LAN: 1 App Server + App Client (role Operator / User).
Tài liệu này là thiết kế tối thiểu đã chốt trước khi viết code. Mọi con số ở đây là hằng số trong
`src/Shared/Protocol.cs` (P.*) để code và tài liệu không lệch nhau.

## 0. Ràng buộc và lựa chọn stack

| Ràng buộc | Cách đáp ứng |
|---|---|
| Windows 7 / 32-bit / 64-bit | C# .NET Framework **4.6.2** WinForms, `AnyCPU` + `Prefer32Bit=true` → 1 file exe chạy cả Win7 x86, Win7 x64, Win10/11. Win7 SP1 + .NET 4.6.2 (bản cài chính thức của Microsoft) là đủ. |
| Không nghẽn khi gọi nhóm | Tách kênh: TCP cho signaling/chat, UDP cho audio; server relay UDP, client tự mix; bounded queue + drop-old + VAD (mục 5). |
| Codec nhẹ | Opus 8 kHz mono 20 ms/khung 16 kbit/s nếu có `opus.dll` cạnh exe; không có thì PCM16 8 kHz (VAD bù lại băng thông). |
| Không block main thread | UI thread chỉ marshal; mỗi kết nối TCP 1 thread đọc + 1 thread ghi có hàng đợi; audio có thread riêng; UDP relay có thread rx + tx. |
| Giữ máy không sleep/tắt màn hình | `SetThreadExecutionState(ES_CONTINUOUS|ES_SYSTEM_REQUIRED|ES_DISPLAY_REQUIRED)` ở cả 2 app, nhắc lại mỗi 30 s. |

Vì sao không dùng Electron/Node/.NET 8: .NET 8+ bỏ hỗ trợ Win7; Electron ≥ 23 bỏ Win7; Python 3.9+ bỏ Win7.
.NET Framework 4.6.2 là runtime còn hỗ trợ Win7 SP1 và cho phép build 32/64-bit bằng một cấu hình.

Build: `dotnet build` (SDK 8 chỉ dùng để biên dịch, sinh ra IL của .NET Framework 4.6.2; máy đích không cần SDK).
Không dùng NuGet runtime nào (zero dependency), chỉ `System.Web.Extensions` (JavaScriptSerializer) có sẵn trong .NET Framework.

## 1. Kiến trúc tổng thể

```
 Operator (App Client)                App Server                    User (App Client)
 ┌──────────────────┐          ┌───────────────────────┐          ┌──────────────────┐
 │ MainForm/UI      │  TCP     │ SignalingServer       │  TCP     │ MainForm/UI      │
 │ NetClient  ◄─────┼─────────►│  auth, presence,      │◄─────────┼─────► NetClient  │
 │ AudioEngine      │  JSON    │  call session, chat   │  JSON    │ AudioEngine      │
 │  waveIn/waveOut  │          │ ChatStore (3 ngày)    │          │  waveIn/waveOut  │
 │  VAD + Opus/PCM  │  UDP     │ AudioRelay            │  UDP     │  VAD + Opus/PCM  │
 │  jitter + mix    ├─────────►│  bounded queue/peer   ├─────────►│  jitter + mix    │
 └──────────────────┘  audio   │  drop-old, no decode  │  audio   └──────────────────┘
                               │ LogFile → log.txt     │
                               └───────────────────────┘
```

- **Server không decode audio** (relay thuần): CPU server ≈ 0, chỉ copy con trỏ gói và `SendTo`.
  Trộn âm thanh (mix) làm ở client vì mỗi client chỉ có 1 tai nghe và N-1 luồng cần trộn.
- 2 tiến trình riêng: `LanGroupCall.Server.exe`, `LanGroupCall.Client.exe` (+ `LanGroupCall.Shared.dll`).
- Không có database. Trạng thái bền: `server.json` (user), `chat.json` (lịch sử 3 ngày), `log.txt`.

## 2. Cổng và kênh

| Kênh | Giao thức | Cổng mặc định | Ghi chú |
|---|---|---|---|
| Signaling + chat | TCP, JSON, 1 object/dòng (`\n`) | 47700 | luồng tin cậy, có retry/reconnect |
| Audio | UDP | 47701 | ưu tiên UDP; mất gói thì bỏ, không retry |

Đổi cổng được trong `server.json`; client nhập IP + cổng signaling, cổng audio server trả về trong `loginOk`/`callStart`.

## 3. Định dạng message (TCP)

Mỗi dòng = 1 JSON object, field `t` là loại. Field null được lược bỏ khi ghi.

### Client → Server

| `t` | Field | Ý nghĩa |
|---|---|---|
| `login` | `name, pass` | đăng nhập (plain text); role do server quyết định |
| `chat` | `to, text` | `to="*"` là chat nhóm, `to=<user>` là chat riêng |
| `history` | `to` | xin lịch sử 3 ngày của hội thoại `to` |
| `call` | `to` | operator gọi user; đang trong cuộc gọi thì = thêm người vào cuộc họp |
| `hangup` | – | operator kết thúc cuộc gọi (cả nhóm) |
| `settings` | `mic, speaker` | báo đổi thiết bị để server ghi log |
| `ping` | – | giữ kết nối, mỗi 10 s |

### Server → Client

| `t` | Field | Ý nghĩa |
|---|---|---|
| `loginOk` | `name, role, clientId, token, port, users[]` | clientId + token dùng trong header UDP |
| `loginErr` | `msg` | sai tài khoản / đã đăng nhập / server đầy |
| `users` | `users[]{name,role,online}` | broadcast presence mỗi khi có thay đổi |
| `callStart` | `callId, from, members[], port` | bắt đầu phiên gọi, gửi cho mọi thành viên |
| `callAdd` | `callId, from, name, members[]` | thêm thành viên |
| `callEnd` | `callId, reason` | kết thúc phiên |
| `chat` | `from, to, text, ts` | tin nhắn |
| `history` | `to, items[]{from,to,text,ts}` | lịch sử |
| `sessionReset` | `msg` | reset 07:00, client phải re-auth |
| `error` | `msg` | lỗi nghiệp vụ |
| `pong` | – | trả lời ping |

Timeout/retry:
- Kết nối TCP: timeout 3 s (`Connect` bất đồng bộ có timeout).
- Gọi: client đặt hạn **500 ms** từ lúc gửi `call` đến lúc nhận `callStart`; quá hạn → báo lỗi "Kết nối quá 0,5 s".
- Ping 10 s; không nhận `pong` 30 s → client coi như mất kết nối, reconnect 3 s/lần.
- Reconnect: sau khi mất kết nối hoặc sau `sessionReset`, client tự đăng nhập lại bằng user/pass đã lưu (không hỏi lại).

### Header UDP audio (16 byte, little-endian)

```
offset 0  u8  version (=1)
offset 1  u8  codec   (0 = PCM16 8k mono, 1 = Opus 8k mono)
offset 2  u16 seq     (tăng mỗi khung 20 ms)
offset 4  u32 clientId
offset 8  u64 token
offset 16 payload (0..1024 byte)
```
- Payload rỗng (`len==16`) = keepalive đăng ký endpoint với server, **không fan-out** (tránh lưu lượng rỗng).
- 20 ms/frame, 8 kHz, mono, 16-bit → 320 byte payload PCM; Opus ≈ 40 byte.
- Server chỉ chuyển tiếp nguyên gói (không sửa header) sau khi kiểm tra `(clientId, token, IP)` và membership cuộc gọi.

## 4. Luồng server (đúng thứ tự yêu cầu)

1. **Khởi động**: đọc `server.json`, mở `TcpListener` cổng signaling, mở socket UDP cổng audio, bật thread accept, thread audio rx/tx, và vòng lặp hẹn 07:00. Ghi log "Server started".
2. **Xác thực**: client gửi `login`; server so khớp plain text với `server.json`; sai → `loginErr` + đóng. Đúng → cấp `clientId` (tăng dần) và `token` (64-bit ngẫu nhiên), thêm vào bảng online, trả `loginOk` kèm danh sách user.
3. **Presence**: mỗi lần login/logout, server dựng 1 message `users` rồi broadcast cho tất cả client đang online (serialize 1 lần, gửi N lần). Client vẽ lại danh sách.
4. **Gọi**: operator gửi `call{to}`. Nếu operator chưa ở trong phiên nào → tạo `CallSession{id, members}` gồm operator + user, gửi `callStart` cho cả 2, log "ai gọi ai". Nếu đã ở trong phiên → `callAdd`, gửi cho mọi thành viên.
5. **User phản hồi ≤ 0,5 s**: client user nhận `callStart`, hiện thông báo + loading, mở UDP và gửi keepalive ngay (đăng ký endpoint). Server đã biết endpoint ngay từ keepalive đầu tiên nên audio chạy được trong cùng khung 500 ms. Quá 500 ms ở phía operator → báo lỗi.
6. **Phân phối audio**: server relay. Với mỗi gói nhận được: kiểm tra token → lấy mảng `peers` của cuộc gọi → đẩy bản sao gói vào `DropQueue` (32 gói) của từng peer → thread tx `SendTo`. Không decode, không copy payload cho từng peer (1 mảng dùng chung cho mọi peer), không chặn thread rx.
7. **Chat**: lưu `chat.json` (1 file), giữ 3 ngày, gửi ngay cho người nhận (hoặc cả nhóm với `to="*"`). Client xin `history` khi mở khung chat/đổi người nhận.
8. **Log**: mọi sự kiện hệ thống + thao tác cơ bản vào `log.txt` và hiển thị realtime trên màn hình đen của App Server.
9. **07:00 mỗi ngày**: kết thúc mọi cuộc gọi (`callEnd`), gửi `sessionReset`, đóng toàn bộ socket, xoá bảng phiên, purge chat quá 3 ngày, log "RESET PHIÊN 07:00", hẹn 07:00 ngày kế.

## 5. Chống nghẽn khi gọi nhóm (trọng tâm)

| Cơ chế | Cài đặt |
|---|---|
| Tách kênh | TCP chỉ cho text/điều khiển; audio chỉ UDP. Chat không bao giờ chờ audio. |
| Không decode ở server | Relay nguyên gói; CPU server ~0, không có hàng đợi codec. |
| Fan-out tối ưu | 1 bản sao gói/1 lần nhận, chia sẻ cho N-1 peer; `SendTo` trên socket không block rx thread. |
| Bounded queue + backpressure | `DropQueue` 32 gói/peer; đầy → **bỏ gói cũ nhất** (`drop-old`), đếm `Dropped`, không chặn. Thread tx rút gói; nếu socket chậm thì hàng đợi tự đầy và tự bỏ. |
| Drop gói cũ phía thu | `JitterBuffer` 8 slot (160 ms); gói có `seq` cũ hơn playhead bị bỏ; lệch quá xa → nhảy playhead (bỏ gói tồn). |
| Jitter buffer | 8 slot/người gửi, prefill 3 gói (60 ms) rồi mới phát; thiếu gói → phát im lặng, không chờ. Tách thành `src/Client/JitterBuffer.cs`, **tự khoá trong Push/MixInto** (thread UDP và thread phát gọi đồng thời); so sánh `seq` bằng `(short)(seq - play)` nên vẫn đúng khi quay vòng 65535 → 0. |
| VAD / silence suppression | RMS mỗi khung + hangover 4 khung (80 ms). Im lặng → không gửi gói. Keepalive rỗng 1 s/lần. |
| Codec nhẹ | Opus 8 kHz 16 kbit/s (VBR, VOIP). Không có `opus.dll` → PCM16 8 kHz. |
| Không copy dư | Header 16 byte cố định, parse tại chỗ; buffer rx dùng lại; buffer thu/phát cấp phát 1 lần lúc mở thiết bị. |
| Đo lường | Log mỗi 60 s: gói vào/ra, gói bị bỏ, số peer, số cuộc gọi. |

Ước lượng băng thông (Opus 16 kbit/s ≈ 2 KB/s/người): 10 người → server vào ≈ 20 KB/s, ra ≈ 180 KB/s (~1,5 Mbit/s) — thoải mái cho LAN 100 Mbit. Với PCM fallback (32 KB/s/người) 10 người ≈ 2,9 MB/s (~23 Mbit/s), vẫn trong LAN nhưng nên có `opus.dll`.

## 6. UI/UX

### App Server — 2 area dọc
1. **Chạy server**: nút `Bắt đầu` → khi chạy đổi label thành `LanGroupCall Server (<TÊN MÁY>) — cổng 47700`; dưới là màn hình đen (TextBox readonly, nền đen, chữ xanh) log realtime; dòng trạng thái "Đang chạy / Đã dừng", số client online, lần reset kế tiếp. Click lần nữa = dừng.
2. **Quản lý user**: ListView (Tên, Vai trò, Trạng thái online/offline) + `Thêm` / `Sửa` / `Xóa` (hộp thoại nhỏ 3 field). Chỉ sửa được khi server dừng (tránh lệch phiên).

### App Client — Login
- Field: Tài khoản, Mật khẩu, IP server, Cổng. Nút `Đăng nhập`.
- Đã lưu cấu hình → tự điền, hiện loading (ProgressBar marquee) + dòng nhỏ: `Đang đăng nhập vào hệ thống IP:192.168.1.10`.
- Lỗi → label đỏ ngay dưới, không đóng form.

### App Client — Operator
- Header: tên + role + trạng thái kết nối + `Cài đặt` + `Chat`.
- Danh sách user (mỗi dòng: chấm online/offline, tên, nút):
  - chưa gọi: `Gọi`;
  - đang trong cuộc gọi: mọi user khác đổi thành **`Thêm vào cuộc họp`**;
  - đã ở trong cuộc họp: `Đang trong cuộc họp` (disabled).
- Đang kết nối: overlay loading (marquee + "Đang kết nối tới <user>..."), hết 500 ms → lỗi đỏ.
- Khung chat: **ẩn mặc định**, nút `Chat` để mở/đóng, **tự mở khi cuộc gọi bắt đầu**; chọn người nhận `Nhóm` hoặc 1 user; danh sách tin + ô nhập + `Gửi`.

### App Client — User
- Trạng thái lớn: `Đang chờ Operator gọi...`.
- Có cuộc gọi: thông báo `Cuộc gọi đến từ <operator>`, loading marquee, tự vào cuộc gọi (không cần bấm nhận), trễ tối đa 500 ms; quá hạn → `Không kết nối được trong 0,5 s`.
- Trong cuộc gọi: `Đang trong cuộc gọi với <operator>` + nút `Rời cuộc gọi`.
- Vẫn có khung chat (với operator) ẩn/hiện như Operator.

### Cài đặt (cả 2 role)
- `Mic đầu vào` / `Loa đầu ra` (ComboBox) + `Quét lại`.
- `Test mic` (3 s, hiện mức tín hiệu), `Test loa` (âm 1 kHz 0,8 s).
- TrackBar `Độ nhạy mic` (0–100, mặc định 50), CheckBox `Khử ồn (DNR)`.
- `Lưu` / `Hủy` ghim đáy cửa sổ; Lưu → ghi `client.json`, áp dụng ngay; Hủy → đóng, không đổi.
- Không tìm thấy thiết bị → `Không tìm thấy mic/loa. Vui lòng kiểm tra cài đặt thiết bị âm thanh trong Windows.`
- Chưa chọn thiết bị trước khi gọi → cảnh báo `Chưa chọn thiết bị mic/loa, vào Cài đặt trước khi gọi để tránh gián đoạn.`

## 7. Config – Log – Lịch sử chat

Tất cả trong `%APPDATA%\LanGroupCall\` (Win7: `C:\Users\<user>\AppData\Roaming\LanGroupCall\`).

`server.json`
```json
{ "signalingPort": 47700, "audioPort": 47701,
  "users": [ { "name": "admin", "password": "123456", "role": "operator" },
             { "name": "user1", "password": "123456", "role": "user" } ] }
```
`client.json` (mật khẩu plain text theo yêu cầu)
```json
{ "username": "admin", "password": "123456", "host": "192.168.1.10", "port": 47700,
  "micDeviceId": 0, "micDevice": "Microphone (Realtek)", "speakerDeviceId": 0,
  "speakerDevice": "Loa (Realtek)", "sensitivity": 50, "dnr": true }
```
`chat.json` — mảng `{from,to,text,ts}` (ts = giây Unix), purge > 3 ngày khi nạp, khi ghi và lúc 07:00. `to="*"` là nhóm.
`log.txt` — `yyyy-MM-dd HH:mm:ss  <nội dung>`; gồm: start/stop server, đăng nhập/xuất (kèm IP), ai gọi ai / thêm người / kết thúc, đổi mic-loa từ A sang B, lỗi kết nối, reset 07:00, thống kê audio mỗi 60 s.
Vượt **2 MB** thì `LogFile` tự chuyển file hiện tại sang `log.txt.old` (ghi đè bản cũ) rồi tạo `log.txt` mới — log không tăng vô hạn. Có thể đổi ngưỡng qua `LogFile.MaxBytes` (dùng trong test).

## 8. Tương thích Windows 7 / 32 / 64-bit

- Target `net462` (Win7 SP1 + .NET 4.6.2). Không dùng API chỉ có ở .NET Core/4.7+.
- `AnyCPU` + `Prefer32Bit=true`: 1 bản build chạy trên Win7 32-bit, Win7 64-bit, Win10/11.
- P/Invoke chỉ dùng `winmm.dll` (waveIn/waveOut — có từ Windows 2000) và `kernel32.dll` (`SetThreadExecutionState`).
- `opus.dll` (tuỳ chọn) phải là bản **x86** vì tiến trình chạy 32-bit; thiếu thì tự lùi về PCM.
- Không dùng TLS/Let's Encrypt, không dùng thành phần cần Windows 10 API, không cần quyền admin.
- Ghi file vào `%APPDATA%` (không ghi cạnh exe) để chạy được cả khi đặt trong `Program Files`.
- Không dùng DPI awareness API mới; AutoScaleMode.Font để form co giãn theo font hệ thống.

## 9. ASSUMPTIONS

1. Mỗi máy chạy 1 client; 1 tài khoản = 1 phiên (đăng nhập trùng bị từ chối).
2. Operator là người duy nhất bấm gọi; user không tự gọi.
3. User tự động nhận cuộc gọi (không có nút từ chối) theo yêu cầu "chờ tối đa 0.5s".
4. Server relay, không mix; mix ở client.
5. Số người mỗi cuộc họp ≤ 16 (không giới hạn cứng trong code, chỉ là mức thiết kế).
6. Không cần TLS vì LAN nội bộ, mật khẩu plain text theo yêu cầu.
7. "Phiên reset 7:00" = server ngắt mọi phiên, client tự đăng nhập lại.
8. Không cần bản quyền/âm thanh chờ, không cần ghi âm cuộc gọi.

## 10. RISKS

1. Không có `opus.dll` đi kèm trong repo (không được phép tải binary lạ) → mặc định PCM16, băng thông cao hơn Opus ~16 lần. Cần thả `opus.dll` x86 để bật Opus.
2. Chưa kiểm chứng trên máy Win7/32-bit thật (máy phát triển là Windows 11 x64); chỉ kiểm chứng bằng target framework + API đã dùng.
3. Chất lượng DNR là noise-gate đơn giản (không phải khử ồn thích nghi đầy đủ).
4. Âm thanh phụ thuộc driver winmm; thiết bị USB/Bluetooth có thể cần "Quét lại".
5. Kiểm thử âm thanh thật cần ≥2 máy có mic/loa; test tự động chỉ kiểm tra logic + đường UDP trên loopback.
6. Nếu mạng có firewall bật, phải mở TCP/UDP 47700/47701 — dùng `open-firewall.bat` (cần Administrator).
7. Log xoay vòng chỉ giữ **1 bản cũ** (`log.txt.old`) để đơn giản; nếu cần lưu lâu hơn thì nâng cấp thành nhiều bản đánh số.
