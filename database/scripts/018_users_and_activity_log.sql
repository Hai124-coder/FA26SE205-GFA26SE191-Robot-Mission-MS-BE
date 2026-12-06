-- Migration 018: soft delete, fixed Admin, case-insensitive username, and floor-aware activity log.
BEGIN;
SET LOCAL lock_timeout = '10s';
SET LOCAL statement_timeout = '30s';

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM public."Users" GROUP BY lower("Username") HAVING count(*) > 1) THEN
        RAISE EXCEPTION 'Usernames differing only by letter case exist. Resolve them before migration 018.';
    END IF;
END $$;

ALTER TABLE public."Users"
    ADD COLUMN "DeletedAt" timestamptz NULL,
    ADD COLUMN "IsFixed" boolean NOT NULL DEFAULT false;
CREATE UNIQUE INDEX "Users_Username_lower_key" ON public."Users" (lower("Username"));
CREATE UNIQUE INDEX "Users_OneFixed_key" ON public."Users" ("IsFixed") WHERE "IsFixed";
COMMENT ON COLUMN public."Users"."IsFixed" IS 'Built-in Administrator: cannot be deleted, locked or given another role.';

ALTER TABLE public."ActivityLogs"
    ADD COLUMN "ZoneId" uuid NULL,
    ADD COLUMN "EventKind" varchar(30) NULL,
    ADD COLUMN "DisplayText" varchar(1000) NULL,
    ADD CONSTRAINT "ActivityLogs_ZoneId_fkey" FOREIGN KEY ("ZoneId") REFERENCES public."Zones" ("Id") ON DELETE RESTRICT;
CREATE INDEX "ActivityLogs_ZoneId_Timestamp_idx" ON public."ActivityLogs" ("ZoneId", "Timestamp" DESC);

COMMIT;
