using Client.Models;
using Xunit;

namespace Server.Tests.Programacion;

public class WeeklyDaysTests
{
    [Theory]
    [InlineData("1", "1")]
    [InlineData("1,3,6", "1,3,6")]
    [InlineData("6,1,3", "1,3,6")]
    [InlineData("1-5", "1,2,3,4,5")]
    [InlineData("7", "0")]
    [InlineData("5-7", "0,5,6")]
    public void LeeYVuelveAEscribirLosDias(string cronField, string expected)
    {
        var days = WeeklyDays.Parse(cronField);

        Assert.NotNull(days);
        Assert.Equal(expected, WeeklyDays.ToCron(days));
    }

    [Theory]
    [InlineData("MON")]
    [InlineData("*/2")]
    [InlineData("1#2")]
    [InlineData("8")]
    [InlineData("5-1")]
    [InlineData("")]
    public void NotacionNoSoportada_DevuelveNull(string cronField) =>
        Assert.Null(WeeklyDays.Parse(cronField));
}
