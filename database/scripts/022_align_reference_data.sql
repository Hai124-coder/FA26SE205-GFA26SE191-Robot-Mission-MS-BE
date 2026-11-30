-- Migration 022: one-off correction of seeded reference data to match the frontend (docs/06 A7, 2.5).
-- Data only. Every UPDATE is guarded by the old value, so Admin edits are kept and an empty database is
-- left untouched. Ids do not change, so no foreign key is affected.
BEGIN;
SET LOCAL client_encoding = 'UTF8';
SET LOCAL lock_timeout = '10s';
SET LOCAL statement_timeout = '30s';

-- 1. Location and map node codes. Nodes are renamed only inside maps created by the old Seeder.
CREATE TEMP TABLE code_map ON COMMIT DROP AS
SELECT f || '-' || o AS old_code, f || '-' || n AS new_code
FROM unnest(ARRAY['F2', 'F3']) f
CROSS JOIN (VALUES
    ('CHARGE-MED', 'CS-PH'), ('CHARGE-SUP', 'CS-ST'), ('CHARGE-WASTE', 'CS-WS'),
    ('WASTE-01', 'WP-1'), ('WASTE-02', 'WP-2'), ('WASTE-03', 'WP-3'), ('WASTE-04', 'WP-4'), ('WASTE-05', 'WP-5'),
    ('CORRIDOR-01', 'COR-1'), ('CORRIDOR-02', 'COR-2'), ('CORRIDOR-03', 'COR-3'), ('CORRIDOR-04', 'COR-4')
) AS v(o, n);

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM public."Locations" a JOIN code_map m ON a."Code" = m.old_code
               JOIN public."Locations" b ON b."Code" = m.new_code) THEN
        RAISE EXCEPTION 'Old and new location codes both exist. Review manually.';
    END IF;
    IF EXISTS (SELECT 1 FROM public."Locations" l JOIN code_map m ON l."MapNodeCode" = m.old_code
               WHERE NOT EXISTS (SELECT 1 FROM public."MapVersions" v WHERE v."ZoneId" = l."ZoneId"
                                 AND v."Status" = 'PUBLISHED' AND v."SourceJson" ? 'seed')) THEN
        RAISE EXCEPTION 'Old location codes point to a map that is not the seed map. Review manually.';
    END IF;
END $$;

UPDATE public."MapNodes" n SET "Code" = m.new_code
FROM code_map m, public."MapVersions" v
WHERE n."Code" = m.old_code AND v."Id" = n."MapVersionId" AND v."SourceJson" ? 'seed';

UPDATE public."Locations" l
SET "Code" = m.new_code,
    "MapNodeCode" = CASE WHEN l."MapNodeCode" = m.old_code THEN m.new_code ELSE l."MapNodeCode" END
FROM code_map m WHERE l."Code" = m.old_code;

-- 2. Location names (only where the Seeder's old name is still in place).
UPDATE public."Locations" l SET "Name" = v.new_name
FROM (VALUES
    ('F2-CS-PH', 'Trạm sạc xe thuốc', 'Sạc · Phòng thuốc'), ('F2-CS-ST', 'Trạm sạc xe vật tư', 'Sạc · Kho vật tư'),
    ('F2-CS-WS', 'Trạm sạc xe gom rác', 'Sạc · Trạm rác'), ('F2-CLEAN', 'Trạm robot lau', 'Trạm CLEAN cuối hành lang'),
    ('F2-WP-1', 'Điểm gom rác 1', 'Rác · Nội A'), ('F2-WP-2', 'Điểm gom rác 2', 'Rác · Nội B'),
    ('F2-WP-3', 'Điểm gom rác 3', 'Rác · Nhi'), ('F2-WP-4', 'Điểm gom rác 4', 'Rác · Hồi sức'),
    ('F2-WP-5', 'Điểm gom rác 5', 'Rác · Ngoại'),
    ('F2-COR-1', 'Đoạn hành lang 1', 'Hành lang đoạn 1'), ('F2-COR-2', 'Đoạn hành lang 2', 'Hành lang đoạn 2'),
    ('F2-COR-3', 'Đoạn hành lang 3', 'Hành lang đoạn 3'), ('F2-COR-4', 'Đoạn hành lang 4', 'Hành lang đoạn 4'),
    ('F3-CS-PH', 'Trạm sạc xe thuốc', 'Sạc · Phòng thuốc'), ('F3-CS-ST', 'Trạm sạc xe vật tư', 'Sạc · Kho vật tư'),
    ('F3-CS-WS', 'Trạm sạc xe gom rác', 'Sạc · Trạm rác'), ('F3-CLEAN', 'Trạm robot lau', 'Trạm CLEAN đầu hành lang'),
    ('F3-WP-1', 'Điểm gom rác 1', 'Rác · Ngoại A'), ('F3-WP-2', 'Điểm gom rác 2', 'Rác · Ngoại B'),
    ('F3-WP-3', 'Điểm gom rác 3', 'Rác · Sản'), ('F3-WP-4', 'Điểm gom rác 4', 'Rác · CTCH'),
    ('F3-WP-5', 'Điểm gom rác 5', 'Rác · Phòng mổ'),
    ('F3-COR-1', 'Đoạn hành lang 1', 'Hành lang đoạn 1'), ('F3-COR-2', 'Đoạn hành lang 2', 'Hành lang đoạn 2'),
    ('F3-COR-3', 'Đoạn hành lang 3', 'Hành lang đoạn 3'), ('F3-COR-4', 'Đoạn hành lang 4', 'Hành lang đoạn 4')
) AS v(code, old_name, new_name)
WHERE l."Code" = v.code AND l."Name" = v.old_name;

UPDATE public."ChargingStations" s SET "Name" = split_part(l."Code", '-', 1) || ' – ' || l."Name"
FROM public."Locations" l
WHERE l."Id" = s."LocationId"
  AND s."Name" IN (split_part(l."Code", '-', 1) || ' – Trạm sạc xe thuốc', split_part(l."Code", '-', 1) || ' – Trạm sạc xe vật tư',
                   split_part(l."Code", '-', 1) || ' – Trạm sạc xe gom rác', split_part(l."Code", '-', 1) || ' – Trạm robot lau');

-- 3. Floors. The frontend takes the short name from the text before ' — ' (em dash).
UPDATE public."Zones" z SET "Name" = v.new_name
FROM (VALUES ('F2', 'Tầng 2 – Khối Nội', 'Tầng 2 — Khối Nội'), ('F3', 'Tầng 3 – Khối Ngoại', 'Tầng 3 — Khối Ngoại')) AS v(code, old_name, new_name)
WHERE z."Code" = v.code AND z."Name" = v.old_name;
UPDATE public."Zones" z SET "Description" = v.d
FROM (VALUES ('F2', 'Nội tổng hợp, Nhi, Hồi sức, Tim mạch'), ('F3', 'Ngoại, Sản, Tai Mũi Họng, Chấn thương chỉnh hình')) AS v(code, d)
WHERE z."Code" = v.code AND (z."Description" IS NULL OR z."Description" LIKE 'RMMS development reference seed%');

-- 4. Robot types: the description was the Seeder marker; litres for the cleaning robot.
UPDATE public."RobotTypes" t SET "Description" = v.d
FROM (VALUES ('MED_CART', 'Giao thuốc và chở mẫu xét nghiệm'), ('SUPPLY_CART', 'Giao vật tư y tế'),
             ('WASTE_CART', 'Gom rác theo lịch, không gom đồ vải bẩn'), ('CLEAN_BOT', 'Lau hành lang theo lịch')) AS v(code, d)
WHERE t."TypeCode" = v.code AND (t."Description" IS NULL OR t."Description" LIKE 'RMMS development reference seed%');
UPDATE public."RobotTypes" SET "PayloadUnit" = 'L' WHERE "TypeCode" = 'CLEAN_BOT' AND "MaxPayloadKg" IS NULL;

-- 5. Items that differ from engine.js.
UPDATE public."Items" SET "Name" = 'Ceftriaxone 1 g (tiêm)' WHERE "Code" = 'TH-CEFT' AND "Name" = 'Ceftriaxone 1 g';
UPDATE public."Items" SET "Packaging" = 'bút 3 ml, kèm túi giữ lạnh' WHERE "Code" = 'TH-INSU' AND "Packaging" = 'bút 3 ml kèm túi giữ lạnh';
UPDATE public."Items" SET "CapacityLimitReason" = 'VOLUME' WHERE "Code" = 'VT-TBANG' AND "CapacityLimitReason" = 'POLICY';

-- 6. Low-battery threshold shown by the frontend is 20 %.
UPDATE public."SystemSettings" SET "Value" = '20', "UpdatedAt" = now() WHERE "Key" = 'Battery.WarningPercent' AND "Value" = '15';

-- 7. Scheduled mission types do not wait for a department. The old Seeder sent 0 but EF replaced it by the defaults.
UPDATE public."MissionTypes" SET "DepartDelaySec" = 0, "WaitTimeoutSec" = 0
WHERE "Code" IN ('WASTE_COLLECTION', 'CORRIDOR_CLEANING') AND "Mode" = 'SCHEDULE' AND "DepartDelaySec" = 10 AND "WaitTimeoutSec" = 180;

COMMIT;
