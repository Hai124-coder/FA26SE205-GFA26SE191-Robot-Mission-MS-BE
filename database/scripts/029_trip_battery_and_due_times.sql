-- Migration 029: settings of two dispatch rules, so they are configuration and not code (BR-28).
-- Battery.Trip*: a robot takes a trip only when its battery lasts for the whole way, home included, and keeps a reserve (BR-12).
-- Scheduler.*DueMinutes: when a mission without a deadline counts as due, so one that has waited long is not passed over.
-- Data only: five new rows; rows already there are kept. The API uses the same numbers when a row is missing.
BEGIN;
SET LOCAL lock_timeout = '10s';
SET LOCAL statement_timeout = '30s';

INSERT INTO public."SystemSettings" ("Key", "Value", "Description", "UpdatedAt")
VALUES
    ('Battery.TripPercentPerMeter', '0.15', 'battery used per metre driven, in percent', now()),
    ('Battery.TripReservePercent', '15', 'battery that must be left when the robot is home again, in percent', now()),
    ('Scheduler.NormalDueMinutes', '180', 'a NORMAL mission without a deadline is due this many minutes after it was created', now()),
    ('Scheduler.HighDueMinutes', '60', 'a HIGH mission without a deadline is due this many minutes after it was created', now()),
    ('Scheduler.UrgentDueMinutes', '15', 'an URGENT mission without a deadline is due this many minutes after it was created', now())
ON CONFLICT ("Key") DO NOTHING;

COMMIT;
