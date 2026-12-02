-- Migration 024: short public codes (NV-, YC-, NH-, DR-), raw text of import rows, hospital file of a draft,
-- and the catalogue order of the frontend. No row is added or deleted; only the new "SortOrder" columns are filled.
-- Sequences start above the demo data (NV-0111, YC-0047, NH-002) and the codes of the sample rows (YC-0109).
BEGIN;
SET LOCAL lock_timeout = '10s';
SET LOCAL statement_timeout = '30s';

CREATE SEQUENCE public."MissionCode_seq" START 1000;
CREATE SEQUENCE public."RequestCode_seq" START 1000;
CREATE SEQUENCE public."ImportCode_seq" START 100;
CREATE SEQUENCE public."ImportDraftCode_seq" START 100;
REVOKE ALL ON SEQUENCE public."MissionCode_seq", public."RequestCode_seq", public."ImportCode_seq", public."ImportDraftCode_seq"
    FROM PUBLIC, anon, authenticated;

-- "Quantity" and "Priority" cannot hold a wrong value such as 0, which the preview table must show as typed.
ALTER TABLE public."BatchRows"
    ADD COLUMN "QuantityText" varchar(50) NULL,
    ADD COLUMN "PriorityText" varchar(50) NULL;

-- A hospital file is marked as imported only when the draft is committed.
ALTER TABLE public."Batches"
    ADD COLUMN "HospitalFileId" uuid NULL,
    ADD CONSTRAINT "Batches_HospitalFileId_fkey" FOREIGN KEY ("HospitalFileId") REFERENCES public."HospitalFiles" ("Id") ON DELETE RESTRICT;
CREATE INDEX "Batches_HospitalFileId_idx" ON public."Batches" ("HospitalFileId");

ALTER TABLE public."Items" ADD COLUMN "SortOrder" integer NOT NULL DEFAULT 1000;
ALTER TABLE public."Locations" ADD COLUMN "SortOrder" integer NOT NULL DEFAULT 1000;
ALTER TABLE public."MissionTypes" ADD COLUMN "SortOrder" integer NOT NULL DEFAULT 1000;
ALTER TABLE public."RobotTypes" ADD COLUMN "SortOrder" integer NOT NULL DEFAULT 1000;

UPDATE public."RobotTypes" x SET "SortOrder" = o.n::integer FROM unnest(ARRAY[
    'MED_CART', 'SUPPLY_CART', 'WASTE_CART', 'CLEAN_BOT']) WITH ORDINALITY AS o(code, n)
WHERE x."TypeCode" = o.code;
UPDATE public."MissionTypes" x SET "SortOrder" = o.n::integer FROM unnest(ARRAY[
    'MEDICINE_DELIVERY', 'SUPPLY_DELIVERY', 'SPECIMEN_TRANSPORT', 'WASTE_COLLECTION', 'CORRIDOR_CLEANING']) WITH ORDINALITY AS o(code, n)
WHERE x."Code" = o.code;
UPDATE public."Items" x SET "SortOrder" = o.n::integer FROM unnest(ARRAY[
    'TH-PARA', 'TH-AMOX', 'TH-CEFT', 'TH-NACL', 'TH-INSU', 'TH-NORA', 'TH-SALB', 'XN-MAU', 'XN-KHIMAU', 'XN-NTIEU',
    'VT-GANG-S', 'VT-GANG-M', 'VT-GAC', 'VT-BOM5', 'VT-TBANG', 'VT-KTRANG']) WITH ORDINALITY AS o(code, n)
WHERE x."Code" = o.code;
UPDATE public."Locations" x SET "SortOrder" = o.n::integer FROM unnest(ARRAY[
    'F2-PHARM', 'F2-WARD-A', 'F2-WARD-B', 'F2-PEDS', 'F2-ICU', 'F2-CARD', 'F2-STORE', 'F2-BLOOD', 'F2-LAB', 'F2-SURG',
    'F2-RESP', 'F2-WASTE', 'F2-CS-PH', 'F2-CS-ST', 'F2-CS-WS', 'F2-CLEAN', 'F2-WP-1', 'F2-WP-2', 'F2-WP-3', 'F2-WP-4',
    'F2-WP-5', 'F2-COR-1', 'F2-COR-2', 'F2-COR-3', 'F2-COR-4']) WITH ORDINALITY AS o(code, n)
WHERE x."Code" = o.code;
UPDATE public."Locations" x SET "SortOrder" = o.n::integer FROM unnest(ARRAY[
    'F3-SURG-A', 'F3-SURG-B', 'F3-PHARM', 'F3-OBS', 'F3-ENT', 'F3-ORTHO', 'F3-OR', 'F3-RECOV', 'F3-STORE', 'F3-ENDO',
    'F3-XRAY', 'F3-WASTE', 'F3-CS-PH', 'F3-CS-ST', 'F3-CS-WS', 'F3-CLEAN', 'F3-WP-1', 'F3-WP-2', 'F3-WP-3', 'F3-WP-4',
    'F3-WP-5', 'F3-COR-1', 'F3-COR-2', 'F3-COR-3', 'F3-COR-4']) WITH ORDINALITY AS o(code, n)
WHERE x."Code" = o.code;

COMMIT;
