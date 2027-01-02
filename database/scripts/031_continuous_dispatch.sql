-- Migration 031: continuous dispatch. A robot takes its next trip by itself when it is ready (BR-14, BR-52).
-- 1. The Operator can pause a floor, hold a mission back or give it to one robot.
-- 2. Two priorities are left, NORMAL and URGENT. What was HIGH becomes NORMAL.
-- 3. A deadline is an appointment: the goods arrive between EarlyMinutes before and GraceSeconds after it.
-- 4. What the AI would do next is no longer stored as a draft plan: only trips that left are plans.
-- A value that the Administrator chose is kept.
BEGIN;
SET LOCAL lock_timeout = '10s';
SET LOCAL statement_timeout = '60s';

ALTER TABLE public."Zones"
    ADD COLUMN IF NOT EXISTS "DispatchPausedAt" timestamp with time zone NULL,
    ADD COLUMN IF NOT EXISTS "DispatchPausedByUserId" uuid NULL REFERENCES public."Users" ("Id") ON DELETE SET NULL;
COMMENT ON COLUMN public."Zones"."DispatchPausedAt" IS 'Set: robots of the floor wait at their station until the Operator sends them.';

ALTER TABLE public."Missions"
    ADD COLUMN IF NOT EXISTS "HeldAt" timestamp with time zone NULL,
    ADD COLUMN IF NOT EXISTS "PinnedRobotId" uuid NULL REFERENCES public."Robots" ("Id") ON DELETE SET NULL;
COMMENT ON COLUMN public."Missions"."HeldAt" IS 'Set: the Operator keeps the mission in the queue, no robot takes it.';
COMMENT ON COLUMN public."Missions"."PinnedRobotId" IS 'The robot the Operator chose for this mission; cleared when it leaves.';

-- Average time until the missions of the queue are delivered, as planned when the robot left, and the same with first come, first served.
ALTER TABLE public."DispatchPlans"
    ADD COLUMN IF NOT EXISTS "AverageDeliverySec" integer NULL,
    ADD COLUMN IF NOT EXISTS "BaselineAverageDeliverySec" integer NULL;

UPDATE public."DispatchPlans" SET "Status" = 'DISCARDED', "DiscardedAt" = now() WHERE "Status" = 'DRAFT';

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_enum e JOIN pg_type t ON t.oid = e.enumtypid
               WHERE t.typnamespace = 'public'::regnamespace AND t.typname = 'mission_priority' AND e.enumlabel = 'HIGH') THEN
        ALTER TABLE public."Missions" ALTER COLUMN "Priority" DROP DEFAULT;
        ALTER TYPE public.mission_priority RENAME TO mission_priority_old;
        CREATE TYPE public.mission_priority AS ENUM ('NORMAL', 'URGENT');
        ALTER TABLE public."Missions" ALTER COLUMN "Priority" TYPE public.mission_priority
            USING (CASE "Priority"::text WHEN 'HIGH' THEN 'NORMAL' ELSE "Priority"::text END)::public.mission_priority;
        ALTER TABLE public."DispatchPlanTasks" ALTER COLUMN "Priority" TYPE public.mission_priority
            USING (CASE "Priority"::text WHEN 'HIGH' THEN 'NORMAL' ELSE "Priority"::text END)::public.mission_priority;
        ALTER TABLE public."BatchRows" ALTER COLUMN "Priority" TYPE public.mission_priority
            USING (CASE "Priority"::text WHEN 'HIGH' THEN 'NORMAL' ELSE "Priority"::text END)::public.mission_priority;
        ALTER TABLE public."Missions" ALTER COLUMN "Priority" SET DEFAULT 'NORMAL'::public.mission_priority;
        DROP TYPE public.mission_priority_old;
    END IF;
END $$;

DELETE FROM public."SystemSettings" WHERE "Key" IN ('Queue.HighPriority', 'Scheduler.HighWeight', 'Scheduler.HighDueMinutes');
UPDATE public."SystemSettings" SET "Value" = '300', "UpdatedAt" = now() WHERE "Key" = 'Scheduler.GraceSeconds' AND "Value" = '60';
UPDATE public."SystemSettings" SET "Value" = '60', "UpdatedAt" = now() WHERE "Key" = 'Scheduler.NormalDueMinutes' AND "Value" = '180';
INSERT INTO public."SystemSettings" ("Key", "Value", "Description", "UpdatedAt")
VALUES
    ('Scheduler.EarlyMinutes', '10', 'a mission with an appointment arrives at most this many minutes before it', now()),
    ('Scheduler.GatherSeconds', '15', 'a free robot waits this long after the first order before it leaves, URGENT orders do not wait', now())
ON CONFLICT ("Key") DO NOTHING;

COMMIT;
