using System.Globalization;
using NetRatel.Shared.Connectivity;
using NetRatel.Web.Services;
using Xunit;

namespace NetRatel.Tests.Web;

public sealed class IntegrationCredentialExpiryTests
{
    [Theory]
    [InlineData(1, 2028, 2, 29)]
    [InlineData(3, 2028, 4, 30)]
    [InlineData(6, 2028, 7, 31)]
    [InlineData(12, 2029, 1, 31)]
    public void Calendar_month_presets_use_the_server_reference_and_clamp_month_ends(int months, int year, int month, int day)
    {
        var now = new DateTimeOffset(2028, 1, 31, 9, 30, 0, TimeSpan.Zero).AddTicks(1_234_567);
        var options = IntegrationCredentialLifetime.Options(now);
        var preset = Assert.Single(options.Presets, option => option.Months == months);
        Assert.Equal(new DateTimeOffset(year, month, day, 9, 30, 0, TimeSpan.Zero).AddTicks(1_234_560), preset.ExpiresAtUtc);
        Assert.True(IntegrationCredentialLifetime.Includes(preset.ExpiresAtUtc, now));
        Assert.False(IntegrationCredentialLifetime.Includes(options.MaximumUtc.AddTicks(10), now));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("fr-FR")]
    [InlineData("ja-JP")]
    public void CalendarDateAlwaysEndsAt2359UtcAcrossLocalesAndDateKinds(string cultureName)
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
            foreach (var kind in new[] { DateTimeKind.Unspecified, DateTimeKind.Local, DateTimeKind.Utc })
            {
                var selected = new DateTime(2028, 2, 29, 9, 30, 0, kind);
                Assert.Equal(new DateTimeOffset(2028, 2, 29, 23, 59, 59, TimeSpan.Zero).AddTicks(9_999_999),
                    IntegrationCredentialExpiry.EndOfUtcDay(selected));
            }
        }
        finally { CultureInfo.CurrentCulture = previousCulture; }
    }

    [Fact]
    public void YearBoundaryAndNoSelection()
    {
        Assert.Null(IntegrationCredentialExpiry.EndOfUtcDay(null));
        Assert.Equal(new DateTimeOffset(2028, 12, 31, 23, 59, 59, TimeSpan.Zero).AddTicks(9_999_999),
            IntegrationCredentialExpiry.EndOfUtcDay(new DateTime(2028, 12, 31)));
    }
}
