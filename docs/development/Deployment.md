# Deployment — Deployment & Operations

## Service Ports

| Port | Protocol | Purpose |
|------|------|------|
| 5012 | HTTP | Web admin UI + search API + static files + health check |

The port can be overridden via `Endpoints:Http` in `appsettings.json`.

## Consul Integration

`doctheca` reads shared configuration at process startup through the shared Consul code in `src/Consul` (vendored from ruoyu.common); it currently does not register the service in the Consul Catalog.

The startup script `start.sh` only keeps the following kinds of parameters:

- `CONSUL_HTTP_ADDR`
- `CONSUL_TOKEN`
- `Endpoints:Http`
- The database-name part of `ConnectionStrings:Default`
- `DATABASE_ALLOW_CREATE` (maps to `Database__AllowCreate`; unset keeps the default refusal)
- `OpenSearch:IndexName`
- `LlmDocumentAnalysis:*`
- `StructaDoc:ApiKey`
- `IdentityService:AppId`
- `IdentityService:AppSecret`

The following configuration has moved into the shared Consul KV:

- `config/ruoyu/shared.json`
  - `PostgreSql:Host`
  - `PostgreSql:Port`
  - `PostgreSql:Username`
  - `PostgreSql:Password`
  - `Oss:InternalEndpoint`
  - `Oss:InternalSecure`
  - `Oss:AccessKey`
  - `Oss:SecretKey`
  - `Oss:BucketName`
  - `Oss:PublicBaseUrl`
  - `OpenSearch:Url`
  - `Loki:Uri`
- `config/ruoyu/service-endpoints.json`
  - `IdentityService:Authority`
  - `IdentityService:Issuer`
  - `IdentityService:AdditionalValidIssuers`
  - `IdentityService:Audience`
  - `IdentityService:RequireHttpsMetadata`
  - `IdentityService:ClockSkewSeconds`
  - `DocthecaService:Url` (for callers accessing Doctheca)
  - `StructaDoc:BaseUrl` (Doctheca calling the external StructaDoc parse service)
- `config/ruoyu/serilog.json`
  - `Serilog:MinimumLevel:*` (no longer consumed by Doctheca: the logging migration retired the
    `Serilog` configuration section and levels are now configured in code; the shared KV entry
    may still serve other Ruoyu services)

> `Database:Name`, `OpenSearch:IndexName`, `LlmDocumentAnalysis:*`, `DocumentAudio:*`, `InternalApi:*` and `StructaDoc:ApiKey` are all Doctheca-private configuration and do not go into the shared KV; `StructaDoc:BaseUrl` lives in the shared KV `service-endpoints.json`.

## Environment Variables

| Variable | Default | Description |
|------|--------|------|
| `CONSUL_HTTP_ADDR` | `192.168.100.10:8500` | Consul HTTP API address; the repository value is an example internal LAN address — replace it with the actual address at deployment time |
| `CONSUL_TOKEN` | (empty) | Consul ACL token (required when ACLs are enabled) |
| `CONSUL_KV_PREFIX` | `config/ruoyu` | Consul shared KV prefix |
| `CONSUL_CACHE_DIR` | `./data/consul` | Consul local cache directory |
| `USE_LOCAL_OSS` | (unset) | Set to `1` to use local file-system storage instead of S3 |
| `OSS_LOCAL_PATH` | `data/oss` | Local file-storage directory (used only when `USE_LOCAL_OSS=1`) |
| `IDENTITY_APP_ID` | none | Doctheca's dedicated AppId in SignaCore; mapped to `IdentityService__AppId` at startup |
| `IDENTITY_APP_SECRET` | none | Doctheca AppSecret; injected only from deployment secrets and mapped to `IdentityService__AppSecret` at startup |

LLM document-analysis configuration is injected via environment variables in `start.sh`; secrets are never committed to the repository:

| Environment variable | Default | Description |
|------|------|------|
| `LLM_API_KEY` | empty | Maps to `LlmDocumentAnalysis__ApiKey`; must be set to enable document analysis |
| `LLM_BASE_URL` | `https://api.siliconflow.cn/v1` | OpenAI-compatible API address |
| `LLM_MODEL` | `Qwen/Qwen2.5-7B-Instruct` | Document-analysis model |
| `LLM_CONTEXT_LENGTH` | `128K` | Document-analysis context length |

## Internal API

All implemented anonymous GET routes under `/internal/v1/` are always mapped, including catalogs,
current structure, node content/images, search, audio lists and token-protected audio bytes.
The obsolete `InternalApi:Enabled` setting is ignored regardless of value. `start.sh` does not
forward arbitrary host environment variables; inject supported settings into the container directly.

Before deployment, restrict **all `/internal/*` paths** on port 5012 to the internal network using
trusted firewall/proxy routing. Block the entire case-insensitive `/internal` path segment at
public ingress, including `/internal` itself, and prevent direct public access to the container
port. The API has no caller authentication or per-document access control. Existing admin
authentication, CSRF, SPA/static files and health checks keep their current behavior.
Unknown internal paths and unsupported methods return fixed JSON 404, never SPA
HTML. Catalogs, current trees, revision-checked node content, owned image bytes and subtree search are available; see
[Internal API](../Integration/InternalApi.md). Audio lists and byte playback require complete internal S3 settings.
Image responses never redirect to storage, carry no-store/nosniff headers, and allow only the
documented raster image media types. Do not log image bytes, upstream error text or source references;
the StructaDoc client disables URI logging and consumes no provider error body for asset reads.
Request cancellation releases streams; a failure after response start aborts the connection.
Search uses bounded strict cursors and current-node ownership checks, with the existing eventually
consistent OpenSearch subtree index. Engine failures return empty results with fixed safe diagnostics;
query text, request JSON and provider bodies are not logged. An already-sent search read may finish
after caller cancellation, but the cancelled request cannot return a successful search response.

For example, place this case-insensitive nginx rule before any general proxy location and do not
add a `^~ /` location that would suppress regex matching:

```nginx
# Public ingress: block /internal itself and every descendant, for every HTTP method.
location ~* ^/internal(?:/|$) {
    return 404;
}
location / {
    proxy_pass http://doctheca:5012;
}
```

Also block direct public access to port 5012; this nginx example protects only proxied traffic.
Trusted internal callers may reach the service through a separate private network route.

### Upgrade and rollback (#127)

No database, schema, object layout, data, port or topology migration is required. Before upgrading,
ensure public ingress blocks `/internal/*`, remove `InternalApi:Enabled` and `DocumentAudio:Enabled`,
and correct malformed audio tunables. Both obsolete keys are ignored even when false or invalid;
one startup Warning lists only the obsolete key names present. All audio numeric keys are read
once after Consul loading and before initialization; changes require a restart. A missing numeric
key uses its default, while an empty, non-integer, overflowing or invalid value refuses startup
with a fixed key-name diagnostic. This happens even when S3 is incomplete or LocalFile is selected.

Rolling back to the previous image requires setting **both** old enable switches to `true` again
for the same behavior. Keep public-ingress restrictions in place. No data rollback is needed.

## OSS Address Configuration

- `Oss:InternalEndpoint` / `Oss:InternalSecure` are used for server-side uploads, downloads and bucket operations; when deploying
  SeaweedFS standalone, fill in its server `IP:published-port` and the actual protocol.
- `Oss:PublicBaseUrl` is used to generate browser-accessible presigned addresses; in production it is
  `https://ry.zhoufan.asia/oss`.
- OSS addresses come from Consul `config/ruoyu/shared.json`; restart Doctheca for changes to take effect.
- The public-network reverse proxy for `/oss/` is managed by User Web Nginx; its upstream address is not generated dynamically from Consul,
  so when migrating SeaweedFS you must also modify `conf/nginx.conf` in the User Web deployment directory and restart User Web.

## Legacy S3 downloads

The S3 client is shared for the lifetime of the host. Downloads that need a seekable stream
for range requests or parser input keep up to 64 KiB in memory and spill larger payloads to
the ASP.NET temporary directory. Provide a private, writable, disk-backed `ASPNETCORE_TEMP`
(or the OS temporary directory) and budget for the full size of concurrent legacy reads.
The files are removed when their streams close. Avoid memory-backed volumes when the objective
is to reduce resident memory. Direct source downloads continue to stream to the response.

## Structure Audio Storage (issue #90)

The persistence and object-lifecycle foundation (#107) reserves `audio/` in the existing S3 bucket.
Only `StructureAudioStore` can write/delete this prefix; keys are `audio/{parseId:N}/{audioId:N}{extension}`.
Legacy uploads and parse images stay read-only. Administrator import/review (#108) is available from the structure editor; administrator temporary playback (#109) is also available.

Audio import, persistence and administrator orphan-sweep are available exactly when S3 is selected
(not `USE_LOCAL_OSS=1`) and `Oss:InternalEndpoint`, `Oss:AccessKey`, `Oss:SecretKey` and
`Oss:BucketName` are complete. `DocumentAudio:Enabled` is obsolete and ignored.
`Oss:PublicBaseUrl` is not required for import, cleanup or internal proxy playback.
Missing S3 settings disable recovery without constructing a client; document/structure reads remain
available, while legacy storage operations keep their existing configuration requirements.
Diagnostics contain only key names. `DocumentAudio:MaxFileBytes` defaults to 20971520 (20 MiB), and `DocumentAudio:MaxArchiveBytes` to 209715200 (200 MiB) for uploaded file bytes and the expanded total across the entire request. Limits must be positive, file <= archive, and archive <= Int64.MaxValue - 1048576. The full multipart body allows only 1 MiB additional overhead. Imports are capped at 1000 audio files, 4000 ZIP entries, 1000-character paths and 255-character segments. Invalid numeric settings refuse startup before database initialization or HTTP listening. Request/expanded overflow returns 413; invalid batches/per-file excess return 400, with no object or row writes. `DocumentAudio:PlaybackLinkSeconds` defaults to 300 seconds and allows 60–3600. Invalid/malformed TTL refuses startup. Missing/invalid `Oss:PublicBaseUrl` disables administrator playback only. Playback never falls back to the internal address. The public host must be browser-reachable (HTTPS for an HTTPS console); a path-prefix proxy must strip the prefix and preserve signed Host/query. Signing uses the standard `us-east-1` region without public endpoint discovery. Configure S3/proxy CORS for actual console origins when fetch/WebAudio is used, and allow required GET/HEAD/Range behavior. Internal object checks have a 30-second combined playback deadline. Treat the signed URL as a temporary credential: no logs, persistence, HAR/traces or analytics. Issued URLs may remain usable until expiry after deletion/replacement/disable, and expiry does not stop an already-open stream.

After a parse/document deletion, object cleanup is best-effort. An administrator can call
`POST /admin/structure-audio/orphan-sweep` to remove unreferenced `audio/` objects older than one
hour; recent, referenced and legacy objects are preserved. An unconfigured/unavailable store returns a
safe 503. See [StructureAudio](../modules/StructureAudio.md).

`IdentityService:Authority/Audience/RequireHttpsMetadata`
are provided by Consul; `appsettings.json` only keeps the local-development fallback.

## Downstream Dependencies

| Dependency | Port | Purpose |
|------|------|------|
| PostgreSQL | 5432 | Primary database (`doctheca`) |
| OpenSearch | 9200 | Full-text search index |
| MinIO / SeaweedFS | Deployment-dependent (default 8333) | Object storage (S3-compatible; address comes from Consul `Oss:InternalEndpoint`): legacy objects read-only, structure audio under `audio/` |
| Consul | 8500 | Shared configuration reads and service registration |
| Loki | 3100 | Log aggregation (configured via Consul `Loki:Uri`) |
| SignaCore | 5002 | Hosted admin login, standard RP-initiated logout, OIDC discovery/JWKS |

## Admin Authentication Configuration

Hosted administration configuration (replace example hostnames and inject credentials):

```json
{
  "AdminOidc": {
    "RedirectUri": "https://admin.example.test/admin/auth/oidc/callback",
    "PostLogoutRedirectUri": "https://admin.example.test/admin/auth/oidc/logout/return"
  },
  "IdentityService": {
    "Authority": "https://identity.example.test",
    "Issuer": "https://identity.example.test",
    "Audience": "QuantumZhou.microservices",
    "RequireHttpsMetadata": true,
    "AppId": "<deployment-secret>",
    "AppSecret": "<deployment-secret>"
  }
}
```

Register a Confidential SignaCore client with PerApplication audience and exact callback and
post-logout registrations; the registered post-logout URI is what the standard RP-initiated
logout presents at SignaCore's `end_session_endpoint`, so the SignaCore version must publish it.
AppId/AppSecret remain required server-only backchannel credentials;
existing Bearer trust/audience configuration remains independent. Inject secrets at runtime.
The current SPA uses [hosted login](../modules/AdminAuthentication/07-HostedLogin.md).

Canonical HTTP and HTTPS callback/post-logout pairs are accepted in every environment, with
matching scheme, host and port and exact registered paths. All hosted Cookie carriers and
their clear operations follow the configured external callback scheme: HTTPS uses Secure, HTTP
omits it, independently of environment and inbound scheme. For TLS termination, keep HTTPS
callbacks and existing trusted forwarded-scheme handling; ASP.NET antiforgery issuance/validation needs an
effective HTTPS request for that profile. No proxy configuration redesign is included.

Operators choose browser/backchannel network and TLS protection. Plain HTTP provides no network
confidentiality, integrity or listener authenticity. For HTTP Authority or Issuer, explicitly set
`IdentityService:RequireHttpsMetadata=false`; the independent Bearer default remains `true` and
issuer/audience checks are unchanged. HTTPS deployments need no configuration migration. Missing required login keys permit service startup,
log a fixed code and missing key names, and return fixed 503 on all hosted routes. Complete
nonempty invalid configuration still refuses startup. Missing Bearer trust rejects all credentials.
Configuration recovery requires restart. `start.sh` no longer fails early when client credentials
are empty, so liveness/static serving can run while operators finish registration.

Old POST login/refresh/logout return fixed 410 JSON without body binding or provider calls; old
access/refresh token Cookies are ignored. `AdminOidc:Enabled`, `Authentication:CookieSecure` and
`DOCTHECA_COOKIE_SECURE` are retired. Follow [Breaking changes and upgrade](HostedLoginUpgrade.md)
for the matched-image rollback. The preceding image refuses Production HTTP: restore HTTPS
registrations/configuration before rolling back and sign in again. No SQL/data rollback applies.

## Logging Configuration

Doctheca logs through the `ServiceMantle.Logging` pipeline (Console sink + optional Grafana Loki remote sink). The wiring lives in `src/Host/LoggingExtensions.cs` and is registered in `Program.cs` via `builder.AddLoggingPipeline()` after the Consul configuration source. All direct ServiceMantle packages (`ServiceMantle`, `.Web`, `.Diagnostics`, `.Logging`, `.Database.PostgreSql`, and `.Persistence.Relational`) are pinned to the same official **0.3.3** release. Do not float these versions.

### Log Levels

Levels are configured in code, not in `appsettings.json`: minimum level Information, with Warning overrides for `Microsoft.AspNetCore` and `Microsoft.EntityFrameworkCore.Database.Command`. The legacy `Serilog` configuration section is retired. The `Logging:LogLevel` section in `appsettings.json` remains only as the framework pre-filter for the few runtime components outside the library pipeline; it does not promise to cover the pipeline floor.

### Log Identity Fields

Every log entry carries identity fields from explicit `ServiceLogContext` scopes:

| Field | Source | Description |
|------|------|------|
| ServiceName | ServiceMantle `ServiceId` | Fixed as `doctheca` (lowercase; distinct from the Loki stream label `Doctheca`) |
| ServiceVersion | Entry assembly informational version | Resolved at startup |
| InstanceId | Per host build | `doctheca-<32 lowercase hex characters>`, regenerated on every restart |
| CorrelationId | Per HTTP request | Only inside the request scope (see ErrorHandling.md) |

The existing `StructaDoc` named HttpClient explicitly uses `AddServiceMantleCorrelationIdPropagation`: an internal call made within a request carries the middleware-resolved `x-correlation-id`. An explicit outgoing header is preserved; calls without HttpContext do not invent an ID. The pooled handler reads the current context on each send. Base URL, 300-second default timeout, and the StructaDoc ApiKey remain unchanged. Standard OIDC discovery/token backchannels, OpenAI, Consul, object storage, and OpenSearch do not opt in. Destination and redirect trust remain the caller’s responsibility. `InstanceId.CreateRandom` retains the per-host `doctheca-<Guid:N>` format and performs no persistence. This upgrade adds no configuration or data migration; rollback redeploys the previous code and matching package set.

Scope lifetimes: HTTP requests use the ServiceMantle request scope; host startup diagnostics/initialization run inside one explicit startup scope; the StructaDoc parse worker opens one worker-lifetime scope. The legacy global Serilog enrichers, including `MachineName` and `ThreadId`, are retired — dashboards keyed on those fields must switch to `InstanceId`/`ServiceName`.

### Loki Address Injection

The Loki address comes exclusively from the `Loki:Uri` configuration key:

| Source | Example value | Description |
|------|--------|------|
| `Loki:Uri` config key | http://ruoyu-loki:3100 | Recommended to be provided by Consul `config/ruoyu/shared.json` |
| `Loki:Uri` (fallback) | http://localhost:3100 | Fallback address in appsettings.json |

> **Empty value**: an empty `Loki:Uri` disables the remote sink (Console stays on and no remote request is created). The legacy fallback to a hard-coded `Serilog:WriteTo:1:Args:uri` address is gone — operators must set `Loki:Uri` explicitly.
>
> **Plain HTTP**: ServiceMantle 0.3.3 accepts HTTP and HTTPS Loki endpoints without a separate switch. Keeping intranet HTTP is a deliberate acceptance that log content travels in cleartext on that path, not an automatic presumption of network trust. Use HTTPS whenever the path crosses an untrusted network.
>
> **Invalid values**: a malformed or credential-bearing URI (userinfo, query, or fragment) fails the host start with the safe code `loki.invalid_endpoint` without echoing the configured value.
>
> **Fault tolerance**: when Loki is unreachable or answers 503, the sink retries/drops inside its bounded in-memory queue and never blocks business requests; shutdown performs a bounded flush/drain (no exactly-once delivery and no flush guarantee after SIGKILL). `start.sh` does not pass a `LOKI_URI` environment variable; the Loki address is provided entirely by Consul.

The Loki stream labels stay fixed at `{service="Doctheca"}` plus the sink-owned `level` label, so existing Grafana queries and dashboards keep working.

### Startup Diagnostics

At startup the service outputs the Consul pull process and a summary of the final effective configuration, including the `LokiUri` field, making it easy to check whether the Loki address was loaded from Consul correctly. These startup logs run inside the explicit startup identity scope.

## Database Configuration

The code uses `UseNpgsql`. Run PostgreSQL for local development.

The database connection string is assembled at runtime from the following two parts:

- Shared Consul configuration: `PostgreSql:Host/Port/Username/Password`
- Service-private configuration: `Database:Name=doctheca`

After startup, if the configuration is correct, the diagnostic logs should show the final effective PostgreSQL host and database name.

### Database creation policy (`Database:AllowCreate`)

| Key | Default | Values | Description |
|-----|---------|--------|-------------|
| `Database:AllowCreate` (env `Database__AllowCreate`) | `false` | `true` / `false` only | Whether startup may create the target database when it is verifiably missing. Any other value refuses startup with `database_target_preparation.invalid_target`. |

- By default a missing `doctheca` database refuses startup with the fixed error code
  `database_target_preparation.creation_not_allowed` and writes nothing. Implicit database creation (the old
  EF `Migrate` behavior) is retired.
- Deployments that relied on implicit creation must either create the database manually before
  upgrading (`CREATE DATABASE doctheca OWNER <migration user>;`) or set
  `Database__AllowCreate=true`. With creation enabled, the migration account needs CREATEDB and
  access to the `postgres` maintenance database; the maintenance connection uses the same
  credentials as the target connection string (only the database name differs) and never reaches
  the logs.
- Unreachable servers, authentication or permission failures, and server/database identity
  conflicts are refused with the provider's safe `database_target_preparation.*` codes — never
  answered with a creation fallback.

### ServiceMantle 0.3.0 upgrade and rollback

Startup now calls the shared `StartupDatabaseGate` directly once, after LLM initialization and before OpenSearch initialization; no automatic hosted gate is registered. Health uses the shared scoped `EfCoreHealthSnapshotSource<DocthecaDbContext>` in MappedSchema mode, with a 3-second probe budget. The existing HTTP routes, JSON fields, readiness error codes, and anonymous access remain unchanged. Connection-opening failures, including SQLSTATE class 28 authentication failures, still map to `doctheca.database_unreachable`.

Update operational alerts for these two intentional code changes:

| Previous code | Current code |
|---|---|
| `DOCTHECA_DB_CREATION_NOT_ALLOWED` | `database_target_preparation.creation_not_allowed` |
| `DOCTHECA_DB_ALLOW_CREATE_INVALID` | `database_target_preparation.invalid_target` |

There is no schema/data migration or new configuration switch in this package upgrade. Keep existing backups and stop the old version during upgrades. Roll back by redeploying the previous image against the same existing compatible database and reverting alert codes; no database rollback script is required. Creation and committed migration effects are not undone after a later failure or cancellation.

### Multi-instance startup semantics

Startup database work runs in three phases (see [Migrations](../database/migrations.md)):
deployment validation, target preparation, and migration orchestration under a PostgreSQL session
advisory lock keyed by the `doctheca` service id. When several instances start against the same
database, only the lock holder executes the migration; the others wait (fixed 30-second acquire
budget), re-read the state, and skip. Lock timeout, lease loss, a too-new database version, a
failed migration, or a mismatching final state all exit the process non-zero with the safe
`migration.*` error codes. During an upgrade window, stop the old (lock-free) version first — do
not mix old and new versions against the same database. The readiness `migrationStatus` field
follows the same orchestration result (`succeeded` only after the held-lock final inspection
passed).

### Document structure upgrade (issue #89)

The first start of the image containing migration `20261021094612_AddDocumentStructure` migrates the
database in place (new nullable columns, three new tables, `sequence` backfilled for every block)
and recreates the OpenSearch index for mapping version 3. Afterwards, call
`POST /admin/search-index/reindex` once (or click 重建检索索引 on the parse results page) to restore
search. Rolling back to the previous image requires the documented down script first; see
[Migrations — Document Structure Upgrade](../database/migrations.md#document-structure-upgrade-issue-89).

### Structure audio upgrade (issue #90)

The first start of the image containing migration `20261021153535_AddStructureAudio` only creates the
`document_structure_audio` table; no existing table or the OpenSearch mapping changes. It delivers
the persistence/cleanup foundation (#107). Import/review (#108) and read-only administrator playback (#109) reuse this schema without a new migration. Reverting only the playback image removes those routes/player without changing audio data. Before
upgrading, take and verify a consistent database backup together with the corresponding image,
configuration and object storage recovery set. To go back, stop all instances and restore that
pre-upgrade recovery set; post-backup writes are lost. Old images need not accept the new schema,
and image rollback never automatically runs Down migrations. The destructive audio down script
is a separate optional maintenance operation. See
[Migrations — Structure Audio Upgrade](../database/migrations.md#structure-audio-upgrade-issue-90).

### Printed page label upgrade (issue #102)

Migration `20261022160829_AddDocumentParsePages` adds only the parse-owned page-label table.
Existing file/parse/Block/image/structure/audio rows, HTTP fields and OpenSearch mapping remain
unchanged. Older parses stay readable without labels and are not backfilled from StructaDoc.
Take a verified backup before upgrading. The previous image refuses the new history ID: stop
every instance, back up, apply the page-label down script, then start the previous image. This
maintenance loses labels only; standard recovery restores the matching pre-upgrade backup.
See [Migrations — Printed Page Label Upgrade](../database/migrations.md#printed-page-label-upgrade-issue-102).

### Required-level policy upgrade (#129)

The first start containing `20261024021500_AddRequiredStructureLevels` adds the non-null
`structure_levels.required` boolean, default false for every saved level. Stop mixed-version
writers and retain a verified database backup plus its matching image/configuration. Administrator
levels gain an additive boolean/control (also in administrator tree definitions); a complete PUT
from an older client that omits the field resets it to false. The later #134 capability enforces this policy at each complete audio save; policy edits themselves retain existing recordings for review. No configuration, port, storage or search-index change is required.

An image-only downgrade is rejected by earlier schema/history checks. Standard recovery restores
the pre-upgrade backup with its matching image/configuration and loses later writes. Optional
maintenance instead stops every instance, takes a backup and runs the exact required-policy down
script before starting the preceding image; it drops policy flags only, preserving earlier rows
and objects. Re-forward resets flags false. Follow
[Migrations — Required-level policy](../database/migrations.md#required-level-policy-issue-129)
for the transactional script, later-down ordering and failure/retry contract.

## Startup Command

```bash
dotnet run --project src/Host
```

The Doctheca container uses the Docker default bridge network; it no longer joins `ruoyu-net` and no longer relies on Docker container names to reach Consul. At deployment time you must ensure the container can access the LAN address pointed to by `CONSUL_HTTP_ADDR`.

The image includes the distribution's [Tini](https://github.com/krallin/tini) package as PID 1 and starts `dotnet Doctheca.Host.dll` as its child. Tini forwards termination signals and preserves the child's exit status; callers do not need `docker run --init`. A database startup refusal exits non-zero before HTTP begins listening. `start.sh` keeps `--restart unless-stopped`, so Docker may retry a failed start: inspect the restart count and safe diagnostic code rather than treating a restarting container as ready. An explicit `--entrypoint` override bypasses the image's process wrapper.

This entrypoint change needs no configuration or database migration and keeps the port, application arguments, and HTTP contracts unchanged. Roll back by redeploying the previous image; that also restores its previous process entrypoint and failure-exit behavior. No SQL rollback is required.

To verify the built image's default entrypoint (Python 3 and a local Docker daemon required):

```bash
docker build -t doctheca:startup-verify .
python3 scripts/verify-container-startup.py doctheca:startup-verify
```

The check creates an isolated PostgreSQL 16 container/network and runtime-only synthetic credentials. Without adding `--init` or overriding the entrypoint, it checks invalid AllowCreate, missing-target default refusal, unreachable PostgreSQL, and authentication refusal for actual non-zero container exit, no HTTP listener, safe codes, no credential disclosure, and no missing-target creation. It also checks successful startup, exact health responses, a single gate invocation, and graceful SIGTERM shutdown. Containers, the network, and temporary configuration files are cleaned up. CI runs this check against the release Dockerfile image.

CI uses a separately pinned Playwright environment only for the `service-c-1`,
`service-c-2` and `service-c-3` browser shards; the other shards run the same Release
tests directly on the hosted runner, and
the production Dockerfile and this startup verifier remain unchanged. See
[CI browser environment and rollback](verification.md#github-hosted-browser-test-environment)
for its digest, host-tool mounts, cold/warm measurements and failure diagnostics.
Reverting that CI optimization restores host browser installation without any
production image, configuration or data change.

Callers access Doctheca via `DocthecaService:Url` in Consul `config/ruoyu/service-endpoints.json`. For cross-host deployments this value must be a LAN IP and host-mapped port reachable by the callers, for example:

```json
{
  "DocthecaService": {
    "Url": "http://192.168.100.10:5012"
  }
}
```

The Consul initialization script uses `cas=0` and only creates KVs that do not yet exist. Modifying the initialization JSON does not overwrite existing values; during migration you must also update the live KV. If callers read this configuration only at startup, they must also be restarted after the live KV is updated.

The post-deployment smoke check should hit `http://127.0.0.1:5012/health/live` for process liveness and `http://127.0.0.1:5012/health/ready` (or its `/health` alias) for database readiness on the Doctheca target host. Note the contract change: `/health` is now a readiness alias returning `200 {"status":"ready",...}` only once the startup initializer completed and a read-only schema probe succeeded, and `503 {"status":"not_ready",...}` otherwise — it no longer returns the old always-`healthy` payload with a `timestamp`.

The service automatically performs the following at startup:
1. `IDocumentAnalysisService.InitializeAsync` — LLM initialization (if an ApiKey is configured)
2. Shared `StartupDatabaseGate` — deployment validation, explicit target preparation, and `MigrationExecutor` under the PostgreSQL session advisory lock; the gate publishes success only after the held-lock final inspection passes (see [Migrations](../database/migrations.md))
3. `IndexService.EnsureIndexAsync` — create the search index (best-effort)

## Prebuilt Images & Version Releases

Newly published release images contain both `linux/amd64` and `linux/arm64` under the same
tag. Docker selects the matching platform automatically, including ARM64 when Colima
runs an `aarch64` VM on Apple Silicon. Existing version tags are unchanged; use a
version published after multi-platform support was added. `docker buildx imagetools
inspect <image>:<tag>` lists the platforms included in a published tag.

The Node and .NET SDK stages run on the build host and produce static web assets and
framework-dependent assemblies. The runtime base image and OS packages follow the
target architecture. CI builds both complete images on release tags without publishing them
first, and publishing waits for that check as well as the existing tests.


`start.sh` runs the locally built `doctheca:latest` by default; when using a published image, specify `IMAGE_REPO` and `IMAGE_TAG`:

```bash
docker pull ghcr.io/philfanzhou/doctheca:0.1.0
IMAGE_REPO=ghcr.io/philfanzhou/doctheca IMAGE_TAG=0.1.0 ./start.sh
```

GitHub Actions (`.github/workflows/ci.yml`) runs builds, tests and image builds on PRs, `main` pushes and release tags; only release tags publish images to `ghcr.io/philfanzhou/doctheca` or create GitHub Releases.

| Trigger | Published image tag | GitHub Release |
|------|---------------|----------------|
| Merge to `main` | none (CI only) | none |
| `vMAJOR.MINOR.PATCH` tag | `MAJOR.MINOR.PATCH`, `MAJOR.MINOR`, `latest` | Formal release, marked as latest |
| `vMAJOR.MINOR.PATCH-rc.NUMBER` tag | `MAJOR.MINOR.PATCH-rc.NUMBER` only | Pre-release; does not move `MAJOR.MINOR` or `latest` |

Releases are driven entirely by pushing tags; do not create Releases or push images manually. Git tags carry a `v` prefix (as in the other repositories of this owner) and are placed on commits already merged into `main`; the `v` is dropped from the published image tags:

```bash
git switch main && git pull
git tag -a v0.1.0 -m "v0.1.0"
git push origin v0.1.0
```

Release candidates use the `-rc.NUMBER` suffix, e.g. `git tag -a v0.1.0-rc.1 -m "v0.1.0-rc.1"`. Tags in any other format are rejected by CI.

After a tag is pushed, the full `Build & Test` must pass; then the following execute in order:

1. **Publish GHCR Image**: build both target platforms and push the image, reusing the shared BuildKit cache at `ghcr.io/philfanzhou/doctheca:buildcache`, with provenance and SBOM attached.
2. **Publish GitHub Release**: create a Release for the tag, record the digest of the actually published image, and attach the GitHub auto-generated changelog.

A Release is created only for tags whose tests pass and whose image is pullable. When the pipeline for a tag fails, neither the image nor a Release is published; fix the cause and cut a new version number — do not move a failed tag. Re-running the pipeline for a tag that already has a Release will not overwrite manually edited Release notes.

## Database Backup & Restore

```bash
# Backup
docker exec ruoyu-postgres pg_dump -U postgres doctheca | gzip > backup_doctheca_$(date +%Y%m%d_%H%M%S).sql.gz

# Restore
gunzip -c backup_doctheca_20240101_020000.sql.gz | docker exec -i ruoyu-postgres psql -U postgres -d doctheca
```

### Hosted administration frontend

The administration SPA uses [hosted login](../modules/AdminAuthentication/07-HostedLogin.md).
See [Breaking changes and upgrade](HostedLoginUpgrade.md) for registration, configuration,
retired endpoints/Cookies and the matched-image rollback contract.

### Internal audio proxy

The [internal audio contract](../Integration/InternalApi.md#direct-node-audio-and-temporary-playback)
adds always-mapped anonymous node audio list/content GETs using existing settings only. Complete internal
S3 configuration and valid 60–3600-second PlaybackLinkSeconds are required (default
300). Missing/malformed public S3 URL does not disable this proxy; administrator public signing
still requires it. LocalFile is unavailable. Restrict `/internal/*` at the network/reverse proxy;
these routes provide no caller or document authorization.

Allow bounded temporary disk capacity per active transfer up to DocumentAudio:MaxFileBytes.
The server creates unpredictable DeleteOnClose scratch files, verifies actual length and metadata,
and cancels the internal SDK copy after 30 seconds or caller cancellation. It rechecks committed
membership/identity and token expiry after buffering, before serving 200/206/416 bytes. Failures
before transfer use fixed safe errors; failures after response start abort. Expiry/revocation
cannot retract an already-admitted stream, but the next request always rechecks.

Playback links contain opaque process-local protected IDs, never S3 locations or credentials.
Do not record complete links/tokens in access logs, proxy diagnostics, traces or analytics; the
host suppresses raw hosting queries even without hosted admin login. A restart or a different
process can invalidate links early; clients must re-list. There is no cross-instance token key
sharing requirement or configuration. No database/object write, migration, package, port or
container topology change is introduced. Internal routes are always mapped; see the
[configuration upgrade and rollback](#upgrade-and-rollback-127) notes. Existing audio backup/recovery rules remain.

### Document-owned chapter/audio upgrade (#132)

Stop mixed-version writers and verify a consistent database backup before deploying migration `20261024053658_AddDocumentOwnedStructure`. Retain the matching previous image/configuration and existing object bytes. Chapters/audio survive parse deletion and successful reparse; only old content binding is detached, and new binding is explicit. Existing HTTP fields/routes remain with nullable unbound parse/range/page fields. Ephemeral internal audio capability v2 invalidates old process-local links consistently with restart; request fresh links. No dependency, key, port or container topology changes.

An old image cannot run against the new schema/history. Standard rollback restores the verified backup with its matching image/configuration and loses subsequent database writes. The optional EF/[SQL Down](../database/rollback/20261024053658_AddDocumentOwnedStructure.down.sql) refuses unbound, parse-deleted, rebound or otherwise unrepresentable ownership before writes; it never creates fake parses or deletes retained history/audio. Follow [the complete recovery contract](../database/migrations.md#document-owned-structure-132), applying later Down scripts first. Container maintenance verification now reverses ownership before required-policy/classification and earlier migrations.


The #133 administrator book/current-tree authoring capability adds no migration, backfill, ordering rewrite, object copy, configuration or deployment topology. It reuses #132's nullable source/binding and stable tree columns. Reverting to the #132 application hides the new authoring/source entry points while retaining data; source-free books still have no parse. Downgrading the ownership schema remains subject to its representability refusal and verified backup/matching-image recovery. Never invent parses to make a downgrade pass.

### Document audio import and Required saves (#134)

This capability adds no schema/history/backfill, object rewrite, package, configuration or deployment topology. New document imports have null immutable parse provenance and use `audio/documents/{documentFileId:N}/{audioId:N}{extension}` in the existing audio bucket. Legacy parse-prefixed keys/IDs/bytes are unchanged. Missing public S3 addressing disables only administrator signing; internal same-origin playback/import/cleanup remain available.

The administrator audio page now previews in memory and submits additions, explicit targets, existing link edits/removals once; every retained file must satisfy the committed Required-level graph. Old clients that rely on matching to confirm links must send explicit targets, and invalid existing retained audio must be fixed/removed before the next import/review Save. Single-file DELETE remains recovery. Policy edits retain data and playback.

An older binary cannot read the new namespace even though no migration was added. Stop mixed-version writers, retain audio objects, and restore a compatible image or a verified database backup with its matching image/configuration/storage set. Restoring that backup loses subsequent metadata writes. Do not delete bytes, fabricate parses or rewrite old keys to make an image-only downgrade appear compatible. The existing ownership-schema Down refusal and backup procedure still apply. See [audio usage and API](../modules/StructureAudio.md).

## PostgreSQL connection pool budgets

Pool settings are service-private, under `Database:Pool`; do not put one maximum for every
consumer in the shared Consul KV. Environment variables use double underscores, for example
`Database__Pool__MaximumSize=6`. Supported keys are:

| Key | Npgsql connection-string option | Valid values |
| --- | --- | --- |
| `MaximumSize` | `Maximum Pool Size` | integer >= 1 |
| `MinimumSize` | `Minimum Pool Size` | integer >= 0, no greater than the maximum |
| `IdleLifetimeSeconds` | `Connection Idle Lifetime` | integer >= 0 |
| `PruningIntervalSeconds` | `Connection Pruning Interval` | integer >= 1 |
| `ConnectionLifetimeSeconds` | `Connection Lifetime` | integer >= 0 |
| `ConnectionTimeoutSeconds` | `Timeout` | integer 0–1024 |
| `CommandTimeoutSeconds` | `Command Timeout` | integer >= 0 |

With pooling enabled, idle lifetime must be at least the pruning interval (defaults: 300 and 10 seconds).
`MaximumSize` limits physical connections only when pooling is enabled. Mixed aliases follow Npgsql's
last-value-wins rule.

`Database:ApplicationName` optionally sets `Application Name`. It must be nonempty and contain
no control characters. Explicit service settings override fallback connection-string pool
options. When shared PostgreSQL credentials are complete, they still replace fallback host,
port, database and credentials; only the listed pool/timing options, `Pooling` and application
name survive from the fallback. Without complete shared credentials, the ordinary fallback
connection string remains supported and receives the same explicit service overrides.
Malformed values fail startup with a fixed message and no configuration values or inner exception.
Omitted settings preserve driver defaults; adding this capability alone does not impose a budget.

Startup logs report effective pool sizes, idle/pruning intervals, connection timeout and pooling
state without credentials. Confirm the effective values after rebuilding every consumer.
Budget the sum of maximum sizes across every pool and service replica below both the shared
login role limit and PostgreSQL's total connection limit, leaving room for identity, maintenance
and migrations. Include background workers and separate pools with different connection strings.
A closed logical connection usually returns its physical connection to its own pool; that idle
connection still counts against the login role limit. Shorter transactions and HTTP throttling
therefore complement pool budgets rather than replacing them. No schema or data migration is
required. Rollback removes the service-specific overrides and restores the previous application
version; it does not change database role limits or learning records.

## Pool budget in the launch script

Export `Database__Pool__MaximumSize`, `Database__Pool__MinimumSize` and
`Database__ApplicationName` per service before calling `start.sh`.
For example, a maximum of 6 and minimum of 0 allow one pooled data source per
replica to use up to six physical sessions. Include all replicas and rollout
overlap in the server budget. The script accepts positive maxima and nonnegative
minima in decimal without leading zeros (up to nine digits). Set both together.
Confirm pooling is enabled and inspect the effective settings at startup and in
`pg_stat_activity`. Unset these variables and recreate the container with its
previous configuration to roll back.

The script also passes through the optional `Database__Pool__IdleLifetimeSeconds`
and `Database__Pool__PruningIntervalSeconds`. Use positive decimal integers up
to nine digits. Configure them together, for example 60 and 5. The idle lifetime
must cover the pruning interval. Verify session counts and connection checkout
latency after a burst. Restore the previous settings to roll back.

## Resource cleanup

Deploy StructaDoc with caller-bound receipts before this service. Use a dedicated API client, database, bucket namespace and OpenSearch index for each environment. Set a stable unique `Cleanup__Namespace` per environment, especially when internal service hostnames repeat. Preserve the identity across restarts. Stop workers and isolate network access when restoring database copies. Never point a clone at the original storage or search endpoint.

A successful administrative delete acknowledges local removal and returns `cleanupPending`. The same transaction records file or parse index, remote identity, legacy keys and applicable audio. A single elected worker checks up to 32 tasks every five seconds, backing off on failure. A remote 202 requires polling, and a missing response without a receipt requires review. Shared references and all document-owned structure/audio survive parse-only deletion. A missing original is never a reason to delete a document. Explicit deletions continue regardless of inventory mode.

Set `Cleanup__Mode` to Off, Audit (default) or Automatic. Audit inventories after two minutes and then daily. Automatic additionally resolves unattached upload/submission reservations after 24 hours, requeues known late index writes and retires eligible legacy objects. Only exact keys captured at deletion in documents/mineru/, documents/mineru-upload/ and documents/doclibrary-files/ qualify. Local filesystem inventory is unsupported. Audio inventory and unknown historical objects are report-only. Explicit audio cleanup requires a matching document or origin parse, audio ID, extension and media type. The deletion endpoint attempts up to 64 tracks after the commit and leaves unfinished work to the durable queue. It holds the existing key lease through the final reference check. Do not enable Automatic without testing failed If-Match deletes against a dedicated immutable namespace.

S3 listing must finish within 100,000 entries. An unchanged version must survive seven days of observation. A restored reference, changed version or missing proof prevents retirement. Per pass limits are 32 objects, 32 MiB each, 64 MiB total. Recovery bytes are committed in PostgreSQL before a conditional DELETE. For recovery stop the worker and writers, verify SHA-256, restore to an unused key with the recorded media type, reconcile metadata from a consistent backup and verify download before resuming in Audit. The journal cannot replace normal backups of explicit user deletions.

The administrator overview reads `GET /admin/document-files/cleanup` for counts and up to 100 redacted attention records. `POST /admin/document-files/cleanup/{id}/retry` brings a retry or pending confirmation forward. Neither endpoint can force removal. Investigate repeated failures, namespace mismatches and review rows before enabling automation. Never delete unknown objects by age.

## Optional download concurrency

When large downloads contend with interactive writes on a shared storage node,
set `Oss__DownloadConcurrency` to a positive integer from 1 to 9999 before
running `start.sh`. This sets `Oss:DownloadConcurrency`. Omit the setting
to keep the previous unlimited behavior.

The per-instance limit applies to legacy S3 downloads while they are buffered to a seekable stream. The slot is released before the caller reads the buffered file. Direct streaming, uploads and signing are unchanged.
Waiting callers can cancel. Budget all replicas together. A lower limit can
increase download latency. Compare download throughput and P95 with edit
and CRUD P95 under concurrent load before retaining a value. To roll back,
remove the setting and restart the service.

## Browser logout

The admin button submits an antiforgery-protected POST as a navigation. Allow the browser
to follow the provider redirect and registered return URI. Cross-origin XHR cannot perform
this step. The fixed local-only page means the upstream session may still be active.

For split networks, set `AdminOidc:BrowserOrigin` to the trusted provider origin without a trailing slash.
Only authorization and logout navigation use it. Discovery, issuer validation and code exchange stay on
the configured authority. HTTP requires an HTTP callback on the same host.
