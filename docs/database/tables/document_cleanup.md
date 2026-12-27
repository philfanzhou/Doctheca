# document_cleanup

PostgreSQL durable outbox and recovery journal. There is intentionally no cascading foreign key. Jobs must survive owner deletion.

- `id` identifies the request. `kind`, `owner_id`, `target_id`, `object_key` and `remote_job` bind local and upstream identities. `scope` pins the configured service, storage and index namespace.
- `state`, `attempts`, `created_at`, `due` and `observed` control eligibility. Pending and retry rows can be scheduled. Retiring fences new attachments. Attached, protected, absent, resolved, completed and removed records are not runnable. Review requires investigation.
- `fingerprint` records object version evidence. `backup`, `sha256` and `media_type` preserve legacy objects before delete. Never expose them via the public or administration API. There is no automatic expiry.
- Indexed by owner and by state/due. Treat this table as sensitive document data and include it in encrypted database backups.
