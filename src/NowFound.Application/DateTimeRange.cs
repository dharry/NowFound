namespace NowFound.Application;

/// <summary>画面から入力された日付（開始日・終了日）を、指定されたタイムゾーンに基づいて UTC の日時に変換する。</summary>
public static class DateTimeRange
{
    /// <summary>
    /// 日付範囲を UTC の (From, To) に変換する。
    /// to は指定された日の翌日 00:00:00（未満判定用）とする。
    /// timeZone が未指定の場合は TimeZoneInfo.Local を使用する。
    /// </summary>
    public static (DateTime? FromUtc, DateTime? ToUtc) ToUtc(DateTime? from, DateTime? to, TimeZoneInfo? timeZone = null)
    {
        var tz = timeZone ?? TimeZoneInfo.Local;
        return (FromUtc(from, tz), ToUtc(to, tz));
    }

    /// <summary>開始日の 00:00（現地）。表せない（最小日の前になる）場合は、下限なし（null）。</summary>
    private static DateTime? FromUtc(DateTime? from, TimeZoneInfo tz)
    {
        if (from is not { } value)
        {
            return null;
        }

        try
        {
            return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(value.Date, DateTimeKind.Unspecified), tz);
        }
        catch (ArgumentException) when (value.Date == DateTime.MinValue.Date)
        {
            return null;
        }
    }

    /// <summary>
    /// 終了日の翌日 00:00（現地）。最大日は翌日を表せないので、上限なし（null）にする（最大日の終わりまで、すべてが範囲内）。
    /// </summary>
    private static DateTime? ToUtc(DateTime? to, TimeZoneInfo tz)
    {
        if (to is not { } value || value.Date == DateTime.MaxValue.Date)
        {
            return null;
        }

        return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(value.Date.AddDays(1), DateTimeKind.Unspecified), tz);
    }
}
