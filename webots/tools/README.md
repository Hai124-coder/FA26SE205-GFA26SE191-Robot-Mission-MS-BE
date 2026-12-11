# Build World Tool

Script Python để chuyển đổi map JSON từ backend thành file Webots world (.wbt).

## Yêu cầu

```bash
python 3.8+
```

## Cách dùng

```bash
python build_world.py --input <path_to_json> --output <path_to_wbt>
```

### Ví dụ

```bash
python build_world.py --input ../maps/hospital_f2_test_map.json --output ../worlds/hospital_f2_demo.wbt
```

## Format JSON Input

```json
{
  "widthM": 4.0,
  "heightM": 4.0,
  "nodes": [
    {
      "code": "F2-PHARM",
      "nodeType": "STOP",
      "x": 2.5,
      "y": 2.0
    }
  ],
  "edges": [
    {
      "from": "F2-PHARM",
      "to": "F2-ICU",
      "distanceMeters": 0.6,
      "isBidirectional": true
    }
  ]
}
```

## Output

Script tạo file Webots world (.wbt) với:
- Floor arena theo kích thước widthM × heightM
- Nodes hiển thị dưới dạng Cylinder
  - Màu xanh dương: Charger stations
  - Màu đỏ: Các node khác (Stop, Waypoint)
- Edges hiển thị dưới dạng Box nối giữa các nodes

## Lấy JSON từ Backend

Backend có MapSeeder.cs để tạo map và có thể export ra JSON:

```bash
dotnet run --project RobotMissionMS.Seeder -- --export-maps
```

Sẽ tạo F2.json và F3.json trong thư mục gốc project.
