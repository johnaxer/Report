using Microsoft.Extensions.Options;
using Report.Web.Options;

namespace Report.Web.Services;

public sealed class TimeDisplayService(IOptionsMonitor<ReportOptions> options)
{
    public TimeZoneInfo CurrentTimeZone => FindTimeZone(options.CurrentValue.DisplayTime.TimeZone);
    public DateTime ToDisplayTime(DateTime utcDateTime)
    {
        var settings = options.CurrentValue.DisplayTime;
        return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcDateTime, DateTimeKind.Utc), FindTimeZone(settings.TimeZone));
    }

    public string Format(DateTime utcDateTime)
    {
        var settings = options.CurrentValue.DisplayTime;
        var localTime = ToDisplayTime(utcDateTime);

        try
        {
            return localTime.ToString(settings.Format);
        }
        catch (FormatException)
        {
            return localTime.ToString("yyyy/MM/dd HH:mm");
        }
    }

    private static TimeZoneInfo FindTimeZone(string configuredId)
    {
        foreach (var id in new[] { configuredId, "Asia/Taipei", "Taipei Standard Time" })
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (TimeZoneNotFoundException)
            {
            }
            catch (InvalidTimeZoneException)
            {
            }
        }

        return TimeZoneInfo.Utc;
    }
}
