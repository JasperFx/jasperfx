# UnknownTenantIdException

`JasperFx.MultiTenancy.UnknownTenantIdException` in the `JasperFx` package.

A session, query or daemon was asked for a tenant id that the store's tenancy source doesn't know. If the source holds the full tenant list in memory, the message also lists the tenants it does know. `TenantId` holds the id that couldn't be resolved.

The usual causes:

- The tenant was never registered with the tenancy source this store uses.
- **Casing.** The id was registered as `Acme` and requested as `acme`, or the other way around. How tenant ids are compared depends on the store's `TenantIdStyle`. See [Tenant Id Casing](/configuration/tenant-id-case).
- The tenant was disabled. Stores that can tell the difference throw [DisabledTenantException](./disabled-tenant-exception), which derives from this type. Others report a disabled tenant as unknown.

## What to do

- Register the tenant with the tenancy source, or fix the id the caller sends.
- Check the casing against the store's `TenantIdStyle`.
- If the tenant was disabled, re-enable it through the tenancy source that owns it.

## Related

- [DisabledTenantException](./disabled-tenant-exception)
- [Tenant Id Casing](/configuration/tenant-id-case)

<AiSkillCallout covers="JasperFx.MultiTenancy.UnknownTenantIdException" />
