using Libzora.Core;

namespace Libzora.Mobile;

public static class MobileFormat
{
    public static string Size(long bytes) =>
        bytes <= 0 ? "—" : ByteSizeFormat.Format(bytes, fractionFormat: "0.#");

    public static string ReadingTime(long seconds)
    {
        if (seconds < 60) return $"{seconds} 秒";
        if (seconds < 3600) return $"{seconds / 60d:0.#} 分";
        return $"{seconds / 3600d:0.#} 小时";
    }
}
