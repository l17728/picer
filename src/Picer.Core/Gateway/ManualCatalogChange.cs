namespace Picer.Core.Gateway;

public sealed record ManualCatalogChange(string Action, string? Name, long[] ImageIds, ManualPhotoTagChange[]? Tags = null);

public sealed record ManualPhotoTagChange(string Name, bool Assigned);
