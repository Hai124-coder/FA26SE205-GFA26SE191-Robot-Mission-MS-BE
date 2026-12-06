-- Migration 028: SC-05 edits where each robot type rests and charges (homeLabel of engine.js), and the robot is told when it is
-- suspended, back in service or in maintenance (contracts/mqtt.md v1.1: SUSPEND, ACTIVATE, MAINTENANCE).
-- Adds one column filled for the four reference types and widens the CHECK of 026; no other row is changed.
BEGIN;
SET LOCAL lock_timeout = '10s';
SET LOCAL statement_timeout = '30s';

ALTER TABLE public."RobotTypes" ADD COLUMN "HomeLabel" varchar(40) NULL;
COMMENT ON COLUMN public."RobotTypes"."HomeLabel" IS 'name of the place where robots of this type rest and charge, shown on SC-05';
UPDATE public."RobotTypes" AS t SET "HomeLabel" = v.label
FROM (VALUES ('MED_CART', 'Phòng thuốc'), ('SUPPLY_CART', 'Kho vật tư'), ('WASTE_CART', 'Trạm rác'),
             ('CLEAN_BOT', 'Trạm CLEAN cuối hành lang')) AS v(code, label)
WHERE t."TypeCode" = v.code AND t."HomeLabel" IS NULL;

ALTER TABLE public."RobotCommandOutbox" DROP CONSTRAINT "RobotCommandOutbox_CommandType_check";
ALTER TABLE public."RobotCommandOutbox" ADD CONSTRAINT "RobotCommandOutbox_CommandType_check"
    CHECK ("CommandType" IN ('DISPATCH_TRIP', 'STOP', 'RESUME', 'CANCEL', 'CONFIRM', 'EXTEND', 'RECOVER', 'FAULT', 'CHARGE', 'MAINTENANCE', 'RETURN', 'SKIP',
                             'SUSPEND', 'ACTIVATE'));

COMMIT;
