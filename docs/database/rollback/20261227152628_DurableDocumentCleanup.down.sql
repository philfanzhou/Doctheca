-- Stop all writers. Export and verify recovery bytes before retiring any queue.
BEGIN;
LOCK TABLE public.document_cleanup IN ACCESS EXCLUSIVE MODE;
DO $$ BEGIN
    IF EXISTS (SELECT FROM public.document_cleanup) THEN
        RAISE EXCEPTION 'Archive and resolve cleanup receipts before downgrade';
    END IF;
END $$;
DROP TABLE public.document_cleanup;
DELETE FROM public."__EFMigrationsHistory" WHERE "MigrationId" = '20261227152628_DurableDocumentCleanup';
COMMIT;
