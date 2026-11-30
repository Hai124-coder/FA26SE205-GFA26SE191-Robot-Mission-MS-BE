-- Migration 017: catalogue and map data the frontend shows (engine.js LOCS, RTYPE, ITEMS0, MTYPE).
-- Additive: every column is nullable or has a default, so existing INSERTs keep working.
-- Map unit: metres, x to the east, y to the NORTH, origin bottom-left (same as Simulator-AI map/F2.json).
BEGIN;
SET LOCAL lock_timeout = '10s';
SET LOCAL statement_timeout = '30s';

ALTER TABLE public."Locations"
    ADD COLUMN "RectX" double precision NULL,
    ADD COLUMN "RectY" double precision NULL,
    ADD COLUMN "RectW" double precision NULL,
    ADD COLUMN "RectH" double precision NULL,
    ADD CONSTRAINT "Locations_Rect_check" CHECK (
        num_nulls("RectX", "RectY", "RectW", "RectH") = 4
        OR (num_nulls("RectX", "RectY", "RectW", "RectH") = 0 AND "RectW" > 0 AND "RectH" > 0));
COMMENT ON COLUMN public."Locations"."RectX" IS 'Left edge of the room in metres; NULL for points (charger, waste point, corridor).';
COMMENT ON COLUMN public."Locations"."RectY" IS 'BOTTOM edge of the room in metres (y grows to the north).';

ALTER TABLE public."MapVersions" ADD COLUMN "CorridorY" double precision NULL;

ALTER TABLE public."RobotTypes"
    ADD COLUMN "PayloadUnit" varchar(5) NOT NULL DEFAULT 'kg',
    ADD COLUMN "SlotLiters" integer NULL,
    ADD CONSTRAINT "RobotTypes_PayloadUnit_check" CHECK ("PayloadUnit" IN ('kg', 'L')),
    ADD CONSTRAINT "RobotTypes_SlotLiters_check" CHECK ("SlotLiters" IS NULL OR "SlotLiters" > 0);
COMMENT ON COLUMN public."RobotTypes"."PayloadUnit" IS 'Unit of MaxPayloadKg. CLEAN_BOT carries 12 L of water, so the value is litres there.';

ALTER TABLE public."Items" ADD COLUMN "CapacityLimitNote" varchar(100) NULL;
ALTER TABLE public."MissionTypes" ADD COLUMN "Description" varchar(500) NULL;
ALTER TABLE public."Robots" ADD COLUMN "Note" varchar(500) NULL;

COMMIT;
