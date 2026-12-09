using System.Globalization;
using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Sdk.Tests;

public class DimScheduleTests
{
    static TimeOnly T(string s) => TimeOnly.Parse(s, CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("23:00", "07:00", "23:00", true)]
    [InlineData("23:00", "07:00", "02:30", true)]
    [InlineData("23:00", "07:00", "06:59", true)]
    [InlineData("23:00", "07:00", "07:00", false)]
    [InlineData("23:00", "07:00", "12:00", false)]
    [InlineData("23:00", "07:00", "22:59", false)]
    [InlineData("09:00", "17:00", "09:00", true)]
    [InlineData("09:00", "17:00", "16:59", true)]
    [InlineData("09:00", "17:00", "17:00", false)]
    [InlineData("09:00", "17:00", "08:00", false)]
    [InlineData("10:00", "10:00", "10:00", false)]
    public void Window_may_run_over_midnight(string from, string until, string now, bool inside) =>
        Assert.Equal(inside, new DimSchedule(T(from), T(until)).Contains(T(now)));

    [Fact]
    public void Brightness_is_dimmed_only_inside_the_window()
    {
        var s = new DimSchedule(T("23:00"), T("07:00"));
        Assert.Equal(0.3, s.BrightnessAt(T("01:00"), 0.3));
        Assert.Equal(1, s.BrightnessAt(T("12:00"), 0.3));
        Assert.Equal(0, s.BrightnessAt(T("01:00"), -2));
    }

    [Theory]
    [InlineData("23:00", true)]
    [InlineData("7:05", true)]
    [InlineData(" 07:05 ", true)]
    [InlineData("24:00", false)]
    [InlineData("11pm", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Times_are_24_hour_HH_mm(string? text, bool ok) =>
        Assert.Equal(ok, DimSchedule.TryParseTime(text, out _));
}
