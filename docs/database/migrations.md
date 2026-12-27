# Migration History

The startup composition uses the official same-version ServiceMantle 0.3.3
PostgreSQL deployment declaration and option preset, plus the direct gate service registration.
The gate is invoked by the existing startup code, without a second hosted gate. `Database:AllowCreate`
still defaults to false; the multi-instance lease and both thirty-second budgets are unchanged.
The shared single-instance identity uses a credential-free SHA-256 TCP target digest rather than
the former local string. This service always selects multi-instance coordination, so that identity
change does not affect its migrations. No schema, migration, configuration key or deployment change
is required; application rollback also restores the preceding package version.

## 20261227152628_DurableDocumentCleanup

Apply after AddParseReviews. Adds [document_cleanup](tables/document_cleanup.md) and indexes without rewriting any existing document, parse, image, structure or audio. Old records are not deletion authorizations. Snapshot PostgreSQL and object storage together. Upgrade StructaDoc first and preserve the same dedicated caller identity.

Use the [rollback script](rollback/20261227152628_DurableDocumentCleanup.down.sql) only with writers and workers stopped. Both EF and SQL downgrade refuse a populated queue, including backups. Restore a consistent snapshot or reconcile and securely archive records before a planned downgrade. Do not truncate a pending queue.

## Migration Strategy

The database is managed with **EF Core migrations**. The single baseline migration
`20260930161548_InitialCreate` (see [Migrations](../../src/Database/Migrations/)) creates the four
business tables — `document_files`, `document_parses`, `document_parse_images`,
`document_parse_blocks` — with their columns, types, primary and foreign keys, indexes, and the
`set_document_files_updated_at` trigger, all matching the production structure the previous raw-SQL
initializer produced.

At startup `MigrationExecutor` ([source](../../src/Database/MigrationExecutor.cs))
classifies the target database and executes. The executor implements ServiceMantle's
`IDatabaseMigrationExecutor`: its internal states map onto the shared observation states
(`LegacyTakeoverRequired` → `PendingMigration`, the rest one-to-one), and the shared
`DatabaseMigrationOrchestrator` runs the whole sequence under a PostgreSQL session advisory lock
(session-keyed by the `doctheca` service id) so multiple instances starting against the same
database serialize — only one executes the migration, the others wait for the lock, re-read
`CurrentVersionCompatible`, and skip.

The host uses the official ServiceMantle **0.3.3** `StartupDatabaseGate` direct entry once, after LLM initialization and before OpenSearch initialization. Its shared `StartupDatabaseReceipt` is the sole process-local startup observation. The scoped shared `EfCoreHealthSnapshotSource<DocthecaDbContext>` runs zero-row mapped-schema probes only after that receipt succeeds; the HTTP response contract and 3-second budget remain unchanged.

Startup sequence (all observed through the host's shutdown token):

1. **Deployment validation** — the library validates the consumer's PostgreSQL capability
   declaration for fixed MultiInstance mode without database I/O. Target observation then
   verifies reachability and identity through the shared PostgreSQL provider; authentication,
   permission, or identity failures never fall back to creation.
2. **Target preparation** — a verifiably missing database is created only when
   `Database:AllowCreate` (environment form `Database__AllowCreate`) is explicitly `true`. By
   default a missing database refuses startup with the fixed error code
   `database_target_preparation.creation_not_allowed` and writes nothing — neither the catalog nor any table.
   Creation uses a maintenance connection string that is a copy of the target connection string
   with only the database changed to `postgres` (no additional credentials), a fixed 30-second
   budget, and a post-creation re-observation that must report the target connectable.
3. **Migration orchestration** — acquire the advisory lock (fixed 30-second acquire budget), run
   the executor's read-only inspection, execute when required, and re-inspect under the lock; the
   final inspection must report `CurrentVersionCompatible` before success is published.

| Database state at startup | Handling | Result |
|---------------------------|----------|--------|
| Empty (no business tables, no history; a missing catalog counts too) | Apply every known migration | All tables + indexes + FKs + trigger, empty data, history = every known migration |
| Earlier known version (history is a strict prefix of the known migrations, that version's tables verify exactly, no table of a later migration exists) | Apply the pending migrations with EF Core | Startup succeeds; existing data kept, new columns backfilled as each migration defines |
| Full legacy database (all four tables verify against the baseline, no history) | Safe backfills + register the baseline, then apply the later migrations | Startup succeeds; baseline data unchanged |
| Legacy database with missing nullable/defaulted columns or missing model indexes | Backfill those columns/indexes, register the baseline, then apply the later migrations | Startup succeeds; existing data preserved |
| Unknown or conflicting structure (extra or wrong-typed columns, nullability mismatch, missing NOT NULL column without a default, constraint mismatch, partial table set, history claiming a version the schema contradicts, a history that is not a prefix of the known migrations, tables of a later migration without its history, or unknown migration ids) | Refuse | Startup fails with the fixed error code `DOCTHECA_DB_SCHEMA_INCOMPATIBLE` (executor level) or the orchestrator's `migration.inspection_failed` / `migration.version_too_new` / `migration.final_state_invalid` safe codes; nothing is written, nothing is auto-repaired |

The registration ("stamp") of the baseline happens only after the structure verification passes,
inside one parameterized transaction. Refused states fail startup; logs and errors carry safe
error codes and schema identifiers only, never SQL statements, connection values, or driver
details. Back up the database before upgrading; reconcile refused databases manually.

### Orchestration failure codes

| Code | Meaning |
|------|---------|
| `migration.lock_timeout` | The advisory lock could not be acquired within the fixed 30-second budget (another instance holds it) |
| `migration.lock_failed` | The advisory lease was lost while held |
| `migration.inspection_failed` | The target structure could not be classified |
| `migration.version_too_new` | The history contains migration ids this application does not know |
| `migration.execution_failed` | The executor threw while executing |
| `migration.final_state_invalid` | The post-execution inspection did not report `CurrentVersionCompatible` |

All of them exit the process with a non-zero code; the advisory lock is always released before the
refusal. Cancellation (host shutdown) stops before new phases begin; already committed DDL/history
stays as a truthful pending state that the next start re-reads under the lock — there is no
rollback and no synthesized success.

## Legacy Upgrade Notes

- Databases created by the retired `EnsureCreated` + `ALTER TABLE` initializer are taken over
  automatically on the first start of the new version: the structure is verified, the updated_at
  trigger and any missing model indexes are (re-)created idempotently, and the baseline is
  registered. Business data is preserved.
- Rollback: redeploying the previous image keeps working against a stamped database — the old
  initializer treats "no pending migrations + tables present" as up to date and does not modify it.
- The retired code paths (`EnsureCreated` fallback and the handwritten `ALTER TABLE` list in
  `DatabaseInitializer`) have been deleted; the shared `Common/Database/DatabaseInitializer` copy
  is no longer used by this repository.
- **Missing-database upgrade step**: deployments that relied on EF Core `Migrate` implicitly
  creating the `doctheca` database must either create it manually before upgrading or set
  `Database__AllowCreate=true` (the migration account then needs CREATEDB and access to the
  `postgres` maintenance database). By default a missing database now refuses startup with
  `database_target_preparation.creation_not_allowed` instead of being created implicitly.
- **Multi-instance upgrade**: the advisory lock serializes concurrent starts of the new version.
  During an upgrade window, stop the old (lock-free) version first — do not mix old and new
  versions against the same database.

## ServiceMantle 0.3.0 Compatibility

ServiceMantle 0.3.0 introduced the following operational classifications; all current direct package references use the same official 0.3.3. There is no schema or business-data migration in this upgrade. Missing targets now refuse with `database_target_preparation.creation_not_allowed` (previously `DOCTHECA_DB_CREATION_NOT_ALLOWED`); invalid `Database:AllowCreate` values now refuse with `database_target_preparation.invalid_target` (previously `DOCTHECA_DB_ALLOW_CREATE_INVALID`), before any database I/O and without echoing the value. Update alerts accordingly. All other startup failures retain shared allow-listed codes.

The executor now consumes the shared schema primitives described below; classification, migration history,
takeover/backfill rules and the PostgreSQL session advisory lock retain their original behavior. Roll back by deploying the previous image and package versions against the same existing compatible database and restoring old alert codes. No rollback SQL is needed. An already created database or committed migration remains after later failure/cancellation. A cancelled gate can leave its shared receipt Running while the process exits; it never reports success.

## Shared schema evidence and product adaptation

`ServiceMantle.Database.PostgreSql` and `ServiceMantle.Persistence.Relational` use official
**0.3.3**, matching every other direct ServiceMantle reference in the repository.
`PostgreSqlSchemaEvidenceReader` explicitly reads extended names, expression key counts and
INCLUDE columns for exactly the four public business tables. `EfCoreExpectedSchemaDerivation`
uses the EF design-time model with extended evidence. `SchemaEvidenceComparer` performs neutral
comparison; `EfCoreMigrationBaselineWriter` still owns the independent parameterized transaction.
There is no local catalog query, alternate snapshot, or model-gap fallback. The executor retains
only product policy and the metadata needed for the original safe backfill DDL. The executor still chooses which migration to stamp and when: read-only inspection, fresh inspection immediately before execution, safe backfills, then history registration.

- The explicitly public history SELECT remains a product boundary: the shared reader's history
  lookup follows search_path, while another schema's same-named table must not claim the public
  baseline. Public unknown ids retain their original priority over incompatible mapped shapes.
  Table presence now comes entirely from the shared exact-scope snapshot.
- Required names still correlate with OrdinalIgnoreCase before individual comparisons; shared
  names are normalized only after that pairing. Swapped required names cannot match another
  object's shape. Extra indexes and unrelated tables remain ignored; extra foreign keys refuse.
- Index key counts and INCLUDE evidence enter the shared comparer explicitly. Wrong required
  expressions, INCLUDE columns, order and uniqueness still refuse; only a missing required
  index may collect the original legacy backfill. Current history never permits that backfill.
- Identity is normalized to None and referenced FK schema is omitted from comparison, preserving
  the original dimensions. Stored defaults are not compared; expected default values remain
  only for the original nullable/defaulted-column backfill. Physical column order is not a new
  promise. Empty/partial/current/legacy/unknown-history states and the updated_at trigger DDL
  retain their existing rules.
- Permission/network/incomplete evidence fails closed; no expected columns are invented as
  actual facts. Caller cancellation remains cancellation, including after connection cleanup;
  committed DDL/history remains truthful pending state rather than being compensated or
  reported as success. The caller still owns the advisory lease and write-before recheck;
  the reader does not provide a cross-query consistent snapshot.

| Shared fact/difference | Product decision |
| --- | --- |
| TargetDatabaseMissing | Empty; the Host creation gate keeps its existing AllowCreate policy. |
| ReadFailed / incomplete evidence | InspectionFailed; no local fallback. |
| MissingTable | No business table/history is Empty; other missing/partial tables refuse, including current history. |
| ExtraTable | Filtered outside the four public tables; ignored. |
| MissingColumn | Current history refuses; legacy collects only the original nullable/defaulted safe DDL. |
| ExtraColumn | Refuse on mapped tables. |
| ColumnTypeMismatch / ColumnNullabilityMismatch | Refuse using exact provider type strings and nullability. |
| ColumnIdentityMismatch | Ignored; Identity is normalized to None on both sides. |
| PrimaryKeyMismatch | Refuse missing/wrong ordered columns; real name additionally must match ignoring case. |
| ForeignKeyMismatch | Refuse missing/wrong named shape/delete rule or unexpected FK count; referenced schema is not an added dimension. |
| IndexMismatch | Missing required name is safely backfilled only in legacy; current history or an existing wrong shape/unique flag refuses. Extra indexes are ignored. |
| Expression / INCLUDE / KeyCount facts | Actual required name is checked using its real mapping/count; wrong shapes refuse, extra indexes remain ignored. |

There is no new schema, model, migration, HTTP API, configuration key or deployment port.
The writer produces the original history column types, primary-key name, migration ID and EF
product version. It owns its transaction directly; no nested EF transaction wraps it.
Already committed backfill DDL may remain after cancellation or a later stamp failure; the next
startup rereads that truthful pending state. Shared writer idempotence does not replace the
Host's advisory lease and does not promise lock-free concurrent stamp success.

Rollback restores the previous image against the same database, after stopping the newer
instance. No rollback SQL is required; keep the existing prohibition on mixing old lock-free
and new locking versions. The real PostgreSQL shape matrix was run against both executors,
including naming/case, index order/unique/expression/INCLUDE, extra/unrelated duplicate shapes,
Identity, missing columns/indexes and history priority. PostgreSQL statement statistics verify
that both ordinary and duplicate-shape reads come from the shared reader, with zero local
column adaptation queries. Cancellation/permission/writer failures and history shape have separate
integration assertions. Run the container contract and actual old-image acceptance with:

```bash
python3 scripts/verify-container-startup.py doctheca:current doctheca:previous
```

With the optional second image, the script verifies the separate destructive down-maintenance
path, not backup restoration. It works in its own isolated test database migrated by
the current image: it applies the documented down script of the newest migration, starts the
previous image (schema, history and business-row counts must stay exactly the same), then applies
the earlier down script back to the baseline, removes only the verified history table and starts the
current image again, which must take the baseline over through the shared stamp and migrate it
forward with business rows unchanged. Synthetic credentials
remain in temporary mode-0600 environment files and are checked for disclosure without printing.

## Current Database Version

| Migration | Contents |
|-----------|----------|
| `20260930161548_InitialCreate` | All four tables, their indexes and foreign keys, and the `set_document_files_updated_at` trigger — the production structure as of the StructaDoc migration (ADR-0009) |
| `20261021094612_AddDocumentStructure` | Nullable `document_parse_blocks.sequence` (backfilled) with the unique index `(parse_id, sequence)`; nullable `document_files.structure_definition_id`; the `structure_definitions`, `structure_levels`, and `document_structure_nodes` tables (issue #89) |
| `20261021153535_AddStructureAudio` | The `document_structure_audio` table with its indexes and the cascade foreign key to `document_parses` (issue #90); no existing table changes |
| `20261022160829_AddDocumentParsePages` | The `document_parse_pages` table with composite physical-page key and cascade parse ownership (#102); no existing table or row changes |
| `20261022184348_AddBlockFootnotes` | Nullable `document_parse_blocks.footnote` (#105); existing captions and all page/structure/audio rows are retained |
| `20261022194526_ClassifyLevelLessTitles` | Data-only title classification correction (#106); identical schema including pages/footnotes/audio |
| `20261024021500_AddRequiredStructureLevels` | Adds non-null default-false required-level policy (#129); prior data/links retained |

Adding or changing migrations requires extending `MigrationExecutor.KnownMigrationIds`
(the known-version contract) and `TablesAfterMigration` together with the executor's takeover
rules. An earlier version is verified against that migration's own target model (its Designer
snapshot), never against the current model, so every known version stays upgradeable in place.

## Document Structure Upgrade (issue #89)

The historical procedures below target their named migration. From a later version, apply
later documented down scripts first, newest to oldest; never leave a gap in migration history.

**Upgrade.** Starting the new image on a database at `20260930161548_InitialCreate` classifies it as
pending (`PendingMigration` for the orchestrator) and applies `20261021094612_AddDocumentStructure`
in one EF Core migration transaction under the advisory lock:

1. add the nullable `document_parse_blocks.sequence` and `document_files.structure_definition_id`;
2. backfill `sequence` for every existing block: a parse whose rows all carry a distinct
   non-negative integer `block_data.sequence` (StructaDoc-synced rows) keeps those values; every
   other parse is numbered `0..n-1` by `(page_id, sort_index, id)`;
3. create the three structure tables, the unique index `(parse_id, sequence)`, and the foreign keys.

No existing row changes otherwise (verified by `StructureMigrationTests` with populated data). The
backfill is one `UPDATE` per numbering rule; on large block tables expect it to take roughly as long
as rewriting the table once.

**OpenSearch.** The index mapping moves to version 3 (`structure_node_ids`, `structure_path`). As
for every mapping step, the first start of the new image deletes and recreates the index, so search
answers no hits until the parses are re-indexed. After the upgrade, call
`POST /admin/search-index/reindex` once (or click "重建检索索引" on the parse results page).

**Rollback.** The previous image refuses a history that contains a migration id it does not know
(`migration.version_too_new`) and refuses extra columns on its four tables, so it cannot run
against the migrated database as is. To roll back:

1. stop every instance of the new image and back up the database;
2. run [rollback/20261021094612_AddDocumentStructure.down.sql](rollback/20261021094612_AddDocumentStructure.down.sql)
   (it drops the structure tables, the two new columns and their indexes, and removes the history
   row; all structure definitions and marked nodes are lost, business rows are kept);
3. start the previous image — the database is then exactly its baseline (verified by
   `StructureMigrationTests.RollbackScript_RestoresTheExactBaselineAndKeepsBusinessRows`);
4. re-index search from the previous image if needed (its mapping version 2 index is recreated on
   start because the stored version 3 differs).

## Structure Audio Upgrade (issue #90)

Import/review (#108) and administrator playback (#109) reuse this schema without additional migrations. Playback reads write no state or URLs. Reverting only playback restores the earlier image/configuration while retaining audio data; recovery to before the audio migration uses the verified backup/restore procedure below.

**Upgrade.** Starting the new image on a database at `20261021094612_AddDocumentStructure` (or
earlier) classifies it as pending and applies `20261021153535_AddStructureAudio` under the advisory
lock: it only creates the `document_structure_audio` table, its three indexes and its foreign key to
`document_parses`. No existing table, column or row changes (verified by
`AudioMigrationTests.PopulatedStructureVersion_IsMigratedInPlace_KeepingEveryRow`), and the
OpenSearch mapping is unchanged.

**Standard recovery to the previous version.** Follow the current project's backup/restore model,
like [SignaCore at 74d263bb](https://github.com/philfanzhou/SignaCore/blob/74d263bbb98b63d86bc47808b45c580936edb6e8/docs/database/migrations.md).
The previous image is not required to understand a newer database schema; it may fail closed on
an unknown migration ID (`migration.version_too_new`). Switching images does not run `Down`:

1. **Before upgrading**, stop writers and take a consistent PostgreSQL backup. Verify that it can
   be restored. Retain the matching image/configuration and an object-storage backup or recovery
   set; protect configuration backups as secrets. Do not print connection strings or keys.
2. To recover the previous version, stop **every** new-version instance, preserve the current
   state separately if later recovery is needed, and restore the pre-upgrade database and its
   corresponding image/configuration/storage set.
3. Start the previous image and verify health and representative document/structure reads.
   Writes made after the backup are lost; restoring the old database cannot retain their rows.
   Storage restored to another point in time may leave missing or unreferenced objects, so restore
   the matching storage set rather than guessing which objects to remove.

**Optional destructive maintenance, not the standard recovery.** If an operator explicitly
chooses to discard all audio metadata while retaining every other current row, stop all instances
and take another verified backup, then run
[rollback/20261021153535_AddStructureAudio.down.sql](rollback/20261021153535_AddStructureAudio.down.sql).
It drops only `document_structure_audio` and that migration's history row. It does not restore
backed-up data or remove stored audio objects; use storage tools to clean only verified abandoned
`audio/` objects after accounting for retained backups. The previous image does not read the
prefix. `AudioMigrationTests.DestructiveDownScript_RestoresTheExactStructureVersionAndKeepsEveryOtherRow`
and the optional previous-image container check verify this maintenance path, not the standard
backup restoration or compatibility of the previous image with the upgraded schema.

## Printed Page Label Upgrade (issue #102)

**Upgrade.** Back up the database before deploying. Startup applies
`20261022160829_AddDocumentParsePages` under the existing advisory lock. It creates only the
page table, its composite primary key, positive-page constraint and cascading parse foreign key.
Every earlier file, parse, Block, image, structure and audio row stays unchanged. The executor
keeps separate table lists and target models for all historical versions, including the audio
version. A later table without history, a conflicting current shape or unknown history is refused.
Old parses have no labels and remain readable; there is no remote re-sync/backfill. HTTP fields,
OpenSearch mapping version 3, authorization, storage, configuration and port 5012 are unchanged.

**Rollback.** The previous image refuses the new history ID; changing only the image does not run
EF `Down`. Stop every instance and take a verified backup. Then run
[rollback/20261022160829_AddDocumentParsePages.down.sql](rollback/20261022160829_AddDocumentParsePages.down.sql)
before starting the previous image. This deliberate maintenance drops only pages and their
migration history row, losing all printed labels while retaining every other row and all stored
objects. `PageMigrationTests` verifies populated upgrade, exact historical schema/history after
the down script, unchanged earlier rows and forward migration again. Standard full recovery
instead restores the verified pre-upgrade backup and its matching image/configuration/storage;
post-backup writes cannot survive that restoration. Roll back any later migrations first, in
reverse order, before applying an older down script.

## Block Annotation Upgrade (issue #105)

**Compatibility.** StructaDoc caption/footnote strings now survive local sync exactly. The
nullable `footnote` column is additive, with null for older rows; captions already have a column.
Older payloads may omit both fields. No auth, route, configuration, object-storage, port or package
change is required. No remote re-sync/backfill is performed. HTTP search keeps its existing fields
(including caption and optional pageLabel); Footnote is an internal parser value, not a new
top-level admin/internal field. Annotation matches change recall and can change relevance scores.

**Upgrade and reindex.** Take a verified backup and stop all old instances before switching the
image. Startup verifies the page-version history against its historical target model and applies
`20261022184348_AddBlockFootnotes` under the existing migration lock. Unknown/conflicting schema
or history is still refused. Check readiness and the complete ordered history before admitting
traffic. The index mapping changes from 3 to 4: caption gains `.exact`, and footnote uses the same
stemmed/phrase analyzers as body. The existing version mechanism deletes/recreates an old derived
index. Search remains empty until an authenticated admin calls `POST /admin/search-index/reindex`;
wait for that operation to finish, then verify body-only, caption-only and footnote-only probes
with the intended document/parse filters. This reindexes local rows only and cannot recover
annotations never synchronized from older remote runs. Do not reuse cursors across index rebuilds.

**Rollback and reindex.** Changing only the image does not run EF `Down`: the previous image
refuses the unknown history ID/extra column. Stop every instance, retain a verified backup, then
apply [20261022184348_AddBlockFootnotes.down.sql](rollback/20261022184348_AddBlockFootnotes.down.sql)
(or migrate to `20261022160829_AddDocumentParsePages` in a controlled EF maintenance environment).
It drops only footnote and this history row: new footnotes are lost, while caption, page labels,
structure/audio metadata, other business values and stored objects survive. Never bypass unknown
history or delete arbitrary history rows. Start the previous matching image; its mapping3 startup
rebuilds the derived index because mapping4 differs. Run the same authenticated admin reindex
operation with that image and verify its previous search contract before admitting traffic.
Exact recovery of discarded footnotes requires restoring the verified backup and matching image;
post-backup writes cannot survive that restoration. Apply later down scripts first, newest first.

`AnnotationMigrationTests` compares populated upgrade, nullable older-null values, EF and SQL
down, exact page-version schema/history and every retained row (including pages/audio), forward
migration again, and refused unknown/conflicting states. `OpenSearchAnnotationTests` verifies
mapping3 rebuild and explicit local-row reindex. The annotation down tests target the page version. The current optional previous-image startup
check targets the annotation version after the required-policy and classification downs; its legacy-takeover
check then rolls back footnotes/pages/audio/structure.

## Level-less Title Classification (issue #106)

**Compatibility and exact rule.** New StructaDoc sync first parses the full subtype, before the
50-character stored truncation: ordinal case-insensitive `heading-` plus invariant `Int32.TryParse`
with `NumberStyles.Integer` and a result greater than zero. Leading zeros, optional plus and
surrounding ASCII integer whitespace remain valid; zero, negative, malformed and overflow inputs
are invalid. Without a valid positive level, exact lowercase canonical `title` becomes `-2`,
and every other new block becomes `-1`. Historical positive levels and all non-title rows,
including MinerU body `0`, retain their meanings. The HTTP field/filter is still the same integer;
callers that need level-less titles should filter `textLevel=-2` rather than `-1` after reindex.

**Upgrade.** Verify a backup and stop mixed-version writers. Startup applies data-only migration
`20261022194526_ClassifyLevelLessTitles` under the existing advisory lock. Only `block_type='title'`
with nonpositive stored level and an invalid stored positive-heading subtype is set to `-2`.
An already `-2` target is unchanged; existing positive values win over missing/truncated subtype,
and inconsistent nonpositive rows with a valid positive subtype remain outside the correction.
All other rows/columns, including raw block JSON, caption/footnote, pages and structure/audio,
are unchanged. SQL uses an ASCII lexical check inside `CASE` before bounded numeric conversion,
so malformed/overflow input cannot reach an unchecked cast. The generated target model is
identical to the annotation version. Empty, earlier known and verified legacy databases retain
the existing ordered migration/takeover and unknown-history/schema refusal rules. A failed or
cancelled pre-commit transaction must not commit either correction or this history row.

The integer search mapping remains **4**, so startup does not rebuild the index for this change.
After readiness and complete history verification, run the existing authenticated
`POST /admin/search-index/reindex` and wait for completion before relying on corrected filters.
It reindexes local rows only: no remote backfill/reparse, new empty-content hit, network operation
inside the migration, or new UI/configuration/port/storage change is provided. Index failure
leaves corrected database values intact; use the same administrator repair path to retry.

**Down and recovery.** Stop every instance and retain the verified backup before applying
[20261022194526_ClassifyLevelLessTitles.down.sql](rollback/20261022194526_ClassifyLevelLessTitles.down.sql)
(or migrate to `20261022184348_AddBlockFootnotes` using controlled EF maintenance). One transaction
returns title `-2` to the previous `-1` representation and removes only this history row, retaining
the complete annotation/page/audio schema and sibling data. This deliberately collapses the new
classification, including post-upgrade writes; it cannot reconstruct malformed historical values
such as `-9`. Exact pre-upgrade recovery requires the verified backup and matching image. Bare
old-image startup can refuse unknown history: never delete arbitrary history or bypass inspection.
Start the chosen image only after compatible down/backup recovery, reindex local rows again and
verify old filter behavior before reopening traffic. Apply any later down scripts first.

`HeadingClassificationMigrationTests` covers a shared runtime/SQL corpus, populated annotation
upgrade with every other value retained, verified legacy takeover, EF and shipped SQL down,
re-forward, pre-commit failure/cancellation, and concurrent/repeated starts under the real advisory
lock. `OpenSearchHeadingClassificationTests` verifies real local-row reindex without a mapping
bump, legacy values, returned integers, phrase/stemmed behavior and empty-title exclusion.

## Required-level policy (issue #129)

`20261024021500_AddRequiredStructureLevels` adds only `structure_levels.required`, a non-null
PostgreSQL boolean with database default false. Existing levels retain every ID, value and link;
all policy flags start false. The administrator API/UI records the required-ancestor policy;
this migration does not enforce audio, rewrite objects, contact external services or reindex.
Internal v1 JSON stays unchanged. Full PUT omission resets flags to false.

**Upgrade.** Stop mixed-version writers, verify a consistent database backup and retain the
matching image/configuration recovery set. Startup applies the column under the existing ordered
migration/advisory lock. Empty, every earlier supported history and verified legacy takeover reach
the current model. Historical target models remain unchanged. Unknown/gapped history, an unrecorded
column or missing/wrong-typed/nullable current column are refused without repair, stamping or writes;
unknown history retains priority. Failure/cancellation before this migration commits leaves neither
its column nor its history row; retry after correcting the cause. Earlier committed migrations and
legacy backfills remain truthful pending state and are not undone by a later failure.

**Recovery.** Standard recovery restores the verified pre-upgrade database backup and matching
image/configuration; writes since that backup are lost. The previous image rejects the newer
history/extra column, so an image-only downgrade is insufficient. No storage restore or reindex
is introduced solely by this column.

Optional down maintenance: stop **all instances**, take a verified backup, apply any later down
scripts first, then run
[20261024021500_AddRequiredStructureLevels.down.sql](rollback/20261024021500_AddRequiredStructureLevels.down.sql)
or controlled EF Down to `20261022194526_ClassifyLevelLessTitles`. One transaction drops only
`structure_levels.required` and its exact history row. Every earlier row/ID/link/object is preserved;
all required-policy values are permanently discarded. Start the preceding image only after this
maintenance or backup recovery. Re-forward adds the column with all flags false again.

`RequiredPolicyMigrationTests` verifies raw true policy loss, exact earlier schema/history and
every other row for EF and shipped SQL Down, re-forward defaults, model/EnsureCreated schema
agreement, populated upgrade, refusal, pre-commit failure/cancellation/retry and repeated/concurrent
startup. Earlier migration tests prepend this down script to their documented reverse chains.
The container verifier checks the new final history; its optional previous-image check now targets
the existing annotation-version image after required-policy and classification downs, before
the older legacy chain.

## Change Log

| Date | Change | Impact |
|------|------|------|
| 2026-10-24 | Added `20261024021500_AddRequiredStructureLevels` (#129) | Default-false policy column only; administrator complete PUT omission resets false; backup or explicit down before older image |
| 2026-10-23 | Added data-only `20261022194526_ClassifyLevelLessTitles` (#106) | Canonical level-less titles use -2; preserve legacy positives/body0; explicit reindex and backup/down recovery |
| 2026-10-23 | Added `20261022184348_AddBlockFootnotes` and annotation mapping4 (#105) | Additive nullable footnote; upgrade and rollback require explicit local-row reindex; down discards only footnotes |
| 2026-10-23 | Added `20261022160829_AddDocumentParsePages` (#102) | Additive optional page labels; previous image requires backup/down-script maintenance or pre-upgrade backup restoration |
| 2026-10-22 | Added migration `20261021153535_AddStructureAudio` (issue #90) | Additive table only; standard recovery restores the pre-upgrade backup; the separate down script discards audio metadata |
| 2026-10-21 | Added migration `20261021094612_AddDocumentStructure` (issue #89) and taught the executor to apply pending known migrations, verifying earlier versions against their own target model | Additive schema; `sequence` backfilled for every block; rollback requires the documented down script before the previous image starts |
| 2026-10-06 | Adopted extended shared exact-scope evidence; removed all local catalog adaptation and redundant evidence types | Original decisions/backfill/public history/lease retained; no schema change |
| 2026-10-04 | Adopted shared schema reader/derivation/comparer/baseline writer with bounded PostgreSQL naming/model-gap adaptation | Original classification/backfill/history/lease preserved; no schema or configuration change; same-database rollback verified |
| 2026-10-02 | Adopted formal ServiceMantle 0.3.0 shared direct startup gate, receipt, and EF Core health snapshot source; removed local duplicate algorithms | Only the two operational refusal codes above change; no schema/data/configuration/HTTP changes; old images can roll back against the same compatible existing database |
| 2026-09-30 | Startup migration delegated to ServiceMantle: deployment validation, explicit `Database:AllowCreate` target preparation (default refuse), and advisory-lock orchestration of multi-instance startup | Missing databases no longer get created implicitly (`DOCTHECA_DB_CREATION_NOT_ALLOWED` by default); concurrent instances serialize on one advisory lock and only one executes the migration |
| 2026-09-30 | Introduced the EF migration baseline and the verified legacy-takeover executor; retired `EnsureCreated` and the handwritten ALTER list | Schema becomes checkable (`__EFMigrationsHistory`); unknown structures now fail startup instead of being silently patched |
| 2026-09-21 | Added document_files.structadoc_document_id and document_parses.structadoc_parse_run_id; file_path made nullable | StructaDoc parse pipeline migration (ADR-0009) — folded into the baseline |
| 2026-07-04 | Added document_files.subject/grade/year columns | Document metadata analysis feature — folded into the baseline |
| 2026-07-04 | Added document_parses.content_list_v2 / model_json / layout_json columns | MinerU pipeline/vlm structured output — folded into the baseline |
| 2026-07-04 | Added document_parse_blocks and document_parse_images tables | OpenSearch block-level indexing and image management — folded into the baseline |
| 2026-07-04 | Dropped document_parses.layout_pdf_path | Replaced by layout_json — folded into the baseline |
| 2026-07-04 | Added document_parses.model_version column | vlm / pipeline dual model versions — folded into the baseline |

## Document-owned structure (#132)

`20261024053658_AddDocumentOwnedStructure` follows required-level policy. Stop every writer (including old images), verify a consistent PostgreSQL backup, and retain its exact image/configuration plus existing object storage before upgrading. No package, configuration key, port, container topology or object namespace changes. The migration runs inside the existing startup advisory-lock/EF transaction and makes no storage/index calls.

Every legacy parse containing chapters or audio receives one separate real tree. All old columns/IDs, parent links/order/timestamps, content ranges and audio metadata/keys remain. Audio-only history and duplicate source paths remain separate. The current pointer is initialized once using parsed/nonempty legacy history, timestamp null-last then UUID descending. New direct owners/composite FKs, nullable content binding check, immutable provenance and generation fields match the current model. Missing/wrong/nullable ownership schema, wrong/missing binding check, new tables without truthful history and unknown/gapped history are refused without repair. Historical migration target models/table sets remain frozen.

Supported recovery after document-owned/unbound state exists is restoring the verified database backup together with its matching image/configuration and retained object store. This loses post-backup database writes. Starting the old image against the new schema is refused; image rollback alone is insufficient. Never invent parse rows, merge historical trees or rewrite/copy keys to force compatibility.

An optional [transactional SQL Down](rollback/20261024053658_AddDocumentOwnedStructure.down.sql) and matching EF Down first prove representability of the entire state: every tree maps to its still-live same-document origin, every node remains fully bound to that origin, audio provenance still matches it, no empty/new tree is discarded, and the old selector would choose exactly the persisted current tree. Otherwise Down refuses before any mutation and requires backup recovery. Apply newer Down scripts first, then this script, then earlier reverse chains. Successful reversal preserves old rows/keys and can migrate forward again; no Down deletes stored bytes. These representability constraints are stricter than merely observing non-null parse IDs.


The #133 administrator book/current-tree authoring capability adds no migration, backfill, ordering rewrite, object copy, configuration or deployment topology. It reuses #132's nullable source/binding and stable tree columns. Reverting to the #132 application hides the new authoring/source entry points while retaining data; source-free books still have no parse. Downgrading the ownership schema remains subject to its representability refusal and verified backup/matching-image recovery. Never invent parses to make a downgrade pass.

### Document audio import and Required saves (#134)

This capability adds no schema/history/backfill, object rewrite, package, configuration or deployment topology. New document imports have null immutable parse provenance and use `audio/documents/{documentFileId:N}/{audioId:N}{extension}` in the existing audio bucket. Legacy parse-prefixed keys/IDs/bytes are unchanged. Missing public S3 addressing disables only administrator signing; internal same-origin playback/import/cleanup remain available.

The administrator audio page now previews in memory and submits additions, explicit targets, existing link edits/removals once; every retained file must satisfy the committed Required-level graph. Old clients that rely on matching to confirm links must send explicit targets, and invalid existing retained audio must be fixed/removed before the next import/review Save. Single-file DELETE remains recovery. Policy edits retain data and playback.

An older binary cannot read the new namespace even though no migration was added. Stop mixed-version writers, retain audio objects, and restore a compatible image or a verified database backup with its matching image/configuration/storage set. Restoring that backup loses subsequent metadata writes. Do not delete bytes, fabricate parses or rewrite old keys to make an image-only downgrade appear compatible. The existing ownership-schema Down refusal and backup procedure still apply. See [audio usage and API](../modules/StructureAudio.md).

## Parse reviews

`20261204053306_AddParseReviews` adds `document_parse_reviews` (one current revision and ordered JSON blocks per parse) and `document_parse_review_images` (locally supplied PNG/JPEG bytes). Machine data requires no backfill. Removing a parse cascades to its review and uploaded review images. StructaDoc assets stay in their existing store.

The old startup gate rejects newer migration history. Before rolling back, stop writers and back up or export the reviewed blocks **and** uploaded images. The [down script](rollback/20261204053306_AddParseReviews.down.sql) drops both review tables and their history entry. The original parse data survives the downgrade.
