using Picer.Core.Data;
using Picer.Core.People;

namespace Picer.Core.Gateway;

public sealed record FacePersonNamingRequest(string Name, long[] FaceIds);

public sealed record FacePersonNamingResult(PersonRecord Person, IReadOnlyList<MetadataEdit> Edits);
