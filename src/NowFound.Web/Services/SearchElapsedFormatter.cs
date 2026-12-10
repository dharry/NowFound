using System.Globalization;

namespace NowFound.Web.Services;

/// <summary>検索の所要時間を秒単位の表示用文字列にする。</summary>
public static class SearchElapsedFormatter
{
    /// <summary>1 秒未満は小数 2 桁（0.42）、1 秒以上は小数 1 桁（3.1）。</summary>
    public static string Format(TimeSpan elapsed) =>
        elapsed.TotalSeconds < 1
            ? elapsed.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture)
            : elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);
}
