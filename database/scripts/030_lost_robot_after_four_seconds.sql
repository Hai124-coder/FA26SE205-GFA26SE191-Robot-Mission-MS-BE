-- Migration 030: a silent robot is reported lost after 4 seconds, not 5, so that the alert is on the screen within 5 seconds (NFR-02).
-- Robots send their state every second and the backend looks once per second: alert time = threshold + up to 1 second.
-- Data only: the old default is changed; a value that the Administrator chose is kept. A new database gets 4 from the Seeder.
BEGIN;
SET LOCAL lock_timeout = '10s';
SET LOCAL statement_timeout = '30s';

UPDATE public."SystemSettings" SET "Value" = '4', "UpdatedAt" = now()
WHERE "Key" = 'Robot.HeartbeatTimeoutSeconds' AND "Value" = '5';

COMMIT;
