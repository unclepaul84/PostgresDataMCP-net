# Requirements

- .NET 10 and PostgreSQL with schema discovery permissions.
- Streamable HTTP MCP tools generated from one startup schema snapshot.
- Read-only by default, with PostgreSQL read-only transaction enforcement.
- Explicit policy filtering, optional JWT authentication, database role mapping,
  row-level security, and a transport-neutral access validator.
- Parameterized operations, bounded query results and statement timeouts; no
  arbitrary SQL tool.
- Docker for integration tests and container validation.
