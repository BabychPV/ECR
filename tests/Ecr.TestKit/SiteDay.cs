namespace Ecr.TestKit;

/// <summary>The day on the calendar of the site. From 19:00 UTC it is already the next one, so a test about "today" takes it from here and not from UTC.</summary>
public static class SiteDay
{
    /// <summary>The zone the test projects are created in.</summary>
    public const string ZoneId = "Asia/Atyrau";

    /// <summary>Today at the site.</summary>
    public static DateOnly Today() => Of(DateTime.UtcNow);

    /// <summary>The site's day of a moment in UTC.</summary>
    /// <param name="utc">The moment.</param>
    public static DateOnly Of(DateTime utc)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZoneInfo.FindSystemTimeZoneById(ZoneId)));
}
