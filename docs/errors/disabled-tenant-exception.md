# DisabledTenantException

`JasperFx.MultiTenancy.DisabledTenantException` in the `JasperFx` package.

The store knows this tenant, but the tenant has been disabled, so the store won't open a session for it. Disabling is reversible. The tenant's data is untouched.

It derives from [UnknownTenantIdException](./unknown-tenant-id-exception), so code that catches an unknown tenant still catches a disabled one.

## What to do

- Re-enable the tenant through the tenancy source that owns it (for example, its master table), or through your operations tooling.
- If the tenant should stay disabled, make the callers stop sending requests for it.

## Related

- [UnknownTenantIdException](./unknown-tenant-id-exception)

<AiSkillCallout covers="JasperFx.MultiTenancy.DisabledTenantException" />
