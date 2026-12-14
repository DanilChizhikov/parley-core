using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Parley.Core.Tests;

[TestClass]
public sealed class SharedChatTests
{
    [TestMethod]
    public void NormalizesCachedInputAndExpiredLimits()
    {
        var usage = new UsageReported(24, 2) { CacheReadTokens = 30 };
        Assert.AreEqual(24L, usage.UncachedInputTokens());
        var cached = usage with { InputIncludesCachedTokens = true };
        Assert.AreEqual(0L, cached.UncachedInputTokens());
        Assert.AreEqual(20L, (cached with { InputTokens = 50 }).UncachedInputTokens());

        var now = DateTimeOffset.UtcNow;
        var limit = new PlanLimitWindow(42.5, now);
        Assert.IsTrue(limit.IsReset(now));
        Assert.AreEqual(100d, limit.RemainingPercent(now));
        Assert.AreEqual(57.5, limit.RemainingPercent(now.AddSeconds(-1)));
        Assert.AreEqual(0d, new PlanLimitWindow(double.NaN, null).RemainingPercent(now));
    }

    [TestMethod]
    public void ReadsOptionsAndKeepsTheOriginalQuestionId()
    {
        const string input = """
            {"questions":[null,{"question":"Choose","id":"q","header":"Color","multiSelect":true,
            "options":[{"label":"Red","preview":"# sample","description":"Warm"},{}]},{"question":"2026-01-01T00:00:00Z"}]}
            """;
        var questions = ToolQuestion.Parse(input);
        Assert.AreEqual(2, questions.Count);
        Assert.AreEqual("q", questions[0].Id);
        Assert.AreEqual("Color", questions[0].Header);
        Assert.IsTrue(questions[0].Multiple);
        Assert.AreEqual(new QuestionChoice("Red", "Warm", "# sample"), questions[0].Choices.Single());
        Assert.AreEqual("2026-01-01T00:00:00Z", questions[1].Id);
        Assert.AreEqual("question", ToolQuestion.Parse("""{"question":"Type a reply"}""").Single().Id);
        Assert.AreEqual(0, ToolQuestion.Parse("{").Count);
    }

    [TestMethod]
    public void DistinguishesIncompleteAndEmptyPlans()
    {
        Assert.IsNull(ToolPlan.Parse("""{"todos":["""));
        Assert.IsNull(ToolPlan.Parse("{}"));
        Assert.AreEqual(0, ToolPlan.Parse("""{"todos":[]}""")!.Items!.Count);
        Assert.AreEqual("Ready", ToolPlan.Parse("""{"plan":"Ready"}""")!.Markdown);
        var plan = ToolPlan.Parse("""
            {"todos":[{"id":"a","content":"Build","status":"in_progress","activeForm":"Building"},{}]}
            """);
        var item = plan!.Items!.Single();
        Assert.AreEqual("a", item.Id);
        Assert.AreEqual("Building", item.ActiveForm);
        Assert.AreEqual("in_progress", item.Status);
        var steps = ToolPlan.Parse("""{"plan":[{"step":"Review"}],"explanation":"Final step"}""");
        Assert.AreEqual("Review", steps!.Items!.Single().Text);
        Assert.AreEqual("Final step", steps.Explanation);
    }
}
