-- Stop all writers and back up reviewed content and images before downgrading.
BEGIN;
DROP TABLE public.document_parse_review_images;
DROP TABLE public.document_parse_reviews;
DELETE FROM public."__EFMigrationsHistory" WHERE "MigrationId" = '20261204053306_AddParseReviews';
COMMIT;
