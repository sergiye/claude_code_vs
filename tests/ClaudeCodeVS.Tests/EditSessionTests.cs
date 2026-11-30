using System.Linq;
using ClaudeCodeVs.Edits;
using ClaudeCodeVs.Ui;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ClaudeCodeVs.Tests;

/// <summary>Each session keeps its own turns in the EDITS tab.</summary>
[TestClass]
public class EditSessionTests
{
    [TestInitialize]
    public void Setup() => BridgeStatus.ClearEdits();

    [TestCleanup]
    public void Cleanup() => BridgeStatus.ClearEdits();

    private static EditEntry Edit(string file) => new() { FilePath = file, FileName = file, Added = 1 };

    [TestMethod]
    public void EditsOfTwoSessions_AreKeptApart()
    {
        var a = Edit("a.cs");
        var b = Edit("b.cs");
        BridgeStatus.RecordEdits(new[] { a }, "A");
        BridgeStatus.RecordEdits(new[] { b }, "B");

        CollectionAssert.AreEqual(new[] { a }, BridgeStatus.TurnEditsFor("A").ToArray());
        CollectionAssert.AreEqual(new[] { b }, BridgeStatus.TurnEditsFor("B").ToArray());
        CollectionAssert.AreEqual(new[] { "B", "A" }, BridgeStatus.SessionIds.ToArray());
    }

    [TestMethod]
    public void DecisionsAndUsage_AreCountedPerSession()
    {
        BridgeStatus.RecordDecision(true, "A");
        BridgeStatus.RecordDecision(false, "A");
        BridgeStatus.RecordDecision(true, "B");
        BridgeStatus.SetUsage("B", new BridgeStatus.Usage(10, 20, 30, 0.5), new BridgeStatus.Usage(1, 2, 3, 0.1), 4, "opus");

        var a = BridgeStatus.StatsFor("A");
        var b = BridgeStatus.StatsFor("B");
        Assert.AreEqual(1, a.EditsAccepted);
        Assert.AreEqual(1, a.EditsRejected);
        Assert.IsFalse(a.HasUsage);
        Assert.AreEqual(1, b.EditsAccepted);
        Assert.IsTrue(b.HasUsage);
        Assert.AreEqual(4, b.Turns);
        Assert.AreEqual(20, b.Session.Output);
    }

    [TestMethod]
    public void HeaderModel_FollowsTheActivatedChatSession()
    {
        BridgeStatus.SetModel("A", new SessionModel("Opus", "high", false));
        BridgeStatus.SetModel("B", new SessionModel("Sonnet", null, false));
        Assert.AreEqual("Sonnet", BridgeStatus.CurrentModel!.Name, "no chat activated yet: the last report");

        BridgeStatus.SetChatSession("A");
        Assert.AreEqual("Opus", BridgeStatus.CurrentModel!.Name);

        BridgeStatus.SetModel("B", new SessionModel("Haiku", null, false));
        Assert.AreEqual("Opus", BridgeStatus.CurrentModel!.Name, "another session's report doesn't take over");
        Assert.AreEqual("A", BridgeStatus.SessionIds[0], "activating a chat makes it the most recent session");
    }

    [TestMethod]
    public void UsageAlone_DoesNotMakeASessionTheMostRecent()
    {
        BridgeStatus.TouchSession("A");
        BridgeStatus.TouchSession("B");
        BridgeStatus.SetUsage("A", default, default, 1, null);

        CollectionAssert.AreEqual(new[] { "B", "A" }, BridgeStatus.SessionIds.ToArray());
    }

    [TestMethod]
    public void PromptInOneSession_DoesNotEndTheOthersTurn()
    {
        var a1 = Edit("a1.cs");
        var a2 = Edit("a2.cs");
        var b1 = Edit("b1.cs");
        var b2 = Edit("b2.cs");
        BridgeStatus.RecordEdits(new[] { a1 }, "A");
        BridgeStatus.RecordEdits(new[] { b1 }, "B");

        BridgeStatus.MarkTurnStale("B", "next prompt");
        BridgeStatus.RecordEdits(new[] { a2 }, "A");
        BridgeStatus.RecordEdits(new[] { b2 }, "B");

        CollectionAssert.AreEqual(new[] { a1, a2 }, BridgeStatus.TurnEditsFor("A").ToArray());
        Assert.AreEqual(0, BridgeStatus.EditHistoryFor("A").Count);
        CollectionAssert.AreEqual(new[] { b2 }, BridgeStatus.TurnEditsFor("B").ToArray());
        var bHistory = BridgeStatus.EditHistoryFor("B");
        Assert.AreEqual(1, bHistory.Count);
        CollectionAssert.AreEqual(new[] { b1 }, bHistory[0].Rows);
    }

    [TestMethod]
    public void PromptWithoutSessionId_EndsEveryTurn()
    {
        BridgeStatus.RecordEdits(new[] { Edit("a1.cs") }, "A");
        BridgeStatus.RecordEdits(new[] { Edit("b1.cs") }, "B");

        BridgeStatus.MarkTurnStale();
        BridgeStatus.RecordEdits(new[] { Edit("a2.cs") }, "A");
        BridgeStatus.RecordEdits(new[] { Edit("b2.cs") }, "B");

        Assert.AreEqual(1, BridgeStatus.EditHistoryFor("A").Count);
        Assert.AreEqual(1, BridgeStatus.EditHistoryFor("B").Count);
    }

    [TestMethod]
    public void NewTurn_TakesItsPromptFromTheSessionsOwnHook()
    {
        BridgeStatus.MarkTurnStale("A", "fix the parser");
        BridgeStatus.RecordEdits(new[] { Edit("a1.cs") }, "A");
        BridgeStatus.MarkTurnStale("A", "second");
        BridgeStatus.RecordEdits(new[] { Edit("a2.cs") }, "A");

        Assert.AreEqual("fix the parser", BridgeStatus.EditHistoryFor("A")[0].Prompt);
    }
}
