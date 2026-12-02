-- Migration 025: trip codes like the mock (CH-100), and what a dispatch draft needs to be edited the way engine.js does.
-- No row is added or deleted. Existing trips keep their codes; only new trips take a code from the sequence.
BEGIN;
SET LOCAL lock_timeout = '10s';
SET LOCAL statement_timeout = '30s';

-- Starts above the demo trips (CH-01 … CH-08).
CREATE SEQUENCE public."TripCode_seq" START 100;
REVOKE ALL ON SEQUENCE public."TripCode_seq" FROM PUBLIC, anon, authenticated;
ALTER TABLE public."Trips" ALTER COLUMN "TripCode" SET DEFAULT ('CH-' || nextval('public."TripCode_seq"'));

-- robotsAtPlan of engine.js: robots that were ready when the draft was made. A task may be moved only to one of them,
-- including a robot that got no trip.
ALTER TABLE public."DispatchPlans"
    ADD COLUMN "CandidateRobotIds" uuid[] NOT NULL DEFAULT '{}',
    ADD COLUMN "BaselineLateCount" integer NULL;

-- A scheduled route (waste, cleaning) is a trip without a dispatch plan; its order goes through the same outbox (docs/06 A6).
-- Only widens the CHECK of 021: every current row stays valid.
ALTER TABLE public."RobotCommandOutbox" DROP CONSTRAINT "RobotCommandOutbox_CommandShape_check";
ALTER TABLE public."RobotCommandOutbox" ADD CONSTRAINT "RobotCommandOutbox_CommandShape_check"
    CHECK (
        ("CommandType" = 'DISPATCH_TRIP' AND "TripId" IS NOT NULL
            AND "Topic" ~ '^rmms/v1/[^/]+/order$')
        OR
        ("CommandType" <> 'DISPATCH_TRIP' AND "TripId" IS NULL AND "PlanId" IS NULL
            AND "Topic" ~ '^rmms/v1/[^/]+/command$'
            AND jsonb_typeof("PayloadJson" -> 'commandId') = 'string'
            AND jsonb_typeof("PayloadJson" -> 'command') = 'string'
            AND jsonb_typeof("PayloadJson" -> 'issuedAt') = 'string'
            AND "PayloadJson" ->> 'commandId' = "Id"::text
            AND "PayloadJson" ->> 'command' = "CommandType"));

COMMIT;
