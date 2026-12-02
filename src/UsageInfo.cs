namespace CodexPet;

public sealed class UsageInfo
{
    public string PlanType { get; set; } = "";
    public string PlanLabel { get; set; } = "正在辨識方案…";
    public string AuthType { get; set; } = "";
    public string Status { get; set; } = "loading";
    public bool Refreshing { get; set; }
    public long? UpdatedAt { get; set; }
    public string Message { get; set; } = "正在讀取 Codex 帳戶用量…";
    public List<UsageWindowInfo> Windows { get; set; } = new();
}

public sealed class UsageWindowInfo
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public int? WindowMinutes { get; set; }
    public double UsedPercent { get; set; }
    public double RemainingPercent { get; set; }
    public long? ResetsAt { get; set; }
}

public static class UsageTime
{
    static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Taipei Standard Time");
    public static string Format(long unixSeconds, string format)
    {
        try { return TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(unixSeconds), Zone).ToString(format); }
        catch (ArgumentOutOfRangeException) { return "時間未提供"; }
    }
}
