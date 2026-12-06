-- Migration 026: the robot confirms each command (COMMAND_DONE, contracts/mqtt.md v0.9) and the outbox sends it again when it does not.
-- Adds an enum value, two columns and the SKIP command; no row is changed. Rows already SENT stay SENT.
BEGIN;
SET LOCAL lock_timeout = '10s';
SET LOCAL statement_timeout = '30s';

-- SENT: the broker took it. DELIVERED: the robot answered COMMAND_DONE.
ALTER TYPE public.robot_command_outbox_status ADD VALUE IF NOT EXISTS 'DELIVERED' AFTER 'SENT';

ALTER TABLE public."RobotCommandOutbox"
    ADD COLUMN "DeliveredAt" timestamp with time zone NULL,
    ADD COLUMN "ResendCount" integer NOT NULL DEFAULT 0;
ALTER TABLE public."RobotCommandOutbox" ADD CONSTRAINT "RobotCommandOutbox_ResendCount_check" CHECK ("ResendCount" >= 0);

-- SKIP: the stops left out of a trip that goes on (GO_PARTIAL). Only widens the CHECK of 021.
ALTER TABLE public."RobotCommandOutbox" DROP CONSTRAINT "RobotCommandOutbox_CommandType_check";
ALTER TABLE public."RobotCommandOutbox" ADD CONSTRAINT "RobotCommandOutbox_CommandType_check"
    CHECK ("CommandType" IN ('DISPATCH_TRIP', 'STOP', 'RESUME', 'CANCEL', 'CONFIRM', 'EXTEND', 'RECOVER', 'FAULT', 'CHARGE', 'MAINTENANCE', 'RETURN', 'SKIP'));

COMMIT;
