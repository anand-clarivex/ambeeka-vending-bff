-- Store the original uploaded POS workbook so exports can show the client's A–G columns.
-- NULL is kept for imports uploaded before this change; attach the same file to them via the source-file endpoint.
BEGIN;

ALTER TABLE public.billing_imports
    ADD COLUMN IF NOT EXISTS original_file bytea NULL;

COMMIT;
