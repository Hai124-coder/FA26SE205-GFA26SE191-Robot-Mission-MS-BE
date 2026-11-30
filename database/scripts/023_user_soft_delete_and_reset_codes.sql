-- Migration 023: a soft-deleted account frees its username (as in the frontend mock), and password reset
-- requests get short public codes (YM-100...). Existing rows keep their codes. No data is changed.
-- Sequence starts at 100: 1-99 is reserved for demo data, as in 020.
BEGIN;
SET LOCAL lock_timeout = '10s';
SET LOCAL statement_timeout = '30s';

ALTER TABLE public."Users" DROP CONSTRAINT "Users_Username_key";
DROP INDEX public."Users_Username_lower_key";
CREATE UNIQUE INDEX "Users_Username_active_key" ON public."Users" (lower("Username")) WHERE "DeletedAt" IS NULL;

CREATE SEQUENCE public."PasswordResetRequestCode_seq" START 100;
REVOKE ALL ON SEQUENCE public."PasswordResetRequestCode_seq" FROM PUBLIC, anon, authenticated;
ALTER TABLE public."PasswordResetRequests"
    ALTER COLUMN "RequestCode" SET DEFAULT ('YM-' || nextval('public."PasswordResetRequestCode_seq"'));
ALTER SEQUENCE public."PasswordResetRequestCode_seq" OWNED BY public."PasswordResetRequests"."RequestCode";

COMMIT;
