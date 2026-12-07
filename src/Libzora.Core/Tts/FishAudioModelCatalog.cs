namespace Libzora.Core;

public sealed record FishAudioModelInfo(string Id, string Name, string Description);

/// <summary>
/// Models documented for POST /v1/tts/stream/with-timestamp on 2026-12-07.
/// Keep the pre-selection application's explicit model, not the API's default.
/// https://docs.fish.audio/api-reference/endpoint/openapi-v1/text-to-speech-stream-with-timestamps
/// </summary>
public static class FishAudioModelCatalog
{
    public const string DefaultModel = "s3-pro-free";
    public static IReadOnlyList<FishAudioModelInfo> Models { get; } = Array.AsReadOnly<FishAudioModelInfo>(
    [
        new(DefaultModel, "S3 Pro Free", "免费开发者模型，受服务商公平使用限制。"),
        new("s3-pro", "S3 Pro", "新一代语音模型，按 Fish Audio 账号计费。"),
        new("drama-3", "Drama 3", "表现力语音模型，适合对话与角色朗读。"),
        new("s2.1-pro", "S2.1 Pro", "上一代专业语音模型。"),
        new("s2-pro", "S2 Pro", "较早的专业语音模型。"),
        new("s1", "S1", "已弃用；2026-12-31 退休后，Fish Audio 会将 S1 请求转到 S3 Pro。")
    ]);

    // Missing/unknown historical values must never inherit Fish's server-side
    // fallback to the paid recommended model. Only send canonical known IDs.
    public static string Normalize(string? model) => Models.FirstOrDefault(item =>
        string.Equals(item.Id, model?.Trim(), StringComparison.OrdinalIgnoreCase))?.Id ?? DefaultModel;

    public static FishAudioModelInfo Find(string? model) => Models.First(item => item.Id == Normalize(model));
}
