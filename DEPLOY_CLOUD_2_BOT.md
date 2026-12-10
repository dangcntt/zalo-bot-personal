# Hướng dẫn Deploy 2 Zalo Bot Song Song (0 Đồng — Không Thẻ Tín Dụng)

Một mã nguồn `ZaloBotHSCB` (`.NET 9`) duy nhất chạy được đồng thời **2 Bot độc lập**:
1. **Bot 1 (`BotMode = Hscbcc`)**: Hỗ trợ nghiệp vụ Phần mềm HSCBCCVC (khóa theo tài liệu HDSD, văn phong hành chính, che thông tin cá nhân CCCD/SĐT/mật khẩu, Cache 15 phút, phiếu hỗ trợ 2 chiều).
2. **Bot 2 (`BotMode = Personal`)**: Trợ lý AI Cá nhân (tự do mọi chủ đề, trả lời dài tối đa 2500 token, khóa riêng tư `AllowedChatIds` chỉ Zalo của anh mới nhắn được, `/clear` làm mới hội thoại).

---

## Bước 1: Tạo 1 Database MongoDB Atlas Free M0 (512 MB · 0đ)
Dùng **chung 1 Cluster miễn phí**, chỉ cần đổi tên Database (`ZaloBotHSCBDb` và `ZaloBotPersonalDb`):
1. Đăng ký tài khoản tại [MongoDB Atlas](https://www.mongodb.com/cloud/atlas/register) -> tạo Cluster **M0 Free**.
2. Vào **Network Access** -> bấm **Add IP Address** -> chọn **Allow Access from Anywhere (`0.0.0.0/0`)**.
3. Vào **Database Access** -> tạo user + password -> lấy chuỗi kết nối dạng:
   `mongodb+srv://<user>:<password>@<cluster>.mongodb.net/?retryWrites=true&w=majority`

---

## Bước 2: Chuẩn bị 2 Zalo Bot Token & Gemini API Key miễn phí
1. Truy cập [Zalo Bot Platform](https://bot.zaloplatforms.com) (gói `BASIC` miễn phí cho tạo tối đa **3 Bot**):
   - Bot 1: **Bot HSCBCC** (đã có token).
   - Bot 2: Tạo mới **Bot Cá nhân** để lấy `BotToken` riêng.
2. Lấy Gemini API Key miễn phí 100% tại [Google AI Studio](https://aistudio.google.com/apikey) (`AIza...`), dùng model miễn phí `gemini-2.5-flash` (tự dự phòng sang `gemini-2.5-flash-lite` khi quá tải).

---

## Bước 3: Bảng Biến Môi Trường (Environment Variables) cho 2 Bot

> **Bảo mật:** Không đặt `BotToken`, `GeminiApiKey`, `ConnectionString` vào file `appsettings.json` khi đẩy Git. Chỉ dán vào phần **Environment Variables** trên Cloud.

| Biến môi trường | Bot 1: HSCBCCVC (`Hscbcc`) | Bot 2: Cá nhân (`Personal`) |
| :--- | :--- | :--- |
| `PORT` | `5220` *(Render tự cấp, không cần đặt)* | `5220` *(Render tự cấp, không cần đặt)* |
| `MongoDbConfig__ConnectionString` | Chuỗi `mongodb+srv://...` Atlas | Chuỗi `mongodb+srv://...` Atlas *(dùng chung cluster)* |
| `MongoDbConfig__DatabaseName` | `ZaloBotHSCBDb` | `ZaloBotPersonalDb` |
| `ZaloBot__BotMode` | `Hscbcc` | `Personal` |
| `ZaloBot__BotToken` | Token Bot HSCBCC | Token Bot Cá nhân |
| `ZaloBot__GeminiApiKey` | Mã `AIza...` | Mã `AIza...` |
| `ZaloBot__GeminiModel` | `gemini-2.5-flash` | `gemini-2.5-flash` |
| `ZaloBot__AdminPassword` | Mật khẩu mở Dashboard từ xa | Mật khẩu mở Dashboard từ xa |
| `ZaloBot__PublicBaseUrl` | `https://ten-app-hscbcc...` | `https://ten-app-personal...` |
| `ZaloBot__AllowedChatIds` | *(để trống để hỗ trợ mọi cán bộ)* | Zalo Chat ID của anh *(lấy bằng `/myid`)* |
| `ZaloBot__EnablePolling` | `true` *(ClawCloud)* / `false` *(Render Webhook)* | `true` *(ClawCloud)* / `false` *(Render Webhook)* |

> **Cách lấy Zalo Chat ID cho Bot 2 (`Personal`):**
> Ban đầu có thể để trống `ZaloBot__AllowedChatIds`, mở Zalo nhắn riêng cho Bot Cá nhân chữ `/myid`. Bot sẽ trả về mã ID của anh -> dán mã đó vào ô `AllowedChatIds` trên Dashboard (hoặc biến môi trường) để **khóa riêng tư tuyệt đối** (người lạ nhắn vào sẽ bị bỏ qua).

---

## Bước 4: Chọn 1 trong 2 Nền tảng Cloud 0đ (Không cần thẻ Visa)

### Phương án A (Khuyên dùng 24/7): ClawCloud Run (`\$5/tháng` miễn phí trọn đời cho GitHub > 180 ngày)
1. Đăng nhập [ClawCloud Run](https://run.claw.cloud) bằng GitHub (tài khoản GitHub tạo trên 180 ngày được tặng sẵn **\$5 credit/tháng**, không cần thẻ).
2. Deploy **2 App Launchpad** từ cùng Docker image / repo này:
   - Mỗi container chọn cấu hình tối thiểu **`0.1 vCPU` + `256 MB RAM`** (chi phí ước tính ~\$1.8–2.2/container/tháng -> chạy **2 Bot 24/7 vẫn nằm gọn trong \$5 miễn phí**).
   - Mở port `5220`, giữ `ZaloBot__EnablePolling=true` (Long-Polling chạy liên tục, không ngủ).

### Phương án B: Render Free + cron-job.org (Dùng Webhook)
1. Tạo 2 **Web Service** trên [Render](https://render.com) trỏ cùng repo GitHub (chọn Runtime: **Docker**, gói **Free**).
2. Điền bảng Environment Variables ở trên (đặt `ZaloBot__EnablePolling=false`).
3. Sau khi deploy xong lấy link `https://<ten-app>.onrender.com`, đăng nhập Dashboard (user bất kỳ, password là `ZaloBot__AdminPassword`):
   - Dán link HTTPS vào **`PublicBaseUrl`** -> bấm **Lưu cấu hình**.
   - Bấm nút **🔗 Đăng ký Webhook Cloud (tự tắt Polling)** (1 chạm tự gọi `setWebhook` với Zalo).
4. Tạo lịch ping miễn phí mỗi **10 phút** tại [cron-job.org](https://cron-job.org) gọi `GET https://<ten-app>.onrender.com/health` để giữ container không bị sleep.

---

## Kiểm tra nhanh sau khi chạy
- `GET /health` -> trả về `{"status":"ok",...}` (không cần đăng nhập).
- Truy cập trang chủ `/` từ Internet:
  - Nếu **đã đặt** `ZaloBot__AdminPassword`: trình duyệt hiện hộp thoại Basic Auth (nhập Username bất kỳ + Password đã đặt).
  - Nếu **chưa đặt** `ZaloBot__AdminPassword`: trả về `403 Forbidden` để bảo vệ trang quản trị.
