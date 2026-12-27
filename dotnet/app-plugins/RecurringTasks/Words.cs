namespace RecurringTasks;

/// <summary>The language of the texts for the log and for a failed start. The page has its own words: its language can change at any time.</summary>
internal static class Words
{
    public static bool Russian { get; set; }

    public static string L(string ru, string en) => Russian ? ru : en;
}
