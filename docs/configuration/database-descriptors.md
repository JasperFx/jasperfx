# Database Descriptors and Server Identity

Every Critter Stack store describes the databases it uses with a `DatabaseDescriptor`
(`JasperFx.Descriptors`). Tools such as the `describe` command, CritterWatch and Wolverine read
them to tell databases apart, to tell servers apart, and to place work on them.

A descriptor carries three identities, and each one answers a different question:

| Identity | Built from | Answers |
| --- | --- | --- |
| `DatabaseUri()` | engine, server host, database name, schema | Which database (and schema) is this? |
| `DatabaseId` | server name, database name | Which database is this, as a short persisted id? |
| `ServerKey` | server host, port | Which database **server** is this? |

## `ServerKey`

`ServerKey` is the server's host plus its port, written `host:port`, or the host alone when the port
is unknown. It is the identity to key anything that belongs to a server rather than to one database
on it: a per-server connection or projection build budget, or spreading agents across servers.

`DatabaseUri()` and `DatabaseId` cannot serve that purpose because neither carries the port, so two
clusters on one host on different ports look like one server to both. Both are already persisted
elsewhere (agent URIs, database ids), so they stay as they are, and `ServerKey` is a separate,
additive identity.

```csharp
var orders = new DatabaseDescriptor
{
    Engine = "postgresql", ServerName = "localhost", Port = 5432, DatabaseName = "orders"
};

var reporting = new DatabaseDescriptor
{
    Engine = "postgresql", ServerName = "localhost", Port = 5433, DatabaseName = "orders"
};

// Same host in both DatabaseUri() values...
orders.DatabaseUri();   // postgresql://localhost/orders
reporting.DatabaseUri(); // postgresql://localhost/orders

// ...but two different servers
orders.ServerKey;    // "localhost:5432"
reporting.ServerKey; // "localhost:5433"
```

The rules:

- **Where the port comes from.** `Port` when it is set. Otherwise a SQL Server style data source with
  the port after a comma, such as `ServerName = "db-host,1433"`, gives `db-host:1433`. Spaces around
  the comma are allowed. So `"db-host,1433"` and `"db-host"` with `Port = 1433` give the same key.
  When both are present, `Port` wins.
- **A null port means unknown.** No default port is assumed: `"db-host"` and `"db-host:5432"` are
  different keys, because the two may or may not be the same server.
- **The host is trimmed and lower-cased**, since host names and SQL Server instance names are not case
  sensitive. A named instance such as `db-host\SQLEXPRESS` stays part of the host, since two instances
  on one machine are two servers.
- **IPv6** addresses are bracketed when a port follows them: `[::1]:5432`.
- **Empty** when `ServerName` is empty: the server is unknown.

`ServerKey` is computed from `ServerName` and `Port`, so it is not written when a descriptor is
serialized, and a deserialized descriptor computes it again.

A store fills `Port` in its descriptors when its engine carries the port separately from the host,
as PostgreSQL does. SQL Server keeps the port in the data source and leaves `Port` null; `ServerKey`
reads it from there.
