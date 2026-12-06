using MW_GC.EventManager.API.Validation;
using MW_GC.EventManager.Shared.Entities;
using MW_GC.EventManager.Web.Shared.Events;

namespace MW_GC.EventManager.Web.Tests;

// #287.2: the Repeat section refuses exactly the ends the API refuses, with the API's message, so the end rule or its
// message drifting on either side fails here. Each end date is read at the start's time of day and offset, as the
// section sends it: the start's own day is not after the start, the day before is before it, the day after is fine.
[TestClass]
public sealed class RepeatEndRuleTests
{
    private static readonly DateTimeOffset First = new(2026, 12, 10, 19, 0, 0, TimeSpan.FromHours(-6));

    [TestMethod]
    [DataRow(2026, 12, 9)]
    [DataRow(2026, 12, 10)]
    [DataRow(2026, 12, 11)]
    public void TheSectionsEndRule_IsTheApisEndRule(int year, int month, int day)
    {
        var choice = new RepeatChoice { IsOn = true, EndDate = new DateOnly(year, month, day) };
        var series = new SeriesEntity { Name = "Game night", Schedule = choice.ScheduleFor(First) };

        Assert.AreEqual(SeriesValidator.Validate(series), choice.EndProblem(First));
    }
}
