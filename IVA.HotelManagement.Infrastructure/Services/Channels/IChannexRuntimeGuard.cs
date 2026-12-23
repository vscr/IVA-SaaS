namespace IVA.HotelManagement.Infrastructure.Services.Channels;

/// <summary>Revalidates the current tenant and the scoped connection snapshot from fresh persisted
/// settings. The caller must already own this tenant's Channex lock; this guard never takes a lock.</summary>
public interface IChannexRuntimeGuard
{
    Task EnsureActiveAsync(ChannexOptions scopedOptions, CancellationToken ct);
}
