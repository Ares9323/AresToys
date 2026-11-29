using AresToys.Core.Pipeline;
using AresToys.Pipeline.Registry;
using Xunit;

namespace AresToys.Pipeline.Tests;

public class PipelineExecutorTests
{
    [Fact]
    public async Task RunAsync_WithNoTasks_CompletesSuccessfully()
    {
        var executor = new PipelineExecutor();
        var ctx = new PipelineContext(EmptyServices.Instance);

        await executor.RunAsync(tasks: [], ctx, CancellationToken.None);

        Assert.False(ctx.Aborted);
    }

    [Fact]
    public async Task RunAsync_InvokesEachTaskInOrder()
    {
        var calls = new List<string>();
        IPipelineTask a = new RecordingTask("a", calls);
        IPipelineTask b = new RecordingTask("b", calls);
        IPipelineTask c = new RecordingTask("c", calls);

        var executor = new PipelineExecutor();
        var ctx = new PipelineContext(EmptyServices.Instance);

        await executor.RunAsync(tasks: [a, b, c], ctx, CancellationToken.None);

        Assert.Equal(new[] { "a", "b", "c" }, calls);
    }

    [Fact]
    public async Task RunAsync_StopsAfterAbort()
    {
        var calls = new List<string>();
        IPipelineTask first = new RecordingTask("first", calls);
        IPipelineTask aborter = new AbortingTask("aborter");
        IPipelineTask never = new RecordingTask("never", calls);

        var executor = new PipelineExecutor();
        var ctx = new PipelineContext(EmptyServices.Instance);

        await executor.RunAsync(tasks: [first, aborter, never], ctx, CancellationToken.None);

        Assert.Equal(new[] { "first" }, calls);
        Assert.True(ctx.Aborted);
        Assert.Equal("intentional abort", ctx.AbortReason);
    }

    private sealed class RecordingTask(string id, List<string> calls) : IPipelineTask
    {
        public string Id => id;
        public string DisplayName => id;
        public PipelineTaskKind Kind => PipelineTaskKind.Both;
        public Task ExecuteAsync(PipelineContext context, System.Text.Json.Nodes.JsonNode? config, CancellationToken cancellationToken)
        {
            calls.Add(id);
            return Task.CompletedTask;
        }
    }

    private sealed class AbortingTask(string id) : IPipelineTask
    {
        public string Id => id;
        public string DisplayName => id;
        public PipelineTaskKind Kind => PipelineTaskKind.Both;
        public Task ExecuteAsync(PipelineContext context, System.Text.Json.Nodes.JsonNode? config, CancellationToken cancellationToken)
        {
            context.Abort("intentional abort");
            return Task.CompletedTask;
        }
    }

    private sealed class EmptyServices : IServiceProvider
    {
        public static readonly EmptyServices Instance = new();
        public object? GetService(Type serviceType) => null;
    }

    private sealed class ThrowingTask(string id) : IPipelineTask
    {
        public string Id => id;
        public string DisplayName => id;
        public PipelineTaskKind Kind => PipelineTaskKind.Both;
        public Task ExecuteAsync(PipelineContext context, System.Text.Json.Nodes.JsonNode? config, CancellationToken cancellationToken)
            => throw new InvalidOperationException("intentional");
    }

    private sealed class SplittingTask(string id, params string[] parts) : IPipelineTask
    {
        public string Id => id;
        public string DisplayName => id;
        public PipelineTaskKind Kind => PipelineTaskKind.Both;
        public Task ExecuteAsync(PipelineContext context, System.Text.Json.Nodes.JsonNode? config, CancellationToken cancellationToken)
        {
            context.Bag["payload"] = "composite";
            context.Bag["shared"] = "base";
            context.Bag[PipelineBagKeys.SplitParts] = parts
                .Select(p => (IReadOnlyDictionary<string, object>)new Dictionary<string, object> { ["payload"] = p })
                .ToList();
            return Task.CompletedTask;
        }
    }

    /// <summary>Records the payload it sees, then writes a key that must not leak into the next pass.</summary>
    private sealed class PayloadRecordingTask(string id, List<string> calls, string? abortOn = null) : IPipelineTask
    {
        public string Id => id;
        public string DisplayName => id;
        public PipelineTaskKind Kind => PipelineTaskKind.Both;
        public Task ExecuteAsync(PipelineContext context, System.Text.Json.Nodes.JsonNode? config, CancellationToken cancellationToken)
        {
            var leaked = context.Bag.ContainsKey("written") ? "+leak" : "";
            calls.Add($"{id}:{context.Bag["payload"]}:{context.Bag["shared"]}{leaked}");
            context.Bag["written"] = true;
            if (abortOn is not null && Equals(context.Bag["payload"], abortOn)) context.Abort("stop");
            return Task.CompletedTask;
        }
    }

    private static PipelineProfile SplitProfile() => new(
        Id: "split", DisplayName: "Split", Trigger: "test",
        Steps: new[] { new PipelineStep("split"), new PipelineStep("save"), new PipelineStep("history") });

    [Fact]
    public async Task RunAsync_SplitParts_RunsTheRemainingStepsOncePerPart()
    {
        var calls = new List<string>();
        var executor = new PipelineExecutor(
            new PipelineTaskRegistry(new IPipelineTask[]
            {
                new SplittingTask("split", "p1", "p2", "p3"),
                new PayloadRecordingTask("save", calls),
                new RecordingTask("history", calls),
            }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineExecutor>.Instance);
        var ctx = new PipelineContext(EmptyServices.Instance);

        await executor.RunAsync(SplitProfile(), ctx, CancellationToken.None);

        Assert.Equal(new[]
        {
            "save:p1:base", "history",
            "save:p2:base", "history",
            "save:p3:base", "history",
        }, calls);
        Assert.False(ctx.Bag.ContainsKey(PipelineBagKeys.SplitParts));
    }

    [Fact]
    public async Task RunAsync_SplitParts_AbortInOnePartStopsTheRest()
    {
        var calls = new List<string>();
        var executor = new PipelineExecutor(
            new PipelineTaskRegistry(new IPipelineTask[]
            {
                new SplittingTask("split", "p1", "p2", "p3"),
                new PayloadRecordingTask("save", calls, abortOn: "p2"),
                new RecordingTask("history", calls),
            }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineExecutor>.Instance);
        var ctx = new PipelineContext(EmptyServices.Instance);

        await executor.RunAsync(SplitProfile(), ctx, CancellationToken.None);

        Assert.Equal(new[] { "save:p1:base", "history", "save:p2:base" }, calls);
        Assert.True(ctx.Aborted);
    }

    /// <summary>Drops its part (the editor cancelled on one region) when the payload matches.</summary>
    private sealed class PartSkippingTask(string id, string skipOn) : IPipelineTask
    {
        public string Id => id;
        public string DisplayName => id;
        public PipelineTaskKind Kind => PipelineTaskKind.Both;
        public Task ExecuteAsync(PipelineContext context, System.Text.Json.Nodes.JsonNode? config, CancellationToken cancellationToken)
        {
            if (Equals(context.Bag["payload"], skipOn)) context.Bag[PipelineBagKeys.SkipSplitPart] = true;
            return Task.CompletedTask;
        }
    }

    /// <summary>Asks for a notification the way a task's notifier call does.</summary>
    private sealed class NotifyingTask(string id, IPipelineNotifier notifier) : IPipelineTask
    {
        public string Id => id;
        public string DisplayName => id;
        public PipelineTaskKind Kind => PipelineTaskKind.Both;
        public Task ExecuteAsync(PipelineContext context, System.Text.Json.Nodes.JsonNode? config, CancellationToken cancellationToken)
        {
            notifier.ShowFromBag(context);
            return Task.CompletedTask;
        }
    }

    /// <summary>Collects into split_notices like ToastBuilderService; counts the toasts it would show.</summary>
    private sealed class FakeNotifier : IPipelineNotifier
    {
        public int Shown;
        public List<(int Notices, int Parts)> Summaries { get; } = new();
        public void ShowFromBag(PipelineContext context, string? title = null, bool suppressEditorButton = false,
            long? overrideItemId = null, object? overrideItem = null)
        {
            if (context.Bag.TryGetValue(PipelineBagKeys.SplitNotices, out var raw) && raw is List<IReadOnlyDictionary<string, object>> list)
            {
                list.Add(new Dictionary<string, object>(context.Bag));
                return;
            }
            Shown++;
        }
        public void ShowSplitSummary(IReadOnlyList<IReadOnlyDictionary<string, object>> notices, int partCount)
            => Summaries.Add((notices.Count, partCount));
    }

    [Fact]
    public async Task RunAsync_SplitParts_SkippedPartDropsOnlyThatPart()
    {
        var calls = new List<string>();
        var executor = new PipelineExecutor(
            new PipelineTaskRegistry(new IPipelineTask[]
            {
                new SplittingTask("split", "p1", "p2", "p3"),
                new PartSkippingTask("editor", skipOn: "p2"),
                new PayloadRecordingTask("save", calls),
            }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineExecutor>.Instance);
        var profile = new PipelineProfile(Id: "split", DisplayName: "Split", Trigger: "test",
            Steps: new[] { new PipelineStep("split"), new PipelineStep("editor"), new PipelineStep("save") });
        var ctx = new PipelineContext(EmptyServices.Instance);

        await executor.RunAsync(profile, ctx, CancellationToken.None);

        Assert.Equal(new[] { "save:p1:base", "save:p3:base" }, calls);
        Assert.False(ctx.Aborted);
        Assert.False(ctx.Bag.ContainsKey(PipelineBagKeys.SkipSplitPart));
    }

    [Fact]
    public async Task RunAsync_SplitParts_NotificationsBecomeOneSummary()
    {
        var notifier = new FakeNotifier();
        var executor = new PipelineExecutor(
            new PipelineTaskRegistry(new IPipelineTask[]
            {
                new SplittingTask("split", "p1", "p2", "p3"),
                new PartSkippingTask("editor", skipOn: "p3"),
                new NotifyingTask("save", notifier),
            }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineExecutor>.Instance,
            new SingleService(typeof(IPipelineNotifier), notifier));
        var profile = new PipelineProfile(Id: "split", DisplayName: "Split", Trigger: "test",
            Steps: new[] { new PipelineStep("split"), new PipelineStep("editor"), new PipelineStep("save") });
        var ctx = new PipelineContext(EmptyServices.Instance);

        await executor.RunAsync(profile, ctx, CancellationToken.None);

        Assert.Equal(0, notifier.Shown);
        Assert.Equal(new[] { (2, 2) }, notifier.Summaries);
        Assert.False(ctx.Bag.ContainsKey(PipelineBagKeys.SplitNotices));
    }

    [Fact]
    public async Task RunAsync_ProfileWithEnabledSteps_RunsThemInOrder()
    {
        var calls = new List<string>();
        var registry = new PipelineTaskRegistry(new IPipelineTask[]
        {
            new RecordingTask("a", calls),
            new RecordingTask("b", calls),
            new RecordingTask("c", calls)
        });
        var executor = new PipelineExecutor(registry, Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineExecutor>.Instance);
        var ctx = new PipelineContext(EmptyServices.Instance);
        var profile = new PipelineProfile(
            Id: "p",
            DisplayName: "P",
            Trigger: "test",
            Steps: new[]
            {
                new PipelineStep("a"),
                new PipelineStep("b"),
                new PipelineStep("c")
            });

        await executor.RunAsync(profile, ctx, CancellationToken.None);

        Assert.Equal(new[] { "a", "b", "c" }, calls);
    }

    [Fact]
    public async Task RunAsync_ProfileWithDisabledStep_SkipsIt()
    {
        var calls = new List<string>();
        var registry = new PipelineTaskRegistry(new IPipelineTask[]
        {
            new RecordingTask("a", calls),
            new RecordingTask("b", calls)
        });
        var executor = new PipelineExecutor(registry, Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineExecutor>.Instance);
        var ctx = new PipelineContext(EmptyServices.Instance);
        var profile = new PipelineProfile(
            "p", "P", "test",
            new[]
            {
                new PipelineStep("a", Enabled: false),
                new PipelineStep("b")
            });

        await executor.RunAsync(profile, ctx, CancellationToken.None);

        Assert.Equal(new[] { "b" }, calls);
    }

    [Fact]
    public async Task RunAsync_ProfileWithMissingTask_LogsAndContinues()
    {
        var calls = new List<string>();
        var registry = new PipelineTaskRegistry(new IPipelineTask[]
        {
            new RecordingTask("a", calls)
        });
        var executor = new PipelineExecutor(registry, Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineExecutor>.Instance);
        var ctx = new PipelineContext(EmptyServices.Instance);
        var profile = new PipelineProfile(
            "p", "P", "test",
            new[]
            {
                new PipelineStep("a"),
                new PipelineStep("missing"),
                new PipelineStep("a")
            });

        await executor.RunAsync(profile, ctx, CancellationToken.None);

        Assert.Equal(new[] { "a", "a" }, calls);
        Assert.False(ctx.Aborted);
    }

    [Fact]
    public async Task RunAsync_ProfileWithMissingTaskAndAbortOnError_AbortsContext()
    {
        var registry = new PipelineTaskRegistry([]);
        var executor = new PipelineExecutor(registry, Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineExecutor>.Instance);
        var ctx = new PipelineContext(EmptyServices.Instance);
        var profile = new PipelineProfile(
            "p", "P", "test",
            new[] { new PipelineStep("missing", AbortOnError: true) });

        await executor.RunAsync(profile, ctx, CancellationToken.None);

        Assert.True(ctx.Aborted);
        Assert.Contains("missing", ctx.AbortReason);
    }

    [Fact]
    public async Task RunAsync_ProfileTaskThrows_LogsAndContinuesByDefault()
    {
        var registry = new PipelineTaskRegistry(new IPipelineTask[] { new ThrowingTask("boom") });
        var executor = new PipelineExecutor(registry, Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineExecutor>.Instance);
        var ctx = new PipelineContext(EmptyServices.Instance);
        var profile = new PipelineProfile(
            "p", "P", "test",
            new[] { new PipelineStep("boom") });

        await executor.RunAsync(profile, ctx, CancellationToken.None);

        Assert.False(ctx.Aborted);
    }

    [Theory]
    [InlineData(0, 1)] // a tap: released before the second pass
    [InlineData(3, 4)] // held for three checks
    public async Task Repeat_WhileHeld_RunsUntilTheKeyIsReleased(int heldChecks, int expectedRuns)
    {
        var calls = new List<string>();
        var keyHold = new FakeKeyHold(heldChecks);
        var ctx = RepeatContext(keyHold);

        await RepeatExecutor(calls).RunAsync(RepeatProfile(count: 2), ctx, CancellationToken.None);

        Assert.Equal(expectedRuns, calls.Count(c => c == "body"));
        Assert.Equal(new[] { "after" }, calls.Where(c => c != "body"));
    }

    [Fact]
    public async Task Repeat_WhileHeld_WithoutHotkey_RunsOnce()
    {
        var calls = new List<string>();
        var ctx = RepeatContext(new FakeKeyHold(heldChecks: 5, hasHotkey: false));

        await RepeatExecutor(calls).RunAsync(RepeatProfile(count: 7), ctx, CancellationToken.None);

        Assert.Equal(1, calls.Count(c => c == "body"));
    }

    private static PipelineExecutor RepeatExecutor(List<string> calls) => new(
        new PipelineTaskRegistry(new IPipelineTask[] { new RecordingTask("body", calls), new RecordingTask("after", calls) }),
        Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineExecutor>.Instance);

    private static PipelineContext RepeatContext(FakeKeyHold keyHold)
    {
        var ctx = new PipelineContext(new SingleService(typeof(IWorkflowKeyHold), keyHold));
        ctx.Bag[PipelineBagKeys.WorkflowId] = "wf";
        return ctx;
    }

    private static PipelineProfile RepeatProfile(int count) => new(
        "p", "P", "test",
        new[]
        {
            new PipelineStep("arestoys.repeat",
                Config: System.Text.Json.Nodes.JsonNode.Parse($"{{\"count\":{count},\"delayMs\":\"0\",\"whileHeld\":true}}")),
            new PipelineStep("body"),
            new PipelineStep("arestoys.end-repeat"),
            new PipelineStep("after"),
        });

    private sealed class FakeKeyHold(int heldChecks, bool hasHotkey = true) : IWorkflowKeyHold
    {
        private int _left = heldChecks;

        public Task<Func<bool>?> GetProbeAsync(string workflowId, CancellationToken cancellationToken)
            => Task.FromResult<Func<bool>?>(hasHotkey ? () => _left-- > 0 : null);
    }

    private sealed class SingleService(Type type, object instance) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == type ? instance : null;
    }

    [Fact]
    public async Task RunAsync_ProfileTaskThrowsWithAbortOnError_AbortsContext()
    {
        var registry = new PipelineTaskRegistry(new IPipelineTask[] { new ThrowingTask("boom") });
        var executor = new PipelineExecutor(registry, Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineExecutor>.Instance);
        var ctx = new PipelineContext(EmptyServices.Instance);
        var profile = new PipelineProfile(
            "p", "P", "test",
            new[] { new PipelineStep("boom", AbortOnError: true) });

        await executor.RunAsync(profile, ctx, CancellationToken.None);

        Assert.True(ctx.Aborted);
        Assert.Contains("boom", ctx.AbortReason);
    }
}
