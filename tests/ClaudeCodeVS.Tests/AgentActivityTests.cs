using ClaudeCodeVs.Activity;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ClaudeCodeVs.Tests;

/// <summary>The activity card's state is kept per session.</summary>
[TestClass]
public class AgentActivityTests
{
    [TestInitialize]
    public void Setup() => AgentActivity.Reset();

    [TestCleanup]
    public void Cleanup() => AgentActivity.Reset();

    private const string ToolUse =
        "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"tool_use\",\"id\":\"t1\",\"name\":\"Bash\",\"input\":{\"description\":\"run tests\"}}]}}";

    [TestMethod]
    public void StopOfOneSession_LeavesTheOtherWorking()
    {
        AgentActivity.TurnStarted("A", "first");
        AgentActivity.TurnStarted("B", "second");

        AgentActivity.TurnEnded("B");

        Assert.IsTrue(AgentActivity.Get("A").TurnActive);
        Assert.AreEqual("first", AgentActivity.Get("A").PromptPreview);
        Assert.IsFalse(AgentActivity.Get("B").TurnActive);
        Assert.AreEqual("second", AgentActivity.Get("B").PromptPreview);
    }

    [TestMethod]
    public void TranscriptLines_GoToTheirOwnSession()
    {
        AgentActivity.TurnStarted("A", null);
        AgentActivity.TurnStarted("B", null);

        TranscriptTail.ProcessLine("A", ToolUse);

        Assert.AreEqual(1, AgentActivity.Get("A").ActiveTools.Count);
        Assert.AreEqual("Bash", AgentActivity.Get("A").ActiveTools[0].Name);
        Assert.AreEqual(0, AgentActivity.Get("B").ActiveTools.Count);
    }

    [TestMethod]
    public void UnknownSession_HasNoActivity()
    {
        AgentActivity.TurnStarted("A", null);
        Assert.IsFalse(AgentActivity.Get("nope").HasActivity);
    }

    [TestMethod]
    public void SessionEnded_EndsOnlyThatSession()
    {
        AgentActivity.TurnStarted("A", null);
        AgentActivity.TurnStarted("B", null);

        AgentActivity.SessionEnded("A");

        Assert.IsFalse(AgentActivity.Get("A").TurnActive);
        Assert.IsTrue(AgentActivity.Get("B").TurnActive);
    }
}
