namespace IVA.HotelManagement.Web.Tenancy;

// Startup safety gate for multi-tenant hosting. The guard is not removed: enabling hosting requires
// TWO deliberate flags, so a single stray EnableMultiTenantHosting still refuses to start. Both true
// is meant only for an isolated pilot environment (see docs/TENANT_PILOT_RUNBOOK.md).
public static class MultiTenantHostingGate
{
    public static void Ensure(bool enableMultiTenantHosting, bool pilotConfirmed)
    {
        if (enableMultiTenantHosting && !pilotConfirmed)
            throw new InvalidOperationException(
                "Çok otelli yayın yalnız pilot onayıyla açılır: Tenancy:EnableMultiTenantHosting ile " +
                "Tenancy:PilotConfirmed birlikte true olmalı. Bunu yalnız izole pilot ortamında yapın.");
    }
}
