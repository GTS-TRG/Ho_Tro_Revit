# Sổ bàn giao — Thư viện family ELV (RFR)

Cập nhật: 01/12/2026. Repo: https://github.com/GTS-TRG/Ho_Tro_Revit (bản cục bộ: `G:\01. Github\RFR-ELV-Families`).

## 1. Mục tiêu công việc

- Đổi tên family/type thiết bị điện nhẹ theo BEP dự án (SLC-PM01 BEP RFR Reply, mục 8.2.4.2):
  family `RFR_T_<Hệ>_<Mô tả>_<Thuộc tính>`, type `Thuộc tính1_Thuộc tính2` (tiếng Anh PascalCase, `_`, không dấu cách,
  không lặp tên family/category).
- Ký hiệu 2D theo bản vẽ chuẩn công ty, kích thước cố định 4,3 mm ở 1:100, không co giãn theo view; 3D chỉ hiện trong 3D.
- Thiết bị tường: gốc ở mặt tường (`WallFace`), nhô ra phía phòng. Thiết bị trần: gốc ở mặt trần, treo xuống.
- Thay 3D xấu bằng model tải từ BIMobject (chỉ lấy hình 3D, không mang thông tin hãng).

## 2. Vị trí dữ liệu

| Nội dung | Đường dẫn |
|---|---|
| **Family (nguồn chính)** | repo: `families/RFR_T_*.rfa` |
| **Model 3D đã làm sạch (nguồn chính)** | repo: `families/3D_models/RFR_3D_*.rfa` |
| Bản sao cũ trên Google Drive (không sửa nữa) | `H:\My Drive\00. Data\Revit Family Devices\Family SUA\` |
| File gốc tải BIMobject (còn tên hãng, **không** đưa lên repo) | `Family SUA\_BIMobject_Goc\` |
| Backup trước khi thay 3D | `Family SUA\_BACKUP_truoc_3D_BIMobject\` (đợt 1), `..._dot2\` (đợt 2), cũ hơn: `Family SUA_BACKUP_2026-12-01`, `Family SUA_BACKUP_truoc_2D` |
| Project thử | `Family SUA\SYMBOL 2D\TEST\TEST_3D_BIMobject.rvt`, `TEST_3D_BIMobject_2.rvt` |
| Nguồn family ban đầu | `H:\My Drive\exxcel\FAMILY EL` |
| Add-in đã cài (đang **gỡ** manifest) | `%APPDATA%\Autodesk\Revit\Addins\2025\RfrSymbol2D\` — muốn chạy job: chép DLL mới vào đây + tạo lại `RfrSymbol2D.addin` (mẫu trong README) |

## 3. Đã xong

1. 88 family ELV gom từ `FAMILY EL` vào `Family SUA`, đổi tên theo BEP.
2. Ký hiệu 2D cho toàn bộ family (nét symbolic, nét đã làm thẳng/đều), 3D ẩn trên mặt bằng, thiết bị tường dời gốc về mặt tường.
3. Thay 3D bằng model BIMobject (26 family) — kiểm tra trong project thử: mặt bằng chỉ có ký hiệu, 3D đúng hướng:
   - Đợt 1: DoorLock_Electromagnetic, FlameDetector, IntercomHandset_Guard, CarParkBarrier_ControlButton, CCTVMonitor,
     Computer_CCTV, Computer_CarPark (+ Omni antenna dựng 3D gốc).
   - Đợt 2: DataOutlet_Single, TelephoneOutlet, DataOutlet_Double, WifiAccessPoint_CeilingMounted / _WallMounted,
     Camera_FixedDome, Camera_Bullet, Camera_SpeedDome, Speaker_CeilingMounted_6W, Speaker_WallMounted_10W, Speaker_Horn_15W.
4. 8 family mới (ký hiệu từ block chuẩn công ty + model 3D): Speaker_CeilingMounted_3W, SpeakerEVAC_CeilingMounted_1W / _2W,
   SpeakerEVAC_WallMounted_2W, ZoneMicrophone, WifiAccessPoint_Guestroom, Camera_FixedDome_Type2, Camera_Bullet_Outdoor.
5. FACP: type đổi thành `DeepEnclosure` / `StandardEnclosure` (đã bỏ chữ KeySwitch).
6. Code (add-in RfrSymbol2D, DxfSym), bản vẽ chuẩn, family đã đưa lên GitHub (Git LFS cho .rfa/.dwg/.dxf).

## 4. Việc còn dang dở / chờ quyết định

### 4.1 Chờ người dùng xác nhận (đã đề xuất, CHƯA làm)
- [ ] **Tên type theo diễn giải legend** (vd. `Simplex_RJ45`, `Duplex_RJ45`) thay cho `Type1`. Nhiều family còn type `Type1`.
- [ ] **Tạo sẵn type** cho các biến thể dùng chung ký hiệu (vd. khóa cửa online/offline).
- [ ] **Ký hiệu ổ RJ45**: đỉnh tam giác quay về phía tường.
- [ ] **Bỏ tay xoay ▲▼** và 2 tham số không dùng `SYMBOL L_R OFFSET`, `SYMBOL WALL OFFSET` (vẫn còn trong một số family,
      thấy rõ ở mặt bằng family FlameDetector).

### 4.2 Ký hiệu 2D còn tạm (khung chữ BOX, chưa có block chuẩn công ty) — 27 family
MDF, IDF, FDF, ODF, NetworkRack, TelecomCabinet, CameraController, NetworkVideoRecorder, Computer_CCTV, CCTVCentralUnit,
EmergencyDoorUnit, CarParkBarrier, CarParkBarrier_ControlButton, CarParkBarrier_ManualControl, CarParkBarrier_WithSensor,
CarParkControlUnit, Computer_CarPark, VehicleLoopSensor, IBSSplitter_6Way / _8Way, TD_IBSSplitter_3Way, PATerminalBox,
PAAmplifier, AVDistributionUnit_2Way / _4Way, DoorBell, DoorBellButton_Apartment.
Ba family IntercomHandset (Apartment/Guard/Visitor) dùng ký hiệu tạm `WIP2`. → Cần block chuẩn hoặc người dùng duyệt ký hiệu.

### 4.3 3D chưa thay (vẫn là 3D gốc từ FAMILY EL)
- Các family không nằm trong mục 3.3/3.4 (đầu báo cháy, nút ấn, module, IBS, đầu đọc thẻ, barrier, tủ…) chưa được rà 3D.
- `DataOutlet_Single_FloorMounted`, `TelephoneOutlet_FloorMounted` chưa thay 3D (ổ sàn).

### 4.4 Lỗi nhỏ đã biết
- [ ] `RFR_T_EE_TelecomCabinet`: còn chữ "IBS" thừa.
- [ ] Ký hiệu thiết bị tường đặt trên tường hướng Bắc: chữ bị lộn ngược (do xoay theo tường) — cần cơ chế giữ chữ đứng.
- [ ] Khung bao (bounding box) của Camera_Bullet, Camera_SpeedDome, loa trần lớn hơn phần nhìn thấy (hình ẩn sẵn trong
      model hãng) — hình hiển thị đúng; nếu cần gọn thì làm sạch thêm `RFR_3D_*`.
- [ ] Loa kèn 15W: có một nét mảnh hình chữ V phía trên (có thể là quai treo của model).
- [ ] FACP: tham số Model chạy theo công thức `ModelNumber` → chưa ghi mã HAED23110H1HEUK1 / LHBED23210H1HEUK1.
- [ ] Kiểm tra tự động báo "INSIDE WALL" cho DataOutlet_Single/TelephoneOutlet (module âm tường 25 mm — đúng thực tế),
      SpeakerEVAC_WallMounted_2W (tấm đế ẩn 13 mm) và ControlButton (nét ký hiệu 7 mm) — không phải lỗi.

### 4.5 Project SpringLight - ELV.rvt
- [ ] Bản xem trước (đặt family theo phòng ở BASEMENT 4, view "... - PREVIEW FAMILY 2D", Comments = `RFR_DUYET_2D`) và đổi tên
      type FACP trong project được làm khi Revit mở; **chưa rõ đã lưu hay chưa** — kiểm tra lại khi mở project.
- [ ] **Nạp lại family** vào project (Load Family, ghi đè) cho 26 family đã thay 3D và 8 family mới.
- [ ] `Camera_Bullet` đã **bỏ type `Outdoor_IP65`** (chuyển sang family `Camera_Bullet_Outdoor`) → camera ngoài nhà đã đặt
      trong project phải đổi sang family mới trước khi nạp lại.

### 4.6 Quản lý dữ liệu
- [x] **Nguồn chính là repo** (chốt 01/12/2026). Sửa family trong `G:\01. Github\RFR-ELV-Families\families\`, commit rồi push.
      `Family SUA` trên Google Drive chỉ còn là bản sao cũ (giống repo tại commit `8241e0e`), không sửa ở đó nữa.
- [ ] Job add-in cũ trỏ tới `Family SUA` — các job mới phải trỏ vào thư mục `families/` của repo.
- [ ] Log chạy job (`log2d.txt`, ảnh kiểm tra) nằm ở thư mục tạm của phiên Claude — không lưu lâu dài, không có trong repo.

## 5. Lưu ý khi làm tiếp

- **Không mở thêm phiên Revit** khi người dùng đang mở Revit; add-in chỉ nạp lúc Revit khởi động. Khi chạy job: Revit phải đóng,
  khởi động Revit → bấm **Load Once** (add-in chưa ký) → đợi `job2d.tsv.done` → đóng Revit → gỡ `RfrSymbol2D.addin`.
- DLL bị khóa khi Revit chạy → build ra thư mục mới (`-o out<N>`) rồi chép.
- Ảnh trong Family Editor không phản ánh Visibility (mọi thứ đều hiện) → kiểm tra bằng lệnh `TEST` (project thử + ảnh cận cảnh).
- BIMobject trên Chrome: mỗi tab chỉ tải được 1 file — mở tab mới cho từng file. Tải file cần người dùng duyệt danh sách trước.
- Model face-based: `NEST3D` chế độ `wall` / `ceiling`; model thường: `free` (tự canh x/y/z). Tham số `y` của `wall` là độ dời
  mặt phẳng gắn vào trong tường (dùng để khép khe hở, vd. loa EVAC 2W = 13).
