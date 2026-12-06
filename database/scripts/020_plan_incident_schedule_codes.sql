-- Migration 020: public codes (docs/06 6.3 #8), AI scores, incident assignee and replacement robot.
-- Codes come from sequence defaults, so existing INSERTs that do not know them keep working.
-- Sequences start at 100: 1-99 is reserved for the demo data of the Seeder.
-- Enum value first, in its own transaction (same pattern as 011). Mock incidents.js has action FAIL.
BEGIN;
ALTER TYPE public.incident_action ADD VALUE IF NOT EXISTS 'FAIL';
COMMIT;

BEGIN;
SET LOCAL lock_timeout = '10s';
SET LOCAL statement_timeout = '30s';

CREATE SEQUENCE public."PlanCode_seq" START 100;
CREATE SEQUENCE public."AlertCode_seq" START 100;
CREATE SEQUENCE public."ScheduleCode_seq" START 100;
CREATE SEQUENCE public."HospitalFileCode_seq" START 100;
REVOKE ALL ON SEQUENCE public."PlanCode_seq", public."AlertCode_seq", public."ScheduleCode_seq", public."HospitalFileCode_seq"
    FROM PUBLIC, anon, authenticated;

ALTER TABLE public."DispatchPlans"
    ADD COLUMN "PlanCode" varchar(20) NOT NULL DEFAULT ('L-' || nextval('public."PlanCode_seq"')),
    ADD COLUMN "Score" numeric(14,4) NULL,
    ADD COLUMN "BaselineScore" numeric(14,4) NULL,
    ADD COLUMN "LateMinutes" numeric(10,2) NULL,
    ADD COLUMN "BaselineLateMinutes" numeric(10,2) NULL,
    ADD CONSTRAINT "DispatchPlans_PlanCode_key" UNIQUE ("PlanCode");
ALTER TABLE public."DispatchPlanTasks" ADD COLUMN "Explanation" varchar(1000) NULL;

ALTER TABLE public."Alerts"
    ADD COLUMN "AlertCode" varchar(20) NOT NULL DEFAULT ('SC-' || nextval('public."AlertCode_seq"')),
    ADD COLUMN "AssignedToUserId" uuid NULL,
    ADD COLUMN "AssignedToName" varchar(200) NULL,
    ADD COLUMN "AssignedAt" timestamptz NULL,
    ADD COLUMN "ReplacementRobotId" uuid NULL,
    ADD COLUMN "Version" bigint NOT NULL DEFAULT 1,
    ADD CONSTRAINT "Alerts_AlertCode_key" UNIQUE ("AlertCode"),
    ADD CONSTRAINT "Alerts_Version_check" CHECK ("Version" > 0),
    ADD CONSTRAINT "Alerts_AssignedToUserId_fkey" FOREIGN KEY ("AssignedToUserId") REFERENCES public."Users" ("Id") ON DELETE RESTRICT,
    ADD CONSTRAINT "Alerts_ReplacementRobotId_fkey" FOREIGN KEY ("ReplacementRobotId") REFERENCES public."Robots" ("Id") ON DELETE RESTRICT;

ALTER TABLE public."MissionSchedules"
    ADD COLUMN "ScheduleCode" varchar(20) NOT NULL DEFAULT ('LD-' || nextval('public."ScheduleCode_seq"')),
    ADD CONSTRAINT "MissionSchedules_ScheduleCode_key" UNIQUE ("ScheduleCode");

ALTER TABLE public."HospitalFiles"
    ADD COLUMN "FileCode" varchar(20) NOT NULL DEFAULT ('FILE-' || nextval('public."HospitalFileCode_seq"')),
    ADD COLUMN "RowCount" integer NULL,
    ADD CONSTRAINT "HospitalFiles_FileCode_key" UNIQUE ("FileCode"),
    ADD CONSTRAINT "HospitalFiles_RowCount_check" CHECK ("RowCount" IS NULL OR "RowCount" >= 0);

COMMIT;
