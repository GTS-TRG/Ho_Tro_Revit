# RFR ELV Families

Thư viện family Revit 2025 cho hệ thống điện nhẹ (ELV) và công cụ dùng để dựng chúng.
Tên family/type đặt theo BEP dự án (mục 8.2.4.2): `RFR_T_<Hệ>_<Mô tả>_<Thuộc tính>`.

## Cấu trúc

| Thư mục | Nội dung |
|---|---|
| `families/` | 96 family `RFR_T_*.rfa`: ký hiệu 2D (nét symbolic, kích thước cố định 4,3 mm ở 1:100) chỉ hiện trên mặt bằng, model 3D chỉ hiện trong 3D |
| `families/3D_models/` | 15 model 3D đã làm sạch (`RFR_3D_*.rfa`), lồng (nested) vào các family trên |
| `addin/RfrSymbol2D/` | Add-in Revit chạy theo lô (job file) để dựng ký hiệu, lồng model 3D, kiểm tra |
| `tools/DxfSym/` | Công cụ đọc block CAD chuẩn công ty (DXF) → file đặc tả ký hiệu cho add-in |
| `cad/` | Bản vẽ ký hiệu chuẩn công ty (DWG/DXF) và bảng tra block (`legend/legend.tsv`) |

**Repo này là nguồn chính** của thư viện family: sửa family ở đây rồi commit/push. Thư mục `Family SUA` trên Google Drive chỉ là bản sao cũ.

File `.rfa` và `.dwg` lưu bằng **Git LFS** — cài Git LFS trước khi clone (`git lfs install`).

## Quy ước family

- **Gắn tường:** gốc tọa độ ở mặt phẳng tham chiếu `WallFace` (mặt tường), mặt trước thiết bị hướng −Y, thiết bị nhô ra phía phòng.
- **Gắn trần:** gốc tọa độ ở mặt trần (Z = 0), thiết bị treo xuống −Z; loa âm trần nằm âm vào trần.
- **Ký hiệu 2D:** nét symbolic theo block chuẩn công ty, không co giãn theo tỉ lệ view.
- **3D:** model lồng (nested, không shared), ẩn trên mặt bằng/trần (Visibility: không hiện ở Plan/RCP).

## Add-in RfrSymbol2D

Add-in chạy khi Revit khởi động nếu có file `job2d.tsv` cạnh DLL; xong việc đổi tên thành `job2d.tsv.done` và ghi log vào `log2d.txt`.

Build: `dotnet build addin/RfrSymbol2D/RfrSymbol2D.csproj -c Release` (cần Revit 2025 cài ở đường dẫn mặc định).

Các lệnh trong job (cột cách nhau bằng TAB):

| Lệnh | Tham số | Việc làm |
|---|---|---|
| `SYMBOLS` | file đặc tả ký hiệu | nạp ký hiệu (vd. `symbols_v4.txt`) |
| `MODELSCALE` | 100 | tỉ lệ quy đổi kích thước giấy → model |
| `ANNOTEMPLATE` / `PROJTEMPLATE` | file template | template cho annotation / project thử |
| `FAMILY` | `<rfa> <tên ký hiệu> <wall\|ceiling> [skip]` | vẽ lại ký hiệu 2D, ẩn 3D trên mặt bằng, tạo `WallFace` cho thiết bị tường |
| `CLEAN3D` | `<rfa gốc> <rfa sạch> <type giữ lại> <mẫu tên cần xóa\|-> <thư mục ảnh>` | làm sạch model tải về: 1 type, bỏ vùng phủ/nón tầm nhìn/chú thích |
| `NEST3D` | `<rfa đích> <family lồng giữ lại\|-> <model\|type\|wall/ceiling/free\|x\|y\|z\|góc;...> <thư mục ảnh>` | thay 3D cũ bằng model lồng, ẩn trên mặt bằng |
| `RENAMETYPE` | `<rfa> cũ=mới=mã;...` | đổi tên type |
| `DELTYPE` | `<rfa> <type>` | xóa type |
| `INSPECT` | `<rfa> <thư mục ảnh>` | ghi cấu trúc, kích thước 3D, xuất ảnh 3D |
| `TEST` | `<rvt ra> <thư mục ảnh>` | dựng project thử, kiểm tra thiết bị tường, xuất mặt bằng/trần/3D và ảnh cận cảnh |

## DxfSym

```
DxfSym catalog <dxf> <outDir>              # ảnh tổng hợp các block để chọn ký hiệu
DxfSym spec <dxf> <mapping.tsv> <out.txt>  # sinh file đặc tả ký hiệu cho add-in
```

`mapping*.tsv`: `family <TAB> block CAD <TAB> phía tường (top/bottom/left/right/none) <TAB> kích thước mm`.

## Nguồn model 3D

Model 3D trong `families/3D_models/` được làm sạch từ model tải trên BIMobject (đã bỏ type thừa, vùng phủ âm thanh, nón tầm nhìn camera, chú thích). Chỉ dùng hình 3D, không mang thông tin hãng vào family.
