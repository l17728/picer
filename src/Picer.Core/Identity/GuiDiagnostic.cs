namespace Picer.Core.Identity;

// Keep free-form text and log attachments out of the upload contract.
public sealed record GuiDiagnostic(Version AppVersion, int Schema, bool IntegrityOk,
    long Images, long People, long Faces, long Videos, long ClipVectors, long FlorenceResults,
    long SceneDescriptions, int MissingComponents, ThumbnailFailure[] Failures, MirrorDiagnostic? Mirror = null);

public sealed record ThumbnailFailure(Guid Trace, long MediaId, int Status, long ElapsedMs);
