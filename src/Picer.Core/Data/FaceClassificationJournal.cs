using System.Text.Json;
using Picer.Core.People;

namespace Picer.Core.Data;

internal sealed record StagedFaceClassification(string Id, string Epoch, FaceClassificationChange Change);

internal sealed class FaceClassificationJournal(string directory)
{
    private static readonly object WriteGate = new();

    public string Append(string epoch, FaceClassificationChange change, Guid? operationId = null)
    {
        lock (WriteGate)
        {
            Directory.CreateDirectory(directory);
            var id = (operationId ?? Guid.NewGuid()).ToString("N");
            var latest = Directory.EnumerateFiles(directory).Where(IsEntry)
                .Select(path => long.Parse(Path.GetFileNameWithoutExtension(path).AsSpan(0, 19)))
                .DefaultIfEmpty().Max();
            var sequence = Math.Max(DateTime.UtcNow.Ticks, latest + 1);
            var name = Path.Combine(directory, $"{sequence:D19}-{id}");
            var temporary = name + ".tmp";
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(output, new StagedFaceClassification(id, epoch, change));
                    output.Flush(flushToDisk: true);
                }
                File.Move(temporary, name + ".json");
                return id;
            }
            finally { File.Delete(temporary); }
        }
    }

    public IReadOnlyList<(string Path, StagedFaceClassification Entry)> Read()
    {
        if (!Directory.Exists(directory)) return [];
        var rows = new List<(string, StagedFaceClassification)>();
        foreach (var path in Directory.EnumerateFiles(directory).Where(IsEntry).Order(StringComparer.Ordinal))
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (JsonSerializer.Deserialize<StagedFaceClassification>(stream) is { } entry) rows.Add((path, entry));
            }
            catch (FileNotFoundException) { }
        }
        return rows;
    }

    public string? Claim(string path)
    {
        lock (WriteGate)
        {
            if (Path.GetExtension(path) == ".sending") return path;
            var claimed = Path.ChangeExtension(path, ".sending");
            try
            {
                File.Move(path, claimed);
                return claimed;
            }
            catch (FileNotFoundException) { return null; }
        }
    }

    // Null means the journal has no matching photo operation, so the caller
    // may look in the database. False means the newest entry is being claimed.
    public bool? CancelLastPhotoClassification(string epoch) =>
        CancelLast(entry => IsPhotoClassification(entry, epoch));

    public bool? CancelVideoNaming(string epoch, string operationId) =>
        CancelLast(entry => entry.Epoch == epoch && entry.Id == operationId && entry.Change.Action == "create_video_person");

    private bool? CancelLast(Func<StagedFaceClassification, bool> matches)
    {
        lock (WriteGate)
        {
            var last = Read().LastOrDefault(item => matches(item.Entry));
            if (last.Path is null) return null;
            if (Path.GetExtension(last.Path) != ".json") return false;
            try { File.Move(last.Path, Path.ChangeExtension(last.Path, ".cancelled")); }
            catch (FileNotFoundException) { return false; }
            return true;
        }
    }

    public bool HasPhotoClassifications(string epoch)
    {
        lock (WriteGate)
            return Read().Any(item => IsPhotoClassification(item.Entry, epoch));
    }

    private static bool IsPhotoClassification(StagedFaceClassification entry, string epoch) =>
        entry.Epoch == epoch && entry.Change.Action != "create_video_person";

    private static bool IsEntry(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return Path.GetExtension(path) is ".json" or ".sending"
            && name.Length == 52 && name[19] == '-' && long.TryParse(name.AsSpan(0, 19), out _);
    }
}
