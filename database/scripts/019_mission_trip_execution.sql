-- Migration 019: trip kind, plan link, split parts, return/fail tracking, stop timers,
-- robot compartments (docs/06 6.3 #19) and delivery attempts.
BEGIN;
SET LOCAL lock_timeout = '10s';
SET LOCAL statement_timeout = '30s';

CREATE TYPE public.trip_kind AS ENUM ('DELIVERY', 'REASSIGN', 'WASTE', 'CLEAN');
CREATE TYPE public.compartment_state AS ENUM ('EMPTY', 'LOADED', 'FAILED_ONBOARD');

ALTER TABLE public."Trips"
    ADD COLUMN "Kind" public.trip_kind NOT NULL DEFAULT 'DELIVERY',
    ADD COLUMN "PlanId" uuid NULL,
    ADD CONSTRAINT "Trips_PlanId_fkey" FOREIGN KEY ("PlanId") REFERENCES public."DispatchPlans" ("Id") ON DELETE RESTRICT;
CREATE INDEX "Trips_PlanId_idx" ON public."Trips" ("PlanId");

-- Classify trips that already exist (no row on the 2026-11-30 copy).
UPDATE public."Trips" SET "Kind" = 'REASSIGN' WHERE "ReplacesTripId" IS NOT NULL;
UPDATE public."Trips" t
SET "Kind" = CASE mt."Code" WHEN 'WASTE_COLLECTION' THEN 'WASTE'::public.trip_kind ELSE 'CLEAN'::public.trip_kind END
FROM public."Missions" m JOIN public."MissionTypes" mt ON mt."Id" = m."MissionTypeId"
WHERE m."TripId" = t."Id" AND mt."Code" IN ('WASTE_COLLECTION', 'CORRIDOR_CLEANING');

ALTER TABLE public."Missions"
    ADD COLUMN "PartNo" integer NOT NULL DEFAULT 1,
    ADD COLUMN "PartCount" integer NOT NULL DEFAULT 1,
    ADD COLUMN "FailCount" integer NOT NULL DEFAULT 0,
    ADD COLUMN "OnboardSince" timestamptz NULL,
    ADD COLUMN "ReturnedAt" timestamptz NULL,
    ADD COLUMN "Version" bigint NOT NULL DEFAULT 1,
    ADD CONSTRAINT "Missions_Part_check" CHECK ("PartNo" >= 1 AND "PartCount" >= "PartNo"),
    ADD CONSTRAINT "Missions_FailCount_check" CHECK ("FailCount" >= 0),
    ADD CONSTRAINT "Missions_Version_check" CHECK ("Version" > 0);
COMMENT ON COLUMN public."Missions"."OnboardSince" IS 'Set while the cargo is physically on the robot; cleared when delivered or returned.';

ALTER TABLE public."TripStops"
    ADD COLUMN "WaitDeadlineAt" timestamptz NULL,
    ADD COLUMN "GraceDeadlineAt" timestamptz NULL,
    ADD COLUMN "DepartAfterAt" timestamptz NULL;
COMMENT ON COLUMN public."TripStops"."WaitDeadlineAt" IS 'A1/A5: end of the pickup or delivery wait. Survives backend restarts.';
COMMENT ON COLUMN public."TripStops"."GraceDeadlineAt" IS 'A1: end of the 120 s the Operator has to choose.';
COMMENT ON COLUMN public."TripStops"."DepartAfterAt" IS 'A2: robot leaves 15 s after the compartment is empty.';

CREATE TABLE public."RobotCompartments"
(
    "RobotId" uuid NOT NULL,
    "SlotNo" integer NOT NULL,
    "State" public.compartment_state NOT NULL DEFAULT 'EMPTY',
    "SensorOccupied" boolean NULL,
    "WeightKg" numeric(10,3) NULL,
    "MissionId" uuid NULL,
    "TripId" uuid NULL,
    "UpdatedAt" timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT "RobotCompartments_pkey" PRIMARY KEY ("RobotId", "SlotNo"),
    CONSTRAINT "RobotCompartments_SlotNo_check" CHECK ("SlotNo" >= 1),
    CONSTRAINT "RobotCompartments_WeightKg_check" CHECK ("WeightKg" IS NULL OR "WeightKg" >= 0),
    CONSTRAINT "RobotCompartments_RobotId_fkey" FOREIGN KEY ("RobotId") REFERENCES public."Robots" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "RobotCompartments_MissionId_fkey" FOREIGN KEY ("MissionId") REFERENCES public."Missions" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "RobotCompartments_TripId_fkey" FOREIGN KEY ("TripId") REFERENCES public."Trips" ("Id") ON DELETE RESTRICT
);
CREATE INDEX "RobotCompartments_MissionId_idx" ON public."RobotCompartments" ("MissionId");
COMMENT ON TABLE public."RobotCompartments" IS 'Last known state of each compartment, updated from the MQTT event topic.';

CREATE TABLE public."MissionDeliveryAttempts"
(
    "Id" uuid NOT NULL,
    "MissionId" uuid NOT NULL,
    "AttemptNo" integer NOT NULL,
    "TripId" uuid NULL,
    "RobotId" uuid NULL,
    "SlotNo" integer NULL,
    "ReleasedAt" timestamptz NULL,
    "ArrivedAt" timestamptz NULL,
    "ConfirmedAt" timestamptz NULL,
    "ConfirmMode" varchar(20) NULL,
    "WaitSeconds" integer NULL,
    "TimeoutSeconds" integer NULL,
    "WeightKg" numeric(10,3) NULL,
    "FailNote" varchar(500) NULL,
    "ReturnedAt" timestamptz NULL,
    "CreatedAt" timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT "MissionDeliveryAttempts_pkey" PRIMARY KEY ("Id"),
    CONSTRAINT "MissionDeliveryAttempts_MissionId_AttemptNo_key" UNIQUE ("MissionId", "AttemptNo"),
    CONSTRAINT "MissionDeliveryAttempts_AttemptNo_check" CHECK ("AttemptNo" >= 1),
    CONSTRAINT "MissionDeliveryAttempts_ConfirmMode_check" CHECK ("ConfirmMode" IS NULL OR "ConfirmMode" IN ('SENSOR', 'BUTTON', 'OPERATOR', 'HUMAN', 'TIMEOUT')),
    CONSTRAINT "MissionDeliveryAttempts_MissionId_fkey" FOREIGN KEY ("MissionId") REFERENCES public."Missions" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "MissionDeliveryAttempts_TripId_fkey" FOREIGN KEY ("TripId") REFERENCES public."Trips" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "MissionDeliveryAttempts_RobotId_fkey" FOREIGN KEY ("RobotId") REFERENCES public."Robots" ("Id") ON DELETE RESTRICT
);
COMMENT ON TABLE public."MissionDeliveryAttempts" IS 'One row per delivery attempt, including failed ones (mock: task.confirm and task.fails).';

ALTER TABLE public."RobotCompartments" ENABLE ROW LEVEL SECURITY;
ALTER TABLE public."MissionDeliveryAttempts" ENABLE ROW LEVEL SECURITY;
REVOKE ALL ON TABLE public."RobotCompartments", public."MissionDeliveryAttempts" FROM PUBLIC, anon, authenticated;

COMMIT;
