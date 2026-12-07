# PostgresDataMCP-net

Expose a PostgreSQL schema as [MCP](https://modelcontextprotocol.io/) tools over
Streamable HTTP. A snapshot of tables, routines, and comments is loaded at
startup; restart the server after schema, comment, or policy changes.
There is no arbitrary SQL tool. Tables require a primary key.

**Security:** the server is read-only by default, but it is unauthenticated unless
OIDC is configured. Do not expose it to untrusted networks without authentication,
TLS, host and Origin validation, appropriate PostgreSQL grants, and row-level
security. Use a least-privilege database login; superusers and table owners can
bypass RLS. Review functions carefully: a database role can still execute any
functions for which it has permission. Comments and database output are visible
to agents and can contain prompt injection; only trusted authors should modify
comments, and agents must treat data as untrusted.

## Run

Requires .NET 10 and PostgreSQL. For a local demonstration:

```sh
export POSTGRES_PASSWORD="$(openssl rand -hex 24)"
docker compose up --build
```

The sample binds to `127.0.0.1:8080` and creates the schema in
`examples/schema.sql` on first database initialization. It uses a PostgreSQL
superuser and is for local development only. Alternatively, set
`POSTGRES_MCP_DB_CONNECTION` and run
`dotnet run --project PostgresDataMCP.Host --urls http://localhost:8080`.
The MCP endpoint is `http://localhost:8080/mcp` (or the URL selected by
`ASPNETCORE_URLS`). Configure your MCP client to use a Streamable HTTP server
at that URL. Transport is stateless; every authenticated HTTP request must carry
its bearer token.

## Configuration

| Environment variable | Meaning |
| --- | --- |
| `POSTGRES_MCP_DB_CONNECTION` | Required Npgsql connection string |
| `POSTGRES_MCP_SCHEMA` | Schema to expose; default `public` |
| `POSTGRES_MCP_ENABLE_WRITES` | `true` enables insert, update, delete, procedures and functions marked `@mcp.writes`; default `false` |
| `POSTGRES_MCP_MAX_ROWS` | Default and maximum query row count, 1–1000; default 100. Set-returning functions are also limited |
| `POSTGRES_MCP_STATEMENT_TIMEOUT` | PostgreSQL statement timeout in milliseconds; default 30000 |
| `POSTGRES_MCP_TOOL_PREFIX` | Prefix prepended to generated tool names |
| `POSTGRES_MCP_STRICT_COMMENTS` | Fail startup on unknown or malformed annotations; default `false` |
| `POSTGRES_MCP_POLICY_FILE` | Path to a JSON policy file |
| `POSTGRES_MCP_OPEN_ID_SERVER` | OIDC authority; enables JWT bearer authentication |
| `POSTGRES_MCP_AUDIENCE` | Expected JWT audience; strongly recommended |
| `POSTGRES_MCP_ROLE_MAPPING_FILE` | JSON role mapping; requires OIDC |
| `ASPNETCORE_URLS` | ASP.NET Core listening addresses |

With OIDC enabled, unauthenticated requests receive a Bearer challenge with
protected-resource metadata at `/.well-known/oauth-protected-resource/mcp`.
Configure trusted hosts and forwarded headers correctly behind a proxy: resource
URLs are derived from the incoming request. Only accept trusted proxy headers.
An unset audience disables audience validation. Configure the issuer and
audience before using authentication in production.

Role mapping translates authenticated claim values into PostgreSQL roles. The
connection user must be allowed to `SET ROLE` to the selected role. Claims are
available to RLS as transaction-local `request.jwt.claims`, with each selected
claim represented as an array of strings. The role and claims are reset after
procedures; ordinary operations use transaction-local settings.

```json
{
  "ClaimType": "role",
  "Roles": { "reader": "app_reader", "writer": "app_writer" },
  "DefaultRole": "app_reader",
  "ExposedClaims": ["sub", "tenant"]
}
```

Roles are matched exactly. An ambiguous mapping or missing mapping without a
default is denied. JWT claims retain their original claim names.

## Tools

Each table has `{table}_query` and `{table}_get`. With writes enabled it also
has `{table}_insert`, `{table}_update`, and `{table}_delete`. Get, update, and
delete use the real primary-key columns, including composite keys. Update
requires at least one non-key writable column; generated columns and
`GENERATED ALWAYS` identity columns are not writable.

Query accepts optional equality filters named for columns, plus `filters`
containing `{ "field": "...", "operator": "=", "value": ... }` objects.
Operators are `=`, `<>`, `>`, `<`, `>=`, `<=`, and `LIKE`; `LIKE` searches
for a substring. `order_by`, `order_dir` (`ASC`/`DESC`), `limit`, and `offset`
control paging. These names are reserved query inputs; exclude the query action
in policy if a table has a conflicting column. Responses contain both JSON text
and structured content (`rows`, `total_count`, `limit`, `offset`, `has_more`;
or `row` / `affected` for other actions).

Functions are `fn_{name}`; procedures are `sp_{name}` and require writes.
Overloaded routines have an eight-character signature suffix, with the full
signature ID in tool metadata. Functions in read-only mode run in read-only
transactions, including volatile functions. PostgreSQL rejects writes attempted
inside those transactions. Routines return `result`, `rows`, or
`outputParameters` as appropriate.

Names are sanitized to ASCII letters, digits, `_`, and `-` and limited to 64
characters with a hash suffix. Collisions fail startup. Schema discovery rejects
unsupported table column types and skips unsupported routines. Multidimensional
arrays are unsupported.

## Comment annotations

Free text is the description. Lines beginning `@mcp.` are annotations, with
values after a space; a trailing backslash continues onto the next line.
Repeated examples are supported. Unknown or malformed lines warn, or fail in
strict mode. Text is whitespace-normalized, stripped of control characters,
and capped at 1024 characters by default.

| Object | Annotations |
| --- | --- |
| Schema | `@mcp.instructions` overrides free-text server instructions |
| Table | `@mcp.name`, `@mcp.description`, `@mcp.<action>.description`, `@mcp.<action>.title`, `@mcp.<action>.example` |
| Column | `@mcp.description`, `@mcp.enum` (comma-separated), `@mcp.example`, `@mcp.format` |
| Routine | `@mcp.name`, `@mcp.description`, `@mcp.title`, `@mcp.param.<argument>`, `@mcp.example`, `@mcp.readonly`, `@mcp.writes` |

Actions are `query`, `get`, `insert`, `update`, and `delete`. `@mcp.readonly`
only sets a tool hint; it is not an access control. `@mcp.writes` hides a
function unless writes are enabled. Comments cannot grant access. Examples and
enum values must be valid for the PostgreSQL type.

```sql
COMMENT ON TABLE orders IS 'Customer orders.
@mcp.query.description Search by status.
@mcp.query.example {"status":"open","limit":20}';
COMMENT ON COLUMN orders.status IS 'Lifecycle state
@mcp.enum open, shipped, cancelled';
```

## Policy and embedding

See `examples/policy.json`. `Excluded_Tables` and `Excluded_Procs` filter
database objects; routine entries can use `name/full-signature-id`.
`Excluded_Actions` maps table names or `*` to actions. `Allowed_Actions` is a
per-table allowlist. `Excluded_Tools` matches final names using `*` globs.
The write gate is evaluated first. Excluded tools are not registered.
Unmatched policy entries are logged. Policy is not per-user authorization:
use database grants/RLS and optionally implement `IAccessValidator`.

Embed the `PostgresDataMCP` and `PostgresDataMCP.Contracts` packages:

```csharp
builder.Services.AddPostgresDataMCP(options =>
{
    options.ConnectionString = connectionString;
    options.Schema = "public";
});
var app = builder.Build();
await app.MapPostgresDataMCPAsync("/mcp");
await app.RunAsync();
```

Register an `IAccessValidator` to reject a call by throwing
`UnauthorizedAccessException`. Its context provides the authenticated principal,
object metadata, action, arguments, and cancellation token. Database grants and
RLS remain the primary enforcement boundary.

## Build and release

Run `dotnet test PostgresDataMCP.sln -c Release`; integration tests require
Docker. CI also packs both libraries, tests a separate package consumer, and
smoke-tests the container. To publish, configure NuGet trusted publishing for
both package IDs and the GitHub `nuget` environment with `NUGET_USER`, then push
a `v*` version tag reachable from `main`. Publishing is gated by validation.
