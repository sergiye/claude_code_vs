using System;
using ClaudeCodeVs.Ui;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ClaudeCodeVs.Tests;

/// <summary>The Sessions tab's "This week" group is the calendar week, not the last seven days.</summary>
[TestClass]
public class WeekStartTests
{
    [TestMethod]
    public void MondayWeek()
    {
        // 2026-11-30 is a Monday.
        Assert.AreEqual(new DateTime(2026, 11, 30), ClaudeToolWindowControl.WeekStart(new DateTime(2026, 11, 30, 15, 0, 0), DayOfWeek.Monday));
        Assert.AreEqual(new DateTime(2026, 11, 23), ClaudeToolWindowControl.WeekStart(new DateTime(2026, 11, 29), DayOfWeek.Monday));
    }

    [TestMethod]
    public void SundayWeek()
    {
        Assert.AreEqual(new DateTime(2026, 11, 29), ClaudeToolWindowControl.WeekStart(new DateTime(2026, 11, 30), DayOfWeek.Sunday));
        Assert.AreEqual(new DateTime(2026, 11, 29), ClaudeToolWindowControl.WeekStart(new DateTime(2026, 11, 29), DayOfWeek.Sunday));
        Assert.AreEqual(new DateTime(2026, 11, 22), ClaudeToolWindowControl.WeekStart(new DateTime(2026, 11, 28), DayOfWeek.Sunday));
    }
}
