-- Migration 027: the floor background is uploaded on SC-03 and kept as a data URL (PNG, JPG or SVG up to 2 MB), as in the frontend mock.
-- Widens one column from varchar(500) to text; no row is changed.
BEGIN;
SET LOCAL lock_timeout = '10s';
SET LOCAL statement_timeout = '30s';

ALTER TABLE public."MapVersions" ALTER COLUMN "BackgroundImagePath" TYPE text;
COMMENT ON COLUMN public."MapVersions"."BackgroundImagePath" IS 'floor background shown under the map: a data URL (image up to 2 MB) or a path, for display only';

COMMIT;
