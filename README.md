# Trợ lý AI Cá nhân Zalo (`.NET 9` + MongoDB + Free Gemini)

Bot Zalo cá nhân chạy nhẹ 24/7 với **0đ chi phí** (Google AI Studio Free Tier + MongoDB Atlas M0 Free + ClawCloud Run):
- Hỏi đáp tự do mọi chủ đề (lập trình, soạn thảo, dịch thuật, tóm tắt...), nhớ ngữ cảnh hội thoại, tự động fallback `gemini-2.5-flash` -> `gemini-2.5-flash-lite`.
- Khóa riêng tư theo **`AllowedChatIds`** (người lạ nhắn vào sẽ bị bỏ qua, không tốn quota).
- Hỗ trợ lệnh nhanh trên Zalo: `/myid` (lấy Zalo Chat ID), `/clear` (làm mới ngữ cảnh).
- Giao diện Web Admin quản trị bảo vệ bằng **HTTP Basic Auth** (`ZaloBot__AdminPassword`), có nút tải danh sách model từ API Key và đăng ký/xóa Webhook 1 chạm.

---

## Triển khai 24/7 Miễn Phí (ClawCloud Run + MongoDB Atlas Free M0)

### Bước 1: Tạo Database MongoDB Atlas Free M0 (`512 MB` · 0đ vĩnh viễn)
1. Đăng ký [MongoDB Atlas](https://www.mongodb.com/cloud/atlas/register) -> tạo Cluster **M0 Free**.
2. Vào **Network Access** -> **Add IP Address** -> chọn **Allow Access from Anywhere (`0.0.0.0/0`)**.
3. Vào **Database Access** -> tạo user + password -> sao chép chuỗi kết nối dạng:
   `mongodb+srv://<user>:<password>@<cluster>.mongodb.net/?retryWrites=true&w=majority`

### Bước 2: Mở quyền Public cho Docker Package trên GitHub (lần đầu)
Sau khi GitHub Actions build xong (tab **Actions** xanh), vào trang repo GitHub -> mục **Packages** bên phải -> chọn `zalo-bot-personal` -> **Package settings** -> đổi visibility sang **Public** (hoặc dùng chính PAT nếu giữ Private).
Link Docker Image sẽ là:
`ghcr.io/dangcntt/zalo-bot-personal:latest`

### Bước 3: Deploy lên ClawCloud Run (`run.claw.cloud`, $5/tháng miễn phí)
1. Đăng nhập [ClawCloud Run](https://run.claw.cloud) bằng tài khoản GitHub.
2. Vào **App Launchpad** -> **Create App**:
   - **Image Name:** `ghcr.io/dangcntt/zalo-bot-personal:latest`
   - **CPU / Memory:** `0.1 vCPU` / `256 MB RAM` *(ước tính ~$1.8/tháng, nằm gọn trong $5 credit miễn phí)*
   - **Network Port:** `5220` *(bật **Public Access** nếu muốn truy cập trang Admin qua Internet)*
3. Thêm các **Environment Variables** sau:

| Biến môi trường | Giá trị |
| :--- | :--- |
| `PORT` | `5220` |
| `MongoDbConfig__ConnectionString` | Chuỗi `mongodb+srv://...` từ MongoDB Atlas |
| `MongoDbConfig__DatabaseName` | `ZaloBotPersonalDb` |
| `ZaloBot__BotMode` | `Personal` |
| `ZaloBot__BotToken` | Token Zalo Bot Cá nhân của bạn |
| `ZaloBot__GeminiApiKey` | API Key miễn phí (`AIza...`) từ Google AI Studio |
| `ZaloBot__AdminPassword` | Mật khẩu để mở trang Dashboard từ xa |
| `ZaloBot__AllowedChatIds` | Zalo Chat ID của bạn *(lấy bằng cách nhắn `/myid` cho Bot)* |
| `ZaloBot__EnablePolling` | `true` |

> **⚠️ Quan trọng:** Ngay khi Bot trên ClawCloud Run báo ONLINE, hãy **tắt bản Bot chạy dưới máy Windows** để tránh 2 nơi cùng gọi `getUpdates` bằng 1 Token!

---

## Phương án dự phòng: Render Free + `cron-job.org`
Repo đã tích hợp sẵn [render.yaml](render.yaml). Nếu dùng Render Free, đặt `ZaloBot__EnablePolling=false`, dán URL HTTPS của Render vào `ZaloBot__PublicBaseUrl`, bấm **🔗 Đăng ký Webhook Cloud** trên Dashboard và đặt lịch [cron-job.org](https://cron-job.org) ping `GET https://<app>.onrender.com/health` mỗi 10 phút.
