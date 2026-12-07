namespace Hookwright.EntityFrameworkCore.Stores;

/// <summary>
/// One delivery a claim came to on its walk: taken under the lease, or set aside behind an older
/// delivery of its partition.
/// </summary>
/// <param name="Id">The delivery.</param>
/// <param name="EndpointId">The endpoint it is going to.</param>
/// <param name="Blocked">
/// Whether it was set aside rather than taken, because an older delivery of its partition is unfinished.
/// </param>
public sealed record TakenDelivery(Guid Id, Guid EndpointId, bool Blocked);