# Developer guide

`PostgresSchemaExplorer` takes one startup snapshot. `ToolCatalog` applies
comment metadata and policy once; its generated definitions drive both MCP
tool listing and dispatch. `DataOperations` validates identifiers against that
snapshot and parameterizes values. Do not add a raw SQL tool.

`RequestDatabaseContext` applies timeout, role, and claims on each request.
Non-procedure calls always run in a transaction; when writes are disabled the
transaction is read-only. Procedures use session settings because they may
manage their own transactions, and reset them before returning a connection to
the pool. Keep this reset fail-closed.

`dotnet test PostgresDataMCP.sln -c Release` runs unit and isolated
Testcontainers integration tests. `eng/PackageSmokeTests` consumes packed
packages without source project references. `eng/check-container.sh` builds and
exercises a separate Compose project and cleans up its own resources.
