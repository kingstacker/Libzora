using Libzora.Core;

namespace Libzora;

internal enum ReadingCompanionRole
{
    Tree,
    Plum,
    Orchid,
    Bamboo,
    Chrysanthemum,
    Cat,
    Dog,
    Fox
}

internal readonly record struct ReadingCompanionStageInfo(
    int Index,
    string StageTitle,
    string NextHint,
    double StageProgress);

/// <summary>
/// Shared catalog and growth-stage calculations for macOS Reading Companion settings.
/// Keeps exact raw IDs, order, thresholds, and copy aligned with the iOS/macOS widgets.
/// </summary>
internal static class ReadingCompanionCatalog
{
    internal static readonly ReadingCompanionRole[] All =
    [
        ReadingCompanionRole.Tree,
        ReadingCompanionRole.Plum,
        ReadingCompanionRole.Orchid,
        ReadingCompanionRole.Bamboo,
        ReadingCompanionRole.Chrysanthemum,
        ReadingCompanionRole.Cat,
        ReadingCompanionRole.Dog,
        ReadingCompanionRole.Fox
    ];

    private static readonly long[] StageMinimumSeconds =
    [
        0,       // seed
        1,       // sprout
        3_600,   // seedling (1 hr)
        18_000,  // sapling (5 hr)
        72_000,  // leafy (20 hr)
        216_000, // lush (60 hr)
        648_000  // ancient (180 hr)
    ];

    private static readonly double[] GrowthStageScales =
        [0.50, 0.58, 0.67, 0.76, 0.85, 0.93, 1.00];

    internal static double GrowthScale(int stageIndex) =>
        GrowthStageScales[Math.Clamp(stageIndex, 0, GrowthStageScales.Length - 1)];

    internal static string RawValue(this ReadingCompanionRole role) => role switch
    {
        ReadingCompanionRole.Tree => "tree",
        ReadingCompanionRole.Plum => "plum",
        ReadingCompanionRole.Orchid => "orchid",
        ReadingCompanionRole.Bamboo => "bamboo",
        ReadingCompanionRole.Chrysanthemum => "chrysanthemum",
        ReadingCompanionRole.Cat => "cat",
        ReadingCompanionRole.Dog => "dog",
        ReadingCompanionRole.Fox => "fox",
        _ => "tree"
    };

    internal static ReadingCompanionRole Parse(string? raw) => raw?.Trim() switch
    {
        "plum" => ReadingCompanionRole.Plum,
        "orchid" => ReadingCompanionRole.Orchid,
        "bamboo" => ReadingCompanionRole.Bamboo,
        "chrysanthemum" => ReadingCompanionRole.Chrysanthemum,
        "cat" => ReadingCompanionRole.Cat,
        "dog" => ReadingCompanionRole.Dog,
        "fox" => ReadingCompanionRole.Fox,
        _ => ReadingCompanionRole.Tree
    };

    internal static bool IsMemberRole(this ReadingCompanionRole role) => role != ReadingCompanionRole.Tree;

    internal static bool IsAnimal(this ReadingCompanionRole role) =>
        role is ReadingCompanionRole.Cat or ReadingCompanionRole.Dog or ReadingCompanionRole.Fox;

    private static readonly string[] CatAppearances =
        ["cat", "cat-orange", "cat-tabby", "cat-tuxedo", "cat-calico", "cat-ragdoll"];
    private static readonly string[] DogAppearances =
        ["dog", "dog-shiba", "dog-corgi", "dog-samoyed", "dog-collie", "dog-labrador"];

    internal static IReadOnlyList<string> Appearances(this ReadingCompanionRole role) => role switch
    {
        ReadingCompanionRole.Cat => CatAppearances,
        ReadingCompanionRole.Dog => DogAppearances,
        _ => Array.Empty<string>()
    };

    internal static string PortraitId(this ReadingCompanionRole role, string? appearance) =>
        appearance != null && role.Appearances().Contains(appearance, StringComparer.Ordinal)
            ? appearance : role.RawValue();

    internal static string AppearanceName(string id) => id switch
    {
        "cat" => UiText.Get("灰猫"),
        "cat-orange" => UiText.Get("橘猫"),
        "cat-tabby" => UiText.Get("狸花猫"),
        "cat-tuxedo" => UiText.Get("奶牛猫"),
        "cat-calico" => UiText.Get("三花猫"),
        "cat-ragdoll" => UiText.Get("布偶猫"),
        "dog" => UiText.Get("金毛"),
        "dog-shiba" => UiText.Get("柴犬"),
        "dog-corgi" => UiText.Get("柯基"),
        "dog-samoyed" => UiText.Get("萨摩耶"),
        "dog-collie" => UiText.Get("边牧"),
        "dog-labrador" => UiText.Get("拉布拉多"),
        _ => string.Empty
    };

    internal static ReadingCompanionRole Effective(this ReadingCompanionRole role, bool memberUnlocked) =>
        memberUnlocked || !role.IsMemberRole() ? role : ReadingCompanionRole.Tree;

    internal static string PickerName(this ReadingCompanionRole role) => role switch
    {
        ReadingCompanionRole.Tree => UiText.Get("小树苗"),
        ReadingCompanionRole.Plum => UiText.Get("梅"),
        ReadingCompanionRole.Orchid => UiText.Get("兰"),
        ReadingCompanionRole.Bamboo => UiText.Get("竹"),
        ReadingCompanionRole.Chrysanthemum => UiText.Get("菊"),
        ReadingCompanionRole.Cat => UiText.Get("小猫"),
        ReadingCompanionRole.Dog => UiText.Get("小狗"),
        ReadingCompanionRole.Fox => UiText.Get("小狐狸"),
        _ => UiText.Get("小树苗")
    };

    internal static ReadingCompanionStageInfo ResolveStage(ReadingCompanionRole role, long totalSeconds)
    {
        var safeSeconds = Math.Max(0, totalSeconds);
        var stageIndex = 0;
        for (var i = 0; i < StageMinimumSeconds.Length; i++)
        {
            if (safeSeconds >= StageMinimumSeconds[i]) stageIndex = i;
        }

        var title = StageTitle(role, stageIndex);
        if (stageIndex >= StageMinimumSeconds.Length - 1)
        {
            var maxHint = role == ReadingCompanionRole.Tree
                ? UiText.Get("长青不息")
                : role.IsAnimal()
                    ? UiText.Get("下一本，也陪你读")
                    : UiText.Get("岁岁相伴");
            return new ReadingCompanionStageInfo(stageIndex, title, maxHint, 1.0);
        }

        var floor = StageMinimumSeconds[stageIndex];
        var nextFloor = StageMinimumSeconds[stageIndex + 1];
        var progress = Math.Clamp((safeSeconds - floor) / (double)Math.Max(1, nextFloor - floor), 0.0, 1.0);
        var remaining = Math.Max(0, nextFloor - safeSeconds);
        var nextTitle = StageTitle(role, stageIndex + 1);
        var hint = UiText.Get("距「{0}」还差 {1}", nextTitle, FormatDuration(remaining));
        return new ReadingCompanionStageInfo(stageIndex, title, hint, progress);
    }

    private static string StageTitle(ReadingCompanionRole role, int stageIndex)
    {
        if (role == ReadingCompanionRole.Tree)
        {
            return stageIndex switch
            {
                0 => UiText.Get("埋下书种"),
                1 => UiText.Get("破土萌芽"),
                2 => UiText.Get("青枝幼苗"),
                3 => UiText.Get("小树初成"),
                4 => UiText.Get("亭亭如盖"),
                5 => UiText.Get("枝繁叶茂"),
                _ => UiText.Get("参天古木")
            };
        }

        if (role.IsAnimal())
        {
            return stageIndex switch
            {
                0 => UiText.Get("初次见面"),
                1 => UiText.Get("好奇探头"),
                2 => UiText.Get("识字新芽"),
                3 => UiText.Get("伴读学徒"),
                4 => UiText.Get("阅读小星"),
                5 => UiText.Get("博览群书"),
                _ => UiText.Get("藏书博士")
            };
        }

        var bamboo = role == ReadingCompanionRole.Bamboo;
        return stageIndex switch
        {
            0 => UiText.Get("初生"),
            1 => UiText.Get("萌芽"),
            2 => UiText.Get("抽枝"),
            3 => UiText.Get("舒展"),
            4 => UiText.Get(bamboo ? "拔节" : "初绽"),
            5 => UiText.Get(bamboo ? "成丛" : "盛开"),
            _ => UiText.Get(bamboo ? "竹影成林" : "花开满庭")
        };
    }

    private static string FormatDuration(long seconds)
    {
        var minutes = Math.Max(1, (long)Math.Ceiling(seconds / 60.0));
        var hours = minutes / 60;
        var remMinutes = minutes % 60;
        if (hours == 0) return UiText.Get("{0} 分钟", remMinutes);
        if (remMinutes == 0) return UiText.Get("{0} 小时", hours);
        return UiText.Get("{0} 小时 {1} 分钟", hours, remMinutes);
    }
}
