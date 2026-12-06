-- Migration 021: accept RETURNING telemetry (docs/06 A5) and the remaining robot commands.
-- Only widens existing CHECK constraints; every current row stays valid.
BEGIN;
SET LOCAL lock_timeout = '10s';
SET LOCAL statement_timeout = '30s';

ALTER TABLE public."TelemetrySnapshots" DROP CONSTRAINT "TelemetrySnapshots_ReportedStatus_check";
ALTER TABLE public."TelemetrySnapshots" ADD CONSTRAINT "TelemetrySnapshots_ReportedStatus_check"
    CHECK ("ReportedStatus" IS NULL OR "ReportedStatus" IN ('IDLE', 'MOVING', 'AT_STOP', 'RETURNING', 'CHARGING', 'ERROR'));

ALTER TABLE public."RobotCommandOutbox" DROP CONSTRAINT "RobotCommandOutbox_CommandType_check";
ALTER TABLE public."RobotCommandOutbox" ADD CONSTRAINT "RobotCommandOutbox_CommandType_check"
    CHECK ("CommandType" IN ('DISPATCH_TRIP', 'STOP', 'RESUME', 'CANCEL', 'CONFIRM', 'EXTEND', 'RECOVER', 'FAULT', 'CHARGE', 'MAINTENANCE', 'RETURN'));

ALTER TABLE public."RobotCommandOutbox" DROP CONSTRAINT "RobotCommandOutbox_CommandShape_check";
ALTER TABLE public."RobotCommandOutbox" ADD CONSTRAINT "RobotCommandOutbox_CommandShape_check"
    CHECK (
        ("CommandType" = 'DISPATCH_TRIP' AND "TripId" IS NOT NULL AND "PlanId" IS NOT NULL
            AND "Topic" ~ '^rmms/v1/[^/]+/order$')
        OR
        ("CommandType" <> 'DISPATCH_TRIP' AND "TripId" IS NULL AND "PlanId" IS NULL
            AND "Topic" ~ '^rmms/v1/[^/]+/command$'
            AND jsonb_typeof("PayloadJson" -> 'commandId') = 'string'
            AND jsonb_typeof("PayloadJson" -> 'command') = 'string'
            AND jsonb_typeof("PayloadJson" -> 'issuedAt') = 'string'
            AND "PayloadJson" ->> 'commandId' = "Id"::text
            AND "PayloadJson" ->> 'command' = "CommandType"));

-- The retention job (7 days, docs/06 6.3 #25) deletes by receive time.
CREATE INDEX "TelemetrySnapshots_ReceivedAt_idx" ON public."TelemetrySnapshots" ("ReceivedAt");

COMMIT;
