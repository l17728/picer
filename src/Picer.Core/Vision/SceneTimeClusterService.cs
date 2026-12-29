using System.Text.Json;
using Picer.Core.Data;
using Picer.Core.Models;

namespace Picer.Core.Vision;

public sealed record SceneTimeCluster(DateTime StartUtc, DateTime EndUtc, string SceneName, IReadOnlyList<long> ImageIds)
{
    public SceneGroupDescription? Accepted { get; init; }
    public string DisplayName => $"{StartUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {SceneName}";
}

public sealed record SceneTimeClusterInput(IReadOnlyList<ImageRecord> Images,
    IReadOnlyDictionary<long, string> Scenes, SceneDescriptionLookup Descriptions);

public sealed class SceneTimeClusterService(PicerDatabase database)
{
    public IReadOnlyList<SceneTimeCluster> Build(string directoryPath, bool includeDescendants = false, TimeSpan? maximumGap = null) =>
        Build(database.GetActiveImagesInDirectory(directoryPath, includeDescendants), maximumGap);

    public IReadOnlyList<SceneTimeCluster> Build(IReadOnlyList<ImageRecord> images, TimeSpan? maximumGap = null)
        => Build(Capture(images), maximumGap);

    public SceneTimeClusterInput Capture(IReadOnlyList<ImageRecord> images) =>
        new(images.ToArray(), LoadScenes(images.Select(image => image.Id)),
            new SceneGroupDescriptionService(database, new CloudVisionRepository(database)).ReadAcceptedLookup());

    public static IReadOnlyList<SceneTimeCluster> Build(SceneTimeClusterInput input, TimeSpan? maximumGap = null)
    {
        var images = input.Images;
        if (images.Count == 0) return [];
        var gap = maximumGap ?? TimeSpan.FromHours(3);
        var sceneByImage = input.Scenes;
        var ordered = images.OrderBy(EffectiveTime).ThenBy(image => image.Id).ToArray();
        var timeGroups = new List<List<ImageRecord>>();
        var current = new List<ImageRecord>();
        foreach (var image in ordered)
        {
            if (current.Count > 0 && EffectiveTime(image) - EffectiveTime(current[^1]) > gap)
            {
                timeGroups.Add(current);
                current = [];
            }
            current.Add(image);
        }
        if (current.Count > 0) timeGroups.Add(current);

        var result = new List<SceneTimeCluster>();
        var descriptions = input.Descriptions;
        foreach (var group in timeGroups)
        {
            // Only an exact fingerprint may short-circuit a time group. The
            // stable directory/time fallback is intentionally applied after
            // model-scene splitting; otherwise an accepted description for one
            // subgroup could incorrectly collapse the entire three-hour group.
            var accepted = descriptions.GetAccepted(SceneGroupDescriptionService.CreateFingerprint(group));
            if (accepted is not null)
            {
                result.Add(Create(group, accepted.SceneName));
                continue;
            }

            // Representative-image analysis must not classify the entire group. Only split by model scenes
            // after every image in this time group has a usable scene result.
            if (group.Any(image => !sceneByImage.ContainsKey(image.Id)))
            {
                // A remote mirror can receive the accepted scene record before
                // all per-photo cloud analyses. Preserve the user's title in
                // that case; otherwise every mirrored group regresses to
                // “未分类场景” until a later full analysis sync.
                var stableAccepted = descriptions.GetAcceptedForGroup(
                    Path.GetDirectoryName(group[0].Path) ?? string.Empty, group);
                result.Add(Create(group, stableAccepted?.SceneName ?? "未分类场景"));
                continue;
            }

            var sceneGroup = new List<ImageRecord>();
            string? sceneName = null;
            foreach (var image in group)
            {
                var imageScene = sceneByImage[image.Id];
                if (sceneGroup.Count > 0 && !string.Equals(sceneName, imageScene, StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(CreateWithAccepted(sceneGroup, sceneName!, descriptions));
                    sceneGroup = [];
                }
                sceneName = imageScene;
                sceneGroup.Add(image);
            }
            if (sceneGroup.Count > 0) result.Add(CreateWithAccepted(sceneGroup, sceneName!, descriptions));
        }
        return result;
    }

    // A mirror may have accepted descriptions but no layout or per-photo model results.
    public static IReadOnlyList<SceneTimeCluster> BuildMirror(SceneTimeClusterInput input,
        IReadOnlyList<SceneTimeCluster> layout, string directory)
    {
        var images = input.Images.ToDictionary(i => i.Id);
        var claimed = new HashSet<long>();
        var restored = new List<SceneTimeCluster>();
        foreach (var entry in input.Descriptions.Entries)
        {
            if (entry.ImageIds is not { Length: > 0 } ids ||
                ids.Any(id => claimed.Contains(id) || !images.ContainsKey(id)) ||
                ids.Distinct().Count() != ids.Length) continue;
            var members = ids.Select(id => images[id]).OrderBy(EffectiveTime).ThenBy(i => i.Id).ToArray();
            // Earlier mirrors sometimes reissued the fingerprint. Require the same
            // directory and both time bounds in addition to the complete ID set.
            if (SceneGroupDescriptionService.CreateFingerprint(members) != entry.Description.Fingerprint &&
                (!string.Equals(entry.DirectoryPath.Replace('\\', '/').TrimEnd('/'),
                    directory.Replace('\\', '/').TrimEnd('/'), StringComparison.OrdinalIgnoreCase) ||
                 EffectiveTime(members[0]) != entry.StartUtc || EffectiveTime(members[^1]) != entry.EndUtc)) continue;
            var memberIds = ids.ToHashSet();
            if (layout.Count > 0 && !layout.Any(c => c.ImageIds.Count == ids.Length && memberIds.SetEquals(c.ImageIds)))
                continue;
            restored.Add(Create(members, entry.Description.SceneName) with { Accepted = entry.Description });
            claimed.UnionWith(ids);
        }
        if (restored.Count == 0 && layout.Count == 0) return Build(input);
        foreach (var cluster in layout)
        {
            if (cluster.ImageIds.Any(claimed.Contains)) continue;
            restored.Add(cluster);
            claimed.UnionWith(cluster.ImageIds);
        }
        var remaining = input.Images.Where(i => !claimed.Contains(i.Id)).ToArray();
        // Avoid reusing an overlapping description on an unrelated leftover group.
        restored.AddRange(Build(input with { Images = remaining, Descriptions = new SceneDescriptionLookup([]) }));
        return restored.OrderBy(c => c.StartUtc).ThenBy(c => c.ImageIds[0]).ToArray();
    }

    private static SceneTimeCluster Create(IReadOnlyList<ImageRecord> images, string sceneName) =>
        new(EffectiveTime(images[0]), EffectiveTime(images[^1]), sceneName, images.Select(image => image.Id).ToArray());

    private static SceneTimeCluster CreateWithAccepted(IReadOnlyList<ImageRecord> images, string fallbackSceneName,
        SceneDescriptionLookup descriptions)
    {
        var accepted = descriptions.GetAccepted(SceneGroupDescriptionService.CreateFingerprint(images))
            ?? descriptions.GetAcceptedForGroup(Path.GetDirectoryName(images[0].Path) ?? string.Empty, images);
        return Create(images, accepted?.SceneName ?? fallbackSceneName);
    }

    private Dictionary<long, string> LoadScenes(IEnumerable<long> imageIds)
    {
        var ids = imageIds.ToArray();
        var result = new Dictionary<long, string>();
        foreach (var batch in ids.Chunk(400))
        {
            var names = batch.Select((_, index) => $"$id{index}").ToArray();
            using var command = database.Command($"SELECT image_id,result_json FROM cloud_vision_analyses WHERE status='completed' AND image_id IN ({string.Join(',', names)}) ORDER BY updated_utc DESC");
            for (var index = 0; index < batch.Length; index++) command.Parameters.AddWithValue(names[index], batch[index]);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetInt64(0);
                if (result.ContainsKey(id)) continue;
                try
                {
                    var value = JsonSerializer.Deserialize<CloudVisionResult>(reader.GetString(1), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    var scene = value?.Scenes?.FirstOrDefault() ?? value?.Activities?.FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(scene)) result[id] = Localize(scene);
                }
                catch (JsonException) { }
            }
        }
        return result;
    }

    public static DateTime EffectiveTime(ImageRecord image) =>
        (image.TakenUtc ?? image.CreatedUtc ?? image.ModifiedUtc).ToUniversalTime();

    private static string Localize(string scene)
    {
        var key = scene.Trim().ToLowerInvariant().Replace('_', ' ').Replace('-', ' ');
        return key switch
        {
            "mountain" or "mountains" => "山地风景", "beach" or "seaside" => "海边沙滩",
            "restaurant" or "dining" => "聚餐用餐", "indoor" => "室内活动", "outdoor" => "户外活动",
            "city" or "urban" => "城市街景", "park" => "公园游览", "snow" or "snowy" => "冰雪场景",
            "hiking" => "徒步登山", "family" or "family gathering" => "家庭聚会", "portrait" => "人物合影",
            _ => scene
        };
    }
}
